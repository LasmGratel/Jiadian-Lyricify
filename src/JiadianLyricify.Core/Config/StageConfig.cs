using System.Text.Json;
using System.Text.Json.Serialization;

namespace JiadianLyricify.Core.Config;

public sealed class StageConfig
{
    public string LyricifyExePath { get; set; } = @"C:\Users\nanam\AppData\Local\Lyricify Lite\Lyricify Lite.exe";
    public int Width { get; set; } = 320;
    public int Height { get; set; } = 240;
    public int VirtualWidth { get; set; } = 640;
    public int VirtualHeight { get; set; } = 480;
    public int TargetFps { get; set; } = 30;
    public string? DeviceSerial { get; set; }
    public byte? Brightness { get; set; }
    public byte? Rotation { get; set; }
    public bool? FollowOff { get; set; }
    public bool EnableDithering { get; set; } = true;
    public bool HideCloseButton { get; set; } = true;
    public bool HidePlaybackControls { get; set; } = true;
    public bool HideFpsOverlay { get; set; } = true;
    public bool HideLogo { get; set; } = true;
    public bool ShowPlaybackInfo { get; set; } = true;
    public double LyricsScale { get; set; } = 1.45;
    public double PlaybackInfoScale { get; set; } = 1.0;
    public string HostWindowMode { get; set; } = "cloaked";
    public string CaptureMode { get; set; } = "gpu";
    public string LogPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "jiadian-lyricify",
        "hook.log");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public void Normalize()
    {
        if (Width <= 0) Width = 320;
        if (Height <= 0) Height = 240;
        if (VirtualWidth <= 0) VirtualWidth = 640;
        if (VirtualHeight <= 0) VirtualHeight = 480;
        TargetFps = Math.Clamp(TargetFps, 1, 60);
        LyricsScale = double.IsFinite(LyricsScale) ? Math.Clamp(LyricsScale, 0.5, 3.0) : 1.45;
        PlaybackInfoScale = double.IsFinite(PlaybackInfoScale) ? Math.Clamp(PlaybackInfoScale, 0.5, 2.0) : 1.0;
        if (Rotation is > 3) Rotation = null;
        if (string.IsNullOrWhiteSpace(HostWindowMode))
        {
            HostWindowMode = "cloaked";
        }
        else
        {
            string mode = HostWindowMode.Trim().ToLowerInvariant();
            HostWindowMode = mode is "cloaked" or "offscreen" or "layered" ? mode : "cloaked";
        }

        if (string.IsNullOrWhiteSpace(CaptureMode))
        {
            CaptureMode = "gpu";
        }
        else
        {
            CaptureMode = CaptureMode.Trim().ToLowerInvariant() == "wpf" ? "wpf" : "gpu";
        }

        if (string.IsNullOrWhiteSpace(LogPath))
        {
            LogPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "jiadian-lyricify",
                "hook.log");
        }
    }

    public static StageConfig Load(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            string json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<StageConfig>(json, JsonOptions) ?? new StageConfig();
            cfg.Normalize();
            return cfg;
        }

        var fallback = new StageConfig();
        fallback.Normalize();
        return fallback;
    }

    public void Save(string path)
    {
        Normalize();
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(path, json);
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}
