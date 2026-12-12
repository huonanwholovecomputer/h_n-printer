using System.Text.Json;
using Hn.Core.Batching;

namespace Hn.Core.Tests.Batching;

/// <summary>
/// 大作业分块（硬规矩 19）：全部 50 条用例逐条吃 <c>job_chunks.json</c>
/// （由 <c>pdf_printer.plan_job_chunks</c> 真实生成，不是手抄），断言到「段起止」。
/// </summary>
public sealed class JobChunkerTests
{
    [Fact]
    public void Every_fixture_case_matches_python()
    {
        using var document = ParityFixture.Load("job_chunks.json");
        var cases = document.RootElement.GetProperty("cases");
        var failures = new List<string>();
        var count = 0;

        foreach (var testCase in cases.EnumerateArray())
        {
            count++;
            var id = testCase.GetProperty("id").GetString() ?? "<no-id>";
            var input = testCase.GetProperty("input");
            var expected = testCase.GetProperty("expected").GetProperty("spans")
                .EnumerateArray()
                .Select(span => new ChunkSpan(span[0].GetInt32(), span[1].GetInt32()))
                .ToList();

            var actual = JobChunker.Plan(
                input.GetProperty("totalSides").GetInt32(),
                input.GetProperty("duplex").GetString(),
                input.GetProperty("chunkSides").GetInt32(),
                input.GetProperty("threshold").GetInt32(),
                input.GetProperty("splitAllowed").GetBoolean());

            if (!actual.SequenceEqual(expected))
            {
                failures.Add($"{id}: 期望 [{string.Join(", ", expected)}]，实际 [{string.Join(", ", actual)}]");
            }
        }

        Assert.True(count >= 40, $"job_chunks 夹具用例太少（{count}）");
        Assert.Empty(failures);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(39)]
    [InlineData(40)]
    [InlineData(61)]
    [InlineData(400)]
    [InlineData(401)]
    public void Spans_are_contiguous_and_cover_every_side(int total)
    {
        var spans = JobChunker.Plan(total, "off", DefaultChunk(), DefaultThreshold());

        var cursor = 0;
        foreach (var span in spans)
        {
            Assert.Equal(cursor, span.Start);
            Assert.True(span.Sides > 0, $"空块：{span}");
            cursor = span.End;
        }

        Assert.Equal(total, cursor);
    }

    [Fact]
    public void Duplex_with_odd_chunk_rounds_down_to_even_and_never_crosses_pairs()
    {
        var spans = JobChunker.Plan(101, "on", 41, 60);

        Assert.Equal(3, spans.Count);              // 40 + 40 + 21
        Assert.All(spans.Take(spans.Count - 1), span => Assert.Equal(0, span.Sides % 2));
        Assert.Equal(new ChunkSpan(0, 40), spans[0]);
        Assert.Equal(new ChunkSpan(40, 80), spans[1]);
        Assert.Equal(new ChunkSpan(80, 101), spans[2]);
    }

    [Fact]
    public void Threshold_is_inclusive_and_first_side_above_it_splits()
    {
        // total == threshold ⇒ 整单一块（「不超过它的单零变化」）
        var atLimit = JobChunker.Plan(60, "on", 40, 60);
        Assert.Single(atLimit);
        Assert.Equal(new ChunkSpan(0, 60), atLimit[0]);

        // total == threshold + 1 ⇒ 按 chunk 切（双面 40 + 尾 21）
        var overLimit = JobChunker.Plan(61, "on", 40, 60);
        Assert.Equal(new[] { new ChunkSpan(0, 40), new ChunkSpan(40, 61) }, overLimit.ToArray());
    }

    [Fact]
    public void Split_not_allowed_always_returns_one_chunk()
    {
        var spans = JobChunker.Plan(5000, "on", 40, 60, splitAllowed: false);

        Assert.Single(spans);
        Assert.Equal(new ChunkSpan(0, 5000), spans[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Non_positive_total_returns_no_chunks(int total)
    {
        Assert.Empty(JobChunker.Plan(total));
    }

    private static int DefaultChunk() => JobChunker.DefaultChunkSides;

    private static int DefaultThreshold() => JobChunker.DefaultThreshold;
}
