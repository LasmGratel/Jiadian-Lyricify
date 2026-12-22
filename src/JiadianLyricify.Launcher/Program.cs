using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using JiadianLyricify.Core.Config;
using JiadianLyricify.Core.Ipc;
using JiadianLyricify.Core.Usb;

if (args.Length == 0)
{
    return CmdRun(["--restart"]);
}

if (args[0] is "-h" or "--help" or "help")
{
    PrintHelp();
    return 0;
}

if (args[0].StartsWith('-'))
{
    return CmdRun(args);
}

string cmd = args[0].ToLowerInvariant();
try
{
    return cmd switch
    {
        "probe-usb" => CmdProbeUsb(args[1..]),
        "diag-usb" => CmdDiagUsb(args[1..]),
        "test-pattern" => CmdTestPattern(args[1..]),
        "run" => CmdRun(args[1..]),
        "status" => SendSimple("status"),
        "pause" => SendSimple("pause"),
        "resume" => SendSimple("resume"),
        "stop" => SendSimple("stop"),
        "start" => SendSimple("start"),
        "snapshot" => CmdSnapshot(args[1..]),
        "brightness" => CmdIntValue("brightness", args[1..], 0, 255),
        "rotation" => CmdIntValue("rotation", args[1..], 0, 3),
        "follow-off" => CmdIntValue("follow-off", args[1..], 0, 1),
        _ => UnknownCommand(cmd),
    };
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[ERROR] {ex.Message}");
    return 1;
}

static void PrintHelp()
{
    Console.WriteLine("""
Jiadian Lyricify (single-file launcher)

Usage:
  JiadianLyricify.exe                                   (default: run --restart)
  JiadianLyricify.exe run [--no-restart] [--restart] [--detach] [--config PATH]
                          [--virtual-size WxH] [--fps N] [--brightness 0..255]
                          [--rotation 0..3] [--no-dither] [--show-logo]
                          [--hide-playback-info] [--lyrics-scale N]
                          [--playback-info-scale N]
                          [--host-mode cloaked|offscreen|layered]
                          [--capture-mode gpu|wpf] [--serial SN]
  JiadianLyricify.exe probe-usb
  JiadianLyricify.exe diag-usb [--serial SN]
  JiadianLyricify.exe test-pattern [--mode dirty|full] [--seconds N] [--fps N] [--no-dither] [--serial SN]
  JiadianLyricify.exe status
  JiadianLyricify.exe snapshot <out.png>
  JiadianLyricify.exe brightness <0..255>
  JiadianLyricify.exe rotation <0..3>
  JiadianLyricify.exe follow-off <0|1>
  JiadianLyricify.exe pause | resume | stop | start
""");
}

static int UnknownCommand(string c)
{
    Console.Error.WriteLine($"Unknown command: {c}");
    PrintHelp();
    return 1;
}

static int CmdProbeUsb(string[] rest)
{
    string? serial = GetOpt(rest, "--serial");
    var probe = HandoffClient.Probe();
    Console.WriteLine($"Official GUI probe: {probe.Kind}");
    probe.Status?.Dispose();

    var devices = WinUsbDevice.ListDevices(1500);
    if (devices.Count == 0)
    {
        Console.WriteLine("No WinUSB display devices found.");
        return 1;
    }

    Console.WriteLine($"Found {devices.Count} WinUSB interface(s):");
    foreach (var (path, sn) in devices)
    {
        Console.WriteLine($"  - SN={sn ?? "(none)"} Path={path}");
    }

    using var session = new UsbDisplaySession(serial, msg => Console.WriteLine($"  [USB] {msg}"));
    if (!session.Open())
    {
        Console.Error.WriteLine("Failed to open USB display session.");
        return 1;
    }

    var info = session.QueryInfo();
    Console.WriteLine("Device Info:");
    Console.WriteLine($"  Serial     : {info.Serial}");
    Console.WriteLine($"  Model      : {info.Hw}");
    Console.WriteLine($"  Resolution : {info.Width}x{info.Height}");
    Console.WriteLine($"  Flash      : {info.FlashModel ?? info.FlashId} ({info.FlashMbit} Mbit, anim={info.AnimMb} MB, frames={info.Frames})");
    Console.WriteLine($"  Caps       : {string.Join(", ", info.Caps)}");
    Console.WriteLine($"  Voltage    : {info.Millivolts} mV");
    Console.WriteLine($"  Brightness : {info.Brightness} (screenOff={info.ScreenOff})");
    Console.WriteLine($"  Rotation   : {info.Rotation}");
    Console.WriteLine($"  FollowOff  : {info.FollowOff}");
    Console.WriteLine($"  Raw JED    : {info.JedRaw}");
    return 0;
}

static int CmdDiagUsb(string[] rest)
{
    string? serial = GetOpt(rest, "--serial");
    using var dev = !string.IsNullOrEmpty(serial)
        ? WinUsbDevice.FindBySerial(serial, 3000)
        : WinUsbDevice.FindFirst(3000);

    Console.WriteLine($"diag-usb: SN={dev.Serial}, pipeOut=0x{dev.PipeOut:X2}, pipeIn=0x{dev.PipeIn:X2}, maxPacket={dev.MaxPacket}");
    var info = DeviceCommands.QueryInfo(dev, msg => Console.WriteLine($"  [warn] {msg}"));
    Console.WriteLine($"  JED={info.JedRaw}");

    const int W = 320, H = 240;
    byte[] full = new byte[W * H * 2];
    for (int i = 0; i < full.Length; i += 2) { full[i] = 0x10; full[i + 1] = 0x84; }

    int RunCase(string name, byte[] pkt, byte mode, int x, int y, int w, int h)
    {
        int mod = pkt.Length % dev.MaxPacket;
        var sw = Stopwatch.StartNew();
        dev.Write(pkt);
        double wMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        byte[]? raw = dev.Read(256);
        double aMs = sw.Elapsed.TotalMilliseconds;
        var ack = LiveFrameProtocol.ParseAck(raw);
        if (ack.Kind != "ok" || name.StartsWith("T1") || name.StartsWith("T2") || name.StartsWith("T4"))
        {
            Console.WriteLine($"  [{name}] mode={mode} ({x},{y},{w}x{h}) bytes={pkt.Length,6} mod{dev.MaxPacket}={mod,2} write={wMs,6:F1}ms ack={aMs,6:F1}ms kind={ack.Kind} {ack.Reason}");
        }
        return ack.Kind == "ok" ? 0 : 1;
    }

    int failures = 0;

    // Seed full frame
    failures += RunCase("SEED", LiveFrameProtocol.BuildFullFrame(full), 0, 0, 0, W, H);

    // Test 1: Mode 1 packets whose total length is exact multiple of 64 vs non-multiple
    Console.WriteLine("--- Test 1: Mode 1 length % 64 == 0 vs != 0 ---");
    (string Label, int W, int H)[] t1Cases =
    [
        ("T1_mod0_64B",    24, 1),   // 16 + 48 = 64
        ("T1_mod2_66B",    25, 1),   // 16 + 50 = 66
        ("T1_mod0_128B",   56, 1),   // 16 + 112 = 128
        ("T1_mod0_256B",   24, 5),   // 16 + 240 = 256
        ("T1_mod2_266B",   25, 5),   // 16 + 250 = 266
        ("T1_mod0_896B",   40, 11),  // 16 + 880 = 896
        ("T1_mod22_918B",  41, 11),  // 16 + 902 = 918
        ("T1_mod0_2048B",  32, 31),  // Wait: 16 + 1984 = 2000; try 56x18 -> 16+2016=2032; 24x42 -> 16+2016=2032; 28x36 -> 2032; 56x18=1008; try 52x20=1040 -> 2096; try 120x8 -> 16+1920=1936; 124x8=1984+16=2000; 127x8=2032+16=2048!
        ("T1_mod0_2048B2", 127, 8),  // 16 + 2032 = 2048
        ("T1_mod16_2064B", 128, 8),  // 16 + 2048 = 2064
        ("T1_mod0_4096B",  120, 17), // 16 + 4080 = 4096
        ("T1_mod34_4130B", 121, 17), // 16 + 4114 = 4130
    ];
    foreach (var c in t1Cases)
    {
        if (c.Label == "T1_mod0_2048B") continue;
        byte[] payload = new byte[c.W * c.H * 2];
        byte[] pkt = LiveFrameProtocol.BuildRegionFrame(10, 10, (ushort)c.W, (ushort)c.H, payload);
        failures += RunCase(c.Label, pkt, 1, 10, 10, c.W, c.H);
    }

    // Test 2: Mode 2 with n=1..6 including exact %64==0 total lengths
    Console.WriteLine("--- Test 2: Mode 2 n=1..6 (incl %64==0) ---");
    for (int n = 1; n <= 6; n++)
    {
        var rects = new List<DirtyRect>();
        for (int i = 0; i < n; i++) rects.Add(new DirtyRect(i * 40 + 4, 20, 32, 12));
        byte[] pkt = LiveFrameProtocol.BuildBatchFrame(full, W, rects);
        failures += RunCase($"T2_n{n}", pkt, 2, 0, 0, 0, 0);
    }
    // Exact mod 64 == 0 in mode 2 (n=1: 17 + 2*w*h is odd, never mod 64; n=2: 25 + 2*sum is odd; n=3: 33 + 2*sum is odd!)
    // So test odd-count vs even-count and odd coordinates
    failures += RunCase("T2_odd_xy", LiveFrameProtocol.BuildBatchFrame(full, W, [new DirtyRect(11, 13, 31, 15), new DirtyRect(101, 51, 29, 17)]), 2, 11, 13, 31, 15);

    // Test 3: Rapid 120-frame sweep of varied Mode 1 & Mode 2 rects (skipping %64==0 only if needed? No, include them to measure exact rate)
    Console.WriteLine("--- Test 3: 120 rapid mixed frames ---");
    int t3Fails = 0, t3Mod0 = 0, t3Mod0Fails = 0, t3NonMod0 = 0, t3NonMod0Fails = 0;
    var rng = new Random(42);
    for (int i = 0; i < 120; i++)
    {
        bool useBatch = rng.Next(2) == 0;
        byte[] pkt;
        byte mode;
        int x = rng.Next(0, 120), y = rng.Next(0, 120), w = rng.Next(8, 120), h = rng.Next(4, 32);
        if (useBatch)
        {
            int n = rng.Next(2, 7);
            var rects = new List<DirtyRect>();
            for (int j = 0; j < n; j++) rects.Add(new DirtyRect(j * 45 + 2, 10 + j * 25, rng.Next(8, 40), rng.Next(4, 20)));
            pkt = LiveFrameProtocol.BuildBatchFrame(full, W, rects);
            mode = 2;
        }
        else
        {
            byte[] payload = new byte[w * h * 2];
            pkt = LiveFrameProtocol.BuildRegionFrame((ushort)x, (ushort)y, (ushort)w, (ushort)h, payload);
            mode = 1;
        }

        bool isMod0 = (pkt.Length % dev.MaxPacket) == 0;
        int f = RunCase($"T3_{i}", pkt, mode, x, y, w, h);
        t3Fails += f;
        if (isMod0) { t3Mod0++; t3Mod0Fails += f; }
        else { t3NonMod0++; t3NonMod0Fails += f; }
    }
    Console.WriteLine($"Test 3 summary: totalFails={t3Fails}/120, mod0={t3Mod0Fails}/{t3Mod0}, nonMod0={t3NonMod0Fails}/{t3NonMod0}");

    // Test 4: Distinguish clean random vs A5 5A (2-byte) vs A5 5A 0B (3-byte)
    Console.WriteLine("--- Test 4: Isolate A5 5A vs A5 5A 0B vs clean large frames ---");
    int t4Fails = 0;
    byte[] cleanLarge = new byte[W * H * 2];
    rng.NextBytes(cleanLarge);
    // Scrub any accidental 0xA5 0x5A sequence (both aligned and unaligned across pixel boundaries)
    for (int i = 0; i + 1 < cleanLarge.Length; i++)
    {
        if (cleanLarge[i] == 0xA5 && cleanLarge[i + 1] == 0x5A) cleanLarge[i + 1] = 0x5B;
    }
    byte[] twoByte = (byte[])cleanLarge.Clone();
    twoByte[200] = 0xA5; twoByte[201] = 0x5A; twoByte[202] = 0x00;
    byte[] twoByte08 = (byte[])cleanLarge.Clone();
    twoByte08[200] = 0xA5; twoByte08[201] = 0x5A; twoByte08[202] = 0x08;
    byte[] threeByte = (byte[])cleanLarge.Clone();
    threeByte[200] = 0xA5; threeByte[201] = 0x5A; threeByte[202] = 0x0B;

    byte[] pClean16 = LiveFrameProtocol.ExtractRegion565(cleanLarge, W, 0, 0, 160, 52);
    t4Fails += RunCase("T4_CLEAN_16KB", LiveFrameProtocol.BuildRegionFrame(0, 0, 160, 52, pClean16), 1, 0, 0, 160, 52);
    t4Fails += RunCase("T4_CLEAN_FULL", LiveFrameProtocol.BuildFullFrame(cleanLarge), 0, 0, 0, W, H);
    t4Fails += RunCase("T4_A55A_00", LiveFrameProtocol.BuildRegionFrame(0, 0, 160, 52, LiveFrameProtocol.ExtractRegion565(twoByte, W, 0, 0, 160, 52)), 1, 0, 0, 160, 52);
    t4Fails += RunCase("T4_A55A_08", LiveFrameProtocol.BuildRegionFrame(0, 0, 160, 52, LiveFrameProtocol.ExtractRegion565(twoByte08, W, 0, 0, 160, 52)), 1, 0, 0, 160, 52);
    t4Fails += RunCase("T4_A55A_0B", LiveFrameProtocol.BuildRegionFrame(0, 0, 160, 52, LiveFrameProtocol.ExtractRegion565(threeByte, W, 0, 0, 160, 52)), 1, 0, 0, 160, 52);
    // Also check unaligned A5 5A 0B spanning pixel boundary (lo=A5, next hi=5A, next lo=0B)
    byte[] unaligned = (byte[])cleanLarge.Clone();
    unaligned[201] = 0xA5; unaligned[202] = 0x5A; unaligned[203] = 0x0B;
    t4Fails += RunCase("T4_UNALIGNED_A55A0B", LiveFrameProtocol.BuildRegionFrame(0, 0, 160, 52, LiveFrameProtocol.ExtractRegion565(unaligned, W, 0, 0, 160, 52)), 1, 0, 0, 160, 52);
    Console.WriteLine($"Test 4 summary: fails={t4Fails}/6");

    // Test 5: Edge cases (1x1, 1x2, 2x1, edge-touching, overlapping mode 2)
    Console.WriteLine("--- Test 5: Edge cases ---");
    int t5Fails = 0;
    t5Fails += RunCase("T5_1x1", LiveFrameProtocol.BuildRegionFrame(0, 0, 1, 1, [0xF8, 0x00]), 1, 0, 0, 1, 1);
    t5Fails += RunCase("T5_1x2", LiveFrameProtocol.BuildRegionFrame(319, 238, 1, 2, [0xF8, 0x00, 0x07, 0xE0]), 1, 319, 238, 1, 2);
    t5Fails += RunCase("T5_2x1", LiveFrameProtocol.BuildRegionFrame(318, 239, 2, 1, [0x00, 0x1F, 0xFF, 0xFF]), 1, 318, 239, 2, 1);
    t5Fails += RunCase("T5_edge_m2", LiveFrameProtocol.BuildBatchFrame(cleanLarge, W, [new DirtyRect(300, 220, 20, 20), new DirtyRect(0, 220, 20, 20)]), 2, 0, 0, 0, 0);
    t5Fails += RunCase("T5_overlap_m2", LiveFrameProtocol.BuildBatchFrame(cleanLarge, W, [new DirtyRect(40, 40, 80, 40), new DirtyRect(60, 50, 80, 40)]), 2, 40, 40, 80, 40);
    Console.WriteLine($"Test 5 summary: fails={t5Fails}/5");

    // Clean exit
    dev.Write(LiveFrameProtocol.BuildExitFrame());
    var exitAck = LiveFrameProtocol.ParseAck(dev.Read(256));
    Console.WriteLine($"Exit ACK: {exitAck.Kind} {exitAck.Reason}");
    return (failures + t3Fails + t4Fails + t5Fails) == 0 ? 0 : 1;
}

static int CmdTestPattern(string[] rest)
{
    int seconds = int.TryParse(GetOpt(rest, "--seconds"), out int s) ? Math.Clamp(s, 1, 60) : 3;
    int fps = int.TryParse(GetOpt(rest, "--fps"), out int f) ? Math.Clamp(f, 1, 60) : 30;
    string mode = (GetOpt(rest, "--mode") ?? "dirty").Trim().ToLowerInvariant();
    bool fullAnim = mode == "full";
    bool dither = !rest.Contains("--no-dither");
    string? serial = GetOpt(rest, "--serial");

    const int w = 320;
    const int h = 240;

    using var session = new UsbDisplaySession(serial, msg => Console.WriteLine($"[USB] {msg}"));
    if (!session.Open())
    {
        Console.Error.WriteLine("Failed to open USB display.");
        return 1;
    }

    var info = session.QueryInfo();
    Console.WriteLine($"Target: {info.Hw} ({info.Width}x{info.Height}) SN={info.Serial}, mode={mode}, duration={seconds}s, targetFps={fps}, dither={dither}");

    byte[] staticBg = new byte[w * h * 4];
    for (int y = 0; y < h; y++)
    {
        int rowOff = y * w * 4;
        for (int x = 0; x < w; x++)
        {
            int o = rowOff + x * 4;
            staticBg[o] = (byte)(35 + (x * 90 / w));
            staticBg[o + 1] = (byte)(20 + (y * 70 / h));
            staticBg[o + 2] = (byte)(50 + ((x + y) * 80 / (w + h)));
            staticBg[o + 3] = 255;
        }
    }

    byte[] bgra = new byte[w * h * 4];
    byte[] rgb565 = new byte[w * h * 2];

    var totalClock = Stopwatch.StartNew();
    var frameClock = Stopwatch.StartNew();
    double frameIntervalMs = 1000.0 / fps;
    int frameIdx = 0;

    while (totalClock.Elapsed.TotalSeconds < seconds)
    {
        double t = totalClock.Elapsed.TotalSeconds;
        int barX = (int)((Math.Sin(t * 2.4) * 0.5 + 0.5) * (w - 48));
        int progX = (int)((t / seconds) * (w - 40)) + 20;

        if (fullAnim)
        {
            for (int y = 0; y < h; y++)
            {
                int rowOff = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int o = rowOff + x * 4;
                    byte r = (byte)Math.Clamp((x * 255 / w + Math.Sin(t * 1.5) * 40 + 40) * 0.8, 0, 255);
                    byte g = (byte)Math.Clamp((y * 255 / h + Math.Cos(t * 1.1) * 40 + 40) * 0.8, 0, 255);
                    byte b = (byte)Math.Clamp(128 + 100 * Math.Sin((x + y) * 0.02 + t * 2.2), 0, 255);
                    if (x >= barX && x < barX + 48 && y >= 96 && y < 144)
                    {
                        r = 255; g = 255; b = 255;
                    }
                    bgra[o] = b;
                    bgra[o + 1] = g;
                    bgra[o + 2] = r;
                    bgra[o + 3] = 255;
                }
            }
        }
        else
        {
            // Realistic lyrics-stage pattern: static blurred gradient bg + moving lyric highlight bar + bottom progress bar
            Buffer.BlockCopy(staticBg, 0, bgra, 0, staticBg.Length);
            for (int y = 104; y < 132; y++)
            {
                int rowOff = y * w * 4;
                for (int x = barX; x < barX + 48; x++)
                {
                    int o = rowOff + x * 4;
                    bgra[o] = 255;
                    bgra[o + 1] = 255;
                    bgra[o + 2] = 255;
                    bgra[o + 3] = 255;
                }
            }
            for (int y = 220; y < 226; y++)
            {
                int rowOff = y * w * 4;
                for (int x = 20; x < progX; x++)
                {
                    int o = rowOff + x * 4;
                    bgra[o] = 230;
                    bgra[o + 1] = 230;
                    bgra[o + 2] = 255;
                    bgra[o + 3] = 255;
                }
            }
        }

        LiveFrameProtocol.Bgra32ToRgb565Be(bgra, rgb565, w, h, dither);
        var res = session.SendFrameWithResult(rgb565, w, h);
        frameIdx++;

        if (frameIdx <= 10 || res.AckKind is not ("ok" or "skip"))
        {
            Console.WriteLine($"  frame #{frameIdx,3}: mode={res.Mode} rects={res.RectCount} bytes={res.Bytes,6} write={res.WriteMs,6:F1}ms ack={res.AckMs,6:F1}ms kind={res.AckKind} {res.AckReason}");
        }

        double targetElapsed = frameIdx * frameIntervalMs;
        double sleepMs = targetElapsed - frameClock.Elapsed.TotalMilliseconds;
        if (sleepMs > 1)
        {
            Thread.Sleep((int)sleepMs);
        }
    }

    double elapsed = totalClock.Elapsed.TotalSeconds;
    var stats = session.GetStats();
    Console.WriteLine($"Finished: frames={frameIdx}, elapsed={elapsed:F2}s, effectiveFps={frameIdx / elapsed:F1}");
    Console.WriteLine($"Stats: sent={stats.FramesSent}, skipped={stats.FramesSkipped}, failed={stats.FramesFailed}, avgWrite={stats.AvgWriteMs:F2}ms, avgAck={stats.AvgAckMs:F2}ms, avgBytes={stats.AvgBytesPerFrame:F0}B");
    return stats.FramesFailed == 0 ? 0 : 1;
}

static int CmdRun(string[] rest)
{
    bool restart = !rest.Contains("--no-restart");
    bool detach = rest.Contains("--detach");
    string configPath = Path.GetFullPath(GetOpt(rest, "--config") ?? FindDefaultConfigPath());
    var cfg = StageConfig.Load(configPath);

    string? vs = GetOpt(rest, "--virtual-size");
    if (!string.IsNullOrEmpty(vs))
    {
        string[] parts = vs.ToLowerInvariant().Split('x');
        if (parts.Length == 2 && int.TryParse(parts[0], out int vw) && int.TryParse(parts[1], out int vh))
        {
            cfg.VirtualWidth = vw;
            cfg.VirtualHeight = vh;
        }
        else
        {
            throw new ArgumentException($"Invalid --virtual-size '{vs}', expected WxH (e.g., 640x480).");
        }
    }

    if (int.TryParse(GetOpt(rest, "--fps"), out int fps)) cfg.TargetFps = fps;
    if (byte.TryParse(GetOpt(rest, "--brightness"), out byte br)) cfg.Brightness = br;
    if (byte.TryParse(GetOpt(rest, "--rotation"), out byte rot)) cfg.Rotation = rot;
    if (rest.Contains("--no-dither")) cfg.EnableDithering = false;
    if (rest.Contains("--show-logo")) cfg.HideLogo = false;
    if (rest.Contains("--hide-playback-info")) cfg.ShowPlaybackInfo = false;
    if (double.TryParse(GetOpt(rest, "--lyrics-scale"), System.Globalization.CultureInfo.InvariantCulture, out double ls)) cfg.LyricsScale = ls;
    if (double.TryParse(GetOpt(rest, "--playback-info-scale"), System.Globalization.CultureInfo.InvariantCulture, out double pis)) cfg.PlaybackInfoScale = pis;
    string? hostMode = GetOpt(rest, "--host-mode");
    if (!string.IsNullOrEmpty(hostMode)) cfg.HostWindowMode = hostMode;
    string? captureMode = GetOpt(rest, "--capture-mode");
    if (!string.IsNullOrEmpty(captureMode)) cfg.CaptureMode = captureMode;
    string? serial = GetOpt(rest, "--serial");
    if (!string.IsNullOrEmpty(serial)) cfg.DeviceSerial = serial;

    cfg.Save(configPath);

    if (!File.Exists(cfg.LyricifyExePath))
    {
        throw new FileNotFoundException($"Lyricify executable not found: {cfg.LyricifyExePath}");
    }

    string hookDll = ResolveHookDllPath();
    if (!File.Exists(hookDll))
    {
        throw new FileNotFoundException($"Hook DLL not found: {hookDll}. Build the solution first.");
    }

    bool hookAlive = ControlProtocol.IsServerAvailable(300);
    if (hookAlive && !restart)
    {
        Console.WriteLine("Hook is already running inside Lyricify Lite. Sending 'start'...");
        return SendSimple("start");
    }

    var existing = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(cfg.LyricifyExePath));
    if (existing.Length > 0)
    {
        if (!restart)
        {
            Console.Error.WriteLine($"Lyricify Lite is already running (PID {existing[0].Id}) without hook. Pass --restart to relaunch it with the hook attached.");
            foreach (var p in existing) p.Dispose();
            return 1;
        }

        Console.WriteLine($"Stopping existing Lyricify Lite ({existing.Length} process(es))...");
        foreach (var p in existing)
        {
            try
            {
                if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow();
                if (!p.WaitForExit(3000)) p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
            }
            catch { }
            finally { p.Dispose(); }
        }
        Thread.Sleep(500);
    }

    string workDir = Path.GetDirectoryName(Path.GetFullPath(cfg.LyricifyExePath))!;
    var psi = new ProcessStartInfo
    {
        FileName = cfg.LyricifyExePath,
        WorkingDirectory = workDir,
        UseShellExecute = false,
    };
    psi.Environment["DOTNET_STARTUP_HOOKS"] = hookDll;
    psi.Environment["JIADIAN_LYRICIFY_CONFIG"] = configPath;

    Console.WriteLine($"Launching Lyricify Lite with hook: {hookDll}");
    Console.WriteLine($"Config: {configPath} (virtual={cfg.VirtualWidth}x{cfg.VirtualHeight}, output={cfg.Width}x{cfg.Height}, fps={cfg.TargetFps}, mode={cfg.HostWindowMode}, capture={cfg.CaptureMode}, hideLogo={cfg.HideLogo}, showPlaybackInfo={cfg.ShowPlaybackInfo}, lyricsScale={cfg.LyricsScale:F2}, playbackInfoScale={cfg.PlaybackInfoScale:F2}, dither={cfg.EnableDithering})");

    using var proc = Process.Start(psi) ?? throw new IOException("Failed to start Lyricify Lite.");
    Console.WriteLine($"Started Lyricify Lite (PID {proc.Id}). Waiting for hook pipe...");

    var wait = Stopwatch.StartNew();
    bool ready = false;
    while (wait.Elapsed.TotalSeconds < 20)
    {
        if (proc.HasExited)
        {
            Console.Error.WriteLine($"Lyricify Lite exited prematurely with code {proc.ExitCode}. Check log: {cfg.LogPath}");
            return 1;
        }
        if (ControlProtocol.IsServerAvailable(300))
        {
            ready = true;
            break;
        }
        Thread.Sleep(300);
    }

    if (!ready)
    {
        Console.Error.WriteLine($"Timed out waiting for hook control pipe. Check log: {cfg.LogPath}");
        return 1;
    }

    var stResp = ControlProtocol.Send(new ControlRequest { Cmd = "status" });
    Console.WriteLine($"Hook online: ok={stResp.Ok}, msg={stResp.Message}");
    if (stResp.Data.HasValue)
    {
        Console.WriteLine(stResp.Data.Value.GetRawText());
    }

    if (detach)
    {
        return 0;
    }

    Console.WriteLine("Streaming active. Press Ctrl+C to stop pushing to USB (Lyricify Lite stays open)...");
    bool stopping = false;
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stopping = true;
    };

    while (!stopping && !proc.HasExited)
    {
        Thread.Sleep(2000);
        if (stopping || proc.HasExited) break;
        try
        {
            var r = ControlProtocol.Send(new ControlRequest { Cmd = "status" }, 1000, 3000);
            if (r.Ok && r.Data.HasValue)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {r.Data.Value.GetRawText()}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] status check failed: {ex.Message}");
        }
    }

    if (stopping && !proc.HasExited)
    {
        Console.WriteLine("Sending stop command to hook...");
        try
        {
            var r = ControlProtocol.Send(new ControlRequest { Cmd = "stop" }, 1500, 5000);
            Console.WriteLine($"Stop response: ok={r.Ok}, msg={r.Message}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Stop warning: {ex.Message}");
        }
    }

    return 0;
}

static int SendSimple(string cmd)
{
    var resp = ControlProtocol.Send(new ControlRequest { Cmd = cmd });
    Console.WriteLine(JsonSerializer.Serialize(resp, new JsonSerializerOptions { WriteIndented = true }));
    return resp.Ok ? 0 : 1;
}

static int CmdSnapshot(string[] rest)
{
    if (rest.Length == 0)
    {
        Console.Error.WriteLine("Usage: snapshot <out.png>");
        return 1;
    }
    string outPath = Path.GetFullPath(rest[0]);
    var resp = ControlProtocol.Send(new ControlRequest { Cmd = "snapshot", Path = outPath });
    Console.WriteLine(JsonSerializer.Serialize(resp, new JsonSerializerOptions { WriteIndented = true }));
    return resp.Ok ? 0 : 1;
}

static int CmdIntValue(string cmd, string[] rest, int min, int max)
{
    if (rest.Length == 0 || !int.TryParse(rest[0], out int val) || val < min || val > max)
    {
        Console.Error.WriteLine($"Usage: {cmd} <{min}..{max}>");
        return 1;
    }
    var resp = ControlProtocol.Send(new ControlRequest { Cmd = cmd, Value = val });
    Console.WriteLine(JsonSerializer.Serialize(resp, new JsonSerializerOptions { WriteIndented = true }));
    return resp.Ok ? 0 : 1;
}

static string? GetOpt(string[] args, string name)
{
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
        {
            return args[i + 1];
        }
    }
    return null;
}

static string FindDefaultConfigPath()
{
    string cwdCandidate = Path.Combine(Environment.CurrentDirectory, "config.json");
    if (File.Exists(cwdCandidate)) return cwdCandidate;

    string baseDir = AppContext.BaseDirectory;
    string exeCandidate = Path.Combine(baseDir, "config.json");
    if (File.Exists(exeCandidate)) return exeCandidate;

    var dir = new DirectoryInfo(baseDir);
    while (dir is not null)
    {
        string cand = Path.Combine(dir.FullName, "config.json");
        if (File.Exists(cand)) return cand;
        dir = dir.Parent;
    }

    return exeCandidate;
}

static string ResolveHookDllPath()
{
    using Stream? resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("JiadianLyricify.Hook.dll");
    if (resStream is not null)
    {
        using var ms = new MemoryStream();
        resStream.CopyTo(ms);
        byte[] dllBytes = ms.ToArray();
        string hash8 = Convert.ToHexString(SHA256.HashData(dllBytes))[..8].ToLowerInvariant();

        string hookDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "jiadian-lyricify",
            "hook");
        Directory.CreateDirectory(hookDir);

        string targetName = $"JiadianLyricify.Hook.{hash8}.dll";
        string targetPath = Path.Combine(hookDir, targetName);

        bool needWrite = !File.Exists(targetPath) || new FileInfo(targetPath).Length != dllBytes.Length;
        if (needWrite)
        {
            string tempPath = targetPath + $".tmp.{Environment.ProcessId}";
            File.WriteAllBytes(tempPath, dllBytes);
            File.Move(tempPath, targetPath, overwrite: true);
        }

        // Best-effort cleanup of older extracted hook DLLs
        try
        {
            foreach (string old in Directory.EnumerateFiles(hookDir, "JiadianLyricify.Hook.*.dll"))
            {
                if (!string.Equals(Path.GetFileName(old), targetName, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(old); } catch { }
                }
            }
        }
        catch { }

        return targetPath;
    }

    string baseDir = AppContext.BaseDirectory;
    string sibling = Path.Combine(baseDir, "JiadianLyricify.Hook.dll");
    if (File.Exists(sibling)) return sibling;

    // Dev layout: src/JiadianLyricify.Launcher/bin/<Config>/net8.0-windows -> src/JiadianLyricify.Hook/bin/<Config>/net8.0-windows
    string configName = baseDir.Contains("Debug", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
    var dir = new DirectoryInfo(baseDir);
    while (dir is not null)
    {
        string cand = Path.Combine(dir.FullName, "src", "JiadianLyricify.Hook", "bin", configName, "net8.0-windows", "JiadianLyricify.Hook.dll");
        if (File.Exists(cand)) return cand;
        dir = dir.Parent;
    }

    return sibling;
}
