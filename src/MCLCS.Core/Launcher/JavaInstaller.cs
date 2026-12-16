using System.Runtime.InteropServices;
using MCLCS.Core.Download;
using MCLCS.Core.Utils;

namespace MCLCS.Core.Launcher;

/// <summary>可选的 Java 发行商（用于自动安装）。</summary>
public enum JavaVendor
{
    /// <summary>自动：先 Temurin，失败再尝试 Oracle（全平台）。</summary>
    Auto,

    /// <summary>仅 Eclipse Temurin。</summary>
    Temurin,

    /// <summary>仅 Oracle JDK。</summary>
    Oracle
}

/// <summary>
/// Java 自动安装：当系统无满足要求的 Java 时，下载并解压 Eclipse Temurin 或 Oracle JDK。
/// 默认解压到 {gameRoot}/runtime/jdk-{major}，避免依赖系统安装/管理员权限。
/// </summary>
public static class JavaInstaller
{
    /// <summary>确保存在满足 minMajor 的 Java；不存在则尝试安装。返回可用的 JavaInfo。</summary>
    public static async Task<JavaInfo?> EnsureJavaAsync(int minMajor,
        string gameRoot,
        IDownloader downloader,
        ILogger? logger = null,
        CancellationToken ct = default)
        => await EnsureJavaAsync(minMajor, gameRoot, downloader, JavaVendor.Auto, logger, ct);

    /// <summary>确保存在满足 minMajor 的 Java；按首选发行商尝试安装。</summary>
    public static async Task<JavaInfo?> EnsureJavaAsync(int minMajor,
        string gameRoot,
        IDownloader downloader,
        JavaVendor preferred,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        // ★ issue #5-②：extraDirs 带上 gameRoot/runtime —— 自动安装的 Java 就落在这里，
        //   不传则下次检测不到、又重复下载一遍。
        var existing = await JavaDetector.FindBestAsync(minMajor, minMajor == 8,
            new[] { Path.Combine(gameRoot, "runtime") });
        if (existing is not null)
        {
            logger?.Log($"已找到可用 Java：{existing}");
            return existing;
        }

        logger?.Log($"未找到 Java ≥ {minMajor}，尝试自动安装（首选：{preferred}）…");

        // 按首选顺序尝试：Auto => Temurin 优先，再 Oracle；Oracle => 反之；Temurin => 仅 Temurin
        // Oracle 现已支持全平台（Windows ZIP / Linux·macOS tar.gz），不再用 Windows 守卫拦截回退。
        JavaInfo? result = null;
        if (preferred != JavaVendor.Oracle)
            result ??= await TryInstall(() => InstallTemurinAsync(minMajor, gameRoot, downloader, logger, ct), logger);
        if (result is null && preferred != JavaVendor.Temurin)
            result ??= await TryInstall(() => InstallOracleAsync(minMajor, gameRoot, downloader, logger, ct), logger);
        return result;
    }

    private static async Task<JavaInfo?> TryInstall(Func<Task<JavaInfo?>> action, ILogger? logger)
    {
        try { return await action(); }
        catch (Exception ex) { logger?.Log($"Java 安装失败：{ex.Message}"); return null; }
    }

    public static async Task<JavaInfo?> InstallTemurinAsync(int major,
        string gameRoot,
        IDownloader downloader,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        var os = OperatingSystem.IsWindows() ? "windows" : (OperatingSystem.IsMacOS() ? "mac" : "linux");
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x64";
        var url = $"{GameConstants.AdoptiumApiBase}/binary/latest/{major}/ga/{os}/{arch}/jdk/hotspot/normal/eclipse?archive_type=zip";

        var runtimeDir = Path.Combine(gameRoot, "runtime");
        Directory.CreateDirectory(runtimeDir);
        var zipPath = Path.Combine(runtimeDir, $"temurin-{major}.zip");

        logger?.Log($"下载 Temurin {major} 自 {url}");
        await downloader.DownloadAsync(new DownloadItem(new[] { url }, zipPath), null, ct);

        if (!HashUtil.IsZip(zipPath))
            throw new InvalidDataException("下载的 Java 安装包不是有效的 ZIP 文件");

        var extractDir = Path.Combine(runtimeDir, $"jdk-{major}");
        // 【修复】此前先把已有的 jdk-{major} 整个删掉再解压：解压途中失败 / 断电，
        // 用户原有的 Java 也没了。改为解压到暂存目录，成功后原子替换。
        var staging = Path.Combine(runtimeDir, $"jdk-{major}.staging");
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Unzip.ExtractToDirectory(zipPath, staging);
        File.Delete(zipPath);
        ReplaceDirectory(staging, extractDir);

        // 顶层文件夹形如 jdk-21.0.x+xx，将其内容归一到 extractDir
        FlattenSingleTopFolder(extractDir);

        var javaExeName = OperatingSystem.IsWindows() ? "java.exe" : "java";
        var javaExe = Path.Combine(extractDir, "bin", javaExeName);
        if (!File.Exists(javaExe))
            throw new FileNotFoundException("解压后未找到 java 可执行文件", javaExe);

        var (majorVer, raw) = await JavaDetector.QueryVersionAsync(javaExe);
        logger?.Log($"Temurin 安装完成：{raw} @ {javaExe}");

        return new JavaInfo { JavaExe = javaExe, MajorVersion = majorVer, RawVersion = raw };
    }

    /// <summary>
    /// 安装 Oracle JDK（全平台）：Windows 用 ZIP、Linux/macOS 用 tar.gz。
    /// Oracle 自 JDK 17/21 起 GA 直链对所有人免费，无需登录；latest 直链随更新保持可用。
    /// </summary>
    public static async Task<JavaInfo?> InstallOracleAsync(int major,
        string gameRoot,
        IDownloader downloader,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        var isWindows = OperatingSystem.IsWindows();
        var platform = isWindows ? "windows" : (OperatingSystem.IsMacOS() ? "macos" : "linux");
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x64";
        var ext = isWindows ? "zip" : "tar.gz";
        var url = OracleDownloadUrl(major, platform, arch);

        var runtimeDir = Path.Combine(gameRoot, "runtime");
        Directory.CreateDirectory(runtimeDir);
        var archivePath = Path.Combine(runtimeDir, $"oracle-{major}.{ext}");

        logger?.Log($"下载 Oracle JDK {major} 自 {url}");
        await downloader.DownloadAsync(new DownloadItem(new[] { url }, archivePath), null, ct);

        var extractDir = Path.Combine(runtimeDir, $"jdk-oracle-{major}");
        var staging = Path.Combine(runtimeDir, $"jdk-oracle-{major}.staging");
        if (Directory.Exists(staging)) Directory.Delete(staging, true);

        if (isWindows)
        {
            if (!HashUtil.IsZip(archivePath))
                throw new InvalidDataException("下载的 Oracle JDK 不是有效的 ZIP 文件");
            Unzip.ExtractToDirectory(archivePath, staging);
        }
        else
        {
            // tar.gz 头部是两个字节 1F 8B（GZip magic）；此处只做基础校验，
            // 真正的完整性由 TarReader 解析时保证（损坏会抛异常，被 TryInstall 捕获）。
            if (!IsGzip(archivePath))
                throw new InvalidDataException("下载的 Oracle JDK 不是有效的 tar.gz 文件");
            Untar.ExtractToDirectory(archivePath, staging);
        }
        File.Delete(archivePath);
        ReplaceDirectory(staging, extractDir);

        FlattenSingleTopFolder(extractDir);

        var javaExeName = isWindows ? "java.exe" : "java";
        var javaExe = Path.Combine(extractDir, "bin", javaExeName);
        if (!File.Exists(javaExe))
            throw new FileNotFoundException($"解压后未找到 {javaExeName}", javaExe);

        // Unix tar.gz 解出的 java 默认无可执行位，显式补上（chmod +x）。
        if (!isWindows) TrySetExecutable(javaExe);

        var (majorVer, raw) = await JavaDetector.QueryVersionAsync(javaExe);
        logger?.Log($"Oracle JDK 安装完成：{raw} @ {javaExe}");

        return new JavaInfo { JavaExe = javaExe, MajorVersion = majorVer, RawVersion = raw };
    }

    /// <summary>构造 Oracle GA latest 直链（供安装与单测共用）。</summary>
    internal static string OracleDownloadUrl(int major, string platform, string arch) =>
        $"https://download.oracle.com/java/{major}/latest/jdk-{major}_{platform}-{arch}_bin.{(platform == "windows" ? "zip" : "tar.gz")}";

    private static bool IsGzip(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return fs.Length >= 2 && fs.ReadByte() == 0x1F && fs.ReadByte() == 0x8B;
        }
        catch { return false; }
    }

    /// <summary>给 Unix 可执行文件补执行位（ File.SetUnixFileMode 在 Windows 会抛，故守卫）。</summary>
    private static void TrySetExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
        catch { /* 某些文件系统不支持权限位，忽略；后续 QueryVersion 会验证可执行性 */ }
    }

    /// <summary>
    /// 用 staging 覆盖 target：先把旧目录改名为 .old，移入新目录成功后才删除旧目录。
    /// 任何一步失败都把旧目录搬回去，绝不留下「新旧皆无」的状态。
    /// </summary>
    private static void ReplaceDirectory(string staging, string target)
    {
        var backup = target + ".old";
        if (Directory.Exists(backup)) Directory.Delete(backup, true);
        var hadOld = Directory.Exists(target);
        if (hadOld) Directory.Move(target, backup);
        try
        {
            Directory.Move(staging, target);
        }
        catch
        {
            if (hadOld && !Directory.Exists(target) && Directory.Exists(backup))
                Directory.Move(backup, target);
            throw;
        }
        if (hadOld && Directory.Exists(backup)) Directory.Delete(backup, true);
    }

    /// <summary>若解压后顶层只有一个子文件夹，将其下内容提升一层，统一目录结构。</summary>
    private static void FlattenSingleTopFolder(string dir)
    {
        var subs = Directory.GetFileSystemEntries(dir);
        if (subs.Length == 1 && Directory.Exists(subs[0]))
        {
            var inner = subs[0];
            foreach (var entry in Directory.GetFileSystemEntries(inner))
            {
                var name = Path.GetFileName(entry);
                var target = Path.Combine(dir, name);
                if (Directory.Exists(entry)) Directory.Move(entry, target);
                else File.Move(entry, target);
            }
            Directory.Delete(inner, true);
        }
    }
}
