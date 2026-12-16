using MCLCS.Core.Ai;
using Xunit;

namespace MCLCS.Linux.Tests;

/// <summary>Ollama 安装器候选地址与资产选择测试（纯函数，不触网）。</summary>
public class OllamaManagerTests
{
    [Fact]
    public void CnbAssetName_各平台资产名正确()
    {
        Assert.Equal("OllamaSetup.exe", OllamaManager.CnbAssetName(OllamaPlatform.Windows, OllamaArch.X64));
        Assert.Equal("ollama-linux-amd64.tar.zst", OllamaManager.CnbAssetName(OllamaPlatform.Linux, OllamaArch.X64));
        Assert.Equal("ollama-linux-arm64.tar.zst", OllamaManager.CnbAssetName(OllamaPlatform.Linux, OllamaArch.Arm64));
        Assert.Equal("ollama-darwin.tgz", OllamaManager.CnbAssetName(OllamaPlatform.MacOS, OllamaArch.Arm64));
    }

    [Fact]
    public void CnbInstallerUrl_UsesNewMirror()
    {
        var url = OllamaManager.CnbInstallerUrl(OllamaPlatform.Linux, OllamaArch.X64);
        Assert.Equal("https://cnb.cool/ai-models/Ollama/App/-/releases/latest/download/ollama-linux-amd64.tar.zst", url);
        Assert.DoesNotContain("hex/ollama", url);   // 旧 Windows-only 镜像已替换
    }

    [Fact]
    public void InstallerCandidateUrls_Windows_CNB为首选()
    {
        var urls = OllamaManager.InstallerCandidateUrls(OllamaPlatform.Windows, OllamaArch.X64, "https://mirror.example/setup.exe");
        Assert.StartsWith("https://cnb.cool/ai-models/Ollama/App/", urls[0]);
        Assert.EndsWith("OllamaSetup.exe", urls[0]);
        Assert.Equal("https://mirror.example/setup.exe", urls[1]);
        Assert.Equal("https://ollama.com/download/OllamaSetup.exe", urls[2]);
    }

    [Fact]
    public void InstallerCandidateUrls_Linux_CNB为首选_官方脚本兜底()
    {
        var urls = OllamaManager.InstallerCandidateUrls(OllamaPlatform.Linux, OllamaArch.X64, null);
        Assert.StartsWith("https://cnb.cool/ai-models/Ollama/App/", urls[0]);
        Assert.EndsWith("ollama-linux-amd64.tar.zst", urls[0]);
        Assert.Equal("https://ollama.com/install.sh", urls[1]);
    }

    [Fact]
    public void InstallerCandidateUrls_MacOS_CNB为首选()
    {
        var urls = OllamaManager.InstallerCandidateUrls(OllamaPlatform.MacOS, OllamaArch.Arm64, null);
        Assert.StartsWith("https://cnb.cool/ai-models/Ollama/App/", urls[0]);
        Assert.EndsWith("ollama-darwin.tgz", urls[0]);
    }

    [Fact]
    public void ResolveOllamaExe_返回可执行路径字符串()
    {
        // 不依赖系统是否装 Ollama：返回非空路径（本地 bin/ollama 或 PATH 上的 "ollama"）
        Assert.False(string.IsNullOrWhiteSpace(OllamaManager.ResolveOllamaExe()));
    }
}
