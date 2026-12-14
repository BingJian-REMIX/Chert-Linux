using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MCLCS.Core.Profiles;

namespace MCLCS.Core.Ai;

/// <summary>AI 助手运行模式：本地部署（Ollama）或外部 API。</summary>
public enum AiMode { Local, External }

/// <summary>AI 助手配置（设置 → AI 助手）。</summary>
public class AiConfig
{
    public bool Enabled { get; set; }
    /// <summary>部署方式，默认外部 API（零下载、填 Key 即用）。</summary>
    public AiMode Mode { get; set; } = AiMode.External;
    /// <summary>本地部署选中的模型（Ollama tag），默认 Qwen2.5-Coder-1.5B。</summary>
    public string SelectedLocalModel { get; set; } = OllamaModels.Default.OllamaTag;

    /// <summary>
    /// API Key 的<b>落盘形态</b>：写入配置文件前一律经 <see cref="ApiCredentialProtector"/> 混淆。
    /// 老配置里可能是明文（没有版本前缀，解不出来），读取时按明文兼容 —— 见 <see cref="Assistant.RevealApiKey"/>。
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>运行时明文 Key（<b>仅内存</b>，不落盘）。设置页装载后填这里，请求时优先取它。</summary>
    [JsonIgnore]
    public string? ApiKeyPlain { get; set; }

    public string Endpoint { get; set; } = "https://api.openai.com/v1/chat/completions";
    public string Model { get; set; } = "gpt-4o-mini";
    public bool CrashInterpret { get; set; } = true;
    public bool RecommendReason { get; set; } = true;
    public bool ModTranslate { get; set; } = true;
    /// <summary>
    /// 智谱 GLM 的思考模式开关，<b>默认关闭</b>。
    /// <para>实测：Flash 系列开启思考时 reasoning_tokens 会把 max_tokens 吃光，正文返回空串
    /// （64 token 全用于思考、content 为空、耗时 35s）。关闭后同一请求 2.2s 返回。</para>
    /// </summary>
    public bool ThinkingEnabled { get; set; }
    /// <summary>
    /// 本地部署的 Ollama 镜像源（registry mirror），对应 ollama 的 <c>OLLAMA_REGISTRY</c> 环境变量。
    /// <para>issue #5 新增：默认 = 魔搭 ModelScope 镜像 <c>https://modelscope.cn/api/v1/models/ollama</c>，
    /// 三模型（qwen2.5-coder / internlm2 / phi3.5）默认走魔搭拉取，国内速度远快于官方源。
    /// 清空 = 改用官方源 <c>registry.ollama.ai</c>；填写其它地址则覆盖默认值。</para>
    /// 启动 <c>ollama pull</c> / <c>ollama serve</c> 时注入该环境变量，使模型权重改从该镜像拉取。
    /// 注意：镜像可用性随版本变化，建议先在轻量模型上试拉验证速度；变量末尾不要带斜杠。
    /// </summary>
    public string? OllamaMirrorUrl { get; set; } = "https://modelscope.cn/api/v1/models/ollama";

    /// <summary>
    /// 安装器下载镜像源：非空时，Ollama 安装流程改用该地址下载安装器（加速国内拉取，绕过 ollama.com 直连）。
    /// 留空 = 使用官方安装器地址。对应 <c>OllamaManager.InstallerMirrorUrl</c>。
    /// 提示：Windows 可填 GitHub 代理（如 https://ghproxy.net/https://github.com/ollama/ollama/releases/latest/download/OllamaSetup.exe），
    /// 该地址始终重定向到最新版安装器；变量末尾不要带斜杠。
    /// </summary>
    public string? OllamaInstallerMirrorUrl { get; set; }
}

/// <summary>一条对话消息。role 为 system / user / assistant —— 与 OpenAI 兼容接口、Ollama /api/chat 同名同义。</summary>
public sealed record AiChatMessage(string Role, string Content)
{
    /// <summary>role=tool 时对应上一次 assistant 的 tool_call id（OpenAI 协议要求回传）。</summary>
    public string? ToolCallId { get; init; }

    /// <summary>role=tool 时 Ollama 协议用 tool_name 关联，不认 tool_call_id。</summary>
    public string? ToolName { get; init; }

    /// <summary>role=assistant 且发起过工具调用时，带回这些调用以便下一轮请求原样回灌。</summary>
    public IReadOnlyList<AiToolCall>? ToolCalls { get; init; }

    public static AiChatMessage System(string content) => new("system", content);
    public static AiChatMessage User(string content) => new("user", content);
    public static AiChatMessage Assistant(string content) => new("assistant", content);
}

/// <summary>
/// 一次 AI 调用的产出。
/// <para>关键在 <see cref="FromAi"/>：模型不可用 / 相应能力开关被关掉时，各功能都会静默回退到本地启发式或原文，
/// 返回值和「AI 真的说了一段话」长得一模一样。调用方必须靠这个字段区分，否则会把「原文」当成「翻译完成」告诉用户。</para>
/// </summary>
/// <summary>一轮模型回复：正文 + 它想调用的工具（可能为空）。</summary>
public sealed record AiTurn(string Text, IReadOnlyList<AiToolCall> ToolCalls)
{
    public bool HasToolCalls => ToolCalls is { Count: > 0 };
}

public sealed class AiResult
{
    public string Text { get; init; } = "";
    /// <summary>true = 这段文本来自模型；false = 本地启发式 / 原文回退。</summary>
    public bool FromAi { get; init; }
    /// <summary>失败原因（可空）。未启用时也会给出一句可直接展示给用户的话。</summary>
    public string? Error { get; init; }

    public static AiResult Ok(string text) => new() { Text = text, FromAi = true };
    public static AiResult Fallback(string text, string? error = null) => new() { Text = text, FromAi = false, Error = error };
}

/// <summary>AI 助手（全局功能 8 / 设置 AI 助手）：本地部署 Ollama 或外部 OpenAI 兼容 API，
/// 用于多轮对话、崩溃解读、推荐理由生成、Mod 描述翻译、年度总结。
/// 所有网络/进程异常都被捕获，失败时回退到本地启发式，保证不阻塞主流程。</summary>
public static class Assistant
{
    public static AiConfig Config { get; set; } = new();

    private const string DisabledHint =
        "AI 助手当前未启用。请在「设置 → AI 助手」中启用外部 API 或本地 Ollama 部署后重试。";

    private const string FailureHint =
        "这次没有拿到模型的回复（未启用、Key 不对、地址不通或服务没起）。已按本地规则给出结果，可在「设置 → AI 助手」里点「测试连接」确认。";

    // 单次提问的字数上限：崩溃日志动辄几万字符，全丢进去既烧 token 又容易被服务端直接拒掉
    private const int MaxCrashChars = 6_000;
    private const int MaxTranslateChars = 8_000;
    private const int MaxSummaryChars = 6_000;

    // 外部接口通常几秒内返回；Ollama 首次要把模型载入显存，慢得多
    private static readonly TimeSpan ExternalTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan LocalTimeout = TimeSpan.FromSeconds(180);

    /// <summary>
    /// 共享 HttpClient。原来每次调用都 new 一个：短时间里连续翻译/连问会攒下一批 TIME_WAIT 套接字，
    /// 本机端口耗尽后表现为「明明有网却连不上」。
    /// </summary>
    private static readonly Lazy<HttpClient> Shared = new(() =>
        new HttpClient { Timeout = LocalTimeout + TimeSpan.FromSeconds(10) });

    /// <summary>根据 API 地址自动推断默认模型名。</summary>
    public static string SuggestModelForEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return "";
        var e = endpoint.ToLowerInvariant();
        if (e.Contains("api.openai.com")) return "gpt-4o-mini";
        if (e.Contains("api.deepseek.com")) return "deepseek-chat";
        if (e.Contains("127.0.0.1") || e.Contains("localhost")) return "";
        return "";
    }

    // ===== Key 的存取 =====

    /// <summary>
    /// 取出可用的明文 Key：优先用内存里的明文，其次解落盘的那份；
    /// 解不开（老配置是明文 / 配置被拷到别的机器）就原样返回，由服务端去判它对不对。
    /// </summary>
    public static string RevealApiKey(AiConfig? config = null)
    {
        var c = config ?? Config;
        if (!string.IsNullOrEmpty(c.ApiKeyPlain)) return c.ApiKeyPlain;
        return ApiCredentialProtector.TryUnprotect(c.ApiKey) ?? c.ApiKey ?? "";
    }

    /// <summary>写入 Key：明文只留在内存，落盘的那份先混淆。<paramref name="plain"/> 为空时清空两边。</summary>
    public static void CommitApiKey(string? plain, AiConfig? config = null)
    {
        var c = config ?? Config;
        if (string.IsNullOrWhiteSpace(plain))
        {
            c.ApiKey = null;
            c.ApiKeyPlain = null;
            return;
        }
        c.ApiKeyPlain = plain;
        c.ApiKey = ApiCredentialProtector.Protect(plain);
    }

    // ===== 能力 =====

    /// <summary>多轮对话。<paramref name="history"/> 是完整的上下文（含这一轮的用户提问），
    /// 按时间顺序排列 —— 只给「本轮一句话」的话，模型答不出「那第二个呢」这类追问。</summary>
    public static async Task<AiResult> ChatAsync(
        IReadOnlyList<AiChatMessage> history,
        string? system = null,
        double temperature = 0.7,
        CancellationToken ct = default)
    {
        if (history is null || history.Count == 0) return AiResult.Fallback("");
        if (!Config.Enabled) return AiResult.Fallback(DisabledHint, DisabledHint);

        var messages = new List<AiChatMessage>(history.Count + 1);
        if (!string.IsNullOrWhiteSpace(system)) messages.Add(AiChatMessage.System(system));
        messages.AddRange(history);

        var reply = await CompleteAsync(messages, temperature, ct).ConfigureAwait(false);
        return reply is null ? AiResult.Fallback(FailureHint, FailureHint) : AiResult.Ok(reply);
    }

    /// <summary>崩溃解读：将崩溃片段转为人类可读的结论与建议。</summary>
    public static async Task<AiResult> InterpretCrashAsync(string crashText, CancellationToken ct = default)
    {
        var fallback = AiResult.Fallback(LocalCrashInterpret(crashText));
        if (!Config.Enabled) return AiResult.Fallback(fallback.Text, DisabledHint);
        if (!Config.CrashInterpret) return AiResult.Fallback(fallback.Text, "「崩溃解读」这项能力在设置里被关掉了，下面是本地规则给出的结果。");

        var reply = await CompleteAsync(new[]
        {
            AiChatMessage.System(
                "你是 Minecraft 启动器内置的崩溃分析助手。请用中文回答，先一句结论，再给 2~3 条可操作的修复步骤；不要复述日志。"),
            AiChatMessage.User("下面是崩溃日志片段：\n" + TrimForPrompt(crashText, MaxCrashChars))
        }, 0.2, ct).ConfigureAwait(false);

        return reply is null ? fallback : AiResult.Ok(reply);
    }

    /// <summary>推荐理由生成（给单个 Mod / 整合包的一句话推荐语）。</summary>
    public static async Task<AiResult> GenerateRecommendationReasonAsync(
        string itemName, string category, string description, CancellationToken ct = default)
    {
        var fallback = AiResult.Fallback($"属于{category}，{Truncate(description, 40)}");
        if (!Config.Enabled) return AiResult.Fallback(fallback.Text, DisabledHint);
        if (!Config.RecommendReason) return AiResult.Fallback(fallback.Text, "「推荐理由」这项能力在设置里被关掉了。");
        if (string.IsNullOrWhiteSpace(itemName)) return fallback;

        var reply = await CompleteAsync(new[]
        {
            AiChatMessage.System(
                "你是 Minecraft 内容推荐助手。只输出一句中文推荐语，不超过 40 字，不要出现引号和前缀。"),
            AiChatMessage.User($"请用一句中文说明为什么向玩家推荐这个{category}『{itemName}』：{Truncate(description, 300)}")
        }, 0.6, ct).ConfigureAwait(false);

        return reply is null ? fallback : AiResult.Ok(reply);
    }

    /// <summary>按玩法偏好推荐 Mod 清单（聊天页「配装推荐」）。
    /// 以前这里是拿崩溃解读的接口凑的 —— prompt 会被拼上「说明崩溃原因」，输出全靠模型自己纠错。</summary>
    public static async Task<AiResult> RecommendModsAsync(string preference, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(preference)) return AiResult.Fallback("");
        var fallback = AiResult.Fallback("AI 未启用或未连通，先按常见搭配试试：性能优化装 Sodium/Lithium，探索类装 JEI + 地图mod。");
        if (!Config.Enabled) return AiResult.Fallback(fallback.Text, DisabledHint);
        if (!Config.RecommendReason) return AiResult.Fallback(fallback.Text, "「推荐理由」这项能力在设置里被关掉了。");

        var reply = await CompleteAsync(new[]
        {
            AiChatMessage.System(
                "你是 Minecraft Mod 搭配顾问。按用户偏好推荐 5 个 Mod，每条一行：「名称 —— 一句话理由」。不要多余开场白。"),
            AiChatMessage.User($"我的玩法偏好：{preference}")
        }, 0.7, ct).ConfigureAwait(false);

        return reply is null ? fallback : AiResult.Ok(reply);
    }

    /// <summary>Mod 描述翻译（默认译为中文）。</summary>
    public static async Task<AiResult> TranslateModDescriptionAsync(
        string text, string targetLang = "中文", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return AiResult.Fallback(text ?? "");
        // 未启用 / 关了翻译开关：原样返回，但 FromAi=false，调用方要如实告诉用户「没翻」
        if (!Config.Enabled) return AiResult.Fallback(text, DisabledHint);
        if (!Config.ModTranslate) return AiResult.Fallback(text, "「Mod 描述翻译」这项能力在设置里被关掉了。");

        var reply = await CompleteAsync(new[]
        {
            AiChatMessage.System(
                $"你是翻译引擎。把用户给的文本译为{targetLang}，只输出译文，不要解释、不要保留 Markdown 标题以外的额外说明。"),
            AiChatMessage.User(TrimForPrompt(text, MaxTranslateChars))
        }, 0.2, ct).ConfigureAwait(false);

        return reply is null ? AiResult.Fallback(text) : AiResult.Ok(reply);
    }

    /// <summary>把一段既有文本（如年度总结 Markdown）概括成简短结论。</summary>
    public static async Task<AiResult> SummarizeAsync(
        string text, string? instruction = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return AiResult.Fallback("");
        var ask = string.IsNullOrWhiteSpace(instruction) ? "请将以下内容总结成一段 100 字以内的话" : instruction!;
        var body = TrimForPrompt(text, MaxSummaryChars);

        if (!Config.Enabled) return AiResult.Fallback(body, DisabledHint);
        var reply = await CompleteAsync(new[]
        {
            AiChatMessage.System("你是 Minecraft 启动器助手。用中文作答，口语化、有温度，不要罗列数字。"),
            AiChatMessage.User($"{ask}：\n{body}")
        }, 0.6, ct).ConfigureAwait(false);

        return reply is null ? AiResult.Fallback(body) : AiResult.Ok(reply);
    }

    // ---- 本地启发式（无需模型，最终回退）----

    private static string LocalCrashInterpret(string crash)
    {
        var lower = crash.ToLowerInvariant();
        if (lower.Contains("outofmemoryerror") || lower.Contains("java heap space"))
            return "疑似内存不足（OutOfMemoryError）。建议在「设置 → 启动」中调大最大内存，或关闭占用内存较大的 Mod。";
        if (lower.Contains("unsupportedclassversionerror"))
            return "Java 版本不兼容（UnsupportedClassVersionError）。请安装/切换到 Java 21+ 后重试。";
        if (lower.Contains("classnotfoundexception") || lower.Contains("nosuchmethoderror"))
            return "存在缺失或版本冲突的依赖/Mod。建议检查 Mod 前置是否齐全，或禁用最近新增的 Mod。";
        if (lower.Contains("gl_") || lower.Contains("opengl") || lower.Contains("could not create context"))
            return "显卡/OpenGL 相关错误。建议更新显卡驱动，或在设置中切换渲染相关选项。";
        return "未能自动判定崩溃类型，请附带完整日志到社区或客服进一步排查。";
    }

    private static string Truncate(string s, int n) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n] + "…");

    /// <summary>过长文本掐头去尾中间砍：崩溃日志里最有价值的是异常头与 Caused by 链，中间的过程栈可以丢。</summary>
    private static string TrimForPrompt(string text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max) return text;
        var head = (int)(max * 0.6);
        var tail = max - head - 16;
        if (tail <= 0) return text[..max];
        return text[..head] + "\n…（中间省略）…\n" + text[^tail..];
    }

    // ---- 统一出口 ----

    private static async Task<string?> CompleteAsync(
        IReadOnlyList<AiChatMessage> messages, double temperature, CancellationToken ct)
    {
        try
        {
            return Config.Mode == AiMode.External
                ? await CallExternalAsync(messages, temperature, ct).ConfigureAwait(false)
                : await CallOllamaAsync(messages, temperature, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> CallExternalAsync(
        IReadOnlyList<AiChatMessage> messages, double temperature, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Config.Endpoint)) return null;

        var sb = new StringBuilder();
        sb.Append("{\"model\":").Append(JsonSerializer.Serialize(Config.Model));
        sb.Append(",\"temperature\":").Append(temperature.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"messages\":").Append(JsonSerializer.Serialize(
            messages.Select(m => new { role = m.Role, content = m.Content }).ToArray()));
        AppendThinking(sb);
        sb.Append('}');
        var json = sb.ToString();

        var key = RevealApiKey();
        var raw = await PostAsync(Config.Endpoint, json,
            string.IsNullOrEmpty(key) ? null : "Bearer " + key, ExternalTimeout, ct).ConfigureAwait(false);
        if (raw is null) return null;

        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
            return choices[0].GetProperty("message").GetProperty("content").GetString();
        return null;
    }

    private static async Task<string?> CallOllamaAsync(
        IReadOnlyList<AiChatMessage> messages, double temperature, CancellationToken ct)
    {
        var tag = string.IsNullOrEmpty(Config.SelectedLocalModel)
            ? OllamaModels.Default.OllamaTag
            : Config.SelectedLocalModel;

        var body = new
        {
            model = tag,
            messages = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
            stream = false,
            options = new { temperature }
        };

        var raw = await PostAsync(OllamaManager.BaseUrl + "/api/chat", JsonSerializer.Serialize(body),
            null, LocalTimeout, ct).ConfigureAwait(false);
        if (raw is null) return null;

        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var c))
            return c.GetString();
        return null;
    }

    /// <summary>
    /// 发一次 POST。用共享 client + 每请求独立的取消计时器：外部接口与本地 Ollama 的耐心不一样，
    /// 写死在同一个 HttpClient.Timeout 上必然有一边不合适。
    /// </summary>
    private static async Task<string?> PostAsync(
        string url, string json, string? authorization, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        for (var attempt = 0; ; attempt++)
        {
            linked.CancelAfter(timeout);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                if (!string.IsNullOrEmpty(authorization))
                    req.Headers.TryAddWithoutValidation("Authorization", authorization);

                using var resp = await Shared.Value.SendAsync(req, linked.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                    return await resp.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);

                if (attempt >= RetryDelaysMs.Length || !IsRetryable(resp.StatusCode)) return null;
                await Task.Delay(RetryDelay(resp, attempt), linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch
            {
                if (attempt >= RetryDelaysMs.Length) return null;
                try { await Task.Delay(RetryDelaysMs[attempt], ct).ConfigureAwait(false); }
                catch { return null; }
            }
        }
    }

    // ===== 带工具的单轮对话（Agent 循环由上层编排）=====

    /// <summary>发一轮对话，允许模型请求工具。返回正文与工具调用；网络/配置失败返回 null。</summary>
    public static async Task<AiTurn?> ChatTurnAsync(
        IReadOnlyList<AiChatMessage> history,
        string? system,
        IReadOnlyList<AiToolSpec>? tools,
        double temperature = 0.3,
        CancellationToken ct = default)
    {
        if (history is null || history.Count == 0) return new AiTurn("", Array.Empty<AiToolCall>());
        if (!Config.Enabled) return null;

        try
        {
            return Config.Mode == AiMode.External
                ? await ExternalTurnAsync(history, system, tools, temperature, ct).ConfigureAwait(false)
                : await OllamaTurnAsync(history, system, tools, temperature, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
        catch { return null; }
    }

    /// <summary>
    /// 消息序列化。<paramref name="ollama"/> 为真时按 Ollama 的约定输出：
    /// tool 消息用 <c>tool_name</c> 关联（不是 tool_call_id），assistant 的 tool_calls 无 id、
    /// arguments 是对象而不是 JSON 字符串。两家字段不通用，混发会被服务端拒绝。
    /// </summary>
    private static string MessagesJson(IReadOnlyList<AiChatMessage> history, string? system, bool ollama = false)
    {
        var list = new List<object>(history.Count + 1);
        if (!string.IsNullOrWhiteSpace(system))
            list.Add(new { role = "system", content = system });

        foreach (var m in history)
        {
            if (m.Role == "tool")
                list.Add(ollama
                    ? new { role = "tool", content = m.Content, tool_name = m.ToolName ?? "" }
                    : (object)new { role = "tool", tool_call_id = m.ToolCallId ?? "", content = m.Content });
            else if (m.ToolCalls is { Count: > 0 })
                list.Add(ollama
                    ? new
                    {
                        role = "assistant",
                        content = m.Content,
                        tool_calls = m.ToolCalls.Select(tc => new
                        {
                            function = new
                            {
                                name = tc.Name,
                                arguments = JsonSerializer.Deserialize<JsonElement>(
                                    string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson),
                            },
                        }).ToArray(),
                    }
                    : (object)new
                    {
                        role = "assistant",
                        content = m.Content,
                        tool_calls = m.ToolCalls.Select(tc => new
                        {
                            id = tc.Id,
                            type = "function",
                            function = new { name = tc.Name, arguments = tc.ArgumentsJson },
                        }).ToArray(),
                    });
            else
                list.Add(new { role = m.Role, content = m.Content });
        }
        return JsonSerializer.Serialize(list);
    }

    private static string ToolsJson(IReadOnlyList<AiToolSpec> tools) =>
        JsonSerializer.Serialize(tools.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.Name,
                description = t.Description,
                parameters = JsonSerializer.Deserialize<JsonElement>(t.ParametersJson),
            },
        }));

    private static async Task<AiTurn?> ExternalTurnAsync(
        IReadOnlyList<AiChatMessage> history, string? system,
        IReadOnlyList<AiToolSpec>? tools, double temperature, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Config.Endpoint)) return null;

        var sb = new StringBuilder();
        sb.Append("{\"model\":").Append(JsonSerializer.Serialize(Config.Model));
        sb.Append(",\"temperature\":").Append(temperature.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"messages\":").Append(MessagesJson(history, system));
        if (tools is { Count: > 0 })
        {
            sb.Append(",\"tools\":").Append(ToolsJson(tools));
            sb.Append(",\"tool_choice\":\"auto\"");
        }
        AppendThinking(sb);
        sb.Append('}');

        var key = RevealApiKey();
        var raw = await PostAsync(Config.Endpoint, sb.ToString(),
            string.IsNullOrEmpty(key) ? null : "Bearer " + key,
            TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
        if (raw is null) return null;

        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            return null;

        var msg = choices[0].GetProperty("message");
        var text = msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
            ? (c.GetString() ?? "") : "";

        var calls = new List<AiToolCall>();
        if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in tcs.EnumerateArray())
            {
                var id = tc.TryGetProperty("id", out var idv) ? (idv.GetString() ?? "") : "";
                if (!tc.TryGetProperty("function", out var fn)) continue;
                var name = fn.TryGetProperty("name", out var nv) ? (nv.GetString() ?? "") : "";
                var argsRaw = fn.TryGetProperty("arguments", out var av)
                    ? (av.ValueKind == JsonValueKind.String ? (av.GetString() ?? "{}") : av.GetRawText())
                    : "{}";
                calls.Add(new AiToolCall(id, name, argsRaw));
            }
        }
        return new AiTurn(text, calls);
    }

    private static async Task<AiTurn?> OllamaTurnAsync(
        IReadOnlyList<AiChatMessage> history, string? system,
        IReadOnlyList<AiToolSpec>? tools, double temperature, CancellationToken ct)
    {
        var tag = string.IsNullOrEmpty(Config.SelectedLocalModel) ? OllamaModels.Default.OllamaTag : Config.SelectedLocalModel;

        var sb = new StringBuilder();
        sb.Append("{\"model\":").Append(JsonSerializer.Serialize(tag));
        sb.Append(",\"stream\":false");
        sb.Append(",\"messages\":").Append(MessagesJson(history, system, ollama: true));
        sb.Append(",\"options\":{\"temperature\":")
          .Append(temperature.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('}');
        if (tools is { Count: > 0 })
            sb.Append(",\"tools\":").Append(ToolsJson(tools));
        sb.Append('}');

        var raw = await PostAsync(OllamaManager.BaseUrl + "/api/chat", sb.ToString(),
            null, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
        if (raw is null) return null;

        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("message", out var msg)) return null;

        var text = msg.TryGetProperty("content", out var c) ? (c.GetString() ?? "") : "";
        var calls = new List<AiToolCall>();
        if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var tc in tcs.EnumerateArray())
            {
                if (!tc.TryGetProperty("function", out var fn)) continue;
                var name = fn.TryGetProperty("name", out var nv) ? (nv.GetString() ?? "") : "";
                // Ollama 的 arguments 是对象，统一转 JSON 字符串交给执行器
                var argsRaw = fn.TryGetProperty("arguments", out var av) ? av.GetRawText() : "{}";
                calls.Add(new AiToolCall("call_" + (++i), name, argsRaw));
            }
        }

        // 小模型把工具调用写成正文的情况
        if (calls.Count == 0)
        {
            var fallback = TryExtractToolCall(text);
            if (fallback is not null) return new AiTurn("", new[] { fallback });
        }
        return new AiTurn(text, calls);
    }


    /// <summary>
    /// 文本兜底：小模型（如 qwen2.5-coder-3b）不会走原生 tool_calls，而是把调用当 JSON 正文吐出来。
    /// 这里把「```json {name, arguments} ```」还原成一次工具调用，免得整条链路只在外部 API 上可用。
    /// 只认 <see cref="AiTools.IsKnown"/> 里的工具名，模型瞎编的名字不会被当成调用。
    /// </summary>
    private static AiToolCall? TryExtractToolCall(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4000) return null;

        var s = text.Replace("```json", "").Replace("```", "").Trim();
        var start = s.IndexOf('{');
        if (start < 0) return null;

        var depth = 0;
        var end = -1;
        for (var i = start; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}')
            {
                depth--;
                if (depth == 0) { end = i; break; }
            }
        }
        if (end < 0) return null;

        try
        {
            using var doc = JsonDocument.Parse(s[start..(end + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? name = null;
            foreach (var key in new[] { "name", "tool", "action", "function" })
            {
                if (root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                {
                    name = v.GetString();
                    if (!string.IsNullOrWhiteSpace(name)) break;
                }
            }
            if (string.IsNullOrWhiteSpace(name) || !AiTools.IsKnown(name)) return null;

            var args = "{}";
            foreach (var key in new[] { "arguments", "args", "parameters", "input" })
            {
                if (!root.TryGetProperty(key, out var a)) continue;
                args = a.ValueKind == JsonValueKind.String ? (a.GetString() ?? "{}") : a.GetRawText();
                break;
            }
            return new AiToolCall("call_txt_1", name, args);
        }
        catch { return null; }
    }

    // ===== 流式单轮（内容边生成边回调，工具调用在结束时一次性给出）=====

    /// <summary>
    /// 流式发一轮。文本增量通过 <paramref name="onDelta"/> 实时回调；
    /// 工具调用（若有）在流结束后随 <see cref="AiTurn"/> 一起返回。
    /// <para>OpenAI 用 SSE（<c>data: {...}</c>，delta.tool_calls 按 index 分片拼装）；
    /// Ollama 用 NDJSON（每行一个 JSON，tool_calls 只在收尾包里）。</para>
    /// </summary>
    public static async Task<AiTurn?> ChatTurnStreamAsync(
        IReadOnlyList<AiChatMessage> history,
        string? system,
        IReadOnlyList<AiToolSpec>? tools,
        Action<string>? onDelta,
        double temperature = 0.3,
        CancellationToken ct = default)
    {
        if (history is null || history.Count == 0) return new AiTurn("", Array.Empty<AiToolCall>());
        if (!Config.Enabled) return null;

        try
        {
            return Config.Mode == AiMode.External
                ? await ExternalStreamAsync(history, system, tools, onDelta, temperature, ct).ConfigureAwait(false)
                : await OllamaStreamAsync(history, system, tools, onDelta, temperature, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
        catch { return null; }
    }

    private static async Task<HttpResponseMessage?> PostStreamAsync(
        string url, string json, string? authorization, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

        for (var attempt = 0; ; attempt++)
        {
            linked.CancelAfter(timeout);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                if (!string.IsNullOrEmpty(authorization))
                    req.Headers.TryAddWithoutValidation("Authorization", authorization);

                var resp = await Shared.Value
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                    .ConfigureAwait(false);

                // 失败响应交给调用方判断前先重试，避免流式场景把 429 当"无回复"
                if (resp.IsSuccessStatusCode || attempt >= RetryDelaysMs.Length || !IsRetryable(resp.StatusCode))
                    return resp;

                var delay = RetryDelay(resp, attempt);
                resp.Dispose();
                await Task.Delay(delay, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch
            {
                if (attempt >= RetryDelaysMs.Length) return null;
                try { await Task.Delay(RetryDelaysMs[attempt], ct).ConfigureAwait(false); }
                catch { return null; }
            }
        }
    }

    // 免费档模型（智谱 Flash 系列）429 极频繁：实测 15 次请求有 7 次被拒，必须退避重试
    private static readonly int[] RetryDelaysMs = { 2000, 5000, 10000, 20000 };

    /// <summary>限流与网关抖动可重试；其余 4xx 是请求本身的问题，重试没有意义。</summary>
    private static bool IsRetryable(System.Net.HttpStatusCode code) =>
        code == System.Net.HttpStatusCode.TooManyRequests || (int)code >= 500;

    private static TimeSpan RetryDelay(HttpResponseMessage resp, int attempt)
    {
        var retryAfter = resp.Headers.RetryAfter;
        if (retryAfter?.Delta is { } d && d > TimeSpan.Zero && d <= TimeSpan.FromSeconds(30)) return d;
        return TimeSpan.FromMilliseconds(RetryDelaysMs[attempt]);
    }

    /// <summary>是否为智谱端点。只有它认 thinking 参数，别家带上会 400。</summary>
    private static bool IsZhipuEndpoint() =>
        Config.Endpoint.Contains("bigmodel.cn", StringComparison.OrdinalIgnoreCase)
        || Config.Endpoint.Contains("z.ai", StringComparison.OrdinalIgnoreCase);

    /// <summary>智谱端点按配置关闭思考，避免 reasoning_tokens 吃光 max_tokens。</summary>
    private static void AppendThinking(StringBuilder sb)
    {
        if (!Config.ThinkingEnabled && IsZhipuEndpoint())
            sb.Append(",\"thinking\":{\"type\":\"disabled\"}");
    }

    private static async Task<AiTurn?> ExternalStreamAsync(
        IReadOnlyList<AiChatMessage> history, string? system,
        IReadOnlyList<AiToolSpec>? tools, Action<string>? onDelta,
        double temperature, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Config.Endpoint)) return null;

        var sb = new StringBuilder();
        sb.Append("{\"model\":").Append(JsonSerializer.Serialize(Config.Model));
        sb.Append(",\"temperature\":").Append(temperature.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"stream\":true");
        sb.Append(",\"messages\":").Append(MessagesJson(history, system));
        if (tools is { Count: > 0 })
        {
            sb.Append(",\"tools\":").Append(ToolsJson(tools));
            sb.Append(",\"tool_choice\":\"auto\"");
        }
        AppendThinking(sb);
        sb.Append('}');

        var key = RevealApiKey();
        using var resp = await PostStreamAsync(Config.Endpoint, sb.ToString(),
            string.IsNullOrEmpty(key) ? null : "Bearer " + key,
            TimeSpan.FromSeconds(180), ct).ConfigureAwait(false);
        if (resp is null || !resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var text = new StringBuilder();
        var calls = new Dictionary<int, (string Id, string Name, StringBuilder Args)>();

        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var payload = line.AsSpan(5).Trim().ToString();
            if (payload.Length == 0) continue;
            if (payload == "[DONE]") break;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(payload); } catch { continue; }
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                    continue;
                if (!choices[0].TryGetProperty("delta", out var delta)) continue;

                if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    var piece = c.GetString() ?? "";
                    if (piece.Length > 0)
                    {
                        text.Append(piece);
                        onDelta?.Invoke(piece);
                    }
                }

                if (delta.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcs.EnumerateArray())
                    {
                        var idx = tc.TryGetProperty("index", out var iv) && iv.TryGetInt32(out var n) ? n : 0;
                        if (!calls.TryGetValue(idx, out var acc))
                        {
                            acc = ("", "", new StringBuilder());
                        }
                        if (tc.TryGetProperty("id", out var idv) && idv.ValueKind == JsonValueKind.String)
                            acc.Id = idv.GetString() ?? acc.Id;
                        if (tc.TryGetProperty("function", out var fn))
                        {
                            if (fn.TryGetProperty("name", out var nv) && nv.ValueKind == JsonValueKind.String)
                            {
                                var name = nv.GetString() ?? "";
                                if (name.Length > 0) acc.Name = name;
                            }
                            if (fn.TryGetProperty("arguments", out var av) && av.ValueKind == JsonValueKind.String)
                                acc.Args.Append(av.GetString());
                        }
                        calls[idx] = acc;
                    }
                }
            }
        }

        var list = calls.OrderBy(kv => kv.Key)
            .Select(kv => new AiToolCall(
                string.IsNullOrEmpty(kv.Value.Id) ? "call_" + kv.Key : kv.Value.Id,
                kv.Value.Name,
                kv.Value.Args.Length == 0 ? "{}" : kv.Value.Args.ToString()))
            .ToList();

        return new AiTurn(text.ToString(), list);
    }

    private static async Task<AiTurn?> OllamaStreamAsync(
        IReadOnlyList<AiChatMessage> history, string? system,
        IReadOnlyList<AiToolSpec>? tools, Action<string>? onDelta,
        double temperature, CancellationToken ct)
    {
        var tag = string.IsNullOrEmpty(Config.SelectedLocalModel) ? OllamaModels.Default.OllamaTag : Config.SelectedLocalModel;

        var sb = new StringBuilder();
        sb.Append("{\"model\":").Append(JsonSerializer.Serialize(tag));
        sb.Append(",\"stream\":true");
        sb.Append(",\"messages\":").Append(MessagesJson(history, system, ollama: true));
        sb.Append(",\"options\":{\"temperature\":")
          .Append(temperature.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('}');
        if (tools is { Count: > 0 })
            sb.Append(",\"tools\":").Append(ToolsJson(tools));
        sb.Append('}');

        using var resp = await PostStreamAsync(OllamaManager.BaseUrl + "/api/chat", sb.ToString(),
            null, TimeSpan.FromSeconds(300), ct).ConfigureAwait(false);
        if (resp is null || !resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var text = new StringBuilder();
        var calls = new List<AiToolCall>();

        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); } catch { continue; }
            using (doc)
            {
                if (doc.RootElement.TryGetProperty("message", out var msg))
                {
                    if (msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                    {
                        var piece = c.GetString() ?? "";
                        if (piece.Length > 0)
                        {
                            text.Append(piece);
                            onDelta?.Invoke(piece);
                        }
                    }

                    if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                    {
                        var i = calls.Count;
                        foreach (var tc in tcs.EnumerateArray())
                        {
                            if (!tc.TryGetProperty("function", out var fn)) continue;
                            var name = fn.TryGetProperty("name", out var nv) ? (nv.GetString() ?? "") : "";
                            var argsRaw = fn.TryGetProperty("arguments", out var av) ? av.GetRawText() : "{}";
                            calls.Add(new AiToolCall("call_" + (++i), name, argsRaw));
                        }
                    }
                }

                if (doc.RootElement.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True)
                    break;
            }
        }

        if (calls.Count == 0)
        {
            var fallback = TryExtractToolCall(text.ToString());
            if (fallback is not null) return new AiTurn("", new[] { fallback });
        }
        return new AiTurn(text.ToString(), calls);
    }
}
