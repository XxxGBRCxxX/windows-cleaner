using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WindowsCleaner.Core.Json;

/// <summary>
/// 全工程唯一的 JSON 选项：pipе、状态文件、报告导出都用这一份，
/// 免得两个进程对同一条消息的序列化/反序列化不一致。
/// </summary>
public static class JsonUtil
{
    public static readonly JsonSerializerOptions Options = Create();

    public static readonly JsonSerializerOptions Indented = Create(indented: true);

    private static JsonSerializerOptions Create(bool indented = false) => new()
    {
        // 中文不转义：日志与报告要人直接读。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = indented,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static string SerializeIndented<T>(T value) => JsonSerializer.Serialize(value, Indented);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    public static T? TryDeserialize<T>(string json) where T : class
    {
        try
        {
            return Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 原子写：临时文件 → 落盘 → 替换。
    /// 过去是「WriteAllText(tmp) → Delete(path) → Move(tmp,path)」，删旧与改名之间有窗口：
    /// 进程在中间退出/断电，原文件就整份消失（appstate.json 丢了，受控重置的闸门会归零）。
    /// 现在用 File.Move(overwrite:true)（底层 MoveFileEx(REPLACE_EXISTING)）一次完成替换。
    /// 临时文件名带 Guid：同进程两个线程写同一路径时不会互相覆盖。
    /// </summary>
    public static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(tmp, content, new System.Text.UTF8Encoding(false));

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                // 目标被短暂占用（杀毒/索引器）：等一下再重试，不要留下没写完的临时文件
                Thread.Sleep(50);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 尽力清理 */ }
                throw;
            }
        }
    }

    public static void WriteAtomic<T>(string path, T value) => WriteAtomic(path, SerializeIndented(value));

    public static T? ReadFile<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            return TryDeserialize<T>(File.ReadAllText(path));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
