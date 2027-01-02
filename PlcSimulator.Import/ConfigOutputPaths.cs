namespace PlcSimulator.Import;

/// <summary>
/// 调试台「配置生成」的默认输出路径与路径解析辅助方法。
/// <para>
/// 统一将默认输出目录固定在应用程序所在目录（<see cref="AppContext.BaseDirectory"/>）下的
/// <c>config</c> 子目录，避免受进程当前工作目录影响。命令行工具 <c>PlcSimulator.Import</c>
/// 仍保留其显式 <c>-o/--output</c> 与工作目录相对路径语义，不调用本类。
/// </para>
/// </summary>
public static class ConfigOutputPaths
{
    public const string DefaultConfigFolderName = "config";
    public const string DefaultConveyorFileName = "simulator.generated.json";

    /// <summary>应用程序所在目录下的默认 <c>config</c> 目录绝对路径。</summary>
    public static string DefaultConfigDirectory => GetDefaultDirectory();

    /// <summary>返回指定应用根目录（默认 <see cref="AppContext.BaseDirectory"/>）下的 <c>config</c> 目录绝对路径。</summary>
    public static string GetDefaultDirectory(string? appBaseDirectory = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory;
        return Path.GetFullPath(Path.Combine(baseDir, DefaultConfigFolderName));
    }

    /// <summary>按设备类型与传输方式返回默认配置文件名。</summary>
    public static string GetDefaultFileName(bool isSrm, string? transport = null)
    {
        if (!isSrm)
        {
            return DefaultConveyorFileName;
        }

        string? normalizedTransport = string.IsNullOrWhiteSpace(transport)
            ? null
            : transport.Trim().ToLowerInvariant();
        return normalizedTransport is null
            ? "simulator.srm.generated.json"
            : $"simulator.srm.{normalizedTransport}.generated.json";
    }

    /// <summary>返回应用程序目录下 <c>config</c> 子目录中的默认输出配置绝对路径。</summary>
    public static string GetDefaultOutputPath(
        bool isSrm = false,
        string? transport = null,
        string? appBaseDirectory = null)
        => Path.Combine(GetDefaultDirectory(appBaseDirectory), GetDefaultFileName(isSrm, transport));

    /// <summary>根据拖入的源表格文件生成应用程序目录 <c>config</c> 子目录下的默认输出绝对路径。</summary>
    public static string GetDefaultOutputPathForSource(string sourceFilePath, string? appBaseDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);

        string baseName = Path.GetFileNameWithoutExtension(sourceFilePath);
        string fileName = string.IsNullOrWhiteSpace(baseName)
            ? DefaultConveyorFileName
            : $"{baseName}.simulator.json";
        return Path.Combine(GetDefaultDirectory(appBaseDirectory), fileName);
    }

    /// <summary>
    /// 解析 GUI 中的输出路径：留空时使用默认绝对路径；输入相对路径时以应用根目录
    /// （默认 <see cref="AppContext.BaseDirectory"/>）为基准解析；绝对路径直接规范化。
    /// </summary>
    public static string ResolveOutputPath(
        string? rawOutputPath,
        bool isSrm = false,
        string? transport = null,
        string? appBaseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(rawOutputPath))
        {
            return GetDefaultOutputPath(isSrm, transport, appBaseDirectory);
        }

        string trimmed = rawOutputPath.Trim();
        if (Path.IsPathFullyQualified(trimmed))
        {
            return Path.GetFullPath(trimmed);
        }

        string baseDir = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory;
        return Path.GetFullPath(trimmed, baseDir);
    }

    /// <summary>
    /// 判断上次保存的输出路径是否适合直接复用：仅接受完全限定且父目录存在的路径，
    /// 避免旧版设置里残留的相对路径（如 <c>config\simulator.generated.json</c>）受工作目录影响。
    /// </summary>
    public static bool ShouldReuseSavedOutputPath(string? savedOutputPath)
    {
        if (string.IsNullOrWhiteSpace(savedOutputPath))
        {
            return false;
        }

        string trimmed = savedOutputPath.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            return false;
        }

        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(trimmed));
            return !string.IsNullOrEmpty(directory) && Directory.Exists(directory);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
