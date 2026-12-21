using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hn.Backend.Data;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Fonts;

/// <summary>
/// 云端字体库（P4-D）：设备拉取目录、下载、上报缺失/已装、上传入库、公开清单与管理端 5 条。
/// 契约对齐 docs/云端字体库_设计与交互.md 与 app.py：客户端算 key，服务端不重写 key；
/// 上传校验失败统一 200+success=false；文件落盘名只用库内 id + 白名单扩展名，绝不用客户端文件名。
/// </summary>
public sealed class FontLibraryService
{
    public static readonly string[] AllowedExts = { ".ttf", ".otf", ".ttc", ".otc" };
    public const long MaxFileBytes = 32L * 1024 * 1024;
    public const long MaxTotalBytes = 1024L * 1024 * 1024;
    public const int MaxAliases = 8;
    public const int MaxWantsPerReport = 200;
    public const int MaxHoldsPerReport = 500;
    public const int DailyUploadLimit = 50;
    public const int DailyDownloadLimit = 200;
    private static readonly Regex KeyRe = new("^[a-z0-9_.\\-\\u4e00-\\u9fff]{1,64}$", RegexOptions.Compiled);
    private static readonly Regex IdRe = new("^[A-Za-z0-9_.\\-]{1,80}$", RegexOptions.Compiled);
    private static readonly Regex AliasRe = new("^[a-z0-9_.\\-\\u4e00-\\u9fff]{1,64}$", RegexOptions.Compiled);
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;

    public FontLibraryService(SqliteConnectionFactory factory, BackendOptions options) { _factory = factory; _options = options; }

    private static string Now() => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static string TodayStart() => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd 00:00:00", CultureInfo.InvariantCulture);
    private static ServiceResult Err(string message, int status = 200) => new(status, new JsonObject { ["success"] = false, ["message"] = message });
    private static ServiceResult Ok(JsonObject body) => new(200, body);

    private static string Col(SqliteDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);
    private static long LongCol(SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : r.GetInt64(i);

    private static JsonArray ParseStringArray(string? raw)
    {
        var array = new JsonArray();
        if (string.IsNullOrWhiteSpace(raw)) return array;
        try
        {
            if (JsonNode.Parse(raw) is JsonArray parsed)
                foreach (var item in parsed) if (item is JsonValue v && v.TryGetValue<string>(out var s)) array.Add(s);
        }
        catch (System.Text.Json.JsonException) { }
        return array;
    }

    private static string CleanText(string? value, int max = 128)
    {
        var text = (value ?? "").Trim();
        return text.Length <= max ? text : text[..max];
    }

    private static string RowEtag(IEnumerable<(string Id, string Sha, string Status, string License, string Aliases, long Size, long Glyphs, long Variable, string Ext)> rows)
    {
        var sb = new StringBuilder();
        foreach (var row in rows) sb.Append(row.Id).Append('|').Append(row.Sha).Append('|').Append(row.Status).Append('|').Append(row.License).Append('|').Append(row.Aliases).Append('|').Append(row.Size).Append('|').Append(row.Glyphs).Append('|').Append(row.Variable).Append('|').Append(row.Ext).Append('\n');
        return "\"" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant()[..32] + "\"";
    }

    public async Task<(int Status, JsonObject? Body)> CatalogAsync(string? ifNoneMatch, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var rows = new List<(string Id, string Sha, string Ext, string Family, string FullName, string Aliases, string Status, long Size, long Glyphs, long Variable, string License)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, sha256, ext, COALESCE(family,''), COALESCE(full_name,''), COALESCE(aliases,'[]'), status, size, COALESCE(glyphs,0), COALESCE(variable,0), COALESCE(license,'unknown') FROM fonts ORDER BY id";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                rows.Add((Col(r, 0), Col(r, 1), Col(r, 2), Col(r, 3), Col(r, 4), Col(r, 5), Col(r, 6), LongCol(r, 7), LongCol(r, 8), LongCol(r, 9), Col(r, 10)));
        }
        var etag = RowEtag(rows.Select(x => (x.Id, x.Sha, x.Status, x.License, x.Aliases, x.Size, x.Glyphs, x.Variable, x.Ext)));
        if (!string.IsNullOrWhiteSpace(ifNoneMatch) && ifNoneMatch.Trim() == etag) return (304, null);
        var fonts = new JsonArray();
        foreach (var row in rows)
            fonts.Add(new JsonObject
            {
                ["id"] = row.Id, ["family"] = row.Family, ["full_name"] = row.FullName, ["aliases"] = ParseStringArray(row.Aliases),
                ["size"] = row.Size, ["ext"] = row.Ext, ["status"] = row.Status, ["glyphs"] = row.Glyphs,
                ["variable"] = row.Variable != 0 ? 1 : 0, ["license"] = row.License.Length == 0 ? "unknown" : row.License, ["sha256"] = row.Sha,
            });
        var wants = new JsonArray();
        await using (var wcmd = conn.CreateCommand())
        {
            wcmd.CommandText = "SELECT key, raw, status, COALESCE(font_id,'') FROM font_wants WHERE status IN ('wanted','available') ORDER BY last_seen DESC LIMIT 2000";
            await using var r = await wcmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                wants.Add(new JsonObject { ["key"] = Col(r, 0), ["raw"] = Col(r, 1), ["status"] = Col(r, 2), ["font_id"] = Col(r, 3) });
        }
        async Task<long> Scalar(string sql)
        {
            await using var c = conn.CreateCommand(); c.CommandText = sql;
            return Convert.ToInt64(await c.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        var counts = new JsonObject
        {
            ["fonts"] = await Scalar("SELECT COUNT(*) FROM fonts").ConfigureAwait(false),
            ["wants_open"] = await Scalar("SELECT COUNT(*) FROM font_wants WHERE status='wanted'").ConfigureAwait(false),
            ["holds"] = await Scalar("SELECT COUNT(*) FROM font_holds").ConfigureAwait(false),
        };
        return (200, new JsonObject { ["success"] = true, ["etag"] = etag, ["generated_at"] = Now(), ["fonts"] = fonts, ["wants"] = wants, ["counts"] = counts });
    }

    public sealed record FontDownload(ServiceResult? Error, byte[]? Data, string DisplayName, string Sha256);

    public async Task<FontDownload> DownloadAsync(string fontId, string? clientId, CancellationToken ct = default)
    {
        if (!IdRe.IsMatch(fontId ?? "")) return new FontDownload(Err("字体不存在", 404), null, "", "");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        string sha, ext, family, fullName;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT sha256, ext, COALESCE(family,''), COALESCE(full_name,'') FROM fonts WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", fontId);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return new FontDownload(Err("字体不存在", 404), null, "", "");
            sha = Col(r, 0); ext = Col(r, 1).ToLowerInvariant(); family = Col(r, 2); fullName = Col(r, 3);
        }
        if (!AllowedExts.Contains(ext)) return new FontDownload(Err("字体不存在", 404), null, "", "");
        var path = Path.Combine(_options.FontDirectory, fontId + ext);
        if (!File.Exists(path)) return new FontDownload(Err("字体文件缺失", 404), null, "", "");
        var cid = (clientId ?? "").Trim();
        if (cid.Length > 0)
        {
            await using var quota = conn.CreateCommand();
            quota.CommandText = "SELECT COUNT(*) FROM font_downloads WHERE client_id=$c AND ok=1 AND at>=$t";
            quota.Parameters.AddWithValue("$c", cid); quota.Parameters.AddWithValue("$t", TodayStart());
            if (Convert.ToInt32(await quota.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) >= DailyDownloadLimit)
                return new FontDownload(Err("今日下载次数已用完"), null, "", "");
        }
        var data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        try
        {
            await using var tx = conn.BeginTransaction(deferred: false);
            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx; upd.CommandText = "UPDATE fonts SET download_count=COALESCE(download_count,0)+1 WHERE id=$id";
                upd.Parameters.AddWithValue("$id", fontId); await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx; ins.CommandText = "INSERT INTO font_downloads(font_id, client_id, at, ok) VALUES($f,$c,$t,1)";
                ins.Parameters.AddWithValue("$f", fontId); ins.Parameters.AddWithValue("$c", cid.Length > 0 ? cid : DBNull.Value); ins.Parameters.AddWithValue("$t", Now());
                await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException) { /* 记账失败不阻止下发 */ }
        string display = (fullName.Length > 0 ? fullName : family.Length > 0 ? family : fontId) ?? "";
        if (display.Length > 120) display = display.Substring(0, 120);
        return new FontDownload(null, data, display + ext, sha);
    }

    public async Task<ServiceResult> ReportWantsAsync(JsonObject data, string? clientId, CancellationToken ct = default)
    {
        var cid = (clientId ?? "").Trim();
        var items = data["items"] as JsonArray ?? new JsonArray();
        var truncated = Math.Max(0, items.Count - MaxWantsPerReport);
        var accepted = 0;
        var newly = new JsonArray();
        var statusMap = new JsonObject();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var aliasMap = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var am = conn.CreateCommand())
        {
            am.Transaction = tx; am.CommandText = "SELECT id, COALESCE(aliases,'[]') FROM fonts";
            await using var r = await am.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                foreach (var item in ParseStringArray(Col(r, 1))) if (item is JsonValue v && v.TryGetValue<string>(out var a)) aliasMap.TryAdd(a, Col(r, 0));
        }
        var now = Now();
        for (var i = 0; i < Math.Min(items.Count, MaxWantsPerReport); i++)
        {
            if (items[i] is not JsonObject item) continue;
            var key = (item["key"] is JsonValue kv && kv.TryGetValue<string>(out var ks) ? ks : "").Trim();
            if (!KeyRe.IsMatch(key)) continue;
            var raw = CleanText(item["raw"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : "", 200);
            aliasMap.TryGetValue(key, out var matched);
            accepted++;
            string existingStatus = ""; string existingFont = ""; var exists = false; var raws = new JsonArray();
            await using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx; sel.CommandText = "SELECT COALESCE(raws,'[]'), COALESCE(status,''), COALESCE(font_id,'') FROM font_wants WHERE key=$k";
                sel.Parameters.AddWithValue("$k", key);
                await using var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await r.ReadAsync(ct).ConfigureAwait(false)) { exists = true; raws = ParseStringArray(Col(r, 0)); existingStatus = Col(r, 1); existingFont = Col(r, 2); }
            }
            var isNewDevice = false;
            if (cid.Length > 0)
            {
                await using var dq = conn.CreateCommand();
                dq.Transaction = tx; dq.CommandText = "SELECT 1 FROM font_want_devices WHERE key=$k AND client_id=$c";
                dq.Parameters.AddWithValue("$k", key); dq.Parameters.AddWithValue("$c", cid);
                isNewDevice = await dq.ExecuteScalarAsync(ct).ConfigureAwait(false) is null;
            }
            string status;
            if (!exists)
            {
                status = matched is not null ? "available" : "wanted";
                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO font_wants(key, raw, raws, status, font_id, note, first_seen, last_seen, request_count, device_count) VALUES($k,$raw,$raws,$st,$fid,'',$now,$now,1,$dc)";
                ins.Parameters.AddWithValue("$k", key); ins.Parameters.AddWithValue("$raw", raw);
                ins.Parameters.AddWithValue("$raws", (raw.Length > 0 ? new JsonArray(raw) : new JsonArray()).ToJsonString());
                ins.Parameters.AddWithValue("$st", status); ins.Parameters.AddWithValue("$fid", matched is not null ? matched : DBNull.Value);
                ins.Parameters.AddWithValue("$now", now); ins.Parameters.AddWithValue("$dc", cid.Length > 0 ? 1 : 0);
                await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                newly.Add(key);
            }
            else
            {
                if (raw.Length > 0 && !raws.Any(x => x is JsonValue v && v.TryGetValue<string>(out var s) && s == raw) && raws.Count < 20) raws.Add(raw);
                status = matched is not null ? "available" : (existingStatus.Length > 0 ? existingStatus : "wanted");
                await using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE font_wants SET raws=$raws, status=$st, font_id=$fid, last_seen=$now, request_count=COALESCE(request_count,0)+1, device_count=COALESCE(device_count,0)+$inc WHERE key=$k";
                upd.Parameters.AddWithValue("$raws", raws.ToJsonString()); upd.Parameters.AddWithValue("$st", status);
                object fidValue = matched is not null ? matched : existingFont.Length > 0 ? existingFont : DBNull.Value;
                upd.Parameters.AddWithValue("$fid", fidValue);
                upd.Parameters.AddWithValue("$now", now); upd.Parameters.AddWithValue("$inc", isNewDevice ? 1 : 0); upd.Parameters.AddWithValue("$k", key);
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            if (cid.Length > 0)
            {
                await using var dv = conn.CreateCommand();
                dv.Transaction = tx;
                dv.CommandText = isNewDevice
                    ? "INSERT INTO font_want_devices(key, client_id, first_seen, last_seen, hits) VALUES($k,$c,$now,$now,1)"
                    : "UPDATE font_want_devices SET hits=COALESCE(hits,0)+1, last_seen=$now WHERE key=$k AND client_id=$c";
                dv.Parameters.AddWithValue("$k", key); dv.Parameters.AddWithValue("$c", cid); dv.Parameters.AddWithValue("$now", now);
                await dv.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            statusMap[key] = status;
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return Ok(new JsonObject { ["success"] = true, ["status"] = statusMap, ["newly"] = newly, ["accepted"] = accepted, ["truncated"] = truncated });
    }

    public async Task<ServiceResult> ReportHoldsAsync(JsonObject data, string? clientId, CancellationToken ct = default)
    {
        var cid = (clientId ?? "").Trim();
        if (cid.Length == 0) return Err("缺少设备标识");
        var ids = new List<string>();
        if (data["font_ids"] is JsonArray rawIds)
            foreach (var node in rawIds)
            {
                var fid = (node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Trim();
                if (IdRe.IsMatch(fid) && !ids.Contains(fid)) ids.Add(fid);
                if (ids.Count >= MaxHoldsPerReport) break;
            }
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var now = Now();
        await using var tx = conn.BeginTransaction(deferred: false);
        foreach (var fid in ids)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx; cmd.CommandText = "INSERT OR REPLACE INTO font_holds(font_id, client_id, declared_at) VALUES($f,$c,$t)";
            cmd.Parameters.AddWithValue("$f", fid); cmd.Parameters.AddWithValue("$c", cid); cmd.Parameters.AddWithValue("$t", now);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var satisfied = new JsonArray();
        if (ids.Count > 0)
        {
            var marks = string.Join(",", ids.Select((_, i) => "$f" + i));
            await using var q = conn.CreateCommand();
            q.Transaction = tx;
            q.CommandText = $"SELECT DISTINCT w.key FROM font_wants w JOIN font_holds h ON h.font_id=w.font_id WHERE h.client_id=$c AND w.status='wanted' AND h.font_id IN ({marks})";
            q.Parameters.AddWithValue("$c", cid);
            for (var i = 0; i < ids.Count; i++) q.Parameters.AddWithValue("$f" + i, ids[i]);
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) satisfied.Add(Col(r, 0));
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return Ok(new JsonObject { ["success"] = true, ["recorded"] = ids.Count, ["wants_satisfied"] = satisfied });
    }

    public static bool TryParseSfntNames(byte[] blob, out string family, out string fullName, out string psName)
    {
        family = ""; fullName = ""; psName = ""; string ps = "";
        try
        {
            if (blob.Length < 12) return false;
            var numTables = (blob[4] << 8) | blob[5];
            var nameOffset = -1; var nameLength = 0;
            for (var t = 0; t < numTables; t++)
            {
                var at = 12 + t * 16;
                if (at + 16 > blob.Length) break;
                if (blob[at] == 'n' && blob[at + 1] == 'a' && blob[at + 2] == 'm' && blob[at + 3] == 'e')
                {
                    nameOffset = (blob[at + 8] << 24) | (blob[at + 9] << 16) | (blob[at + 10] << 8) | blob[at + 11];
                    nameLength = (blob[at + 12] << 24) | (blob[at + 13] << 16) | (blob[at + 14] << 8) | blob[at + 15];
                    break;
                }
            }
            if (nameOffset < 0 || nameOffset + 6 > blob.Length) return false;
            var count = (blob[nameOffset + 2] << 8) | blob[nameOffset + 3];
            var strOffset = (blob[nameOffset + 4] << 8) | blob[nameOffset + 5];
            for (var i = 0; i < count; i++)
            {
                var rec = nameOffset + 6 + i * 12;
                if (rec + 12 > blob.Length) break;
                var platform = (blob[rec] << 8) | blob[rec + 1];
                var nameId = (blob[rec + 6] << 8) | blob[rec + 7];
                if (nameId is not (1 or 4 or 6)) continue;
                var len = (blob[rec + 8] << 8) | blob[rec + 9];
                var off = (blob[rec + 10] << 8) | blob[rec + 11];
                var start = nameOffset + strOffset + off;
                if (start < 0 || start + len > blob.Length || len == 0) continue;
                var value = platform is 3 or 0 ? Encoding.BigEndianUnicode.GetString(blob, start, len) : Encoding.Latin1.GetString(blob, start, len);
                if (value.Any(c => c < 0x20 && c != '\t')) continue;
                if (nameId == 1 && family.Length == 0) family = value;
                else if (nameId == 4 && fullName.Length == 0) fullName = value;
                else if (nameId == 6 && ps.Length == 0) ps = value;
            }
            psName = ps;
            return family.Length > 0 || fullName.Length > 0;
        }
        catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentException) { return false; }
    }

    private static (List<string>? Aliases, string Error) CleanAliases(JsonNode? node)
    {
        if (node is not JsonArray arr) return (null, "aliases 必须是数组");
        var list = new List<string>();
        foreach (var item in arr)
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var raw)) return (null, "aliases 每项必须是字符串");
            var name = raw.Trim().ToLowerInvariant();
            if (name.Length == 0) continue;
            if (!AliasRe.IsMatch(name)) return (null, "别名不合法：" + name[..Math.Min(40, name.Length)]);
            if (!list.Contains(name)) list.Add(name);
        }
        if (list.Count > MaxAliases) return (null, $"别名最多 {MaxAliases} 个");
        return (list, "");
    }

    public async Task<ServiceResult> UploadAsync(IFormCollection form, string? clientId, CancellationToken ct = default)
    {
        var file = form.Files.GetFile("file");
        if (file is null || string.IsNullOrWhiteSpace(file.FileName)) return Err("缺少字体文件");
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!AllowedExts.Contains(ext))
        {
            var hint = (form["ext"].ToString() ?? "").Trim().ToLowerInvariant();
            if (hint.Length > 0 && !hint.StartsWith('.')) hint = "." + hint;
            ext = AllowedExts.Contains(hint) ? hint : "";
        }
        if (!AllowedExts.Contains(ext)) return Err("不支持的字体格式（仅 .ttf/.otf/.ttc/.otc）");
        if (file.Length <= 0) return Err("字体文件为空");
        if (file.Length > MaxFileBytes) return Err("字体文件超过 32MB");
        byte[] blob;
        using (var ms = new MemoryStream()) { await using var s = file.OpenReadStream(); await s.CopyToAsync(ms, ct).ConfigureAwait(false); blob = ms.ToArray(); }
        var magic = blob.Length >= 4 && (blob[0] == 0 && blob[1] == 1 && blob[2] == 0 && blob[3] == 0 || (blob[0] == 'O' && blob[1] == 'T' && blob[2] == 'T' && blob[3] == 'O') || (blob[0] == 't' && blob[1] == 't' && blob[2] == 'c' && blob[3] == 'f'));
        if (!magic) return Err("不是有效的字体文件（magic 不匹配）");
        TryParseSfntNames(blob, out var parsedFamily, out var parsedFull, out var parsedPs);
        if (parsedFamily.Length == 0 && parsedFull.Length == 0) return Err("字体 name 表里解析不出族名");
        var aliasesRaw = form["aliases"].ToString() ?? "";
        var aliases = new List<string>();
        if (!string.IsNullOrWhiteSpace(aliasesRaw))
        {
            var aliasesNode = ParseJsonOrNull(aliasesRaw);
            if (aliasesNode is null) return Err("aliases 不是合法的 JSON 数组");
            var (clean, error) = CleanAliases(aliasesNode);
            if (error.Length > 0) return Err(error.Replace("别名不合法", "aliases 只能是小写字母/数字/._- 且不超过 64 位"));
            aliases = clean!;
        }
        var digest = Convert.ToHexString(SHA256.HashData(blob)).ToLowerInvariant();
        var claimed = (form["sha256"].ToString() ?? "").Trim().ToLowerInvariant();
        if (claimed.Length > 0 && claimed != digest) return Err("sha256 与文件内容不一致");
        var family = CleanText(form["family"].ToString()) is { Length: > 0 } fIn ? fIn : parsedFamily;
        var fullName = CleanText(form["full_name"].ToString()) is { Length: > 0 } nIn ? nIn : (parsedFull.Length > 0 ? parsedFull : family);
        var psName = CleanText(form["ps_name"].ToString()) is { Length: > 0 } pIn ? pIn : parsedPs;
        var status = (form["status"].ToString() ?? "ok").Trim().ToLowerInvariant();
        if (status is not ("ok" or "subset")) status = "ok";
        _ = int.TryParse((form["glyphs"].ToString() ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var glyphs);
        var variableRaw = (form["variable"].ToString() ?? "").Trim().ToLowerInvariant();
        var variable = variableRaw is "1" or "true" or "yes" or "on" ? 1 : 0;
        var license = CleanText(form["license"].ToString()) is { Length: > 0 } lic ? lic : "unknown";
        var source = (form["source"].ToString() ?? "manual").Trim().ToLowerInvariant();
        if (source is not ("manual" or "auto")) source = "manual";
        var cid = (clientId ?? "").Trim();
        var wantKeys = new List<string>();
        if (ParseJsonOrNull(form["want_keys"].ToString()) is JsonArray wk)
            foreach (var node in wk)
            {
                var key = (node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Trim();
                if (KeyRe.IsMatch(key) && !wantKeys.Contains(key)) wantKeys.Add(key);
                if (wantKeys.Count >= MaxWantsPerReport) break;
            }

        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        string fontId; var dedup = false; bool linkOk; string existingStatus = "ok";
        await using (var find = conn.CreateCommand())
        {
            find.Transaction = tx; find.CommandText = "SELECT id, COALESCE(status,'ok') FROM fonts WHERE sha256=$s";
            find.Parameters.AddWithValue("$s", digest);
            await using var r = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false)) { fontId = Col(r, 0); existingStatus = Col(r, 1); dedup = true; }
            else fontId = "";
        }
        if (dedup)
        {
            linkOk = existingStatus == "ok";
        }
        else
        {
            await using (var total = conn.CreateCommand())
            {
                total.Transaction = tx; total.CommandText = "SELECT COALESCE(SUM(size),0) FROM fonts";
                if (Convert.ToInt64(await total.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) + blob.Length > MaxTotalBytes)
                { await tx.RollbackAsync(ct).ConfigureAwait(false); return Err("字体库容量已满（1GB）"); }
            }
            if (cid.Length > 0)
            {
                await using var daily = conn.CreateCommand();
                daily.Transaction = tx; daily.CommandText = "SELECT COUNT(*) FROM fonts WHERE source_client_id=$c AND created_at>=$t";
                daily.Parameters.AddWithValue("$c", cid); daily.Parameters.AddWithValue("$t", TodayStart());
                if (Convert.ToInt32(await daily.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) >= DailyUploadLimit)
                { await tx.RollbackAsync(ct).ConfigureAwait(false); return Err("今日上传次数已用完"); }
            }
            fontId = "f_" + digest[..16];
            await using (var collide = conn.CreateCommand())
            {
                collide.Transaction = tx; collide.CommandText = "SELECT 1 FROM fonts WHERE id=$id";
                collide.Parameters.AddWithValue("$id", fontId);
                if (await collide.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null) fontId = "f_" + digest[..24];
            }
            Directory.CreateDirectory(_options.FontDirectory);
            var finalPath = Path.Combine(_options.FontDirectory, fontId + ext);
            var tempPath = finalPath + ".part";
            try
            {
                await File.WriteAllBytesAsync(tempPath, blob, ct).ConfigureAwait(false);
                File.Move(tempPath, finalPath, overwrite: true);
            }
            catch (IOException)
            {
                try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                return Err("字体文件写入失败");
            }
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO fonts(id, sha256, size, ext, family, full_name, ps_name, aliases, status, glyphs, variable, license, source_kind, source_client_id, created_at, download_count) VALUES($id,$sha,$size,$ext,$fam,$full,$ps,$al,$st,$glyphs,$var,$lic,$src,$c,$now,0)";
            ins.Parameters.AddWithValue("$id", fontId); ins.Parameters.AddWithValue("$sha", digest); ins.Parameters.AddWithValue("$size", blob.Length);
            ins.Parameters.AddWithValue("$ext", ext); ins.Parameters.AddWithValue("$fam", family); ins.Parameters.AddWithValue("$full", fullName);
            ins.Parameters.AddWithValue("$ps", psName); ins.Parameters.AddWithValue("$al", new JsonArray(aliases.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()).ToJsonString());
            ins.Parameters.AddWithValue("$st", status); ins.Parameters.AddWithValue("$glyphs", glyphs); ins.Parameters.AddWithValue("$var", variable);
            ins.Parameters.AddWithValue("$lic", license); ins.Parameters.AddWithValue("$src", source); ins.Parameters.AddWithValue("$c", cid.Length > 0 ? cid : DBNull.Value);
            ins.Parameters.AddWithValue("$now", Now());
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            linkOk = status == "ok";
        }
        var linked = new JsonArray();
        if (linkOk)
        {
            foreach (var key in wantKeys)
            {
                await using var upd = conn.CreateCommand();
                upd.Transaction = tx; upd.CommandText = "UPDATE font_wants SET status='available', font_id=$f WHERE key=$k";
                upd.Parameters.AddWithValue("$f", fontId); upd.Parameters.AddWithValue("$k", key);
                if (await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0) linked.Add(key);
            }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return Ok(new JsonObject { ["success"] = true, ["id"] = fontId, ["dedup"] = dedup, ["linked"] = linked, ["notified"] = 0 });
    }

    private static JsonNode? ParseJsonOrNull(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonNode.Parse(raw); } catch (System.Text.Json.JsonException) { return null; }
    }

    private async Task<JsonArray> QueryFontsAsync(SqliteConnection conn, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        var array = new JsonArray();
        await using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var obj = new JsonObject();
            for (var i = 0; i < r.FieldCount; i++)
            {
                var name = r.GetName(i);
                object? value = r.IsDBNull(i) ? null : r.GetValue(i);
                if (name is "aliases" or "raws") obj[name] = ParseStringArray(value?.ToString());
                else if (value is long l) obj[name] = l;
                else if (value is int n) obj[name] = n;
                else if (value is double d) obj[name] = d;
                else obj[name] = value?.ToString();
            }
            array.Add(obj);
        }
        return array;
    }

    public async Task<ServiceResult> GetPublicAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var fonts = await QueryFontsAsync(conn, "SELECT id, family, full_name, ps_name, aliases, status, glyphs, variable, license, size, ext, download_count, created_at FROM fonts ORDER BY family COLLATE NOCASE, id", ct).ConfigureAwait(false);
        long downloads = 0, totalBytes = 0;
        foreach (var node in fonts) { downloads += (long?)node!["download_count"] ?? 0; totalBytes += (long?)node["size"] ?? 0; }
        return Ok(new JsonObject { ["success"] = true, ["generated_at"] = Now(), ["counts"] = new JsonObject { ["fonts"] = fonts.Count, ["downloads"] = downloads, ["total_bytes"] = totalBytes }, ["fonts"] = fonts });
    }

    public async Task<ServiceResult> AdminListAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var fonts = await QueryFontsAsync(conn, "SELECT id, sha256, size, ext, family, full_name, ps_name, aliases, status, glyphs, variable, license, source_kind, source_client_id, created_at, download_count FROM fonts ORDER BY created_at DESC, id", ct).ConfigureAwait(false);
        var wants = await QueryFontsAsync(conn, "SELECT key, raw, raws, status, font_id, note, first_seen, last_seen, request_count, device_count FROM font_wants ORDER BY (status='wanted') DESC, last_seen DESC, key LIMIT 5000", ct).ConfigureAwait(false);
        async Task<long> Scalar(string sql) { await using var c = conn.CreateCommand(); c.CommandText = sql; return Convert.ToInt64(await c.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture); }
        var counts = new JsonObject
        {
            ["fonts"] = fonts.Count, ["wants_open"] = await Scalar("SELECT COUNT(*) FROM font_wants WHERE status='wanted'").ConfigureAwait(false),
            ["wants_total"] = wants.Count, ["holds"] = await Scalar("SELECT COUNT(*) FROM font_holds").ConfigureAwait(false),
            ["downloads"] = await Scalar("SELECT COALESCE(SUM(download_count),0) FROM fonts").ConfigureAwait(false),
            ["total_bytes"] = await Scalar("SELECT COALESCE(SUM(size),0) FROM fonts").ConfigureAwait(false),
        };
        return Ok(new JsonObject { ["success"] = true, ["generated_at"] = Now(), ["counts"] = counts, ["fonts"] = fonts, ["wants"] = wants });
    }

    public async Task<ServiceResult> AdminUpdateAsync(JsonObject data, CancellationToken ct = default)
    {
        var fid = (data["id"]?.ToString() ?? "").Trim();
        if (!IdRe.IsMatch(fid)) return Err("字体 id 不合法");
        var sets = new List<string>();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        if (data.ContainsKey("status"))
        {
            var st = (data["status"]?.ToString() ?? "").Trim().ToLowerInvariant();
            if (st is not ("ok" or "subset" or "mismatch")) return Err("status 只能是 ok / subset / mismatch");
            sets.Add("status=$status"); cmd.Parameters.AddWithValue("$status", st);
        }
        if (data.ContainsKey("license"))
        {
            var lic = (data["license"]?.ToString() ?? "").Trim().ToLowerInvariant();
            if (lic is not ("unknown" or "ofl" or "free" or "commercial")) return Err("license 只能是 unknown / ofl / free / commercial");
            sets.Add("license=$license"); cmd.Parameters.AddWithValue("$license", lic);
        }
        if (data.ContainsKey("aliases"))
        {
            var (aliases, error) = CleanAliases(data["aliases"]);
            if (error.Length > 0) return Err(error);
            sets.Add("aliases=$aliases"); cmd.Parameters.AddWithValue("$aliases", new JsonArray(aliases!.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()).ToJsonString());
        }
        if (sets.Count == 0) return Err("没有要修改的字段");
        cmd.CommandText = $"UPDATE fonts SET {string.Join(", ", sets)} WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", fid);
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0) return Err("字体不存在");
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT id, family, full_name, status, license, aliases FROM fonts WHERE id=$id";
        q.Parameters.AddWithValue("$id", fid);
        var font = new JsonObject();
        await using (var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                font["id"] = Col(r, 0); font["family"] = Col(r, 1); font["full_name"] = Col(r, 2); font["status"] = Col(r, 3);
                font["license"] = Col(r, 4); font["aliases"] = ParseStringArray(Col(r, 5));
            }
        }
        return Ok(new JsonObject { ["success"] = true, ["font"] = font });
    }

    public async Task<ServiceResult> AdminDeleteAsync(JsonObject data, CancellationToken ct = default)
    {
        var fid = (data["id"]?.ToString() ?? "").Trim();
        if (!IdRe.IsMatch(fid)) return Err("字体 id 不合法");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        string ext;
        await using (var find = conn.CreateCommand())
        {
            find.CommandText = "SELECT ext FROM fonts WHERE id=$id"; find.Parameters.AddWithValue("$id", fid);
            var raw = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (raw is null) return Err("字体不存在");
            ext = raw.ToString() ?? "";
        }
        await using var tx = conn.BeginTransaction(deferred: false);
        int reopened;
        await using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx; upd.CommandText = "UPDATE font_wants SET status='wanted', font_id=NULL WHERE font_id=$id";
            upd.Parameters.AddWithValue("$id", fid); reopened = await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        foreach (var sql in new[] { "DELETE FROM font_holds WHERE font_id=$id", "DELETE FROM fonts WHERE id=$id" })
        {
            await using var del = conn.CreateCommand(); del.Transaction = tx; del.CommandText = sql; del.Parameters.AddWithValue("$id", fid);
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        if (AllowedExts.Contains(ext.ToLowerInvariant())) { try { File.Delete(Path.Combine(_options.FontDirectory, fid + ext)); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        return Ok(new JsonObject { ["success"] = true, ["deleted"] = true, ["wants_reopened"] = reopened });
    }

    public async Task<ServiceResult> AdminBindAsync(JsonObject data, CancellationToken ct = default)
    {
        var key = (data["key"]?.ToString() ?? "").Trim().ToLowerInvariant();
        var fid = (data["font_id"]?.ToString() ?? "").Trim();
        if (!KeyRe.IsMatch(key)) return Err("需求 key 不合法");
        if (!IdRe.IsMatch(fid)) return Err("字体 id 不合法");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        string aliasesRaw;
        await using (var find = conn.CreateCommand())
        {
            find.CommandText = "SELECT COALESCE(aliases,'[]') FROM fonts WHERE id=$id"; find.Parameters.AddWithValue("$id", fid);
            var raw = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (raw is null) return Err("字体不存在");
            aliasesRaw = raw.ToString() ?? "[]";
        }
        var aliases = ParseStringArray(aliasesRaw).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).Distinct().ToList();
        if (!aliases.Contains(key))
        {
            if (aliases.Count >= MaxAliases) return Err($"该字体别名已满（{MaxAliases} 个）");
            aliases.Add(key);
            await using var upd = conn.CreateCommand();
            upd.CommandText = "UPDATE fonts SET aliases=$a WHERE id=$id";
            upd.Parameters.AddWithValue("$a", new JsonArray(aliases.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()).ToJsonString());
            upd.Parameters.AddWithValue("$id", fid);
            await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        int wants;
        await using (var wu = conn.CreateCommand())
        {
            wu.CommandText = "UPDATE font_wants SET status='available', font_id=$fid, note='manual-bind' WHERE key=$k";
            wu.Parameters.AddWithValue("$fid", fid); wu.Parameters.AddWithValue("$k", key);
            wants = await wu.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return Ok(new JsonObject { ["success"] = true, ["key"] = key, ["font_id"] = fid, ["aliases"] = new JsonArray(aliases.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()), ["wants_updated"] = wants });
    }

    public async Task<ServiceResult> AdminStatsAsync(int days, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 365);
        var nowBeijing = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var start = nowBeijing.Date.AddDays(-(days - 1));
        var sinceDay = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var rawDays = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT substr(at,1,10) d, COUNT(*) c FROM font_downloads WHERE ok=1 AND at>=$s GROUP BY d";
            cmd.Parameters.AddWithValue("$s", sinceDay);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) rawDays[Col(r, 0)] = LongCol(r, 1);
        }
        var byDay = new JsonArray(); long total = 0;
        for (var i = 0; i < days; i++)
        {
            var day = start.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var count = rawDays.GetValueOrDefault(day);
            total += count;
            byDay.Add(new JsonObject { ["date"] = day, ["count"] = count });
        }
        var byFont = await QueryFontsAsync(conn, "SELECT f.id, f.family, COUNT(*) AS count FROM font_downloads d JOIN fonts f ON f.id=d.font_id WHERE d.ok=1 AND d.at>=$s GROUP BY f.id ORDER BY count DESC, f.family LIMIT 20", ct, ("$s", sinceDay)).ConfigureAwait(false);
        var byDevice = await QueryFontsAsync(conn, "SELECT client_id, COUNT(*) AS count FROM font_downloads WHERE ok=1 AND at>=$s GROUP BY client_id ORDER BY count DESC LIMIT 20", ct, ("$s", sinceDay)).ConfigureAwait(false);
        var wantsByStatus = new JsonObject();
        // top wants
        var topWants = await QueryFontsAsync(conn, "SELECT key, raw, status, request_count, device_count, last_seen FROM font_wants ORDER BY request_count DESC, device_count DESC LIMIT 20", ct).ConfigureAwait(false);
        var statusAgg = new Dictionary<string, long>(StringComparer.Ordinal); var licenseAgg = new Dictionary<string, long>(StringComparer.Ordinal); long fonts = 0, totalBytes = 0, downloads = 0;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COALESCE(status,''), COALESCE(license,''), COUNT(*) n, COALESCE(SUM(size),0) sz, COALESCE(SUM(download_count),0) dl FROM fonts GROUP BY COALESCE(status,''), COALESCE(license,'')";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var st = Col(r, 0); var lic = Col(r, 1); var n = LongCol(r, 2);
                fonts += n; totalBytes += LongCol(r, 3); downloads += LongCol(r, 4);
                statusAgg[st] = statusAgg.GetValueOrDefault(st) + n;
                licenseAgg[lic] = licenseAgg.GetValueOrDefault(lic) + n;
            }
        }
        var libraryByStatus = new JsonObject(); var libraryByLicense = new JsonObject();
        foreach (var kv in statusAgg) libraryByStatus[kv.Key] = kv.Value;
        foreach (var kv in licenseAgg) libraryByLicense[kv.Key] = kv.Value;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT status, COUNT(*) c FROM font_wants GROUP BY status";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) wantsByStatus[Col(r, 0)] = LongCol(r, 1);
        }
        return Ok(new JsonObject
        {
            ["success"] = true, ["generated_at"] = Now(), ["days"] = days, ["since"] = sinceDay,
            ["downloads"] = new JsonObject { ["total"] = total, ["by_day"] = byDay, ["by_font"] = byFont, ["by_device"] = byDevice },
            ["wants"] = new JsonObject { ["by_status"] = wantsByStatus, ["top"] = topWants },
            ["library"] = new JsonObject { ["fonts"] = fonts, ["total_bytes"] = totalBytes, ["downloads"] = downloads, ["by_status"] = libraryByStatus, ["by_license"] = libraryByLicense },
        });
    }
}
