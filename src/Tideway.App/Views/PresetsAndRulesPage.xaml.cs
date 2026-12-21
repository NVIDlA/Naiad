using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Tideway.App.Services;
using Tideway.Core.Models;
using Tideway.Core.Services;
using Windows.UI;

namespace Tideway.App.Views;

public sealed class PresetCardView
{
    public string PresetId { get; init; } = "";
    public string IconGlyph { get; init; } = "\uEA18";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string RuleCountText { get; init; } = "";
    public bool IsEnabled { get; init; }
}

public sealed class ManagedRuleRowView
{
    public string RuleId { get; init; } = "";
    public bool Enabled { get; init; }
    public string RuleExpression { get; init; } = "";
    public string SourceLabel { get; init; } = "";
    public string ActionBadge { get; init; } = "";
    public SolidColorBrush ActionBrush { get; init; } = new(Color.FromArgb(255, 130, 130, 130));
}

public sealed partial class PresetsAndRulesPage : Page
{
    private readonly TidewayController _controller = App.Controller;
    private bool _isBusy;

    public PresetsAndRulesPage()
    {
        InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await _controller.RefreshRulesCacheAsync();
        RenderPresets();
        RenderRules();
    }

    private void RenderPresets()
    {
        var loc = _controller.Localization;
        var presetViews = _controller.BuiltinPresets.Select(p => new PresetCardView
        {
            PresetId = p.Id,
            IconGlyph = string.IsNullOrWhiteSpace(p.IconGlyph) ? "\uEA18" : p.IconGlyph,
            Name = loc.ResolveDict(p.Name, p.Id),
            Description = loc.ResolveDict(p.Description, ""),
            RuleCountText = $"{p.Rules.Count} 条规则",
            IsEnabled = _controller.EnabledPresetIds.Contains(p.Id)
        }).ToList();
        PresetsRepeater.ItemsSource = presetViews;
    }

    private void RenderRules()
    {
        var compiler = new RuleCompilerEngine();
        var groups = _controller.ProxyGroups.Select(g => g.Name).ToList();
        var fallback = _controller.GetDefaultProxyGroupName();

        var rules = _controller.CachedRules;
        RuleSummaryText.Text = $"共 {rules.Count} 条规则（已启用 {rules.Count(r => r.Enabled)} 条）";
        EmptyRulesHint.Visibility = rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var ruleViews = rules.Select(r =>
        {
            var single = compiler.Compile([r with { Enabled = true }], groups, fallback);
            var expr = single.CompiledLines.FirstOrDefault() ?? $"{r.Scope} {r.TargetValue}";
            var (badge, brush) = r.Action switch
            {
                RuleAction.Direct => ("直连 DIRECT", new SolidColorBrush(Color.FromArgb(255, 16, 185, 129))),
                RuleAction.Proxy => ($"代理 {r.PolicyGroup ?? fallback}", new SolidColorBrush(Color.FromArgb(255, 0, 120, 212))),
                _ => ("阻断 REJECT", new SolidColorBrush(Color.FromArgb(255, 220, 38, 38)))
            };

            return new ManagedRuleRowView
            {
                RuleId = r.Id,
                Enabled = r.Enabled,
                RuleExpression = expr,
                SourceLabel = string.IsNullOrWhiteSpace(r.PresetId) ? $"自定义 · {r.Note}" : $"预设包 · {r.PresetId}",
                ActionBadge = badge,
                ActionBrush = brush
            };
        }).ToList();

        RulesRepeater.ItemsSource = ruleViews;
    }

    private async void OnPresetToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch sw || !sw.IsLoaded || sw.Tag is not string presetId) return;

        // 防止 ItemsRepeater 异步初始化绑定时误触发 Toggled 事件
        var currentlyEnabled = _controller.EnabledPresetIds.Contains(presetId);
        if (sw.IsOn == currentlyEnabled) return;
        if (_isBusy) return;

        var preset = _controller.BuiltinPresets.FirstOrDefault(p => p.Id == presetId);
        if (preset is null) return;

        _isBusy = true;
        sw.IsEnabled = false;
        try
        {
            AppLogger.Info("Presets", $"用户切换预设 {presetId} -> {sw.IsOn}");
            var res = await _controller.TogglePresetAsync(preset, sw.IsOn);
            App.MainWindowInstance?.ShowToast(
                res.Success ? "预设已生效" : "预设应用失败",
                res.Message,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            RenderRules();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Presets", $"切换预设异常: {presetId}", ex);
            App.MainWindowInstance?.ShowToast("操作异常", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            sw.IsEnabled = true;
            _isBusy = false;
        }
    }

    private async void OnRuleCheckClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || sender is not CheckBox cb || cb.Tag is not string ruleId) return;
        var rule = _controller.CachedRules.FirstOrDefault(r => r.Id == ruleId);
        if (rule is null) return;
        var targetEnabled = cb.IsChecked == true;
        if (rule.Enabled == targetEnabled) return;

        _isBusy = true;
        try
        {
            var res = await _controller.ToggleRuleEnabledAsync(rule, targetEnabled);
            App.MainWindowInstance?.ShowToast(
                res.Success ? "规则状态已更新" : "重载失败",
                res.Message,
                res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            RenderRules();
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async void OnDeleteRuleClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || sender is not Button btn || btn.Tag is not string ruleId) return;
        _isBusy = true;
        try
        {
            var res = await _controller.DeleteRuleAsync(ruleId);
            App.MainWindowInstance?.ShowToast("已删除规则", res.Message);
            RenderPresets();
            RenderRules();
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async void OnReapplyAllClick(object sender, RoutedEventArgs e)
    {
        var res = await _controller.ApplyAllRulesToClientAsync("ManualReapply");
        App.MainWindowInstance?.ShowToast(
            res.Success ? "热重载成功" : "热重载失败",
            res.Message,
            res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    private async void OnPreviewYamlClick(object sender, RoutedEventArgs e)
    {
        var compiled = _controller.PreviewCompiledRules();
        var yamlText = compiled.CompiledLines.Count == 0
            ? "# 当前无托管规则（Merge.yaml 保持原样）"
            : "find-process-mode: always\nprepend-rules:\n" +
              string.Join("\n", compiled.CompiledLines.Select(l => $"  - \"{l}\""));

        if (compiled.Warnings.Count > 0)
        {
            yamlText += "\n\n# 警告:\n" + string.Join("\n", compiled.Warnings.Select(w => $"# - {w}"));
        }

        var box = new TextBox
        {
            Text = yamlText,
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            MinWidth = 520,
            MaxHeight = 400
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "将注入 Clash Merge.yaml 的托管规则预览",
            Content = new ScrollViewer { Content = box, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = "关闭"
        };
        await dialog.ShowAsync();
    }
}
