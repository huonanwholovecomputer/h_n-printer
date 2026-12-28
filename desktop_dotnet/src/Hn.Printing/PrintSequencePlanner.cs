using Hn.Core.Duplex;

namespace Hn.Printing;

/// <summary>真机验纸/受控打印的页序模式（与影子对照的 simplex/auto/manual 同口径）。</summary>
public enum PrintSequenceMode
{
    /// <summary>单面：每页一面，允许大作业分块。</summary>
    Simplex,
    /// <summary>自动双面机：单趟送面，奇数页多份时副本间补空白分隔页，允许分块。</summary>
    AutoDuplex,
    /// <summary>手动双面：两趟作业（每趟都按单面驱动），第 2 趟页序/旋转走 ManualDuplexPlanner 唯一真相。</summary>
    ManualDuplex,
}

/// <summary>受控真机打印的单文件计划参数；纯数据，不了解打印机驱动，不触网络/磁盘。</summary>
public sealed record PrintSequenceOptions
{
    public string Label { get; init; } = "document";
    public IReadOnlyList<int> Pages { get; init; } = Array.Empty<int>();
    public int Copies { get; init; } = 1;
    public PrintSequenceMode Mode { get; init; } = PrintSequenceMode.Simplex;
    public string First { get; init; } = ManualDuplexPlanner.FirstOdd;
    public bool ReverseSecond { get; init; } = true;
    public bool SecondRotate180 { get; init; } = true;
    public string PrinterName { get; init; } = "record-only";
    public string JobName { get; init; } = "HN print";
    public string Paper { get; init; } = "A4";
    public string Orientation { get; init; } = "portrait";
    public string DuplexMode { get; init; } = string.Empty;
    public bool Monochrome { get; init; } = true;
    /// <summary>null = 按模式默认（单面/自动双面允许分块；手动双面两趟一律不分块）。</summary>
    public bool? SplitAllowed { get; init; }
    public int ChunkSides { get; init; } = 40;
    public int ChunkThreshold { get; init; } = 60;
    public int ChunkPauseMs { get; init; } = 400;
    public int DrainTimeoutSeconds { get; init; } = 180;
    public bool HealthGate { get; init; } = true;
}

/// <summary>
/// 一次受控打印的完整页序（单趟或手动双面两趟）。份数已展开进面序列，因此各作业的
/// Copies 恒为 1（避免 DEVMODE 份数 × 展开面数平方放大）。
/// </summary>
public sealed record PrintSequencePlan
{
    public required string Mode { get; init; }
    public PrintJobSpec? SingleJob { get; init; }
    public IReadOnlyList<PrintSide>? SingleSides { get; init; }
    public PrintJobSpec? Pass1Job { get; init; }
    public IReadOnlyList<PrintSide>? Pass1Sides { get; init; }
    public PrintJobSpec? Pass2Job { get; init; }
    public IReadOnlyList<PrintSide>? Pass2Sides { get; init; }
    public int Sheets { get; init; }
    public int TotalSides { get; init; }
    public int BlankPlaceholders { get; init; }
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 受控真机打印的页序规划：与 RecordOnlyShadowRunner 同口径，供 --print-file 使用。
/// 仅生成 <see cref="PrintSide"/> 与 <see cref="PrintJobSpec"/>，不做渲染/不调打印 API。
/// </summary>
public static class PrintSequencePlanner
{
    public static PrintSequencePlan Build(PrintSequenceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Pages is null || options.Pages.Count == 0)
        {
            throw new ArgumentException("没有任何页可打印", nameof(options));
        }

        if (options.Copies < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Copies 必须 ≥ 1");
        }

        foreach (var page in options.Pages)
        {
            if (page < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(options), $"页码必须从 1 开始：{page}");
            }
        }

        if (options.ChunkSides < 0 || options.ChunkThreshold < 0 || options.ChunkPauseMs < 0 || options.DrainTimeoutSeconds < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "分块/排空参数超出允许范围");
        }

        var label = string.IsNullOrWhiteSpace(options.Label) ? "document" : options.Label;
        // 硬规矩 1（单页硬闸门）：有效页数 == 1 时，即使请求 auto/manual，双面生效值也一律 off，
        // 按单面打印（Python _effective_duplex；1 页请求双面只会让驱动多吐空白纸）。
        if (options.Mode != PrintSequenceMode.Simplex && options.Pages.Count == 1)
        {
            var requested = options.Mode == PrintSequenceMode.AutoDuplex ? "auto" : "manual";
            var simplex = BuildSimplex(options, label);
            return simplex with
            {
                Notes = new[] { $"单页硬闸门：请求 {requested}，有效页数 1 → 生效 off（按单面打印）" },
            };
        }

        return options.Mode switch
        {
            PrintSequenceMode.Simplex => BuildSimplex(options, label),
            PrintSequenceMode.AutoDuplex => BuildAutoDuplex(options, label),
            PrintSequenceMode.ManualDuplex => BuildManualDuplex(options, label),
            _ => throw new ArgumentOutOfRangeException(nameof(options), $"未知打印模式：{options.Mode}"),
        };
    }

    private static PrintSequencePlan BuildSimplex(PrintSequenceOptions options, string label)
    {
        var sides = new List<PrintSide>();
        var index = 0;
        for (var copy = 0; copy < options.Copies; copy++)
        {
            foreach (var page in options.Pages)
            {
                sides.Add(new PrintSide
                {
                    PageNumber = page,
                    SheetIndex = index,
                    Pass = 1,
                    Rotation = PrintRotation.None,
                    Label = label,
                    Monochrome = options.Monochrome,
                });
                index++;
            }
        }

        var job = MakeJob(options, " [simplex]", "off", options.SplitAllowed ?? true);
        return new PrintSequencePlan
        {
            Mode = "simplex",
            SingleJob = job,
            SingleSides = sides,
            Sheets = sides.Count,
            TotalSides = sides.Count,
        };
    }

    private static PrintSequencePlan BuildAutoDuplex(PrintSequenceOptions options, string label)
    {
        var sequence = new List<int?>();
        var separator = options.Copies > 1 && options.Pages.Count % 2 == 1;
        for (var copy = 0; copy < options.Copies; copy++)
        {
            sequence.AddRange(options.Pages.Select(page => (int?)page));
            if (separator && copy < options.Copies - 1)
            {
                sequence.Add(null);
            }
        }

        var sides = new List<PrintSide>(sequence.Count);
        for (var i = 0; i < sequence.Count; i++)
        {
            sides.Add(new PrintSide
            {
                PageNumber = sequence[i],
                SheetIndex = i / 2,
                Pass = 1,
                Rotation = PrintRotation.None,
                Label = label,
                Monochrome = options.Monochrome,
            });
        }

        var job = MakeJob(options, " [auto]", "on", options.SplitAllowed ?? true);
        return new PrintSequencePlan
        {
            Mode = "auto",
            SingleJob = job,
            SingleSides = sides,
            Sheets = (sequence.Count + 1) / 2,
            TotalSides = sequence.Count,
            BlankPlaceholders = sequence.Count(page => page is null),
        };
    }

    private static PrintSequencePlan BuildManualDuplex(PrintSequenceOptions options, string label)
    {
        var plan = ManualDuplexPlanner.PlanPasses(
            new[] { new FilePlan(label, options.Pages, Duplex: true) },
            options.Copies,
            options.First,
            options.ReverseSecond,
            options.SecondRotate180);

        var pass1 = plan.FirstPass.Select(slot => new PrintSide
        {
            PageNumber = slot.Page,
            SheetIndex = slot.SheetIndex,
            Pass = 1,
            Rotation = PrintRotation.None,
            Label = label,
            Monochrome = options.Monochrome,
        }).ToList();
        var pass2 = plan.SecondPass.Select(slot => new PrintSide
        {
            PageNumber = slot.Page,
            SheetIndex = slot.SheetIndex,
            Pass = 2,
            Rotation = slot.Rotate ? PrintRotation.Rotate180 : PrintRotation.None,
            Label = label,
            Monochrome = options.Monochrome,
        }).ToList();

        // 手动双面两趟都必须按单面驱动（Duplex=off），且不分块：翻纸前必须保证整趟已经送完。
        var job1 = MakeJob(options, " [pass 1]", "off", splitAllowed: false);
        var job2 = MakeJob(options, " [pass 2]", "off", splitAllowed: false);
        return new PrintSequencePlan
        {
            Mode = "manual",
            Pass1Job = job1,
            Pass1Sides = pass1,
            Pass2Job = job2,
            Pass2Sides = pass2,
            Sheets = plan.SheetCount,
            TotalSides = pass1.Count + pass2.Count,
            BlankPlaceholders = pass1.Count(s => s.BlankPlaceholder) + pass2.Count(s => s.BlankPlaceholder),
            Notes = plan.Notes.ToArray(),
        };
    }

    private static PrintJobSpec MakeJob(PrintSequenceOptions options, string suffix, string duplex, bool splitAllowed) => new()
    {
        JobName = options.JobName + suffix,
        PrinterName = options.PrinterName,
        Duplex = duplex,
        DuplexMode = duplex == "on" ? options.DuplexMode : string.Empty,
        Paper = options.Paper,
        Orientation = options.Orientation,
        Copies = 1,
        Monochrome = options.Monochrome,
        SplitAllowed = splitAllowed,
        ChunkSides = options.ChunkSides,
        ChunkThreshold = options.ChunkThreshold,
        ChunkPauseMs = options.ChunkPauseMs,
        DrainTimeoutSeconds = options.DrainTimeoutSeconds,
        HealthGate = options.HealthGate,
    };
}
