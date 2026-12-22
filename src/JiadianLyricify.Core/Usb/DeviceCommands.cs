using System.Text;

namespace JiadianLyricify.Core.Usb;

public sealed record DeviceInfo(
    string? Serial,
    string JedRaw,
    string PongRaw,
    string StaRaw,
    string FlashId,
    string? FlashModel,
    int? FlashMbit,
    int? AnimMb,
    int? Frames,
    int? Width,
    int? Height,
    string[] Caps,
    string Hw,
    int? Millivolts,
    int Brightness,
    int ScreenOff,
    int Rotation,
    int FollowOff);

public static class DeviceCommands
{
    private static string? FlashModel(string id) => id switch
    {
        "856017" => "Puya P25Q64 (8 MB)",
        "684019" => "博雅 BY25Q256 (32 MB)",
        _ => null,
    };

    public static string CmdMatching(WinUsbDevice dev, ReadOnlySpan<byte> frame, string prefix, Action<string>? onWarn = null)
    {
        dev.Write(frame);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            byte[]? bytes = dev.Read(256) ?? throw new TimeoutException($"Timed out waiting for {prefix} response.");
            string text = Encoding.UTF8.GetString(bytes).Trim('\0', ' ', '\t', '\r', '\n');
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                return text;
            }

            onWarn?.Invoke($"Discarding unexpected response (waiting for {prefix}): {text}");
        }

        throw new IOException($"Received 4 unexpected responses while waiting for {prefix}.");
    }

    public static int[] ParseDisplayState(string ack)
    {
        if (!ack.StartsWith("STA,", StringComparison.Ordinal))
        {
            throw new FormatException($"Unexpected STA response: {ack}");
        }

        string[] fields = ack[4..].Split(',');
        if (fields.Length != 4)
        {
            throw new FormatException($"Invalid STA field count (expected 4, got {fields.Length}): {ack}");
        }

        int[] values = new int[4];
        (int Min, int Max)[] limits = [(0, 255), (0, 1), (0, 3), (0, 1)];
        for (int i = 0; i < 4; i++)
        {
            if (!int.TryParse(fields[i].Trim(), out int val))
            {
                throw new FormatException($"STA field {i + 1} is not an integer: {ack}");
            }
            if (val < limits[i].Min || val > limits[i].Max)
            {
                throw new ArgumentOutOfRangeException(nameof(ack), $"STA field {i + 1} out of range ({limits[i].Min}..{limits[i].Max}): {ack}");
            }
            values[i] = val;
        }

        return values;
    }

    public static DeviceInfo QueryInfo(WinUsbDevice dev, Action<string>? onWarn = null)
    {
        string jed = CmdMatching(dev, [0xA5, 0x5A, 0x07], "JED", onWarn);
        string pong = CmdMatching(dev, [0xA5, 0x5A, 0x09], "PONG,", onWarn);
        string sta = CmdMatching(dev, [0xA5, 0x5A, 0x08, 0xFC], "STA,", onWarn);

        string[] parts = jed.Split(',');
        int? Num(int idx) => idx < parts.Length && int.TryParse(parts[idx].Trim(), out int v) ? v : null;
        string[] caps = parts.Skip(8).Select(s => s.Trim()).ToArray();
        int? w = Num(6);
        int? h = Num(7);

        string? hwFromCap = caps
            .FirstOrDefault(c => c.StartsWith("HW=", StringComparison.Ordinal))
            ?[3..];

        string hw = !string.IsNullOrEmpty(hwFromCap)
            ? hwFromCap
            : (w, h) switch
            {
                (320, 170) => "V1P",
                (320, 240) => "V2",
                _ => "UNKNOWN",
            };

        string flashId = parts.Length > 1 ? parts[1].Trim() : string.Empty;
        int? mv = pong.StartsWith("PONG,", StringComparison.Ordinal) && int.TryParse(pong[5..].Trim(), out int parsedMv)
            ? parsedMv
            : null;
        int[] sp = ParseDisplayState(sta);

        return new DeviceInfo(
            Serial: dev.Serial,
            JedRaw: jed,
            PongRaw: pong,
            StaRaw: sta,
            FlashId: flashId,
            FlashModel: FlashModel(flashId),
            FlashMbit: Num(2),
            AnimMb: Num(3),
            Frames: Num(5),
            Width: w,
            Height: h,
            Caps: caps,
            Hw: hw,
            Millivolts: mv,
            Brightness: sp[0],
            ScreenOff: sp[1],
            Rotation: sp[2],
            FollowOff: sp[3]);
    }

    public static int[] QueryStatus(WinUsbDevice dev, Action<string>? onWarn = null)
    {
        string sta = CmdMatching(dev, [0xA5, 0x5A, 0x08, 0xFC], "STA,", onWarn);
        return ParseDisplayState(sta);
    }

    public static string SetBrightness(WinUsbDevice dev, byte value, Action<string>? onWarn = null)
    {
        return CmdMatching(dev, [0xA5, 0x5A, 0x08, 0xFF, value], "DSP,", onWarn);
    }

    public static string SetRotation(WinUsbDevice dev, byte value, Action<string>? onWarn = null)
    {
        if (value > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(value), $"Rotation out of range: {value} (allowed 0..3)");
        }
        return CmdMatching(dev, [0xA5, 0x5A, 0x08, 0xFE, value], "ROT,", onWarn);
    }

    public static string SetFollowOff(WinUsbDevice dev, bool on, Action<string>? onWarn = null)
    {
        return CmdMatching(dev, [0xA5, 0x5A, 0x08, 0xFD, (byte)(on ? 1 : 0)], "VSO,", onWarn);
    }
}
