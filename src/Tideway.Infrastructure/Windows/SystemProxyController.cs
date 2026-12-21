using System.Runtime.InteropServices;
using Microsoft.Win32;
using Tideway.Core.Interfaces;

namespace Tideway.Infrastructure.Windows;

public sealed class SystemProxyController : ISystemProxyController
{
    private const string InternetSettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_REFRESH = 37;

    private const string DefaultBypass =
        "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;<local>";

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    public (bool Enabled, string? Server, string? Bypass) GetCurrentState()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, writable: false);
        if (key is null) return (false, null, null);

        var enabled = key.GetValue("ProxyEnable") is int v && v == 1;
        var server = key.GetValue("ProxyServer") as string;
        var bypass = key.GetValue("ProxyOverride") as string;
        return (enabled, server, bypass);
    }

    public void SetSystemProxy(bool enabled, int port, string? bypass = null)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(InternetSettingsPath, writable: true);

        key.SetValue("ProxyEnable", enabled ? 1 : 0, RegistryValueKind.DWord);
        if (enabled && port > 0)
        {
            key.SetValue("ProxyServer", $"127.0.0.1:{port}", RegistryValueKind.String);
            var existingBypass = key.GetValue("ProxyOverride") as string;
            if (string.IsNullOrWhiteSpace(existingBypass))
            {
                key.SetValue("ProxyOverride", bypass ?? DefaultBypass, RegistryValueKind.String);
            }
        }

        InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
    }
}

public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "Tideway";

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(AppValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStart(bool enabled, bool silentStart = true)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

        if (enabled)
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                var arg = silentStart ? " --silent" : "";
                key.SetValue(AppValueName, $"\"{exePath}\"{arg}", RegistryValueKind.String);
            }
        }
        else
        {
            key.DeleteValue(AppValueName, throwOnMissingValue: false);
        }
    }
}
