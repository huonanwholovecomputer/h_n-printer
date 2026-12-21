using System.Text.Json.Nodes;

namespace Hn.Persistence;

/// <summary>print_config.cloud_order_schedule / cloud_convert_worker 的保真读写（只改已知两键，保留未知字段）。</summary>
public static class CloudOrderScheduleStore
{
    public static JsonObject Read(PrintConfigDocument document) =>
        OrderSchedule.Normalize(document.Root.TryGetPropertyValue("cloud_order_schedule", out var node) ? node : null);

    public static bool ConvertWorkerEnabled(PrintConfigDocument document)
    {
        if (document.Root.TryGetPropertyValue("cloud_convert_worker", out var node) && node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<int>(out var i)) return i != 0;
            if (v.TryGetValue<string>(out var s) && s.Trim().ToLowerInvariant() is var t && t is "0" or "false" or "no" or "off") return false;
        }
        return true;
    }

    public static JsonObject Save(PrintConfigDocument document, JsonNode? schedule, DateTime? now = null, bool createBackup = true)
    {
        var normalized = OrderSchedule.NormalizeForSave(schedule, now);
        document.Root["cloud_order_schedule"] = normalized.DeepClone();
        return normalized;
    }
}
