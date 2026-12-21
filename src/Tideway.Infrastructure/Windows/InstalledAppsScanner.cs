using Microsoft.Win32;
using Tideway.Core.Interfaces;
using Tideway.Core.Models;

namespace Tideway.Infrastructure.Windows;

public sealed class InstalledAppsScanner : IInstalledAppScanner
{
    public Task<IReadOnlyList<InstalledAppInfo>> ScanInstalledAppsAsync(CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<InstalledAppInfo>>(() =>
        {
            var results = new Dictionary<string, InstalledAppInfo>(StringComparer.OrdinalIgnoreCase);

            ScanRegistryRoot(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", results, ct);
            ScanRegistryRoot(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", results, ct);
            ScanRegistryRoot(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", results, ct);

            ScanUwpPackages(results, ct);

            return results.Values
                .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    private static void ScanRegistryRoot(
        RegistryKey root,
        string subKeyPath,
        Dictionary<string, InstalledAppInfo> results,
        CancellationToken ct)
    {
        try
        {
            using var key = root.OpenSubKey(subKeyPath);
            if (key is null) return;

            foreach (var name in key.GetSubKeyNames())
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    using var appKey = key.OpenSubKey(name);
                    if (appKey is null) continue;

                    var sysComponent = appKey.GetValue("SystemComponent");
                    if (sysComponent is int sc && sc == 1) continue;

                    var displayName = appKey.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(displayName)) continue;
                    if (displayName.StartsWith("KB", StringComparison.OrdinalIgnoreCase) ||
                        displayName.Contains("Redistributable", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var publisher = appKey.GetValue("Publisher") as string;
                    var displayIcon = CleanIconPath(appKey.GetValue("DisplayIcon") as string);
                    var installLoc = appKey.GetValue("InstallLocation") as string;

                    string? exePath = null;
                    if (!string.IsNullOrWhiteSpace(displayIcon) &&
                        displayIcon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(displayIcon) &&
                        !IsUninstaller(displayIcon))
                    {
                        exePath = displayIcon;
                    }
                    else if (!string.IsNullOrWhiteSpace(installLoc) && Directory.Exists(installLoc))
                    {
                        exePath = FindPrimaryExeInDirectory(installLoc, displayName);
                    }

                    if (string.IsNullOrWhiteSpace(exePath)) continue;

                    var exeName = Path.GetFileName(exePath);
                    if (!results.ContainsKey(exePath))
                    {
                        results[exePath] = new InstalledAppInfo(
                            displayName.Trim(),
                            exeName,
                            exePath,
                            publisher?.Trim(),
                            false,
                            null,
                            File.Exists(displayIcon) ? displayIcon : null);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static void ScanUwpPackages(Dictionary<string, InstalledAppInfo> results, CancellationToken ct)
    {
        try
        {
            var pm = new global::Windows.Management.Deployment.PackageManager();
            var packages = pm.FindPackagesForUser(string.Empty);
            foreach (var pkg in packages)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    if (pkg.IsFramework || pkg.IsResourcePackage || pkg.IsBundle) continue;
                    var displayName = pkg.DisplayName;
                    if (string.IsNullOrWhiteSpace(displayName)) continue;
                    if (pkg.Id.FamilyName.StartsWith("Microsoft.UI.", StringComparison.OrdinalIgnoreCase) ||
                        pkg.Id.FamilyName.StartsWith("Microsoft.VCLibs", StringComparison.OrdinalIgnoreCase) ||
                        pkg.Id.FamilyName.StartsWith("Microsoft.NET.", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var installPath = pkg.InstalledLocation?.Path;
                    if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath)) continue;

                    var exePath = FindPrimaryExeInDirectory(installPath, displayName);
                    if (string.IsNullOrWhiteSpace(exePath)) continue;

                    string? logoPath = null;
                    try
                    {
                        var logoUri = pkg.Logo;
                        if (logoUri is not null && logoUri.IsFile && File.Exists(logoUri.LocalPath))
                        {
                            logoPath = logoUri.LocalPath;
                        }
                    }
                    catch { }

                    if (!results.ContainsKey(exePath))
                    {
                        results[exePath] = new InstalledAppInfo(
                            displayName.Trim(),
                            Path.GetFileName(exePath),
                            exePath,
                            pkg.PublisherDisplayName,
                            true,
                            pkg.Id.FamilyName,
                            logoPath);
                    }
                }
                catch { }
            }
        }
        catch
        {
            // 非支持环境跳过 UWP 枚举
        }
    }

    private static string? CleanIconPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().Trim('"');
        var commaIdx = s.LastIndexOf(',');
        if (commaIdx > 0 && int.TryParse(s[(commaIdx + 1)..].Trim(), out _))
        {
            s = s[..commaIdx].Trim().Trim('"');
        }
        return s;
    }

    private static bool IsUninstaller(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        return name.Contains("unins") || name.Contains("setup") || name.Contains("uninstall") || name == "msiexec";
    }

    private static string? FindPrimaryExeInDirectory(string dir, string displayName)
    {
        try
        {
            var exes = Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly)
                .Where(f => !IsUninstaller(f))
                .ToList();
            if (exes.Count == 0) return null;

            var cleanName = displayName.Replace(" ", "").ToLowerInvariant();
            var match = exes.FirstOrDefault(e =>
                Path.GetFileNameWithoutExtension(e).Replace(" ", "").ToLowerInvariant() == cleanName);
            return match ?? exes.OrderByDescending(e => new FileInfo(e).Length).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }
}
