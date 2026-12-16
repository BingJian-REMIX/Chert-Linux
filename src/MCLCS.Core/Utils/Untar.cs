using System.Formats.Tar;
using System.IO.Compression;
using ZstdSharp;

namespace MCLCS.Core.Utils;

/// <summary>
/// tar 归档解压工具（tar.gz / tar.zst），用于 Oracle JDK、Ollama 等 Unix 平台压缩包。
/// .NET 6+ 原生提供 <see cref="TarReader"/>；zstd 用纯托管 ZstdSharp.Port，无原生库依赖，跨平台一致。
/// </summary>
public static class Untar
{
    /// <summary>解压 tar.gz 到目标目录（防御路径穿越、跳过符号/硬链接）。</summary>
    public static void ExtractToDirectory(string archivePath, string destDir)
    {
        using var fs = File.OpenRead(archivePath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        ExtractFromStream(gz, destDir);
    }

    /// <summary>解压 tar.zst（zstd）到目标目录。用于 Ollama Linux 发行包。</summary>
    public static void ExtractZstdToDirectory(string archivePath, string destDir)
    {
        using var fs = File.OpenRead(archivePath);
        using var zs = new DecompressionStream(fs);
        ExtractFromStream(zs, destDir);
    }

    /// <summary>
    /// 从已解压的 tar 字节流写文件到目标目录。
    /// <para>防御措施：跳过绝对路径与 <c>..</c> 穿越条目；跳过符号链接 / 硬链接
    /// （发布包用相对普通文件，跳过可避免经链接写出目录之外的攻击面）。</para>
    /// </summary>
    private static void ExtractFromStream(Stream tarStream, string destDir)
    {
        Directory.CreateDirectory(destDir);
        var root = Path.GetFullPath(destDir);
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        using var reader = new TarReader(tarStream);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry()) is not null)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.Directory))
                continue;   // 跳过符号链接 / 硬链接 / 设备文件等

            var name = entry.Name.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(name) || name.Contains(".."))
                continue;   // 基础穿越防护

            var outPath = Path.GetFullPath(Path.Combine(root, name));
            // 必须落在目标目录内（用带分隔符前缀比较，避免 /a/b2 被当作 /a/b 的子路径）
            if (!outPath.StartsWith(rootWithSep, StringComparison.Ordinal) && outPath != root)
                continue;

            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(outPath);
                continue;
            }

            var outDir = Path.GetDirectoryName(outPath);
            if (outDir is not null) Directory.CreateDirectory(outDir);
            entry.ExtractToFile(outPath, overwrite: true);
        }
    }
}
