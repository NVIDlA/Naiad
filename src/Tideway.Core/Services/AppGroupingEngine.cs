using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tideway.Core.Models;

namespace Tideway.Core.Services;

public sealed class AppGroupingEngine
{
    private readonly Dictionary<string, AppGroupingDefinition> _processToGroup = new(StringComparer.OrdinalIgnoreCase);

    public AppGroupingEngine(IEnumerable<AppGroupingDefinition>? builtinGroups = null)
    {
        if (builtinGroups is not null)
        {
            LoadDefinitions(builtinGroups);
        }
    }

    public void LoadDefinitions(IEnumerable<AppGroupingDefinition> definitions)
    {
        _processToGroup.Clear();
        foreach (var def in definitions)
        {
            foreach (var proc in def.Processes)
            {
                if (!string.IsNullOrWhiteSpace(proc))
                {
                    _processToGroup[proc.Trim().ToLowerInvariant()] = def;
                }
            }
        }
    }

    public static AppGroupingEngine LoadFromJsonFile(string path)
    {
        if (!File.Exists(path))
        {
            return new AppGroupingEngine();
        }

        var json = File.ReadAllText(path, Encoding.UTF8);
        var defs = JsonSerializer.Deserialize<List<AppGroupingDefinition>>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        return new AppGroupingEngine(defs);
    }

    public (string GroupKey, string DisplayName, string NormalizedExeName) ResolveGroup(
        string? rawProcessName,
        string? exePath,
        string? productName = null,
        string? uwpFamilyName = null)
    {
        var exeName = ExtractExeName(rawProcessName, exePath);
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return ("system:unknown", "Unknown Process", "unknown");
        }

        var lowerExe = exeName.ToLowerInvariant();
        if (_processToGroup.TryGetValue(lowerExe, out var builtin))
        {
            return (builtin.GroupKey, builtin.DisplayName, lowerExe);
        }

        if (!string.IsNullOrWhiteSpace(uwpFamilyName))
        {
            var uwpName = !string.IsNullOrWhiteSpace(productName)
                ? productName.Trim()
                : Path.GetFileNameWithoutExtension(exeName);
            return ($"uwp:{uwpFamilyName.ToLowerInvariant()}", uwpName, lowerExe);
        }

        var displayName = !string.IsNullOrWhiteSpace(productName)
            ? productName.Trim()
            : ToFriendlyName(Path.GetFileNameWithoutExtension(exeName));

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var dir = Path.GetDirectoryName(exePath)?.Trim().ToLowerInvariant() ?? "";
            if (!IsSharedSystemDirectory(dir) && !string.IsNullOrWhiteSpace(productName))
            {
                var keyHash = ComputeShortHash($"{dir}|{productName.Trim().ToLowerInvariant()}");
                return ($"dir:{keyHash}", displayName, lowerExe);
            }
        }

        return ($"exe:{lowerExe}", displayName, lowerExe);
    }

    private static string ExtractExeName(string? rawProcessName, string? exePath)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var fromPath = Path.GetFileName(exePath);
            if (!string.IsNullOrWhiteSpace(fromPath)) return fromPath;
        }

        if (!string.IsNullOrWhiteSpace(rawProcessName))
        {
            var cleaned = Path.GetFileName(rawProcessName.Trim());
            return cleaned;
        }

        return string.Empty;
    }

    private static bool IsSharedSystemDirectory(string dirLower)
    {
        if (string.IsNullOrWhiteSpace(dirLower)) return true;
        return dirLower.EndsWith(@"\windows\system32") ||
               dirLower.EndsWith(@"\windows\syswow64") ||
               dirLower.EndsWith(@"\windows") ||
               dirLower.EndsWith(@"\program files") ||
               dirLower.EndsWith(@"\program files (x86)");
    }

    private static string ToFriendlyName(string nameWithoutExt)
    {
        if (string.IsNullOrWhiteSpace(nameWithoutExt)) return "Unknown";
        return char.ToUpperInvariant(nameWithoutExt[0]) + nameWithoutExt[1..];
    }

    private static string ComputeShortHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..12].ToLowerInvariant();
    }
}
