using System.Text;
using System.Text.Json;
using PlcSimulator.Core.Configuration;

namespace PlcSimulator.Core.Protocols;

/// <summary>
/// 协议解析与外部协议库管理：优先级为 内联 protocols > 外部协议库目录 > 内置预设。
/// </summary>
public static class ProtocolCatalog
{
    public const string DefaultRelativeLibraryDirectory = "config/protocols";

    public static string GetDefaultLibraryDirectory(string? configBaseDir = null)
    {
        if (!string.IsNullOrWhiteSpace(configBaseDir))
        {
            string full = Path.GetFullPath(configBaseDir);
            if (string.Equals(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), "config", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(full, "protocols");
            }

            string candidate = Path.Combine(full, "config", "protocols");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        string cwdCandidate = Path.GetFullPath(DefaultRelativeLibraryDirectory);
        if (Directory.Exists(cwdCandidate))
        {
            return cwdCandidate;
        }

        string baseCandidate = Path.Combine(AppContext.BaseDirectory, DefaultRelativeLibraryDirectory);
        if (Directory.Exists(baseCandidate))
        {
            return baseCandidate;
        }

        return cwdCandidate;
    }

    public static IReadOnlyList<string> GetSearchDirectories(
        SimulatorConfig? config = null,
        string? configBaseDir = null)
    {
        List<string> candidates = [];

        if (!string.IsNullOrWhiteSpace(config?.ProtocolDirectory))
        {
            string dir = config.ProtocolDirectory;
            candidates.Add(Path.IsPathRooted(dir) || string.IsNullOrWhiteSpace(configBaseDir)
                ? Path.GetFullPath(dir)
                : Path.GetFullPath(Path.Combine(configBaseDir, dir)));
        }

        if (!string.IsNullOrWhiteSpace(configBaseDir))
        {
            candidates.Add(Path.GetFullPath(Path.Combine(configBaseDir, "protocols")));
            candidates.Add(Path.GetFullPath(Path.Combine(configBaseDir, "config", "protocols")));
        }

        candidates.Add(Path.GetFullPath(DefaultRelativeLibraryDirectory));
        candidates.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, DefaultRelativeLibraryDirectory)));

        List<string> unique = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string path in candidates)
        {
            if (seen.Add(path))
            {
                unique.Add(path);
            }
        }

        return unique;
    }

    public static IReadOnlyList<ProtocolDefinition> LoadLibraryProtocols(
        SimulatorConfig? config = null,
        string? configBaseDir = null,
        List<string>? loadErrors = null)
    {
        List<ProtocolDefinition> loaded = [];
        HashSet<string> seenNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (string directory in GetSearchDirectories(config, configBaseDir))
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            string[] files = Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            foreach (string file in files)
            {
                try
                {
                    ProtocolDefinition protocol = LoadFromFile(file);
                    if (seenNames.Add(protocol.Name))
                    {
                        loaded.Add(protocol);
                    }
                }
                catch (Exception ex)
                {
                    loadErrors?.Add($"加载协议文件 {file} 失败：{ex.Message}");
                }
            }
        }

        return loaded;
    }

    public static ProtocolDefinition LoadFromFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string json = File.ReadAllText(filePath);
        ProtocolDefinition protocol = JsonSerializer.Deserialize<ProtocolDefinition>(json, ProtocolDefinition.SerializerOptions)
            ?? throw new InvalidDataException("协议文件内容为空或不是有效的 JSON 对象。");

        if (string.IsNullOrWhiteSpace(protocol.Name))
        {
            protocol.Name = Path.GetFileNameWithoutExtension(filePath);
        }

        if (string.IsNullOrWhiteSpace(protocol.DisplayName))
        {
            protocol.DisplayName = protocol.Name;
        }

        protocol.SourcePath = Path.GetFullPath(filePath);
        return protocol;
    }

    public static string SaveToLibrary(ProtocolDefinition protocol, string directory)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        ProtocolValidationResult validation = ProtocolValidator.Validate(protocol);
        if (!validation.IsValid)
        {
            throw new InvalidDataException(string.Join("；", validation.Errors));
        }

        string safeFileName = MakeSafeFileName(protocol.Name) + ".json";
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, safeFileName);
        string json = JsonSerializer.Serialize(protocol, ProtocolDefinition.SerializerOptions);
        File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        protocol.SourcePath = Path.GetFullPath(path);
        return protocol.SourcePath;
    }

    public static bool DeleteFromLibrary(ProtocolDefinition protocol)
    {
        ArgumentNullException.ThrowIfNull(protocol);

        if (protocol.IsBuiltIn || string.IsNullOrWhiteSpace(protocol.SourcePath) || !File.Exists(protocol.SourcePath))
        {
            return false;
        }

        File.Delete(protocol.SourcePath);
        return true;
    }

    public static IReadOnlyList<ProtocolDefinition> ListAll(
        ProtocolDeviceKind? deviceKind = null,
        SimulatorConfig? config = null,
        string? configBaseDir = null,
        List<string>? loadErrors = null)
    {
        Dictionary<string, ProtocolDefinition> byName = new(StringComparer.OrdinalIgnoreCase);

        foreach (ProtocolDefinition builtIn in BuiltInProtocols.All)
        {
            byName[builtIn.Name] = builtIn;
        }

        foreach (ProtocolDefinition external in LoadLibraryProtocols(config, configBaseDir, loadErrors))
        {
            byName[external.Name] = external;
        }

        if (config?.Protocols is not null)
        {
            foreach ((string key, ProtocolDefinition inline) in config.Protocols)
            {
                if (string.IsNullOrWhiteSpace(inline.Name))
                {
                    inline.Name = key;
                }

                byName[inline.Name] = inline;
            }
        }

        IEnumerable<ProtocolDefinition> result = byName.Values;
        if (deviceKind is ProtocolDeviceKind kind)
        {
            result = result.Where(p => p.DeviceKind == kind || p.DeviceKind == ProtocolDeviceKind.Custom);
        }

        return [.. result
            .OrderByDescending(static p => p.IsBuiltIn)
            .ThenBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public static bool TryResolve(
        string name,
        SimulatorConfig? config,
        string? configBaseDir,
        out ProtocolDefinition protocol)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            protocol = null!;
            return false;
        }

        // 1. 内联协议（key 或 Name / Aliases）
        if (config?.Protocols is not null)
        {
            if (config.Protocols.TryGetValue(name, out ProtocolDefinition? exact) && exact is not null)
            {
                if (string.IsNullOrWhiteSpace(exact.Name))
                {
                    exact.Name = name;
                }

                protocol = exact;
                return true;
            }

            foreach ((string key, ProtocolDefinition candidate) in config.Protocols)
            {
                if (string.IsNullOrWhiteSpace(candidate.Name))
                {
                    candidate.Name = key;
                }

                if (candidate.MatchesName(name))
                {
                    protocol = candidate;
                    return true;
                }
            }
        }

        // 2. 外部协议库
        IReadOnlyList<ProtocolDefinition> library = LoadLibraryProtocols(config, configBaseDir);
        foreach (ProtocolDefinition candidate in library)
        {
            if (candidate.MatchesName(name))
            {
                protocol = candidate;
                return true;
            }
        }

        // 3. 内置预设
        foreach (ProtocolDefinition builtIn in BuiltInProtocols.All)
        {
            if (builtIn.MatchesName(name))
            {
                protocol = builtIn;
                return true;
            }
        }

        protocol = null!;
        return false;
    }

    public static ProtocolDefinition Resolve(
        string name,
        SimulatorConfig? config = null,
        string? configBaseDir = null)
    {
        if (TryResolve(name, config, configBaseDir, out ProtocolDefinition protocol))
        {
            return protocol;
        }

        IReadOnlyList<ProtocolDefinition> available = ListAll(config: config, configBaseDir: configBaseDir);
        throw new ArgumentException(
            $"未知的对接协议 \"{name}\"。可用：{string.Join(", ", available.Select(static p => p.Name))}。");
    }

    private static string MakeSafeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            builder.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        return builder.Length == 0 ? "custom-protocol" : builder.ToString();
    }
}
