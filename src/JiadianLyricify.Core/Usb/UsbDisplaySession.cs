using System.Diagnostics;
using System.Text.Json;

namespace JiadianLyricify.Core.Usb;

public sealed record UsbStatsSnapshot(
    bool Connected,
    string? Serial,
    long FramesRendered,
    long FramesSent,
    long FramesSkipped,
    long FramesFailed,
    double Fps,
    double AvgWriteMs,
    double AvgAckMs,
    double AvgBytesPerFrame,
    string? LastError);

public sealed record FrameSendResult(
    bool Ok,
    bool Skipped,
    byte Mode,
    int RectCount,
    int Bytes,
    double WriteMs,
    double AckMs,
    string AckKind,
    string? AckReason);

public sealed class UsbDisplaySession : IDisposable
{
    private readonly object _lock = new();
    private readonly string? _preferredSerial;
    private readonly Action<string>? _log;
    private readonly Timer _keepaliveTimer;

    private WinUsbDevice? _dev;
    private string? _serial;
    private string? _leaseId;
    private byte[]? _prevFrame;
    private bool _forceFull = true;
    private bool _inLiveMode;
    private bool _disposed;
    private int _consecutiveFailures;
    private long _nextReconnectTick;
    private int _reconnectAttempt;

    private long _totalRendered;
    private long _totalSent;
    private long _totalSkipped;
    private long _totalFailed;
    private string? _lastError;

    // 10s rolling interval counters
    private readonly Stopwatch _windowClock = Stopwatch.StartNew();
    private long _winFrames;
    private long _winSent;
    private long _winWriteMs;
    private long _winAckMs;
    private long _winBytes;
    private double _lastFps;
    private double _lastAvgWriteMs;
    private double _lastAvgAckMs;
    private double _lastAvgBytes;

    public UsbDisplaySession(string? preferredSerial = null, Action<string>? log = null)
    {
        _preferredSerial = string.IsNullOrWhiteSpace(preferredSerial) ? null : preferredSerial.Trim();
        _log = log;
        _keepaliveTimer = new Timer(OnKeepaliveTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    public bool IsConnected
    {
        get
        {
            lock (_lock) return _dev is not null;
        }
    }

    public string? ConnectedSerial
    {
        get
        {
            lock (_lock) return _serial;
        }
    }

    public void ForceFullFrame()
    {
        lock (_lock)
        {
            _forceFull = true;
            _prevFrame = null;
        }
    }

    public bool Open()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_dev is not null) return true;
            return OpenInternal();
        }
    }

    private bool OpenInternal()
    {
        try
        {
            var probe = HandoffClient.Probe();
            bool guiRunning = probe.Kind == GuiProbeKind.Running;
            bool guiConnected = false;
            bool guiBusy = false;
            string? guiSerial = null;

            using (probe.Status)
            {
                if (probe.Kind == GuiProbeKind.Unreachable)
                {
                    _lastError = probe.Error;
                    _log?.Invoke($"USB probe unreachable: {probe.Error}");
                    return false;
                }

                if (probe.Kind == GuiProbeKind.Running && probe.Status is not null)
                {
                    var root = probe.Status.RootElement;
                    guiConnected = root.TryGetProperty("connected", out var c) && c.ValueKind == JsonValueKind.True;
                    guiBusy = root.TryGetProperty("busy", out var b) && b.ValueKind == JsonValueKind.True;
                    guiSerial = HandoffClient.ExtractSerial(root);
                }
            }

            string? targetSerial = _preferredSerial ?? guiSerial;
            if (string.IsNullOrEmpty(targetSerial))
            {
                targetSerial = WinUsbDevice.ListDevices(1200).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Serial)).Serial;
            }

            if (guiRunning && (guiConnected || guiBusy))
            {
                if (string.IsNullOrEmpty(targetSerial))
                {
                    _lastError = "Official GUI is using a device, but no serial number was reported.";
                    return false;
                }

                string clientId = $"jiadian-lyricify-{Environment.ProcessId}";
                string? leaseId = null;
                var deadline = Stopwatch.StartNew();
                for (int attempt = 0; attempt < 8 && deadline.Elapsed.TotalSeconds < 8; attempt++)
                {
                    try
                    {
                        using var doc = HandoffClient.Start(targetSerial, clientId, 120);
                        if (doc.RootElement.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.False)
                        {
                            _lastError = doc.RootElement.ToString();
                        }
                        else if (doc.RootElement.TryGetProperty("leaseId", out var leaseProp))
                        {
                            leaseId = leaseProp.GetString();
                            break;
                        }
                        else
                        {
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        _lastError = ex.Message;
                    }
                    Thread.Sleep(300 + 400 * attempt);
                }

                if (string.IsNullOrEmpty(leaseId))
                {
                    _log?.Invoke($"USB handoff failed: {_lastError}");
                    return false;
                }

                WinUsbDevice? dev = null;
                var openWait = Stopwatch.StartNew();
                while (openWait.Elapsed.TotalSeconds < 3)
                {
                    try
                    {
                        dev = WinUsbDevice.FindBySerial(targetSerial, 3000);
                        break;
                    }
                    catch (Exception ex)
                    {
                        _lastError = ex.Message;
                        Thread.Sleep(100);
                    }
                }

                if (dev is null)
                {
                    HandoffClient.Finish(leaseId, targetSerial);
                    _log?.Invoke($"USB open after handoff failed, lease returned: {_lastError}");
                    return false;
                }

                _dev = dev;
                _serial = dev.Serial ?? targetSerial;
                _leaseId = leaseId;
                _keepaliveTimer.Change(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
            }
            else
            {
                WinUsbDevice dev = !string.IsNullOrEmpty(targetSerial)
                    ? WinUsbDevice.FindBySerial(targetSerial, 3000)
                    : WinUsbDevice.FindFirst(3000);
                _dev = dev;
                _serial = dev.Serial ?? targetSerial;
                _leaseId = null;
            }

            _prevFrame = null;
            _forceFull = true;
            _consecutiveFailures = 0;
            _reconnectAttempt = 0;
            _lastError = null;
            _log?.Invoke($"USB connected: serial={_serial}, pipeOut=0x{_dev.PipeOut:X2}, pipeIn=0x{_dev.PipeIn:X2}, maxPacket={_dev.MaxPacket}");
            return true;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _log?.Invoke($"USB open failed: {ex.Message}");
            CloseInternal(sendExit: false);
            return false;
        }
    }

    public static void CommitSentRects(byte[] prev, ReadOnlySpan<byte> cur, int strideWidth, IReadOnlyList<DirtyRect> rects)
    {
        for (int i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            int rowBytes = r.Width * 2;
            for (int y = r.Y; y < r.Y + r.Height; y++)
            {
                int off = (y * strideWidth + r.X) * 2;
                cur.Slice(off, rowBytes).CopyTo(prev.AsSpan(off, rowBytes));
            }
        }
    }

    public bool SendFrame(ReadOnlySpan<byte> rgb565, int width, int height) =>
        SendFrameWithResult(rgb565, width, height).Ok;

    public FrameSendResult SendFrameWithResult(ReadOnlySpan<byte> rgb565, int width, int height)
    {
        lock (_lock)
        {
            if (_disposed) return new FrameSendResult(false, false, 0, 0, 0, 0, 0, "disposed", null);
            _totalRendered++;
            _winFrames++;

            if (_dev is null)
            {
                if (Environment.TickCount64 >= _nextReconnectTick)
                {
                    if (!OpenInternal())
                    {
                        _reconnectAttempt = Math.Min(_reconnectAttempt + 1, 4);
                        int backoffMs = Math.Min(500 * (1 << _reconnectAttempt), 5000);
                        _nextReconnectTick = Environment.TickCount64 + backoffMs;
                        return new FrameSendResult(false, false, 0, 0, 0, 0, 0, "disconnected", _lastError);
                    }
                }
                else
                {
                    return new FrameSendResult(false, false, 0, 0, 0, 0, 0, "disconnected", _lastError);
                }
            }

            try
            {
                byte[]? packet;
                byte mode;
                int rectCount;
                List<DirtyRect>? sentRects = null;
                if (_forceFull || _prevFrame is null || _prevFrame.Length != rgb565.Length)
                {
                    packet = LiveFrameProtocol.BuildFullFrame(rgb565);
                    mode = LiveFrameProtocol.ModeFull;
                    rectCount = 1;
                    _forceFull = false;
                }
                else
                {
                    var rects = DirtyRectDiff.Compute(_prevFrame, rgb565, width, height);
                    if (rects.Count == 0)
                    {
                        _totalSkipped++;
                        MaybeRollWindow();
                        return new FrameSendResult(true, true, 0, 0, 0, 0, 0, "skip", null);
                    }

                    if (DirtyRectDiff.ShouldSendFullFrame(rects, width, height))
                    {
                        packet = LiveFrameProtocol.BuildFullFrame(rgb565);
                        mode = LiveFrameProtocol.ModeFull;
                        rectCount = rects.Count;
                    }
                    else if (rects.Count == 1)
                    {
                        var r = rects[0];
                        byte[] payload = LiveFrameProtocol.ExtractRegion565(rgb565, width, r.X, r.Y, r.Width, r.Height);
                        packet = LiveFrameProtocol.BuildRegionFrame((ushort)r.X, (ushort)r.Y, (ushort)r.Width, (ushort)r.Height, payload);
                        mode = LiveFrameProtocol.ModeRegion;
                        rectCount = 1;
                        sentRects = rects;
                    }
                    else
                    {
                        packet = LiveFrameProtocol.BuildBatchFrame(rgb565, width, rects);
                        mode = LiveFrameProtocol.ModeBatch;
                        rectCount = rects.Count;
                        sentRects = rects;
                    }
                }

                _inLiveMode = true;
                long t0 = Stopwatch.GetTimestamp();
                _dev!.Write(packet);
                long t1 = Stopwatch.GetTimestamp();
                byte[]? ackRaw = _dev.Read(256);
                long t2 = Stopwatch.GetTimestamp();

                double writeMs = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
                double ackMs = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
                var ack = LiveFrameProtocol.ParseAck(ackRaw);

                _totalSent++;
                _winSent++;
                _winWriteMs += (long)Math.Round(writeMs);
                _winAckMs += (long)Math.Round(ackMs);
                _winBytes += packet.Length;
                _consecutiveFailures = 0;

                if (ack.Kind == "ok")
                {
                    if (mode == LiveFrameProtocol.ModeFull || _prevFrame is null || _prevFrame.Length != rgb565.Length)
                    {
                        if (_prevFrame is null || _prevFrame.Length != rgb565.Length)
                        {
                            _prevFrame = new byte[rgb565.Length];
                        }
                        rgb565.CopyTo(_prevFrame);
                    }
                    else if (sentRects is not null)
                    {
                        // Only commit pixels inside the rects actually sent to the LCD
                        CommitSentRects(_prevFrame, rgb565, width, sentRects);
                    }
                    _lastError = null;
                }
                else
                {
                    string rectDesc = sentRects is null
                        ? "FULL"
                        : string.Join(";", sentRects.Select(r => $"{r.X},{r.Y},{r.Width}x{r.Height}"));
                    _lastError = $"Unexpected ACK: kind={ack.Kind} ({ack.Reason}) | mode={mode} rects={rectCount} bytes={packet.Length} mod{_dev.MaxPacket}={packet.Length % _dev.MaxPacket} write={writeMs:F1}ms ack={ackMs:F1}ms rectList=[{rectDesc}]";
                    _log?.Invoke(_lastError);

                    // Drain any delayed/shifted ACK and re-sync command parser before next full frame
                    _dev.DrainIn(60, 3000, _log);
                    try
                    {
                        string pong = DeviceCommands.CmdMatching(_dev, [0xA5, 0x5A, 0x09], "PONG,", _log);
                        _log?.Invoke($"USB re-sync probe succeeded: {pong}");
                    }
                    catch (Exception syncEx)
                    {
                        _log?.Invoke($"USB re-sync probe failed ({syncEx.Message}); reopening handle.");
                        CloseInternal(sendExit: false);
                        _nextReconnectTick = Environment.TickCount64 + 500;
                    }

                    _prevFrame = null;
                    _forceFull = true;
                }

                MaybeRollWindow();
                return new FrameSendResult(ack.Kind == "ok", false, mode, rectCount, packet.Length, writeMs, ackMs, ack.Kind, ack.Reason);
            }
            catch (Exception ex)
            {
                _prevFrame = null;
                _forceFull = true;
                _totalFailed++;
                _consecutiveFailures++;
                _lastError = ex.Message;
                _log?.Invoke($"USB send failed (#{_consecutiveFailures}): {ex.Message}");

                if (WinUsbDevice.IsGone(ex.Message) || _consecutiveFailures >= 3)
                {
                    _log?.Invoke("USB link lost; closing handle and scheduling reconnect.");
                    CloseInternal(sendExit: false);
                    _nextReconnectTick = Environment.TickCount64 + 1000;
                }

                MaybeRollWindow();
                return new FrameSendResult(false, false, 0, 0, 0, 0, 0, "error", ex.Message);
            }
        }
    }

    public string SetBrightness(byte value)
    {
        lock (_lock)
        {
            if (_dev is null && !OpenInternal()) throw new IOException($"USB not connected: {_lastError}");
            return DeviceCommands.SetBrightness(_dev!, value, _log);
        }
    }

    public string SetRotation(byte value)
    {
        lock (_lock)
        {
            if (_dev is null && !OpenInternal()) throw new IOException($"USB not connected: {_lastError}");
            string ack = DeviceCommands.SetRotation(_dev!, value, _log);
            _forceFull = true;
            _prevFrame = null;
            return ack;
        }
    }

    public string SetFollowOff(bool on)
    {
        lock (_lock)
        {
            if (_dev is null && !OpenInternal()) throw new IOException($"USB not connected: {_lastError}");
            return DeviceCommands.SetFollowOff(_dev!, on, _log);
        }
    }

    public DeviceInfo QueryInfo()
    {
        lock (_lock)
        {
            if (_dev is null && !OpenInternal()) throw new IOException($"USB not connected: {_lastError}");
            return DeviceCommands.QueryInfo(_dev!, _log);
        }
    }

    public void ExitLiveMode()
    {
        lock (_lock)
        {
            if (_dev is null) return;
            try
            {
                _dev.Write(LiveFrameProtocol.BuildExitFrame());
                byte[]? ackRaw = _dev.Read(256);
                var ack = LiveFrameProtocol.ParseAck(ackRaw);
                _log?.Invoke($"Sent LIVE exit frame (ack={ack.Kind}).");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Failed to send LIVE exit frame: {ex.Message}");
            }
            _prevFrame = null;
            _forceFull = true;
        }
    }

    public UsbStatsSnapshot GetStats()
    {
        lock (_lock)
        {
            MaybeRollWindow();
            return new UsbStatsSnapshot(
                Connected: _dev is not null,
                Serial: _serial,
                FramesRendered: _totalRendered,
                FramesSent: _totalSent,
                FramesSkipped: _totalSkipped,
                FramesFailed: _totalFailed,
                Fps: Math.Round(_lastFps, 1),
                AvgWriteMs: Math.Round(_lastAvgWriteMs, 2),
                AvgAckMs: Math.Round(_lastAvgAckMs, 2),
                AvgBytesPerFrame: Math.Round(_lastAvgBytes, 0),
                LastError: _lastError);
        }
    }

    private void MaybeRollWindow()
    {
        double elapsed = _windowClock.Elapsed.TotalSeconds;
        if (elapsed < 2.0) return;

        _lastFps = _winFrames / elapsed;
        if (_winSent > 0)
        {
            _lastAvgWriteMs = (double)_winWriteMs / _winSent;
            _lastAvgAckMs = (double)_winAckMs / _winSent;
            _lastAvgBytes = (double)_winBytes / _winSent;
        }

        _winFrames = 0;
        _winSent = 0;
        _winWriteMs = 0;
        _winAckMs = 0;
        _winBytes = 0;
        _windowClock.Restart();
    }

    private void OnKeepaliveTick(object? state)
    {
        string? lease;
        string? serial;
        lock (_lock)
        {
            lease = _leaseId;
            serial = _serial;
        }

        if (string.IsNullOrEmpty(lease) || string.IsNullOrEmpty(serial)) return;

        try
        {
            using var doc = HandoffClient.Keepalive(lease, serial);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Handoff keepalive failed: {ex.Message}");
        }
    }

    public void Close(bool sendExit = true)
    {
        lock (_lock)
        {
            CloseInternal(sendExit);
        }
    }

    private void CloseInternal(bool sendExit)
    {
        _keepaliveTimer.Change(Timeout.Infinite, Timeout.Infinite);

        if (sendExit && _inLiveMode && _dev is not null)
        {
            try
            {
                _dev.Write(LiveFrameProtocol.BuildExitFrame());
                byte[]? ackRaw = _dev.Read(256);
                var ack = LiveFrameProtocol.ParseAck(ackRaw);
                _log?.Invoke($"Sent LIVE exit frame (ack={ack.Kind}).");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"LIVE exit frame skipped: {ex.Message}");
            }
        }
        _inLiveMode = false;

        _dev?.Dispose();
        _dev = null;

        string? lease = _leaseId;
        string? serial = _serial;
        _leaseId = null;

        if (!string.IsNullOrEmpty(lease) && !string.IsNullOrEmpty(serial))
        {
            try
            {
                HandoffClient.Finish(lease, serial);
                _log?.Invoke($"Released handoff lease {lease} ({serial}).");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Failed to release handoff lease: {ex.Message}");
            }
        }

        _prevFrame = null;
        _forceFull = true;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CloseInternal(sendExit: true);
        }
        _keepaliveTimer.Dispose();
    }
}
