using MCLCS.Core.Ai;
using Xunit;

namespace MCLCS.Linux.Tests;

/// <summary>Ollama 安装器候选地址排序测试（纯函数，不触网）。</summary>
public class OllamaManagerTests
{
    [Fact]
    public void InstallerCandidateUrls_Windows_CNB为首选()
    {
        var urls = OllamaManager.InstallerCandidateUrls(isWindows: true, userMirror: "https://my-mirror.example/ollama");

        Assert.NotEmpty(urls);
        Assert.StartsWith("https://cnb.cool/hex/ollama/", urls[0]);   // ★ CNB 第一
        Assert.Equal("https://my-mirror.example/ollama", urls[1]);     // 用户镜像第二
        Assert.Equal("https://ollama.com/download/OllamaSetup.exe", urls[2]);
    }

    [Fact]
    public void InstallerCandidateUrls_Windows_无用户镜像_仍以CNB为首选()
    {
        var urls = OllamaManager.InstallerCandidateUrls(isWindows: true, userMirror: null);

        Assert.StartsWith("https://cnb.cool/hex/ollama/", urls[0]);
        Assert.Equal("https://ollama.com/download/OllamaSetup.exe", urls[1]);
    }

    [Fact]
    public void InstallerCandidateUrls_Linux_无CNB资产_用户镜像为首选()
    {
        var urls = OllamaManager.InstallerCandidateUrls(isWindows: false, userMirror: "https://my-mirror.example/install.sh");

        Assert.DoesNotContain(urls, u => u.Contains("cnb.cool"));       // CNB 仅 Windows
        Assert.Equal("https://my-mirror.example/install.sh", urls[0]);
        Assert.Equal("https://ollama.com/install.sh", urls[1]);
    }

    [Fact]
    public void InstallerCandidateUrls_Linux_无镜像_官方脚本为首选()
    {
        var urls = OllamaManager.InstallerCandidateUrls(isWindows: false, userMirror: null);

        Assert.Single(urls);
        Assert.Equal("https://ollama.com/install.sh", urls[0]);
    }
}
