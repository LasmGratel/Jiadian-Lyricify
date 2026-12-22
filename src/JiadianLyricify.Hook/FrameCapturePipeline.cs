using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using JiadianLyricify.Core.Config;
using JiadianLyricify.Core.Usb;

namespace JiadianLyricify.Hook;

internal sealed class FrameCapturePipeline : IDisposable
{
    private const uint PW_CLIENTONLY = 0x00000001;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    private readonly StageConfig _config;
    private readonly StageHostWindow _hostWindow;
    private readonly UsbDisplaySession _usbSession;
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly double _frameIntervalMs;
    private readonly bool _useGpuCapture;

    private readonly byte[] _bufA;
    private readonly byte[] _bufB;
    private readonly object _bufLock = new();
    private byte[] _writeBuf;
    private byte[] _latestBuf;
    private bool _hasNewFrame;
    private RenderTargetBitmap? _rtb;

    private long _captureCount;
    private long _nonBlackFrames;
    private double _lastCaptureMs;

    private readonly AutoResetEvent _frameReady = new(false);
    private readonly Stopwatch _paceClock = Stopwatch.StartNew();
    private double _nextCaptureMs;
    private Thread? _workerThread;
    private volatile bool _running;
    private volatile bool _paused;
    private bool _disposed;

    public FrameCapturePipeline(StageConfig config, StageHostWindow hostWindow, UsbDisplaySession usbSession)
    {
        _config = config;
        _hostWindow = hostWindow;
        _usbSession = usbSession;
        _width = config.Width;
        _height = config.Height;
        _stride = _width * 4;
        _frameIntervalMs = 1000.0 / Math.Clamp(config.TargetFps, 1, 60);
        _useGpuCapture = !string.Equals(config.CaptureMode, "wpf", StringComparison.OrdinalIgnoreCase);

        _bufA = new byte[_stride * _height];
        _bufB = new byte[_stride * _height];
        _writeBuf = _bufA;
        _latestBuf = _bufB;
    }

    public bool IsRunning => _running;
    public bool IsPaused => _paused;
    public string CaptureMode => _useGpuCapture ? "gpu" : "wpf";
    public long CaptureCount => Interlocked.Read(ref _captureCount);
    public long NonBlackFrames => Interlocked.Read(ref _nonBlackFrames);
    public double LastCaptureMs => Volatile.Read(ref _lastCaptureMs);

    public void Start()
    {
        if (_running || _disposed) return;
        _running = true;
        _paused = false;
        _nextCaptureMs = 0;
        _paceClock.Restart();

        if (_useGpuCapture)
        {
            _workerThread = new Thread(GpuCaptureAndSendLoop)
            {
                IsBackground = true,
                Name = "JiadianGpuCaptureAndUsb",
                Priority = ThreadPriority.AboveNormal,
            };
            _workerThread.Start();
            HookLogger.Info($"FrameCapturePipeline started (mode=gpu PrintWindow, {_width}x{_height} @ {_config.TargetFps}fps, dither={_config.EnableDithering}).");
        }
        else
        {
            _rtb = new RenderTargetBitmap(_width, _height, 96, 96, PixelFormats.Pbgra32);
            _workerThread = new Thread(WpfSenderLoop)
            {
                IsBackground = true,
                Name = "JiadianUsbSender",
                Priority = ThreadPriority.AboveNormal,
            };
            _workerThread.Start();
            CompositionTarget.Rendering += OnCompositionTargetRendering;
            HookLogger.Info($"FrameCapturePipeline started (mode=wpf RenderTargetBitmap, {_width}x{_height} @ {_config.TargetFps}fps, dither={_config.EnableDithering}).");
        }
    }

    public void Pause()
    {
        _paused = true;
        HookLogger.Info("FrameCapturePipeline paused.");
    }

    public void Resume()
    {
        _paused = false;
        _usbSession.ForceFullFrame();
        HookLogger.Info("FrameCapturePipeline resumed.");
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        if (!_useGpuCapture)
        {
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
        }
        _frameReady.Set();

        var t = _workerThread;
        _workerThread = null;
        if (t is not null && t.IsAlive)
        {
            t.Join(2000);
        }

        HookLogger.Info($"FrameCapturePipeline stopped (mode={CaptureMode}, captured={CaptureCount}, nonBlack={NonBlackFrames}).");
    }

    private void GpuCaptureAndSendLoop()
    {
        IntPtr hwnd = _hostWindow.Hwnd;
        if (hwnd == IntPtr.Zero)
        {
            HookLogger.Error("GpuCaptureAndSendLoop: StageHostWindow HWND is zero!");
            return;
        }

        IntPtr memDc = CreateCompatibleDC(IntPtr.Zero);
        if (memDc == IntPtr.Zero)
        {
            HookLogger.Error($"CreateCompatibleDC failed: WinError {Marshal.GetLastWin32Error()}");
            return;
        }

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = _width,
                biHeight = -_height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
                biSizeImage = (uint)(_stride * _height),
            }
        };

        IntPtr hBitmap = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
        if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            HookLogger.Error($"CreateDIBSection failed: WinError {Marshal.GetLastWin32Error()}");
            DeleteDC(memDc);
            return;
        }

        IntPtr oldBitmap = SelectObject(memDc, hBitmap);
        byte[] bgra = new byte[_stride * _height];
        byte[] rgb565 = new byte[_width * _height * 2];
        int failCount = 0;

        try
        {
            var pace = Stopwatch.StartNew();
            double nextTargetMs = 0;

            while (_running)
            {
                if (_paused)
                {
                    Thread.Sleep(50);
                    nextTargetMs = pace.Elapsed.TotalMilliseconds;
                    continue;
                }

                long t0 = Stopwatch.GetTimestamp();
                bool ok = PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT | PW_CLIENTONLY);
                if (!ok)
                {
                    ok = PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT);
                }

                if (!ok)
                {
                    failCount++;
                    if (failCount == 1 || failCount % 30 == 0)
                    {
                        HookLogger.Warn($"PrintWindow failed (#{failCount}): WinError {Marshal.GetLastWin32Error()}");
                    }
                    Thread.Sleep(50);
                    continue;
                }
                failCount = 0;

                Marshal.Copy(bits, bgra, 0, bgra.Length);
                double capMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                Volatile.Write(ref _lastCaptureMs, capMs);

                bool hasColor = LooksNonBlack(bgra);
                if (hasColor)
                {
                    Interlocked.Increment(ref _nonBlackFrames);
                }

                long n = Interlocked.Increment(ref _captureCount);
                if (n == 1 || n == 30 || n % 300 == 0)
                {
                    HookLogger.Info($"[GPU] Captured frame #{n} in {capMs:F2}ms (nonBlack={hasColor}).");
                }

                lock (_bufLock)
                {
                    Buffer.BlockCopy(bgra, 0, _latestBuf, 0, bgra.Length);
                }

                try
                {
                    LiveFrameProtocol.Bgra32ToRgb565Be(bgra, rgb565, _width, _height, _config.EnableDithering);
                    _usbSession.SendFrame(rgb565, _width, _height);
                }
                catch (Exception ex)
                {
                    HookLogger.Warn($"GPU send error: {ex.Message}");
                }

                nextTargetMs += _frameIntervalMs;
                double nowMs = pace.Elapsed.TotalMilliseconds;
                double sleepMs = nextTargetMs - nowMs;
                if (sleepMs > 1.0)
                {
                    Thread.Sleep((int)sleepMs);
                }
                else if (nowMs - nextTargetMs > 100.0)
                {
                    // Reset pacing after a full-frame stall (~193ms) so we don't burst afterwards
                    nextTargetMs = nowMs;
                }
            }
        }
        finally
        {
            SelectObject(memDc, oldBitmap);
            DeleteObject(hBitmap);
            DeleteDC(memDc);
        }
    }

    private void OnCompositionTargetRendering(object? sender, EventArgs e)
    {
        if (!_running || _paused || _rtb is null) return;

        double nowMs = _paceClock.Elapsed.TotalMilliseconds;
        if (nowMs < _nextCaptureMs) return;
        _nextCaptureMs = nowMs + _frameIntervalMs;

        try
        {
            long t0 = Stopwatch.GetTimestamp();
            _rtb.Clear();
            _rtb.Render(_hostWindow.CaptureRoot);
            _rtb.CopyPixels(_writeBuf, _stride, 0);
            double capMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Volatile.Write(ref _lastCaptureMs, capMs);

            bool hasColor = LooksNonBlack(_writeBuf);
            if (hasColor)
            {
                Interlocked.Increment(ref _nonBlackFrames);
            }

            long n = Interlocked.Increment(ref _captureCount);
            if (n == 1 || n == 30)
            {
                HookLogger.Info($"[WPF] Captured frame #{n} in {capMs:F2}ms (nonBlack={hasColor}).");
            }

            lock (_bufLock)
            {
                (_writeBuf, _latestBuf) = (_latestBuf, _writeBuf);
                _hasNewFrame = true;
            }
            _frameReady.Set();
        }
        catch (Exception ex)
        {
            HookLogger.Warn($"WPF frame capture error: {ex.Message}");
        }
    }

    private void WpfSenderLoop()
    {
        byte[] workBgra = new byte[_stride * _height];
        byte[] rgb565 = new byte[_width * _height * 2];

        while (_running)
        {
            _frameReady.WaitOne(100);
            if (!_running) break;

            bool got;
            lock (_bufLock)
            {
                if (_hasNewFrame)
                {
                    Buffer.BlockCopy(_latestBuf, 0, workBgra, 0, workBgra.Length);
                    _hasNewFrame = false;
                    got = true;
                }
                else
                {
                    got = false;
                }
            }

            if (!got || _paused) continue;

            try
            {
                LiveFrameProtocol.Bgra32ToRgb565Be(workBgra, rgb565, _width, _height, _config.EnableDithering);
                _usbSession.SendFrame(rgb565, _width, _height);
            }
            catch (Exception ex)
            {
                HookLogger.Warn($"WpfSenderLoop error: {ex.Message}");
            }
        }
    }

    public byte[] CaptureSnapshotPng()
    {
        byte[] copy = new byte[_stride * _height];
        lock (_bufLock)
        {
            Buffer.BlockCopy(_latestBuf, 0, copy, 0, copy.Length);
        }

        // Use Bgr32 so PNG is always fully opaque even if PrintWindow leaves alpha at 0.
        var fmt = _useGpuCapture ? PixelFormats.Bgr32 : PixelFormats.Pbgra32;
        var bmp = BitmapSource.Create(_width, _height, 96, 96, fmt, null, copy, _stride);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static bool LooksNonBlack(byte[] bgra)
    {
        for (int i = 0; i < bgra.Length; i += 256)
        {
            if (bgra[i] != 0 || bgra[i + 1] != 0 || bgra[i + 2] != 0)
            {
                return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _frameReady.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFO pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
}
