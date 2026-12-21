using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Tideway.App.Services;
using Tideway.Infrastructure.Windows;

namespace Tideway.App.Views;

public sealed class BackupRowView
{
    public string BackupId { get; init; } = "";
    public string ReasonRaw { get; init; } = "";
    public string TimeAndReason { get; init; } = "";
    public string PathText { get; init; } = "";
}

public sealed partial class SettingsPage : Page
{
    private readonly TidewayController _controller = App.Controller;
    private List<BackupRowView> _allBackups = [];
    private bool _suppressEvents = true;

    public SettingsPage()
    {
        InitializeComponent();
        AboutBrandIcon.Source = App.LoadBrandIcon(48);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await LoadStateAsync();
    }

    private async Task LoadStateAsync()
    {
        _suppressEvents = true;
        try
        {
            RenderConnectionInfo();

            FindProcessSwitch.IsOn = _controller.EnsureFindProcessAlways;
            AutoStartSwitch.IsOn = StartupManager.IsAutoStartEnabled();
            CloseToTraySwitch.IsOn = _controller.CloseToTray;

            ThemeCombo.SelectedIndex = _controller.ThemePreference switch
            {
                "Light" => 1,
                "Dark" => 2,
                _ => 0
            };

            LangCombo.SelectedIndex = _controller.Localization.CurrentLanguage switch
            {
                "zh-TW" => 1,
                "en-US" => 2,
                _ => 0
            };

            var backups = await _controller.TrafficRepo.GetBackupRecordsAsync(50);
            _allBackups = backups.Select(b => new BackupRowView
            {
                BackupId = b.Id,
                ReasonRaw = b.Reason,
                TimeAndReason = $"{DateTimeOffset.FromUnixTimeSeconds(b.CreatedUtc).ToLocalTime():yyyy-MM-dd HH:mm:ss} · {b.Reason}",
                PathText = b.BackupFilePath
            }).ToList();
            BackupsExpanderTitle.Text = $"历史配置快照（共 {_allBackups.Count} 份）";
            ApplyBackupFilter();
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void OnBackupFilterChanged(object sender, object e)
    {
        if (!_suppressEvents) ApplyBackupFilter();
    }

    private void ApplyBackupFilter()
    {
        if (NoBackupsHint is null || BackupsRepeater is null) return;
        var q = BackupSearchBox?.Text?.Trim() ?? "";
        var typeTag = (BackupTypeCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";

        var filtered = _allBackups.Where(b =>
        {
            var typeOk = typeTag switch
            {
                "preset" => b.ReasonRaw.StartsWith("Preset:", StringComparison.OrdinalIgnoreCase),
                "app" => b.ReasonRaw.StartsWith("SetAppPolicy:", StringComparison.OrdinalIgnoreCase),
                "sub" => b.ReasonRaw.StartsWith("SubRule:", StringComparison.OrdinalIgnoreCase),
                "other" => !b.ReasonRaw.StartsWith("Preset:", StringComparison.OrdinalIgnoreCase)
                           && !b.ReasonRaw.StartsWith("SetAppPolicy:", StringComparison.OrdinalIgnoreCase)
                           && !b.ReasonRaw.StartsWith("SubRule:", StringComparison.OrdinalIgnoreCase),
                _ => true
            };
            if (!typeOk) return false;

            if (string.IsNullOrEmpty(q)) return true;
            return b.TimeAndReason.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   b.PathText.Contains(q, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        NoBackupsHint.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BackupsRepeater.ItemsSource = filtered;
    }

    private void RenderConnectionInfo()
    {
        var info = _controller.ConnectionInfo;
        if (info is null)
        {
            DetectedClientTitle.Text = "未检测到运行中的 Clash 客户端";
            DetectedClientDetail.Text = "请确认 Clash Verge Rev (2.x) 正在运行，或展开下方手动指定 HTTP API。";
        }
        else
        {
            DetectedClientTitle.Text = $"已自动连接：{info.ClientName} {info.ClientVersion}（内核 {info.CoreVersion}）";
            DetectedClientDetail.Text =
                $"通信通道：{info.Transport} · 混合端口：{info.MixedPort} · TUN：{(info.TunEnabled ? "已开启" : "未开启")}\n" +
                $"覆写文件：{info.OverrideFilePath ?? "未关联"}";
        }
    }

    private async void OnRedetectClick(object sender, RoutedEventArgs e)
    {
        var ok = await _controller.RedetectAsync();
        RenderConnectionInfo();
        App.MainWindowInstance?.ShowToast(
            ok ? "自动发现成功" : "未检测到 Clash",
            ok ? $"已连接 {_controller.ConnectionInfo?.ClientName} ({_controller.ConnectionInfo?.CoreVersion})" : "未发现可用的 Clash 管道或端口。",
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private async void OnManualConnectClick(object sender, RoutedEventArgs e)
    {
        var url = ManualUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url)) return;

        var (ok, msg) = await _controller.ConnectManualHttpAsync(url, ManualSecretBox.Password);
        RenderConnectionInfo();
        App.MainWindowInstance?.ShowToast(
            ok ? "手动连接成功" : "连接失败",
            msg,
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    private async void OnFindProcessToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _controller.EnsureFindProcessAlways = FindProcessSwitch.IsOn;
        await _controller.SaveSettingAsync("ensure_find_process_always", FindProcessSwitch.IsOn.ToString());
    }

    private async void OnRestoreBackupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string backupId) return;
        var res = await _controller.RestoreBackupAsync(backupId);
        App.MainWindowInstance?.ShowToast(
            res.Success ? "已恢复配置快照" : "恢复失败",
            res.Message,
            res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    private async void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (ThemeCombo.SelectedItem is ComboBoxItem item && item.Tag is string pref)
        {
            App.MainWindowInstance?.ApplyThemePreference(pref);
            await _controller.SaveSettingAsync("theme", pref);
        }
    }

    private async void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (LangCombo.SelectedItem is ComboBoxItem item && item.Tag is string lang)
        {
            await _controller.SaveSettingAsync("language", lang);
            _controller.Localization.SetLanguage(lang, notify: true);
        }
    }

    private void OnAutoStartToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        try
        {
            StartupManager.SetAutoStart(AutoStartSwitch.IsOn, silentStart: true);
        }
        catch (Exception ex)
        {
            App.MainWindowInstance?.ShowToast("开机自启设置失败", ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void OnCloseToTrayToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _controller.CloseToTray = CloseToTraySwitch.IsOn;
        await _controller.SaveSettingAsync("close_to_tray", CloseToTraySwitch.IsOn.ToString());
    }

    private async void OnRescanAppsClick(object sender, RoutedEventArgs e)
    {
        await _controller.ScanAndCacheInstalledAppsAsync();
        App.MainWindowInstance?.ShowToast("扫描完成", "已更新本机已安装软件列表与高清图标缓存。");
    }

    private void OnOpenLogsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppLogger.LogDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = AppLogger.LogDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            App.MainWindowInstance?.ShowToast("打开日志目录失败", ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "确认清空历史流量统计？",
            Content = "此操作将清空所有历史小时/天级流量统计记录（不会删除你的分流规则），且不可恢复。",
            PrimaryButtonText = "确认清空",
            CloseButtonText = "取消"
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await _controller.TrafficRepo.ClearTrafficHistoryAsync();
            App.MainWindowInstance?.ShowToast("已清空", "历史流量统计数据已重置。");
        }
    }
}
