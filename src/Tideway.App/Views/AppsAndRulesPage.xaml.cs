using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Tideway.App.Services;
using Tideway.Core.Models;
using Tideway.Core.Services;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace Tideway.App.Views;

public sealed class AppRuleItemView
{
    public long AppId { get; init; }
    public string DisplayName { get; init; } = "";
    public string ProcessSubtitle { get; init; } = "";
    public BitmapImage? Icon { get; init; }
    public Visibility FallbackIconVisibility => Icon is null ? Visibility.Visible : Visibility.Collapsed;
    public string ProxyTrafficText { get; init; } = "";
    public string DirectTrafficText { get; init; } = "";
    public string LiveSpeedText { get; init; } = "";
    public Visibility LiveSpeedVisibility => string.IsNullOrEmpty(LiveSpeedText) ? Visibility.Collapsed : Visibility.Visible;
    public string PolicyBadgeText { get; init; } = "";
    public string PolicyButtonText => $"{PolicyBadgeText} ▾";
    public SolidColorBrush PolicyBadgeBrush { get; init; } = new(Colors.Gray);
    public string SubRuleBadgeText { get; init; } = "";
    public Visibility SubRuleBadgeVisibility => string.IsNullOrEmpty(SubRuleBadgeText) ? Visibility.Collapsed : Visibility.Visible;
    public AppTrafficSummary Raw { get; init; } = null!;
}

public sealed class AppDomainRowView
{
    public string Domain { get; init; } = "";
    public string RootDomain { get; init; } = "";
    public string TrafficText { get; init; } = "";
    public string RuleStatusText { get; init; } = "";
    public SolidColorBrush RuleStatusBrush { get; init; } = new(Colors.Gray);
    public Visibility HasRuleVisibility { get; init; } = Visibility.Collapsed;
}

public sealed partial class AppsAndRulesPage : Page
{
    private readonly TidewayController _controller = App.Controller;
    private List<AppRuleItemView> _allItems = [];
    private AppTrafficSummary? _selectedApp;
    private string _filterMode = "active";
    private long _pendingSelectAppId;
    private bool _isDialogOpen;
    private bool _isNarrowMode;
    private bool _showingDetailInNarrow;

    public AppsAndRulesPage()
    {
        InitializeComponent();
    }

    private void OnLayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 800;
        if (narrow != _isNarrowMode)
        {
            _isNarrowMode = narrow;
            UpdateResponsivePanes();
        }
    }

    private void UpdateResponsivePanes()
    {
        if (!_isNarrowMode)
        {
            // 宽屏：双栏并排
            LayoutRoot.ColumnSpacing = 14;
            MasterColumn.Width = new GridLength(1.35, GridUnitType.Star);
            DetailColumn.Width = new GridLength(1, GridUnitType.Star);
            DetailColumn.MinWidth = 310;
            DetailColumn.MaxWidth = 430;
            MasterPane.Visibility = Visibility.Visible;
            DetailPane.Visibility = Visibility.Visible;
            BtnBackToList.Visibility = Visibility.Collapsed;
        }
        else
        {
            // 窄屏/半屏：单栏切换（默认全宽看应用，点应用全宽看子请求）
            LayoutRoot.ColumnSpacing = 0;
            DetailColumn.MinWidth = 0;
            DetailColumn.MaxWidth = double.PositiveInfinity;
            if (_showingDetailInNarrow && _selectedApp is not null)
            {
                MasterColumn.Width = new GridLength(0);
                DetailColumn.Width = new GridLength(1, GridUnitType.Star);
                MasterPane.Visibility = Visibility.Collapsed;
                DetailPane.Visibility = Visibility.Visible;
                BtnBackToList.Visibility = Visibility.Visible;
            }
            else
            {
                MasterColumn.Width = new GridLength(1, GridUnitType.Star);
                DetailColumn.Width = new GridLength(0);
                MasterPane.Visibility = Visibility.Visible;
                DetailPane.Visibility = Visibility.Collapsed;
                BtnBackToList.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnBackToListClick(object sender, RoutedEventArgs e)
    {
        _showingDetailInNarrow = false;
        UpdateResponsivePanes();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is long targetAppId && targetAppId > 0)
        {
            _pendingSelectAppId = targetAppId;
        }
        await LoadAppsAsync();
    }

    private async Task LoadAppsAsync()
    {
        var startUtc = new DateTimeOffset(DateTime.Today).ToUnixTimeSeconds();
        var endUtc = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var summaries = await _controller.TrafficRepo.QueryAppTrafficAsync(startUtc, endUtc, 400);

        // 结合实时连接速率
        var liveSpeedByApp = new Dictionary<long, long>();
        if (_controller.LatestTick is not null)
        {
            foreach (var c in _controller.LatestTick.ActiveConnections)
            {
                liveSpeedByApp[c.AppId] = liveSpeedByApp.GetValueOrDefault(c.AppId) + c.DownSpeed + c.UpSpeed;
            }
        }

        var rules = _controller.CachedRules;

        _allItems = summaries.Select(s =>
        {
            var appRule = rules.FirstOrDefault(r => r.Enabled && r.Scope == RuleScope.App && r.AppId == s.AppId);
            var subRuleCount = rules.Count(r => r.Enabled && r.Scope == RuleScope.AppAndTarget &&
                (r.AppId == s.AppId || r.ProcessNames.Any(p => s.ProcessNames.Contains(p, StringComparer.OrdinalIgnoreCase))));

            var (policyText, policyBrush) = FormatAppPolicy(appRule);
            var speed = liveSpeedByApp.GetValueOrDefault(s.AppId);
            var iconPath = (s.GrandTotal > 0 || speed > 0 || appRule is not null || subRuleCount > 0)
                ? _controller.EnsureAppIconLazy(s.AppId, s.IconHash, s.PrimaryExePath)
                : _controller.IconExtractor.GetCachedIconPath(s.IconHash);

            var procText = s.ProcessNames.Count > 1
                ? $"{s.PrimaryExeName} 等 {s.ProcessNames.Count} 个进程"
                : s.PrimaryExeName;

            return new AppRuleItemView
            {
                AppId = s.AppId,
                DisplayName = s.DisplayName,
                ProcessSubtitle = procText,
                Icon = App.LoadCachedIcon(iconPath, 32),
                ProxyTrafficText = $"代理 {DomainUtils.FormatBytes(s.ProxyTotal)}",
                DirectTrafficText = $"直连 {DomainUtils.FormatBytes(s.DirectTotal)}",
                LiveSpeedText = speed > 0 ? $"⚡ {DomainUtils.FormatSpeed(speed)}" : "",
                PolicyBadgeText = policyText,
                PolicyBadgeBrush = policyBrush,
                SubRuleBadgeText = subRuleCount > 0 ? $"{subRuleCount} 条子规则" : "",
                Raw = s
            };
        }).ToList();

        ApplyFilter();

        if (_pendingSelectAppId > 0)
        {
            var match = (AppsListView.ItemsSource as IEnumerable<AppRuleItemView>)?
                .FirstOrDefault(i => i.AppId == _pendingSelectAppId);
            if (match is not null)
            {
                AppsListView.SelectedItem = match;
            }
            _pendingSelectAppId = 0;
        }
        else if (_selectedApp is not null)
        {
            await LoadSelectedAppDetailAsync(_selectedApp);
        }
    }

    private void ApplyFilter()
    {
        var query = SearchBox.Text?.Trim() ?? "";
        var filtered = _allItems.Where(item =>
        {
            var matchTab = _filterMode switch
            {
                "active" => item.Raw.GrandTotal > 0 || !string.IsNullOrEmpty(item.LiveSpeedText),
                "ruled" => item.PolicyBadgeText != "跟随默认规则" || !string.IsNullOrEmpty(item.SubRuleBadgeText),
                _ => true
            };
            if (!matchTab) return false;

            if (string.IsNullOrEmpty(query)) return true;
            return item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   item.Raw.ProcessNames.Any(p => p.Contains(query, StringComparison.OrdinalIgnoreCase));
        }).ToList();

        // 若“活跃与有流量”暂时为空则自动展示全部已安装软件，提升首次体验
        if (_filterMode == "active" && filtered.Count == 0 && string.IsNullOrEmpty(query) && _allItems.Count > 0)
        {
            filtered = _allItems.Take(50).ToList();
        }

        AppsListView.ItemsSource = filtered;
    }

    private (string Text, SolidColorBrush Brush) FormatAppPolicy(RoutingRule? rule)
    {
        if (rule is null) return ("跟随默认规则", new SolidColorBrush(Color.FromArgb(255, 130, 130, 130)));
        return rule.Action switch
        {
            RuleAction.Direct => ("强制直连", new SolidColorBrush(Color.FromArgb(255, 16, 185, 129))),
            RuleAction.Proxy => ($"代理 · {rule.PolicyGroup ?? "默认"}", new SolidColorBrush(Color.FromArgb(255, 0, 120, 212))),
            RuleAction.Reject => ("已阻断", new SolidColorBrush(Color.FromArgb(255, 220, 38, 38))),
            _ => ("跟随默认规则", new SolidColorBrush(Colors.Gray))
        };
    }

    private void OnFilterTabClick(object sender, RoutedEventArgs e)
    {
        TabActive.IsChecked = ReferenceEquals(sender, TabActive);
        TabRuled.IsChecked = ReferenceEquals(sender, TabRuled);
        TabAll.IsChecked = ReferenceEquals(sender, TabAll);
        _filterMode = ReferenceEquals(sender, TabRuled) ? "ruled" : ReferenceEquals(sender, TabAll) ? "all" : "active";
        ApplyFilter();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await _controller.FlushPendingTrafficAsync();
        await LoadAppsAsync();
    }

    private async void OnAddExeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".exe");
            var hwnd = App.MainWindowInstance?.GetWindowHandle() ?? IntPtr.Zero;
            if (hwnd != IntPtr.Zero) InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var app = await _controller.RegisterManualExecutableAsync(file.Path);
            _filterMode = "all";
            TabAll.IsChecked = true; TabActive.IsChecked = false; TabRuled.IsChecked = false;
            _pendingSelectAppId = app.Id;
            await LoadAppsAsync();
            App.MainWindowInstance?.ShowToast("已添加软件", $"{app.DisplayName} ({app.PrimaryExeName}) 已加入管理列表。");
        }
        catch (Exception ex)
        {
            App.MainWindowInstance?.ShowToast("添加失败", ex.Message, InfoBarSeverity.Error);
        }
    }

    private void OnPolicyDropDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor || anchor.Tag is not long appId) return;
        var item = _allItems.FirstOrDefault(i => i.AppId == appId);
        if (item is null) return;

        AppLogger.Info("AppsUI", $"打开应用策略菜单: {item.DisplayName} (AppId={appId})");

        var menu = new MenuFlyout();

        var itemDefault = new MenuFlyoutItem { Text = "跟随默认规则" };
        itemDefault.Click += async (_, _) => await ApplyAppPolicyAsync(item.Raw, null, null);
        menu.Items.Add(itemDefault);

        var itemDirect = new MenuFlyoutItem { Text = "强制直连 (DIRECT)" };
        itemDirect.Click += async (_, _) => await ApplyAppPolicyAsync(item.Raw, RuleAction.Direct, null);
        menu.Items.Add(itemDirect);

        // 动态列出 Clash 当前所有代理策略组
        var groups = _controller.ProxyGroups;
        if (groups.Count > 0)
        {
            var proxySub = new MenuFlyoutSubItem { Text = "强制代理 (选择策略组)" };
            foreach (var g in groups.Take(20))
            {
                var gItem = new MenuFlyoutItem { Text = $"{g.Name} ({g.Type})" };
                var groupName = g.Name;
                gItem.Click += async (_, _) => await ApplyAppPolicyAsync(item.Raw, RuleAction.Proxy, groupName);
                proxySub.Items.Add(gItem);
            }
            menu.Items.Add(proxySub);
        }
        else
        {
            var itemProxy = new MenuFlyoutItem { Text = "强制代理 (默认策略组)" };
            itemProxy.Click += async (_, _) => await ApplyAppPolicyAsync(item.Raw, RuleAction.Proxy, null);
            menu.Items.Add(itemProxy);
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var itemReject = new MenuFlyoutItem { Text = "阻断联网 (REJECT)" };
        itemReject.Click += async (_, _) => await ApplyAppPolicyAsync(item.Raw, RuleAction.Reject, null);
        menu.Items.Add(itemReject);

        menu.ShowAt(anchor);
    }

    private async void OnInspectAppButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is long appId)
        {
            var item = _allItems.FirstOrDefault(i => i.AppId == appId);
            if (item is not null)
            {
                _selectedApp = item.Raw;
                AppsListView.SelectedItem = item;
                _showingDetailInNarrow = true;
                UpdateResponsivePanes();
                await LoadSelectedAppDetailAsync(item.Raw);
            }
        }
    }

    private async void OnAppItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AppRuleItemView clicked)
        {
            _selectedApp = clicked.Raw;
            _showingDetailInNarrow = true;
            UpdateResponsivePanes();
            await LoadSelectedAppDetailAsync(clicked.Raw);
        }
    }

    private async Task ApplyAppPolicyAsync(AppTrafficSummary app, RuleAction? action, string? policyGroup)
    {
        var res = await _controller.SetAppDefaultPolicyAsync(app, action, policyGroup, disconnectExisting: true);
        App.MainWindowInstance?.ShowToast(
            res.Success ? $"已更新 {app.DisplayName} 策略" : "策略应用失败",
            res.Message,
            res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        await LoadAppsAsync();
    }

    private async void OnAppSelected(object sender, SelectionChangedEventArgs e)
    {
        if (AppsListView.SelectedItem is AppRuleItemView selected)
        {
            _selectedApp = selected.Raw;
            await LoadSelectedAppDetailAsync(selected.Raw);
        }
    }

    private async Task LoadSelectedAppDetailAsync(AppTrafficSummary app)
    {
        DetailEmptyPanel.Visibility = Visibility.Collapsed;
        DetailContentPanel.Visibility = Visibility.Visible;

        DetailAppName.Text = app.DisplayName;
        DetailAppProcesses.Text = $"进程: {string.Join(", ", app.ProcessNames)}";
        DetailAppPath.Text = app.PrimaryExePath ?? "（路径未捕获，按进程名匹配）";
        DetailAppStats.Text = $"今日代理 {DomainUtils.FormatBytes(app.ProxyTotal)} · 直连 {DomainUtils.FormatBytes(app.DirectTotal)}";

        var iconPath = _controller.EnsureAppIconLazy(app.AppId, app.IconHash, app.PrimaryExePath);
        var iconImg = App.LoadCachedIcon(iconPath, 48);
        DetailAppIcon.Source = iconImg;
        DetailFallbackIcon.Visibility = iconImg is null ? Visibility.Visible : Visibility.Collapsed;

        // 合并当日历史域名 + 当前活跃连接域名 + 已配置的子规则域名
        var startUtc = new DateTimeOffset(DateTime.Today).ToUnixTimeSeconds();
        var endUtc = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var historyDomains = await _controller.TrafficRepo.QueryDomainTrafficAsync(startUtc, endUtc, app.AppId, 120);

        var domainMap = new Dictionary<string, (string Root, long ProxyBytes, long DirectBytes, string Policy)>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in historyDomains)
        {
            domainMap[d.Domain] = (d.RootDomain, d.ProxyBytes, d.DirectBytes, d.LastPolicyGroup);
        }

        if (_controller.LatestTick is not null)
        {
            foreach (var c in _controller.LatestTick.ActiveConnections.Where(x => x.AppId == app.AppId))
            {
                if (!domainMap.ContainsKey(c.Domain))
                {
                    domainMap[c.Domain] = (c.RootDomain, c.OutboundType == OutboundType.Proxy ? c.DownloadBytes + c.UploadBytes : 0,
                        c.OutboundType == OutboundType.Direct ? c.DownloadBytes + c.UploadBytes : 0, c.PolicyGroup);
                }
            }
        }

        var appSubRules = _controller.CachedRules.Where(r =>
            r.Enabled && r.Scope == RuleScope.AppAndTarget &&
            (r.AppId == app.AppId || r.ProcessNames.Any(p => app.ProcessNames.Contains(p, StringComparer.OrdinalIgnoreCase))))
            .ToList();

        foreach (var r in appSubRules)
        {
            if (!string.IsNullOrWhiteSpace(r.TargetValue) && !domainMap.ContainsKey(r.TargetValue))
            {
                domainMap[r.TargetValue] = (DomainUtils.ExtractRootDomain(r.TargetValue), 0, 0, r.PolicyGroup ?? "");
            }
        }

        var rows = domainMap
            .OrderByDescending(kv => kv.Value.ProxyBytes + kv.Value.DirectBytes)
            .Select(kv =>
            {
                var dom = kv.Key;
                var matchedRule = appSubRules.FirstOrDefault(r =>
                    !string.IsNullOrWhiteSpace(r.TargetValue) &&
                    (string.Equals(dom, r.TargetValue, StringComparison.OrdinalIgnoreCase) ||
                     dom.EndsWith("." + r.TargetValue, StringComparison.OrdinalIgnoreCase)));

                var (statusText, statusBrush) = matchedRule is null
                    ? ("跟随默认", new SolidColorBrush(Color.FromArgb(255, 130, 130, 130)))
                    : matchedRule.Action switch
                    {
                        RuleAction.Direct => ($"直连 ({matchedRule.TargetValue})", new SolidColorBrush(Color.FromArgb(255, 16, 185, 129))),
                        RuleAction.Proxy => ($"代理 · {matchedRule.PolicyGroup}", new SolidColorBrush(Color.FromArgb(255, 0, 120, 212))),
                        _ => ("已阻断", new SolidColorBrush(Color.FromArgb(255, 220, 38, 38)))
                    };

                return new AppDomainRowView
                {
                    Domain = dom,
                    RootDomain = kv.Value.Root,
                    TrafficText = $"代理 {DomainUtils.FormatBytes(kv.Value.ProxyBytes)} · 直连 {DomainUtils.FormatBytes(kv.Value.DirectBytes)}",
                    RuleStatusText = statusText,
                    RuleStatusBrush = statusBrush,
                    HasRuleVisibility = matchedRule is not null ? Visibility.Visible : Visibility.Collapsed
                };
            }).ToList();

        DetailDomainCount.Text = $"{rows.Count} 个域名";
        DetailNoDomainsHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DomainRepeater.ItemsSource = rows;
    }

    private async void OnDomainQuickDirectClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string domain && _selectedApp is not null)
        {
            await ShowDomainRuleDialogAsync(_selectedApp, domain, RuleAction.Direct);
        }
    }

    private async void OnDomainQuickProxyClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string domain && _selectedApp is not null)
        {
            await ShowDomainRuleDialogAsync(_selectedApp, domain, RuleAction.Proxy);
        }
    }

    private async void OnDomainQuickRejectClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string domain && _selectedApp is not null)
        {
            await ShowDomainRuleDialogAsync(_selectedApp, domain, RuleAction.Reject);
        }
    }

    private async void OnDomainResetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string domain && _selectedApp is not null)
        {
            var root = DomainUtils.ExtractRootDomain(domain);
            await _controller.SetSubRequestRuleAsync(_selectedApp, domain, TargetMatchType.Domain, RuleScope.AppAndTarget, null, null, false);
            var res = await _controller.SetSubRequestRuleAsync(_selectedApp, root, TargetMatchType.DomainSuffix, RuleScope.AppAndTarget, null, null, false);
            App.MainWindowInstance?.ShowToast("已还原规则", res.Message);
            await LoadAppsAsync();
        }
    }

    private async void OnAddCustomDomainRuleClick(object sender, RoutedEventArgs e)
    {
        if (_selectedApp is null) return;
        await ShowDomainRuleDialogAsync(_selectedApp, "", RuleAction.Direct);
    }

    private async Task ShowDomainRuleDialogAsync(AppTrafficSummary app, string domain, RuleAction defaultAction)
    {
        if (_isDialogOpen) return;
        _isDialogOpen = true;
        try
        {
        var root = string.IsNullOrWhiteSpace(domain) ? "" : DomainUtils.ExtractRootDomain(domain);
        var isIp = !string.IsNullOrWhiteSpace(domain) && DomainUtils.IsIpAddress(domain);

        var inputBox = new TextBox
        {
            Header = "目标域名或 IP",
            PlaceholderText = "例如 steamcontent.com 或 cdn.example.com",
            Text = isIp ? domain : (string.IsNullOrWhiteSpace(root) ? domain : root)
        };

        var matchCombo = new ComboBox
        {
            Header = "匹配方式",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                "域名后缀通配 (DOMAIN-SUFFIX，推荐如 *.steamcontent.com)",
                "精确匹配当前域名 (DOMAIN)",
                "域名关键词 (DOMAIN-KEYWORD)"
            },
            SelectedIndex = isIp ? 1 : 0
        };

        if (!string.IsNullOrWhiteSpace(domain) && !isIp)
        {
            matchCombo.SelectionChanged += (_, _) =>
            {
                if (matchCombo.SelectedIndex == 0) inputBox.Text = root;
                else if (matchCombo.SelectedIndex == 1) inputBox.Text = domain;
            };
        }

        var scopeCombo = new ComboBox
        {
            Header = "生效范围",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                $"仅对 {app.DisplayName} 生效（推荐）",
                "对系统全部软件生效"
            },
            SelectedIndex = 0
        };

        var actionCombo = new ComboBox
        {
            Header = "分流动作",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "直连 (DIRECT)", "走代理 (PROXY)", "阻断 (REJECT)" },
            SelectedIndex = defaultAction switch { RuleAction.Proxy => 1, RuleAction.Reject => 2, _ => 0 }
        };

        var groupNames = _controller.ProxyGroups.Select(g => g.Name).ToList();
        if (groupNames.Count == 0) groupNames.Add("PROXY");
        var defaultPg = _controller.GetDefaultProxyGroupName();
        var groupCombo = new ComboBox
        {
            Header = "目标策略组（仅代理动作生效）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = groupNames,
            SelectedIndex = Math.Max(0, groupNames.IndexOf(defaultPg)),
            Visibility = actionCombo.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed
        };
        actionCombo.SelectionChanged += (_, _) =>
        {
            groupCombo.Visibility = actionCombo.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        };

        var disconnectCheck = new CheckBox
        {
            Content = "立即断开当前匹配的旧连接（立刻止损并按新规则重连）",
            IsChecked = true
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(inputBox);
        panel.Children.Add(matchCombo);
        panel.Children.Add(scopeCombo);
        panel.Children.Add(actionCombo);
        panel.Children.Add(groupCombo);
        panel.Children.Add(disconnectCheck);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"精细分流 · {app.DisplayName}",
            Content = panel,
            PrimaryButtonText = "应用并热生效",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var targetVal = inputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetVal)) return;

        var matchType = matchCombo.SelectedIndex switch
        {
            1 => TargetMatchType.Domain,
            2 => TargetMatchType.DomainKeyword,
            _ => TargetMatchType.DomainSuffix
        };
        var scope = scopeCombo.SelectedIndex == 1 ? RuleScope.GlobalTarget : RuleScope.AppAndTarget;
        var action = actionCombo.SelectedIndex switch
        {
            1 => RuleAction.Proxy,
            2 => RuleAction.Reject,
            _ => RuleAction.Direct
        };
        var selectedGroup = groupCombo.SelectedItem as string;

        var res = await _controller.SetSubRequestRuleAsync(
            app, targetVal, matchType, scope, action, selectedGroup, disconnectCheck.IsChecked == true);

        App.MainWindowInstance?.ShowToast(
            res.Success ? "精细规则已生效" : "应用失败",
            res.Message,
            res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        await LoadAppsAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("AppsUI", "打开或应用子请求规则弹窗异常", ex);
            App.MainWindowInstance?.ShowToast("操作异常", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _isDialogOpen = false;
        }
    }
}
