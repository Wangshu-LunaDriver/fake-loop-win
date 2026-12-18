using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Foundation;
using Windows.Storage.Streams;

class FakeLoopWin
{
    static readonly Guid ServiceUuid = new Guid("0000fff0-0000-1000-8000-00805f9b34fb");
    static readonly Guid NotifyUuid = new Guid("0000fff1-0000-1000-8000-00805f9b34fb");
    static readonly Guid RwUuid = new Guid("0000fff2-0000-1000-8000-00805f9b34fb");

    static readonly object StateLock = new object();
    static byte[] lastNotify = new byte[] { 0x00 };
    static byte[] lastRw = new byte[] { 0x00 };
    static int writeCount = 0;
    static volatile bool stopRequested = false;
    static readonly Stopwatch Clock = Stopwatch.StartNew();

    // Defaults follow the Android project: 800 jumps over 400 seconds with natural variation.
    static int targetJumps = 800;
    static int durationSeconds = 400;
    static int waitSeconds = 300;
    static int holdSeconds = 0; // 0 = keep running and answering until Ctrl+C / window close
    static bool flatMode = false;
    static bool dryRun = false;
    static bool selfTest = false;
    static bool showHelp = false;
    static int? seedArg = null;
    const double MaxRealisticCadence = 5.2; // jumps per second

    class UsageException : Exception
    {
        public UsageException(string message) : base(message) { }
    }

    class JumpPlan
    {
        public int NominalTarget;
        public int FinalTarget;
        public int DurationSeconds;
        public int[] Increments;   // jumps counted during each second
        public int[] Cumulative;   // cumulative count after each second
        public bool Flat;
        public int Seed;
        public int PauseCount = 0;
        public int ZeroTicks = 0;
        public double Mean = 0;
        public double StdDev = 0;
        public int Min = 0;
        public int Max = 0;
        public double WarmupSeconds = 0;
    }

    class ClientInfo
    {
        public string Id;
        public string Label;
        public GattSubscribedClient Client;
    }

    class NameSlot
    {
        public string Name;
        public string HolderId;
        public bool EverUsed;
        public string LastConnectionId;
    }

    // One dedicated background sender per subscribed phone. A slow or dead phone
    // can only delay its own packets; other phones keep receiving on schedule.
    class ClientSender
    {
        readonly GattLocalCharacteristic ch;
        readonly JumpPlan plan;
        readonly Stopwatch sessionTimer;
        readonly ClientInfo client;
        readonly Thread thread;
        public volatile bool Cancelled = false;
        public volatile bool Finished = false;
        public volatile bool Failed = false;

        public ClientSender(GattLocalCharacteristic ch, JumpPlan plan, ClientInfo client)
        {
            this.ch = ch;
            this.plan = plan;
            this.client = client;
            this.sessionTimer = Stopwatch.StartNew();
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "FakeLoop-" + client.Label;
            thread.Start();
        }

        public void Cancel() { Cancelled = true; }

        void Run()
        {
            try
            {
                byte[] startData = StartPacket();
                bool started = false;
                for (int attempt = 1; attempt <= 3 && !Cancelled && !stopRequested; attempt++)
                {
                    int sb;
                    string st;
                    bool ok = TryNotifyClient(ch, client.Client, startData, out sb, out st);
                    Console.WriteLine("  [{0,7:F2}s] 给 {1} 发开始包（第 {2} 次）：{3}", sessionTimer.Elapsed.TotalSeconds, client.Label, attempt, ok ? "已送达（6 字节）" : "失败（" + st + "），稍后重试");
                    if (ok) { started = true; break; }
                    Thread.Sleep(150);
                }
                if (!started) { Failed = true; return; }

                // Every phone has its own fresh session: start from 0, one independent schedule.
                int tick = 1;
                while (!Cancelled && !stopRequested && tick <= plan.DurationSeconds)
                {
                    long dueMs = (long)tick * 1000L;
                    while (!Cancelled && !stopRequested && sessionTimer.ElapsedMilliseconds < dueMs) Thread.Sleep(5);
                    if (Cancelled || stopRequested) break;

                    // If this phone was slow and we missed ticks, skip the stale ones and send
                    // only the latest cumulative value once. Never burst old counts.
                    int wallTick = (int)Math.Floor(sessionTimer.ElapsedMilliseconds / 1000.0);
                    if (wallTick > plan.DurationSeconds) wallTick = plan.DurationSeconds;
                    if (wallTick > tick)
                    {
                        int skipped = wallTick - tick;
                        tick = wallTick;
                        int curForLog = plan.Cumulative[tick - 1];
                        Console.WriteLine("  [{0,7:F2}s] {1} 上一包发得慢，跳过 {2} 个过期节拍，只补发当前累计 {3} 跳。", sessionTimer.Elapsed.TotalSeconds, client.Label, skipped, curForLog);
                    }
                    int current = plan.Cumulative[tick - 1];
                    byte[] packet = JumpPacket(current);
                    int sb2;
                    string st2;
                    bool ok2 = TryNotifyClient(ch, client.Client, packet, out sb2, out st2);
                    lock (StateLock) { lastNotify = (byte[])packet.Clone(); }
                    if (ok2)
                        Console.WriteLine("  [{0,7:F2}s] {1} 收到第 {2} 秒：累计 {3} 跳（{4} 字节）", sessionTimer.Elapsed.TotalSeconds, client.Label, tick, current, sb2);
                    else
                    {
                        Console.WriteLine("  [{0,7:F2}s] 给 {1} 发第 {2} 秒（累计 {3} 跳）失败：{4}。本轮不再向它发送，其他手机不受影响。", sessionTimer.Elapsed.TotalSeconds, client.Label, tick, current, st2);
                        Failed = true;
                        return;
                    }
                    tick++;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("  给 {0} 发送时出错：{1}。本轮不再向它发送。", client.Label, ex.Message);
                Failed = true;
            }
            finally
            {
                Finished = true;
            }
        }
    }

    static readonly Dictionary<string, ClientInfo> KnownClients = new Dictionary<string, ClientInfo>();
    static readonly object KnownClientsLock = new object();
    static readonly object HeartbeatLock = new object();
    static readonly Dictionary<string, DateTime> LastWriteUtc = new Dictionary<string, DateTime>();
    static readonly List<string> ConfiguredNames = new List<string>();
    static readonly List<NameSlot> NameSlots = new List<NameSlot>();
    static bool namesInitialized = false;
    static int temporaryNameCounter = 0;
    const double HeartbeatTimeoutSeconds = 4.0;

    static string Hex(byte[] data)
    {
        if (data == null) return "<null>";
        StringBuilder sb = new StringBuilder(data.Length * 2);
        foreach (byte b in data) sb.Append(b.ToString("X2"));
        return sb.ToString();
    }

    static string Zh(string state)
    {
        switch (state)
        {
            case "Success": return "成功";
            case "Started": return "已启动";
            case "Stopped": return "已停止";
            case "Aborted": return "已中止";
            case "Created": return "已创建";
            case "Waiting": return "等待中";
            case "StartedWithoutAllAdvertisementData": return "已启动（部分广播数据未发出）";
            case "WriteWithResponse": return "带应答写入";
            case "WriteWithoutResponse": return "无应答写入";
            case "Unreachable": return "不可达";
            case "ProtocolError": return "协议错误";
            case "AccessDenied": return "拒绝访问";
            case "DisabledByPolicy": return "被策略禁用";
            default: return state;
        }
    }

    static byte[] HexToBytes(string hex)
    {
        hex = hex.Replace(" ", "");
        byte[] result = new byte[hex.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return result;
    }

    static IBuffer BytesToBuffer(byte[] data)
    {
        using (DataWriter writer = new DataWriter())
        {
            writer.WriteBytes(data);
            return writer.DetachBuffer();
        }
    }

    static byte[] BufferToBytes(IBuffer buffer)
    {
        if (buffer == null) return new byte[0];
        byte[] data = new byte[(int)buffer.Length];
        using (DataReader reader = DataReader.FromBuffer(buffer))
        {
            reader.ReadBytes(data);
        }
        return data;
    }

    static string FormatAddress(ulong address)
    {
        string hex = address.ToString("X12", CultureInfo.InvariantCulture);
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < hex.Length; i += 2)
        {
            if (i > 0) sb.Append(':');
            sb.Append(hex.Substring(i, 2));
        }
        return sb.ToString();
    }

    static T WaitOp<T>(IAsyncOperation<T> op, int timeoutMs)
    {
        if (op == null) return default(T);
        Stopwatch sw = Stopwatch.StartNew();
        while (op.Status == AsyncStatus.Started)
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("WinRT 异步操作超时：" + timeoutMs + "ms");
            Thread.Sleep(3);
        }
        if (op.Status != AsyncStatus.Completed)
        {
            string detail = "";
            try { if (op.ErrorCode != null) detail = " hr=0x" + op.ErrorCode.HResult.ToString("X8"); } catch { }
            throw new Exception("WinRT 异步操作异常结束，状态=" + op.Status + detail);
        }
        return op.GetResults();
    }

    static T WaitOp<T>(IAsyncOperation<T> op)
    {
        return WaitOp(op, 10000);
    }

    static void SleepInterruptible(int ms)
    {
        while (ms > 0 && !stopRequested)
        {
            int slice = Math.Min(ms, 50);
            Thread.Sleep(slice);
            ms -= slice;
        }
    }

    // ---------------------------------------------------------------------
    // GATT read/write callbacks. FFF2 writes are acknowledged and the last
    // value is kept readable, same semantics as the Android peripheral.
    // ---------------------------------------------------------------------
    static void OnNotifyRead(GattLocalCharacteristic sender, GattReadRequestedEventArgs args)
    {
        try
        {
            GattReadRequest request = WaitOp(args.GetRequestAsync(), 3000);
            if (request == null) return;
            byte[] value;
            lock (StateLock) { value = (byte[])lastNotify.Clone(); }
            Console.WriteLine("  [{0,8:F3}s] [读 FFF1] -> {1}", Clock.Elapsed.TotalSeconds, Hex(value));
            request.RespondWithValue(BytesToBuffer(value));
        }
        catch (Exception ex)
        {
            Console.WriteLine("  [{0,8:F3}s] [读 FFF1] 出错：{1}", Clock.Elapsed.TotalSeconds, ex.Message);
        }
    }

    static void OnRwRead(GattLocalCharacteristic sender, GattReadRequestedEventArgs args)
    {
        try
        {
            GattReadRequest request = WaitOp(args.GetRequestAsync(), 3000);
            if (request == null) return;
            byte[] value;
            lock (StateLock) { value = (byte[])lastRw.Clone(); }
            Console.WriteLine("  [{0,8:F3}s] [读 FFF2] -> {1}", Clock.Elapsed.TotalSeconds, Hex(value));
            request.RespondWithValue(BytesToBuffer(value));
        }
        catch (Exception ex)
        {
            Console.WriteLine("  [{0,8:F3}s] [读 FFF2] 出错：{1}", Clock.Elapsed.TotalSeconds, ex.Message);
        }
    }

    static void OnRwWrite(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        try
        {
            GattWriteRequest request = WaitOp(args.GetRequestAsync(), 3000);
            if (request == null) return;
            byte[] value = BufferToBytes(request.Value);
            string writerId = null;
            try { if (args.Session != null && args.Session.DeviceId != null) writerId = args.Session.DeviceId.Id; } catch { }
            string who = string.IsNullOrEmpty(writerId) ? "未知手机" : LabelForId(writerId);
            if (!string.IsNullOrEmpty(writerId))
            {
                lock (HeartbeatLock) { LastWriteUtc[writerId] = DateTime.UtcNow; }
            }
            int n;
            lock (StateLock)
            {
                lastRw = (byte[])value.Clone();
                writeCount++;
                n = writeCount;
            }
            if (request.Option == GattWriteOption.WriteWithResponse)
            {
                request.Respond();
            }
            Console.WriteLine("  [{0,8:F3}s] {1} 写入 FFF2 #{2}：{3}（{4} 字节，{5}）-> 已应答", Clock.Elapsed.TotalSeconds, who, n, Hex(value), value.Length, Zh(request.Option.ToString()));
        }
        catch (Exception ex)
        {
            Console.WriteLine("  [{0,8:F3}s] [写 FFF2] 出错：{1}", Clock.Elapsed.TotalSeconds, ex.Message);
        }
    }

    // ---------------------------------------------------------------------
    // Packet builders
    // ---------------------------------------------------------------------
    static byte[] StartPacket()
    {
        return HexToBytes("6F0201000072");
    }

    static byte[] JumpPacket(int jumps)
    {
        if (jumps < 0 || jumps > 6553) throw new ArgumentOutOfRangeException("jumps");
        string xxxx = ((uint)jumps * 10u).ToString("X4", CultureInfo.InvariantCulture);
        return HexToBytes("6F040B000000" + xxxx + "6930005703D802A8");
    }

    static string GetClientId(GattSubscribedClient c)
    {
        try
        {
            string id = c.Session.DeviceId.Id;
            if (!string.IsNullOrEmpty(id)) return id;
        }
        catch { }
        return "anonymous:" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(c);
    }

    static string ShortTag(string id)
    {
        if (string.IsNullOrEmpty(id)) return "0000";
        uint h = 2166136261u;
        foreach (char ch in id) { h ^= (byte)(ch & 0xFF); h ^= (uint)((ch >> 8) << 8); h *= 16777619u; }
        return (h & 0xFFFF).ToString("X4", CultureInfo.InvariantCulture);
    }

    static void InitializeNamesLocked()
    {
        if (namesInitialized) return;
        namesInitialized = true;
        NameSlots.Clear();
        List<string> names = new List<string>();
        if (ConfiguredNames.Count > 0) names.AddRange(ConfiguredNames);
        else
        {
            try
            {
                string file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "clients.txt");
                if (File.Exists(file))
                {
                    foreach (string raw in File.ReadAllLines(file))
                    {
                        string s = raw.Trim();
                        if (s.Length == 0 || s.StartsWith("#")) continue;
                        names.Add(s);
                    }
                }
            }
            catch { }
        }
        HashSet<string> seen = new HashSet<string>();
        foreach (string n in names)
        {
            if (!seen.Add(n)) throw new UsageException("显示名重复：" + n);
            NameSlots.Add(new NameSlot { Name = n });
        }
        if (NameSlots.Count == 0)
        {
            // No manual configuration: automatically use friendly, easy-to-distinguish names.
            foreach (string n in new string[] { "手机一", "手机二", "手机三", "手机四", "手机五", "手机六", "手机七", "手机八", "手机九", "手机十" })
                NameSlots.Add(new NameSlot { Name = n });
        }
    }

    // Caller must hold KnownClientsLock. Names are reusable display slots, not hardware identities.
    static ClientInfo GetClientLocked(string id)
    {
        ClientInfo existing;
        if (KnownClients.TryGetValue(id, out existing)) return existing;
        InitializeNamesLocked();
        NameSlot chosen = null;
        // Prefer the lowest-index vacant slot (including a slot previously used by this same id).
        foreach (NameSlot slot in NameSlots)
        {
            if (slot.HolderId == null) { chosen = slot; break; }
        }
        // All name slots busy: allocate an untracked temporary name rather than inventing more aliases.
        string display;
        if (chosen == null)
        {
            temporaryNameCounter++;
            display = "临时-" + ShortTag(id) + "-" + temporaryNameCounter;
        }
        else
        {
            bool sameId = chosen.LastConnectionId == id;
            bool reused = chosen.EverUsed;
            if (reused && !sameId) Console.WriteLine("  （{0} 是之前空出的显示名；无法确认是否同一台手机，先分给这次连接。重连是否能保持由断开顺序决定。）", chosen.Name);
            chosen.HolderId = id;
            chosen.LastConnectionId = id;
            chosen.EverUsed = true;
            display = chosen.Name + "#" + ShortTag(id);
        }
        ClientInfo info = new ClientInfo();
        info.Id = id;
        info.Label = display;
        KnownClients[id] = info;
        return info;
    }

    static void ReleaseAbsentLocked(HashSet<string> present)
    {
        List<string> gone = new List<string>();
        foreach (string id in KnownClients.Keys) if (!present.Contains(id)) gone.Add(id);
        foreach (string id in gone)
        {
            ClientInfo info = KnownClients[id];
            string baseName = info.Label;
            int hash = baseName.LastIndexOf('#');
            if (hash >= 0) baseName = baseName.Substring(0, hash);
            bool freed = false;
            foreach (NameSlot slot in NameSlots)
            {
                if (slot.Name == baseName && slot.HolderId == id) { slot.HolderId = null; freed = true; break; }
            }
            KnownClients.Remove(id);
            lock (HeartbeatLock) { LastWriteUtc.Remove(id); }
            if (freed) Console.WriteLine("  名字「{0}」已空出；只有一台缺席时，它重连会优先拿回这个名字。", baseName);
            else Console.WriteLine("  临时显示名「{0}」已释放（不进入名字池）。", baseName);
        }
    }

    // Only subscribed clients get a display name. An unsubscribed connection gets
    // a short-lived tag derived from its current (possibly random) connection id.
    static string LabelForId(string id)
    {
        if (string.IsNullOrEmpty(id)) return "未知设备";
        lock (KnownClientsLock)
        {
            ClientInfo info;
            return KnownClients.TryGetValue(id, out info) ? info.Label : "未订阅设备#" + ShortTag(id);
        }
    }

    static void HeartbeatTouch(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        lock (HeartbeatLock) { LastWriteUtc[id] = DateTime.UtcNow; }
    }

    static DateTime HeartbeatGet(string id)
    {
        lock (HeartbeatLock)
        {
            DateTime t;
            return LastWriteUtc.TryGetValue(id, out t) ? t : DateTime.MinValue;
        }
    }

    // Returns the currently subscribed clients with a stable display label for each.
    static List<ClientInfo> SnapshotClients(GattLocalCharacteristic ch)
    {
        List<ClientInfo> result = new List<ClientInfo>();
        IReadOnlyList<GattSubscribedClient> list;
        try { list = ch.SubscribedClients; }
        catch { return result; }
        if (list == null) return result;
        lock (KnownClientsLock)
        {
            foreach (GattSubscribedClient sc in list)
            {
                string id = GetClientId(sc);
                ClientInfo info = GetClientLocked(id);
                info.Client = sc;
                result.Add(info);
            }
        }
        return result;
    }

    // Targeted notification: only the given subscribed client receives this packet.
    static bool TryNotifyClient(GattLocalCharacteristic ch, GattSubscribedClient client, byte[] data, out int bytesSent, out string status)
    {
        bytesSent = 0;
        status = "未知";
        try
        {
            GattClientNotificationResult r = WaitOp(ch.NotifyValueAsync(BytesToBuffer(data), client), 5000);
            if (r == null) { status = "无结果"; return false; }
            status = Zh(r.Status.ToString());
            if (r.Status == GattCommunicationStatus.Success)
            {
                bytesSent = r.BytesSent;
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            status = "异常：" + ex.Message;
            return false;
        }
    }

    static bool SendStartToClient(GattLocalCharacteristic ch, ClientInfo client, byte[] startData)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            if (stopRequested) return false;
            int sentBytes;
            string status;
            bool ok = TryNotifyClient(ch, client.Client, startData, out sentBytes, out status);
            Console.WriteLine("  [{0,8:F3}s] 给 {1} 发开始包（第 {2} 次）：{3}", Clock.Elapsed.TotalSeconds, client.Label, attempt, ok ? "成功，6 字节" : "失败（" + status + "），稍后重试");
            if (ok) return true;
            SleepInterruptible(150);
        }
        return false;
    }

    static string JoinClientLabels(List<ClientInfo> clients)
    {
        StringBuilder sb = new StringBuilder();
        foreach (ClientInfo c in clients)
        {
            if (sb.Length > 0) sb.Append("、");
            sb.Append(c.Label);
        }
        return sb.ToString();
    }

    static int GetSubscriberCount(GattLocalCharacteristic ch)
    {
        try { return ch.SubscribedClients.Count; }
        catch { return 0; }
    }

    // ---------------------------------------------------------------------
    // Jump schedule generation
    // ---------------------------------------------------------------------
    static double NextGaussian(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    static double SmoothStep(double x)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        return x * x * (3.0 - 2.0 * x);
    }

    static JumpPlan BuildPlan(int target, int duration, bool flat, int? seed)
    {
        JumpPlan plan = new JumpPlan();
        plan.NominalTarget = target;
        plan.DurationSeconds = duration;
        plan.Flat = flat;
        plan.Increments = new int[duration];
        plan.Cumulative = new int[duration];

        if (flat)
        {
            plan.FinalTarget = target;
            plan.Seed = 0;
            int prev = 0;
            for (int i = 1; i <= duration; i++)
            {
                int cur = (int)((long)target * i / duration);
                plan.Increments[i - 1] = cur - prev;
                plan.Cumulative[i - 1] = cur;
                prev = cur;
            }
        }
        else
        {
            int seedUsed = seed.HasValue ? seed.Value : unchecked((int)(DateTime.UtcNow.Ticks & 0x7FFFFFFF));
            plan.Seed = seedUsed;
            Random rng = new Random(seedUsed);

            // Like the Android app, a session may end slightly above the nominal target.
            int offset = rng.Next(0, 51);
            int finalTarget = Math.Min(6553, target + offset);
            plan.FinalTarget = finalTarget;

            // Slow cadence drift: correlated (AR(1)) multiplicative noise plus a short
            // warm-up and a mild late-session fatigue trend. These are slow relative to
            // a single jump, so consecutive seconds are not independent coin flips.
            double[] cadence = new double[duration];
            double rho = 0.90;
            double sigma = 0.05;
            double z = 0.0;
            double warmup = Math.Min(30.0, duration * 0.12);
            plan.WarmupSeconds = warmup;
            for (int sec = 0; sec < duration; sec++)
            {
                z = rho * z + Math.Sqrt(1.0 - rho * rho) * sigma * NextGaussian(rng);
                double tMid = sec + 0.5;
                double warm = 0.80 + 0.20 * SmoothStep(tMid / warmup);
                if (warmup <= 0.0) warm = 1.0;
                double fatigue = 1.0;
                if (duration >= 90 && tMid > duration * 0.72)
                {
                    double u = (tMid - duration * 0.72) / (duration * 0.28);
                    fatigue = 1.0 - 0.06 * u;
                }
                cadence[sec] = Math.Max(0.35, warm * fatigue * (1.0 + z));
            }

            // Occasional short stumble / rope catch: about 0.27 pauses per minute,
            // lasting 0.40 to 1.80 seconds. The session still ends at its target time.
            double pauseRatePerSecond = 0.0045;
            double nextPauseAt = -Math.Log(1.0 - rng.NextDouble()) / pauseRatePerSecond;
            double meanPeriodMs = (duration * 1000.0) / finalTarget;
            double tMs = 0.0;
            double[] eventMs = new double[finalTarget];
            int pauses = 0;
            for (int j = 0; j < finalTarget; j++)
            {
                if (tMs / 1000.0 >= nextPauseAt)
                {
                    double pauseMs = 400.0 + rng.NextDouble() * 1400.0;
                    tMs += pauseMs;
                    pauses++;
                    nextPauseAt += -Math.Log(1.0 - rng.NextDouble()) / pauseRatePerSecond;
                }
                int idx = (int)Math.Floor(tMs / 1000.0);
                if (idx < 0) idx = 0;
                if (idx >= duration) idx = duration - 1;
                // Per-jump interval jitter (about 5.5% on the log scale).
                double interval = meanPeriodMs / cadence[idx] * Math.Exp(0.055 * NextGaussian(rng));
                tMs += interval;
                eventMs[j] = tMs;
            }

            // Normalise the generated rhythm so the last counted jump lands at the
            // requested session duration. Shape (warm-up, pauses, jitter) is preserved.
            double scale = (duration * 1000.0) / eventMs[finalTarget - 1];
            int ev = 0;
            int prev = 0;
            for (int i = 1; i <= duration; i++)
            {
                double boundary = i * 1000.0;
                if (i == duration) boundary += 1e-6;
                while (ev < finalTarget && eventMs[ev] * scale <= boundary) ev++;
                int inc = ev - prev;
                plan.Increments[i - 1] = inc;
                plan.Cumulative[i - 1] = ev;
                prev = ev;
            }
            plan.PauseCount = pauses;
            if (ev != finalTarget)
                throw new Exception("内部节奏生成错误：生成计数 " + ev + " 不等于最终目标 " + finalTarget);
        }

        double sum = 0;
        int min = int.MaxValue, max = int.MinValue, zeros = 0;
        for (int i = 0; i < duration; i++)
        {
            int v = plan.Increments[i];
            sum += v;
            if (v < min) min = v;
            if (v > max) max = v;
            if (v == 0) zeros++;
        }
        plan.Mean = sum / duration;
        double varSum = 0;
        for (int i = 0; i < duration; i++)
        {
            double d = plan.Increments[i] - plan.Mean;
            varSum += d * d;
        }
        plan.StdDev = Math.Sqrt(varSum / duration);
        plan.Min = min;
        plan.Max = max;
        plan.ZeroTicks = zeros;
        return plan;
    }

    static string JoinInts(int[] values, int start, int count)
    {
        StringBuilder sb = new StringBuilder();
        int end = Math.Min(values.Length, start + count);
        for (int i = start; i < end; i++)
        {
            if (i > start) sb.Append(' ');
            sb.Append(values[i]);
        }
        return sb.ToString();
    }

    static void PrintPlan(JumpPlan plan)
    {
        Console.WriteLine("节奏类型：{0}", plan.Flat ? "固定匀速（仅用于调试）" : "真人随机节奏");
        Console.WriteLine("这次打算跳 {0} 下，实际按 {1} 下走（随机多出 {2} 下），预计用时 {3} 秒。", plan.NominalTarget, plan.FinalTarget, plan.FinalTarget - plan.NominalTarget, plan.DurationSeconds);
        Console.WriteLine("平均每秒 {0:F2} 下，约每分钟 {1:F1} 下。", plan.Mean, plan.Mean * 60.0);
        Console.WriteLine("每秒实际跳数：最少 {0} 下、最多 {1} 下，平均 {2:F2}，波动 {3:F2}，有 {4} 秒一下没跳。", plan.Min, plan.Max, plan.Mean, plan.StdDev, plan.ZeroTicks);
        if (!plan.Flat)
        {
            Console.WriteLine("随机种子 {0}（下次带上 -Seed {0} 可以复现同一份节奏）；开头热身 {1:F1} 秒，中途绊绳停顿 {2} 次。", plan.Seed, plan.WarmupSeconds, plan.PauseCount);
            Console.WriteLine("前 30 秒每秒跳数：{0}", JoinInts(plan.Increments, 0, 30));
            if (plan.Increments.Length > 30)
                Console.WriteLine("最后 20 秒每秒跳数：{0}", JoinInts(plan.Increments, plan.Increments.Length - 20, 20));
        }
    }

    // ---------------------------------------------------------------------
    // CLI parsing
    // ---------------------------------------------------------------------
    static void PrintUsage()
    {
        Console.WriteLine("Fake Loop for Windows —— 真实节奏 BLE 跳绳外设实验");
        Console.WriteLine();
        Console.WriteLine("用法：FakeLoopWin.exe [参数]");
        Console.WriteLine("  -TargetJumps <1..6553>     名义目标跳数（默认 800）");
        Console.WriteLine("  -DurationSeconds <1..6553> 训练时长，秒（默认 400）");
        Console.WriteLine("  -WaitSeconds <0..3600>     每轮等待订阅者的超时秒数（默认 300）");
        Console.WriteLine("  -HoldSeconds <0..3600>     训练结束后保持连接的秒数；0 = 一直保持到 Ctrl+C（默认 0）");
        Console.WriteLine("  -Seed <整数>               固定随机种子，可复现同一真实节奏");
        Console.WriteLine("  -ClientNames \"名字1,名字2\" 给连接用的显示别名（按顺序、空出后复用；也可写 clients.txt，每行一个）");
        Console.WriteLine("                             别名不是手机蓝牙名，也不能证明物理身份；同时只有一台缺席时重连可拿回原名");
        Console.WriteLine("  -Flat                      固定线性整除节奏；仅诊断，无随机变化");
        Console.WriteLine("  -DryRun                    只打印生成的节奏摘要，不操作蓝牙");
        Console.WriteLine("  -SelfTest                  运行离线发包/节奏自测，不操作蓝牙");
        Console.WriteLine("  -Help                      显示本帮助");
        Console.WriteLine();
        Console.WriteLine("默认真实模式沿用安卓原版设定：800 跳 / 400 秒，并附加 +0..50 的随机目标偏移。");
        Console.WriteLine("真实模式会拒绝最坏情况下（含 +0..50 偏移）平均节奏超过 5.2 跳/秒的参数组合。");
        Console.WriteLine("需要更快或更慢的不真实节奏作对照时，才使用 -Flat 诊断模式。");
        Console.WriteLine("结束前请先在小程序里点「停止」，然后再回本窗口按 Ctrl+C（或关闭窗口）。");
    }

    static string RequireValue(string[] args, ref int i, string key)
    {
        if (i + 1 >= args.Length) throw new UsageException("缺少参数值：-" + key);
        return args[++i];
    }

    static int ParseStrictInt(string text, string key)
    {
        int value;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            throw new UsageException("参数 -" + key + " 的整数值无效：'" + text + "'");
        return value;
    }

    static void ParseArgs(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            string key = raw.TrimStart('-', '/').ToLowerInvariant();
            if (key == "targetjumps") targetJumps = ParseStrictInt(RequireValue(args, ref i, key), key);
            else if (key == "durationseconds") durationSeconds = ParseStrictInt(RequireValue(args, ref i, key), key);
            else if (key == "waitseconds") waitSeconds = ParseStrictInt(RequireValue(args, ref i, key), key);
            else if (key == "holdseconds") holdSeconds = ParseStrictInt(RequireValue(args, ref i, key), key);
            else if (key == "seed") seedArg = ParseStrictInt(RequireValue(args, ref i, key), key);
            else if (key == "clientnames" || key == "names")
            {
                string rawNames = RequireValue(args, ref i, key);
                foreach (string part in rawNames.Split(new char[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string n = part.Trim();
                    if (n.Length == 0) continue;
                    if (n.IndexOf('#') >= 0) throw new UsageException("显示名不能包含 #：" + n);
                    ConfiguredNames.Add(n);
                }
            }
            else if (key == "flat") flatMode = true;
            else if (key == "dryrun") dryRun = true;
            else if (key == "selftest") selfTest = true;
            else if (key == "help" || key == "h" || key == "?") showHelp = true;
            else throw new UsageException("未知参数：" + raw);
        }
    }

    static void ValidateConfig()
    {
        if (targetJumps < 1 || targetJumps > 6553) throw new UsageException("-TargetJumps 必须在 1..6553 之间");
        if (durationSeconds < 1 || durationSeconds > 6553) throw new UsageException("-DurationSeconds 必须在 1..6553 之间");
        if (waitSeconds < 0 || waitSeconds > 3600) throw new UsageException("-WaitSeconds 必须在 0..3600 之间");
        if (holdSeconds < 0 || holdSeconds > 3600) throw new UsageException("-HoldSeconds 必须在 0..3600 之间（0 = 直到 Ctrl+C）");
        if (!flatMode)
        {
            // The eventual count can include the +0..50 session offset, so check the worst case.
            double worstAvg = (targetJumps + 50) / (double)durationSeconds;
            if (worstAvg > MaxRealisticCadence)
                throw new UsageException(string.Format(CultureInfo.InvariantCulture,
                    "含 +0..50 偏移后计划平均节奏最高可达 {0:F2} 跳/秒，超过真实模式上限 {1:F1} 跳/秒。请增大 -DurationSeconds 或减小 -TargetJumps；-Flat 仅用于诊断。", worstAvg, MaxRealisticCadence));
        }
    }

    // ---------------------------------------------------------------------
    // Offline self test
    // ---------------------------------------------------------------------
    static int RunSelfTest()
    {
        int failed = 0;
        Action<string, bool> check = delegate(string name, bool ok)
        {
            Console.WriteLine("  [{0}] {1}", ok ? "通过" : "失败", name);
            if (!ok) failed++;
        };
        Console.WriteLine("=== 离线自测 ===");
        byte[] sp = StartPacket();
        check("开始包为 6 字节 6F0201000072", sp.Length == 6 && Hex(sp) == "6F0201000072");
        check("10 跳 -> 16 字节 6F040B00000000646930005703D802A8", Hex(JumpPacket(10)) == "6F040B00000000646930005703D802A8" && JumpPacket(10).Length == 16);
        check("90 跳 -> 计数位 ...0384...", Hex(JumpPacket(90)) == "6F040B00000003846930005703D802A8");
        check("6553 跳 -> 最高计数位 FFFA，仍为 16 字节", Hex(JumpPacket(6553)) == "6F040B000000FFFA6930005703D802A8");
        bool rejectedLow = false, rejectedHigh = false;
        try { JumpPacket(-1); } catch (ArgumentOutOfRangeException) { rejectedLow = true; }
        try { JumpPacket(6554); } catch (ArgumentOutOfRangeException) { rejectedHigh = true; }
        check("计数包生成器拒绝 0..6553 之外的值", rejectedLow && rejectedHigh);

        JumpPlan flat = BuildPlan(300, 30, true, null);
        bool flatOk = flat.FinalTarget == 300 && flat.Cumulative[flat.Cumulative.Length - 1] == 300 && flat.StdDev == 0.0;
        foreach (int v in flat.Increments) if (v != 10) flatOk = false;
        check("-Flat 300/30 精确每秒 +10，最终 300", flatOk);

        JumpPlan a = BuildPlan(800, 400, false, 12345);
        JumpPlan b = BuildPlan(800, 400, false, 12345);
        JumpPlan c = BuildPlan(800, 400, false, 54321);
        bool same = true, diff = false;
        for (int i = 0; i < a.Increments.Length; i++) { if (a.Increments[i] != b.Increments[i]) same = false; if (a.Increments[i] != c.Increments[i]) diff = true; }
        check("相同种子可复现节奏；不同种子结果不同", same && diff && a.Seed == 12345);
        check("默认 800/400 的最终目标落在 800..850", a.FinalTarget >= 800 && a.FinalTarget <= 850 && a.Cumulative[399] == a.FinalTarget);
        bool nonNegative = true; foreach (int v in a.Increments) if (v < 0) nonNegative = false;
        check("真实节奏的每秒增量非负且不是常数", nonNegative && a.StdDev > 0.1);
        check("真实节奏统计合理（最大增量 <= 8，零增量秒数 <= 5，均值=最终目标/400）", a.Max <= 8 && a.ZeroTicks <= 5 && Math.Abs(a.Mean - a.FinalTarget / 400.0) < 1e-9 && a.PauseCount <= 6);
        check("真实模式前几秒热身节奏低于全程平均", (a.Increments[0] + a.Increments[1] + a.Increments[2]) / 3.0 < a.Mean);
        // Overflow guard for the random offset at the maximum input.
        JumpPlan maxPlan = BuildPlan(6553, 2000, false, 7);
        bool maxOk = maxPlan.FinalTarget == 6553 && Hex(JumpPacket(maxPlan.Cumulative[1999])) == "6F040B000000FFFA6930005703D802A8";
        check("目标 6553 加随机偏移后会被钳制，计数包仍为 16 字节", maxOk);
        Console.WriteLine("=== {0} ===", failed == 0 ? "全部测试通过" : (failed + " 项测试失败"));
        return failed == 0 ? 0 : 1;
    }

    static void PrintConfig(JumpPlan plan)
    {
        Console.WriteLine("=== Fake Loop for Windows —— 电脑版「假 Loop 跳绳」 ===");
        Console.WriteLine("接下来会像真人跳绳一样，随机生成一份有快有慢、偶尔绊绳的节奏。");
        Console.WriteLine("准备连接：最多等 {0} 秒；每轮跑完先不退出，继续守着手机，直到你按 Ctrl+C。", waitSeconds);
    }

    static int RunBle(JumpPlan plan)
    {
        Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            stopRequested = true;
            Console.WriteLine();
            Console.WriteLine("收到 Ctrl+C，正在退出（如果手机还在跳，小程序可能会报断开异常）。");
        };

        BluetoothAdapter adapter = WaitOp(BluetoothAdapter.GetDefaultAsync());
        if (adapter == null) throw new Exception("未找到蓝牙适配器。");
        Console.WriteLine("本地适配器地址：{0}", FormatAddress(adapter.BluetoothAddress));
        Console.WriteLine("蓝牙能力：低功耗={0}；主机角色={1}；外设角色={2}；扩展广播={3}；最大广播数据={4}",
            adapter.IsLowEnergySupported, adapter.IsCentralRoleSupported, adapter.IsPeripheralRoleSupported,
            adapter.IsExtendedAdvertisingSupported, adapter.MaxAdvertisementDataLength);
        if (!adapter.IsLowEnergySupported) throw new Exception("蓝牙低功耗（BLE）不可用或蓝牙已关闭。");
        if (!adapter.IsPeripheralRoleSupported) throw new Exception("当前适配器/驱动不支持 BLE 外设角色。");

        GattServiceProvider sp = null;
        GattLocalCharacteristic notifyChar = null;
        BluetoothLEAdvertisementPublisher publisher = null;
        try
        {
            Console.WriteLine();
            Console.WriteLine("[1/4] 准备蓝牙服务（让小程序能订阅跳数通知、写入控制指令）...");
            GattServiceProviderResult created = WaitOp(GattServiceProvider.CreateAsync(ServiceUuid));
            Console.WriteLine("  创建服务 FFF0：{0}", Zh(created.Error.ToString()));
            if (created.Error != BluetoothError.Success) throw new Exception("创建服务 FFF0 失败：" + Zh(created.Error.ToString()));
            sp = created.ServiceProvider;

            GattLocalCharacteristicParameters notifyParams = new GattLocalCharacteristicParameters();
            notifyParams.CharacteristicProperties = GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify;
            notifyParams.ReadProtectionLevel = GattProtectionLevel.Plain;
            GattLocalCharacteristicResult notifyResult = WaitOp(sp.Service.CreateCharacteristicAsync(NotifyUuid, notifyParams));
            Console.WriteLine("  FFF1 读取+通知：{0}", Zh(notifyResult.Error.ToString()));
            if (notifyResult.Error != BluetoothError.Success) throw new Exception("创建特征 FFF1 失败：" + Zh(notifyResult.Error.ToString()));
            notifyChar = notifyResult.Characteristic;

            GattLocalCharacteristicParameters rwParams = new GattLocalCharacteristicParameters();
            rwParams.CharacteristicProperties = GattCharacteristicProperties.Read | GattCharacteristicProperties.Write;
            rwParams.ReadProtectionLevel = GattProtectionLevel.Plain;
            rwParams.WriteProtectionLevel = GattProtectionLevel.Plain;
            GattLocalCharacteristicResult rwResult = WaitOp(sp.Service.CreateCharacteristicAsync(RwUuid, rwParams));
            Console.WriteLine("  FFF2 读取+写入：{0}", Zh(rwResult.Error.ToString()));
            if (rwResult.Error != BluetoothError.Success) throw new Exception("创建特征 FFF2 失败：" + Zh(rwResult.Error.ToString()));
            GattLocalCharacteristic rwChar = rwResult.Characteristic;

            notifyChar.ReadRequested += OnNotifyRead;
            rwChar.ReadRequested += OnRwRead;
            rwChar.WriteRequested += OnRwWrite;

            Console.WriteLine();
            Console.WriteLine("[2/4] 开启可连接广播，让手机能搜到 LR029429BD...");
            GattServiceProviderAdvertisingParameters advParams = new GattServiceProviderAdvertisingParameters();
            advParams.IsConnectable = true;
            advParams.IsDiscoverable = true;
            bool advStarted = false;
            for (int attempt = 1; attempt <= 10 && !stopRequested; attempt++)
            {
                try
                {
                    sp.StartAdvertising(advParams);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  第 {0} 次调用 StartAdvertising 抛出异常：{1}", attempt, ex.Message);
                }
                Stopwatch advWatch = Stopwatch.StartNew();
                GattServiceProviderAdvertisementStatus statusNow = sp.AdvertisementStatus;
                // StartAdvertising returns before the asynchronous status update.
                // Reading AdvertisementStatus synchronously can still return the
                // previous (Aborted) value for a moment, so poll instead of trusting it.
                while (advWatch.ElapsedMilliseconds < 1200)
                {
                    statusNow = sp.AdvertisementStatus;
                    if (statusNow == GattServiceProviderAdvertisementStatus.Started ||
                        statusNow == GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData) break;
                    Thread.Sleep(25);
                }
                statusNow = sp.AdvertisementStatus;
                if (statusNow == GattServiceProviderAdvertisementStatus.Started ||
                    statusNow == GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData)
                {
                    advStarted = true;
                    Console.WriteLine("  广播已开启（第 {0} 次尝试成功，用时 {1} 毫秒）", attempt, advWatch.ElapsedMilliseconds);
                    break;
                }
                if (attempt == 1)
                    Console.WriteLine("  广播还没起来（{0}），稍等一下自动重试，通常是上一轮蓝牙连接还没释放完。", Zh(statusNow.ToString()));
                else
                    Console.WriteLine("  第 {0} 次重试仍没起来（{1}），1 秒后再试……", attempt, Zh(statusNow.ToString()));
                try { sp.StopAdvertising(); } catch { }
                SleepInterruptible(1000);
            }
            if (stopRequested) return 0;
            if (!advStarted)
                throw new Exception("蓝牙广播试了 10 次都没能开启。请先关掉其他占用蓝牙广播的程序，把蓝牙关一下再打开，然后重新运行。");

            Console.WriteLine();
            Console.WriteLine("[3/4] 附带发一份厂商数据广播（只用于蓝牙调试，小程序不需要它）...");
            try
            {
                publisher = new BluetoothLEAdvertisementPublisher();
                BluetoothLEManufacturerData manuf = new BluetoothLEManufacturerData(0x00EE, BytesToBuffer(new byte[] { 0x4C, 0x4F, 0x4F, 0x50, 0x00, 0x02, 0x00 }));
                publisher.Advertisement.ManufacturerData.Add(manuf);
                publisher.Start();
                Stopwatch pubWatch = Stopwatch.StartNew();
                while (pubWatch.ElapsedMilliseconds < 3000 &&
                       publisher.Status != BluetoothLEAdvertisementPublisherStatus.Started &&
                       publisher.Status != BluetoothLEAdvertisementPublisherStatus.Aborted) Thread.Sleep(100);
                Console.WriteLine("  厂商数据广播：{0}（用时 {1} 毫秒）", Zh(publisher.Status.ToString()), pubWatch.ElapsedMilliseconds);
                if (publisher.Status != BluetoothLEAdvertisementPublisherStatus.Started)
                    Console.WriteLine("  厂商数据广播暂时没起来，不影响使用；小程序只用上面那个可连接的广播。");
            }
            catch (Exception ex)
            {
                Console.WriteLine("  厂商数据广播没发出来：{0}。不影响使用，继续只开可连接广播。", ex.Message);
                if (publisher != null) { try { publisher.Stop(); } catch { } publisher = null; }
            }

            Console.WriteLine();
            Console.WriteLine("[4/4] 全部就绪。请打开手机上的目标小程序，搜索并连接 LR029429BD。");
            Console.WriteLine();

            int session = 0;
            while (!stopRequested)
            {
                session++;
                Console.WriteLine("--- 第 {0} 轮：等待手机连接（最多 {1} 秒）---", session, waitSeconds);
                DateTime deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
                bool subscribed = false;
                int lastReport = -1;
                Stopwatch waitWatch = Stopwatch.StartNew();
                while (!stopRequested && DateTime.UtcNow < deadline)
                {
                    int count = GetSubscriberCount(notifyChar);
                    if (count > 0) { subscribed = true; break; }
                    int elapsed = (int)waitWatch.Elapsed.TotalSeconds;
                    if (elapsed / 5 != lastReport)
                    {
                        lastReport = elapsed / 5;
                        Console.WriteLine("  [{0,3}s] 正在等待手机连接……", elapsed);
                    }
                    SleepInterruptible(100);
                }
                if (stopRequested) break;
                if (!subscribed)
                {
                    Console.WriteLine("等了 {0} 秒没有手机接入，程序退出。", waitSeconds);
                    break;
                }

                List<ClientInfo> initialClients = SnapshotClients(notifyChar);
                Console.WriteLine("手机已接入（第 {0:F1} 秒）：{1}，共 {2} 台。", waitWatch.Elapsed.TotalSeconds, JoinClientLabels(initialClients), initialClients.Count);
                Console.WriteLine("  多台手机会共享同一份计数，每台手机都会单独收到开始包和每一秒的通知。");
                SleepInterruptible(100);
                if (stopRequested) break;

                // Independent sessions: every phone gets its own plan, its own clock and its own 0..N count.
                Dictionary<string, ClientSender> activeSenders = new Dictionary<string, ClientSender>();
                HashSet<string> idleIds = new HashSet<string>();     // finished this session, still connected and answering FFF2
                HashSet<string> blockedIds = new HashSet<string>();  // notification failed; wait for disconnect before fresh start
                Dictionary<string, DateTime> stalledIds = new Dictionary<string, DateTime>(); // no FFF2 heartbeat, probably mini-program closed
                int clientRound = 0;
                foreach (ClientInfo c in initialClients)
                {
                    clientRound++;
                    JumpPlan cp = (clientRound == 1 && session == 1) ? plan : BuildPlan(targetJumps, durationSeconds, flatMode, seedArg);
                    Console.WriteLine("  给 {0} 准备独立节奏：预计最终 {1} 跳，用时约 {2} 秒，平均每秒 {3:F2} 跳（从 0 开始）。", c.Label, cp.FinalTarget, cp.DurationSeconds, cp.Mean);
                    HeartbeatTouch(c.Id);
                    activeSenders[c.Id] = new ClientSender(notifyChar, cp, c);
                }

                while (!stopRequested)
                {
                    Thread.Sleep(50);
                    foreach (KeyValuePair<string, ClientSender> kv in new List<KeyValuePair<string, ClientSender>>(activeSenders))
                    {
                        if (!kv.Value.Finished) continue;
                        activeSenders.Remove(kv.Key);
                        if (kv.Value.Failed)
                        {
                            blockedIds.Add(kv.Key);
                            Console.WriteLine("  {0} 这一轮发送失败，先不再给它发；等它断开重连后重新从 0 开始。", LabelForId(kv.Key));
                        }
                        else
                        {
                            idleIds.Add(kv.Key);
                            Console.WriteLine("  {0} 这一轮跳完了；连接继续保留，照常应答它的停止指令。", LabelForId(kv.Key));
                        }
                    }

                    List<ClientInfo> nowClients = SnapshotClients(notifyChar);
                    HashSet<string> present = new HashSet<string>();
                    foreach (ClientInfo c in nowClients) present.Add(c.Id);
                    foreach (string id in new List<string>(activeSenders.Keys))
                    {
                        if (!present.Contains(id))
                        {
                            activeSenders[id].Cancel();
                            activeSenders.Remove(id);
                            Console.WriteLine("  {0} 中途断开了，停止它这一轮；其他手机继续。", LabelForId(id));
                        }
                    }
                    // A closed mini-program often leaves the BLE subscription behind. Its FFF2 heartbeat
                    // (normally 6F0301000073 once per second) stops, so use that as the real liveness signal.
                    DateTime utcNow = DateTime.UtcNow;
                    foreach (string id in new List<string>(activeSenders.Keys))
                    {
                        if (activeSenders[id].Finished) continue;
                        DateTime lastBeat = HeartbeatGet(id);
                        double silent = (utcNow - lastBeat).TotalSeconds;
                        if (silent > HeartbeatTimeoutSeconds)
                        {
                            activeSenders[id].Cancel();
                            activeSenders.Remove(id);
                            stalledIds[id] = lastBeat;
                            Console.WriteLine("  [{0:HH:mm:ss}] {1} 已经 {2:F1} 秒没有写心跳了，判断小程序已关闭；停止给它发跳数，另一台不受影响。", DateTime.Now, LabelForId(id), silent);
                        }
                    }
                    foreach (string id in new List<string>(stalledIds.Keys))
                    {
                        if (!present.Contains(id)) { stalledIds.Remove(id); continue; }
                        if (HeartbeatGet(id) > stalledIds[id])
                        {
                            stalledIds.Remove(id);
                            Console.WriteLine("  [{0:HH:mm:ss}] {1} 又开始写心跳了，按新的一轮从 0 开始。", DateTime.Now, LabelForId(id));
                        }
                    }
                    foreach (string id in new List<string>(idleIds))
                    {
                        if (!present.Contains(id)) { idleIds.Remove(id); Console.WriteLine("  {0} 断开了。", LabelForId(id)); }
                    }
                    foreach (string id in new List<string>(blockedIds)) if (!present.Contains(id)) blockedIds.Remove(id);

                    foreach (ClientInfo c in nowClients)
                    {
                        if (activeSenders.ContainsKey(c.Id) || idleIds.Contains(c.Id) || blockedIds.Contains(c.Id) || stalledIds.ContainsKey(c.Id)) continue;
                        clientRound++;
                        JumpPlan cp = BuildPlan(targetJumps, durationSeconds, flatMode, seedArg);
                        Console.WriteLine("  {0} 新接入，单独给它一份从 0 开始的节奏：预计最终 {1} 跳，用时约 {2} 秒，平均每秒 {3:F2} 跳。", c.Label, cp.FinalTarget, cp.DurationSeconds, cp.Mean);
                        HeartbeatTouch(c.Id);
                        activeSenders[c.Id] = new ClientSender(notifyChar, cp, c);
                    }
                    lock (KnownClientsLock) { ReleaseAbsentLocked(present); }

                    if (nowClients.Count == 0 && activeSenders.Count == 0)
                    {
                        Console.WriteLine("手机都断开了，回到等待状态（准备下一轮）。");
                        break;
                    }
                }
                if (stopRequested) break;
                SleepInterruptible(300);
                continue;
            }
            if (stopRequested) Console.WriteLine("已按 Ctrl+C 停止。");
            return 0;
        }
        finally
        {
            if (publisher != null) { try { publisher.Stop(); } catch { } }
            if (sp != null) { try { sp.StopAdvertising(); } catch { } }
            Console.WriteLine("已退出，蓝牙广播已关闭，可以关掉这个窗口了。");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(2000); // give the Bluetooth stack time to publish the stopped state before the process exits
        }
    }

    static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        try
        {
            try
            {
                ParseArgs(args);
                if (showHelp) { PrintUsage(); return 0; }
                if (selfTest) return RunSelfTest();
                ValidateConfig();
                lock (KnownClientsLock) { InitializeNamesLocked(); }
            }
            catch (UsageException ex)
            {
                Console.Error.WriteLine("参数错误：" + ex.Message);
                Console.Error.WriteLine("加 -Help 查看用法。");
                return 2;
            }

            JumpPlan plan;
            try { plan = BuildPlan(targetJumps, durationSeconds, flatMode, seedArg); }
            catch (Exception ex)
            {
                Console.Error.WriteLine("生成节奏计划失败：" + ex.Message);
                return 1;
            }

            if (dryRun)
            {
                Console.WriteLine("=== 试运行（不操作蓝牙）===");
                PrintPlan(plan);
                return 0;
            }

            bool createdNew;
            using (Mutex instanceMutex = new Mutex(true, "Local\\FakeLoopWin.BLE.RealisticPeripheral", out createdNew))
            {
                if (!createdNew)
                {
                    Console.Error.WriteLine("当前登录会话已经有一个 FakeLoopWin.exe 在运行，请先关闭它再启动第二个。");
                    return 3;
                }
                PrintConfig(plan);
                PrintPlan(plan);
                Console.WriteLine();
                return RunBle(plan);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("致命错误：{0}：{1}", ex.GetType().Name, ex.Message);
            return 1;
        }
    }
}
