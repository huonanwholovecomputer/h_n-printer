using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudStatusOutboxTests
{
    private static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Enqueue_preserves_payload_and_replay_delivered_removes_and_deletes_file()
    {
        var dir = TempDir("hn-status-outbox-");
        try
        {
            var path = CloudStatusOutbox.PathForDataDirectory(dir);
            Assert.Equal(Path.Combine(dir, "pdf_cache", "status_queue.json"), path);
            var outbox = new CloudStatusOutbox(path, clock: () => new DateTime(2026, 12, 20, 22, 50, 0, DateTimeKind.Local));
            var payload = new JsonObject
            {
                ["task_id"] = 7, ["copies"] = 2, ["duplex"] = "off", ["page_range"] = "1-2", ["page_count"] = 2,
                ["owner_name"] = "值班员", ["is_admin_print"] = true, ["coverage"] = new JsonObject { ["run_id"] = "r1" },
            };
            var (item, dropped) = outbox.Enqueue(3, "sent", taskId: 7, payload: payload);
            Assert.Equal(0, dropped);
            Assert.Equal(3, item.OrderId);
            Assert.Equal("sent", item.Status);
            Assert.Equal(7, item.TaskId);
            Assert.Equal("2026-12-20 22:50:00", item.QueuedAt);
            Assert.False(string.IsNullOrWhiteSpace(item.Qid));
            Assert.True(File.Exists(path));

            using (var raw = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8)))
            {
                Assert.Equal(JsonValueKind.Array, raw.RootElement.ValueKind);
                var first = raw.RootElement[0];
                Assert.Equal(3, first.GetProperty("order_id").GetInt32());
                Assert.Equal("sent", first.GetProperty("status").GetString());
                Assert.Equal("2026-12-20 22:50:00", first.GetProperty("queued_at").GetString());
                Assert.Equal(7, first.GetProperty("task_id").GetInt32());
                Assert.Equal(2, first.GetProperty("payload").GetProperty("copies").GetInt32());
                Assert.Equal("off", first.GetProperty("payload").GetProperty("duplex").GetString());
                Assert.Equal("r1", first.GetProperty("payload").GetProperty("coverage").GetProperty("run_id").GetString());
                Assert.Equal(item.Qid, first.GetProperty("qid").GetString());
                Assert.False(first.GetProperty("payload").TryGetProperty("source", out _));
            }

            var seen = new List<CloudStatusItem>();
            var summary = await outbox.ReplayAsync((it, _) =>
            {
                seen.Add(it);
                return Task.FromResult(CloudStatusSendOutcome.Delivered);
            });
            Assert.Equal(new CloudStatusReplaySummary(1, 1, 0, 0), summary);
            var sent = Assert.Single(seen);
            Assert.Equal("1-2", sent.Payload!["page_range"]!.GetValue<string>());
            Assert.Equal("值班员", sent.Payload!["owner_name"]!.GetValue<string>());
            Assert.Equal(0, outbox.Count);
            Assert.False(File.Exists(path));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Replay_rejected_is_removed_retry_is_kept_and_callback_exception_keeps_item()
    {
        var dir = TempDir("hn-status-retry-");
        try
        {
            var path = Path.Combine(dir, "status_queue.json");
            var outbox = new CloudStatusOutbox(path);
            outbox.Enqueue(5, "accepted");
            outbox.Enqueue(8, "failed", taskId: 8, payload: new JsonObject { ["task_id"] = 8, ["error"] = "下载失败" });
            var rejected = new List<int>();
            var summary = await outbox.ReplayAsync((it, _) =>
            {
                if (it.Status == "accepted")
                {
                    rejected.Add(it.OrderId);
                    return Task.FromResult(CloudStatusSendOutcome.Rejected);
                }

                throw new IOException("network down");
            });
            Assert.Equal(new CloudStatusReplaySummary(2, 0, 1, 1), summary);
            Assert.Equal(new[] { 5 }, rejected);
            var remaining = Assert.Single(outbox.ReadAll());
            Assert.Equal(8, remaining.TaskId);
            Assert.Equal("下载失败", remaining.Payload!["error"]!.GetValue<string>());
            Assert.True(remaining.Raw.ContainsKey("task_id"));

            var second = await outbox.ReplayAsync((it, _) => Task.FromResult(CloudStatusSendOutcome.Delivered));
            Assert.Equal(new CloudStatusReplaySummary(1, 1, 0, 0), second);
            Assert.Equal(0, outbox.Count);
            Assert.False(File.Exists(path));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Cap_drops_oldest_and_default_is_5000_and_invalid_status_rejected()
    {
        var dir = TempDir("hn-status-cap-");
        try
        {
            var path = Path.Combine(dir, "status_queue.json");
            var outbox = new CloudStatusOutbox(path, maxItems: 3);
            Assert.Equal(3, outbox.MaxItems);
            Assert.Equal(5000, new CloudStatusOutbox(Path.Combine(dir, "other.json")).MaxItems);
            outbox.Enqueue(1, "accepted");
            outbox.Enqueue(2, "sent", taskId: 2);
            outbox.Enqueue(3, "abandoned");
            var (_, dropped) = outbox.Enqueue(4, "failed", taskId: 4);
            Assert.Equal(1, dropped);
            Assert.Equal(new[] { 2, 3, 4 }, outbox.ReadAll().Select(i => i.OrderId).ToArray());
            Assert.Throws<ArgumentException>(() => outbox.Enqueue(5, "not-a-status"));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Corrupt_or_non_array_queue_is_quarantined_and_new_queue_starts_empty()
    {
        var dir = TempDir("hn-status-corrupt-");
        try
        {
            var path = Path.Combine(dir, "status_queue.json");
            File.WriteAllText(path, "{broken json", new UTF8Encoding(false));
            var outbox = new CloudStatusOutbox(path);
            Assert.Empty(outbox.ReadAll());
            Assert.False(File.Exists(path));
            var corrupts = Directory.GetFiles(dir, "status_queue.json.corrupt-*");
            Assert.Single(corrupts);
            Assert.Equal("{broken json", File.ReadAllText(corrupts[0], Encoding.UTF8));

            File.WriteAllText(path, "{\"not\":\"an array\"}", new UTF8Encoding(false));
            Assert.Empty(outbox.ReadAll());
            Assert.Equal(2, Directory.GetFiles(dir, "status_queue.json.corrupt-*").Length);

            outbox.Enqueue(9, "accepted");
            Assert.Equal(1, outbox.Count);
            Assert.True(File.Exists(path));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Existing_unknown_fields_are_preserved_when_enqueueing_and_zero_task_and_empty_payload_are_omitted()
    {
        var dir = TempDir("hn-status-unknown-");
        try
        {
            var path = Path.Combine(dir, "status_queue.json");
            File.WriteAllText(path, "[{\"order_id\":1,\"status\":\"accepted\",\"queued_at\":\"2026-12-19 10:00:00\",\"qid\":\"old-qid\",\"custom_future\":{\"keep\":[1,2,3]}}]", new UTF8Encoding(false));
            var outbox = new CloudStatusOutbox(path);
            var before = Assert.Single(outbox.ReadAll());
            Assert.Equal("old-qid", before.Qid);
            Assert.Equal(2, before.Raw["custom_future"]!["keep"]![1]!.GetValue<int>());
            outbox.Enqueue(2, "abandoned");
            outbox.Enqueue(3, "sent", taskId: 0, payload: new JsonObject());
            using var raw = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            Assert.Equal(3, raw.RootElement.GetArrayLength());
            Assert.Equal(2, raw.RootElement[0].GetProperty("custom_future").GetProperty("keep")[1].GetInt32());
            Assert.False(raw.RootElement[2].TryGetProperty("task_id", out _));
            Assert.False(raw.RootElement[2].TryGetProperty("payload", out _));
            Assert.False(raw.RootElement[1].TryGetProperty("task_id", out _));
            Assert.True(outbox.Remove(before));
            Assert.Equal(new[] { 2, 3 }, outbox.ReadAll().Select(i => i.OrderId).ToArray());
            outbox.Clear();
            Assert.Equal(0, outbox.Count);
            Assert.False(File.Exists(path));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
