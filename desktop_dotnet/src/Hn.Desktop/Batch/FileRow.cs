using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Hn.Core.Pricing;
using Hn.Desktop.Engine;
using PageRangeCore = Hn.Core.Pages.PageRange;

namespace Hn.Desktop.Batch;

/// <summary>
/// 文件列表的一行（不解析 PDF 本体；页数来自引擎 <c>pdf.inspect</c>）。
///
/// 诚实口径：
///   · 页数 = 引擎 <c>pdf.inspect</c> 的返回值；读到之前/读取失败时显式标「未接入（D2）」/ 行内中文错误，
///     绝不显示 0 或假数字；
///   · 用户手填过页数的行（<see cref="PagesManualOverride"/>）不被后续 inspect 覆盖（显示值保留手填），
///     但引擎真实返回值另存 <see cref="PagesFromInspect"/>，互不混淆；
///   · 横幅页号（<see cref="LandscapePages"/>）来自引擎，行内提示「含 N 页横向（3,4）」；
///   · 页码范围只做格式/越界提示，行内标红，不弹窗阻塞；
///   · 真正的页序一律由引擎 <c>plan.duplex</c> 算，本类不参与。
/// </summary>
public sealed class FileRow : INotifyPropertyChanged
{
    private static readonly Regex RangeTokenPattern = new(@"^[0-9]+(?:-[0-9]+)?$", RegexOptions.Compiled);

    private string _pageCountText = string.Empty;
    private string _copiesText = "1";
    private string _pageRange = string.Empty;
    private bool _firstPageSimplex;
    private string _simplexPages = "";

    private int? _pagesFromInspect;
    private IReadOnlyList<int> _landscapePages = Array.Empty<int>();
    private string? _inspectErrorCode;
    private string? _inspectErrorMessage;
    private bool _pagesManualOverride;
    private bool _suppressManualOverride;
    private decimal _simplexPrice = 0.2m;
    private decimal _duplexPrice = 0.3m;
    private string _agentDuplex = "off";
    private string _agentDuplexMode = "";
    private string _agentRemark = "";
    private string _agentEngine = "";
    private int _agentDpi;
    private string _agentImageOrientation = "auto";
    private string _agentMdEngine = "";
    private string _agentXlsxOptionsJson = "{}";
    private bool _blankTailExclude;
    private string _bundleId = "";
    private string _remedyPending = "";
    private List<string> _missingFonts = new();

    public FileRow(string path, string? stagedPath = null)
    {
        Path = path ?? string.Empty;
        StagedPath = string.IsNullOrWhiteSpace(stagedPath) ? Path : stagedPath;
        Label = string.IsNullOrWhiteSpace(Path) ? "(未命名)": System.IO.Path.GetFileName(Path);
        Revalidate();
    }

    /// <summary>完整路径（只用于显示/去重/送引擎，不读取文件内容）。</summary>
    public string Path { get; }

    // W6 Agent 双向同步：主窗口/行编辑可直接改这些字段，下一次 Agent op 前会拉取同一份值。
    // 同时作为主窗口右侧参数面板的绑定源（改值即刷新表格里的单/双面、方向与费用）。
    public string AgentDuplex
    {
        get => _agentDuplex;
        set
        {
            if (_agentDuplex == value) return;
            _agentDuplex = value ?? "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectiveDuplex));
            OnPropertyChanged(nameof(DuplexDisplay));
            OnPropertyChanged(nameof(CostValue));
            OnPropertyChanged(nameof(CostText));
        }
    }

    public string AgentDuplexMode
    {
        get => _agentDuplexMode;
        set
        {
            if (_agentDuplexMode == value) return;
            _agentDuplexMode = value ?? "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(DuplexDisplay));
        }
    }

    public string AgentRemark
    {
        get => _agentRemark;
        set
        {
            if (_agentRemark == value) return;
            _agentRemark = value ?? "";
            OnPropertyChanged();
        }
    }

    public string AgentEngine
    {
        get => _agentEngine;
        set
        {
            if (_agentEngine == value) return;
            _agentEngine = value ?? "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(EngineText));
        }
    }

    public int AgentDpi
    {
        get => _agentDpi;
        set
        {
            if (_agentDpi == value) return;
            _agentDpi = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DpiText));
        }
    }

    public string AgentImageOrientation
    {
        get => _agentImageOrientation;
        set
        {
            if (_agentImageOrientation == value) return;
            _agentImageOrientation = value ?? "auto";
            OnPropertyChanged();
        }
    }

    public string AgentMdEngine
    {
        get => _agentMdEngine;
        set
        {
            if (_agentMdEngine == value) return;
            _agentMdEngine = value ?? "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(EngineText));
        }
    }

    public string AgentXlsxOptionsJson
    {
        get => _agentXlsxOptionsJson;
        set
        {
            if (_agentXlsxOptionsJson == value) return;
            _agentXlsxOptionsJson = value ?? "{}";
            OnPropertyChanged();
        }
    }

    /// <summary>排除末尾空白页（每文件开关；主窗口参数面板绑定）。</summary>
    public bool BlankTailExclude
    {
        get => _blankTailExclude;
        set
        {
            if (_blankTailExclude == value) return;
            _blankTailExclude = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CostValue));
            OnPropertyChanged(nameof(CostText));
        }
    }

    /// <summary>捆绑集合分组标识（右键「捆绑成集合」写入；空 = 未捆绑）。</summary>
    public string BundleId
    {
        get => _bundleId;
        set
        {
            if (_bundleId == value) return;
            _bundleId = value ?? "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(BundleDisplay));
        }
    }

    public string BundleDisplay => BundleId.Length > 0 ? "[合]": "";

    /// <summary>半成品补救台账记录 ID（硬规矩 13：非空时禁止普通「开始打印」重打该文件，须在半成品补救窗处理）。</summary>
    public string RemedyPending
    {
        get => _remedyPending;
        set
        {
            var normalized = (value ?? "").Trim();
            if (_remedyPending == normalized) return;
            _remedyPending = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasRemedyPending));
            OnPropertyChanged(nameof(RemedyBadge));
        }
    }

    public bool HasRemedyPending => _remedyPending.Length > 0;

    public string RemedyBadge => _remedyPending.Length > 0 ? "[待补救]" : "";

    /// <summary>该文件检查出的缺失/未嵌入字体名（来自 PdfFontInspector，不含系统常见内置字体）。</summary>
    public IReadOnlyList<string> MissingFonts => _missingFonts;

    public bool HasMissingFonts => _missingFonts.Count > 0;

    public string MissingFontBadge => _missingFonts.Count > 0 ? "[缺字]": "";

    public string MissingFontTooltip => _missingFonts.Count > 0
        ? $"缺少 {_missingFonts.Count} 个字体：{string.Join("、", _missingFonts.Take(6))}" + (_missingFonts.Count > 6 ? "…": "")
        : "";

    /// <summary>写入/刷新该文件的缺失字体检查结果（通知界面 徽标与右键详情窗）。</summary>
    public void SetMissingFonts(IEnumerable<string>? names)
    {
        var next = (names ?? Array.Empty<string>())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _missingFonts = next;
        OnPropertyChanged(nameof(MissingFonts));
        OnPropertyChanged(nameof(HasMissingFonts));
        OnPropertyChanged(nameof(MissingFontBadge));
        OnPropertyChanged(nameof(MissingFontTooltip));
    }

    /// <summary>实际送打印/暂存使用的路径（AddPaths 接入 FileStaging 后指向 file_cache 副本；未暂存时等于 Path）。</summary>
    public string StagedPath { get; }

    /// <summary>文件名（列表标签）。</summary>
    public string Label { get; }

    public bool IsPdf => Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    public string FormatNote => IsPdf ? "PDF（页数由引擎读取）": "非 PDF（暂未读取页数）";

    // ============================================================
    // 主窗口营业表格与参数面板用的派生显示（中文人话；不参与页序计算）
    // ============================================================

    /// <summary>实际生效的单/双面：1 页文件请求双面一律降为单面（单页硬闸门）。</summary>
    public string EffectiveDuplex => AgentDuplex == "on" && PageCount != 1 ? "on": "off";

    /// <summary>表格「单/双面」列：单面 / 双面(长边) / 双面(短边)。</summary>
    public string DuplexDisplay => EffectiveDuplex != "on"
        ? "单面"
        : AgentDuplexMode == "short-edge"? "双面(短边)": "双面(长边)";

    public string RangeDisplay => string.IsNullOrWhiteSpace(PageRange) ? "全部": PageRange.Trim();

    public string PageCountDisplay => string.IsNullOrWhiteSpace(PageCountText) ? "—": PageCountText.Trim();

    public string DpiText
    {
        get => AgentDpi > 0 ? AgentDpi.ToString(CultureInfo.InvariantCulture) : "";
        set
        {
            var parsed = int.TryParse((value ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dpi) && dpi > 0 ? dpi : 0;
            AgentDpi = parsed;
            OnPropertyChanged();
        }
    }

    /// <summary>表格「方向」列：竖 / 横 / 混（来自引擎 pdf.inspect 的横幅页列表）。</summary>
    public string OrientationText
    {
        get
        {
            if (PageCount is not int total || total <= 0) return "—";
            if (_landscapePages.Count == 0) return "竖";
            return _landscapePages.Count >= total ? "横": "混";
        }
    }

    /// <summary>表格「引擎」列：按扩展名/已选转换引擎显示人话。</summary>
    public string EngineText
    {
        get
        {
            var ext = System.IO.Path.GetExtension(Path).ToLowerInvariant();
            return ext switch
            {
                ".pdf" => "PDF",
                ".doc" or ".docx" or ".wps" or ".rtf" or ".odt" => string.IsNullOrWhiteSpace(AgentEngine) ? (ext == ".wps" ? "WPS" : "Word") : AgentEngine,
                ".xls" or ".xlsx" or ".xlsm" or ".xlsb" or ".et" => "表格",
                ".ppt" or ".pptx" => "PPT",
                ".md" or ".markdown" => string.IsNullOrWhiteSpace(AgentMdEngine) || AgentMdEngine == "auto"? "Markdown": AgentMdEngine,
                ".txt" or ".csv" => "文本",
                ".html" or ".htm" => "HTML",
                ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp" => "图片",
                _ => ext.Length > 1 ? ext.TrimStart('.').ToUpperInvariant() : "—",
            };
        }
    }

    public bool IsSpreadsheet => System.IO.Path.GetExtension(Path).ToLowerInvariant() is ".xls" or ".xlsx" or ".xlsm" or ".xlsb" or ".et";

    public void SetPrices(decimal simplexPrice, decimal duplexPrice)
    {
        if (_simplexPrice == simplexPrice && _duplexPrice == duplexPrice) return;
        _simplexPrice = simplexPrice;
        _duplexPrice = duplexPrice;
        OnPropertyChanged(nameof(CostValue));
        OnPropertyChanged(nameof(CostText));
    }

    private (decimal Cost, string Formula) ComputeCost()
    {
        if (PageCount is not int pages || pages <= 0)
        {
            return (0m, string.Empty);
        }

        var copies = Copies ?? 1;
        var simplexPages = _simplexPages;
        return PrintPriceCalculator.CalcCost(pages, copies, EffectiveDuplex, _simplexPrice, _duplexPrice, PageRange, simplexPages);
    }

    public decimal CostValue => ComputeCost().Cost;

    /// <summary>表格「费用」列：计价式=¥金额（例：(3张×0.30+1张×0.20)×2份=¥2.20）；页数未知显示 —。</summary>
    public string CostText
    {
        get
        {
            var (cost, formula) = ComputeCost();
            if (PageCount is not int pages || pages <= 0) return "—";
            return formula.Length == 0 ? $"¥{cost:0.00}": $"{formula}=¥{cost:0.00}";
        }
    }

    /// <summary>可编辑页数（引擎 pdf.inspect 回填；用户手填优先）。</summary>
    public string PageCountText
    {
        get => _pageCountText;
        set
        {
            if (!SetField(ref _pageCountText, value))
            {
                return;
            }

            if (!_suppressManualOverride)
            {
                _pagesManualOverride = true;
                OnPropertyChanged(nameof(PagesManualOverride));
                OnPropertyChanged(nameof(PageCountSourceText));
            }

            Revalidate();
        }
    }

    /// <summary>当前显示页数（手填或引擎回填）；空/非法为 null。</summary>
    public int? PageCount => TryParsePageCount(PageCountText) ? ParseInt(PageCountText) : null;

    /// <summary>本行份数输入（引擎 plan.duplex 没有逐文件 copies，组装时按重复 FileSpec 送达）。</summary>
    public string CopiesText
    {
        get => _copiesText;
        set
        {
            if (SetField(ref _copiesText, value))
            {
                Revalidate();
            }
        }
    }

    public int? Copies => TryParseRangeValue(CopiesText, 1, 1000) is var copies && copies > 0 ? copies : null;

    /// <summary>页码范围输入（如 1-3,5；留空 = 全部）。</summary>
    public string PageRange
    {
        get => _pageRange;
        set
        {
            if (SetField(ref _pageRange, value))
            {
                Revalidate();
            }
        }
    }

    /// <summary>「首页单面」：该文件走 plan.duplex 的 fromPages 入口，simplexPages = [1]。</summary>
    public bool FirstPageSimplex
    {
        get => _firstPageSimplex;
        set
        {
            var normalized = value ? "1": "";
            var changed = _firstPageSimplex != value;
            _firstPageSimplex = value;
            if (SetField(ref _simplexPages, normalized)) OnPropertyChanged(nameof(SimplexPages));
            if (!changed) return;
            OnPropertyChanged(nameof(FirstPageSimplex));
            OnPropertyChanged(nameof(FirstPageSimplexHint));
            OnPropertyChanged(nameof(CostValue));
            OnPropertyChanged(nameof(CostText));
        }
    }

    /// <summary>
    /// 封面/单面页多段选择（如 "1" 或 "1,16-23"）：保存在文件行、参与计价与 fromPages 导出；
    /// 留空 = 不单独单面；"1" 兼容旧 FirstPageSimplex 语义（首份首页单面）。
    /// </summary>
    public string SimplexPages
    {
        get => _simplexPages;
        set
        {
            var normalized = (value ?? "").Trim();
            if (!SetField(ref _simplexPages, normalized)) return;
            var isFirstOnly = string.Equals(normalized, "1", StringComparison.Ordinal);
            if (_firstPageSimplex != isFirstOnly)
            {
                _firstPageSimplex = isFirstOnly;
                OnPropertyChanged(nameof(FirstPageSimplex));
            }
            OnPropertyChanged(nameof(SimplexPages));
            OnPropertyChanged(nameof(FirstPageSimplexHint));
            OnPropertyChanged(nameof(CostValue));
            OnPropertyChanged(nameof(CostText));
        }
    }

    public string FirstPageSimplexHint => _simplexPages.Length > 0 ? $"单面页：{_simplexPages}（走 fromPages / 单独单面打印）": string.Empty;

    /// <summary>引擎 pdf.inspect 读到的页数（null = 未读取/失败/非 PDF）；与显示值分开保存。</summary>
    public int? PagesFromInspect => _pagesFromInspect;

    /// <summary>用户手填过页数 ⇒ 后续 inspect 不覆盖显示值。</summary>
    public bool PagesManualOverride => _pagesManualOverride;

    /// <summary>引擎读到的横向页号（1-based，升序）。</summary>
    public IReadOnlyList<int> LandscapePages => _landscapePages;

    /// <summary>pdf.inspect 的 item 级错误码（null = 无错误）。</summary>
    public string? InspectErrorCode => _inspectErrorCode;

    public string? InspectErrorMessage => _inspectErrorMessage;

    /// <summary>行内错误人话（保留原 code）；失败时非空。</summary>
    public string? InspectErrorText { get; private set; }

    public bool HasInspectError => !string.IsNullOrEmpty(InspectErrorText);

    /// <summary>页数来源标注（列内显示，绝不假装真数据）。</summary>
    public string PageCountSourceText
    {
        get
        {
            if (_pagesManualOverride && PageCount is not null)
            {
                return "手填（覆盖引擎）";
            }

            if (_pagesFromInspect is not null)
            {
                return "引擎 pdf.inspect";
            }

            return HasInspectError ? "读取失败（见备注）": "未读取";
        }
    }

    /// <summary>横向页提示；没有横向页时为空。</summary>
    public string LandscapeHint => _landscapePages.Count == 0
        ? string.Empty
        : $"含 {_landscapePages.Count} 页横向（{string.Join(",", _landscapePages)}）";

    /// <summary>行内校验错误（会标红；阻止预演）。</summary>
    public string? RangeError { get; private set; }

    /// <summary>行内提醒（不阻止预演；越界/口径提示）。</summary>
    public string? RangeWarning { get; private set; }

    public string? CopiesError { get; private set; }

    public bool HasRangeError => !string.IsNullOrEmpty(RangeError);

    public bool HasRangeWarning => !string.IsNullOrEmpty(RangeWarning);

    public bool HasCopiesError => !string.IsNullOrEmpty(CopiesError);

    public event PropertyChangedEventHandler? PropertyChanged;

    // ============================================================
    // pdf.inspect 回填
    // ============================================================

    /// <summary>把引擎 pdf.inspect 的页数/横向页写进本行（手填显示值不被覆盖）。</summary>
    public void ApplyInspect(int pages, IEnumerable<int>? landscapePages = null)
    {
        _pagesFromInspect = pages;
        _landscapePages = (landscapePages ?? Array.Empty<int>()).Where(page => page >= 1).OrderBy(page => page).ToList();
        _inspectErrorCode = null;
        _inspectErrorMessage = null;
        InspectErrorText = null;

        if (!_pagesManualOverride)
        {
            SetPageCountTextWithoutOverride(pages.ToString(CultureInfo.InvariantCulture));
        }

        RaiseInspectChanged();
        Revalidate();
    }

    /// <summary>把 pdf.inspect 的 item 级错误写进本行（中文人话 + 原始 code）。</summary>
    public void ApplyInspectError(string code, string? message)
    {
        _inspectErrorCode = string.IsNullOrWhiteSpace(code) ? "ERROR": code.Trim();
        _inspectErrorMessage = message;
        InspectErrorText = UiErrorText.DescribePdfInspect(_inspectErrorCode, message);
        _pagesFromInspect = null;
        _landscapePages = Array.Empty<int>();

        if (!_pagesManualOverride)
        {
            SetPageCountTextWithoutOverride(string.Empty);
        }

        RaiseInspectChanged();
        Revalidate();
    }

    /// <summary>整批引擎故障（如引擎缺失）时把整段人话写进行内。</summary>
    public void ApplyInspectFailureText(string text)
    {
        _inspectErrorCode = null;
        _inspectErrorMessage = null;
        InspectErrorText = string.IsNullOrWhiteSpace(text) ? "[ERROR] 页数读取失败": text;
        _pagesFromInspect = null;
        _landscapePages = Array.Empty<int>();

        if (!_pagesManualOverride)
        {
            SetPageCountTextWithoutOverride(string.Empty);
        }

        RaiseInspectChanged();
        Revalidate();
    }

    private void SetPageCountTextWithoutOverride(string value)
    {
        _suppressManualOverride = true;
        try
        {
            PageCountText = value;
        }
        finally
        {
            _suppressManualOverride = false;
        }
    }

    private void RaiseInspectChanged()
    {
        OnPropertyChanged(nameof(PagesFromInspect));
        OnPropertyChanged(nameof(PagesManualOverride));
        OnPropertyChanged(nameof(LandscapePages));
        OnPropertyChanged(nameof(InspectErrorCode));
        OnPropertyChanged(nameof(InspectErrorMessage));
        OnPropertyChanged(nameof(InspectErrorText));
        OnPropertyChanged(nameof(HasInspectError));
        OnPropertyChanged(nameof(PageCountSourceText));
        OnPropertyChanged(nameof(LandscapeHint));
        OnPropertyChanged(nameof(OrientationText));
        OnPropertyChanged(nameof(PageCountDisplay));
        OnPropertyChanged(nameof(EffectiveDuplex));
        OnPropertyChanged(nameof(DuplexDisplay));
        OnPropertyChanged(nameof(CostValue));
        OnPropertyChanged(nameof(CostText));
    }

    // ============================================================
    // 校验
    // ============================================================

    private void Revalidate()
    {
        string? rangeError = null;
        string? rangeWarning = null;
        string? copiesError = null;

        if (PageCountText.Trim().Length > 0 && !TryParsePageCount(PageCountText))
        {
            rangeError = "页数需为 1–1000000 的整数（引擎页数只做回填，手填可覆盖）。";
        }
        else if (PageCountText.Trim().Length == 0)
        {
            rangeWarning = HasInspectError
                ? "页数未读取（PDF 检视失败，见备注）：预演前可在「页数」列手填。"
                : "页数未填：PDF 由引擎 pdf.inspect 读取；也可在「页数」列手填覆盖。";
        }

        var normalized = PageRangeCore.Normalize(PageRange);
        if (normalized.Length > 0 && rangeError is null)
        {
            var bad = new List<string>();
            foreach (var part in normalized.Split(','))
            {
                if (part.Length == 0)
                {
                    bad.Add("空片段");
                    continue;
                }

                if (!RangeTokenPattern.IsMatch(part))
                {
                    bad.Add(part);
                    continue;
                }

                var dash = part.IndexOf('-');
                if (dash < 0)
                {
                    if (TryParseRangeValue(part, 1, int.MaxValue) <= 0)
                    {
                        bad.Add(part);
                    }

                    continue;
                }

                var startText = part[..dash];
                var endText = part[(dash + 1)..];
                var start = TryParseRangeValue(startText, 1, int.MaxValue);
                var end = TryParseRangeValue(endText, 1, int.MaxValue);
                if (start <= 0 || end <= 0)
                {
                    bad.Add(part);
                }
                else if (end < start && startText.Length <= 1)
                {
                    // 与 Core/PageRange 一致：单字符倒序区间直接忽略 ⇒ 视为非法输入提示。
                    bad.Add(part);
                }
                else if (end < start)
                {
                    // 多字符倒序区间：Core 做智能拆分（"23-4" → 2,3,4），只提醒不拦。
                    rangeWarning ??= "倒序区间按现有口径做智能拆分（如 23-4）；请确认这是你要的页。";
                }
            }

            if (bad.Count > 0)
            {
                rangeError = $"页码范围格式非法：{string.Join("、", bad)}（示例：1-3,5；留空 = 全部）。";
            }
            else if (PageCount is int pageCount)
            {
                var pages = PageRangeCore.Parse(normalized, pageCount);
                if (pages.Count == 0)
                {
                    rangeWarning = "范围没有命中有效页：按现有口径会回落为全部页，请核对页数。";
                }
            }
        }

        if (CopiesText.Trim().Length == 0)
        {
            copiesError = "份数不能为空（1–1000）。";
        }
        else if (TryParseRangeValue(CopiesText, 1, 1000) <= 0)
        {
            copiesError = "份数需为 1–1000 的整数。";
        }

        RangeError = rangeError;
        RangeWarning = rangeWarning;
        CopiesError = copiesError;

        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(Copies));
        OnPropertyChanged(nameof(PageCountSourceText));
        OnPropertyChanged(nameof(RangeError));
        OnPropertyChanged(nameof(RangeWarning));
        OnPropertyChanged(nameof(CopiesError));
        OnPropertyChanged(nameof(HasRangeError));
        OnPropertyChanged(nameof(HasRangeWarning));
        OnPropertyChanged(nameof(HasCopiesError));
        OnPropertyChanged(nameof(RangeDisplay));
        OnPropertyChanged(nameof(PageCountDisplay));
        OnPropertyChanged(nameof(OrientationText));
        OnPropertyChanged(nameof(EffectiveDuplex));
        OnPropertyChanged(nameof(DuplexDisplay));
        OnPropertyChanged(nameof(CostValue));
        OnPropertyChanged(nameof(CostText));
    }

    private static bool TryParsePageCount(string? text)
    {
        if (!int.TryParse((text ?? string.Empty).Trim(), out var parsed))
        {
            return false;
        }

        return parsed is >= 1 and <= 1_000_000;
    }

    private static int ParseInt(string? text) =>
        int.TryParse((text ?? string.Empty).Trim(), out var parsed) ? parsed : 0;

    /// <summary>正整数解析（不做范围裁剪）；非法返回 0。</summary>
    private static int TryParseRangeValue(string? text, int min, int max)
    {
        if (!int.TryParse((text ?? string.Empty).Trim(), out var parsed))
        {
            return 0;
        }

        return parsed >= min && parsed <= max ? parsed : 0;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
