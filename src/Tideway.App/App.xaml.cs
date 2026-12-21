using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Tideway.App.Services;

namespace Tideway.App;

public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;

    public static TidewayController Controller { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }
    public static Win32TrayIconService? TrayService { get; private set; }

    private static readonly Dictionary<string, BitmapImage> IconBitmapCache = new(StringComparer.OrdinalIgnoreCase);

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLogger.Error("AppDomain", "未捕获后台异常", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLogger.Error("TaskScheduler", "未观察的异步任务异常", args.Exception);
            args.SetObserved();
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppLogger.Info("Lifecycle", "水泽 Naiad 正在启动...");
        _singleInstanceMutex = new Mutex(true, "Naiad_SingleInstance_Mutex_V1", out var createdNew);
        if (!createdNew)
        {
            AppLogger.Warn("Lifecycle", "检测到已有实例运行，当前实例退出");
            Exit();
            return;
        }

        Controller = new TidewayController();
        await Controller.InitializeAsync();

        var isSilentStart = Environment.GetCommandLineArgs()
            .Any(a => string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));

        MainWindowInstance = new MainWindow(Controller);

        TrayService = new Win32TrayIconService(Controller.Localization);
        TrayService.OpenRequested += () => MainWindowInstance?.DispatcherQueue.TryEnqueue(() => MainWindowInstance.RestoreFromTray());
        TrayService.SystemProxyToggled += enabled => _ = Controller.SetSystemProxyAsync(enabled);
        TrayService.ModeSelected += mode => _ = Controller.SetRunModeAsync(mode);
        TrayService.ExitRequested += () => MainWindowInstance?.DispatcherQueue.TryEnqueue(() => ExitApplication());

        if (!isSilentStart)
        {
            MainWindowInstance.Activate();
        }
        else
        {
            MainWindowInstance.HideToTrayAndTrimMemory();
        }
    }

    public static async void ExitApplication()
    {
        try
        {
            MainWindowInstance?.AllowRealClose();
            TrayService?.Dispose();
            if (Controller is not null)
            {
                await Controller.DisposeAsync();
            }
        }
        catch { }
        finally
        {
            Current.Exit();
        }
    }

    public static BitmapImage? LoadBrandIcon(int decodeWidth = 48)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "naiad-256.png");
        return LoadCachedIcon(path, decodeWidth);
    }

    public static BitmapImage? LoadCachedIcon(string? iconPath, int decodeWidth = 32)
    {
        if (string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath)) return null;
        var cacheKey = $"{iconPath}|{decodeWidth}";
        if (IconBitmapCache.TryGetValue(cacheKey, out var cached)) return cached;
        try
        {
            var img = new BitmapImage(new Uri(iconPath)) { DecodePixelWidth = decodeWidth };
            if (IconBitmapCache.Count > 256) IconBitmapCache.Clear();
            IconBitmapCache[cacheKey] = img;
            return img;
        }
        catch
        {
            return null;
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        AppLogger.Error("UIUnhandled", e.Message, e.Exception);
        try
        {
            var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tideway", "logs");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(Path.Combine(logDir, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e.Message}\n{e.Exception}\n\n");
        }
        catch { }
        MainWindowInstance?.ShowToast("操作异常", e.Exception?.Message ?? e.Message, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
        e.Handled = true;
    }
}
