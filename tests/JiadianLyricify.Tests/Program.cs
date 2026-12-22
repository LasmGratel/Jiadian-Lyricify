using System.Buffers.Binary;
using System.Text;
using JiadianLyricify.Core.Usb;

int passed = 0;
int failed = 0;

void Run(string name, Action test)
{
    try
    {
        test();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

void AssertEq<T>(T actual, T expected, string msg = "")
{
    if (!EqualityComparer<T>.Default.Equals(actual, expected))
    {
        throw new Exception($"{msg} expected={expected}, actual={actual}");
    }
}

void AssertTrue(bool cond, string msg = "")
{
    if (!cond) throw new Exception(string.IsNullOrEmpty(msg) ? "condition was false" : msg);
}

// 1. Bgra32ToRgb565Be exact channel mapping (WPF Pbgra32 is [B, G, R, A]) and big-endian output
Run("Bgra32ToRgb565Be_PureColorsExactBigEndian", () =>
{
    byte[] bgra =
    [
        0,   0,   255, 255, // Red   -> 0xF800
        0,   255, 0,   255, // Green -> 0x07E0
        255, 0,   0,   255, // Blue  -> 0x001F
        255, 255, 255, 255, // White -> 0xFFFF
        0,   0,   0,   255, // Black -> 0x0000
    ];
    byte[] out565 = new byte[5 * 2];
    LiveFrameProtocol.Bgra32ToRgb565Be(bgra, out565, 5, 1, dither: false);

    ushort[] expected = [0xF800, 0x07E0, 0x001F, 0xFFFF, 0x0000];
    for (int i = 0; i < expected.Length; i++)
    {
        ushort actual = BinaryPrimitives.ReadUInt16BigEndian(out565.AsSpan(i * 2, 2));
        AssertEq(actual, expected[i], $"pixel {i}");
    }
});

// 2. Bayer dithering determinism & clamping
Run("Bgra32ToRgb565Be_DitherDeterministicAndClamped", () =>
{
    int w = 16, h = 8;
    byte[] bgra = new byte[w * h * 4];
    for (int y = 0; y < h; y++)
    {
        for (int x = 0; x < w; x++)
        {
            int o = (y * w + x) * 4;
            bgra[o] = (byte)(x * 16);
            bgra[o + 1] = 124;
            bgra[o + 2] = 255;
            bgra[o + 3] = 255;
        }
    }

    byte[] a = new byte[w * h * 2];
    byte[] b = new byte[w * h * 2];
    LiveFrameProtocol.Bgra32ToRgb565Be(bgra, a, w, h, dither: true);
    LiveFrameProtocol.Bgra32ToRgb565Be(bgra, b, w, h, dither: true);
    AssertTrue(a.AsSpan().SequenceEqual(b), "dither output must be deterministic");

    // Verify gradient midtone produces >1 distinct green levels
    var distinctG = new HashSet<int>();
    for (int i = 0; i < w * h; i++)
    {
        ushort v = BinaryPrimitives.ReadUInt16BigEndian(a.AsSpan(i * 2, 2));
        distinctG.Add((v >> 5) & 0x3F);
    }
    AssertTrue(distinctG.Count >= 2, $"expected dithering to vary green levels, got {distinctG.Count}");
});

// 3. Protocol headers
Run("LiveFrameProtocol_HeadersAndExit", () =>
{
    byte[] payload = [0xF8, 0x00, 0x07, 0xE0];
    byte[] full = LiveFrameProtocol.BuildFullFrame(payload);
    AssertEq(full.Length, 12);
    AssertEq(full[0], (byte)0xA5);
    AssertEq(full[1], (byte)0x5A);
    AssertEq(full[2], (byte)0x0B);
    AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(full.AsSpan(3, 4)), (uint)4);
    AssertEq(full[7], (byte)0);
    AssertTrue(full.AsSpan(8).SequenceEqual(payload));

    byte[] reg = LiveFrameProtocol.BuildRegionFrame(10, 20, 2, 1, payload);
    AssertEq(reg.Length, 20);
    AssertEq(reg[7], (byte)1);
    AssertEq(BinaryPrimitives.ReadUInt16LittleEndian(reg.AsSpan(8, 2)), (ushort)10);
    AssertEq(BinaryPrimitives.ReadUInt16LittleEndian(reg.AsSpan(10, 2)), (ushort)20);
    AssertEq(BinaryPrimitives.ReadUInt16LittleEndian(reg.AsSpan(12, 2)), (ushort)2);
    AssertEq(BinaryPrimitives.ReadUInt16LittleEndian(reg.AsSpan(14, 2)), (ushort)1);

    byte[] fullFrame = new byte[4 * 4 * 2];
    var rects = new[] { new DirtyRect(0, 0, 2, 2), new DirtyRect(2, 2, 2, 2) };
    byte[] batch = LiveFrameProtocol.BuildBatchFrame(fullFrame, 4, rects);
    AssertEq(batch[7], (byte)2);
    AssertEq(batch[8], (byte)2);
    AssertEq(BinaryPrimitives.ReadUInt32LittleEndian(batch.AsSpan(3, 4)), (uint)16);
    AssertEq(batch.Length, 9 + 16 + 16);

    byte[] exit = LiveFrameProtocol.BuildExitFrame();
    AssertTrue(exit.AsSpan().SequenceEqual(new byte[] { 0xA5, 0x5A, 0x0B, 0, 0, 0, 0, 0 }));
});

// 4. ParseAck
Run("LiveFrameProtocol_ParseAck", () =>
{
    AssertEq(LiveFrameProtocol.ParseAck(null).Kind, "timeout");
    AssertEq(LiveFrameProtocol.ParseAck(Encoding.ASCII.GetBytes("LIVE,ok\0\0")).Kind, "ok");
    AssertEq(LiveFrameProtocol.ParseAck(Encoding.ASCII.GetBytes("LIVE,exit")).Kind, "exit");
    var err = LiveFrameProtocol.ParseAck(Encoding.ASCII.GetBytes("LIVE,err,overflow"));
    AssertEq(err.Kind, "err");
    AssertEq(err.Reason, "overflow");
    AssertEq(LiveFrameProtocol.ParseAck(Encoding.ASCII.GetBytes("STA,200,0,0,0")).Kind, "other");
});

// 5. DirtyRectDiff suite (matching jiadian-monitor/src-tauri/src/diff.rs tests)
static void Put565(byte[] buf, int w, int x, int y, int r5, int g6, int b5)
{
    int v = ((r5 & 0x1F) << 11) | ((g6 & 0x3F) << 5) | (b5 & 0x1F);
    int o = (y * w + x) * 2;
    buf[o] = (byte)(v >> 8);
    buf[o + 1] = (byte)v;
}

Run("DirtyRectDiff_IdenticalIsEmpty", () =>
{
    byte[] a = new byte[64 * 32 * 2];
    AssertEq(DirtyRectDiff.Compute(a, a, 64, 32).Count, 0);
});

Run("DirtyRectDiff_SparseOneLevelNoiseIgnored", () =>
{
    byte[] a = new byte[64 * 32 * 2];
    byte[] b = (byte[])a.Clone();
    Put565(b, 64, 3, 3, 1, 0, 0);
    AssertEq(DirtyRectDiff.Compute(a, b, 64, 32).Count, 0);
});

Run("DirtyRectDiff_SinglePixelTight", () =>
{
    byte[] a = new byte[64 * 32 * 2];
    byte[] b = (byte[])a.Clone();
    Put565(b, 64, 40, 20, 31, 63, 31);
    var r = DirtyRectDiff.Compute(a, b, 64, 32);
    AssertEq(r.Count, 1);
    AssertEq(r[0], new DirtyRect(40, 20, 1, 1));
});

Run("DirtyRectDiff_BroadSubtleChangeDetected", () =>
{
    byte[] a = new byte[64 * 32 * 2];
    byte[] b = (byte[])a.Clone();
    for (int y = 0; y < 32; y++)
        for (int x = 0; x < 64; x++)
            Put565(b, 64, x, y, 2, 0, 0);
    AssertTrue(DirtyRectDiff.Compute(a, b, 64, 32).Count > 0);
});

Run("DirtyRectDiff_PartialTileSpikeNoHide", () =>
{
    int w = 21, h = 11;
    byte[] prev = new byte[w * h * 2];
    byte[] cur = (byte[])prev.Clone();
    cur[(8 * w + 16) * 2] = 0xFF;
    cur[(10 * w + 20) * 2] = 0xFF;
    var r = DirtyRectDiff.Compute(prev, cur, w, h);
    AssertEq(r.Count, 1);
    AssertEq(r[0], new DirtyRect(16, 8, 5, 3));
});

Run("DirtyRectDiff_MergesMoreThan6Regions", () =>
{
    int w = 320, h = 240;
    byte[] a = new byte[w * h * 2];
    byte[] b = (byte[])a.Clone();
    for (int i = 0; i < 12; i++)
    {
        int px = (i % 4) * 72 + 10;
        int py = (i / 4) * 72 + 10;
        Put565(b, w, px, py, 31, 63, 31);
    }
    var r = DirtyRectDiff.Compute(a, b, w, h);
    AssertTrue(r.Count >= 1 && r.Count <= 6, $"expected 1..6 rects, got {r.Count}");
});

// 6. DeviceCommands.ParseDisplayState
Run("DeviceCommands_ParseDisplayState", () =>
{
    var s = DeviceCommands.ParseDisplayState("STA,200,0,2,1");
    AssertEq(s[0], 200);
    AssertEq(s[1], 0);
    AssertEq(s[2], 2);
    AssertEq(s[3], 1);

    foreach (string bad in new[] { "STA,200,broken,2,1", "STA,200,0,2", "STA,256,0,0,0", "STA,1,0,4,0", "LIVE,exit" })
    {
        bool threw = false;
        try { DeviceCommands.ParseDisplayState(bad); }
        catch { threw = true; }
        AssertTrue(threw, $"expected exception for {bad}");
    }
});

// 7. CommitSentRects only updates pixels inside sent rects
Run("UsbDisplaySession_CommitSentRectsPreservesOutside", () =>
{
    int w = 8, h = 4;
    byte[] prev = new byte[w * h * 2];
    byte[] cur = new byte[w * h * 2];
    for (int i = 0; i < cur.Length; i++) cur[i] = 0xAA;

    UsbDisplaySession.CommitSentRects(prev, cur, w, [new DirtyRect(2, 1, 3, 2)]);

    for (int y = 0; y < h; y++)
    {
        for (int x = 0; x < w; x++)
        {
            int o = (y * w + x) * 2;
            bool inside = x >= 2 && x < 5 && y >= 1 && y < 3;
            byte exp = inside ? (byte)0xAA : (byte)0x00;
            AssertEq(prev[o], exp, $"({x},{y}) hi");
            AssertEq(prev[o + 1], exp, $"({x},{y}) lo");
        }
    }
});

// 8. DirtyRectDiff outputs strictly non-overlapping rects even when merging >6 regions
Run("DirtyRectDiff_DisjointAfterMerge", () =>
{
    int w = 320, h = 240;
    byte[] a = new byte[w * h * 2];
    byte[] b = (byte[])a.Clone();
    // Create 15 scattered blocks including clusters that trigger greedy merge
    for (int i = 0; i < 15; i++)
    {
        int bx = (i * 53) % 290 + 4;
        int by = (i * 37) % 210 + 4;
        for (int dy = 0; dy < 12; dy++)
            for (int dx = 0; dx < 20; dx++)
                Put565(b, w, bx + dx, by + dy, 31, 63, 31);
    }

    var rects = DirtyRectDiff.Compute(a, b, w, h);
    AssertTrue(rects.Count >= 1 && rects.Count <= 6, $"expected 1..6 rects, got {rects.Count}");
    for (int i = 0; i < rects.Count; i++)
    {
        for (int j = i + 1; j < rects.Count; j++)
        {
            var r1 = rects[i];
            var r2 = rects[j];
            bool overlaps = r1.X < r2.X + r2.Width && r2.X < r1.X + r1.Width
                         && r1.Y < r2.Y + r2.Height && r2.Y < r1.Y + r1.Height;
            AssertTrue(!overlaps, $"rects[{i}]={r1} overlaps rects[{j}]={r2}");
        }
    }
});

// 9. Magic bytes A5 5A at 64-byte USB packet boundaries are scrubbed (only Blue LSB flipped)
Run("LiveFrameProtocol_ScrubsMagicAt64ByteBoundaries", () =>
{
    int w = 128, h = 16;
    byte[] payload = new byte[w * h * 2];
    for (int i = 0; i + 1 < payload.Length; i += 2) { payload[i] = 0xA5; payload[i + 1] = 0x5A; }

    byte[] full = LiveFrameProtocol.BuildFullFrame(payload);
    AssertEq(full[0], (byte)0xA5);
    AssertEq(full[1], (byte)0x5A);
    AssertEq(full[2], (byte)0x0B);
    for (int pos = 64; pos + 1 < full.Length; pos += 64)
    {
        AssertTrue(!(full[pos] == 0xA5 && full[pos + 1] == 0x5A), $"mode 0 magic left at offset {pos}");
        AssertEq(full[pos + 1], (byte)0x5B, $"mode 0 expected Blue LSB flip at {pos}");
    }

    byte[] reg = LiveFrameProtocol.BuildRegionFrame(0, 0, (ushort)w, (ushort)h, payload);
    for (int pos = 64; pos + 1 < reg.Length; pos += 64)
    {
        AssertTrue(!(reg[pos] == 0xA5 && reg[pos + 1] == 0x5A), $"mode 1 magic left at offset {pos}");
    }

    // Mode 2 has odd header size (9 + 2*8 = 25), so boundaries fall on odd payload offsets (lo=A5, hi=5A)
    byte[] batch = LiveFrameProtocol.BuildBatchFrame(payload, w, [new DirtyRect(0, 0, 64, 4), new DirtyRect(64, 0, 64, 4)]);
    for (int pos = 64; pos + 1 < batch.Length; pos += 64)
    {
        AssertTrue(!(batch[pos] == 0xA5 && batch[pos + 1] == 0x5A), $"mode 2 magic left at offset {pos}");
    }
});

Console.WriteLine($"Summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
