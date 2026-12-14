using System.Text;
using System.Text.Json;
using MCLCS.Core.Utils;

namespace MCLCS.Core.Ai;

/// <summary>模型发起的一次工具调用（OpenAI 的 tool_calls / Ollama 的 message.tool_calls 归一化后的形状）。</summary>
public sealed record AiToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>提供给模型的工具描述。<paramref name="ParametersJson"/> 是 JSON Schema 原文，两家协议通用。</summary>
public sealed record AiToolSpec(string Name, string Description, string ParametersJson);

/// <summary>
/// AI 助手可调用的工具集合。
/// <para><b>当前只开只读</b>：read_file / list_dir / search_text / read_log_tail。理由——
/// 桌面端没有沙箱，写入与执行一旦被幻觉驱动就是事故；先把「自己去找证据」这一步做对，
/// 写入能力再按需逐个开放并要求确认。</para>
/// <para><b>边界</b>：所有路径解析后必须落在白名单根内（游戏目录、启动器配置目录），
/// <c>..</c> 逃逸由 <see cref="Path.GetFullPath(string)"/> 归一化后被前缀校验拦下。</para>
/// </summary>
public static class AiTools
{
    private const int MaxReadBytes = 64 * 1024;
    private const int MaxListEntries = 200;
    private const int MaxSearchFiles = 2000;
    private const int MaxSearchHits = 50;

    /// <summary>允许访问的根目录：游戏目录 + 启动器配置目录。</summary>
    private static IReadOnlyList<string> AllowedRoots()
    {
        var list = new List<string>(2);
        try { list.Add(Path.GetFullPath(GameConstants.DefaultGameRoot)); } catch { /* 目录不存在时忽略 */ }
        try
        {
            list.Add(Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                GameConstants.LauncherName)));
        }
        catch { /* ignore */ }
        return list;
    }

    public static IReadOnlyList<AiToolSpec> Specs { get; } = new[]
    {
        new AiToolSpec(
            "list_dir",
            "列出某个目录下的文件与子目录。path 相对游戏目录（.minecraft），省略则为游戏目录本身。",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"相对游戏目录的路径，例如 mods 或 config/subdir；省略表示游戏根目录"},
              "pattern":{"type":"string","description":"可选，文件名过滤，支持 * 通配，例如 *.log"}
            },"required":[]}
            """),
        new AiToolSpec(
            "read_file",
            "读取文本文件内容（超过 64KB 会截断）。适合看日志、配置、崩溃报告。",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"相对游戏目录的文件路径，例如 logs/latest.log"},
              "max_lines":{"type":"integer","description":"最多返回多少行，默认 400"}
            },"required":["path"]}
            """),
        new AiToolSpec(
            "search_text",
            "在目录内递归搜索文本，返回命中的文件名、行号与所在行。适合找报错关键字。",
            """
            {"type":"object","properties":{
              "query":{"type":"string","description":"要搜索的关键字（不区分大小写）"},
              "path":{"type":"string","description":"搜索起点，相对游戏目录，默认整个游戏目录"},
              "glob":{"type":"string","description":"文件名过滤，例如 *.log 或 *.txt，默认只搜常见文本扩展名"},
              "max_results":{"type":"integer","description":"最多返回条数，默认 50"}
            },"required":["query"]}
            """),
        new AiToolSpec(
            "remember",
            "把一条长期有用的信息记下来（跨会话保留）。适合记 Java 路径、常用游戏版本、机器配置、玩家偏好。" +
            "一句话说清即可，不要记临时性的内容。",
            """
            {"type":"object","properties":{
              "text":{"type":"string","description":"要记住的一句话，例如「玩家常用 Java 21，路径 D:/java/jdk-21/bin/javaw.exe」"}
            },"required":["text"]}
            """),
        new AiToolSpec(
            "write_file",
            "覆盖写入一个文本文件（会自动备份原文件为 .bak-时间戳）。仅限游戏目录内的文本类文件；" +
            "禁止 .jar/.exe/.dll 等可执行或依赖文件。内容超过 200KB 会被拒绝。",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"相对游戏目录的文件路径，例如 config/mymod.json"},
              "content":{"type":"string","description":"完整的新内容（整文件覆盖）"},
              "reason":{"type":"string","description":"一句话说明为什么要改，给用户确认时看"}
            },"required":["path","content"]}
            """),
        new AiToolSpec(
            "read_log_tail",
            "读取最新日志的末尾若干行（等价于看 logs/latest.log 结尾），用于快速定位最后一次启动的错误。",
            """
            {"type":"object","properties":{
              "lines":{"type":"integer","description":"末尾行数，默认 200，最多 1000"}
            },"required":[]}
            """),
    };

    private static readonly HashSet<string> Known =
        new(Specs.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);

    public static bool IsKnown(string name) => !string.IsNullOrEmpty(name) && Known.Contains(name);

    /// <summary>写类工具：执行前必须拿到用户确认。</summary>
    public static bool IsWriteTool(string name) =>
        string.Equals(name, "write_file", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> BlockedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".jar", ".zip", ".exe", ".dll", ".so", ".dylib", ".class", ".pak", ".dat",
        };

    /// <summary>
    /// 执行一次工具调用。任何失败都以文字返回（给模型看），不抛异常打断对话。
    /// <para><paramref name="confirm"/> 是写类工具的授权通道：没有它就不执行。
    /// 读取类工具不走确认，避免每次看日志都弹框。</para>
    /// </summary>
    public static async Task<string> ExecuteAsync(
        AiToolCall call, CancellationToken ct = default, Func<AiToolCall, Task<bool>>? confirm = null)
    {
        try
        {
            using var args = string.IsNullOrWhiteSpace(call.ArgumentsJson)
                ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(call.ArgumentsJson);

            var root = args.RootElement;

            if (IsWriteTool(call.Name))
            {
                if (confirm is null)
                    return "[工具错误] 写入类工具需要用户授权，但当前没有确认通道，已取消";
                if (!await confirm(call).ConfigureAwait(false))
                    return "[工具拒绝] 用户未批准本次写入，未做任何修改";
                return WriteFile(root);
            }

            return call.Name.ToLowerInvariant() switch
            {
                "list_dir" => ListDir(root),
                "read_file" => ReadFile(root),
                "search_text" => SearchText(root, ct),
                "read_log_tail" => ReadLogTail(root),
                "remember" => Remember(root),
                _ => $"[工具错误] 未知工具：{call.Name}",
            };
        }
        catch (Exception ex)
        {
            return $"[工具错误] {ex.Message}";
        }
    }

    /// <summary>写文件的确认摘要（ViewModel 弹框用，避免把整个 content 塞进对话框）。</summary>
    public static (string Path, string Reason, string Preview, int Bytes) DescribeWrite(AiToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var r = doc.RootElement;
            var path = GetString(r, "path");
            var reason = GetString(r, "reason");
            var content = GetString(r, "content");
            var preview = content.Length > 800 ? content[..800] + "\n…（已截断）" : content;
            return (path, reason, preview, Encoding.UTF8.GetByteCount(content));
        }
        catch
        {
            return ("", "", "", 0);
        }
    }

    private static string WriteFile(JsonElement args)
    {
        var raw = GetString(args, "path");
        if (string.IsNullOrWhiteSpace(raw)) return "[工具错误] 缺少 path";
        if (!TryResolve(raw, out var full, out var err)) return err;

        var ext = Path.GetExtension(full);
        if (BlockedExtensions.Contains(ext))
            return $"[工具错误] 出于安全考虑不允许写入 {ext} 文件";

        var content = GetString(args, "content");
        var bytes = Encoding.UTF8.GetByteCount(content);
        if (bytes > 200 * 1024) return $"[工具错误] 内容过大（{bytes / 1024}KB），上限 200KB";

        var dir = Path.GetDirectoryName(full);
        if (dir is not null) Directory.CreateDirectory(dir);

        string? backup = null;
        if (File.Exists(full))
        {
            backup = full + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            try { File.Copy(full, backup, overwrite: true); }
            catch (Exception ex) { return $"[工具错误] 备份失败，已中止：{ex.Message}"; }
        }

        try
        {
            File.WriteAllText(full, content, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            return $"[工具错误] 写入失败：{ex.Message}";
        }

        var rel = Display(full);
        return backup is null
            ? $"已写入 {rel}（新建，{bytes} 字节）"
            : $"已写入 {rel}（{bytes} 字节），原文件备份为 {Path.GetFileName(backup)}";
    }

    // ---------------- 具体实现 ----------------

    private static string Remember(JsonElement args)
    {
        var text = GetString(args, "text");
        if (string.IsNullOrWhiteSpace(text)) return "[工具错误] 缺少 text";
        return AiMemory.Add(text)
            ? "已记住：" + text
            : "这条信息已经在记忆里，未重复添加";
    }

    private static string ListDir(JsonElement args)
    {
        var raw = GetString(args, "path");
        if (!TryResolve(raw, out var full, out var err)) return err;
        if (!Directory.Exists(full)) return $"[工具错误] 目录不存在：{raw}";

        var pattern = GetString(args, "pattern");
        var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false };
        IEnumerable<string> entries = string.IsNullOrWhiteSpace(pattern)
            ? Directory.EnumerateFileSystemEntries(full, "*", opts)
            : Directory.EnumerateFiles(full, pattern, opts);

        var sb = new StringBuilder();
        sb.AppendLine($"目录：{Display(full)}");
        var n = 0;
        foreach (var e in entries.Take(MaxListEntries))
        {
            var isDir = Directory.Exists(e);
            var info = isDir ? "" : "  " + Human((new FileInfo(e).Length));
            sb.AppendLine($"{(isDir ? "[DIR] " : "[FILE]")}{Path.GetFileName(e)}{info}");
            n++;
        }
        if (n == 0) sb.AppendLine("（空目录）");
        else if (n >= MaxListEntries) sb.AppendLine($"…（仅显示前 {MaxListEntries} 项）");
        return sb.ToString();
    }

    private static string ReadFile(JsonElement args)
    {
        var raw = GetString(args, "path");
        if (!TryResolve(raw, out var full, out var err)) return err;
        if (!File.Exists(full)) return $"[工具错误] 文件不存在：{raw}";

        var fi = new FileInfo(full);
        if (fi.Length > 4 * 1024 * 1024) return $"[工具错误] 文件过大（{Human(fi.Length)}），请用 search_text 定位片段";

        var maxLines = GetInt(args, "max_lines", 400);
        if (maxLines <= 0) maxLines = 400;

        using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var sb = new StringBuilder();
        var readBytes = 0;
        var line = 0;
        while (!reader.EndOfStream && line < maxLines && readBytes < MaxReadBytes)
        {
            var l = reader.ReadLine() ?? "";
            line++;
            readBytes += l.Length + 1;
            sb.Append(line).Append(": ").AppendLine(l);
        }
        if (!reader.EndOfStream)
            sb.AppendLine($"…（文件更长，已按 max_lines={maxLines} / {MaxReadBytes >> 10}KB 截断）");
        return sb.ToString();
    }

    private static string SearchText(JsonElement args, CancellationToken ct)
    {
        var query = GetString(args, "query");
        if (string.IsNullOrWhiteSpace(query)) return "[工具错误] 缺少 query";

        var rawPath = GetString(args, "path");
        if (!TryResolve(rawPath, out var start, out var err)) return err;
        if (!Directory.Exists(start) && !File.Exists(start)) return $"[工具错误] 路径不存在：{rawPath}";

        var glob = GetString(args, "glob");
        var patterns = string.IsNullOrWhiteSpace(glob)
            ? new[] { "*.log", "*.txt", "*.json", "*.cfg", "*.toml", "*.yaml", "*.yml", "*.properties", "*.md" }
            : new[] { glob };

        var max = GetInt(args, "max_results", MaxSearchHits);
        if (max <= 0) max = MaxSearchHits;

        var sb = new StringBuilder();
        var hits = 0;
        var scanned = 0;

        IEnumerable<string> files;
        try
        {
            files = File.Exists(start)
                ? new[] { start }
                : patterns.SelectMany(p => Directory.EnumerateFiles(start, p,
                    new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 6 }));
        }
        catch (Exception ex) { return $"[工具错误] 枚举失败：{ex.Message}"; }

        foreach (var f in files)
        {
            if (hits >= max || scanned >= MaxSearchFiles || ct.IsCancellationRequested) break;
            scanned++;
            try
            {
                var info = new FileInfo(f);
                if (info.Length > 8 * 1024 * 1024) continue;

                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs, Encoding.UTF8, true);
                var lineNo = 0;
                while (!reader.EndOfStream && hits < max)
                {
                    var l = reader.ReadLine() ?? "";
                    lineNo++;
                    if (l.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    sb.Append(Display(f)).Append(':').Append(lineNo).Append(": ")
                      .AppendLine(l.Length > 300 ? l[..300] + "…" : l);
                    hits++;
                }
            }
            catch { /* 单个文件读失败就跳过 */ }
        }

        if (hits == 0) return $"未找到包含「{query}」的内容（已扫描 {scanned} 个文件）";
        if (hits >= max) sb.AppendLine($"…（已达上限 {max} 条，请缩小范围或换关键字）");
        return sb.ToString();
    }

    private static string ReadLogTail(JsonElement args)
    {
        var root = AllowedRoots().FirstOrDefault();
        if (root is null) return "[工具错误] 无法确定游戏目录";

        var log = Path.Combine(root, "logs", "latest.log");
        if (!File.Exists(log))
        {
            var alt = Path.Combine(root, "logs");
            return Directory.Exists(alt)
                ? "[工具错误] 没有 latest.log，可用 list_dir 查看 logs 目录下的其他文件"
                : "[工具错误] 找不到 logs 目录";
        }

        var want = Math.Clamp(GetInt(args, "lines", 200), 1, 1000);
        var all = File.ReadLines(log).TakeLast(want).ToArray();
        var sb = new StringBuilder();
        sb.AppendLine($"logs/latest.log 末尾 {all.Length} 行：");
        for (var i = 0; i < all.Length; i++) sb.AppendLine(all[i]);
        return sb.ToString();
    }

    // ---------------- 辅助 ----------------

    private static bool TryResolve(string? input, out string full, out string error)
    {
        full = "";
        error = "";
        var roots = AllowedRoots();
        if (roots.Count == 0) { error = "[工具错误] 未配置游戏目录"; return false; }

        var path = string.IsNullOrWhiteSpace(input) ? "." : input.Trim().Trim('"');
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(roots[0], path));
        }
        catch (Exception ex) { error = $"[工具错误] 路径非法：{ex.Message}"; return false; }

        foreach (var r in roots)
        {
            var rootFull = Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        error = "[工具错误] 路径超出允许范围（仅限游戏目录与启动器配置目录）";
        return false;
    }

    private static string Display(string full)
    {
        foreach (var r in AllowedRoots())
        {
            var rootFull = Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                return "~" + full[rootFull.Length..].Replace('\\', '/');
        }
        return full;
    }

    private static string GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

    private static int GetInt(JsonElement root, string name, int fallback)
    {
        if (!root.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return fallback;
    }

    private static string Human(long bytes) => bytes switch
    {
        < 1024 => bytes + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#") + " KB",
        _ => (bytes / 1024.0 / 1024.0).ToString("0.#") + " MB",
    };
}
