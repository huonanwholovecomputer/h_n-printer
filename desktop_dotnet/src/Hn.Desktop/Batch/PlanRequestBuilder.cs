using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Engine.Client;

namespace Hn.Desktop.Batch;

/// <summary>组装 <c>plan.duplex</c> 请求失败（输入不合法）——消息是可直接展示的中文。</summary>
public sealed class PlanInputException : Exception
{
    public PlanInputException(string message) : base(message)
    {
    }
}

/// <summary>
/// 把「文件行 + 选项」组装成引擎请求。这里只做三件事：
/// ① 页码范围按 <see cref="PageRange"/>（与 Python 同口径）应用到「手填页数」上；
/// ② 装订方向经 <see cref="ManualDuplexPlanner.RotateSecondFor"/> 合成每份文件的 secondRotate；
/// ③ 逐行份数用「重复 FileSpec」表达（契约里 copies 是整批的，没有逐文件 copies）。
/// **不计算任何页序/配对/叠序**——那些只来自引擎 plan.duplex 的返回值。
/// </summary>
public static class PlanRequestBuilder
{
    /// <summary>装订方向 + 纸路径默认值 ⇒ 每份文件的 secondRotate（直接调 Core，不另写一套）。</summary>
    public static bool RotateSecondFor(BatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ManualDuplexPlanner.RotateSecondFor(options.SecondRotate180, options.Binding);
    }

    /// <summary>本行实际要打的页（已应用页码范围，1-based，升序）。</summary>
    public static List<int> AppliedPages(FileRow row, BatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(options);
        EnsureRowUsable(row, options);
        return PageRange.SelectedPages(row.PageRange, row.PageCount!.Value).ToList();
    }

    /// <summary>「首页单面」入口：fromPages + simplexPages = [1]。</summary>
    public static FromPagesSpec BuildFromPages(FileRow row, BatchOptions options)
    {
        var pages = AppliedPages(row, options);
        return new FromPagesSpec
        {
            Label = row.Label,
            Pages = pages,
            Duplex = options.BatchDuplex,
            SimplexPages = new List<int> { 1 },
            SecondRotate = RotateSecondFor(options),
        };
    }

    /// <summary>一行的 FileSpec 列表（按该行份数重复；每份都带同一 label）。</summary>
    public static List<PlanFileSpec> BuildFileSpecs(FileRow row, BatchOptions options)
    {
        var pages = AppliedPages(row, options);
        var copies = row.Copies ?? 0;
        var specs = new List<PlanFileSpec>(copies);
        for (var i = 0; i < copies; i++)
        {
            specs.Add(new PlanFileSpec
            {
                Label = row.Label,
                Pages = new List<int>(pages),
                Duplex = options.BatchDuplex,
                SecondRotate = RotateSecondFor(options),
            });
        }

        return specs;
    }

    /// <summary>整批 files 入口（不包含勾了「首页单面」的行——那种行走 fromPages）。</summary>
    public static PlanDuplexRequest BuildForRows(IReadOnlyList<FileRow> rows, BatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        if (rows.Count == 0)
        {
            throw new PlanInputException("文件列表为空：请先添加至少 1 个文件再预演。");
        }

        var specs = new List<PlanFileSpec>();
        foreach (var row in rows)
        {
            if (row.FirstPageSimplex)
            {
                throw new PlanInputException(
                    $"「{row.Label}」勾了「首页单面」：该文件必须走引擎的 fromPages 入口，不能塞进整批 files 请求。请用「预演页序」按钮。");
            }

            specs.AddRange(BuildFileSpecs(row, options));
        }

        if (specs.Count > 2000)
        {
            throw new PlanInputException("展开后的文件规格过多（>2000）：请减少文件数或每行份数。");
        }

        return new PlanDuplexRequest
        {
            Files = specs,
            Copies = options.Copies,
            First = options.First,
            ReverseSecond = options.ReverseSecond,
            SecondRotate180 = options.SecondRotate180,
        };
    }

    /// <summary>选项面板自身的合法性（份数 / 首页约定 / 装订方向）。</summary>
    public static void ValidateOptions(BatchOptions options)
    {
        if (!options.CopiesInputValid || options.Copies is < 1 or > 1000)
        {
            throw new PlanInputException("整批份数需在 1–1000 之间。");
        }

        if (options.First is not (BatchOptions.FirstOdd or BatchOptions.FirstEven))
        {
            throw new PlanInputException("首页约定只能是 odd（奇数页先打）或 even（偶数页先打）。");
        }

        if (options.Binding is not (BatchOptions.BindLongEdge or BatchOptions.BindShortEdge))
        {
            throw new PlanInputException("装订方向只能是 long-edge（长边）或 short-edge（短边）。");
        }
    }

    private static void EnsureRowUsable(FileRow row, BatchOptions options)
    {
        _ = options;
        if (row.PageCount is null)
        {
            throw new PlanInputException(
                $"「{row.Label}」的页数未知：PDF 解析未接入（D2），请在「页数」列手填页数后再预演。");
        }

        if (row.RangeError is { Length: > 0 } rangeError)
        {
            throw new PlanInputException($"「{row.Label}」{rangeError}");
        }

        if (row.CopiesError is { Length: > 0 } copiesError)
        {
            throw new PlanInputException($"「{row.Label}」{copiesError}");
        }
    }
}
