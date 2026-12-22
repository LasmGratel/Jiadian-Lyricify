using JiadianLyricify.Core.Config;
using JiadianLyricify.Hook;

// Global namespace REQUIRED by DOTNET_STARTUP_HOOKS contract.
internal class StartupHook
{
    private static int _initialized;

    public static void Initialize()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }

        try
        {
            string? cfgPath = Environment.GetEnvironmentVariable("JIADIAN_LYRICIFY_CONFIG");
            if (string.IsNullOrWhiteSpace(cfgPath))
            {
                string hookDir = Path.GetDirectoryName(typeof(StartupHook).Assembly.Location) ?? AppContext.BaseDirectory;
                string sibling = Path.Combine(hookDir, "config.json");
                if (File.Exists(sibling))
                {
                    cfgPath = sibling;
                }
            }

            var config = StageConfig.Load(cfgPath);
            HookLogger.Configure(config.LogPath);
            HookLogger.Info($"StartupHook.Initialize() invoked. config={cfgPath ?? "(default)"}");

            var runtime = new StageRuntime(config);
            var bootstrapThread = new Thread(runtime.Bootstrap)
            {
                IsBackground = true,
                Name = "JiadianLyricifyBootstrap",
            };
            bootstrapThread.Start();
        }
        catch (Exception ex)
        {
            HookLogger.Error($"StartupHook.Initialize() error: {ex}");
        }
    }
}
