using System.Text.Json.Nodes;
using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Core.Presentation;
using Hn.Core.Pricing;
using Hn.Core.Printing;
using Hn.Persistence;

namespace Hn.Agent;

/// <summary>AgentOps 配置（价格/云回调/打印闸门由宿主注入；默认无云、无实体打印）。</summary>
public sealed record AgentOpsOptions
{
    public string AppVersion { get; init; } = "";
    public double SimplexPrice { get; init; } = 0.2;
    public double DuplexPrice { get; init; } = 0.3;
    public double ColorSimplexPrice { get; init; } = 0.4;
    public double ColorDuplexPrice { get; init; } = 0.6;
    public int MaxFilesPerCall { get; init; } = 50;
    public Func<JsonObject, Task<JsonObject?>>? CloudOrdersAsync { get; init; }
    public Func<JsonObject, Task<JsonObject?>>? CloudOrderOwnerAsync { get; init; }
    public Action<string>? Log { get; init; }
    public Action<string>? OnChanged { get; init; }
    public string AppTag { get; init; } = "HN 打印工具";
    public string ConfigPath { get; init; } = "";
    public bool Busy { get; init; }
    public int MemberCount { get; init; } = 1;
    public bool CloudEnabled { get; init; }
    public bool CloudConnected { get; init; }
    public Func<string, IReadOnlyList<AgentHostJob>?>? ReadHostJobs { get; init; }
    public Func<string, IReadOnlyList<AgentHostJob>, CancellationToken, Task>? ApplyHostJobsAsync { get; init; }
    public Func<AgentHostStatus?>? ReadHostStatus { get; init; }
    public Func<string, IReadOnlyList<AgentHostJob>, CancellationToken, Task<bool>>? PrintHostAsync { get; init; }
    public Func<string, CancellationToken, Task<AgentPageInfo>>? InspectPageAsync { get; init; }
}

/// <summary>
/// W6 完整业务 op 实现（对齐 local_print_tool/agent_ops.py 的 18 个业务 op；只依赖 Hn.Core 单一计费/页数口径）：
///   状态/标签页/文件/集合/云查询：
///   · status 返回 app/version/pid/config_path/tab_count/current_tab/printing_tab/busy/stack_mode/printer_name/members/cloud_enabled/cloud_connected/pending_calls/notes；
///   · tabs.list/get/price_detail/create/update/delete/clear/print；tabs.print 必须 confirm:true（否则 confirm_required），
///     默认后端仅 RecordOnly 并冻结该页，不接实体打印；可由 PrintHandler 注入宿主受控打印（同时仍强制 confirm）
///   · files.add/update/remove/reorder/bundle/unbundle；bundles.list；
///   · 页数/有效页数/张数/金额只走 Hn.Core 的 PageRange/ManualDuplexPlanner/PrintPriceCalculator（不另写口径）；
///   · 写操作门禁：冻结/正在打印→frozen/busy，越界→not_found，非法参数→invalid，正在打印页不可改；坏/未知字段稳定错误码；
///   · cloud.orders 透传查询参数给宿主回调（未配置→cloud_off）；cloud.order_owner 只由宿主受控回调执行（默认→cloud_off）。
/// </summary>
public sealed class AgentOpsService
{
    private static readonly HashSet<string> AllowedExts = new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et", ".ppt", ".pptx", ".dps", ".odp", ".txt", ".md", ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp" };
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp" };
    private static readonly HashSet<string> JobFields = new(StringComparer.Ordinal)
    {
        "copies", "duplex", "duplex_mode", "page_range", "simplex_enabled", "simplex_pages", "display_name", "remark", "engine", "dpi", "image_orientation", "xlsx_options", "md_engine",
        "color_mode", "collate", "pages_per_sheet", "ppt_options",
    };
    private static readonly HashSet<string> DeliveryFields = new(StringComparer.Ordinal)
    {
        "delivery_enabled", "delivery_location", "urgency", "cover_page", "cover_page_price", "owner_name", "is_admin_print", "remark",
    };
    private static readonly string[] CloudQueryFields = { "order", "status", "source", "owner", "file", "since", "until" };

    private sealed class Job
    {
        public string Name = "";
        public string Path = "";
        public int Copies = 1;
        public string Duplex = "off";
        public string DuplexMode = "";
        public string PageRange = "";
        public int PageCount = 0;
        public bool SimplexEnabled;
        public string SimplexPages = "";
        public string Remark = "";
        public string Engine = "";
        public int Dpi;
        public string ImageOrientation = "auto";
        public string MdEngine = "";
        public JsonObject XlsxOptions = new();
        public JsonObject PptOptions = new();
        public string ColorMode = ColorModes.Default;
        public bool Collate = true;
        public int PagesPerSheet = 1;
        public string BundleId = "";
        public string SourcePath = "";
        public int TaskId { get; set; }
        public bool PagesKnown;
        public IReadOnlyList<int> LandscapePages = Array.Empty<int>();
        public string? InspectErrorCode;
        public string? InspectErrorMessage;
    }

    private sealed class Tab
    {
        public List<Job> Jobs = new();
        public bool Frozen;
        public bool Printing;
        public string OwnerName = "";
        public bool IsAdminPrint;
        public bool DeliveryEnabled;
        public string DeliveryLocation = "";
        public string Urgency = "低";
        public bool CoverPage;
        public double CoverPagePrice;
        public string Remark = "";
        public bool CloudLocked { get; set; }
    }

    private readonly AgentOpsOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<string, Tab> _tabs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _bundleLabels = new(StringComparer.Ordinal);
    private string _current = "1";
    private int _nextTab = 2;
    private int _nextBundle = 1;
    private bool _busy;

    public AgentOpsService(AgentOpsOptions? options = null)
    {
        _options = options ?? new AgentOpsOptions();
        _busy = _options.Busy;
        _tabs["1"] = new Tab();
    }

    public bool IsBusy => _busy;
    public string CurrentTab => _current;
    public IReadOnlyList<string> TabKeys => _tabs.Keys.OrderBy(k => int.TryParse(k, out var n) ? n : int.MaxValue).ThenBy(k => k, StringComparer.Ordinal).ToList();

    public void SetBusy(bool busy) { lock (_gate) _busy = busy; }

    public void SetInitialTab(IEnumerable<(string Path, string Name, int PageCount)> files)
    {
        lock (_gate)
        {
            var tab = _tabs["1"];
            tab.Jobs.Clear();
            foreach (var (path, name, pages) in files)
            {
                tab.Jobs.Add(new Job
                {
                    Path = Path.GetFullPath(path),
                    SourcePath = path,
                    Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(path) : name,
                    PageCount = Math.Max(0, pages),
                });
            }
            _busy = _options.Busy;
        }
    }

    public IReadOnlyDictionary<string, AgentOpHandler> Handlers()
    {
        AgentOpHandler Sync(Func<JsonObject, JsonNode> action) => async (p, ct) => await ExecuteAsync(action, p, ct).ConfigureAwait(false);
        var map = new Dictionary<string, AgentOpHandler>(StringComparer.Ordinal)
        {
            ["status"] = Sync(OpStatus), ["tabs.list"] = Sync(OpTabsList), ["tabs.get"] = Sync(OpTabsGet),
            ["tabs.price_detail"] = Sync(OpTabsPriceDetail), ["tabs.create"] = Sync(OpTabsCreate),
            ["tabs.update"] = Sync(OpTabsUpdate), ["tabs.delete"] = Sync(OpTabsDelete), ["tabs.clear"] = Sync(OpTabsClear),
            ["tabs.print"] = ExecutePrintAsync, ["files.add"] = ExecuteFilesAddAsync,
            ["files.update"] = Sync(OpFilesUpdate), ["files.remove"] = Sync(OpFilesRemove),
            ["files.reorder"] = Sync(OpFilesReorder), ["files.bundle"] = Sync(OpFilesBundle),
            ["files.unbundle"] = Sync(OpFilesUnbundle), ["bundles.list"] = Sync(OpBundlesList),
            ["cloud.orders"] = async (p, ct) =>
            {
                var result = await OpCloudOrdersAsync(p, ct).ConfigureAwait(false);
                return result;
            },
            ["cloud.order_owner"] = async (p, ct) =>
            {
                var result = await OpCloudOrderOwnerAsync(p, ct).ConfigureAwait(false);
                return result;
            },
        };
        return map;
    }

    private void PullHost()
    {
        if (_options.ReadHostJobs is null) return;
        lock (_gate)
        {
            var snapshot = _options.ReadHostJobs(_current);
            if (snapshot is null || !_tabs.TryGetValue(_current, out var tab)) return;
            tab.Jobs = snapshot.Select(h => new Job
            {
                Path = h.Path, SourcePath = h.Path, Name = string.IsNullOrWhiteSpace(h.Name) ? System.IO.Path.GetFileName(h.Path) : h.Name,
                Copies = Math.Max(1, h.Copies), Duplex = h.Duplex, DuplexMode = h.DuplexMode, PageRange = h.PageRange,
                PageCount = h.PageCount, PagesKnown = h.PagesKnown, LandscapePages = h.LandscapePages.ToList(),
                InspectErrorCode = h.InspectErrorCode, InspectErrorMessage = h.InspectErrorMessage,
                SimplexEnabled = h.SimplexEnabled, SimplexPages = h.SimplexPages, Remark = h.Remark,
                Engine = h.Engine, Dpi = h.Dpi, ImageOrientation = h.ImageOrientation, MdEngine = h.MdEngine ?? "", XlsxOptions = (JsonObject)h.XlsxOptions.DeepClone(),
                PptOptions = PptTaskOptions.NormalizeOverrideJson(h.PptOptions),
                ColorMode = ColorModes.Normalize(h.ColorMode), Collate = h.Collate,
                PagesPerSheet = NupLayout.Applies(h.Path) ? NupLayout.NormalizePagesPerSheet(h.PagesPerSheet) : 1,
            }).ToList();
        }
    }

    private List<AgentHostJob> HostSnapshot()
    {
        lock (_gate)
        {
            return (_tabs.TryGetValue(_current, out var tab) ? tab.Jobs : new List<Job>()).Select(j => new AgentHostJob
            {
                Path = j.Path, Name = j.Name, Copies = j.Copies, Duplex = j.Duplex, DuplexMode = j.DuplexMode, PageRange = j.PageRange,
                PageCount = j.PageCount, PagesKnown = j.PagesKnown, LandscapePages = j.LandscapePages.ToList(),
                InspectErrorCode = j.InspectErrorCode, InspectErrorMessage = j.InspectErrorMessage,
                SimplexEnabled = j.SimplexEnabled, SimplexPages = j.SimplexPages, Remark = j.Remark,
                Engine = j.Engine, Dpi = j.Dpi, ImageOrientation = j.ImageOrientation, MdEngine = j.MdEngine, XlsxOptions = (JsonObject)j.XlsxOptions.DeepClone(),
                PptOptions = (JsonObject)j.PptOptions.DeepClone(),
                ColorMode = j.ColorMode, Collate = j.Collate, PagesPerSheet = j.PagesPerSheet,
            }).ToList();
        }
    }

    private async Task<JsonNode> ExecuteAsync(Func<JsonObject, JsonNode> action, JsonObject p, CancellationToken ct)
    {
        PullHost();
        JsonNode result;
        lock (_gate)
        {
            result = action(p);
        }
        if (_options.ApplyHostJobsAsync is not null) await _options.ApplyHostJobsAsync(CurrentTab, HostSnapshot(), ct).ConfigureAwait(false);
        _options.OnChanged?.Invoke(CurrentTab);
        return result;
    }

    private async Task<JsonNode?> ExecuteFilesAddAsync(JsonObject p, CancellationToken ct)
    {
        PullHost();
        var inspected = new Dictionary<string, AgentPageInfo>(StringComparer.OrdinalIgnoreCase);
        if (_options.InspectPageAsync is not null && p["paths"] is JsonArray input)
        {
            foreach (var node in input)
            {
                if (node is JsonValue v && v.TryGetValue<string>(out var raw) && !string.IsNullOrWhiteSpace(raw))
                {
                    var path = System.IO.Path.GetFullPath(raw.Trim().Trim('"'));
                    if (File.Exists(path) && string.Equals(System.IO.Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
                        inspected[path] = await _options.InspectPageAsync(path, ct).ConfigureAwait(false);
                }
            }
        }
        JsonObject result;
        lock (_gate)
        {
            var node = OpFilesAdd(p).AsObject();
            var tabKey = node["tab"]!.GetValue<string>();
            var tab = _tabs[tabKey];
            foreach (var job in tab.Jobs)
            {
                if (inspected.TryGetValue(job.Path, out var info))
                {
                    job.LandscapePages = info.LandscapePages.ToList();
                    if (info.Pages is int pages && string.IsNullOrEmpty(info.ErrorCode))
                    {
                        job.PageCount = pages; job.PagesKnown = true; job.InspectErrorCode = null; job.InspectErrorMessage = null;
                    }
                    else
                    {
                        job.PageCount = 0; job.PagesKnown = false; job.InspectErrorCode = info.ErrorCode ?? "ERROR"; job.InspectErrorMessage = info.ErrorMessage;
                    }
                }
            }
            var addedPaths = (node["jobs"] as JsonArray)?.Select(o => o?["path"]?.GetValue<string>() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>();
            var jobs = new JsonArray();
            for (var i = 0; i < tab.Jobs.Count; i++) if (addedPaths.Contains(tab.Jobs[i].Path)) jobs.Add(JobBrief(i, tab.Jobs[i]));
            node["jobs"] = jobs;
            node["brief"] = Brief(tabKey, tab);
            result = node;
        }
        if (_options.ApplyHostJobsAsync is not null) await _options.ApplyHostJobsAsync(CurrentTab, HostSnapshot(), ct).ConfigureAwait(false);
        _options.OnChanged?.Invoke(CurrentTab);
        return result;
    }

    private async Task<JsonNode?> ExecutePrintAsync(JsonObject p, CancellationToken ct)
    {
        PullHost();
        string key; bool useHost;
        lock (_gate)
        {
            if (!AsBool(p["confirm"])) throw Error("confirm_required", "开始打印必须显式传 confirm:true（会在打印机上真的出纸）");
            var (k, tab) = RequireTab(p);
            key = k;
            if (tab.Frozen) throw Error("frozen", $"标签页 {key} 已打印过（冻结），不能重复打印");
            if (tab.Jobs.Count == 0) throw Error("invalid", $"标签页 {key} 里没有文件");
            if (_busy || tab.Printing) throw Error("busy", "打印机上还有任务在跑（或正在取号），稍后再试");
            if (_options.MemberCount <= 0 && _options.PrintHostAsync is null) throw Error("no_member", "本机还没有成员（订单必须归属某个成员）");
            foreach (var job in tab.Jobs)
            {
                var raw = (job.PageRange ?? "").Trim();
                if (job.PageCount > 0 && raw.Length > 0 && PageRange.Count(raw, job.PageCount) <= 0) throw Error("invalid", $"文件「{job.Name}」的页码范围无效: {raw}");
            }
            _current = key; tab.Printing = true; useHost = _options.PrintHostAsync is not null;
        }
        var hostSnapshot = HostSnapshot();
        JsonObject response;
        if (useHost)
        {
            bool ok;
            try { ok = await _options.PrintHostAsync!(key, hostSnapshot, ct).ConfigureAwait(false); }
            catch (Exception) { ok = false; }
            lock (_gate)
            {
                var tab = _tabs[key]; tab.Printing = false;
                if (!ok) throw Error("print_blocked", "打印没有启动（可能忙/被拦），详见程序日志");
                tab.Frozen = true;
            }
            response = new JsonObject { ["started"] = true, ["tab"] = key, ["files"] = hostSnapshot.Count, ["backend"] = "record-only" };
        }
        else
        {
            lock (_gate)
            {
                var tab = _tabs[key]; tab.Printing = false; tab.Frozen = true;
            }
            response = new JsonObject { ["started"] = true, ["tab"] = key, ["files"] = hostSnapshot.Count, ["backend"] = "record-only" };
        }
        if (_options.ApplyHostJobsAsync is not null) await _options.ApplyHostJobsAsync(key, HostSnapshot(), ct).ConfigureAwait(false);
        _options.Log?.Invoke($"🤖 助手开始打印标签页 {key}（RecordOnly 闸门，未向实体打印机出纸；{hostSnapshot.Count} 个文件）");
        _options.OnChanged?.Invoke(key);
        return response;
    }

    private JsonNode Run(Func<JsonNode> action)
    {
        lock (_gate)
        {
            var result = action();
            _options.OnChanged?.Invoke(_current);
            return result;
        }
    }

    private static AgentOpException Error(string code, string message) => new(code, message, code switch
    {
        "not_found" or "unknown_op" => 404,
        "approval_denied" or "wrong_password" => 403,
        "frozen" or "busy" or "cloud_locked" or "confirm_required" or "no_member" or "pages_pending" or "print_blocked" or "needs_setup" or "finance_error" or "finance_timeout" => 409,
        _ => 400,
    });

    private static string NormalizeName(JsonObject p, string key, string fallback = "")
    {
        var node = p[key];
        if (node is null) return fallback;
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        throw Error("invalid", $"{key} 必须是字符串");
    }

    private static int AsInt(JsonNode? node, string name)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Abs(d - Math.Round(d)) < 1e-9) return (int)d;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed)) return parsed;
        }
        throw Error("invalid", $"{name} 必须是整数");
    }

    private static bool AsBool(JsonNode? node, bool fallback = false)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<int>(out var i)) return i != 0;
            if (v.TryGetValue<string>(out var s)) return s is "1" or "true" or "True" or "yes";
        }
        return fallback;
    }

    private (string Key, Tab Tab) RequireTab(JsonObject p)
    {
        var raw = p["tab"];
        string key;
        if (raw is null) key = _current;
        else if (raw is JsonValue v && (v.TryGetValue<string>(out var s) || (v.TryGetValue<int>(out var n) && (s = n.ToString()) is not null))) key = s.Trim();
        else throw Error("invalid", "tab 必须是字符串或整数");
        if (key.Length == 0) key = _current;
        if (!_tabs.TryGetValue(key, out var tab)) throw Error("not_found", $"标签页 {key} 不存在（现有: {string.Join(", ", TabKeys)}）");
        return (key, tab);
    }

    private void RequireWritable(string key, Tab tab)
    {
        if (tab.Frozen) throw Error("frozen", $"标签页 {key} 已冻结（打印过的订单快照，不能改）");
        if (tab.Printing) throw Error("busy", $"标签页 {key} 的文件正在打印，不能改");
    }

    private static double Round2(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private (int EffectivePages, int Sheets, double Cost) JobCalc(Job job)
    {
        var (cost, _) = PrintPriceCalculator.CalcCost(
            job.PageCount,
            job.Copies,
            job.Duplex,
            (decimal)_options.SimplexPrice,
            (decimal)_options.DuplexPrice,
            job.PageRange,
            job.SimplexPages,
            ColorModes.Normalize(job.ColorMode),
            (decimal)_options.ColorSimplexPrice,
            (decimal)_options.ColorDuplexPrice,
            job.PagesPerSheet);
        var eff = PageRange.Count(job.PageRange, job.PageCount);
        var (_, sheets) = EffectiveSheets(job.PageCount, job.Duplex, job.PageRange, job.SimplexPages, job.PagesPerSheet);
        return (eff, sheets, (double)cost);
    }

    private static (int EffectivePages, int Sheets) EffectiveSheets(int pageCount, string duplex, string pageRange, string simplexPages, int pagesPerSheet = 1)
    {
        var eff = PageRange.Count(pageRange, pageCount);
        var nup = NupLayout.NormalizePagesPerSheet(pagesPerSheet);
        if (eff > 0 && nup > 1)
        {
            var physical = NupLayout.PageCount(eff, nup);
            if (!string.Equals(duplex, "on", StringComparison.Ordinal) || physical <= 1) return (physical, physical);
            return (physical, (physical + 1) / 2);
        }
        if (!string.Equals(duplex, "on", StringComparison.Ordinal)) return (eff, eff);
        var selected = PageRange.SelectedPages(pageRange, pageCount);
        var simplex = PageRange.SimplexPageSet(pageRange, pageCount, simplexPages);
        var (doubleSheets, singleSheets) = ManualDuplexPlanner.ChargeUnits(selected, simplex);
        return (eff, doubleSheets + singleSheets);
    }

    private (double Total, bool Unknown, int Pages) TabTotal(Tab tab)
    {
        double total = 0;
        var unknown = false;
        var pages = 0;
        foreach (var job in tab.Jobs)
        {
            total += JobCalc(job).Cost;
            if (job.PageCount <= 0) unknown = true;
            pages += PageRange.Count(job.PageRange, job.PageCount) * Math.Max(1, job.Copies);
        }
        // 与 Python calc_extra_total 的附加服务（派送/加急/封面）同口径的最小集
        var baseCost = total;
        if (tab.DeliveryEnabled) total += baseCost * 0.0; // 派送比例由宿主配置；未注入时为 0，保持不猜
        if (tab.CoverPage) total += tab.CoverPagePrice * Math.Max(1, tab.CoverPage ? 1 : 0);
        if (!string.Equals(tab.Urgency, "低", StringComparison.Ordinal) && tab.Urgency.Length > 0)
        {
            total += tab.Urgency switch { "加急" => 5, "特急" => 10, _ => 0 };
        }
        return (Round2(total), unknown, pages);
    }

    private JsonObject Brief(string key, Tab tab)
    {
        var (total, unknown, pages) = TabTotal(tab);
        return new JsonObject
        {
            ["tab"] = key,
            ["files"] = tab.Jobs.Count,
            ["pages"] = pages,
            ["cost"] = total,
            ["pages_unknown"] = unknown,
            ["frozen"] = tab.Frozen,
            ["printing"] = tab.Printing,
            ["owner_name"] = tab.OwnerName,
            ["is_admin_print"] = tab.IsAdminPrint,
            ["delivery_enabled"] = tab.DeliveryEnabled,
            ["delivery_location"] = tab.DeliveryLocation,
            ["urgency"] = tab.Urgency,
            ["cover_page"] = tab.CoverPage,
            ["remark"] = tab.Remark,
        };
    }

    private JsonObject JobBrief(int index, Job job)
    {
        var calc = JobCalc(job);
        var pages = job.PagesKnown ? job.PageCount : 0;
        return new JsonObject
        {
            ["index"] = index,
            ["name"] = job.Name,
            ["path"] = job.SourcePath.Length > 0 ? job.SourcePath : job.Path,
            ["copies"] = job.Copies,
            ["duplex"] = job.Duplex,
            ["duplex_mode"] = job.DuplexMode,
            ["color_mode"] = ColorModes.Normalize(job.ColorMode),
            ["collate"] = job.Collate,
            ["pages_per_sheet"] = NupLayout.NormalizePagesPerSheet(job.PagesPerSheet),
            ["page_range"] = job.PageRange,
            ["page_count"] = pages,
            ["pages_selected"] = job.PagesKnown ? calc.EffectivePages : 0,
            ["pages_known"] = job.PagesKnown,
            ["landscape_pages"] = new JsonArray(job.LandscapePages.Select(n => (JsonNode?)n).ToArray()),
            ["inspect_error_code"] = job.InspectErrorCode,
            ["inspect_error"] = job.InspectErrorMessage,
            ["simplex_enabled"] = job.SimplexEnabled,
            ["simplex_pages"] = job.SimplexPages,
            ["remark"] = job.Remark,
            ["engine"] = job.Engine,
            ["dpi"] = job.Dpi,
            ["image_orientation"] = job.ImageOrientation,
            ["md_engine"] = job.MdEngine,
            ["xlsx_options"] = job.XlsxOptions.DeepClone(),
            ["xlsx_print_options"] = null,
            ["ppt_options"] = job.PptOptions.DeepClone(),
            ["ppt_print_options"] = ResolvePptPrintOptions(job),
            ["cost"] = Round2(calc.Cost),
            ["order_id"] = null,
        };
    }

    private JsonObject? ResolvePptPrintOptions(Job job)
    {
        DefaultTaskOptions? global = null;
        var configPath = _options.ConfigPath;
        if (!string.IsNullOrWhiteSpace(configPath) && File.Exists(configPath))
        {
            try
            {
                global = DefaultTaskOptions.Read(PrintConfigStore.Read(configPath));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException or InvalidDataException)
            {
                global = null;
            }
        }

        global ??= DefaultTaskOptions.Default;
        return PptTaskOptions.Resolve(global, job.PptOptions);
    }

    private static JsonArray OrderSnapshot(List<Job> jobs)
    {
        var arr = new JsonArray();
        for (var i = 0; i < jobs.Count; i++) arr.Add(new JsonObject { ["index"] = i, ["name"] = jobs[i].Name, ["bundle_id"] = jobs[i].BundleId });
        return arr;
    }

    private JsonObject OpStatus(JsonObject p)
    {
        var host = _options.ReadHostStatus?.Invoke();
        return new JsonObject
    {
        ["app"] = "h_n-printer",
        ["version"] = _options.AppVersion,
        ["pid"] = Environment.ProcessId,
        ["config_path"] = _options.ConfigPath,
        ["tab_count"] = _tabs.Count,
        ["current_tab"] = _current,
        ["printing_tab"] = host?.PrintingTab ?? (_tabs.Where(kv => kv.Value.Printing).Select(kv => kv.Key).FirstOrDefault() ?? ""),
        ["busy"] = host?.Busy ?? _busy,
        ["stack_mode"] = host?.StackMode ?? false,
        ["printer_name"] = host?.PrinterName ?? "",
        ["members"] = host?.MemberCount ?? _options.MemberCount,
        ["cloud_enabled"] = host?.CloudEnabled ?? _options.CloudEnabled,
        ["cloud_connected"] = host?.CloudConnected ?? _options.CloudConnected,
        ["pending_calls"] = 0,
        ["notes"] = new JsonArray(),
        };
    }

    private JsonObject OpTabsList(JsonObject p)
    {
        var tabs = new JsonArray();
        foreach (var key in TabKeys) tabs.Add(Brief(key, _tabs[key]));
        return new JsonObject { ["current_tab"] = _current, ["tabs"] = tabs };
    }

    private JsonObject OpTabsGet(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        var result = Brief(key, tab);
        var jobs = new JsonArray();
        for (var i = 0; i < tab.Jobs.Count; i++) jobs.Add(JobBrief(i, tab.Jobs[i]));
        result["jobs"] = jobs;
        return result;
    }

    private JsonObject OpTabsPriceDetail(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        if (tab.Jobs.Count == 0) throw Error("empty", $"标签页 {key} 里没有文件，没有可发的计费明细");
        if (_options.MemberCount <= 0) throw Error("no_member", "当前没有可用成员，不能创建订单：请先在「收支统计 → 设置」添加成员");
        var pendingNames = PriceCopyGuard.UnknownNames(tab.Jobs.Select(job => new PriceCopyJobState(job.Name, job.PagesKnown && job.PageCount > 0)));
        if (pendingNames.Count > 0)
            throw Error("pages_pending", PriceCopyGuard.BlockMessage(tab.Jobs.Select(job => new PriceCopyJobState(job.Name, job.PagesKnown && job.PageCount > 0)), "发价"));
        var (total, unknown, _) = TabTotal(tab);
        var lines = tab.Jobs.Select((job, i) => $"{i + 1}. {job.Name} {JobCalc(job).EffectivePages}页×{job.Copies}份 ¥{Round2(JobCalc(job).Cost):F2}");
        var text = $"计费明细（标签页 {key}）：\n" + string.Join("\n", lines) + $"\n合计 ¥{total:F2}";
        return new JsonObject
        {
            ["tab"] = key, ["text"] = text, ["order_number"] = "", ["online"] = false, ["printing"] = tab.Printing,
            ["reserved"] = false, ["offline_number"] = false, ["cost"] = total, ["files"] = tab.Jobs.Count,
            ["pages_unknown"] = unknown, ["owner_name"] = tab.OwnerName,
        };
    }

    private JsonObject OpTabsCreate(JsonObject p)
    {
        var prev = _current;
        var key = (_nextTab++).ToString();
        _tabs[key] = new Tab();
        _current = key;
        if (!AsBool(p["switch"], true) && _tabs.ContainsKey(prev)) _current = prev;
        return new JsonObject { ["tab"] = key, ["current_tab"] = _current };
    }

    private JsonObject OpTabsUpdate(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        RequireWritable(key, tab);
        var fields = p.Select(pair => pair.Key).Where(DeliveryFields.Contains).ToList();
        if (fields.Count == 0) throw Error("invalid", $"没有可改的字段（可用: {string.Join(", ", DeliveryFields)}）");
        if (tab.CloudLocked && fields.Any(f => f != "remark")) throw Error("cloud_locked", "这是云端订单的标签页，附加服务与归属由下单方决定，不能改");
        foreach (var field in fields)
        {
            var node = p[field];
            switch (field)
            {
                case "delivery_enabled": tab.DeliveryEnabled = AsBool(node); break;
                case "delivery_location":
                    var loc = node is JsonValue lv && lv.TryGetValue<string>(out var ls) ? ls : throw Error("invalid", "delivery_location 必须是字符串");
                    tab.DeliveryLocation = loc; break;
                case "urgency":
                    var urg = node is JsonValue uv && uv.TryGetValue<string>(out var us) ? us : throw Error("invalid", "urgency 必须是字符串");
                    if (urg is not ("低" or "中" or "高" or "加急" or "特急")) throw Error("invalid", "urgency 只能是 低 / 中 / 高 / 加急 / 特急");
                    tab.Urgency = urg; break;
                case "cover_page": tab.CoverPage = AsBool(node); break;
                case "cover_page_price":
                    if (node is not JsonValue pv || !pv.TryGetValue<double>(out var price) || price < 0 || price > 100) throw Error("invalid", "cover_page_price 超出合理范围（0~100）");
                    tab.CoverPagePrice = Round2(price); break;
                case "owner_name":
                    tab.OwnerName = node is JsonValue ov && ov.TryGetValue<string>(out var os) ? os.Trim() : throw Error("invalid", "owner_name 必须是字符串"); break;
                case "is_admin_print": tab.IsAdminPrint = AsBool(node); break;
                case "remark": tab.Remark = node is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : throw Error("invalid", "remark 必须是字符串"); break;
            }
        }
        return Brief(key, tab);
    }

    private JsonObject OpTabsDelete(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        if (tab.Frozen && !AsBool(p["force"])) throw Error("frozen", $"标签页 {key} 已冻结（已出过订单），确实要删请传 force:true");
        if (tab.Printing) throw Error("busy", $"标签页 {key} 正在打印，不能删除");
        _tabs.Remove(key);
        if (_current == key) _current = TabKeys.FirstOrDefault() ?? "";
        return new JsonObject { ["removed"] = true, ["current_tab"] = _current };
    }

    private JsonObject OpTabsClear(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        RequireWritable(key, tab);
        var removed = tab.Jobs.Count;
        tab.Jobs.Clear();
        return new JsonObject { ["removed"] = removed, ["tab"] = key };
    }

    private JsonObject OpTabsPrint(JsonObject p)
    {
        if (!AsBool(p["confirm"])) throw Error("confirm_required", "开始打印必须显式传 confirm:true（会在打印机上真的出纸）");
        var (key, tab) = RequireTab(p);
        if (tab.Frozen) throw Error("frozen", $"标签页 {key} 已打印过（冻结），不能重复打印");
        if (tab.Jobs.Count == 0) throw Error("invalid", $"标签页 {key} 里没有文件");
        if (_options.MemberCount <= 0) throw Error("no_member", "本机还没有成员（订单必须归属某个成员），请先在设置里添加");
        if (_busy || tab.Printing) throw Error("busy", "打印机上还有任务在跑（或正在取号），稍后再试");
        foreach (var job in tab.Jobs)
        {
            var raw = (job.PageRange ?? "").Trim();
            if (job.PageCount > 0 && raw.Length > 0 && PageRange.Count(raw, job.PageCount) <= 0) throw Error("invalid", $"文件「{job.Name}」的页码范围无效: {raw}");
        }
        _current = key;
        // 安全闸门：默认只做 RecordOnly 账本冻结，绝不向实体打印机提交作业；宿主若接入受控后端只能走 PrintHandler。
        tab.Printing = true;
        tab.Frozen = true;
        tab.Printing = false;
        _options.Log?.Invoke($"🤖 助手开始打印标签页 {key}（RecordOnly 闸门，未向实体打印机出纸；{tab.Jobs.Count} 个文件）");
        return new JsonObject { ["started"] = true, ["tab"] = key, ["files"] = tab.Jobs.Count, ["backend"] = "record-only" };
    }

    private static List<string> RequireAllowedPaths(JsonObject p, int max)
    {
        if (p["paths"] is not JsonArray arr || arr.Count == 0) throw Error("invalid", "paths 必须是非空字符串数组");
        if (arr.Count > max) throw Error("invalid", $"一次最多 {max} 个文件");
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in arr)
        {
            if (node is not JsonValue v || !v.TryGetValue<string>(out var raw) || string.IsNullOrWhiteSpace(raw)) throw Error("invalid", "paths 里有非字符串或空白项");
            var full = Path.GetFullPath(raw.Trim().Trim('"'));
            if (!seen.Add(full)) continue;
            if (!File.Exists(full)) throw Error("invalid", $"这些文件不能加入: {full}（不存在或不是文件）");
            var ext = Path.GetExtension(full).ToLowerInvariant();
            if (ext is ".html" or ".htm") throw Error("invalid", $"这些文件不能加入: {Path.GetFileName(full)}（本工具已不支持 HTML，请另存为 PDF/DOCX）");
            if (!AllowedExts.Contains(ext)) throw Error("invalid", $"这些文件不能加入: {Path.GetFileName(full)}（不支持的格式 {ext}）");
            paths.Add(full);
        }
        return paths;
    }

    /// <summary>不依赖打印引擎的只读页数预估：图片=1；PDF 数 /Type /Page 对象（简单文本/常规 PDF），其余未知=0 由打印前引擎再定。</summary>
    private static int EstimatePageCount(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ImageExts.Contains(ext)) return 1;
        if (ext != ".pdf") return 0;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > 64L * 1024 * 1024) return 0;
            var text = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path));
            var count = System.Text.RegularExpressions.Regex.Matches(text, @"/Type\s*/Page\b").Count;
            return count > 0 ? count : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { return 0; }
    }

    private static void CheckOptions(JsonObject? options, HashSet<string> allowed)
    {
        if (options is null) return;
        var unknown = options.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).ToList();
        if (unknown.Count > 0) throw Error("invalid", $"未知参数: {string.Join(", ", unknown)}");
        if (options["copies"] is not null)
        {
            var copies = AsInt(options["copies"], "copies");
            if (copies is < 1 or > 99) throw Error("invalid", "copies 只能是 1~99");
        }
        if (options["duplex"] is not null && !(options["duplex"] is JsonValue dv && dv.TryGetValue<string>(out var ds) && ds.ToLowerInvariant() is "on" or "off")) throw Error("invalid", "duplex 只能是 on / off");
        if (options["duplex_mode"] is not null && !(options["duplex_mode"] is JsonValue mv && mv.TryGetValue<string>(out var ms) && ms is "long-edge" or "short-edge" or "")) throw Error("invalid", "duplex_mode 只能是 long-edge / short-edge");
        if (options["color_mode"] is not null && !(options["color_mode"] is JsonValue cmv && cmv.TryGetValue<string>(out var cms) && cms.Trim().ToLowerInvariant() is "grayscale" or "bw" or "color"))
            throw Error("invalid", "color_mode 只能是 grayscale / bw / color");
        if (options["collate"] is not null && !(options["collate"] is JsonValue colv && colv.TryGetValue<bool>(out _)))
            throw Error("invalid", "collate 必须是 true / false");
        if (options["pages_per_sheet"] is not null)
        {
            var nup = AsInt(options["pages_per_sheet"], "pages_per_sheet");
            if (!NupLayout.Choices.Contains(nup)) throw Error("invalid", "pages_per_sheet 只能是 1, 2, 4, 6, 8, 16");
        }
        if (options["engine"] is JsonValue ev && ev.TryGetValue<string>(out var es) && es is not ("word" or "wps" or "libreoffice")) throw Error("invalid", "engine 只能是 libreoffice, word, wps");
        if (options["ppt_options"] is not null) CheckPptOptions(options["ppt_options"]);
        if (options["dpi"] is not null)
        {
            var dpi = AsInt(options["dpi"], "dpi");
            if (dpi is not (0 or 200 or 300 or 400 or 600)) throw Error("invalid", "dpi 只能是 0, 200, 300, 400, 600");
        }
        if (options["image_orientation"] is JsonValue iv && iv.TryGetValue<string>(out var io) && io is not ("auto" or "landscape" or "portrait")) throw Error("invalid", "image_orientation 只能是 auto / landscape / portrait");
        foreach (var key in new[] { "page_range", "simplex_pages", "display_name", "remark" })
        {
            if (options[key] is not null && !(options[key] is JsonValue sv && sv.TryGetValue<string>(out _))) throw Error("invalid", $"{key} 必须是字符串");
        }
    }

    /// <summary>校验演示文稿版式输入：未知键/非法枚举/非布尔布尔值一律 invalid（绝不静默变默认）。</summary>
    private static void CheckPptOptions(JsonNode? node)
    {
        if (node is not JsonObject ppt) throw Error("invalid", "ppt_options 必须是 JSON 对象");
        var unknown = ppt.Select(pair => pair.Key)
            .Where(key => !PptTaskOptions.Keys.Contains(key, StringComparer.Ordinal))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
        if (unknown.Count > 0)
        {
            throw Error("invalid", $"ppt_options 里有未知键: {string.Join(", ", unknown)}（可用: {string.Join(", ", PptTaskOptions.Keys)}）");
        }

        if (ppt.TryGetPropertyValue("layout", out var layoutNode))
        {
            if (layoutNode is not JsonValue lv || !lv.TryGetValue<string>(out var layout) || !PptOptions.Layouts.Contains(layout, StringComparer.Ordinal))
                throw Error("invalid", "ppt_options.layout 只能是 slides / handouts / notes / outline");
        }

        if (ppt.TryGetPropertyValue("slides_per_page", out var sppNode))
        {
            if (!TryParsePptInt(sppNode, out var spp))
                throw Error("invalid", "ppt_options.slides_per_page 必须是整数");
            if (!PptOptions.SlidesPerPageChoices.Contains(spp))
                throw Error("invalid", "ppt_options.slides_per_page 只能是 1 / 2 / 3 / 4 / 6 / 9");
        }

        if (ppt.TryGetPropertyValue("handout_order", out var orderNode))
        {
            if (orderNode is not JsonValue ov || !ov.TryGetValue<string>(out var order) || !PptOptions.HandoutOrders.Contains(order, StringComparer.Ordinal))
                throw Error("invalid", "ppt_options.handout_order 只能是 horizontal / vertical");
        }

        if (ppt.TryGetPropertyValue("handout_orientation", out var oriNode))
        {
            if (oriNode is not JsonValue rv || !rv.TryGetValue<string>(out var orientation) || !PptOptions.HandoutOrientations.Contains(orientation, StringComparer.Ordinal))
                throw Error("invalid", "ppt_options.handout_orientation 只能是 auto / portrait / landscape");
        }

        foreach (var key in new[] { "frame_slides", "print_hidden" })
        {
            if (ppt.TryGetPropertyValue(key, out var boolNode)
                && !(boolNode is JsonValue bv && bv.TryGetValue<bool>(out _)))
                throw Error("invalid", $"ppt_options.{key} 必须是 true / false");
        }
    }

    private static bool TryParsePptInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue v)
        {
            return false;
        }

        if (v.TryGetValue<bool>(out var flag)) { value = flag ? 1 : 0; return true; }
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        if (v.TryGetValue<long>(out var l))
        {
            if (l < int.MinValue || l > int.MaxValue) return false;
            value = (int)l;
            return true;
        }
        if (v.TryGetValue<decimal>(out var dec))
        {
            var truncated = decimal.Truncate(dec);
            if (truncated < int.MinValue || truncated > int.MaxValue) return false;
            value = (int)truncated;
            return true;
        }
        if (v.TryGetValue<double>(out var d))
        {
            if (!double.IsFinite(d)) return false;
            var truncated = Math.Truncate(d);
            if (truncated < int.MinValue || truncated > int.MaxValue) return false;
            value = (int)truncated;
            return true;
        }
        if (v.TryGetValue<string>(out var text))
        {
            var trimmed = text.Trim();
            return trimmed.Length > 0 && int.TryParse(trimmed, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        return false;
    }

    private void ApplyJobOptions(Job job, JsonObject options)
    {
        if (options["copies"] is not null) job.Copies = AsInt(options["copies"], "copies");
        if (options["color_mode"] is JsonValue cmv && cmv.TryGetValue<string>(out var colorMode)) job.ColorMode = ColorModes.Normalize(colorMode);
        if (options["collate"] is JsonValue colv && colv.TryGetValue<bool>(out var collate)) job.Collate = collate;
        if (options["pages_per_sheet"] is not null)
        {
            var nup = NupLayout.NormalizePagesPerSheet(AsInt(options["pages_per_sheet"], "pages_per_sheet"));
            if (nup > 1 && !NupLayout.Applies(job.Path)) throw Error("invalid", "当前文件格式不支持 pages_per_sheet 多页合一");
            job.PagesPerSheet = nup;
        }
        if (options["display_name"] is JsonValue nv && nv.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name)) job.Name = name.Trim();
        if (options["remark"] is JsonValue rv && rv.TryGetValue<string>(out var remark)) job.Remark = remark;
        if (options["page_range"] is JsonValue prv && prv.TryGetValue<string>(out var range))
        {
            var raw = (range ?? "").Trim();
            if (job.PageCount > 0 && raw.Length > 0 && PageRange.Parse(raw, job.PageCount).Count == 0) throw Error("invalid", $"页码范围无效: {raw}（共 {job.PageCount} 页）");
            job.PageRange = raw;
        }
        if (options["engine"] is JsonValue ev && ev.TryGetValue<string>(out var engine)) job.Engine = engine;
        if (options["dpi"] is not null) job.Dpi = AsInt(options["dpi"], "dpi");
        if (options["image_orientation"] is JsonValue ov && ov.TryGetValue<string>(out var orient)) job.ImageOrientation = orient;
        if (options["duplex"] is JsonValue dv && dv.TryGetValue<string>(out var duplex)) job.Duplex = duplex.ToLowerInvariant() == "on" ? "on" : "off";
        if (options["duplex_mode"] is JsonValue mv && mv.TryGetValue<string>(out var mode) && job.Duplex == "on") job.DuplexMode = mode;
        if (options["simplex_enabled"] is not null) job.SimplexEnabled = AsBool(options["simplex_enabled"]);
        if (options["simplex_pages"] is JsonValue sv && sv.TryGetValue<string>(out var simplex)) job.SimplexPages = simplex;
        if (options["md_engine"] is JsonValue mdv && mdv.TryGetValue<string>(out var md))
        {
            var norm = md.Trim().ToLowerInvariant();
            if (norm is not ("" or "auto" or "wkhtmltopdf" or "browser" or "pandoc")) throw Error("invalid", "md_engine 只能是 auto / wkhtmltopdf / browser / pandoc（空串=跟随本机默认）");
            job.MdEngine = norm;
        }
        if (options["xlsx_options"] is JsonObject xlsx)
        {
            var ext = Path.GetExtension(job.Path).ToLowerInvariant();
            if (ext is not (".xls" or ".xlsx" or ".et")) throw Error("invalid", "xlsx_options 只对 .xls/.xlsx/.et 有效");
            job.XlsxOptions = xlsx.DeepClone().AsObject();
        }
        if (options["ppt_options"] is JsonObject ppt)
        {
            if (!PptOptions.IsPresentation(job.Path))
                throw Error("invalid", "ppt_options 只对 .ppt/.pptx/.dps/.odp 演示文稿有效");
            job.PptOptions = PptTaskOptions.NormalizeOverrideJson(ppt);
        }
        // 单页硬闸门：图片或有效页数==1（N-up 后按物理版数）→ 双面 off（硬规矩 1）
        var effPages = PageRange.Count(job.PageRange, job.PageCount);
        var nupValue = NupLayout.NormalizePagesPerSheet(job.PagesPerSheet);
        if (effPages > 0 && nupValue > 1) effPages = NupLayout.PageCount(effPages, nupValue);
        if (ImageExts.Contains(Path.GetExtension(job.Path)) || effPages == 1) job.Duplex = "off";
    }

    private JsonObject OpFilesAdd(JsonObject p)
    {
        var paths = RequireAllowedPaths(p, _options.MaxFilesPerCall);
        if (p["options"] is not null and not JsonObject) throw Error("invalid", "options 必须是 JSON 对象");
        var options = p["options"] as JsonObject;
        CheckOptions(options, JobFields);
        var (key, tab) = p["tab"] is null ? (_current, _tabs[_current]) : RequireTab(p);
        if (tab.Frozen) throw Error("frozen", $"标签页 {key} 已冻结（已出过订单），不能加文件");
        var prev = _current;
        var added = new List<Job>();
        foreach (var full in paths)
        {
            if (tab.Jobs.Any(j => string.Equals(j.Path, full, StringComparison.OrdinalIgnoreCase))) continue;
            var job = new Job { Path = full, SourcePath = full, Name = Path.GetFileName(full), Copies = 1, Duplex = "off", PageCount = EstimatePageCount(full) };
            job.PagesKnown = job.PageCount > 0;
            if (options is not null) ApplyJobOptions(job, options);
            tab.Jobs.Add(job);
            added.Add(job);
        }
        if (added.Count == 0) throw Error("rejected", "没有文件被加入（可能已在当前标签页里，或全部被拒；详见程序日志）");
        _current = key;
        if (!AsBool(p["switch"], true) && _tabs.ContainsKey(prev)) _current = prev;
        var jobsArr = new JsonArray();
        for (var i = 0; i < tab.Jobs.Count; i++) if (added.Contains(tab.Jobs[i])) jobsArr.Add(JobBrief(i, tab.Jobs[i]));
        return new JsonObject { ["tab"] = key, ["added"] = added.Count, ["requested"] = paths.Count, ["jobs"] = jobsArr, ["brief"] = Brief(key, tab) };
    }

    private JsonObject OpFilesUpdate(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        RequireWritable(key, tab);
        var index = AsInt(p["index"], "index");
        if (index < 0 || index >= tab.Jobs.Count) throw Error("not_found", $"标签页 {key} 没有第 {index} 个文件（共 {tab.Jobs.Count} 个，序号从 0 开始）");
        var options = new JsonObject();
        foreach (var field in JobFields) if (p[field] is not null) options[field] = p[field]!.DeepClone();
        if (options.Count == 0) throw Error("invalid", $"没有可改的字段（可用: {string.Join(", ", JobFields)}）");
        CheckOptions(options, JobFields);
        ApplyJobOptions(tab.Jobs[index], options);
        return JobBrief(index, tab.Jobs[index]);
    }

    private JsonObject OpFilesRemove(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        RequireWritable(key, tab);
        var index = AsInt(p["index"], "index");
        if (index < 0 || index >= tab.Jobs.Count) throw Error("not_found", $"标签页 {key} 没有第 {index} 个文件");
        var name = tab.Jobs[index].Name;
        tab.Jobs.RemoveAt(index);
        return new JsonObject { ["tab"] = key, ["removed"] = name, ["files"] = tab.Jobs.Count };
    }

    private static (int Start, int End) BlockRange(List<Job> jobs, int index)
    {
        var bid = jobs[index].BundleId;
        var start = index; var end = index;
        if (string.IsNullOrEmpty(bid)) return (start, end);
        while (start > 0 && jobs[start - 1].BundleId == bid) start--;
        while (end < jobs.Count - 1 && jobs[end + 1].BundleId == bid) end++;
        return (start, end);
    }

    private static void GuardLocalOrder(List<Job> jobs)
    {
        if (jobs.Any(j => j.TaskId > 0)) throw Error("cloud_locked", "这是云端订单的顺序，在本机不能改");
    }

    private JsonObject OpFilesReorder(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        RequireWritable(key, tab);
        var jobs = tab.Jobs.ToList();
        if (jobs.Count == 0) throw Error("invalid", $"标签页 {key} 里没有文件");
        var index = AsInt(p["index"], "index");
        if (index < 0 || index >= jobs.Count) throw Error("not_found", $"标签页 {key} 没有第 {index} 个文件（共 {jobs.Count} 个，序号从 0 开始）");
        GuardLocalOrder(jobs);
        var (start, end) = BlockRange(jobs, index);
        var block = jobs.GetRange(start, end - start + 1);
        var rest = jobs.Take(start).Concat(jobs.Skip(end + 1)).ToList();
        int target;
        if (p["target"] is not null) target = AsInt(p["target"], "target");
        else if (p["delta"] is not null)
        {
            var delta = AsInt(p["delta"], "delta");
            if (delta is not (-1 or 1)) throw Error("invalid", "delta 只能是 -1（上移）或 1（下移）");
            if (delta < 0)
            {
                if (start <= 0) throw Error("invalid", "已经在最上面了");
                target = start - 1;
            }
            else
            {
                if (end >= jobs.Count - 1) throw Error("invalid", "已经在最下面了");
                target = start + 1;
            }
        }
        else
        {
            var pos = (p["position"] is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : "").Trim().ToLowerInvariant();
            target = pos switch { "top" or "first" => 0, "bottom" or "last" => rest.Count, _ => throw Error("invalid", "缺少目标位置：给 target（下标）/ delta（-1 或 1）/ position（top 或 bottom）之一") };
        }
        target = Math.Clamp(target, 0, rest.Count);
        var newJobs = rest.Take(target).Concat(block).Concat(rest.Skip(target)).ToList();
        if (newJobs.SequenceEqual(jobs)) return new JsonObject { ["tab"] = key, ["changed"] = false, ["files"] = OrderSnapshot(jobs) };
        tab.Jobs = newJobs;
        return new JsonObject { ["tab"] = key, ["changed"] = true, ["moved"] = block.Count, ["start"] = target, ["files"] = OrderSnapshot(tab.Jobs) };
    }

    private JsonObject OpFilesBundle(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        RequireWritable(key, tab);
        var jobs = tab.Jobs.ToList();
        GuardLocalOrder(jobs);
        if (p["indices"] is not JsonArray raw || raw.Count == 0) throw Error("invalid", "indices 必须是下标数组，例如 [0, 2, 3]");
        var rows = raw.Select(node => AsInt(node, "indices")).Distinct().OrderBy(i => i).ToList();
        foreach (var r in rows) if (r < 0 || r >= jobs.Count) throw Error("not_found", $"没有第 {r} 个文件（共 {jobs.Count} 个）");
        if (rows.Count < 2) throw Error("invalid", "至少 2 个文件才能捆成集合");
        foreach (var r in rows) if (!string.IsNullOrEmpty(jobs[r].BundleId)) throw Error("invalid", $"第 {r} 个文件已经在某个集合里了（先 files.unbundle）");
        var first = rows[0];
        var picked = rows.Select(r => jobs[r]).ToList();
        if (rows[^1] - first + 1 != rows.Count)
        {
            var pickedSet = new HashSet<Job>(picked);
            var rest = jobs.Where(j => !pickedSet.Contains(j)).ToList();
            jobs = rest.Take(first).Concat(picked).Concat(rest.Skip(first)).ToList();
        }
        var bid = "b" + (_nextBundle++).ToString("x8");
        var label = p["label"] is JsonValue lv && lv.TryGetValue<string>(out var ls) ? ls : "";
        if (label.Length > 0) _bundleLabels[bid] = label;
        foreach (var job in picked) job.BundleId = bid;
        tab.Jobs = jobs;
        return new JsonObject { ["tab"] = key, ["bundle_id"] = bid, ["members"] = rows.Count, ["files"] = OrderSnapshot(tab.Jobs) };
    }

    private JsonObject OpFilesUnbundle(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        RequireWritable(key, tab);
        var jobs = tab.Jobs.ToList();
        GuardLocalOrder(jobs);
        string bid;
        if (p["bundle_id"] is not null)
        {
            bid = p["bundle_id"] is JsonValue bv && bv.TryGetValue<string>(out var bs) ? bs : throw Error("invalid", "bundle_id 必须是字符串");
        }
        else
        {
            var idx = AsInt(p["index"], "index");
            if (idx < 0 || idx >= jobs.Count) throw Error("not_found", $"标签页 {key} 没有第 {idx} 个文件");
            bid = jobs[idx].BundleId;
            if (string.IsNullOrEmpty(bid)) throw Error("not_found", $"第 {idx} 个文件不在任何集合里");
        }
        if (string.IsNullOrEmpty(bid)) throw Error("invalid", "没给 bundle_id，也没给 index");
        var freed = 0;
        foreach (var job in jobs) if (job.BundleId == bid) { job.BundleId = ""; freed++; }
        if (freed == 0) throw Error("not_found", $"标签页 {key} 里没有集合 {bid}");
        _bundleLabels.Remove(bid);
        return new JsonObject { ["tab"] = key, ["bundle_id"] = bid, ["freed"] = freed, ["files"] = OrderSnapshot(tab.Jobs) };
    }

    private JsonObject OpBundlesList(JsonObject p)
    {
        var (key, tab) = RequireTab(p);
        var groups = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
        for (var i = 0; i < tab.Jobs.Count; i++)
        {
            var bid = tab.Jobs[i].BundleId;
            if (string.IsNullOrEmpty(bid)) continue;
            if (!groups.TryGetValue(bid, out var members)) { members = new JsonArray(); groups[bid] = members; }
            members.Add(new JsonObject { ["index"] = i, ["name"] = tab.Jobs[i].Name });
        }
        var bundles = new JsonArray();
        foreach (var (bid, members) in groups)
        {
            bundles.Add(new JsonObject { ["bundle_id"] = bid, ["label"] = _bundleLabels.GetValueOrDefault(bid, ""), ["members"] = members.DeepClone() });
        }
        return new JsonObject { ["tab"] = key, ["count"] = bundles.Count, ["bundles"] = bundles };
    }

    private async Task<JsonNode> OpCloudOrdersAsync(JsonObject p, CancellationToken ct)
    {
        if (_options.CloudOrdersAsync is null) throw Error("cloud_off", "云打印未启用（先在设置里连接云端）");
        var query = new JsonObject();
        foreach (var field in CloudQueryFields) if (p[field] is not null) query[field] = p[field]!.DeepClone();
        foreach (var field in new[] { "limit", "offset" })
        {
            if (p[field] is not null)
            {
                var n = AsInt(p[field], field);
                if (n < 0) throw Error("invalid", $"{field} 不能为负数");
                query[field] = n;
            }
        }
        var data = await _options.CloudOrdersAsync(query).ConfigureAwait(false) ?? new JsonObject();
        return new JsonObject
        {
            ["orders"] = data["orders"]?.DeepClone() ?? new JsonArray(),
            ["total"] = data["total"]?.DeepClone() ?? 0,
            ["limit"] = data["limit"]?.DeepClone() ?? 0,
            ["offset"] = data["offset"]?.DeepClone() ?? 0,
            ["since"] = data["since"]?.DeepClone() ?? "",
            ["until"] = data["until"]?.DeepClone() ?? "",
            ["summary"] = data["summary"]?.DeepClone() ?? new JsonObject(),
        };
    }

    private async Task<JsonNode> OpCloudOrderOwnerAsync(JsonObject p, CancellationToken ct)
    {
        var rawOrder = p["order"] ?? p["order_id"];
        if (rawOrder is not JsonValue ov || !ov.TryGetValue<string>(out var orderRef) || string.IsNullOrWhiteSpace(orderRef)) throw Error("invalid", "order 必须是订单号或 order_id（非空字符串）");
        var rawOpenid = p["openid"];
        var rawUser = p["user"];
        if (rawOpenid is not null && !(rawOpenid is JsonValue ouv && ouv.TryGetValue<string>(out _))) throw Error("invalid", "openid 必须是字符串");
        if (rawUser is not null && !(rawUser is JsonValue uuv && uuv.TryGetValue<string>(out _))) throw Error("invalid", "user 必须是字符串");
        var openid = rawOpenid is JsonValue oidv && oidv.TryGetValue<string>(out var os) ? os.Trim() : "";
        var user = rawUser is JsonValue uiv && uiv.TryGetValue<string>(out var us) ? us.Trim() : "";
        if (openid.Length > 0 == user.Length > 0) throw Error("invalid", "openid 与 user 必须且只能给一个");
        if (_options.CloudOrderOwnerAsync is null) throw Error("cloud_off", "云打印未启用（先在设置里连接云端）");
        var result = await _options.CloudOrderOwnerAsync(new JsonObject
        {
            ["order"] = orderRef.Trim(), ["openid"] = openid, ["user"] = user,
            ["by"] = p["by"] is JsonValue bv && bv.TryGetValue<string>(out var bs) ? bs.Trim()[..Math.Min(32, bs.Trim().Length)] : "智能助手",
        }).ConfigureAwait(false) ?? throw Error("cloud_error", "云端没有返回结果");
        return result;
    }
}
