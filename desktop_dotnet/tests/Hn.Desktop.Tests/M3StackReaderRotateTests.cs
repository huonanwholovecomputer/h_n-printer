using System.IO;
using Hn.Desktop.Engine;
using Xunit;

namespace Hn.Desktop.Tests;

public class M3StackReaderRotateTests
{
    [Fact]
    public async Task Stack_inspect_preserves_per_file_second_rotate_tri_state()
    {
        var root = Path.Combine(Path.GetTempPath(), "hn-m3-stack-read-" + Guid.NewGuid().ToString("N"));
        try
        {
            var batch = Path.Combine(root, "batch");
            Directory.CreateDirectory(batch);
            File.WriteAllText(Path.Combine(batch, "stack.json"), """
            {
              "version": 2, "batch_id": "batch_mixed", "capacity": 40, "warn_after_sec": 600,
              "rotate": true, "first": "odd", "reverse_second": true,
              "entries": [
                { "seq": 1, "title": "单1", "order_number": "HN1", "state": "pass1_done",
                  "page_count": 6, "sheet_count": 3, "original_sheet_count": 3,
                  "rotate": true, "first": "odd", "taken_plans": [],
                  "file_plans": [
                    { "label": "short.pdf", "pages": [1, 2, 3, 4], "duplex": true, "second_rotate": false },
                    { "label": "long.pdf", "pages": [5, 6], "duplex": true, "second_rotate": true },
                    { "label": "legacy.pdf", "pages": [], "duplex": true }
                  ] }
              ]
            }
            """);
            using var gateway = EngineGateway.CreateDefault();
            var result = await gateway.InspectStackAsync(root);
            Assert.True(result.HasBatch);
            var plans = result.Entries[0].FilePlans;
            Assert.Equal(2, plans.Count);
            Assert.False(plans[0].SecondRotate);
            Assert.True(plans[1].SecondRotate);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
