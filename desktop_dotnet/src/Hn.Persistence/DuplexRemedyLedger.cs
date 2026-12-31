using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Hn.Core.Duplex;
using Hn.Core.Printing;

namespace Hn.Persistence;

/// <summary>
/// 手动双面「半成品补救」台账（纯逻辑，移植自 <c>local_print_tool/duplex_remedy.py</c>）。
///
/// 设计口径：
///   · 清单 <c>duplex_pending.json</c> 放在调用方给定的 config 同目录（或显式 manifest 路径），
///     不读 %APPDATA%；缺失 / 坏 JSON / 结构不对一律返回空台账 + Healthy=false，绝不抛启动异常。
///   · 未知字段在记录 / file_plans / items / 顶层四层都用 [JsonExtensionData] 保留，旧 JSON 读入再写回不丢键。
///   · 原子写：同目录临时文件 + File.Move(overwrite)；失败清理临时文件并返回 false。
///   · 半成品 ≠ 失败：跳过 / 超时 / 第 2 趟失败只写 state=pending，attempts 自增；
///     只有操作员作废或补打成功才转终态。
///   · 页序唯一真相是 <see cref="ManualDuplexPlanner.PlanPasses"/>；本类只还原 FilePlan 再调用它。
/// </summary>
public sealed class DuplexRemedyLedger
{
    public const int Version = 1;
    public const string ManifestName = "duplex_pending.json";
    public const string PdfDirectoryName = "duplex_pending_pdf";

    /// <summary>已完成 / 已作废记录的保留天数（pending 永远不清理）。</summary>
    public const int KeepDoneDays = 30;

    public const string StatePending = "pending";
    public const string StateResolved = "resolved";
    public const string StateAbandoned = "abandoned";

    public const string StagePass1Done = "pass1_done";
    public const string StagePass2Partial = "pass2_partial";

    public const string RotatePerFile = "per_file";
    public const string RotateFixed = "fixed";

    public const string FirstOdd = "odd";
    public const string FirstEven = "even";

    public const string ScaleFit = "fit";
    public const string ScaleActual = "actual";
    public const string ScalePercent = "percent";
    public const int ScalePercentDefault = 100;
    public const int ScalePercentMin = 10;
    public const int ScalePercentMax = 400;

    public const int MaxItems = 200;
    public const int MaxFilePlans = 400;

    private static readonly HashSet<string> KnownRecordKeys = new(StringComparer.Ordinal)
    {
        "version", "id", "created_at", "updated_at", "state", "stage", "reason",
        "printer", "paper", "dpi", "scale_mode", "scale_percent", "rotate_mode",
        "rotate", "first", "reverse_second", "second_rotate_180", "landscape_fill",
        "tray_foreign", "sheet_count", "total_sides", "file_plans", "items",
        "pdf", "attempts", "last_error",
    };

    private static readonly HashSet<string> KnownFilePlanKeys = new(StringComparer.Ordinal)
    {
        "label", "pages", "duplex", "second_rotate",
    };

    private static readonly HashSet<string> KnownItemKeys = new(StringComparer.Ordinal)
    {
        "idx", "tab_key", "task_id", "order_id", "order_number", "display_name",
        "file_path", "copies", "duplex", "page_range", "page_count", "owner_name",
        "is_admin_print",
    };

    private static readonly HashSet<string> KnownTopLevelKeys = new(StringComparer.Ordinal)
    {
        "version", "saved_at", "records",
    };

    private readonly object _gate = new();
    private readonly Func<DateTime> _clock;

    /// <summary>显式 manifest 文件路径（不是目录）。</summary>
    public string ManifestPath { get; }

    /// <summary>半成品 PDF 目录（manifest 同目录下的 duplex_pending_pdf；只算路径，不创建）。</summary>
    public string PdfDirectory { get; }

    /// <summary>显式 manifest 路径（例如 <c>.../HN打印工具/duplex_pending.json</c>）。</summary>
    public DuplexRemedyLedger(string manifestPath, Func<DateTime>? clock = null)
    {
        var full = Path.GetFullPath(string.IsNullOrWhiteSpace(manifestPath) ? ManifestName : manifestPath);
        ManifestPath = full;
        var folder = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(folder))
        {
            folder = Directory.GetCurrentDirectory();
        }

        PdfDirectory = Path.Combine(folder, PdfDirectoryName);
        _clock = clock ?? (() => DateTime.Now);
    }

    public static DuplexRemedyLedger ForManifest(string manifestPath, Func<DateTime>? clock = null)
        => new(manifestPath, clock);

    /// <summary>config 文件路径（如 print_config.json）→ 同目录的 duplex_pending.json。</summary>
    public static DuplexRemedyLedger ForConfig(string configPath, Func<DateTime>? clock = null)
        => new(ManifestPathForConfig(configPath), clock);

    public static DuplexRemedyLedger ForConfigDirectory(string configDirectory, Func<DateTime>? clock = null)
    {
        var full = Path.GetFullPath(string.IsNullOrWhiteSpace(configDirectory) ? "." : configDirectory);
        return new DuplexRemedyLedger(Path.Combine(full, ManifestName), clock);
    }

    /// <summary>配置路径（文件）→ 与 print_config.json 平级的 duplex_pending.json 路径。</summary>
    public static string ManifestPathForConfig(string configPath)
    {
        var full = Path.GetFullPath(string.IsNullOrWhiteSpace(configPath) ? "print_config.json" : configPath);
        var folder = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(folder))
        {
            folder = Directory.GetCurrentDirectory();
        }

        return Path.Combine(folder, ManifestName);
    }

    /// <summary>纯函数：config 目录下的半成品 PDF 目录（不创建目录、不碰 %APPDATA%）。</summary>
    public static string PendingPdfDirectory(string configDir)
    {
        var full = Path.GetFullPath(string.IsNullOrWhiteSpace(configDir) ? "." : configDir);
        return Path.Combine(full, PdfDirectoryName);
    }

    public static string FormatTimestamp(DateTime value)
        => value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    // ─────────────────────── 读写（原子 + 失败自愈） ───────────────────────

    /// <summary>读取并归一全部记录；失败返回空台账 + Healthy=false，绝不抛。</summary>
    public DuplexRemedyReadResult ReadManifest(DateTime? now = null)
    {
        lock (_gate)
        {
            var nowDt = now ?? _clock();
            try
            {
                return ReadManifestCore(nowDt);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return EmptyReadResult(false);
            }
        }
    }

    /// <summary>读清单；includeDone=false（默认）只返回 pending。</summary>
    public IReadOnlyList<DuplexRemedyRecord> Load(bool includeDone = false, DateTime? now = null)
    {
        var read = ReadManifest(now);
        if (includeDone)
        {
            return read.Records;
        }

        return read.Records.Where(r => r.State == StatePending).ToList();
    }

    public IReadOnlyList<DuplexRemedyRecord> LoadAll(DateTime? now = null) => Load(true, now);

    /// <summary>按 created_at 倒序的待补救记录（最新的在最上面，与 Python pending() 同序）。</summary>
    public IReadOnlyList<DuplexRemedyRecord> Pending(DateTime? now = null)
    {
        return Load(false, now)
            .OrderByDescending(r => r.CreatedAt, StringComparer.Ordinal)
            .ToList();
    }

    public int PendingCount(DateTime? now = null) => Load(false, now).Count;

    public HashSet<string> PendingIds(DateTime? now = null)
        => Pending(now).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary>按 id 查一条；includeDone=true（默认）含已完成/已作废。</summary>
    public DuplexRemedyRecord? Get(string id, bool includeDone = true, DateTime? now = null)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        foreach (var rec in Load(includeDone, now))
        {
            if (string.Equals(rec.Id, id, StringComparison.Ordinal))
            {
                return rec;
            }
        }

        return null;
    }

    /// <summary>
    /// 原子写清单。返回 false = 写失败（临时文件已清理）。topLevelExtra 为 null 时尽量保留磁盘上现有顶层未知字段。
    /// </summary>
    public bool Save(
        IReadOnlyList<DuplexRemedyRecord> records,
        DateTime? now = null,
        IReadOnlyDictionary<string, JsonElement>? topLevelExtra = null)
    {
        lock (_gate)
        {
            var nowDt = now ?? _clock();
            var extras = topLevelExtra;
            if (extras is null)
            {
                extras = ReadManifest(nowDt).TopLevelExtra;
            }

            var normalized = new List<DuplexRemedyRecord>();
            if (records is not null)
            {
                foreach (var rec in records)
                {
                    if (rec is null)
                    {
                        continue;
                    }

                    var normalizedRecord = NormalizeRecordCore(rec, nowDt);
                    if (normalizedRecord is not null)
                    {
                        normalized.Add(normalizedRecord);
                    }
                }
            }

            return TryWriteManifest(ManifestPath, normalized, extras, nowDt);
        }
    }

    /// <summary>追加一条 pending 记录（补 id / created_at / updated_at / state=pending），落盘失败返回 null。</summary>
    public DuplexRemedyRecord? Add(DuplexRemedyRecord record, DateTime? now = null)
    {
        if (record is null)
        {
            return null;
        }

        lock (_gate)
        {
            var nowDt = now ?? _clock();
            var nowStr = FormatTimestamp(nowDt);
            var read = ReadManifest(nowDt);
            var recs = read.Records.ToList();
            var rid = string.IsNullOrEmpty(record.Id) ? GenerateId(recs.Select(r => r.Id), nowDt) : record.Id;
            var normalized = NormalizeRecordCore(record, nowDt, rid);
            if (normalized is null)
            {
                return null;
            }

            normalized.CreatedAt = string.IsNullOrEmpty(record.CreatedAt) ? nowStr : record.CreatedAt;
            normalized.UpdatedAt = nowStr;
            normalized.State = StatePending;
            recs.RemoveAll(r => string.Equals(r.Id, rid, StringComparison.Ordinal));
            recs.Add(normalized);
            if (!TryWriteManifest(ManifestPath, recs, read.TopLevelExtra, nowDt))
            {
                return null;
            }

            return normalized;
        }
    }

    /// <summary>按 id 修改一条记录（updated_at 自动更新；id 不会被改走）。找不到返回 null。</summary>
    public DuplexRemedyRecord? Update(string id, Action<DuplexRemedyRecord> mutate, DateTime? now = null)
    {
        if (string.IsNullOrEmpty(id) || mutate is null)
        {
            return null;
        }

        lock (_gate)
        {
            var nowDt = now ?? _clock();
            var nowStr = FormatTimestamp(nowDt);
            var read = ReadManifest(nowDt);
            var recs = read.Records.ToList();
            var index = recs.FindIndex(r => string.Equals(r.Id, id, StringComparison.Ordinal));
            if (index < 0)
            {
                return null;
            }

            var working = CloneRecord(recs[index]);
            mutate(working);
            working.Id = id;
            working.UpdatedAt = nowStr;
            var fixedRecord = NormalizeRecordCore(working, nowDt, id);
            if (fixedRecord is null)
            {
                return null;
            }

            recs[index] = fixedRecord;
            if (!TryWriteManifest(ManifestPath, recs, read.TopLevelExtra, nowDt))
            {
                // Save/Update 失败必须明确返回 null：调用方据此阻断，不得报成功/清状态/报云端终态。
                return null;
            }

            return fixedRecord;
        }
    }

    /// <summary>更新最近一次补救失败原因（同样刷新 updated_at）。</summary>
    public DuplexRemedyRecord? SetLastError(string id, string lastError, DateTime? now = null)
        => Update(id, rec => rec.LastError = lastError ?? string.Empty, now);

    /// <summary>记一次「补打又失败 / 又打出半成品」：state 保持 pending、attempts+1，不改 last_error。</summary>
    public DuplexRemedyRecord? MarkStalled(
        string id,
        string reason = "",
        string stage = "",
        DateTime? now = null)
    {
        return Update(id, rec =>
        {
            rec.State = StatePending;
            rec.Attempts = rec.Attempts + 1;
            if (!string.IsNullOrEmpty(reason))
            {
                rec.Reason = reason;
            }

            if (stage is StagePass1Done or StagePass2Partial)
            {
                rec.Stage = stage;
            }
        }, now);
    }

    /// <summary>补打成功：转 resolved 并删掉半成品 PDF。</summary>
    public DuplexRemedyRecord? Resolve(string id, string note = "", DateTime? now = null)
        => Close(id, StateResolved, note, now);

    /// <summary>操作员选「作废」：转 abandoned 并删掉半成品 PDF。</summary>
    public DuplexRemedyRecord? Abandon(string id, string note = "", DateTime? now = null)
        => Close(id, StateAbandoned, note, now);

    private DuplexRemedyRecord? Close(string id, string state, string note, DateTime? now)
    {
        var existing = Get(id, includeDone: true, now: now);
        if (existing is null)
        {
            return null;
        }

        var updated = Update(id, rec =>
        {
            rec.State = state;
            if (!string.IsNullOrEmpty(note))
            {
                rec.LastError = note;
            }
        }, now);
        if (updated is null)
        {
            // 状态写回失败：保留记录与半成品 PDF 快照，绝不删除证据。
            return null;
        }

        DeletePdfFile(existing.Pdf);
        return updated;
    }

    /// <summary>从清单里彻底删掉一条记录（deletePdf=true 时连同其 PDF）。</summary>
    public bool Remove(string id, bool deletePdf = true, DateTime? now = null)
    {
        lock (_gate)
        {
            var nowDt = now ?? _clock();
            var read = ReadManifest(nowDt);
            var target = read.Records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
            var keep = read.Records.Where(r => !string.Equals(r.Id, id, StringComparison.Ordinal)).ToList();
            var ok = TryWriteManifest(ManifestPath, keep, read.TopLevelExtra, nowDt);
            if (ok && deletePdf && target is not null)
            {
                DeletePdfFile(target.Pdf);
            }

            return ok;
        }
    }

    /// <summary>
    /// 清理超过 days 天的已完成 / 已作废记录（连同 PDF），返回清理条数。
    /// pending 永远不动；created_at 解析失败的记录保留；边界严格 ts &lt; cutoff。
    /// </summary>
    public int Prune(int days = KeepDoneDays, DateTime? now = null)
    {
        lock (_gate)
        {
            var nowDt = now ?? _clock();
            var clampedDays = Math.Max(1, days);
            var ticksAvailable = nowDt.Ticks - DateTime.MinValue.Ticks;
            var cutoff = clampedDays > ticksAvailable / TimeSpan.TicksPerDay
                ? DateTime.MinValue
                : new DateTime(
                    nowDt.Ticks - clampedDays * (long)TimeSpan.TicksPerDay,
                    nowDt.Kind);
            var read = ReadManifest(nowDt);
            var keep = new List<DuplexRemedyRecord>();
            var drop = new List<DuplexRemedyRecord>();
            foreach (var rec in read.Records)
            {
                if (rec.State == StatePending)
                {
                    keep.Add(rec);
                    continue;
                }

                if (TryParseCreatedAt(rec.CreatedAt, out var created) && created < cutoff)
                {
                    drop.Add(rec);
                }
                else
                {
                    keep.Add(rec);
                }
            }

            if (drop.Count == 0)
            {
                return 0;
            }

            if (!TryWriteManifest(ManifestPath, keep, read.TopLevelExtra, nowDt))
            {
                return 0;
            }

            foreach (var rec in drop)
            {
                DeletePdfFile(rec.Pdf);
            }

            return drop.Count;
        }
    }

    /// <summary>
    /// 「remedy_pending 非空的任务不得被重打入口/补打队列/退出放弃捡走」的纯查询。
    /// 与 Python 一致：只看任务上的标记是否非空白（即便台账已清理/暂时读不到也不能按普通未完成任务重打）。
    /// </summary>
    public static bool IsRemedyPending(string? remedyPendingId)
        => !string.IsNullOrWhiteSpace(remedyPendingId);

    public static bool IsRemedyPending(string? remedyPendingId, IEnumerable<string>? ledgerPendingIds)
        => IsRemedyPending(remedyPendingId);

    // ─────────────────────── 归一（读时兜底） ───────────────────────

    /// <summary>把 JSON 对象解析成一条归一记录；缺 id 或非对象返回 null（不抛）。</summary>
    public static DuplexRemedyRecord? ParseRecord(JsonElement raw, DateTime? now = null)
    {
        if (raw.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var rec = new DuplexRemedyRecord();
        var id = string.Empty;
        foreach (var prop in raw.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "version":
                    break;
                case "id":
                    id = AsString(prop.Value);
                    break;
                case "created_at":
                    rec.CreatedAt = AsString(prop.Value);
                    break;
                case "updated_at":
                    rec.UpdatedAt = AsString(prop.Value);
                    break;
                case "state":
                    rec.State = AsString(prop.Value, StatePending);
                    break;
                case "stage":
                    rec.Stage = AsString(prop.Value, StagePass1Done);
                    break;
                case "reason":
                    rec.Reason = AsString(prop.Value);
                    break;
                case "printer":
                    rec.Printer = AsString(prop.Value);
                    break;
                case "paper":
                    rec.Paper = AsString(prop.Value);
                    break;
                case "dpi":
                    rec.Dpi = AsInt(prop.Value, 0);
                    break;
                case "scale_mode":
                    rec.ScaleMode = AsString(prop.Value);
                    break;
                case "scale_percent":
                    rec.ScalePercent = ScalePercentFromElement(prop.Value);
                    break;
                case "rotate_mode":
                    rec.RotateMode = AsString(prop.Value);
                    break;
                case "rotate":
                    rec.Rotate = AsBool(prop.Value, false);
                    break;
                case "first":
                    rec.First = AsString(prop.Value);
                    break;
                case "reverse_second":
                    rec.ReverseSecond = AsBool(prop.Value, true);
                    break;
                case "second_rotate_180":
                    rec.SecondRotate180 = AsBool(prop.Value, true);
                    break;
                case "landscape_fill":
                    rec.LandscapeFill = AsBool(prop.Value, true);
                    break;
                case "tray_foreign":
                    rec.TrayForeign = AsInt(prop.Value, 0);
                    break;
                case "sheet_count":
                    rec.SheetCount = AsInt(prop.Value, 0);
                    break;
                case "total_sides":
                    rec.TotalSides = AsInt(prop.Value, 0);
                    break;
                case "file_plans":
                    rec.FilePlans = ParseFilePlans(prop.Value);
                    break;
                case "items":
                    rec.Items = ParseItems(prop.Value);
                    break;
                case "pdf":
                    rec.Pdf = AsString(prop.Value);
                    break;
                case "attempts":
                    rec.Attempts = AsInt(prop.Value, 0);
                    break;
                case "last_error":
                    rec.LastError = AsString(prop.Value);
                    break;
                default:
                    rec.ExtensionData[prop.Name] = prop.Value.Clone();
                    break;
            }
        }

        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        rec.Id = id;
        return NormalizeRecordCore(rec, now ?? DateTime.Now);
    }

    /// <summary>把模型归一成可落盘形状；缺 id 返回 null。</summary>
    public static DuplexRemedyRecord? NormalizeRecord(DuplexRemedyRecord? record, DateTime? now = null)
        => NormalizeRecordCore(record, now ?? DateTime.Now);

    private static DuplexRemedyRecord? NormalizeRecordCore(
        DuplexRemedyRecord? raw,
        DateTime nowDt,
        string? overrideId = null)
    {
        if (raw is null)
        {
            return null;
        }

        var id = overrideId ?? raw.Id ?? string.Empty;
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        var nowStr = FormatTimestamp(nowDt);
        var createdAt = string.IsNullOrEmpty(raw.CreatedAt) ? nowStr : raw.CreatedAt;
        var updatedAt = string.IsNullOrEmpty(raw.UpdatedAt) ? createdAt : raw.UpdatedAt;
        var state = raw.State is StatePending or StateResolved or StateAbandoned
            ? raw.State
            : StatePending;
        var stage = raw.Stage is StagePass1Done or StagePass2Partial
            ? raw.Stage
            : StagePass1Done;
        var (scaleMode, scalePercent) = NormalizeScale(raw.ScaleMode, raw.ScalePercent);
        var rotateMode = raw.RotateMode is RotatePerFile or RotateFixed
            ? raw.RotateMode
            : RotatePerFile;
        var first = raw.First is FirstOdd or FirstEven ? raw.First : FirstOdd;

        var plans = new List<DuplexRemedyFilePlan>();
        if (raw.FilePlans is not null)
        {
            foreach (var fp in raw.FilePlans)
            {
                if (fp is null)
                {
                    continue;
                }

                var normalizedPlan = NormalizeFilePlan(fp);
                if (normalizedPlan is null)
                {
                    continue;
                }

                plans.Add(normalizedPlan);
                if (plans.Count >= MaxFilePlans)
                {
                    break;
                }
            }
        }

        var items = new List<DuplexRemedyItem>();
        if (raw.Items is not null)
        {
            foreach (var item in raw.Items)
            {
                if (item is null)
                {
                    continue;
                }

                items.Add(NormalizeItem(item));
                if (items.Count >= MaxItems)
                {
                    break;
                }
            }
        }

        return new DuplexRemedyRecord
        {
            Version = Version,
            Id = id,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
            State = state,
            Stage = stage,
            Reason = raw.Reason ?? string.Empty,
            Printer = raw.Printer ?? string.Empty,
            Paper = raw.Paper ?? string.Empty,
            Dpi = raw.Dpi,
            ScaleMode = scaleMode,
            ScalePercent = scalePercent,
            RotateMode = rotateMode,
            Rotate = raw.Rotate,
            First = first,
            ReverseSecond = raw.ReverseSecond,
            SecondRotate180 = raw.SecondRotate180,
            LandscapeFill = raw.LandscapeFill,
            TrayForeign = Math.Max(0, raw.TrayForeign),
            SheetCount = Math.Max(0, raw.SheetCount),
            TotalSides = Math.Max(0, raw.TotalSides),
            FilePlans = plans,
            Items = items,
            Pdf = raw.Pdf ?? string.Empty,
            Attempts = Math.Max(0, raw.Attempts),
            LastError = raw.LastError ?? string.Empty,
            ExtensionData = CopyExtensions(raw.ExtensionData, KnownRecordKeys),
        };
    }

    private static DuplexRemedyFilePlan? NormalizeFilePlan(DuplexRemedyFilePlan raw)
    {
        var pages = new List<int>();
        if (raw.Pages is not null)
        {
            foreach (var page in raw.Pages)
            {
                if (page <= 0)
                {
                    continue;
                }

                pages.Add(page);
                if (pages.Count >= 5000)
                {
                    break;
                }
            }
        }

        if (pages.Count == 0)
        {
            return null;
        }

        return new DuplexRemedyFilePlan
        {
            Label = string.IsNullOrEmpty(raw.Label) ? "文件" : raw.Label,
            Pages = pages,
            Duplex = raw.Duplex,
            SecondRotate = raw.SecondRotate,
            ExtensionData = CopyExtensions(raw.ExtensionData, KnownFilePlanKeys),
        };
    }

    private static DuplexRemedyItem NormalizeItem(DuplexRemedyItem raw)
    {
        return new DuplexRemedyItem
        {
            Idx = raw.Idx,
            TabKey = raw.TabKey ?? string.Empty,
            TaskId = raw.TaskId,
            OrderId = raw.OrderId,
            OrderNumber = raw.OrderNumber ?? string.Empty,
            DisplayName = raw.DisplayName ?? string.Empty,
            FilePath = raw.FilePath ?? string.Empty,
            Copies = Math.Max(1, raw.Copies),
            Duplex = string.IsNullOrEmpty(raw.Duplex) ? "off" : raw.Duplex,
            PageRange = raw.PageRange ?? string.Empty,
            PageCount = raw.PageCount,
            OwnerName = raw.OwnerName ?? string.Empty,
            IsAdminPrint = raw.IsAdminPrint,
            ExtensionData = CopyExtensions(raw.ExtensionData, KnownItemKeys),
        };
    }

    private static List<DuplexRemedyFilePlan> ParseFilePlans(JsonElement element)
    {
        var plans = new List<DuplexRemedyFilePlan>();
        if (element.ValueKind != JsonValueKind.Array)
        {
            return plans;
        }

        foreach (var item in element.EnumerateArray())
        {
            var plan = ParseFilePlan(item);
            if (plan is not null)
            {
                plans.Add(plan);
            }

            if (plans.Count >= MaxFilePlans)
            {
                break;
            }
        }

        return plans;
    }

    private static DuplexRemedyFilePlan? ParseFilePlan(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var plan = new DuplexRemedyFilePlan();
        var pages = new List<int>();
        foreach (var prop in raw.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "label":
                    plan.Label = AsString(prop.Value);
                    break;
                case "pages":
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var page in prop.Value.EnumerateArray())
                        {
                            var value = AsInt(page, 0);
                            if (value > 0)
                            {
                                pages.Add(value);
                            }

                            if (pages.Count >= 5000)
                            {
                                break;
                            }
                        }
                    }

                    break;
                case "duplex":
                    plan.Duplex = AsBool(prop.Value, true);
                    break;
                case "second_rotate":
                    plan.SecondRotate = prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                        ? null
                        : AsBool(prop.Value, false);
                    break;
                default:
                    plan.ExtensionData[prop.Name] = prop.Value.Clone();
                    break;
            }
        }

        if (pages.Count == 0)
        {
            return null;
        }

        plan.Label = string.IsNullOrEmpty(plan.Label) ? "文件" : plan.Label;
        plan.Pages = pages;
        return plan;
    }

    private static List<DuplexRemedyItem> ParseItems(JsonElement element)
    {
        var items = new List<DuplexRemedyItem>();
        if (element.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var item in element.EnumerateArray())
        {
            var parsed = ParseItem(item);
            if (parsed is not null)
            {
                items.Add(parsed);
            }

            if (items.Count >= MaxItems)
            {
                break;
            }
        }

        return items;
    }

    private static DuplexRemedyItem? ParseItem(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var item = new DuplexRemedyItem();
        foreach (var prop in raw.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "idx":
                    item.Idx = AsInt(prop.Value, -1);
                    break;
                case "tab_key":
                    item.TabKey = AsString(prop.Value);
                    break;
                case "task_id":
                    item.TaskId = AsInt(prop.Value, 0);
                    break;
                case "order_id":
                    item.OrderId = AsInt(prop.Value, 0);
                    break;
                case "order_number":
                    item.OrderNumber = AsString(prop.Value);
                    break;
                case "display_name":
                    item.DisplayName = AsString(prop.Value);
                    break;
                case "file_path":
                    item.FilePath = AsString(prop.Value);
                    break;
                case "copies":
                    item.Copies = Math.Max(1, AsInt(prop.Value, 1));
                    break;
                case "duplex":
                    item.Duplex = AsString(prop.Value, "off");
                    break;
                case "page_range":
                    item.PageRange = AsString(prop.Value);
                    break;
                case "page_count":
                    item.PageCount = AsInt(prop.Value, 0);
                    break;
                case "owner_name":
                    item.OwnerName = AsString(prop.Value);
                    break;
                case "is_admin_print":
                    item.IsAdminPrint = AsBool(prop.Value, true);
                    break;
                default:
                    item.ExtensionData[prop.Name] = prop.Value.Clone();
                    break;
            }
        }

        if (string.IsNullOrEmpty(item.Duplex))
        {
            item.Duplex = "off";
        }

        return item;
    }

    private static string AsString(JsonElement element, string fallback = "")
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? fallback,
            JsonValueKind.Null or JsonValueKind.Undefined => fallback,
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            _ => element.GetRawText(),
        };
    }

    private static int AsInt(JsonElement element, int fallback = 0)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                if (element.TryGetInt32(out var intValue))
                {
                    return intValue;
                }

                if (element.TryGetDouble(out var doubleValue) && double.IsFinite(doubleValue))
                {
                    var clamped = Math.Clamp(doubleValue, int.MinValue, int.MaxValue);
                    return (int)clamped;
                }

                return fallback;
            case JsonValueKind.String:
                var text = element.GetString();
                if (text is null)
                {
                    return fallback;
                }

                return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : fallback;
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.False:
                return 0;
            default:
                return fallback;
        }
    }

    private static bool AsBool(JsonElement element, bool fallback = false)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
                return element.TryGetDouble(out var number) && number != 0;
            case JsonValueKind.String:
                var text = (element.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                return text is "1" or "true" or "yes" or "on";
            default:
                return fallback;
        }
    }

    private static int ScalePercentFromElement(JsonElement element)
    {
        double number;
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                if (!element.TryGetDouble(out number) || !double.IsFinite(number))
                {
                    return ScalePercentDefault;
                }

                break;
            case JsonValueKind.String:
                if (!double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number)
                    || !double.IsFinite(number))
                {
                    return ScalePercentDefault;
                }

                break;
            case JsonValueKind.True:
                number = 1;
                break;
            case JsonValueKind.False:
                number = 0;
                break;
            default:
                return ScalePercentDefault;
        }

        var rounded = Math.Round(number, MidpointRounding.ToEven);
        if (rounded < ScalePercentMin)
        {
            return ScalePercentMin;
        }

        if (rounded > ScalePercentMax)
        {
            return ScalePercentMax;
        }

        return (int)rounded;
    }

    private static (string Mode, int Percent) NormalizeScale(string? mode, int percent)
    {
        var normalizedMode = (mode ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedMode is not (ScaleFit or ScaleActual or ScalePercent))
        {
            normalizedMode = ScaleFit;
        }

        var normalizedPercent = Math.Clamp(percent, ScalePercentMin, ScalePercentMax);
        return (normalizedMode, normalizedPercent);
    }

    private static Dictionary<string, JsonElement> CopyExtensions(
        Dictionary<string, JsonElement>? source,
        HashSet<string> knownKeys)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (source is null)
        {
            return result;
        }

        foreach (var pair in source)
        {
            if (string.IsNullOrEmpty(pair.Key) || knownKeys.Contains(pair.Key))
            {
                continue;
            }

            if (pair.Value.ValueKind == JsonValueKind.Undefined)
            {
                continue;
            }

            result[pair.Key] = pair.Value.Clone();
        }

        return result;
    }

    private static Dictionary<string, JsonElement> CloneAllExtensions(Dictionary<string, JsonElement>? source)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (source is null)
        {
            return result;
        }

        foreach (var pair in source)
        {
            if (string.IsNullOrEmpty(pair.Key) || pair.Value.ValueKind == JsonValueKind.Undefined)
            {
                continue;
            }

            result[pair.Key] = pair.Value.Clone();
        }

        return result;
    }

    private static DuplexRemedyFilePlan CloneFilePlan(DuplexRemedyFilePlan src)
    {
        return new DuplexRemedyFilePlan
        {
            Label = src.Label,
            Pages = src.Pages is null ? new List<int>() : new List<int>(src.Pages),
            Duplex = src.Duplex,
            SecondRotate = src.SecondRotate,
            ExtensionData = CloneAllExtensions(src.ExtensionData),
        };
    }

    private static DuplexRemedyItem CloneItem(DuplexRemedyItem src)
    {
        return new DuplexRemedyItem
        {
            Idx = src.Idx,
            TabKey = src.TabKey,
            TaskId = src.TaskId,
            OrderId = src.OrderId,
            OrderNumber = src.OrderNumber,
            DisplayName = src.DisplayName,
            FilePath = src.FilePath,
            Copies = src.Copies,
            Duplex = src.Duplex,
            PageRange = src.PageRange,
            PageCount = src.PageCount,
            OwnerName = src.OwnerName,
            IsAdminPrint = src.IsAdminPrint,
            ExtensionData = CloneAllExtensions(src.ExtensionData),
        };
    }

    private static DuplexRemedyRecord CloneRecord(DuplexRemedyRecord src)
    {
        return new DuplexRemedyRecord
        {
            Version = src.Version,
            Id = src.Id,
            CreatedAt = src.CreatedAt,
            UpdatedAt = src.UpdatedAt,
            State = src.State,
            Stage = src.Stage,
            Reason = src.Reason,
            Printer = src.Printer,
            Paper = src.Paper,
            Dpi = src.Dpi,
            ScaleMode = src.ScaleMode,
            ScalePercent = src.ScalePercent,
            RotateMode = src.RotateMode,
            Rotate = src.Rotate,
            First = src.First,
            ReverseSecond = src.ReverseSecond,
            SecondRotate180 = src.SecondRotate180,
            LandscapeFill = src.LandscapeFill,
            TrayForeign = src.TrayForeign,
            SheetCount = src.SheetCount,
            TotalSides = src.TotalSides,
            FilePlans = src.FilePlans is null
                ? new List<DuplexRemedyFilePlan>()
                : src.FilePlans.Where(fp => fp is not null).Select(CloneFilePlan).ToList(),
            Items = src.Items is null
                ? new List<DuplexRemedyItem>()
                : src.Items.Where(it => it is not null).Select(CloneItem).ToList(),
            Pdf = src.Pdf,
            Attempts = src.Attempts,
            LastError = src.LastError,
            ExtensionData = CloneAllExtensions(src.ExtensionData),
        };
    }

    private static bool TryParseCreatedAt(string? text, out DateTime created)
    {
        if (string.IsNullOrEmpty(text))
        {
            created = default;
            return false;
        }

        return DateTime.TryParseExact(
            text,
            "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out created);
    }

    // ─────────────────────── 落盘 / 读盘实现 ───────────────────────

    private DuplexRemedyReadResult ReadManifestCore(DateTime nowDt)
    {
        var path = ManifestPath;
        if (!File.Exists(path))
        {
            return EmptyReadResult(false);
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return EmptyReadResult(false);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            QuarantineCorrupt(path, nowDt);
            return EmptyReadResult(false);
        }

        using (document)
        {
            var root = document.RootElement;
            var extras = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var records = new List<DuplexRemedyRecord>();
            if (root.ValueKind == JsonValueKind.Array)
            {
                // 旧格式（裸记录数组）可读；但不是当前结构，标 Healthy=false。
                ParseRecordsInto(root, records, nowDt);
                return new DuplexRemedyReadResult(records, false, extras);
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return EmptyReadResult(false);
            }

            foreach (var prop in root.EnumerateObject())
            {
                if (KnownTopLevelKeys.Contains(prop.Name))
                {
                    continue;
                }

                extras[prop.Name] = prop.Value.Clone();
            }

            if (!root.TryGetProperty("records", out var recordsElement)
                || recordsElement.ValueKind != JsonValueKind.Array)
            {
                return new DuplexRemedyReadResult(Array.Empty<DuplexRemedyRecord>(), false, extras);
            }

            ParseRecordsInto(recordsElement, records, nowDt);
            return new DuplexRemedyReadResult(records, true, extras);
        }
    }

    private static void ParseRecordsInto(JsonElement array, List<DuplexRemedyRecord> records, DateTime nowDt)
    {
        foreach (var element in array.EnumerateArray())
        {
            try
            {
                var record = ParseRecord(element, nowDt);
                if (record is not null)
                {
                    records.Add(record);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 单条坏记录静默丢弃，不牵连同文件其它记录。
            }
        }
    }

    private static DuplexRemedyReadResult EmptyReadResult(bool healthy)
        => new(Array.Empty<DuplexRemedyRecord>(), healthy, new Dictionary<string, JsonElement>());

    private static void QuarantineCorrupt(string path, DateTime nowDt)
    {
        try
        {
            var destination = path + ".bad-" + nowDt.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            File.Move(path, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 改名留证失败也不能影响启动。
        }
    }

    private static bool TryWriteManifest(
        string path,
        IReadOnlyList<DuplexRemedyRecord> records,
        IReadOnlyDictionary<string, JsonElement>? topLevelExtra,
        DateTime nowDt)
    {
        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(folder))
        {
            folder = Directory.GetCurrentDirectory();
        }

        var tmp = Path.Combine(
            folder,
            "." + Path.GetFileName(full) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(folder);
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
                {
                    Indented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", Version);
                    writer.WriteString("saved_at", FormatTimestamp(nowDt));
                    writer.WritePropertyName("records");
                    writer.WriteStartArray();
                    foreach (var record in records)
                    {
                        if (record is not null)
                        {
                            WriteRecord(writer, record);
                        }
                    }

                    writer.WriteEndArray();
                    WriteExtensions(writer, topLevelExtra, KnownTopLevelKeys);
                    writer.WriteEndObject();
                    writer.Flush();
                }

                stream.Flush(flushToDisk: true);
            }

            File.Move(tmp, full, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                // 清理失败不掩盖写失败。
            }

            return false;
        }
    }

    private static void WriteRecord(Utf8JsonWriter writer, DuplexRemedyRecord record)
    {
        writer.WriteStartObject();
        writer.WriteNumber("version", Version);
        writer.WriteString("id", record.Id ?? string.Empty);
        writer.WriteString("created_at", record.CreatedAt ?? string.Empty);
        writer.WriteString("updated_at", record.UpdatedAt ?? string.Empty);
        writer.WriteString("state", record.State ?? StatePending);
        writer.WriteString("stage", record.Stage ?? StagePass1Done);
        writer.WriteString("reason", record.Reason ?? string.Empty);
        writer.WriteString("printer", record.Printer ?? string.Empty);
        writer.WriteString("paper", record.Paper ?? string.Empty);
        writer.WriteNumber("dpi", record.Dpi);
        writer.WriteString("scale_mode", record.ScaleMode ?? ScaleFit);
        writer.WriteNumber("scale_percent", record.ScalePercent);
        writer.WriteString("rotate_mode", record.RotateMode ?? RotatePerFile);
        writer.WriteBoolean("rotate", record.Rotate);
        writer.WriteString("first", record.First ?? FirstOdd);
        writer.WriteBoolean("reverse_second", record.ReverseSecond);
        writer.WriteBoolean("second_rotate_180", record.SecondRotate180);
        writer.WriteBoolean("landscape_fill", record.LandscapeFill);
        writer.WriteNumber("tray_foreign", record.TrayForeign);
        writer.WriteNumber("sheet_count", record.SheetCount);
        writer.WriteNumber("total_sides", record.TotalSides);
        writer.WritePropertyName("file_plans");
        writer.WriteStartArray();
        if (record.FilePlans is not null)
        {
            foreach (var plan in record.FilePlans)
            {
                if (plan is not null)
                {
                    WriteFilePlan(writer, plan);
                }
            }
        }

        writer.WriteEndArray();
        writer.WritePropertyName("items");
        writer.WriteStartArray();
        if (record.Items is not null)
        {
            foreach (var item in record.Items)
            {
                if (item is not null)
                {
                    WriteItem(writer, item);
                }
            }
        }

        writer.WriteEndArray();
        writer.WriteString("pdf", record.Pdf ?? string.Empty);
        writer.WriteNumber("attempts", record.Attempts);
        writer.WriteString("last_error", record.LastError ?? string.Empty);
        WriteExtensions(writer, record.ExtensionData, KnownRecordKeys);
        writer.WriteEndObject();
    }

    private static void WriteFilePlan(Utf8JsonWriter writer, DuplexRemedyFilePlan plan)
    {
        writer.WriteStartObject();
        writer.WriteString("label", plan.Label ?? "文件");
        writer.WritePropertyName("pages");
        writer.WriteStartArray();
        if (plan.Pages is not null)
        {
            foreach (var page in plan.Pages)
            {
                writer.WriteNumberValue(page);
            }
        }

        writer.WriteEndArray();
        writer.WriteBoolean("duplex", plan.Duplex);
        if (plan.SecondRotate is null)
        {
            writer.WriteNull("second_rotate");
        }
        else
        {
            writer.WriteBoolean("second_rotate", plan.SecondRotate.Value);
        }

        WriteExtensions(writer, plan.ExtensionData, KnownFilePlanKeys);
        writer.WriteEndObject();
    }

    private static void WriteItem(Utf8JsonWriter writer, DuplexRemedyItem item)
    {
        writer.WriteStartObject();
        writer.WriteNumber("idx", item.Idx);
        writer.WriteString("tab_key", item.TabKey ?? string.Empty);
        writer.WriteNumber("task_id", item.TaskId);
        writer.WriteNumber("order_id", item.OrderId);
        writer.WriteString("order_number", item.OrderNumber ?? string.Empty);
        writer.WriteString("display_name", item.DisplayName ?? string.Empty);
        writer.WriteString("file_path", item.FilePath ?? string.Empty);
        writer.WriteNumber("copies", item.Copies);
        writer.WriteString("duplex", item.Duplex ?? "off");
        writer.WriteString("page_range", item.PageRange ?? string.Empty);
        writer.WriteNumber("page_count", item.PageCount);
        writer.WriteString("owner_name", item.OwnerName ?? string.Empty);
        writer.WriteBoolean("is_admin_print", item.IsAdminPrint);
        WriteExtensions(writer, item.ExtensionData, KnownItemKeys);
        writer.WriteEndObject();
    }

    private static void WriteExtensions(
        Utf8JsonWriter writer,
        IReadOnlyDictionary<string, JsonElement>? extensions,
        HashSet<string> knownKeys)
    {
        if (extensions is null)
        {
            return;
        }

        foreach (var pair in extensions)
        {
            if (string.IsNullOrEmpty(pair.Key) || knownKeys.Contains(pair.Key))
            {
                continue;
            }

            if (pair.Value.ValueKind == JsonValueKind.Undefined)
            {
                continue;
            }

            writer.WritePropertyName(pair.Key);
            pair.Value.WriteTo(writer);
        }
    }

    // ─────────────────────── 页序重建（唯一来源仍是 ManualDuplexPlanner） ───────────────────────

    /// <summary>
    /// 由记录重建两趟计划：只还原 <see cref="FilePlan"/> 再调用 <see cref="ManualDuplexPlanner.PlanPasses"/>。
    /// copies 恒为 1（与 Python build_plan 一致）；任何损坏/非法字段返回 Success=false，不抛异常。
    /// </summary>
    public static DuplexRemedyPlanResult BuildPlan(DuplexRemedyRecord? record)
    {
        if (record is null)
        {
            return new DuplexRemedyPlanResult(false, null, "记录损坏", string.Empty, false);
        }

        var stage = record.Stage ?? string.Empty;
        if (record.FilePlans is null || record.FilePlans.Count == 0)
        {
            return new DuplexRemedyPlanResult(
                false,
                null,
                "记录里没有页序计划（无法重建第 2 趟）",
                stage,
                false);
        }

        try
        {
            var plans = new List<FilePlan>();
            foreach (var fp in record.FilePlans)
            {
                if (fp is null)
                {
                    return new DuplexRemedyPlanResult(
                        false,
                        null,
                        "记录的页序计划损坏",
                        stage,
                        false);
                }

                var pages = new List<int>();
                if (fp.Pages is not null)
                {
                    foreach (var page in fp.Pages)
                    {
                        if (page > 0)
                        {
                            pages.Add(page);
                        }
                    }
                }

                if (pages.Count == 0)
                {
                    continue;
                }

                bool? secondRotate = fp.SecondRotate;
                if (string.Equals(record.RotateMode, RotateFixed, StringComparison.Ordinal))
                {
                    secondRotate = record.Rotate;
                }

                var colorMode = ReadExtensionColorMode(fp.ExtensionData);
                if (string.IsNullOrWhiteSpace(colorMode))
                {
                    colorMode = ReadExtensionColorMode(record.ExtensionData);
                }

                colorMode = string.IsNullOrWhiteSpace(colorMode)
                    ? string.Empty
                    : ColorModes.Normalize(colorMode);
                plans.Add(new FilePlan(
                    string.IsNullOrEmpty(fp.Label) ? "文件" : fp.Label,
                    pages,
                    fp.Duplex,
                    secondRotate,
                    colorMode));
            }

            if (plans.Count == 0)
            {
                return new DuplexRemedyPlanResult(
                    false,
                    null,
                    "记录里没有页序计划（无法重建第 2 趟）",
                    stage,
                    false);
            }

            var first = string.IsNullOrEmpty(record.First) ? FirstOdd : record.First;
            var plan = ManualDuplexPlanner.PlanPasses(
                plans,
                copies: 1,
                first: first,
                reverseSecond: record.ReverseSecond,
                secondRotate180: record.SecondRotate180);
            return new DuplexRemedyPlanResult(
                true,
                plan,
                null,
                stage,
                stage != StagePass2Partial);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new DuplexRemedyPlanResult(
                false,
                null,
                ex.GetType().Name + ": " + ex.Message,
                stage,
                false);
        }
    }

    /// <summary>把 <see cref="Hn.Core.Duplex.FilePlan"/> 列表转成台账模型（与 Python file_plans_to_dicts 同形）。</summary>
    public static List<DuplexRemedyFilePlan> FilePlansToModels(IEnumerable<FilePlan>? filePlans)
    {
        var result = new List<DuplexRemedyFilePlan>();
        if (filePlans is null)
        {
            return result;
        }

        foreach (var fp in filePlans)
        {
            if (fp is null)
            {
                continue;
            }

            var model = new DuplexRemedyFilePlan
            {
                Label = string.IsNullOrEmpty(fp.Label) ? "文件" : fp.Label,
                Pages = fp.Pages is null ? new List<int>() : new List<int>(fp.Pages),
                Duplex = fp.Duplex,
                SecondRotate = fp.SecondRotate,
            };
            if (!string.IsNullOrWhiteSpace(fp.ColorMode))
            {
                model.ExtensionData["color_mode"] = JsonSerializer.SerializeToElement(fp.ColorMode);
            }

            result.Add(model);
        }

        return result;
    }

    private static string ReadExtensionColorMode(IReadOnlyDictionary<string, JsonElement>? extensions)
    {
        if (extensions is not null
            && extensions.TryGetValue("color_mode", out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    /// <summary>构造一条记录（不落盘；落盘用 <see cref="Add"/>），对齐 Python make_record。</summary>
    public static DuplexRemedyRecord MakeRecord(
        string stage,
        string reason,
        string printer,
        string paper = "",
        int dpi = 0,
        string scaleMode = ScaleFit,
        int scalePercent = ScalePercentDefault,
        string rotateMode = RotatePerFile,
        bool rotate = false,
        string first = FirstOdd,
        bool reverseSecond = true,
        bool secondRotate180 = true,
        bool landscapeFill = true,
        int trayForeign = 0,
        int sheetCount = 0,
        int totalSides = 0,
        IEnumerable<DuplexRemedyFilePlan>? filePlans = null,
        IEnumerable<DuplexRemedyItem>? items = null,
        string pdf = "",
        DateTime? now = null)
    {
        var nowDt = now ?? DateTime.Now;
        var nowStr = FormatTimestamp(nowDt);
        var (normalizedScaleMode, normalizedScalePercent) = NormalizeScale(scaleMode, scalePercent);
        var plans = new List<DuplexRemedyFilePlan>();
        if (filePlans is not null)
        {
            foreach (var plan in filePlans)
            {
                if (plan is not null)
                {
                    plans.Add(CloneFilePlan(plan));
                }
            }
        }

        var itemModels = new List<DuplexRemedyItem>();
        if (items is not null)
        {
            foreach (var item in items)
            {
                if (item is not null)
                {
                    itemModels.Add(CloneItem(item));
                }
            }
        }

        return new DuplexRemedyRecord
        {
            Version = Version,
            Id = string.Empty,
            CreatedAt = nowStr,
            UpdatedAt = nowStr,
            State = StatePending,
            Stage = stage is StagePass1Done or StagePass2Partial ? stage : StagePass1Done,
            Reason = reason ?? string.Empty,
            Printer = printer ?? string.Empty,
            Paper = paper ?? string.Empty,
            Dpi = dpi,
            ScaleMode = normalizedScaleMode,
            ScalePercent = normalizedScalePercent,
            RotateMode = rotateMode is RotatePerFile or RotateFixed ? rotateMode : RotatePerFile,
            Rotate = rotate,
            First = first is FirstOdd or FirstEven ? first : FirstOdd,
            ReverseSecond = reverseSecond,
            SecondRotate180 = secondRotate180,
            LandscapeFill = landscapeFill,
            TrayForeign = Math.Max(0, trayForeign),
            SheetCount = Math.Max(0, sheetCount),
            TotalSides = Math.Max(0, totalSides),
            FilePlans = plans,
            Items = itemModels,
            Pdf = pdf ?? string.Empty,
            Attempts = 0,
            LastError = string.Empty,
        };
    }

    // ─────────────────────── 路径 / PDF 清理 ───────────────────────

    /// <summary>把 id 收敛成安全的文件名片段（防止 ../ 或非法字符逃出 PDF 目录）。普通自动 id 原样返回。</summary>
    public static string SanitizeRecordId(string? recordId)
    {
        var raw = recordId ?? string.Empty;
        if (raw.Length == 0)
        {
            return "record";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch is '/' or '\\' || char.IsControl(ch) || Array.IndexOf(invalid, ch) >= 0)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(ch);
            }
        }

        var text = builder.ToString().Trim();
        if (text.Length == 0 || text is "." or "..")
        {
            return "record";
        }

        return text;
    }

    /// <summary>复制半成品 PDF 到台账目录（返回新路径；失败返回 ""）。</summary>
    public string KeepPdf(string sourcePdf, string recordId)
        => KeepPdfTo(sourcePdf, recordId, PdfDirectory);

    public static string KeepPdfTo(string? sourcePdf, string? recordId, string pdfDirectory)
    {
        if (string.IsNullOrEmpty(sourcePdf) || !File.Exists(sourcePdf))
        {
            return string.Empty;
        }

        try
        {
            Directory.CreateDirectory(pdfDirectory);
            var destination = Path.Combine(pdfDirectory, SanitizeRecordId(recordId) + ".pdf");
            if (string.Equals(
                    Path.GetFullPath(sourcePdf),
                    Path.GetFullPath(destination),
                    StringComparison.OrdinalIgnoreCase))
            {
                return destination;
            }

            File.Copy(sourcePdf, destination, overwrite: true);
            return destination;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return string.Empty;
        }
    }

    public static bool PdfAvailable(DuplexRemedyRecord? record)
        => record is not null
           && !string.IsNullOrEmpty(record.Pdf)
           && File.Exists(record.Pdf);

    /// <summary>删除记录指向的 PDF（静默失败）；返回是否删掉了文件。</summary>
    public static bool DeletePdfFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 删不掉不影响台账状态转换。
        }

        return false;
    }

    /// <summary>这条记录还能不能补打：返回人话问题清单（空 = 可以）。</summary>
    public static List<string> Problems(DuplexRemedyRecord? record)
    {
        var problems = new List<string>();
        if (record is null)
        {
            problems.Add("记录损坏");
            return problems;
        }

        if (!PdfAvailable(record))
        {
            problems.Add("合并后的 PDF 已不存在（可能被清理或误删）");
        }

        var hasPlans = record.FilePlans is { Count: > 0 };
        if (!hasPlans)
        {
            problems.Add("记录里没有页序计划（无法重建第 2 趟）");
        }
        else
        {
            var planResult = BuildPlan(record);
            if (!planResult.Success)
            {
                problems.Add("页序计划无法重建: " + (planResult.Error ?? "未知错误"));
            }
        }

        return problems;
    }

    // ─────────────────────── 文案（对齐 Python，不含 Markdown 星号） ───────────────────────

    public static string FormatPages(IEnumerable<int?>? pages)
    {
        if (pages is null)
        {
            return string.Empty;
        }

        return string.Join(" ", pages.Select(p => p is null ? "空白" : p.Value.ToString(CultureInfo.InvariantCulture)));
    }

    public static string StageLabel(DuplexRemedyRecord? record)
    {
        if (record is not null && string.Equals(record.Stage, StagePass2Partial, StringComparison.Ordinal))
        {
            return "第 2 趟打了一半失败";
        }

        return "第 1 趟已打 · 第 2 趟未打";
    }

    public static string OrderText(DuplexRemedyRecord? record)
    {
        var numbers = new List<string>();
        if (record?.Items is not null)
        {
            foreach (var item in record.Items)
            {
                if (item is null)
                {
                    continue;
                }

                var number = item.OrderNumber ?? string.Empty;
                if (!string.IsNullOrEmpty(number) && !numbers.Contains(number, StringComparer.Ordinal))
                {
                    numbers.Add(number);
                }
            }
        }

        return string.Join("、", numbers);
    }

    public static string FilesText(DuplexRemedyRecord? record, int limit = 4)
    {
        var names = new List<string>();
        if (record?.Items is not null)
        {
            foreach (var item in record.Items)
            {
                if (item is null)
                {
                    continue;
                }

                var name = string.IsNullOrEmpty(item.DisplayName)
                    ? BaseName(item.FilePath)
                    : item.DisplayName;
                if (!string.IsNullOrEmpty(name) && !names.Contains(name, StringComparer.Ordinal))
                {
                    names.Add(name);
                }
            }
        }

        if (names.Count > limit)
        {
            return string.Join("、", names.Take(limit)) + $" 等 {names.Count} 个文件";
        }

        return string.Join("、", names);
    }

    public static string SummaryLine(DuplexRemedyRecord? record)
    {
        if (record is null)
        {
            return string.Empty;
        }

        var order = OrderText(record);
        return $"{record.CreatedAt ?? string.Empty} · {StageLabel(record)} · {record.SheetCount} 张纸"
               + (string.IsNullOrEmpty(order) ? string.Empty : $" · {order}");
    }

    public static string Describe(DuplexRemedyRecord? record)
    {
        if (record is null)
        {
            return "记录损坏";
        }

        var planResult = BuildPlan(record);
        string pass1Pages;
        string pass2Pages;
        int sheets;
        if (planResult.Success && planResult.Plan is not null)
        {
            pass1Pages = FormatPages(planResult.Plan.PassPages(1));
            pass2Pages = FormatPages(planResult.Plan.PassPages(2));
            sheets = planResult.Plan.SheetCount;
        }
        else
        {
            var failure = "（页序重建失败：" + (planResult.Error ?? "未知错误") + "）";
            pass1Pages = failure;
            pass2Pages = failure;
            sheets = record.SheetCount;
        }

        var stage = record.Stage ?? string.Empty;
        var foreign = Math.Max(0, record.TrayForeign);
        var lines = new List<string>
        {
            $"【{StageLabel(record)}】{record.CreatedAt}",
            $"打印机：{(string.IsNullOrEmpty(record.Printer) ? "(未知)" : record.Printer)}"
            + $"    纸张：{(string.IsNullOrEmpty(record.Paper) ? "打印机默认" : record.Paper)}"
            + $"    缩放：{DescribeScale(record.ScaleMode, record.ScalePercent)}",
            $"本批 {sheets} 张纸"
            + (foreign > 0 ? $"（出纸槽里当时还压着 {foreign} 张别的纸，不在本批里）" : string.Empty),
        };
        var order = OrderText(record);
        if (!string.IsNullOrEmpty(order))
        {
            lines.Add($"订单：{order}");
        }

        var files = FilesText(record);
        if (!string.IsNullOrEmpty(files))
        {
            lines.Add($"文件：{files}");
        }

        lines.Add($"第 1 趟已打页：{pass1Pages}");
        lines.Add($"第 2 趟应打页：{pass2Pages}");
        if (!string.IsNullOrEmpty(record.Reason))
        {
            lines.Add($"原因：{record.Reason}");
        }

        if (record.Attempts > 0)
        {
            lines.Add($"已尝试补救 {record.Attempts} 次"
                      + (string.IsNullOrEmpty(record.LastError)
                          ? string.Empty
                          : $"（最近一次：{record.LastError}）"));
        }

        var problems = Problems(record);
        if (problems.Count > 0)
        {
            lines.Add("⚠ 这条记录不能直接补打：" + string.Join("；", problems));
        }

        lines.Add(string.Empty);
        if (string.Equals(stage, StagePass2Partial, StringComparison.Ordinal))
        {
            lines.Add("处理办法：第 2 趟已经打了一部分，纸叠不能再用 —— "
                      + "请取出废纸、放好白纸后点「🖨 整单重打」（两趟重来）；"
                      + "或点「✖ 作废」（按失败收尾）。");
        }
        else
        {
            lines.Add("处理办法（补打第 2 趟）：");
            lines.Add($"  1. 从出纸槽取出这批 {sheets} 张纸"
                      + (foreign > 0 ? $"（只取最上面 {sheets} 张，下面那 {foreign} 张别动）" : string.Empty)
                      + "，不改变方向、不翻面、不重排。");
            lines.Add("  2. 保持相同方向插入纸盘 2，让已打印面朝下。");
            lines.Add("  3. 点「▶ 补打第 2 趟」——程序只打第 2 趟，不会再打第 1 趟。");
            lines.Add("  ⚠ 之后若又在出纸槽里打了别的纸，先单独取出本批；"
                      + "分不清就用「🖨 整单重打」（会重新打两趟，需要白纸）。");
        }

        return string.Join("\n", lines);
    }

    private static string DescribeScale(string? mode, int percent)
    {
        var (normalizedMode, normalizedPercent) = NormalizeScale(mode, percent);
        return normalizedMode switch
        {
            ScaleActual => "实际大小（100%）",
            ScalePercent => $"自定义缩放 {normalizedPercent}%",
            _ => "调整为可打印区域大小",
        };
    }

    private static string BaseName(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        var normalized = path.Replace('\\', '/');
        var index = normalized.LastIndexOf('/');
        return index >= 0 ? normalized[(index + 1)..] : normalized;
    }

    /// <summary>生成记录号：yyyyMMdd-HHmmss-{pid 尾号}，重复就加序号（与 Python make_id 同形）。</summary>
    public static string GenerateId(IEnumerable<string>? existing = null, DateTime? now = null)
    {
        var nowDt = now ?? DateTime.Now;
        var taken = new HashSet<string>(StringComparer.Ordinal);
        if (existing is not null)
        {
            foreach (var id in existing)
            {
                if (!string.IsNullOrEmpty(id))
                {
                    taken.Add(id);
                }
            }
        }

        var pid = (Environment.ProcessId % 10000).ToString("0000", CultureInfo.InvariantCulture);
        var baseId = nowDt.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + pid;
        if (!taken.Contains(baseId))
        {
            return baseId;
        }

        for (var n = 1; n < 1000; n++)
        {
            var candidate = baseId + "-" + n.ToString(CultureInfo.InvariantCulture);
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }

        return baseId + "-" + (DateTimeOffset.Now.ToUnixTimeMilliseconds() % 1000).ToString(CultureInfo.InvariantCulture);
    }
}
