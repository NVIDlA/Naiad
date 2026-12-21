using System.Net;

namespace Tideway.Core.Services;

public static class DomainUtils
{
    private static readonly HashSet<string> MultiPartTlds = new(StringComparer.OrdinalIgnoreCase)
    {
        "com.cn", "net.cn", "org.cn", "gov.cn", "edu.cn", "ac.cn",
        "com.hk", "com.tw", "org.tw", "edu.tw", "gov.tw",
        "co.uk", "org.uk", "ac.uk", "gov.uk",
        "co.jp", "ne.jp", "or.jp", "ac.jp", "go.jp",
        "co.kr", "or.kr", "com.au", "net.au", "org.au",
        "com.sg", "com.my", "com.br", "com.mx", "co.nz", "co.in"
    };

    public static string NormalizeHost(string? host, string? sniffHost, string? destinationIp)
    {
        var raw = !string.IsNullOrWhiteSpace(host)
            ? host
            : !string.IsNullOrWhiteSpace(sniffHost)
                ? sniffHost
                : destinationIp ?? "unknown";

        raw = raw.Trim().TrimEnd('.').ToLowerInvariant();
        var colonIdx = raw.IndexOf(':');
        if (colonIdx > 0 && !raw.Contains(']') && raw.Count(c => c == ':') == 1)
        {
            raw = raw[..colonIdx];
        }
        return string.IsNullOrEmpty(raw) ? "unknown" : raw;
    }

    public static string ExtractRootDomain(string normalizedHost)
    {
        if (string.IsNullOrWhiteSpace(normalizedHost) ||
            normalizedHost == "unknown" ||
            IPAddress.TryParse(normalizedHost, out _))
        {
            return normalizedHost;
        }

        var parts = normalizedHost.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2)
        {
            return normalizedHost;
        }

        var lastTwo = $"{parts[^2]}.{parts[^1]}";
        if (MultiPartTlds.Contains(lastTwo) && parts.Length >= 3)
        {
            return $"{parts[^3]}.{lastTwo}";
        }

        return lastTwo;
    }

    public static bool IsIpAddress(string value) => IPAddress.TryParse(value, out _);

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024.0 && idx < units.Length - 1)
        {
            val /= 1024.0;
            idx++;
        }
        return idx == 0 ? $"{bytes} B" : $"{val:F2} {units[idx]}";
    }

    public static string FormatSpeed(long bytesPerSec)
    {
        return $"{FormatBytes(bytesPerSec)}/s";
    }
}
