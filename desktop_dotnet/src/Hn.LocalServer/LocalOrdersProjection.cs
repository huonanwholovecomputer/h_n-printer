using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Hn.LocalServer;

/// <summary>
/// `/api/local/orders` 投影（对齐 stats_server._handle_local_orders 的只读 SQLite offline_orders 查询）：
///   · 不建库/不写库（文件不存在或无 offline_orders 表 → 空 orders + success）；
///   · 有效页数/张数走 SettlementMath.FileSheets（单一真相 PageRange.Count + ChargeUnits，硬规矩 7）；
///   · status 由 synced + status 列决定：仅 synced=真且 status='synced' 为 sent；rejected → unsynced_rejected；其余 unsynced；
///     未同步/拒收/待同步的订单不计收益（页面只认 status=sent），并带 unsynced/sync_status 供页面标记；
///   · 订单级 total_page_count/total_sheet_count 逐文件乘 copies 汇总；覆盖率按 coverage_pages 页数加权；未知 JSON 坏文件回退空 files；
///   · 兼容旧库缺列（owner_name/is_admin_print/status/synced 等）；筛选 owner/start_date/end_date 同 Python SQL 口径。
/// </summary>
public static class LocalOrdersProjection
{
    public static (JsonObject Payload, bool Ok, string? Error) Project(string dbPath, string? owner = "", string? startDate = "", string? endDate = "")
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            {
                return (new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["orders"] = new JsonArray() } }, true, null);
            }

            var builder = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Shared };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA table_info(offline_orders)";
                using var reader = pragma.ExecuteReader();
                while (reader.Read()) columns.Add(reader.GetString(1));
            }
            if (columns.Count == 0) return (new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["orders"] = new JsonArray() } }, true, null);
            var hasStatus = columns.Contains("status");
            var hasOwner = columns.Contains("owner_name");
            var hasAdmin = columns.Contains("is_admin_print");
            var hasSynced = columns.Contains("synced");
            var selectStatus = hasStatus ? ", COALESCE(status, 'pending') AS status" : "";
            var selectSynced = hasSynced ? ", synced" : ", 1 AS synced";

            var filters = new List<string>();
            using var command = connection.CreateCommand();
            if (!string.IsNullOrWhiteSpace(owner) && hasOwner)
            {
                filters.Add("owner_name = $owner");
                command.Parameters.AddWithValue("$owner", owner.Trim());
            }
            if (!string.IsNullOrWhiteSpace(startDate) && columns.Contains("created_at"))
            {
                filters.Add("created_at >= $start");
                command.Parameters.AddWithValue("$start", startDate!.Trim() + " 00:00:00");
            }
            if (!string.IsNullOrWhiteSpace(endDate) && columns.Contains("created_at"))
            {
                filters.Add("created_at <= $end");
                command.Parameters.AddWithValue("$end", endDate!.Trim() + " 23:59:59");
            }
            var adminCol = hasAdmin ? "is_admin_print" : "0 AS is_admin_print";
            var ownerCol = hasOwner ? "owner_name" : "'' AS owner_name";
            command.CommandText = "SELECT id, order_number, files_json, total_price, created_at, " + ownerCol + ", " + adminCol + selectSynced + selectStatus
                + " FROM offline_orders" + (filters.Count > 0 ? " WHERE " + string.Join(" AND ", filters) : "") + " ORDER BY created_at DESC, id DESC";
            var orders = new JsonArray();
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                var dbid = rows.GetInt64(0);
                var orderNumber = rows.IsDBNull(1) ? "" : rows.GetString(1);
                var filesJson = rows.IsDBNull(2) ? "" : rows.GetString(2);
                var createdAt = rows.IsDBNull(4) ? "" : rows.GetString(4);
                var ownerName = rows.IsDBNull(5) ? "" : rows.GetString(5);
                var isAdminPrint = !rows.IsDBNull(6) && rows.GetInt64(6) != 0;
                var synced = !rows.IsDBNull(7) && rows.GetInt64(7) != 0;
                var syncStatus = hasStatus && !rows.IsDBNull(8) ? rows.GetString(8) : (hasSynced ? (synced ? "synced" : "pending") : "synced");
                var rowStatus = synced && syncStatus == "synced" ? "sent" : syncStatus == "rejected" ? "unsynced_rejected" : "unsynced";

                var files = new JsonArray();
                var totalPages = 0;
                var totalSheets = 0;
                var colorPages = 0;
                var colorSheets = 0;
                var bwPages = 0;
                var bwSheets = 0;
                var coverPages = 0;
                var coverWeighted = 0.0;
                var coverEquiv = 0.0;
                var coverEst = 0;
                try
                {
                    if (!string.IsNullOrWhiteSpace(filesJson) && JsonNode.Parse(filesJson) is JsonArray parsed)
                    {
                        for (var i = 0; i < parsed.Count; i++)
                        {
                            if (parsed[i] is not JsonObject f) continue;
                            var seq = f["seq"] ?? f["id"];
                            if (seq is null || (seq is JsonValue seqValue && seqValue.TryGetValue<string>(out var seqText) && seqText.Length == 0))
                            {
                                seq = "f" + files.Count;
                            }
                            var copies = IntOf(f["copies"], 1);
                            if (copies <= 0) copies = 1;
                            var pageCount = Math.Max(0, IntOf(f["page_count"], 0));
                            var cost = DoubleOf(f["cost"], 0);
                            var isFree = BoolOf(f["is_free"], false);
                            var duplexRaw = StringOf(f["duplex"], "on").Trim();
                            var duplex = duplexRaw.Length == 0 ? "on" : duplexRaw;
                            var pageRange = StringOf(f["page_range"], "");
                            var simplexPages = StringOf(f["simplex_pages"], "");
                            var colorMode = StringOf(f["color_mode"], "grayscale").Trim().ToLowerInvariant();
                            if (colorMode is not ("grayscale" or "bw" or "color")) colorMode = "grayscale";
                            var collate = BoolOf(f["collate"], true);
                            var pagesPerSheet = SettlementMath.NormalizePagesPerSheet(IntOf(f["pages_per_sheet"], 1));
                            var (eff, perSheets) = SettlementMath.FileSheets(pageCount, duplex, pageRange, simplexPages, pagesPerSheet);
                            var fileCoveragePages = IntOf(f["coverage_pages"], 0);
                            var fileCoverageAvg = DoubleOf(f["coverage_avg"], 0);
                            var fileCoverageEquiv = DoubleOf(f["coverage_equiv"], 0);
                            var fileCoverageEst = IntOf(f["coverage_estimated_pages"], 0);
                            var fileObject = new JsonObject
                            {
                                ["id"] = seq.DeepClone(),
                                ["file_name"] = StringOf(f["file_name"], ""),
                                ["copies"] = copies,
                                ["page_count"] = pageCount,
                                ["duplex"] = duplex,
                                ["page_range"] = pageRange,
                                ["simplex_pages"] = simplexPages,
                                ["color_mode"] = colorMode,
                                ["collate"] = collate,
                                ["pages_per_sheet"] = pagesPerSheet,
                                ["total_price"] = Math.Round(cost, 2, MidpointRounding.AwayFromZero),
                                ["status"] = rowStatus,
                                ["is_free"] = isFree,
                                ["effective_pages"] = eff,
                                ["sheets"] = perSheets,
                                ["total_pages"] = eff * copies,
                                ["total_sheets"] = perSheets * copies,
                                ["coverage_avg"] = Math.Round(fileCoverageAvg, 2),
                                ["coverage_equiv"] = Math.Round(fileCoverageEquiv, 2),
                                ["coverage_pages"] = fileCoveragePages,
                                ["coverage_estimated_pages"] = fileCoverageEst,
                            };
                            // v7.54 页面目前不消费 ppt_options，但离线库载荷如有该字段则原样透传（旧库无此键保持缺省）。
                            if (f["ppt_options"] is JsonObject pptOptions)
                            {
                                fileObject["ppt_options"] = pptOptions.DeepClone();
                            }
                            files.Add(fileObject);
                            totalPages += eff * copies;
                            totalSheets += perSheets * copies;
                            if (colorMode == "color")
                            {
                                colorPages += eff * copies;
                                colorSheets += perSheets * copies;
                            }
                            else
                            {
                                bwPages += eff * copies;
                                bwSheets += perSheets * copies;
                            }
                            if (fileCoveragePages > 0)
                            {
                                coverPages += fileCoveragePages;
                                coverWeighted += fileCoveragePages * fileCoverageAvg;
                                coverEquiv += fileCoverageEquiv;
                                coverEst += fileCoverageEst;
                            }
                        }
                    }
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or ArgumentException)
                {
                    files = new JsonArray();
                    totalPages = 0;
                    totalSheets = 0;
                    colorPages = 0;
                    colorSheets = 0;
                    bwPages = 0;
                    bwSheets = 0;
                    coverPages = 0;
                    coverWeighted = 0;
                    coverEquiv = 0;
                    coverEst = 0;
                }

                orders.Add(new JsonObject
                {
                    ["order_id"] = dbid,
                    ["order_number"] = orderNumber,
                    ["created_at"] = createdAt,
                    ["total_page_count"] = totalPages,
                    ["total_sheet_count"] = totalSheets,
                    ["color_pages"] = colorPages,
                    ["color_sheets"] = colorSheets,
                    ["bw_pages"] = bwPages,
                    ["bw_sheets"] = bwSheets,
                    ["has_color"] = colorPages > 0,
                    ["files_count"] = files.Count,
                    ["coverage_avg"] = coverPages > 0 ? Math.Round(coverWeighted / coverPages, 2) : 0.0,
                    ["coverage_equiv"] = Math.Round(coverEquiv, 2),
                    ["coverage_pages"] = coverPages,
                    ["coverage_estimated_pages"] = coverEst,
                    ["coverage_source"] = coverPages > 0 ? "gdi" : "",
                    ["owner_name"] = ownerName,
                    ["is_admin_print"] = isAdminPrint,
                    ["source"] = "local",
                    ["openid"] = "local",
                    ["nickname"] = ownerName,
                    ["auto_print"] = false,
                    ["schedule_mode"] = null,
                    ["delivery_enabled"] = false,
                    ["urgency"] = "低",
                    ["cover_page"] = false,
                    ["status"] = rowStatus,
                    ["unsynced"] = rowStatus != "sent",
                    ["sync_status"] = syncStatus,
                    ["files"] = files,
                });
            }

            return (new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["orders"] = orders } }, true, null);
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return (new JsonObject { ["success"] = false, ["message"] = "读取失败: " + exception.GetType().Name }, false, exception.GetType().Name);
        }
    }

    private static int IntOf(JsonNode? node, int fallback)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
            if (value.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)d;
            if (value.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
            if (value.TryGetValue<bool>(out var b)) return b ? 1 : 0;
        }
        return fallback;
    }

    private static double DoubleOf(JsonNode? node, double fallback)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
            if (value.TryGetValue<decimal>(out var m)) return (double)m;
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)) return parsed;
        }
        return fallback;
    }

    private static bool BoolOf(JsonNode? node, bool fallback)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var b)) return b;
            if (value.TryGetValue<int>(out var i)) return i != 0;
            if (value.TryGetValue<string>(out var s)) return s is "1" or "true" or "True";
        }
        return fallback;
    }

    private static string StringOf(JsonNode? node, string fallback)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var s)) return s;
            return value.ToJsonString().Trim('"');
        }
        return fallback;
    }
}
