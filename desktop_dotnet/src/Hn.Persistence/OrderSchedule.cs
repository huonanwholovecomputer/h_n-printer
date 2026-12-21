using System.Globalization;
using System.Text.Json.Nodes;

namespace Hn.Persistence;

public sealed record OrderPauseState
{
    public bool Paused { get; init; }
    public string Source { get; init; } = "";
    public string RuleId { get; init; } = "";
    public string RuleName { get; init; } = "";
    public string UntilIso { get; init; } = "";
    public string UntilText { get; init; } = "";
    public string Reason { get; init; } = "";
    public IReadOnlyList<string> ActiveRuleNames { get; init; } = Array.Empty<string>();
}

/// <summary>
/// W5/C2 暂停接单时间段规则引擎（纯函数，移植对齐 local_print_tool/order_schedule.py @85aeb6f）：
/// JSON 配置存 print_config.json.cloud_order_schedule；ISO 星期 1=周一..7=周日；跨午夜归属开始日；start==end=全天；
/// 手动 override 优先：force_pause（until 空=手动恢复/到期失效）、force_resume（本时段临时恢复，到期按规则）；
/// 只决定是否接打印单，不影响转换 worker；不读写文件/不联网/不弹 UI。
/// </summary>
public static class OrderSchedule
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static bool Bool(JsonNode? node, bool fallback = false)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<int>(out var i)) return i != 0;
            if (v.TryGetValue<string>(out var s))
            {
                var t = s.Trim().ToLowerInvariant();
                if (t is "1" or "true" or "yes" or "on") return true;
                if (t is "0" or "false" or "no" or "off") return false;
            }
        }
        return fallback;
    }

    private static int? ParseHhmm(JsonNode? node)
    {
        if (node is not JsonValue v || !v.TryGetValue<string>(out var raw)) return null;
        var parts = raw.Trim().Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || parts[0].Length is < 1 or > 2 || parts[1].Length != 2) return null;
        if (!int.TryParse(parts[0], NumberStyles.None, Inv, out var h) || !int.TryParse(parts[1], NumberStyles.None, Inv, out var m)) return null;
        if (h is < 0 or > 23 || m is < 0 or > 59) return null;
        return h * 60 + m;
    }

    private static DateTime? ParseUntil(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return null;
        text = text.Replace('T', ' ');
        string[] formats = { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm" };
        if (DateTime.TryParseExact(text, formats, Inv, DateTimeStyles.None, out var dt)) return dt;
        if (DateTimeOffset.TryParse(text, Inv, DateTimeStyles.AssumeLocal, out var dto)) return dto.LocalDateTime;
        return null;
    }

    private static string FormatDt(DateTime? dt) => dt is { } value ? value.ToString("yyyy-MM-dd HH:mm:ss", Inv) : "";

    public static JsonObject Normalize(JsonNode? raw)
    {
        var src = raw as JsonObject;
        var enabled = Bool(src?["enabled"], true);
        var policy = src?["pause_policy"] is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps.Trim() : "";
        if (policy != "queue_on_server") policy = "queue_on_server";
        var mo = src?["manual_override"] as JsonObject;
        var mode = (mo?["mode"] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms.Trim().ToLowerInvariant() : "none");
        if (mode is not ("none" or "force_pause" or "force_resume")) mode = "none";
        var untilRaw = mo?["until"] is JsonValue uv && uv.TryGetValue<string>(out var us) ? us.Trim() : "";
        var untilText = FormatDt(ParseUntil(untilRaw));
        if (mode == "none") untilText = "";
        var reasonRaw = mo?["reason"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs.Trim() : "";
        var rulesOut = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        if (src?["rules"] is JsonArray rules)
        {
            foreach (var node in rules)
            {
                if (node is not JsonObject r) { index++; continue; }
                var start = ParseHhmm(r["start"]);
                var end = ParseHhmm(r["end"]);
                if (start is null || end is null) { index++; continue; }
                var days = new List<int>();
                if (r["days"] is JsonArray dayArr)
                {
                    foreach (var d in dayArr)
                    {
                        int di;
                        if (d is JsonValue dv && dv.TryGetValue<int>(out var iv)) di = iv;
                        else if (d is JsonValue dv2 && dv2.TryGetValue<string>(out var ds) && int.TryParse(ds, out var parsed)) di = parsed;
                        else continue;
                        if (di is >= 1 and <= 7 && !days.Contains(di)) days.Add(di);
                    }
                }
                days.Sort();
                var rid = (r["id"] is JsonValue idv && idv.TryGetValue<string>(out var ids) ? ids.Trim() : "");
                if (rid.Length > 64) rid = rid[..64];
                if (rid.Length == 0) rid = "rule-" + Guid.NewGuid().ToString("N")[..8];
                while (seen.Contains(rid)) rid = rid + "-" + index.ToString(Inv);
                seen.Add(rid);
                var name = (r["name"] is JsonValue nv && nv.TryGetValue<string>(out var ns) ? ns.Trim() : "");
                if (name.Length > 60) name = name[..60];
                if (name.Length == 0) name = "未命名时段";
                var daysOut = new JsonArray(days.Select(d => (JsonNode?)d).ToArray());
                rulesOut.Add(new JsonObject
                {
                    ["id"] = rid, ["name"] = name, ["enabled"] = Bool(r["enabled"], true), ["days"] = daysOut,
                    ["start"] = $"{start.Value / 60:00}:{start.Value % 60:00}", ["end"] = $"{end.Value / 60:00}:{end.Value % 60:00}",
                });
                index++;
            }
        }
        return new JsonObject
        {
            ["enabled"] = enabled,
            ["pause_policy"] = policy,
            ["manual_override"] = new JsonObject { ["mode"] = mode, ["until"] = untilText, ["reason"] = reasonRaw.Length > 120 ? reasonRaw[..120] : reasonRaw },
            ["rules"] = rulesOut,
        };
    }

    private sealed record Window(DateTime Start, DateTime End, string Id, string Name);

    private static List<Window> Windows(JsonObject rulesObj, DateTime center, bool activeOnly)
    {
        var list = new List<Window>();
        if (rulesObj["rules"] is not JsonArray rules) return list;
        foreach (var node in rules.OfType<JsonObject>())
        {
            if (!Bool(node["enabled"], true)) continue;
            var start = ParseHhmm(node["start"]);
            var end = ParseHhmm(node["end"]);
            if (start is null || end is null) continue;
            var days = new HashSet<int>();
            if (node["days"] is JsonArray da) foreach (var d in da) { if (d is JsonValue dv && dv.TryGetValue<int>(out var di)) days.Add(di); }
            if (days.Count == 0) continue;
            var id = node["id"] is JsonValue iv && iv.TryGetValue<string>(out var ids) ? ids : "";
            var name = node["name"] is JsonValue nv && nv.TryGetValue<string>(out var ns) && ns.Length > 0 ? ns : "未命名时段";
            for (var off = -1; off <= 8; off++)
            {
                var day = center.Date.AddDays(off);
                var iso = day.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)day.DayOfWeek;
                if (!days.Contains(iso)) continue;
                DateTime s, e;
                if (start == end) { s = day; e = day.AddDays(1); }
                else if (start < end) { s = day.AddMinutes(start.Value); e = day.AddMinutes(end.Value); }
                else { s = day.AddMinutes(start.Value); e = day.AddDays(1).AddMinutes(end.Value); }
                if (!activeOnly || (s <= center && center < e)) list.Add(new Window(s, e, id, name));
                if (activeOnly && s <= center && center < e) break;
            }
        }
        return list;
    }

    private static DateTime? MergedEnd(List<Window> windows, DateTime now)
    {
        if (windows.Count == 0) return null;
        var spans = windows.Select(w => (w.Start, w.End)).OrderBy(x => x.Start).ToList();
        var merged = new List<(DateTime Start, DateTime End)>();
        foreach (var (s, e) in spans)
        {
            if (merged.Count > 0 && s <= merged[^1].End)
            {
                if (e > merged[^1].End) merged[^1] = (merged[^1].Start, e);
            }
            else merged.Add((s, e));
        }
        DateTime? cur = merged.FirstOrDefault(m => m.Start <= now && now < m.End).End;
        if (cur is null)
        {
            var ends = windows.Where(w => w.End > now).Select(w => w.End).ToList();
            cur = ends.Count > 0 ? ends.Min() : null;
        }
        var changed = true;
        while (changed && cur is not null)
        {
            changed = false;
            foreach (var (s, e) in spans)
            {
                if (s <= cur && cur < e) { cur = e; changed = true; }
            }
        }
        return cur;
    }

    private static string FormatUntil(DateTime? end, DateTime now)
    {
        if (end is null) return "";
        if (end.Value.Date == now.Date) return end.Value.ToString("HH:mm", Inv);
        if (end.Value.Date == now.Date.AddDays(1)) return "明日 " + end.Value.ToString("HH:mm", Inv);
        return end.Value.ToString("MM-dd HH:mm", Inv);
    }

    public static OrderPauseState Evaluate(JsonNode? raw, DateTime? now = null)
    {
        var current = now ?? DateTime.Now;
        var cfg = Normalize(raw);
        var mo = cfg["manual_override"]!.AsObject();
        var mode = mo["mode"]!.GetValue<string>();
        var untilDt = ParseUntil(mo["until"]?.GetValue<string>());
        var reason = mo["reason"]?.GetValue<string>() ?? "";
        if (mode == "force_pause")
        {
            if (string.IsNullOrEmpty(mo["until"]?.GetValue<string>()) || (untilDt is not null && current < untilDt))
            {
                var why = reason.Length > 0 ? reason : "手动暂停接单";
                return new OrderPauseState { Paused = true, Source = "manual", RuleName = why, UntilIso = FormatDt(untilDt), UntilText = untilDt is not null ? FormatUntil(untilDt, current) : "手动恢复", Reason = why };
            }
            mode = "none";
        }
        if (mode == "force_resume" && untilDt is not null && current < untilDt)
        {
            var names = Bool(cfg["enabled"], true)
                ? Windows(cfg, current, true).Select(w => w.Name).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList()
                : new List<string>();
            return new OrderPauseState { Paused = false, Source = "force_resume", RuleName = string.Join("、", names.Take(3)), UntilIso = FormatDt(untilDt), UntilText = FormatUntil(untilDt, current), Reason = reason.Length > 0 ? reason : "本时段临时恢复接单", ActiveRuleNames = names };
        }
        if (!Bool(cfg["enabled"], true)) return new OrderPauseState();
        var all = Windows(cfg, current, false);
        var active = all.Where(w => w.Start <= current && current < w.End).ToList();
        if (active.Count == 0) return new OrderPauseState();
        var end = MergedEnd(all, current);
        var namesOut = active.Select(w => w.Name).Distinct().ToList();
        var first = active[0];
        return new OrderPauseState
        {
            Paused = true, Source = "schedule", RuleId = first.Id, RuleName = first.Name,
            UntilIso = FormatDt(end), UntilText = end is not null ? FormatUntil(end, current) : "",
            Reason = $"暂停接单时段「{first.Name}」", ActiveRuleNames = namesOut,
        };
    }

    public static JsonObject NormalizeForSave(JsonNode? cfg, DateTime? now = null)
    {
        var current = now ?? DateTime.Now;
        var normalized = Normalize(cfg);
        var mo = normalized["manual_override"]!.AsObject();
        var mode = mo["mode"]!.GetValue<string>();
        if (mode is "force_pause" or "force_resume")
        {
            var untilRaw = mo["until"]?.GetValue<string>() ?? "";
            var untilDt = ParseUntil(untilRaw);
            if (untilDt is not null && current >= untilDt)
                mo = new JsonObject { ["mode"] = "none", ["until"] = "", ["reason"] = "" };
            else if (mode == "force_resume" && untilDt is null)
                mo = new JsonObject { ["mode"] = "none", ["until"] = "", ["reason"] = "" };
            normalized["manual_override"] = mo;
        }
        return normalized;
    }

    public static JsonObject SetManualPause(JsonNode? cfg, int? minutes = null, DateTime? until = null, string reason = "", DateTime? now = null)
    {
        var normalized = Normalize(cfg);
        var end = until ?? (minutes is > 0 ? (now ?? DateTime.Now).AddMinutes(minutes.Value) : (DateTime?)null);
        var why = reason.Length > 0 ? reason : "手动暂停接单";
        if (why.Length > 120) why = why[..120];
        normalized["manual_override"] = new JsonObject
        {
            ["mode"] = "force_pause", ["until"] = FormatDt(end),
            ["reason"] = why,
        };
        return normalized;
    }

    public static JsonObject SetManualResume(JsonNode? cfg, DateTime? now = null)
    {
        var current = now ?? DateTime.Now;
        var normalized = Normalize(cfg);
        var state = Evaluate(normalized, current);
        normalized["manual_override"] = state.Paused && state.Source == "schedule" && state.UntilIso.Length > 0
            ? new JsonObject { ["mode"] = "force_resume", ["until"] = state.UntilIso, ["reason"] = "本时段临时恢复接单" }
            : new JsonObject { ["mode"] = "none", ["until"] = "", ["reason"] = "" };
        return normalized;
    }

    public static string DescribeState(JsonNode? cfg, DateTime? now = null)
    {
        var state = Evaluate(cfg, now);
        if (!state.Paused)
        {
            if (state.Source == "force_resume") return $"正常接单（本时段临时恢复，{(state.UntilText.Length > 0 ? state.UntilText : "到期")} 后按规则）";
            return "正常接单";
        }
        return $"暂停接单（仅作转换）· 命中「{(state.RuleName.Length > 0 ? state.RuleName : "定时规则")}」· 预计 {(state.UntilText.Length > 0 ? state.UntilText : "手动恢复")} 恢复";
    }

    public static (DateTime? At, OrderPauseState? State, bool StatusChanged) NextTransition(JsonNode? cfg, DateTime? now = null, int horizonDays = 8)
    {
        var current = now ?? DateTime.Now;
        var normalized = Normalize(cfg);
        var start = new DateTime(current.Year, current.Month, current.Day, current.Hour, current.Minute, 0).AddMinutes(1);
        var cur = Evaluate(normalized, current);
        var total = Math.Max(1, horizonDays) * 24 * 60;
        for (var i = 0; i < total; i++)
        {
            var t = start.AddMinutes(i);
            var st = Evaluate(normalized, t);
            if (st.Paused != cur.Paused || st.UntilIso != cur.UntilIso)
                return (t, st, st.Paused != cur.Paused);
        }
        return (null, null, false);
    }
}
