using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Tideway.App.Services;
using Tideway.Core.Models;
using Tideway.Core.Services;
using Windows.UI;

namespace Tideway.App.Views;

public sealed class LiveConnRowView : INotifyPropertyChanged
{
    private static readonly SolidColorBrush ProxyBrush = new(Color.FromArgb(255, 0, 120, 212));
    private static readonly SolidColorBrush DirectBrush = new(Color.FromArgb(255, 16, 185, 129));
    private static readonly SolidColorBrush RejectBrush = new(Color.FromArgb(255, 220, 38, 38));

    private string _appDisplayName = "";
    private string _processName = "";
    private string _targetText = "";
    private string _ruleText = "";
    private string _nodeText = "";
    private string _groupText = "";
    private SolidColorBrush _outboundBrush = ProxyBrush;
    private string _downSpeedText = "";
    private string _upSpeedText = "";
    private string _downTotalText = "";
    private string _upTotalText = "";

    public string Id { get; init; } = "";
    public ActiveConnectionView Raw { get; private set; } = null!;

    public string AppDisplayName { get => _appDisplayName; private set => SetField(ref _appDisplayName, value); }
    public string ProcessName { get => _processName; private set => SetField(ref _processName, value); }
    public string TargetText { get => _targetText; private set => SetField(ref _targetText, value); }
    public string RuleText { get => _ruleText; private set => SetField(ref _ruleText, value); }
    public string NodeText { get => _nodeText; private set => SetField(ref _nodeText, value); }
    public string GroupText { get => _groupText; private set => SetField(ref _groupText, value); }
    public SolidColorBrush OutboundBrush { get => _outboundBrush; private set => SetField(ref _outboundBrush, value); }
    public string DownSpeedText { get => _downSpeedText; private set => SetField(ref _downSpeedText, value); }
    public string UpSpeedText { get => _upSpeedText; private set => SetField(ref _upSpeedText, value); }
    public string DownTotalText { get => _downTotalText; private set => SetField(ref _downTotalText, value); }
    public string UpTotalText { get => _upTotalText; private set => SetField(ref _upTotalText, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void UpdateFrom(ActiveConnectionView c)
    {
        Raw = c;
        AppDisplayName = c.AppDisplayName;
        ProcessName = c.ProcessName;
        TargetText = $"{c.Domain}:{c.DestinationPort} ({c.Network})";
        RuleText = c.MatchedRule;
        NodeText = c.NodeName;
        GroupText = c.PolicyGroup;
        OutboundBrush = c.OutboundType switch
        {
            OutboundType.Direct => DirectBrush,
            OutboundType.Rejected => RejectBrush,
            _ => ProxyBrush
        };
        DownSpeedText = $"↓ {DomainUtils.FormatSpeed(c.DownSpeed)}";
        UpSpeedText = $"↑ {DomainUtils.FormatSpeed(c.UpSpeed)}";
        DownTotalText = $"↓ {DomainUtils.FormatBytes(c.DownloadBytes)}";
        UpTotalText = $"↑ {DomainUtils.FormatBytes(c.UploadBytes)}";
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
}

public sealed partial class LiveConnectionsPage : Page
{
    private readonly TidewayController _controller = App.Controller;
    private readonly ObservableCollection<LiveConnRowView> _visibleRows = [];
    private readonly Dictionary<string, LiveConnRowView> _rowById = new(StringComparer.Ordinal);

    private bool _paused;
    private IReadOnlyList<ActiveConnectionView> _latestConns = [];

    public LiveConnectionsPage()
    {
        InitializeComponent();
        ConnListView.ItemsSource = _visibleRows;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _controller.TickUpdated += OnTick;
        if (_controller.LatestTick is not null)
        {
            _latestConns = _controller.LatestTick.ActiveConnections;
            ApplyDiffUpdate();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _controller.TickUpdated -= OnTick;
    }

    private void OnTick(RealtimeTrafficTick tick)
    {
        if (_paused || App.MainWindowInstance?.IsWindowVisible == false) return;
        _latestConns = tick.ActiveConnections;
        DispatcherQueue.TryEnqueue(ApplyDiffUpdate);
    }

    /// <summary>
    /// 增量原地更新：不替换 ItemsSource、不频繁重排，彻底消除列表闪烁并保证点击按钮稳定。
    /// </summary>
    private void ApplyDiffUpdate()
    {
        var q = FilterBox.Text?.Trim() ?? "";
        var filtered = _latestConns.Where(c =>
            string.IsNullOrEmpty(q) ||
            c.AppDisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.Domain.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.NodeName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.MatchedRule.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.DownloadBytes + c.UploadBytes)
            .Take(150)
            .ToList();

        var keepIds = new HashSet<string>(filtered.Select(c => c.Id), StringComparer.Ordinal);

        // 1. 移除已断开或不再匹配过滤条件的连接行
        for (int i = _visibleRows.Count - 1; i >= 0; i--)
        {
            var row = _visibleRows[i];
            if (!keepIds.Contains(row.Id))
            {
                _visibleRows.RemoveAt(i);
                _rowById.Remove(row.Id);
            }
        }

        // 2. 原地更新存量行数值；新增连接追加（高流量置前、普通追加避免视觉跳动）
        foreach (var conn in filtered)
        {
            if (_rowById.TryGetValue(conn.Id, out var existing))
            {
                existing.UpdateFrom(conn);
            }
            else
            {
                var row = new LiveConnRowView { Id = conn.Id };
                row.UpdateFrom(conn);
                _rowById[conn.Id] = row;
                if (conn.DownSpeed + conn.UpSpeed > 10_240 && _visibleRows.Count > 0)
                {
                    _visibleRows.Insert(0, row);
                }
                else
                {
                    _visibleRows.Add(row);
                }
            }
        }

        CountLabel.Text = $"{_visibleRows.Count} / {_latestConns.Count} 条活跃连接";
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => ApplyDiffUpdate();

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        _paused = PauseBtn.IsChecked == true;
        PauseBtn.Content = _paused ? "恢复刷新" : "暂停刷新";
    }

    private async void OnCloseConnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string connId)
        {
            await _controller.CloseConnectionAsync(connId);
            App.MainWindowInstance?.ShowToast("已断开连接", "目标连接已关闭。");
        }
    }

    private async void OnQuickDirectConnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string connId) return;
        var conn = _latestConns.FirstOrDefault(c => c.Id == connId);
        if (conn is null) return;

        var appSummary = new AppTrafficSummary(
            conn.AppId, "", conn.AppDisplayName, conn.ProcessName, conn.ExePath, null,
            [conn.ProcessName], 0, 0, 0, 0, 0, 0);

        var target = DomainUtils.IsIpAddress(conn.Domain) ? conn.Domain : conn.RootDomain;
        var mt = DomainUtils.IsIpAddress(conn.Domain) ? TargetMatchType.Domain : TargetMatchType.DomainSuffix;

        var res = await _controller.SetSubRequestRuleAsync(
            appSummary, target, mt, RuleScope.AppAndTarget, RuleAction.Direct, null, disconnectExisting: true);

        App.MainWindowInstance?.ShowToast(
            res.Success ? $"已将 {conn.AppDisplayName} -> {target} 设为直连" : "设置失败",
            res.Message,
            res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    private async void OnCloseAllClick(object sender, RoutedEventArgs e)
    {
        await _controller.CloseAllConnectionsAsync();
        App.MainWindowInstance?.ShowToast("已断开全部活跃连接", "所有应用将按最新规则重新建立连接。");
    }
}
