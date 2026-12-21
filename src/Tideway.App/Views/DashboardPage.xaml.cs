using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Tideway.App.Services;
using Tideway.Core.Models;
using Tideway.Core.Services;

namespace Tideway.App.Views;

public sealed class DashboardAppRow
{
    public long AppId { get; init; }
    public string DisplayName { get; init; } = "";
    public string PrimaryExe { get; init; } = "";
    public BitmapImage? Icon { get; init; }
    public Visibility FallbackIconVisibility => Icon is null ? Visibility.Visible : Visibility.Collapsed;
    public double ProxyBarWidth { get; init; }
    public double DirectBarWidth { get; init; }
    public string ProxyText { get; init; } = "";
    public string DirectText { get; init; } = "";
    public AppTrafficSummary RawSummary { get; init; } = null!;
}

public sealed partial class DashboardPage : Page
{
    private readonly TidewayController _controller = App.Controller;
    private bool _suppressEvents;
    private DateTimeOffset _lastDbRefresh = DateTimeOffset.MinValue;
    private IReadOnlyList<AppTrafficSummary> _cachedTopApps = [];

    public DashboardPage()
    {
        InitializeComponent();
        ApplyLocalization();
    }

    private void OnDashboardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;

        // 顶部快捷控制条：窄屏自动折到第 2 行
        if (w < 680)
        {
            Grid.SetRow(ControlBarRight, 1);
            Grid.SetColumn(ControlBarRight, 0);
        }
        else
        {
            Grid.SetRow(ControlBarRight, 0);
            Grid.SetColumn(ControlBarRight, 1);
        }

        // KPI 四宫格：宽屏 4 列，窄屏 2x2
        if (w < 780)
        {
            KpiGrid.ColumnDefinitions[2].Width = new GridLength(0);
            KpiGrid.ColumnDefinitions[3].Width = new GridLength(0);
            Grid.SetRow(KpiCard2, 1); Grid.SetColumn(KpiCard2, 0);
            Grid.SetRow(KpiCard3, 1); Grid.SetColumn(KpiCard3, 1);
        }
        else
        {
            KpiGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            KpiGrid.ColumnDefinitions[3].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(KpiCard2, 0); Grid.SetColumn(KpiCard2, 2);
            Grid.SetRow(KpiCard3, 0); Grid.SetColumn(KpiCard3, 3);
        }
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _controller.TickUpdated += OnTickUpdated;
        _controller.ConnectionStateChanged += OnConnectionChanged;

        SyncHeaderControls();
        if (_controller.LatestTick is not null)
        {
            RenderTick(_controller.LatestTick);
        }
        await RefreshTodayStatsAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _controller.TickUpdated -= OnTickUpdated;
        _controller.ConnectionStateChanged -= OnConnectionChanged;
    }

    private void ApplyLocalization()
    {
        var loc = _controller.Localization;
        SysProxySwitch.Header = loc.T("Control_SystemProxy");
        BtnModeRule.Content = loc.T("Control_ModeRule");
        BtnModeGlobal.Content = loc.T("Control_ModeGlobal");
        BtnModeDirect.Content = loc.T("Control_ModeDirect");
        TunHintBar.Message = loc.T("Control_TunOffHint");
        LblProxySpeed.Text = loc.T("Kpi_ProxySpeed");
        LblDirectSpeed.Text = loc.T("Kpi_DirectSpeed");
        LblTodayProxy.Text = loc.T("Kpi_TodayProxy");
        LblTodayDirect.Text = loc.T("Kpi_TodayDirect");
        LblRealtimeChart.Text = loc.T("Chart_RealtimeTitle");
        LegendProxy.Text = loc.T("Chart_ProxyLegend");
        LegendDirect.Text = loc.T("Chart_DirectLegend");
        LblTopApps.Text = loc.T("Dashboard_TopApps");
    }

    private void OnConnectionChanged() => DispatcherQueue.TryEnqueue(SyncHeaderControls);

    private void SyncHeaderControls()
    {
        _suppressEvents = true;
        try
        {
            SysProxySwitch.IsOn = _controller.IsSystemProxyEnabled;
            BtnModeRule.IsChecked = _controller.CurrentMode == ProxyRunMode.Rule;
            BtnModeGlobal.IsChecked = _controller.CurrentMode == ProxyRunMode.Global;
            BtnModeDirect.IsChecked = _controller.CurrentMode == ProxyRunMode.Direct;

            var info = _controller.ConnectionInfo;
            TunHintBar.IsOpen = info is not null && !info.TunEnabled;
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void OnTickUpdated(RealtimeTrafficTick tick)
    {
        if (App.MainWindowInstance?.IsWindowVisible == false) return;

        DispatcherQueue.TryEnqueue(async () =>
        {
            RenderTick(tick);
            if ((DateTimeOffset.UtcNow - _lastDbRefresh).TotalSeconds >= 5)
            {
                await RefreshTodayStatsAsync();
            }
        });
    }

    private void RenderTick(RealtimeTrafficTick tick)
    {
        ValProxyDownSpeed.Text = DomainUtils.FormatSpeed(tick.ProxyDownSpeed);
        ValProxyUpSpeed.Text = $"↑ {DomainUtils.FormatSpeed(tick.ProxyUpSpeed)}";
        ValDirectDownSpeed.Text = DomainUtils.FormatSpeed(tick.DirectDownSpeed);
        ValDirectUpSpeed.Text = $"↑ {DomainUtils.FormatSpeed(tick.DirectUpSpeed)}";
        ActiveConnBadge.Text = $"活跃连接: {tick.ActiveConnectionCount}";

        SparklineChart.UpdateData(_controller.GetSpeedHistorySnapshot());
    }

    private async Task RefreshTodayStatsAsync()
    {
        _lastDbRefresh = DateTimeOffset.UtcNow;
        try
        {
            var localStart = new DateTimeOffset(DateTime.Today);
            var startUtc = localStart.ToUnixTimeSeconds();
            var endUtc = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();

            var (pUp, pDown, dUp, dDown) = await _controller.TrafficRepo.QueryTotalsAsync(startUtc, endUtc);
            var proxyTotal = pUp + pDown;
            var directTotal = dUp + dDown;
            var grand = proxyTotal + directTotal;
            var savedPct = grand > 0 ? (double)directTotal / grand * 100.0 : 0.0;

            ValTodayProxy.Text = DomainUtils.FormatBytes(proxyTotal);
            ValTodayProxyDetail.Text = $"↓ {DomainUtils.FormatBytes(pDown)} · ↑ {DomainUtils.FormatBytes(pUp)}";
            ValTodayDirect.Text = DomainUtils.FormatBytes(directTotal);
            ValSavedRatio.Text = $"{_controller.Localization.T("Kpi_SavedRatio")} {savedPct:F1}%";

            var apps = await _controller.TrafficRepo.QueryAppTrafficAsync(startUtc, endUtc, 8);
            var nonZero = apps.Where(a => a.GrandTotal > 0).ToList();
            _cachedTopApps = nonZero;

            if (nonZero.Count == 0)
            {
                EmptyTopAppsHint.Visibility = Visibility.Visible;
                TopAppsRepeater.ItemsSource = null;
                return;
            }

            EmptyTopAppsHint.Visibility = Visibility.Collapsed;
            var maxTotal = Math.Max(1L, nonZero.Max(a => a.GrandTotal));
            const double maxBarPx = 220.0;

            var rows = nonZero.Select(a =>
            {
                var totalPx = Math.Max(6.0, (double)a.GrandTotal / maxTotal * maxBarPx);
                var pPx = a.GrandTotal > 0 ? (double)a.ProxyTotal / a.GrandTotal * totalPx : 0;
                var dPx = Math.Max(0, totalPx - pPx);
                var iconPath = _controller.IconExtractor.GetCachedIconPath(a.IconHash);

                return new DashboardAppRow
                {
                    AppId = a.AppId,
                    DisplayName = a.DisplayName,
                    PrimaryExe = a.PrimaryExeName,
                    Icon = App.LoadCachedIcon(iconPath, 32),
                    ProxyBarWidth = pPx,
                    DirectBarWidth = dPx,
                    ProxyText = $"代理 {DomainUtils.FormatBytes(a.ProxyTotal)}",
                    DirectText = $"直连 {DomainUtils.FormatBytes(a.DirectTotal)}",
                    RawSummary = a
                };
            }).ToList();

            TopAppsRepeater.ItemsSource = rows;
        }
        catch { }
    }

    private async void OnSysProxyToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        await _controller.SetSystemProxyAsync(SysProxySwitch.IsOn);
    }

    private async void OnModeRuleClick(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        await _controller.SetRunModeAsync(ProxyRunMode.Rule);
        SyncHeaderControls();
    }

    private async void OnModeGlobalClick(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        await _controller.SetRunModeAsync(ProxyRunMode.Global);
        SyncHeaderControls();
    }

    private async void OnModeDirectClick(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        await _controller.SetRunModeAsync(ProxyRunMode.Direct);
        SyncHeaderControls();
    }

    private async void OnRedetectClick(object sender, RoutedEventArgs e)
    {
        var ok = await _controller.RedetectAsync();
        App.MainWindowInstance?.ShowToast(
            ok ? "连接成功" : "未检测到 Clash",
            ok ? $"已连接 {_controller.ConnectionInfo?.ClientName} ({_controller.ConnectionInfo?.CoreVersion})" : "请确认 Clash Verge 正在运行。",
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private void OnGoToAppsClick(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateToAppDetail(0);
    }

    private void OnInspectAppClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is long appId)
        {
            App.MainWindowInstance?.NavigateToAppDetail(appId);
        }
    }

    private async void OnQuickDirectAppClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is long appId)
        {
            var app = _cachedTopApps.FirstOrDefault(a => a.AppId == appId);
            if (app is null) return;

            var res = await _controller.SetAppDefaultPolicyAsync(app, RuleAction.Direct, null, disconnectExisting: true);
            App.MainWindowInstance?.ShowToast(
                res.Success ? $"{app.DisplayName} 已设为直连" : "设置失败",
                res.Message,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        }
    }
}
