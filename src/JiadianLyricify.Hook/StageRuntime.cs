using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using JiadianLyricify.Core.Config;
using JiadianLyricify.Core.Ipc;
using JiadianLyricify.Core.Usb;

namespace JiadianLyricify.Hook;

internal sealed class StageRuntime
{
    private const string StageTypeName = "Lyricify.Lite.Pages.Lyrics.PageLyricifyLyricsStage";

    private readonly StageConfig _config;
    private readonly object _stateLock = new();
    private UsbDisplaySession? _usbSession;
    private StageHostWindow? _hostWindow;
    private FrameCapturePipeline? _pipeline;
    private CancellationTokenSource? _pipeCts;
    private bool _shutdownHooked;
    private bool _shuttingDown;
    private string _lastStageError = string.Empty;

    public StageRuntime(StageConfig config)
    {
        _config = config;
    }

    public void Bootstrap()
    {
        try
        {
            HookLogger.Info($"Bootstrap started in PID={Environment.ProcessId}, process={Environment.ProcessPath}");
            StartPipeServer();

            Application? app = WaitForWpfApplication(TimeSpan.FromSeconds(30));
            if (app is null)
            {
                HookLogger.Error("Timed out waiting for System.Windows.Application.Current.");
                return;
            }

            HookLogger.Info($"WPF Application detected: {app.GetType().FullName}");
            app.Dispatcher.Invoke(() =>
            {
                if (!_shutdownHooked)
                {
                    _shutdownHooked = true;
                    app.Exit += (_, _) => Shutdown();
                    AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
                }
            });

            // Wait for ApplicationIdle + brief settle so Lyricify's MediaManager/settings finish loading
            app.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(1500);

            Type? stageType = FindStageType(TimeSpan.FromSeconds(15));
            if (stageType is null)
            {
                _lastStageError = $"Type not found: {StageTypeName}";
                HookLogger.Error(_lastStageError);
                return;
            }

            HookLogger.Info($"Found stage type: {stageType.AssemblyQualifiedName}");

            StartStageOnUiThread(app, stageType);
        }
        catch (Exception ex)
        {
            _lastStageError = ex.ToString();
            HookLogger.Error($"Bootstrap failed: {ex}");
        }
    }

    private static Application? WaitForWpfApplication(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var app = Application.Current;
            if (app is not null)
            {
                return app;
            }
            Thread.Sleep(100);
        }
        return null;
    }

    private static Type? FindStageType(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var t = asm.GetType(StageTypeName, throwOnError: false);
                    if (t is not null) return t;
                }
                catch
                {
                    // Ignore dynamic/reflection-only assemblies
                }
            }
            Thread.Sleep(150);
        }
        return null;
    }

    private void StartStageOnUiThread(Application app, Type stageType)
    {
        lock (_stateLock)
        {
            if (_shuttingDown) return;
            if (_pipeline is not null && _pipeline.IsRunning)
            {
                _pipeline.Resume();
                return;
            }
        }

        var usb = new UsbDisplaySession(_config.DeviceSerial, msg => HookLogger.Info($"[USB] {msg}"));
        bool opened = usb.Open();
        if (opened)
        {
            ApplyInitialDeviceSettings(usb);
        }

        app.Dispatcher.Invoke(() =>
        {
            lock (_stateLock)
            {
                if (_shuttingDown)
                {
                    usb.Dispose();
                    return;
                }

                try
                {
                    HookLogger.Info("Instantiating PageLyricifyLyricsStage via Activator.CreateInstance...");
                    object? raw = Activator.CreateInstance(stageType);
                    if (raw is not Page stagePage)
                    {
                        _lastStageError = $"Instance of {stageType.FullName} is not a WPF Page (got {raw?.GetType().FullName ?? "null"}).";
                        HookLogger.Error(_lastStageError);
                        usb.Dispose();
                        return;
                    }

                    var host = new StageHostWindow(_config, stagePage);
                    host.Show();

                    var pipeline = new FrameCapturePipeline(_config, host, usb);
                    pipeline.Start();

                    _usbSession = usb;
                    _hostWindow = host;
                    _pipeline = pipeline;
                    _lastStageError = string.Empty;
                    HookLogger.Info("Stage host and capture pipeline are active.");
                }
                catch (Exception ex)
                {
                    _lastStageError = ex.ToString();
                    HookLogger.Error($"Failed to start stage host on UI thread: {ex}");
                    usb.Dispose();
                }
            }
        });
    }

    private void ApplyInitialDeviceSettings(UsbDisplaySession usb)
    {
        try
        {
            if (_config.Brightness is byte b)
            {
                string ack = usb.SetBrightness(b);
                HookLogger.Info($"Applied initial brightness={b} -> {ack}");
            }
            if (_config.Rotation is byte r)
            {
                string ack = usb.SetRotation(r);
                HookLogger.Info($"Applied initial rotation={r} -> {ack}");
            }
            if (_config.FollowOff is bool f)
            {
                string ack = usb.SetFollowOff(f);
                HookLogger.Info($"Applied initial followOff={f} -> {ack}");
            }
        }
        catch (Exception ex)
        {
            HookLogger.Warn($"Initial device setting warning: {ex.Message}");
        }
    }

    private void StopStage()
    {
        FrameCapturePipeline? pipeline;
        StageHostWindow? host;
        UsbDisplaySession? usb;

        lock (_stateLock)
        {
            pipeline = _pipeline;
            host = _hostWindow;
            usb = _usbSession;
            _pipeline = null;
            _hostWindow = null;
            _usbSession = null;
        }

        if (pipeline is not null)
        {
            try
            {
                var app = Application.Current;
                if (app is not null && !app.Dispatcher.CheckAccess() && !app.Dispatcher.HasShutdownStarted)
                {
                    app.Dispatcher.Invoke(pipeline.Dispose);
                }
                else
                {
                    pipeline.Dispose();
                }
            }
            catch (Exception ex)
            {
                HookLogger.Warn($"StopStage pipeline warning: {ex.Message}");
            }
        }

        if (host is not null)
        {
            try
            {
                var app = Application.Current;
                if (app is not null && !app.Dispatcher.CheckAccess() && !app.Dispatcher.HasShutdownStarted)
                {
                    app.Dispatcher.Invoke(host.DisposeStage);
                }
                else
                {
                    host.DisposeStage();
                }
            }
            catch (Exception ex)
            {
                HookLogger.Warn($"StopStage host warning: {ex.Message}");
            }
        }

        if (usb is not null)
        {
            try
            {
                usb.Dispose();
            }
            catch (Exception ex)
            {
                HookLogger.Warn($"StopStage usb warning: {ex.Message}");
            }
        }
    }

    private void Shutdown()
    {
        lock (_stateLock)
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
        }

        HookLogger.Info("Shutting down StageRuntime...");
        _pipeCts?.Cancel();
        StopStage();
        HookLogger.Info("StageRuntime shutdown complete.");
    }

    private void StartPipeServer()
    {
        _pipeCts = new CancellationTokenSource();
        var ct = _pipeCts.Token;

        var thread = new Thread(() => PipeServerLoop(ct))
        {
            IsBackground = true,
            Name = "JiadianControlPipe",
        };
        thread.Start();
        HookLogger.Info($"Control pipe server listening on \\\\.\\pipe\\{ControlProtocol.PipeName}");
    }

    private void PipeServerLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    ControlProtocol.PipeName,
                    PipeDirection.InOut,
                    4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                server.WaitForConnectionAsync(ct).GetAwaiter().GetResult();

                using var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };

                string? line = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(line)) continue;

                ControlResponse resp;
                try
                {
                    var req = JsonSerializer.Deserialize<ControlRequest>(line, ControlProtocol.JsonOptions);
                    resp = req is null ? ControlResponse.Fail("Invalid request JSON") : HandleRequest(req);
                }
                catch (Exception ex)
                {
                    resp = ControlResponse.Fail(ex.Message);
                }

                string respLine = JsonSerializer.Serialize(resp, ControlProtocol.JsonOptions);
                writer.WriteLine(respLine);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                HookLogger.Warn($"Pipe server error: {ex.Message}");
                Thread.Sleep(200);
            }
        }
    }

    private ControlResponse HandleRequest(ControlRequest req)
    {
        string cmd = (req.Cmd ?? string.Empty).Trim().ToLowerInvariant();
        return cmd switch
        {
            "status" => HandleStatus(),
            "pause" => HandlePause(),
            "resume" => HandleResume(),
            "stop" => HandleStop(),
            "start" => HandleStart(),
            "snapshot" => HandleSnapshot(req.Path),
            "brightness" => HandleBrightness(req.Value),
            "rotation" => HandleRotation(req.Value),
            "follow-off" => HandleFollowOff(req.Value),
            _ => ControlResponse.Fail($"Unknown command: {cmd}"),
        };
    }

    private ControlResponse HandleStatus()
    {
        FrameCapturePipeline? p;
        UsbDisplaySession? u;
        lock (_stateLock)
        {
            p = _pipeline;
            u = _usbSession;
        }

        var usbStats = u?.GetStats();
        var data = new
        {
            running = p?.IsRunning ?? false,
            paused = p?.IsPaused ?? false,
            hostWindowMode = _config.HostWindowMode,
            captureMode = p?.CaptureMode ?? _config.CaptureMode,
            hideLogo = _config.HideLogo,
            showPlaybackInfo = _config.ShowPlaybackInfo,
            lyricsScale = _config.LyricsScale,
            playbackInfoScale = _config.PlaybackInfoScale,
            width = _config.Width,
            height = _config.Height,
            virtualWidth = _config.VirtualWidth,
            virtualHeight = _config.VirtualHeight,
            targetFps = _config.TargetFps,
            dithering = _config.EnableDithering,
            capturedFrames = p?.CaptureCount ?? 0,
            nonBlackFrames = p?.NonBlackFrames ?? 0,
            lastCaptureMs = Math.Round(p?.LastCaptureMs ?? 0, 2),
            usbConnected = usbStats?.Connected ?? false,
            serial = usbStats?.Serial,
            framesRendered = usbStats?.FramesRendered ?? 0,
            framesSent = usbStats?.FramesSent ?? 0,
            framesSkipped = usbStats?.FramesSkipped ?? 0,
            framesFailed = usbStats?.FramesFailed ?? 0,
            fps = usbStats?.Fps ?? 0,
            avgWriteMs = usbStats?.AvgWriteMs ?? 0,
            avgAckMs = usbStats?.AvgAckMs ?? 0,
            avgBytesPerFrame = usbStats?.AvgBytesPerFrame ?? 0,
            lastError = !string.IsNullOrEmpty(usbStats?.LastError) ? usbStats.LastError : (string.IsNullOrEmpty(_lastStageError) ? null : _lastStageError),
            logPath = HookLogger.LogPath,
        };
        return ControlResponse.Success("ok", data);
    }

    private ControlResponse HandlePause()
    {
        lock (_stateLock)
        {
            if (_pipeline is null) return ControlResponse.Fail("Stage pipeline not running.");
            _pipeline.Pause();
        }
        return ControlResponse.Success("paused");
    }

    private ControlResponse HandleResume()
    {
        lock (_stateLock)
        {
            if (_pipeline is null) return ControlResponse.Fail("Stage pipeline not running.");
            _pipeline.Resume();
        }
        return ControlResponse.Success("resumed");
    }

    private ControlResponse HandleStop()
    {
        StopStage();
        return ControlResponse.Success("stopped");
    }

    private ControlResponse HandleStart()
    {
        var app = Application.Current;
        if (app is null) return ControlResponse.Fail("WPF Application not ready.");
        Type? stageType = FindStageType(TimeSpan.FromSeconds(3));
        if (stageType is null) return ControlResponse.Fail($"Type not found: {StageTypeName}");
        StartStageOnUiThread(app, stageType);
        return string.IsNullOrEmpty(_lastStageError)
            ? ControlResponse.Success("started")
            : ControlResponse.Fail(_lastStageError);
    }

    private ControlResponse HandleSnapshot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return ControlResponse.Fail("Missing snapshot path.");
        }

        FrameCapturePipeline? p;
        lock (_stateLock)
        {
            p = _pipeline;
        }
        if (p is null)
        {
            return ControlResponse.Fail("Stage pipeline not running.");
        }

        byte[] png = p.CaptureSnapshotPng();
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(full, png);
        return ControlResponse.Success($"saved {full}", new { path = full, bytes = png.Length });
    }

    private ControlResponse HandleBrightness(int? val)
    {
        if (val is null or < 0 or > 255) return ControlResponse.Fail("Brightness must be 0..255.");
        UsbDisplaySession? u;
        lock (_stateLock) u = _usbSession;
        if (u is null) return ControlResponse.Fail("USB session not active.");
        string ack = u.SetBrightness((byte)val.Value);
        return ControlResponse.Success(ack);
    }

    private ControlResponse HandleRotation(int? val)
    {
        if (val is null or < 0 or > 3) return ControlResponse.Fail("Rotation must be 0..3.");
        UsbDisplaySession? u;
        lock (_stateLock) u = _usbSession;
        if (u is null) return ControlResponse.Fail("USB session not active.");
        string ack = u.SetRotation((byte)val.Value);
        return ControlResponse.Success(ack);
    }

    private ControlResponse HandleFollowOff(int? val)
    {
        if (val is null or < 0 or > 1) return ControlResponse.Fail("FollowOff must be 0 or 1.");
        UsbDisplaySession? u;
        lock (_stateLock) u = _usbSession;
        if (u is null) return ControlResponse.Fail("USB session not active.");
        string ack = u.SetFollowOff(val.Value == 1);
        return ControlResponse.Success(ack);
    }
}
