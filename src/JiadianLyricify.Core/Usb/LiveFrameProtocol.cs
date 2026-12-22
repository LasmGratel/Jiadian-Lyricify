using System.Buffers.Binary;
using System.Text;

namespace JiadianLyricify.Core.Usb;

public readonly record struct DirtyRect(int X, int Y, int Width, int Height);

public readonly record struct LiveAck(string Kind, string? Reason);

public static class LiveFrameProtocol
{
    public const byte Magic0 = 0xA5;
    public const byte Magic1 = 0x5A;
    public const byte Magic2 = 0x0B;

    public const byte ModeFull = 0;
    public const byte ModeRegion = 1;
    public const byte ModeBatch = 2;
    public const byte ModeLz4 = 3;

    public const int BatchMaxRegions = 6;

    // Normalized 4x4 Bayer matrix values centered around 0, mapped to [-0.5, +0.4375].
    // Scaled per channel quantization step: R/B step=8 (+/-4), G step=4 (+/-2).
    private static readonly sbyte[] BayerRb =
    [
        -4,  0, -3,  1,
         2, -2,  3, -1,
        -2,  2, -3,  1,
         4,  0,  3, -1
    ];

    private static readonly sbyte[] BayerG =
    [
        -2,  0, -1,  1,
         1, -1,  2,  0,
        -1,  1, -2,  0,
         2,  0,  1, -1
    ];

    /// <summary>
    /// Converts WPF Pbgra32 ([B, G, R, A]) to big-endian RGB565.
    /// When <paramref name="dither"/> is true, applies deterministic 4x4 Bayer ordered dithering.
    /// </summary>
    public static unsafe void Bgra32ToRgb565Be(
        ReadOnlySpan<byte> bgra,
        Span<byte> rgb565,
        int width,
        int height,
        bool dither)
    {
        int pixelCount = width * height;
        if (bgra.Length < pixelCount * 4)
        {
            throw new ArgumentException($"BGRA buffer too small: {bgra.Length} < {pixelCount * 4}", nameof(bgra));
        }
        if (rgb565.Length < pixelCount * 2)
        {
            throw new ArgumentException($"RGB565 buffer too small: {rgb565.Length} < {pixelCount * 2}", nameof(rgb565));
        }

        fixed (byte* srcBase = bgra)
        fixed (byte* dstBase = rgb565)
        fixed (sbyte* bayerRb = BayerRb)
        fixed (sbyte* bayerG = BayerG)
        {
            if (!dither)
            {
                byte* s = srcBase;
                byte* d = dstBase;
                for (int i = 0; i < pixelCount; i++)
                {
                    int b = s[0];
                    int g = s[1];
                    int r = s[2];
                    int v = ((r & 0xF8) << 8) | ((g & 0xFC) << 3) | (b >> 3);
                    d[0] = (byte)(v >> 8);
                    d[1] = (byte)v;
                    s += 4;
                    d += 2;
                }
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    int rowOffset = (y & 3) << 2;
                    byte* s = srcBase + (y * width * 4);
                    byte* d = dstBase + (y * width * 2);
                    for (int x = 0; x < width; x++)
                    {
                        int idx = rowOffset | (x & 3);
                        int drb = bayerRb[idx];
                        int dg = bayerG[idx];

                        int b = s[0] + drb;
                        int g = s[1] + dg;
                        int r = s[2] + drb;

                        if ((uint)r > 255) r = r < 0 ? 0 : 255;
                        if ((uint)g > 255) g = g < 0 ? 0 : 255;
                        if ((uint)b > 255) b = b < 0 ? 0 : 255;

                        int v = ((r & 0xF8) << 8) | ((g & 0xFC) << 3) | (b >> 3);
                        d[0] = (byte)(v >> 8);
                        d[1] = (byte)v;
                        s += 4;
                        d += 2;
                    }
                }
            }
        }
    }

    public static byte[] BuildFullFrame(ReadOnlySpan<byte> rgb565Payload, int maxPacket = 64)
    {
        var buf = new byte[8 + rgb565Payload.Length];
        buf[0] = Magic0;
        buf[1] = Magic1;
        buf[2] = Magic2;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(3, 4), (uint)rgb565Payload.Length);
        buf[7] = ModeFull;
        rgb565Payload.CopyTo(buf.AsSpan(8));
        ScrubPayloadMagicBoundaries(buf, 8, maxPacket);
        return buf;
    }

    public static byte[] BuildRegionFrame(ushort x, ushort y, ushort w, ushort h, ReadOnlySpan<byte> rgb565Payload, int maxPacket = 64)
    {
        var buf = new byte[16 + rgb565Payload.Length];
        buf[0] = Magic0;
        buf[1] = Magic1;
        buf[2] = Magic2;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(3, 4), (uint)rgb565Payload.Length);
        buf[7] = ModeRegion;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), x);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10, 2), y);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), w);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14, 2), h);
        rgb565Payload.CopyTo(buf.AsSpan(16));
        ScrubPayloadMagicBoundaries(buf, 16, maxPacket);
        return buf;
    }

    public static byte[] BuildBatchFrame(ReadOnlySpan<byte> fullRgb565, int strideWidth, IReadOnlyList<DirtyRect> rects, int maxPacket = 64)
    {
        int n = rects.Count;
        if (n is < 1 or > BatchMaxRegions)
        {
            throw new ArgumentOutOfRangeException(nameof(rects), $"Batch frame supports 1..{BatchMaxRegions} regions, got {n}.");
        }

        int totalPayload = 0;
        for (int i = 0; i < n; i++)
        {
            totalPayload += rects[i].Width * rects[i].Height * 2;
        }

        int headerSize = 9 + n * 8;
        var buf = new byte[headerSize + totalPayload];
        buf[0] = Magic0;
        buf[1] = Magic1;
        buf[2] = Magic2;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(3, 4), (uint)totalPayload);
        buf[7] = ModeBatch;
        buf[8] = (byte)n;

        int descOff = 9;
        for (int i = 0; i < n; i++)
        {
            var r = rects[i];
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(descOff, 2), (ushort)r.X);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(descOff + 2, 2), (ushort)r.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(descOff + 4, 2), (ushort)r.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(descOff + 6, 2), (ushort)r.Height);
            descOff += 8;
        }

        int payOff = headerSize;
        for (int i = 0; i < n; i++)
        {
            var r = rects[i];
            payOff += ExtractRegion565Into(fullRgb565, strideWidth, r.X, r.Y, r.Width, r.Height, buf.AsSpan(payOff));
        }

        ScrubPayloadMagicBoundaries(buf, headerSize, maxPacket);
        return buf;
    }

    /// <summary>
    /// Workaround for 佳点 V2 firmware bug: the USB Bulk OUT handler checks packet[0..2] == A5 5A
    /// on EVERY 64-byte USB packet boundary, even mid-frame inside raw RGB565 pixel payloads!
    /// Flipping only the Blue LSB (imperceptible 1/31) eliminates spurious command hijack,
    /// LIVE,err,bad_mode, 3-second ACK timeouts, and scanline tearing.
    /// </summary>
    public static void ScrubPayloadMagicBoundaries(Span<byte> packet, int payloadOffset, int maxPacket = 64)
    {
        int step = maxPacket >= 8 ? maxPacket : 64;
        int firstBoundary = ((payloadOffset + step - 1) / step) * step;
        for (int pos = firstBoundary; pos + 1 < packet.Length; pos += step)
        {
            if (packet[pos] == Magic0 && packet[pos + 1] == Magic1)
            {
                // Flip the Blue channel LSB (lo byte of RGB565 BE) for minimal perceptual change.
                bool posIsEvenInPayload = ((pos - payloadOffset) & 1) == 0;
                int tweakIdx = posIsEvenInPayload ? pos + 1 : pos;
                packet[tweakIdx] ^= 1;
            }
        }
    }

    public static byte[] BuildExitFrame()
    {
        return [Magic0, Magic1, Magic2, 0, 0, 0, 0, ModeFull];
    }

    public static byte[] ExtractRegion565(ReadOnlySpan<byte> frame, int strideWidth, int x, int y, int w, int h)
    {
        var outBuf = new byte[w * h * 2];
        ExtractRegion565Into(frame, strideWidth, x, y, w, h, outBuf);
        return outBuf;
    }

    public static int ExtractRegion565Into(
        ReadOnlySpan<byte> frame,
        int strideWidth,
        int x,
        int y,
        int w,
        int h,
        Span<byte> dest)
    {
        int rowBytes = w * 2;
        int written = 0;
        for (int yy = y; yy < y + h; yy++)
        {
            int srcOff = (yy * strideWidth + x) * 2;
            frame.Slice(srcOff, rowBytes).CopyTo(dest.Slice(written, rowBytes));
            written += rowBytes;
        }
        return written;
    }

    public static LiveAck ParseAck(ReadOnlySpan<byte> raw, bool timedOut = false)
    {
        if (timedOut || raw.IsEmpty)
        {
            return new LiveAck("timeout", null);
        }

        var chars = new char[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            byte b = raw[i];
            chars[i] = b == 0 ? ' ' : (char)b;
        }

        string text = new string(chars).Trim();
        if (text.Length == 0)
        {
            return new LiveAck("timeout", null);
        }
        if (text.StartsWith("LIVE,ok", StringComparison.Ordinal))
        {
            return new LiveAck("ok", null);
        }
        if (text.StartsWith("LIVE,exit", StringComparison.Ordinal))
        {
            return new LiveAck("exit", null);
        }
        if (text.StartsWith("LIVE,err", StringComparison.Ordinal))
        {
            string[] parts = text.Split(',');
            string reason = parts.Length > 2 ? parts[2] : text;
            return new LiveAck("err", reason);
        }

        return new LiveAck("other", text);
    }

    public static LiveAck ParseAck(byte[]? raw)
    {
        return raw is null ? new LiveAck("timeout", null) : ParseAck(raw.AsSpan(), false);
    }
}
