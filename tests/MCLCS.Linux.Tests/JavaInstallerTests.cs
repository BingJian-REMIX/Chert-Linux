using System.Formats.Tar;
using System.IO.Compression;
using MCLCS.Core.Download;
using MCLCS.Core.Launcher;
using MCLCS.Core.Utils;
using Xunit;

namespace MCLCS.Linux.Tests;

/// <summary>
/// Java 自动安装测试：全部离线（内存构造 tar.gz / 纯函数 URL），不真实触网。
/// </summary>
public class JavaInstallerTests
{
    [Theory]
    [InlineData(21, "linux", "x64", "https://download.oracle.com/java/21/latest/jdk-21_linux-x64_bin.tar.gz")]
    [InlineData(21, "linux", "aarch64", "https://download.oracle.com/java/21/latest/jdk-21_linux-aarch64_bin.tar.gz")]
    [InlineData(17, "macos", "aarch64", "https://download.oracle.com/java/17/latest/jdk-17_macos-aarch64_bin.tar.gz")]
    [InlineData(21, "windows", "x64", "https://download.oracle.com/java/21/latest/jdk-21_windows-x64_bin.zip")]
    public void OracleDownloadUrl_各平台归档名正确(int major, string platform, string arch, string expected)
        => Assert.Equal(expected, JavaInstaller.OracleDownloadUrl(major, platform, arch));

    [Fact]
    public void Untar_解出正常文件_并保留顶层单文件夹()
    {
        var root = Path.Combine(Path.GetTempPath(), "untar-test-" + Guid.NewGuid().ToString("N"));
        var archive = Path.Combine(root, "jdk.tar.gz");
        var dest = Path.Combine(root, "out");
        Directory.CreateDirectory(root);

        try
        {
            MakeTarGz(archive, ("jdk-21/bin/java", "fake-java"), ("jdk-21/README", "hello"));
            Untar.ExtractToDirectory(archive, dest);

            Assert.True(File.Exists(Path.Combine(dest, "jdk-21", "bin", "java")));
            Assert.Equal("fake-java", File.ReadAllText(Path.Combine(dest, "jdk-21", "bin", "java")));
            Assert.True(File.Exists(Path.Combine(dest, "jdk-21", "README")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Untar_拒绝路径穿越条目()
    {
        var root = Path.Combine(Path.GetTempPath(), "untar-evil-" + Guid.NewGuid().ToString("N"));
        var archive = Path.Combine(root, "evil.tar.gz");
        var dest = Path.Combine(root, "out");
        Directory.CreateDirectory(root);

        try
        {
            MakeTarGz(archive, ("../escaped.txt", "pwned"), ("ok.txt", "fine"));
            Untar.ExtractToDirectory(archive, dest);

            Assert.False(File.Exists(Path.Combine(root, "escaped.txt")));   // 未写出目标目录
            Assert.True(File.Exists(Path.Combine(dest, "ok.txt")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task InstallOracleAsync_Linux_端到端_下载解压补执行位并识别版本()
    {
        if (!OperatingSystem.IsLinux()) return;   // 本用例验证 Linux tar.gz 全链路

        var root = Path.Combine(Path.GetTempPath(), "oracle-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var fakeArchive = Path.Combine(root, "incoming.tar.gz");

        // 假 java：一个打印 openjdk version 的 shell 脚本，让 QueryVersionAsync 能识别主版本 21。
        var javaScript = "#!/bin/sh\necho 'openjdk version \"21.0.3\" 2024-04-16' 1>&2\n";
        MakeTarGz(fakeArchive, ("jdk-21/bin/java", javaScript), ("jdk-21/README", "jdk"));

        try
        {
            // StubDownloader：把预置的 tar.gz 拷到目标路径，模拟「下载完成」，全程不触网。
            var downloader = new StubDownloader(fakeArchive);
            var result = await JavaInstaller.InstallOracleAsync(21, root, downloader);

            Assert.NotNull(result);
            Assert.Equal(21, result!.MajorVersion);
            Assert.True(File.Exists(result.JavaExe));
            Assert.Contains("jdk-oracle-21", result.JavaExe.Replace('\\', '/'));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class StubDownloader : IDownloader
    {
        private readonly string _src;
        public StubDownloader(string src) => _src = src;
        public Task DownloadAsync(DownloadItem item, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            File.Copy(_src, item.Destination, overwrite: true);
            progress?.Report(1);
            return Task.CompletedTask;
        }
        public Task DownloadBatchAsync(IEnumerable<DownloadItem> items, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
        {
            var list = items.ToList();
            for (var i = 0; i < list.Count; i++) { DownloadAsync(list[i]).GetAwaiter().GetResult(); progress?.Report((i + 1, list.Count)); }
            return Task.CompletedTask;
        }
    }

    /// <summary>用 TarWriter + GZipStream 在内存构造 tar.gz（不触网、不依赖系统 tar）。</summary>
    private static void MakeTarGz(string path, params (string Name, string Content)[] files)
    {
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionMode.Compress);
        using var writer = new TarWriter(gz);
        foreach (var (name, content) in files)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            var entry = new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(bytes) };
            writer.WriteEntry(entry);
        }
    }
}
