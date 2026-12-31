using System.Text.Json;
using System.Text.Json.Nodes;

namespace Heron.Plugins.SessionArchive;

internal sealed record MemorySettings(string EmbedderUrl, string EmbedderModel, int EmbeddingDims,
    string EmbedderKeyFile, string LlmProvider, string LlmModel, string ReasoningEffort, double BackfillDays, bool NativeSceneRouting = false, bool CaptureEditHistory = false);

internal sealed class MemorySettingsFile(string directory)
{
    public string FilePath => Path.Combine(directory, "settings.json");
    public string VectorDirectory => Path.Combine(directory, "data", "data", "vector_db");
    private string LegacyPath => Path.Combine(directory, "Input.json");

    private static readonly string[] LegacyFields =
        ["embedder_url", "embedder_model", "embedding_dims", "embedder_key_file", "backfill_days"];

    public (MemorySettings Settings, bool Importing) Load()
    {
        var document = Read(FilePath);
        var importing = document == null && File.Exists(LegacyPath);
        return (Decode(document ?? (importing ? ReadLegacy() : new JsonObject())), importing);
    }

    internal static JsonObject? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return JsonNode.Parse(reader.ReadToEnd()) as JsonObject ?? throw new JsonException(ArchiveText.Resolve("settings.error.notObject", "配置必须是 JSON 对象。"));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal JsonObject LocalDocument() => Read(FilePath) ?? ReadLegacy();

    private JsonObject ReadLegacy()
    {
        var source = Read(LegacyPath);
        var result = new JsonObject();
        if (source == null) return result;
        foreach (var key in LegacyFields)
            if (source[key] is { } value) result[key] = value.DeepClone();
        if (source["with"] is JsonArray items)
            foreach (var item in items.OfType<JsonObject>())
                foreach (var key in LegacyFields)
                    if (item[key] is { } value) result[key] = value.DeepClone();
        return result;
    }

    private static MemorySettings Decode(JsonObject document)
    {
        T Field<T>(string name, T fallback) => document[name] is { } value ? value.GetValue<T>() : fallback;
        return new(Field("embedder_url", ""), Field("embedder_model", "qwen3-embedding-4b"),
            Field("embedding_dims", 2560), Field("embedder_key_file", ""), Field("llm_provider", "codebuddy"),
            Field("llm_model", "deepseek-v4.1-flash"), Field("llm_reasoning_effort", ""), Field("backfill_days", 0d),
            Field("native_scene_routing", false), Field("capture_edit_history", false));
    }

    public void Save(MemorySettings settings, MemorySettings original)
    {
        if (!Uri.TryCreate(settings.EmbedderUrl, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0
            || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException(ArchiveText.Resolve("settings.error.embedderUrl", "请填写不含账号、密钥或查询参数的 HTTP(S) Embedding 接口地址。"));
        if (settings.EmbedderModel.Length == 0 || settings.LlmProvider.Length == 0 || settings.LlmModel.Length == 0)
            throw new ArgumentException(ArchiveText.Resolve("settings.error.requiredModels", "请填写 Embedding 模型、LLM 渠道和模型。"));
        if (settings.EmbeddingDims <= 0 || !double.IsFinite(settings.BackfillDays) || settings.BackfillDays < 0)
            throw new ArgumentException(ArchiveText.Resolve("settings.error.dimsOrDays", "向量维度必须为正整数，首次回补天数不能为负数。"));
        if (!File.Exists(Path.GetFullPath(settings.EmbedderKeyFile.Length == 0 ? "embedder.key" : settings.EmbedderKeyFile, directory)))
            throw new ArgumentException(ArchiveText.Resolve("settings.error.keyFile", "找不到 Embedding 密钥文件。请填写路径，或将文件放在记忆目录下并命名为 embedder.key。"));

        var document = Read(FilePath);
        var existed = document != null;
        var current = Decode(document ?? ReadLegacy());
        if (current != original)
            throw new InvalidOperationException(ArchiveText.Resolve("settings.error.conflict", "配置已在别处修改，请重新读取后再保存。"));
        if (HasVectorIndex && (settings.EmbedderModel != current.EmbedderModel || settings.EmbeddingDims != current.EmbeddingDims))
            throw new InvalidOperationException(ArchiveText.Resolve("settings.error.vectorLocked", "已有向量库，不能直接更换 Embedding 模型或维度。请先安排向量索引迁移。"));

        document ??= new JsonObject();
        document["embedder_url"] = settings.EmbedderUrl;
        document["embedder_model"] = settings.EmbedderModel;
        document["embedding_dims"] = settings.EmbeddingDims;
        document["embedder_key_file"] = settings.EmbedderKeyFile;
        document["llm_provider"] = settings.LlmProvider;
        document["llm_model"] = settings.LlmModel;
        document["llm_reasoning_effort"] = settings.ReasoningEffort;
        document["backfill_days"] = settings.BackfillDays;
        document["native_scene_routing"] = settings.NativeSceneRouting;
        document["capture_edit_history"] = settings.CaptureEditHistory;

        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".settings-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            if (existed) File.Replace(temp, FilePath, null);
            else File.Move(temp, FilePath);
        }
        finally { File.Delete(temp); }
    }

    public bool HasVectorIndex => File.Exists(Path.Combine(VectorDirectory, "chroma.sqlite3"));
}

internal sealed partial class ArchiveLibrary
{
    internal static bool ReadEditCapture(string file)
    {
        try { return MemorySettingsFile.Read(file)?["capture_edit_history"]?.GetValue<bool>() == true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return false; }
    }
}
