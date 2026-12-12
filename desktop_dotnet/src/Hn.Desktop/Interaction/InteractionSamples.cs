using Hn.Engine.Client;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 只读窗的**演示数据**（不来自真实引擎）：只给 <c>--selftest</c> 的映射断言与
/// <c>--render-stack</c> 截图用。真实数据一律走 <c>stack.inspect</c> / <c>queue.inspect</c>；
/// 这里不打印、不写盘，字段形状与契约 §4.6 / §4.7 一致。
/// </summary>
internal static class InteractionSamples
{
    public static StackInspectResult Stack()
    {
        var result = new StackInspectResult
        {
            HasBatch = true,
            BatchId = "selftest",
            Capacity = 90,
            First = "odd",
            EntryCount = 2,
            TotalSheets = 3,
            PresentSheetCount = 3,
            OriginalSheetCount = 4,
            TakenSheetCount = 1,
            Remaining = 87,
        };

        result.Entries.Add(new StackEntryInfo
        {
            Seq = 1,
            Title = "单1",
            OrderNumber = "HN20261212-0001",
            State = "pass1_done",
            SheetCount = 2,
            PresentSheets = 2,
            OriginalSheets = 2,
            FilePlans =
            {
                new StackFilePlanInfo
                {
                    Label = "a.pdf",
                    Pages = { 1, 2, 3, 4 },
                    Duplex = true,
                    SecondPages = { 2, 4 },
                    SecondRotate = true,
                },
            },
        });

        result.Entries.Add(new StackEntryInfo
        {
            Seq = 2,
            Title = "单2",
            State = "pass1_done",
            SheetCount = 0,
            PresentSheets = 0,
            OriginalSheets = 2,
            TakenPlans = { 0 },
            FilePlans =
            {
                new StackFilePlanInfo
                {
                    Label = "b.pdf",
                    Pages = { 1, 2 },
                    Duplex = false,
                    Taken = true,
                    SecondBlank = true,
                    SecondPages = { null, null },
                },
            },
        });

        return result;
    }

    public static QueueInspectResult Queue()
    {
        var result = new QueueInspectResult
        {
            ConfigPath = @"C:\selftest\print_config.json",
            Exists = true,
            Readable = true,
            HasQueue = true,
            StackMode = true,
            Count = 2,
        };

        result.Items.Add(new QueueItemInfo
        {
            Id = 1,
            Tab = "tab-a",
            Resume = true,
            JobCount = 2,
            PageCount = 7,
            Jobs =
            {
                new QueueJobInfo { Label = "a.pdf", PageCount = 5, Copies = 1, Duplex = "on" },
                new QueueJobInfo { Label = "b.pdf", PageCount = 2, Copies = 1, Duplex = "on" },
            },
        });

        result.Items.Add(new QueueItemInfo
        {
            Id = 2,
            Tab = "tab-b",
            Resume = false,
            JobCount = 1,
            PageCount = 3,
            Jobs =
            {
                new QueueJobInfo { Label = "c.docx", PageCount = 3, Copies = 2, Duplex = "off" },
            },
        });

        return result;
    }
}
