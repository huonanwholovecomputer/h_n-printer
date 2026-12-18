using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Hn.Persistence;

/// <summary>
/// 待继续打印队列的一批（print_config.json 的 print_queue 项）。jobs 保留原始 JSON 对象（旧/新字段不丢），
/// 批次上的未知字段保存在 <see cref="ExtensionData"/>（[JsonExtensionData]）。
/// resume 缺省按 true：从磁盘捡回的等待批次必须等操作员点「▶ 继续队列」，程序不自行出纸。
/// </summary>
public sealed class QueuedPrintBatch
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("tab")]
    public string Tab { get; set; } = string.Empty;

    [JsonPropertyName("created")]
    public double Created { get; set; }

    [JsonPropertyName("resume")]
    public bool Resume { get; set; } = true;

    [JsonPropertyName("jobs")]
    public List<JsonElement> Jobs { get; set; } = new();

    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; set; } = new();
}

public sealed record PrintQueueSnapshot(
    bool Exists,
    bool Readable,
    string? Error,
    IReadOnlyList<QueuedPrintBatch> Items)
{
    public bool HasQueue => Items.Count > 0;
    public int Count => Items.Count;
}

/// <summary>单个排队任务的续打可行性（硬规矩 13：remedy_pending 非空不得被重打入口/补打队列/退出放弃捡走）。</summary>
public sealed record PrintQueueJobResumeState(
    int Index,
    string DisplayName,
    string FilePath,
    string? RemedyPending,
    bool Resumable,
    string? BlockedReason);

/// <summary>一个等待批次的续打视图：CanResume=true 仅当 resume=true 且批次内所有任务都不受限；只读不落盘。</summary>
public sealed record PrintQueueBatchResumeState(
    QueuedPrintBatch Batch,
    bool CanResume,
    string? BlockedReason,
    IReadOnlyList<PrintQueueJobResumeState> Jobs);

/// <summary>
/// 忙时排队落盘（P1-02e「忙不等于丢活」的持久化部分）：读写 print_config.json 的 print_queue，
///   · 读取沿用 Python _sanitize_print_queue（空 jobs 批次丢弃、坏条目跳过、resume 缺省 true、保留未知字段）；
///   · 入队必写 resume=true（重启后等操作员确认）；未给 id 自动分配 max(id)+1；
///   · 写盘原子替换且保留 print_config.json 其余全部键（包括未知键）；配置坏/根非对象时写操作抛错，不吞坏文件；
///   · 测试/调用方显式传 config 路径，绝不访问真实 %APPDATA%。
/// </summary>
public static class PrintQueueStore
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static PrintQueueSnapshot Read(string configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath))
        {
            throw new ArgumentException("configPath 不能为空", nameof(configPath));
        }

        var path = Path.GetFullPath(configPath);
        if (!File.Exists(path))
        {
            return new PrintQueueSnapshot(false, false, null, Array.Empty<QueuedPrintBatch>());
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new PrintQueueSnapshot(true, false, exception.Message, Array.Empty<QueuedPrintBatch>());
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new PrintQueueSnapshot(true, true, "config root is not an object", Array.Empty<QueuedPrintBatch>());
            }

            if (!document.RootElement.TryGetProperty("print_queue", out var queue) || queue.ValueKind != JsonValueKind.Array)
            {
                return new PrintQueueSnapshot(true, true, null, Array.Empty<QueuedPrintBatch>());
            }

            return new PrintQueueSnapshot(true, true, null, ParseBatches(queue));
        }
    }

    /// <summary>入队一批并原子落盘；必须带至少一个 job；写回时强制 resume=true。</summary>
    public static QueuedPrintBatch Enqueue(string configPath, QueuedPrintBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var path = Path.GetFullPath(configPath);
        var snapshot = Read(path);
        if (snapshot.Exists && !snapshot.Readable)
        {
            throw new InvalidDataException($"print_config.json 无法解析，拒绝覆盖：{snapshot.Error}");
        }

        if (snapshot.Error is not null)
        {
            throw new InvalidDataException($"print_config.json 根不是对象，拒绝写入：{snapshot.Error}");
        }

        var jobs = batch.Jobs.Where(job => job.ValueKind == JsonValueKind.Object).Select(job => job.Clone()).ToList();
        if (jobs.Count == 0)
        {
            throw new ArgumentException("不能把空 jobs 批次排进队列（恢复后永远打不出纸）", nameof(batch));
        }

        var items = snapshot.Items.ToList();
        var nextId = items.Count == 0 ? 1 : items.Max(i => i.Id) + 1;
        var id = batch.Id > 0 && items.All(i => i.Id != batch.Id) ? batch.Id : nextId;
        var queued = new QueuedPrintBatch
        {
            Id = id,
            Tab = batch.Tab ?? string.Empty,
            Created = batch.Created,
            Resume = true,
            Jobs = jobs,
            ExtensionData = batch.ExtensionData.ToDictionary(p => p.Key, p => p.Value.Clone()),
        };
        items.Add(queued);
        Write(path, items, createIfMissing: true);
        return queued;
    }

    /// <summary>移除并落盘指定批次；不存在返回 false（不改盘）。</summary>
    public static bool Remove(string configPath, int id)
    {
        var path = Path.GetFullPath(configPath);
        var snapshot = Read(path);
        if (!snapshot.Exists)
        {
            return false;
        }

        if (!snapshot.Readable || snapshot.Error is not null)
        {
            throw new InvalidDataException($"print_config.json 无法解析，拒绝改写：{snapshot.Error}");
        }

        var items = snapshot.Items.ToList();
        var removed = items.RemoveAll(item => item.Id == id) > 0;
        if (removed)
        {
            Write(path, items, createIfMissing: true);
        }

        return removed;
    }

    public static int NextId(string configPath)
    {
        var snapshot = Read(configPath);
        return snapshot.Items.Count == 0 ? 1 : snapshot.Items.Max(item => item.Id) + 1;
    }

    /// <summary>
    /// 生成重启后/操作员点「继续队列」前的续打可行性视图（纯查询、不改盘、不自动发送）：
    ///   · 批次 resume=false（运行中/非等待）→ 整批不可续打；
    ///   · 任一任务 remedy_pending 非空（半成品补救未结）→ 该任务不可续打，整批 CanResume=false（防批处理把受限任务一起重打）；
    ///   · 任一任务缺少/空白 file_path → 不可续打；
    ///   · 只有 resume=true 且所有任务均可续打的批次才 CanResume=true；空批次（Load 已过滤）不会出现。
    /// </summary>
    public static IReadOnlyList<PrintQueueBatchResumeState> BuildResumeView(PrintQueueSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var result = new List<PrintQueueBatchResumeState>(snapshot.Items.Count);
        foreach (var batch in snapshot.Items)
        {
            var jobs = new List<PrintQueueJobResumeState>(batch.Jobs.Count);
            for (var index = 0; index < batch.Jobs.Count; index++)
            {
                var job = batch.Jobs[index];
                var filePath = ReadJobString(job, "file_path");
                var displayName = ReadJobString(job, "display_name");
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = string.IsNullOrWhiteSpace(filePath) ? "(未命名任务)" : Path.GetFileName(filePath);
                }

                var remedy = RemedyPendingMarker(job);
                string? blocked = null;
                if (remedy is not null)
                {
                    blocked = $"补救台账未结（remedy_pending={remedy}），必须先补打成功或作废，不能从队列重打";
                }
                else if (string.IsNullOrWhiteSpace(filePath))
                {
                    blocked = "任务缺少 file_path，无法续打";
                }

                jobs.Add(new PrintQueueJobResumeState(index, displayName, filePath, remedy, blocked is null, blocked));
            }

            string? batchBlocked = null;
            if (!batch.Resume)
            {
                batchBlocked = "批次 resume=false（当前运行中或非等待队列），不可续打";
            }
            else if (jobs.Count == 0)
            {
                batchBlocked = "批次没有可续打任务";
            }
            else if (jobs.Any(job => !job.Resumable))
            {
                batchBlocked = "批次内含受限任务（补救未结或缺少 file_path），整批不自动续打";
            }

            result.Add(new PrintQueueBatchResumeState(batch, batchBlocked is null, batchBlocked, jobs));
        }

        return result;
    }

    /// <summary>取任务上非空的 remedy_pending 标记；缺失/null/空串/空白/false/0 视为空。数字/对象/数组等非标量取原始 JSON。</summary>
    public static string? RemedyPendingMarker(JsonElement job)
    {
        if (job.ValueKind != JsonValueKind.Object || !job.TryGetProperty("remedy_pending", out var marker))
        {
            return null;
        }

        return marker.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => string.IsNullOrWhiteSpace(marker.GetString()) ? null : marker.GetString(),
            JsonValueKind.False => null,
            JsonValueKind.Number when marker.TryGetInt64(out var number) && number == 0 => null,
            _ => JsonNode.Parse(marker.GetRawText())?.ToJsonString() ?? marker.GetRawText(),
        };
    }

    private static string ReadJobString(JsonElement job, string name)
    {
        if (job.ValueKind != JsonValueKind.Object || !job.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    }

    /// <summary>写入 clean 的队列并保留 print_config.json 的其它字段（根损坏/非对象时抛 InvalidDataException）。</summary>
    public static void Write(string configPath, IEnumerable<QueuedPrintBatch> batches, bool createIfMissing = true)
    {
        ArgumentNullException.ThrowIfNull(batches);
        var path = Path.GetFullPath(configPath);
        JsonObject root;
        if (File.Exists(path))
        {
            try
            {
                var parsed = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
                root = parsed as JsonObject ?? throw new InvalidDataException("print_config.json 根不是对象");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("print_config.json 无法解析：" + exception.Message, exception);
            }
        }
        else
        {
            if (!createIfMissing)
            {
                return;
            }

            root = new JsonObject();
        }

        var array = new JsonArray();
        foreach (var batch in SanitizeBatchList(batches))
        {
            array.Add(JsonSerializer.SerializeToNode(batch, WriteOptions));
        }

        root["print_queue"] = array;
        var folder = Path.GetDirectoryName(path) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = File.Create(temp))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                root.WriteTo(writer);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch (Exception)
            {
                // 清理失败不覆盖原异常
            }

            throw;
        }
    }

    private static List<QueuedPrintBatch> ParseBatches(JsonElement queue)
    {
        var result = new List<QueuedPrintBatch>();
        foreach (var raw in queue.EnumerateArray())
        {
            if (raw.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var jobs = new List<JsonElement>();
            if (raw.TryGetProperty("jobs", out var rawJobs) && rawJobs.ValueKind == JsonValueKind.Array)
            {
                foreach (var job in rawJobs.EnumerateArray())
                {
                    if (job.ValueKind == JsonValueKind.Object)
                    {
                        jobs.Add(job.Clone());
                    }
                }
            }

            if (jobs.Count == 0)
            {
                continue;
            }

            var batch = new QueuedPrintBatch
            {
                Id = ReadInt(raw, "id"),
                Tab = ReadString(raw, "tab"),
                Created = ReadDouble(raw, "created"),
                Resume = !raw.TryGetProperty("resume", out var resume) || PyTruthy(resume),
                Jobs = jobs,
            };
            foreach (var prop in raw.EnumerateObject())
            {
                if (prop.Name is not ("id" or "tab" or "created" or "resume" or "jobs"))
                {
                    batch.ExtensionData[prop.Name] = prop.Value.Clone();
                }
            }

            result.Add(batch);
        }

        return result;
    }

    private static IEnumerable<QueuedPrintBatch> SanitizeBatchList(IEnumerable<QueuedPrintBatch> batches)
    {
        foreach (var batch in batches ?? Enumerable.Empty<QueuedPrintBatch>())
        {
            if (batch is null) continue;
            var jobs = batch.Jobs?.Where(j => j.ValueKind == JsonValueKind.Object).Select(j => j.Clone()).ToList() ?? new();
            if (jobs.Count == 0) continue;
            yield return new QueuedPrintBatch
            {
                Id = batch.Id,
                Tab = batch.Tab ?? string.Empty,
                Created = batch.Created,
                Resume = batch.Resume,
                Jobs = jobs,
                ExtensionData = batch.ExtensionData?.ToDictionary(p => p.Key, p => p.Value.Clone()) ?? new(),
            };
        }
    }

    private static int ReadInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return 0;
        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetInt32(out var i) => i,
            JsonValueKind.Number when el.TryGetDouble(out var d) && !double.IsNaN(d) && !double.IsInfinity(d) => (int)d,
            JsonValueKind.String when int.TryParse(el.GetString(), out var s) => s,
            JsonValueKind.True => 1,
            JsonValueKind.False or JsonValueKind.Null => 0,
            _ => 0,
        };
    }

    private static double ReadDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return 0.0;
        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetDouble(out var d) => d,
            JsonValueKind.String when double.TryParse(el.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) => s,
            JsonValueKind.True => 1.0,
            _ => 0.0,
        };
    }

    private static string ReadString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return string.Empty;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? string.Empty,
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            _ => el.GetRawText(),
        };
    }

    private static bool PyTruthy(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Undefined => false,
        JsonValueKind.True => true,
        JsonValueKind.Number => !(el.TryGetDouble(out var d) && d == 0),
        JsonValueKind.String => !string.IsNullOrEmpty(el.GetString()),
        JsonValueKind.Array => el.GetArrayLength() > 0,
        JsonValueKind.Object => el.EnumerateObject().Any(),
        _ => false,
    };
}
