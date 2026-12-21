using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Tideway.App.Services;
using Tideway.Core.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Tideway.App.Views;

public sealed class AnalyticsRankRow
{
    public string Rank { get; init; } = "";
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string ProxyCol { get; init; } = "";
    public string DirectCol { get; init; } = "";
    public string TotalCol { get; init; } = "";
    public string ConnCol { get; init; } = "";
}

public sealed partial class AnalyticsPage : Page
{
    private readonly TidewayController _controller = App.Controller;
    private string _range = "today";
    private string _dim = "app";

    public AnalyticsPage()
    {
        InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await _controller.FlushPendingTrafficAsync();
        await RefreshAnalyticsAsync();
    }

    private (long StartUtc, long EndUtc, bool GroupByDay) GetCurrentWindow()
    {
        var today = new DateTimeOffset(DateTime.Today);
        return _range switch
        {
            "yesterday" => (today.AddDays(-1).ToUnixTimeSeconds(), today.ToUnixTimeSeconds(), false),
            "7d" => (today.AddDays(-6).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), true),
            "30d" => (today.AddDays(-29).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), true),
            _ => (today.ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), false)
        };
    }

    private async Task RefreshAnalyticsAsync()
    {
        var (startUtc, endUtc, groupByDay) = GetCurrentWindow();

        var (pUp, pDown, dUp, dDown) = await _controller.TrafficRepo.QueryTotalsAsync(startUtc, endUtc);
        var pTotal = pUp + pDown;
        var dTotal = dUp + dDown;
        var grand = pTotal + dTotal;
        var saved = grand > 0 ? (double)dTotal / grand * 100.0 : 0.0;

        SumProxyText.Text = DomainUtils.FormatBytes(pTotal);
        SumProxyDetail.Text = $"↓ {DomainUtils.FormatBytes(pDown)} · ↑ {DomainUtils.FormatBytes(pUp)}";
        SumDirectText.Text = DomainUtils.FormatBytes(dTotal);
        SumDirectDetail.Text = $"↓ {DomainUtils.FormatBytes(dDown)} · ↑ {DomainUtils.FormatBytes(dUp)}";
        SumGrandText.Text = DomainUtils.FormatBytes(grand);
        SumSavedText.Text = $"直连省流 {saved:F1}%";

        var series = await _controller.TrafficRepo.QueryTimeSeriesAsync(startUtc, endUtc, groupByDay);
        BarChart.UpdateData(series, groupByDay);

        List<AnalyticsRankRow> rows;
        if (_dim == "domain")
        {
            RankHeader.Text = "域名流量排行榜";
            var domains = await _controller.TrafficRepo.QueryDomainTrafficAsync(startUtc, endUtc, null, 80);
            rows = domains.Select((d, idx) => new AnalyticsRankRow
            {
                Rank = $"#{idx + 1}",
                Title = d.Domain,
                Subtitle = $"根域名: {d.RootDomain} · 最近链路: {d.LastPolicyGroup}",
                ProxyCol = $"代理 {DomainUtils.FormatBytes(d.ProxyBytes)}",
                DirectCol = $"直连 {DomainUtils.FormatBytes(d.DirectBytes)}",
                TotalCol = DomainUtils.FormatBytes(d.TotalBytes),
                ConnCol = $"{d.ConnCount} 次连接"
            }).ToList();
        }
        else if (_dim == "policy")
        {
            RankHeader.Text = "策略组与节点流量排行";
            var policies = await _controller.TrafficRepo.QueryPolicyTrafficAsync(startUtc, endUtc, 80);
            rows = policies.Select((p, idx) => new AnalyticsRankRow
            {
                Rank = $"#{idx + 1}",
                Title = string.IsNullOrEmpty(p.NodeName) ? p.PolicyGroup : p.NodeName,
                Subtitle = $"策略组: {p.PolicyGroup} · 类型: {p.OutboundType}",
                ProxyCol = $"下行 {DomainUtils.FormatBytes(p.DownloadBytes)}",
                DirectCol = $"上行 {DomainUtils.FormatBytes(p.UploadBytes)}",
                TotalCol = DomainUtils.FormatBytes(p.TotalBytes),
                ConnCol = $"{p.ConnCount} 次连接"
            }).ToList();
        }
        else
        {
            RankHeader.Text = "应用流量排行榜";
            var apps = await _controller.TrafficRepo.QueryAppTrafficAsync(startUtc, endUtc, 80);
            rows = apps.Where(a => a.GrandTotal > 0).Select((a, idx) => new AnalyticsRankRow
            {
                Rank = $"#{idx + 1}",
                Title = a.DisplayName,
                Subtitle = a.PrimaryExeName,
                ProxyCol = $"代理 {DomainUtils.FormatBytes(a.ProxyTotal)}",
                DirectCol = $"直连 {DomainUtils.FormatBytes(a.DirectTotal)}",
                TotalCol = DomainUtils.FormatBytes(a.GrandTotal),
                ConnCol = $"{a.ConnCount} 次连接"
            }).ToList();
        }

        EmptyRankHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RankRepeater.ItemsSource = rows;
    }

    private async void OnRangeClick(object sender, RoutedEventArgs e)
    {
        RangeToday.IsChecked = ReferenceEquals(sender, RangeToday);
        RangeYesterday.IsChecked = ReferenceEquals(sender, RangeYesterday);
        Range7d.IsChecked = ReferenceEquals(sender, Range7d);
        Range30d.IsChecked = ReferenceEquals(sender, Range30d);
        _range = ReferenceEquals(sender, RangeYesterday) ? "yesterday" : ReferenceEquals(sender, Range7d) ? "7d" : ReferenceEquals(sender, Range30d) ? "30d" : "today";
        await RefreshAnalyticsAsync();
    }

    private async void OnDimClick(object sender, RoutedEventArgs e)
    {
        DimApp.IsChecked = ReferenceEquals(sender, DimApp);
        DimDomain.IsChecked = ReferenceEquals(sender, DimDomain);
        DimPolicy.IsChecked = ReferenceEquals(sender, DimPolicy);
        _dim = ReferenceEquals(sender, DimDomain) ? "domain" : ReferenceEquals(sender, DimPolicy) ? "policy" : "app";
        await RefreshAnalyticsAsync();
    }

    private async void OnExportCsvClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = $"Naiad_Traffic_{DateTime.Now:yyyyMMdd}" };
            picker.FileTypeChoices.Add("CSV 表格文件", [".csv"]);
            var hwnd = App.MainWindowInstance?.GetWindowHandle() ?? IntPtr.Zero;
            if (hwnd != IntPtr.Zero) InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            var (startUtc, endUtc, _) = GetCurrentWindow();
            await _controller.ExportAnalyticsCsvAsync(startUtc, endUtc, file.Path);
            App.MainWindowInstance?.ShowToast("导出成功", $"流量报表已保存至 {file.Name}");
        }
        catch (Exception ex)
        {
            App.MainWindowInstance?.ShowToast("导出失败", ex.Message, InfoBarSeverity.Error);
        }
    }
}
