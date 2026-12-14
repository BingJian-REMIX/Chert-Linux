using System.Text;
using System.Text.Json;
using MCLCS.Core.Utils;

namespace MCLCS.Core.Ai;

/// <summary>
/// 跨会话的轻量记忆：只存「玩家环境与偏好」这类长期有用的短句，不存聊天记录。
/// <para>落盘在 <c>%APPDATA%/MCLCS/ai-memory.json</c>；上限 30 条，超出丢最旧的。
/// 由工具的 <c>remember</c> 写入，每轮对话前拼进 system prompt。</para>
/// </summary>
public static class AiMemory
{
    private const int MaxEntries = 30;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        GameConstants.LauncherName, "ai-memory.json");

    public static IReadOnlyList<string> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return Array.Empty<string>();
            var json = File.ReadAllText(FilePath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<string>>(json);
            return list ?? new List<string>();
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>追加一条记忆，重复内容直接忽略。</summary>
    public static bool Add(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return false;
        if (text.Length > 200) text = text[..200];

        var list = Load().ToList();
        if (list.Any(x => string.Equals(x, text, StringComparison.OrdinalIgnoreCase))) return false;

        list.Add(text);
        while (list.Count > MaxEntries) list.RemoveAt(0);

        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (dir is not null) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(list, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), new UTF8Encoding(false));
            return true;
        }
        catch { return false; }
    }

    public static void Clear()
    {
        try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
    }

    /// <summary>拼进 system prompt 的块；没有记忆时返回空串。</summary>
    public static string BuildPromptBlock()
    {
        var list = Load();
        if (list.Count == 0) return "";

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("已知的玩家信息（历史记忆，可直接使用，不必再问）：");
        foreach (var item in list) sb.Append("- ").AppendLine(item);
        sb.AppendLine("如果这次对话里发现了新的长期有用信息（如 Java 路径、常用版本、硬件配置），可调用 remember 记下来。");
        return sb.ToString();
    }
}
