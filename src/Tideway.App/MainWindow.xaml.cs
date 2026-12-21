using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Tideway.App.Services;
using Tideway.App.Views;
using Tideway.Core.Models;
using Tideway.Core.Services;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace Tideway.App;

public sealed partial class MainWindow : Window
{
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int BaseMinWidthDip = 720;
    private const int BaseMinHeightDip = 500;

    private delegate IntPtr SubclassProcDelegate(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    private readonly TidewayController _controller;
    private readonly SubclassProcDelegate _minSizeSubclassProc;
    private bool _allowRealClose;
    private string _currentPageTag = "dashboard";
    private DateTimeOffset _lastTrayTipUpdate = DateTimeOffset.MinValue;

    public bool IsWindowVisible { get; private set; } = true;

    public MainWindow(TidewayController controller)
    {
        _controller = controller;
        _minSizeSubclassProc = OnMinMaxSubclassProc;
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        TitleBarBrandIcon.Source = App.LoadBrandIcon(48);

        ConfigureWindowMetrics();
        ApplyThemePreference(_controller.ThemePreference);
        ApplyLocalizedLabels();

        _controller.ConnectionStateChanged += () => DispatcherQueue.TryEnqueue(UpdateConnectionPill);
        _controller.TickUpdated += OnTickForTray;
        _controller.Localization.LanguageChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            ApplyLocalizedLabels();
            NavigateTo(_currentPageTag, forceReload: true);
        });

        AppWindow.Closing += OnAppWindowClosing;
        RootGrid.SizeChanged += OnRootGridSizeChanged;
        ContentFrame.NavigationFailed += (_, args) =>
        {
            AppLogger.Error("Navigation", $"页面导航失败: {args.SourcePageType?.FullName}", args.Exception);
            ShowToast("页面打开失败", args.Exception?.Message ?? "未知导航异常", InfoBarSeverity.Error);
            args.Handled = true;
        };

        NavView.SelectedItem = NavDashboard;
        UpdateConnectionPill();
    }

    private void ConfigureWindowMetrics()
    {
        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "naiad.ico");
        if (File.Exists(icoPath))
        {
            AppWindow.SetIcon(icoPath);
        }

        var hwnd = WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;

        // 按当前屏幕工作区分辨率自动计算合适的初始尺寸，并自动居中显示
        int targetW = (int)Math.Round(1120 * scale);
        int targetH = (int)Math.Round(720 * scale);
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            var workW = area.Width / scale;
            var workH = area.Height / scale;

            var idealWDip = Math.Clamp(workW * 0.72, Math.Min(BaseMinWidthDip, workW * 0.9), 1240);
            var idealHDip = Math.Clamp(workH * 0.78, Math.Min(BaseMinHeightDip, workH * 0.9), 800);

            targetW = (int)Math.Round(idealWDip * scale);
            targetH = (int)Math.Round(idealHDip * scale);

            var posX = area.X + Math.Max(0, (area.Width - targetW) / 2);
            var posY = area.Y + Math.Max(0, (area.Height - targetH) / 2);
            AppWindow.MoveAndResize(new RectInt32(posX, posY, targetW, targetH));
        }
        catch
        {
            AppWindow.Resize(new SizeInt32(targetW, targetH));
        }

        // 挂接 Win32 WM_GETMINMAXINFO 强制实施 DPI + 分辨率感知的最小窗口尺寸限制
        SetWindowSubclass(hwnd, _minSizeSubclassProc, (UIntPtr)1, UIntPtr.Zero);
    }

    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 窄窗时自动隐藏标题栏副标题，防止挤压右侧 Clash 连接胶囊
        SubtitleText.Visibility = e.NewSize.Width >= 880 ? Visibility.Visible : Visibility.Collapsed;
    }

    private IntPtr OnMinMaxSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        if (uMsg == WM_GETMINMAXINFO && lParam != IntPtr.Zero)
        {
            var dpi = GetDpiForWindow(hWnd);
            var scale = dpi > 0 ? dpi / 96.0 : 1.0;

            double minWDip = BaseMinWidthDip;
            double minHDip = BaseMinHeightDip;
            try
            {
                var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
                minWDip = Math.Min(BaseMinWidthDip, (area.Width / scale) * 0.85);
                minHDip = Math.Min(BaseMinHeightDip, (area.Height / scale) * 0.85);
            }
            catch { }

            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            mmi.ptMinTrackSize.x = (int)Math.Round(minWDip * scale);
            mmi.ptMinTrackSize.y = (int)Math.Round(minHDip * scale);
            Marshal.StructureToPtr(mmi, lParam, false);
            return IntPtr.Zero;
        }
        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    public void ApplyThemePreference(string pref)
    {
        _controller.ThemePreference = pref;
        RootGrid.RequestedTheme = pref switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
    }

    public void ApplyLocalizedLabels()
    {
        var loc = _controller.Localization;
        Title = loc.T("AppName");
        TitleText.Text = loc.T("AppName");
        SubtitleText.Text = loc.T("AppSubtitle");
        NavDashboard.Content = loc.T("Nav_Dashboard");
        NavApps.Content = loc.T("Nav_Apps");
        NavAnalytics.Content = loc.T("Nav_Analytics");
        NavPresets.Content = loc.T("Nav_Presets");
        NavLive.Content = loc.T("Nav_Live");
        NavSettings.Content = loc.T("Nav_Settings");
        UpdateConnectionPill();
    }

    public void ShowToast(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            GlobalInfoBar.Title = title;
            GlobalInfoBar.Message = message;
            GlobalInfoBar.Severity = severity;
            GlobalInfoBar.IsOpen = true;
            await Task.Delay(4200);
            if (GlobalInfoBar.Message == message)
            {
                GlobalInfoBar.IsOpen = false;
            }
        });
    }

    private bool _suppressNavSelection;

    public void NavigateToAppDetail(long appId)
    {
        _currentPageTag = "apps";
        _suppressNavSelection = true;
        try { NavView.SelectedItem = NavApps; } finally { _suppressNavSelection = false; }
        AppLogger.Info("Navigation", $"NavigateToAppDetail appId={appId}");
        ContentFrame.Navigate(typeof(AppsAndRulesPage), appId);
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNavSelection) return;
        if (args.SelectedItemContainer?.Tag is string tag)
        {
            NavigateTo(tag);
        }
    }

    private void NavigateTo(string tag, bool forceReload = false)
    {
        var targetType = tag switch
        {
            "apps" => typeof(AppsAndRulesPage),
            "analytics" => typeof(AnalyticsPage),
            "presets" => typeof(PresetsAndRulesPage),
            "live" => typeof(LiveConnectionsPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(DashboardPage)
        };

        if (!forceReload && ContentFrame.CurrentSourcePageType == targetType) return;
        _currentPageTag = tag;
        AppLogger.Info("Navigation", $"NavigateTo tag={tag} ({targetType.Name})");
        ContentFrame.Navigate(targetType);
    }

    private void UpdateConnectionPill()
    {
        var loc = _controller.Localization;
        var info = _controller.ConnectionInfo;
        if (info is not null)
        {
            var via = info.Transport == TransportType.NamedPipe ? "Pipe" : "HTTP";
            StatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 16, 185, 129));
            StatusPillText.Text = $"{loc.T("Status_Connected")} · {info.ClientName} {info.ClientVersion} ({via})";
        }
        else
        {
            StatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 239, 68, 68));
            StatusPillText.Text = loc.T("Status_Disconnected");
        }
    }

    private void OnTickForTray(RealtimeTrafficTick tick)
    {
        var now = DateTimeOffset.UtcNow;
        if ((now - _lastTrayTipUpdate).TotalSeconds < 2) return;
        _lastTrayTipUpdate = now;

        var info = _controller.ConnectionInfo;
        var status = info is not null ? $"{info.ClientName} {info.ClientVersion}" : _controller.Localization.T("Status_Disconnected");
        var tip = $"{_controller.Localization.T("AppName")} · {status}\n" +
                  $"代理: {DomainUtils.FormatSpeed(tick.ProxyDownSpeed)} | 直连: {DomainUtils.FormatSpeed(tick.DirectDownSpeed)}";
        App.TrayService?.UpdateState(tip, _controller.IsSystemProxyEnabled, _controller.CurrentMode);
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_allowRealClose && _controller.CloseToTray)
        {
            args.Cancel = true;
            HideToTrayAndTrimMemory();
        }
        else if (!_allowRealClose)
        {
            args.Cancel = true;
            App.ExitApplication();
        }
    }

    public void HideToTrayAndTrimMemory()
    {
        IsWindowVisible = false;
        AppWindow.Hide();

        // 卸载主内容区可视化树以大幅释放闲置 UI 内存
        ContentFrame.Content = null;
        ContentFrame.BackStack.Clear();

        _ = Task.Run(() =>
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Optimized, false);
                SetProcessWorkingSetSize(System.Diagnostics.Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1));
            }
            catch { }
        });
    }

    public void RestoreFromTray()
    {
        IsWindowVisible = true;
        AppWindow.Show();
        Activate();
        if (ContentFrame.Content is null)
        {
            NavigateTo(_currentPageTag, forceReload: true);
        }
    }

    public void AllowRealClose() => _allowRealClose = true;

    public IntPtr GetWindowHandle() => WindowNative.GetWindowHandle(this);
}
