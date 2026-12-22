using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using JiadianLyricify.Core.Config;

namespace JiadianLyricify.Hook;

internal sealed class StageHostWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int DWMWA_CLOAK = 13;
    private const uint LWA_ALPHA = 0x2;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private readonly StageConfig _config;
    private readonly Frame _frame;
    private readonly Page _stagePage;
    private readonly HashSet<UIElement> _hiddenElements = new();
    private readonly HashSet<UIElement> _pinnedElements = new();
    private readonly DependencyPropertyDescriptor? _opacityDescriptor =
        DependencyPropertyDescriptor.FromProperty(UIElement.OpacityProperty, typeof(UIElement));

    private DispatcherTimer? _diagTimer;
    private bool _pinning;
    private bool _lyricsScaled;
    private string? _lastLoggedClientSize;

    public IntPtr Hwnd { get; private set; }
    public Grid CaptureRoot { get; }
    public Page StagePage => _stagePage;

    public StageHostWindow(StageConfig config, Page stagePage)
    {
        _config = config;
        _stagePage = stagePage;

        Title = "JiadianLyricifyStageHost";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        AllowsTransparency = false;
        Background = Brushes.Black;
        Width = config.Width;
        Height = config.Height;

        string mode = config.HostWindowMode.Trim().ToLowerInvariant();
        if (mode is "cloaked" or "layered")
        {
            Left = 0;
            Top = 0;
        }
        else
        {
            Left = -10000;
            Top = -10000;
        }

        _frame = new Frame
        {
            NavigationUIVisibility = NavigationUIVisibility.Hidden,
            JournalOwnership = JournalOwnership.OwnsJournal,
            Background = Brushes.Black,
            Width = config.VirtualWidth,
            Height = config.VirtualHeight,
            Focusable = false,
            IsHitTestVisible = false,
        };

        var virtualHost = new Grid
        {
            Width = config.VirtualWidth,
            Height = config.VirtualHeight,
            Background = Brushes.Black,
            ClipToBounds = true,
        };
        virtualHost.Children.Add(_frame);

        var viewbox = new Viewbox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.Both,
            Child = virtualHost,
        };

        CaptureRoot = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Black,
            ClipToBounds = true,
        };
        RenderOptions.SetBitmapScalingMode(CaptureRoot, BitmapScalingMode.HighQuality);
        TextOptions.SetTextFormattingMode(CaptureRoot, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(CaptureRoot, TextRenderingMode.Auto);
        CaptureRoot.Children.Add(viewbox);

        Content = CaptureRoot;

        SourceInitialized += OnSourceInitialized;
        DpiChanged += OnWindowDpiChanged;
        _stagePage.Loaded += OnStagePageLoaded;
        Loaded += (_, _) =>
        {
            EnsureExactPhysicalSize("WindowLoaded");
            HookLogger.Info($"StageHostWindow loaded (mode={config.HostWindowMode}, physical={config.Width}x{config.Height}, virtual={config.VirtualWidth}x{config.VirtualHeight}, showPlaybackInfo={config.ShowPlaybackInfo}, lyricsScale={config.LyricsScale:F2}, playbackInfoScale={config.PlaybackInfoScale:F2}, hwnd=0x{Hwnd:X}).");
            _frame.Navigate(_stagePage);
            ApplyStageLayoutAndVisibility("WindowLoaded");
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            Hwnd = hwnd;
            if (hwnd == IntPtr.Zero) return;

            string mode = _config.HostWindowMode.Trim().ToLowerInvariant();
            IntPtr exStylePtr = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            long exStyle = exStylePtr.ToInt64();
            exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
            if (mode == "layered")
            {
                exStyle |= WS_EX_LAYERED;
            }
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));

            if (mode == "cloaked")
            {
                int cloak = 1;
                int hr = DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref cloak, sizeof(int));
                HookLogger.Info($"Applied DWMWA_CLOAK=1 (hr=0x{hr:X8}).");
            }
            else if (mode == "layered")
            {
                bool ok = SetLayeredWindowAttributes(hwnd, 0, 1, LWA_ALPHA);
                HookLogger.Info($"Applied SetLayeredWindowAttributes(alpha=1) ok={ok}.");
            }

            EnsureExactPhysicalSize("SourceInitialized");
        }
        catch (Exception ex)
        {
            HookLogger.Warn($"OnSourceInitialized style setup warning: {ex.Message}");
        }
    }

    private void OnWindowDpiChanged(object sender, DpiChangedEventArgs e)
    {
        EnsureExactPhysicalSize("DpiChanged");
    }

    private void EnsureExactPhysicalSize(string reason)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
            Width = _config.Width / scaleX;
            Height = _config.Height / scaleY;

            if (Hwnd != IntPtr.Zero && GetClientRect(Hwnd, out var rc))
            {
                if (rc.Right != _config.Width || rc.Bottom != _config.Height)
                {
                    SetWindowPos(Hwnd, IntPtr.Zero, 0, 0, _config.Width, _config.Height, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
                    GetClientRect(Hwnd, out rc);
                }
                string key = $"{rc.Right}x{rc.Bottom}@{scaleX:F2}x{scaleY:F2}";
                if (key != _lastLoggedClientSize)
                {
                    _lastLoggedClientSize = key;
                    HookLogger.Info($"Physical clientRect={rc.Right}x{rc.Bottom}, dpi={scaleX:F2}x{scaleY:F2} ({reason}).");
                }
            }
        }
        catch (Exception ex)
        {
            HookLogger.Warn($"EnsureExactPhysicalSize ({reason}) warning: {ex.Message}");
        }
    }

    private void OnStagePageLoaded(object sender, RoutedEventArgs e)
    {
        HookLogger.Info("PageLyricifyLyricsStage Loaded event fired.");
        ApplyStageLayoutAndVisibility("StageLoaded");
        LogStageElements("StageLoaded");

        _diagTimer?.Stop();
        _diagTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _diagTimer.Tick += (_, _) =>
        {
            _diagTimer?.Stop();
            ApplyStageLayoutAndVisibility("StageLoaded+1.5s");
            LogStageElements("StageLoaded+1.5s");
        };
        _diagTimer.Start();
    }

    public void ReapplyVisibilityTweaks()
    {
        ApplyStageLayoutAndVisibility("Manual");
    }

    private void ApplyStageLayoutAndVisibility(string reason)
    {
        try
        {
            SetFieldVisibility("GridCloseButton", _config.HideCloseButton, reason);
            SetFieldVisibility("BorderFpsOverlay", _config.HideFpsOverlay, reason);
            SetFieldVisibility("StackPanelLogo", _config.HideLogo, reason);

            var playbackInfo = GetStageElement("GridPlaybackInfo");
            var playbackControls = GetStageElement("GridPlaybackControls");

            if (_config.HidePlaybackControls && playbackControls is not null)
            {
                if (_config.ShowPlaybackInfo && playbackInfo is not null && IsDescendantOf(playbackInfo, playbackControls))
                {
                    HookLogger.Info($"GridPlaybackInfo is inside GridPlaybackControls; hiding only control buttons ({reason}).");
                    foreach (string btnName in new[] { "ImagePlaybackShuffle", "ImagePlaybackPlayPause", "ImagePlaybackRepeat" })
                    {
                        SetFieldVisibility(btnName, hide: true, reason);
                    }
                }
                else
                {
                    SetFieldVisibility("GridPlaybackControls", hide: true, reason);
                }
            }

            if (_config.ShowPlaybackInfo && playbackInfo is not null)
            {
                PinVisibleRecursive(playbackInfo, reason);
                ExpandPlaybackInfoLayout(playbackInfo, reason);
                if (playbackInfo is FrameworkElement piFe && Math.Abs(_config.PlaybackInfoScale - 1.0) > 0.01)
                {
                    piFe.LayoutTransform = new ScaleTransform(_config.PlaybackInfoScale, _config.PlaybackInfoScale);
                    HookLogger.Info($"Applied PlaybackInfoScale={_config.PlaybackInfoScale:F2} to GridPlaybackInfo ({reason}).");
                }
            }
            else if (!_config.ShowPlaybackInfo && playbackInfo is not null)
            {
                SetFieldVisibility("GridPlaybackInfo", hide: true, reason);
            }

            ApplyLyricsScale(reason);
        }
        catch (Exception ex)
        {
            HookLogger.Warn($"ApplyStageLayoutAndVisibility ({reason}) failed: {ex.Message}");
        }
    }

    private void ExpandPlaybackInfoLayout(UIElement playbackInfo, string reason)
    {
        if (playbackInfo is not FrameworkElement piFe) return;

        piFe.Margin = new Thickness(24, 0, 24, 24);
        piFe.HorizontalAlignment = HorizontalAlignment.Left;
        piFe.MaxWidth = Math.Max(120, _config.VirtualWidth - 48);

        if (VisualTreeHelper.GetParent(piFe) is Grid parentGrid && parentGrid.ColumnDefinitions.Count > 1)
        {
            Grid.SetColumn(piFe, 0);
            Grid.SetColumnSpan(piFe, parentGrid.ColumnDefinitions.Count);
        }

        // Remove narrow MaxWidth constraints on title/artist text blocks and their parent panel
        foreach (string name in new[] { "TextBlockPlaybackTrackName", "TextBlockPlaybackArtist" })
        {
            if (GetStageElement(name) is TextBlock tb)
            {
                tb.MaxWidth = double.PositiveInfinity;
                if (VisualTreeHelper.GetParent(tb) is FrameworkElement parentPanel)
                {
                    parentPanel.MaxWidth = double.PositiveInfinity;
                    parentPanel.Width = double.NaN;
                }
            }
        }

        HookLogger.Info($"Expanded GridPlaybackInfo layout: margin={piFe.Margin}, maxWidth={piFe.MaxWidth:F0} ({reason}).");
    }

    private void ApplyLyricsScale(string reason)
    {
        var lyricsEl = GetStageElement("GridLyricsStage");
        if (lyricsEl is not FrameworkElement lyricsFe) return;

        double targetBottom = _config.ShowPlaybackInfo ? 96 : 24;
        lyricsFe.Margin = new Thickness(24, 16, 24, targetBottom);
        if (!_lyricsScaled || Math.Abs(_config.LyricsScale - 1.0) > 0.01)
        {
            lyricsFe.LayoutTransform = new ScaleTransform(_config.LyricsScale, _config.LyricsScale);
            _lyricsScaled = true;
            HookLogger.Info($"Applied LyricsScale={_config.LyricsScale:F2}, margin={lyricsFe.Margin} to GridLyricsStage ({reason}).");
        }
    }

    private UIElement? GetStageElement(string fieldName)
    {
        var field = _stagePage.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return field?.GetValue(_stagePage) as UIElement;
    }

    private static bool IsDescendantOf(DependencyObject child, DependencyObject potentialAncestor)
    {
        DependencyObject? cur = child;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, potentialAncestor)) return true;
            cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void SetFieldVisibility(string fieldName, bool hide, string reason)
    {
        if (!hide) return;

        var type = _stagePage.GetType();
        var field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field is null)
        {
            HookLogger.Warn($"Field '{fieldName}' not found on {type.FullName} ({reason}).");
            return;
        }

        if (field.GetValue(_stagePage) is UIElement element)
        {
            EnforceCollapsed(element);
            if (_hiddenElements.Add(element))
            {
                element.IsVisibleChanged += OnHiddenElementVisibleChanged;
                HookLogger.Info($"Persistently collapsed '{fieldName}' ({reason}).");
            }
        }
        else
        {
            HookLogger.Info($"Field '{fieldName}' is currently null ({reason}).");
        }
    }

    private void PinVisibleRecursive(UIElement element, string reason)
    {
        DependencyObject? cur = element;
        while (cur is not null && !ReferenceEquals(cur, _stagePage))
        {
            if (cur is UIElement ui && !_hiddenElements.Contains(ui))
            {
                EnforceVisible(ui);
                if (_pinnedElements.Add(ui))
                {
                    ui.IsVisibleChanged += OnPinnedElementVisibleChanged;
                    _opacityDescriptor?.AddValueChanged(ui, OnPinnedElementOpacityChanged);
                    string name = (ui as FrameworkElement)?.Name ?? string.Empty;
                    HookLogger.Info($"Persistently pinned visible '{ui.GetType().Name}' (name='{name}') ({reason}).");
                }
            }
            cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
        }
    }

    private void EnforceVisible(UIElement element)
    {
        if (_pinning) return;
        _pinning = true;
        try
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.BeginAnimation(UIElement.VisibilityProperty, null);
            if (element.Visibility != Visibility.Visible)
            {
                element.Visibility = Visibility.Visible;
            }
            if (element.Opacity < 0.999)
            {
                element.Opacity = 1.0;
            }
            if (element.RenderTransform is TranslateTransform tt && (Math.Abs(tt.X) > 20 || Math.Abs(tt.Y) > 20))
            {
                element.BeginAnimation(UIElement.RenderTransformProperty, null);
                element.RenderTransform = Transform.Identity;
            }
        }
        finally
        {
            _pinning = false;
        }
    }

    private static void EnforceCollapsed(UIElement element)
    {
        if (element.Visibility != Visibility.Collapsed)
        {
            element.Visibility = Visibility.Collapsed;
        }
        if (element.Opacity != 0)
        {
            element.Opacity = 0;
        }
        if (element.IsHitTestVisible)
        {
            element.IsHitTestVisible = false;
        }
    }

    private void OnHiddenElementVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is UIElement element && element.Visibility != Visibility.Collapsed)
        {
            EnforceCollapsed(element);
        }
    }

    private void OnPinnedElementVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is UIElement element && element.Visibility != Visibility.Visible)
        {
            EnforceVisible(element);
        }
    }

    private void OnPinnedElementOpacityChanged(object? sender, EventArgs e)
    {
        if (sender is UIElement element && element.Opacity < 0.999)
        {
            EnforceVisible(element);
        }
    }

    private void LogStageElements(string reason)
    {
        foreach (string name in new[]
        {
            "GridPlaybackInfo",
            "GridPlaybackControls",
            "GridLyricsStage",
            "ProgressBar",
            "TextBlockPlaybackTrackName",
            "TextBlockPlaybackArtist",
            "WebImagePlaybackAlbum"
        })
        {
            var el = GetStageElement(name);
            if (el is null)
            {
                HookLogger.Info($"[Diag:{reason}] {name} = null");
                continue;
            }
            string size = el is FrameworkElement fe ? $"{fe.ActualWidth:F0}x{fe.ActualHeight:F0} maxW={(double.IsInfinity(fe.MaxWidth) ? "inf" : fe.MaxWidth.ToString("F0"))} margin=({fe.Margin})" : "n/a";
            DependencyObject? parent = VisualTreeHelper.GetParent(el) ?? LogicalTreeHelper.GetParent(el);
            string parentInfo = parent is Grid pg
                ? $"Grid('{pg.Name}', cols={pg.ColumnDefinitions.Count})"
                : parent is FrameworkElement pfe ? $"{pfe.GetType().Name}('{pfe.Name}')" : (parent?.GetType().Name ?? "null");
            string extra = el is TextBlock tb ? $" text=\"{tb.Text}\"" : string.Empty;
            string rt = el.RenderTransform?.GetType().Name ?? "null";
            HookLogger.Info($"[Diag:{reason}] {name}: vis={el.Visibility} op={el.Opacity:F2} size={size} rt={rt} parent={parentInfo}{extra}");
        }
    }

    public void DisposeStage()
    {
        try
        {
            _diagTimer?.Stop();
            _diagTimer = null;

            foreach (var el in _hiddenElements)
            {
                el.IsVisibleChanged -= OnHiddenElementVisibleChanged;
            }
            _hiddenElements.Clear();

            foreach (var el in _pinnedElements)
            {
                el.IsVisibleChanged -= OnPinnedElementVisibleChanged;
                _opacityDescriptor?.RemoveValueChanged(el, OnPinnedElementOpacityChanged);
            }
            _pinnedElements.Clear();

            DpiChanged -= OnWindowDpiChanged;
            _stagePage.Loaded -= OnStagePageLoaded;
            var unloaded = _stagePage.GetType().GetMethod("Page_Unloaded", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (unloaded is not null)
            {
                var parms = unloaded.GetParameters();
                if (parms.Length == 2)
                {
                    unloaded.Invoke(_stagePage, [_stagePage, new RoutedEventArgs()]);
                }
                else if (parms.Length == 0)
                {
                    unloaded.Invoke(_stagePage, null);
                }
            }
        }
        catch (Exception ex)
        {
            HookLogger.Warn($"DisposeStage warning: {ex.Message}");
        }

        try
        {
            _frame.Content = null;
            Close();
        }
        catch (Exception ex)
        {
            HookLogger.Warn($"StageHostWindow close warning: {ex.Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
