using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using MCLCS.Core.Utils;
using Xunit;
using ZstdSharp;

namespace MCLCS.Linux.Tests;

/// <summary>tar 解压测试：tar.gz 与 tar.zst（离线构造）。</summary>
public class UntarTests
{
    [Fact]
    public void Untar_Gzip_解出文件()
    {
        var root = Path.Combine(Path.GetTempPath(), "untar-gz-" + Guid.NewGuid().ToString("N"));
        var archive = Path.Combine(root, "a.tar.gz");
        var dest = Path.Combine(root, "out");
        Directory.CreateDirectory(root);
        try
        {
            using (var fs = File.Create(archive))
            using (var gz = new GZipStream(fs, CompressionMode.Compress))
                WriteTar(gz, ("bin/ollama", "fake"));
            Untar.ExtractToDirectory(archive, dest);
            Assert.True(File.Exists(Path.Combine(dest, "bin", "ollama")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Untar_Zstd_解出文件()
    {
        var root = Path.Combine(Path.GetTempPath(), "untar-zst-" + Guid.NewGuid().ToString("N"));
        var archive = Path.Combine(root, "a.tar.zst");
        var dest = Path.Combine(root, "out");
        Directory.CreateDirectory(root);
        try
        {
            using (var fs = File.Create(archive))
            using (var zs = new CompressionStream(fs))
                WriteTar(zs, ("bin/ollama", "fake-ollama"));
            Untar.ExtractZstdToDirectory(archive, dest);
            Assert.True(File.Exists(Path.Combine(dest, "bin", "ollama")));
            Assert.Equal("fake-ollama", File.ReadAllText(Path.Combine(dest, "bin", "ollama")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Untar_Zstd_拒绝路径穿越()
    {
        var root = Path.Combine(Path.GetTempPath(), "untar-zst-evil-" + Guid.NewGuid().ToString("N"));
        var archive = Path.Combine(root, "e.tar.zst");
        var dest = Path.Combine(root, "out");
        Directory.CreateDirectory(root);
        try
        {
            using (var fs = File.Create(archive))
            using (var zs = new CompressionStream(fs))
                WriteTar(zs, ("../escaped", "pwned"), ("ok.txt", "fine"));
            Untar.ExtractZstdToDirectory(archive, dest);
            Assert.False(File.Exists(Path.Combine(root, "escaped")));
            Assert.True(File.Exists(Path.Combine(dest, "ok.txt")));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void WriteTar(Stream dest, params (string Name, string Content)[] files)
    {
        using var writer = new TarWriter(dest, leaveOpen: true);
        foreach (var (name, content) in files)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(bytes) });
        }
    }
}
