using System.IO;
using System.Text.Json;
using Hn.Engine.Client;

namespace Hn.Desktop.Engine;

/// <summary>
/// queue.inspect 的进程内只读实现（P1-01b）：读 print_config.json 的 print_queue 快照，
/// 字段与过滤/排序/截断口径对齐 Python engine_cli._op_queue_inspect；不构造 PrinterConfig、不落盘。
/// </summary>
internal static class InProcessQueueReader
{
    public const int MaxItems = 200;

    public static QueueInspectResult Read(string? configPath)
    {
        string path;
        if (configPath is null)
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            path = Path.Combine(appData, "HN打印工具", "print_config.json");
        }
        else
        {
            if (!Path.IsPathFullyQualified(configPath))
            {
                throw new FormatException("args.configPath: must be an absolute path");
            }

            path = configPath;
        }

        path = Path.GetFullPath(path);
        var result = new QueueInspectResult
        {
            ConfigPath = path,
            Exists = File.Exists(path),
            Readable = false,
            Error = null,
            HasQueue = false,
            StackMode = false,
            Count = 0,
            Truncated = false,
            Items = new List<QueueItemInfo>(),
        };
        if (!result.Exists)
        {
            return result;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            result.Error = exception is JsonException ? "JSONDecodeError: " + exception.Message : exception.GetType().Name + ": " + exception.Message;
            return result;
        }

        using (doc)
        {
            var root = doc.RootElement;
            result.Readable = true;
            if (root.ValueKind != JsonValueKind.Object)
            {
                result.Error = "config root is not an object";
                return result;
            }

            result.StackMode = PyTruthy(root, "duplex_stack_mode");
            if (!root.TryGetProperty("print_queue", out var queue) || queue.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            var items = new List<QueueItemInfo>();
            foreach (var raw in queue.EnumerateArray())
            {
                if (raw.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var jobs = new List<QueueJobInfo>();
                if (raw.TryGetProperty("jobs", out var rawJobs) && rawJobs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var job in rawJobs.EnumerateArray())
                    {
                        if (job.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var name = GetString(job, "display_name").Trim();
                        if (name.Length == 0)
                        {
                            var filePath = GetString(job, "file_path");
                            name = Path.GetFileName(filePath);
                        }

                        var pageCount = GetInt(job, "page_count", 0);
                        var copies = GetInt(job, "copies", 1);
                        jobs.Add(new QueueJobInfo
                        {
                            Label = name,
                            PageCount = Math.Max(0, pageCount),
                            PageRange = GetString(job, "page_range"),
                            Copies = Math.Max(1, copies),
                            Duplex = WriteStringIfEmpty(job, "duplex", "on"),
                        });
                    }
                }

                if (jobs.Count == 0)
                {
                    continue;
                }

                items.Add(new QueueItemInfo
                {
                    Id = GetInt(raw, "id", 0),
                    Tab = GetString(raw, "tab"),
                    Created = GetDouble(raw, "created", 0.0),
                    Resume = GetBoolPy(raw, "resume", true),
                    JobCount = jobs.Count,
                    PageCount = jobs.Sum(j => j.PageCount),
                    Jobs = jobs,
                });
            }

            items = items.OrderBy(i => i.Id).ThenBy(i => i.Created).ToList();
            result.Count = items.Count;
            if (items.Count > MaxItems)
            {
                result.Truncated = true;
                items = items.Take(MaxItems).ToList();
            }

            result.HasQueue = items.Count > 0;
            result.Items = items;
            return result;
        }
    }

    private static string GetString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return string.Empty;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? string.Empty,
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            _ => el.GetRawText(),
        };
    }

    private static string WriteStringIfEmpty(JsonElement obj, string name, string fallback)
    {
        var s = GetString(obj, name);
        return s.Length == 0 ? fallback : s;
    }

    private static int GetInt(JsonElement obj, string name, int fallback)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return fallback;
        }

        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetInt32(out var i) => i,
            JsonValueKind.Number when el.TryGetDouble(out var d) && !double.IsNaN(d) && !double.IsInfinity(d) => (int)d,
            JsonValueKind.String when int.TryParse(el.GetString(), out var s) => s,
            _ => fallback,
        };
    }

    private static double GetDouble(JsonElement obj, string name, double fallback)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return fallback;
        }

        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetDouble(out var d) => d,
            JsonValueKind.String when double.TryParse(el.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) => s,
            _ => fallback,
        };
    }

    private static bool GetBoolPy(JsonElement obj, string name, bool defaultValueIfMissing)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return defaultValueIfMissing;
        }

        return el.ValueKind switch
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

    private static bool PyTruthy(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return false;
        }

        return el.ValueKind switch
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
}
