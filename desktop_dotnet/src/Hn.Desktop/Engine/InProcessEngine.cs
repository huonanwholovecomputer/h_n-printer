using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Core.Pricing;
using Hn.Engine.Client;

namespace Hn.Desktop.Engine;

/// <summary>
/// 进程内引擎（P1-01b）：7 个只读 op 全部由 C# 直接实现，不再 spawn Python engine_cli.py。
/// 纯逻辑 op 走 Hn.Core（ManualDuplexPlanner/PageRange/PrintPriceCalculator/ChargeUnits）；
/// pdf.inspect 走 Hn.Raster.PdfInspectService（原生 pdfium.dll）；stack/queue 走只读 JSON 快照。
/// 输出 DTO 仍沿用 Engine.Client 契约类型（P1-05 再迁 Hn.Contracts 并删除发布依赖）。
/// </summary>
internal static class InProcessEngine
{
    public const string EngineName = "hn-csharp";
    public const string EngineVersion = "1";
    public const int ApiVersion = 4;
    public const int MaxPages = 20000;
    public const int MaxCopies = 1000;
    public const int MaxPageNumber = 1_000_000;

    public static readonly string[] Ops =
    {
        "ping", "plan.duplex", "sheets.count", "price.calc", "pdf.inspect", "stack.inspect", "queue.inspect",
    };

    private static EngineException BadRequest(string message) =>
        new(EngineErrorCode.BadRequest, message);

    public static EnginePingResult Ping() => new()
    {
        Engine = EngineName,
        Version = EngineVersion,
        ApiVersion = ApiVersion,
        Ops = Ops.ToList(),
        Pid = Environment.ProcessId,
    };

    public static PlanDuplexResult PlanDuplex(PlanDuplexRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var copies = request.Copies;
        if (copies < 1 || copies > MaxCopies)
        {
            throw BadRequest($"args.copies: must be between 1 and {MaxCopies} (got {copies})");
        }

        var first = request.First ?? ManualDuplexPlanner.FirstOdd;
        if (first != ManualDuplexPlanner.FirstOdd && first != ManualDuplexPlanner.FirstEven)
        {
            throw BadRequest("args.first: expected 'odd' or 'even'");
        }

        List<FilePlan> filePlans;
        if (request.FromPages is not null)
        {
            if (request.Files is { Count: > 0 })
            {
                throw BadRequest("args.files: must be omitted when args.fromPages is used");
            }

            var spec = request.FromPages;
            var pages = ValidatePages(spec.Pages, "args.fromPages.pages", required: false);
            var simplex = ValidatePages(spec.SimplexPages ?? new List<int>(), "args.fromPages.simplexPages", required: false);
            filePlans = ManualDuplexPlanner.FilePlansForPages(
                spec.Label ?? string.Empty, pages, spec.Duplex, simplex, spec.SecondRotate);
        }
        else
        {
            filePlans = new List<FilePlan>();
            var files = request.Files ?? new List<PlanFileSpec>();
            for (var i = 0; i < files.Count; i++)
            {
                var spec = files[i];
                var pages = ValidatePages(spec.Pages, $"args.files[{i}].pages", required: false);
                filePlans.Add(new FilePlan(spec.Label ?? string.Empty, pages, spec.Duplex, spec.SecondRotate));
            }
        }

        var plan = ManualDuplexPlanner.PlanPasses(
            filePlans, copies, first, request.ReverseSecond, request.SecondRotate180);
        var result = new PlanDuplexResult
        {
            Sheets = plan.Sheets.Select(s => new PlanSheet
            {
                Label = s.Label,
                A = s.SideA,
                B = s.SideB,
                Rot = s.RotateSecond,
            }).ToList(),
            FirstPass = plan.FirstPass.Select(ToPassSlot).ToList(),
            SecondPass = plan.SecondPass.Select(ToPassSlot).ToList(),
            SheetCount = plan.SheetCount,
            BlankSlotsFirst = plan.BlankSlotsFirst,
            BlankSlotsSecond = plan.BlankSlotsSecond,
            Copies = plan.Copies,
            First = plan.First,
            ReverseSecond = plan.ReverseSecond,
            Notes = plan.Notes.ToList(),
        };
        if (request.FromPages is not null)
        {
            result.FilePlans = filePlans.Select(fp => new FilePlanJson
            {
                Label = fp.Label,
                Pages = fp.Pages.ToList(),
                Duplex = fp.Duplex,
                SecondRotate = fp.SecondRotate,
            }).ToList();
        }

        return result;
    }

    private static Hn.Engine.Client.PassSlot ToPassSlot(Hn.Core.Duplex.PassSlot slot) => new()
    {
        Label = slot.Label,
        Page = slot.Page,
        Sheet = slot.SheetIndex,
        Rot = slot.Rotate,
    };

    public static SheetsCountResult CountSheets(SheetsCountRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pages = ValidatePages(request.Pages, "args.pages", required: false);
        var simplex = ValidatePages(request.SimplexPages ?? new List<int>(), "args.simplexPages", required: false);
        var (duplexSheets, singleSheets) = ManualDuplexPlanner.ChargeUnits(pages, simplex);
        return new SheetsCountResult
        {
            SheetCount = ManualDuplexPlanner.CountSheets(pages, simplex),
            DuplexSheets = duplexSheets,
            SingleSheets = singleSheets,
        };
    }

    public static PriceResult CalcPrice(PriceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PageCount < 0)
        {
            throw BadRequest("args.pageCount: must be >= 0");
        }

        if (request.Copies < 1 || request.Copies > MaxCopies)
        {
            throw BadRequest($"args.copies: must be between 1 and {MaxCopies} (got {request.Copies})");
        }

        var duplex = request.Duplex ?? "on";
        if (duplex != "on" && duplex != "off")
        {
            throw BadRequest("args.duplex: expected 'on' or 'off'");
        }

        var simplexPagesList = ValidatePages(request.SimplexPages ?? new List<int>(), "args.simplexPages", required: false);
        var simplexPages = string.Join(",", simplexPagesList.Distinct().OrderBy(x => x));
        if (double.IsNaN(request.SimplexPrice) || double.IsInfinity(request.SimplexPrice)
            || double.IsNaN(request.DuplexPrice) || double.IsInfinity(request.DuplexPrice))
        {
            throw BadRequest("args.simplexPrice/duplexPrice: expected finite numbers");
        }

        var (cost, formula) = PrintPriceCalculator.CalcCost(
            request.PageCount,
            request.Copies,
            duplex,
            (decimal)request.SimplexPrice,
            (decimal)request.DuplexPrice,
            request.PageRange ?? string.Empty,
            simplexPages);
        return new PriceResult
        {
            Cost = Math.Round((double)cost, 6, MidpointRounding.ToEven),
            Formula = formula,
        };
    }

    public static StackInspectResult InspectStack(string? storeRoot)
    {
        try
        {
            return InProcessStackReader.Read(storeRoot);
        }
        catch (FormatException exception)
        {
            throw BadRequest(exception.Message);
        }
    }

    public static QueueInspectResult InspectQueue(string? configPath)
    {
        try
        {
            return InProcessQueueReader.Read(configPath);
        }
        catch (FormatException exception)
        {
            throw BadRequest(exception.Message);
        }
    }

    private static List<int> ValidatePages(List<int>? pages, string path, bool required)
    {
        var list = pages ?? new List<int>();
        if (list.Count > MaxPages)
        {
            throw BadRequest($"{path}: too many pages (>{MaxPages})");
        }

        for (var i = 0; i < list.Count; i++)
        {
            var page = list[i];
            if (page < 1 || page > MaxPageNumber)
            {
                throw BadRequest($"{path}[{i}]: page numbers are 1-based (got {page})");
            }
        }

        if (required && list.Count == 0)
        {
            throw BadRequest($"{path}: at least one page required");
        }

        return list.ToList();
    }
}
