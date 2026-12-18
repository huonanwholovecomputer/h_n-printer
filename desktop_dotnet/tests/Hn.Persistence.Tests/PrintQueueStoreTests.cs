using System.Text;
using System.Text.Json;

namespace Hn.Persistence.Tests;

public class PrintQueueStoreTests
{
    private sealed class TempConfig : IDisposable
    {
        public string Dir { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hn-queue-store-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(Dir, "print_config.json");

        public TempConfig()
        {
            Directory.CreateDirectory(Dir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static JsonElement Job(string name, int pageCount = 3)
    {
        var json = "{\"display_name\":\"" + name + "\",\"file_path\":\"C:\\\\tmp\\\\" + name + ".pdf\","
                   + "\"page_count\":" + pageCount + ",\"copies\":2,\"duplex\":\"on\",\"page_range\":\"\","
                   + "\"future_job_field\":{\"nested\":[1,\"二\"]}}";
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    [Fact]
    public void Missing_corrupt_non_object_and_missing_queue_follow_tolerant_read_contract()
    {
        using var temp = new TempConfig();
        var missing = PrintQueueStore.Read(temp.Path);
        Assert.False(missing.Exists);
        Assert.False(missing.Readable);
        Assert.Empty(missing.Items);
        Assert.Null(missing.Error);

        File.WriteAllText(temp.Path, "{ broken", Encoding.UTF8);
        var corrupt = PrintQueueStore.Read(temp.Path);
        Assert.True(corrupt.Exists);
        Assert.False(corrupt.Readable);
        Assert.NotNull(corrupt.Error);
        Assert.Empty(corrupt.Items);

        File.WriteAllText(temp.Path, "[1,2,3]", Encoding.UTF8);
        var arrayRoot = PrintQueueStore.Read(temp.Path);
        Assert.True(arrayRoot.Exists);
        Assert.True(arrayRoot.Readable);
        Assert.Equal("config root is not an object", arrayRoot.Error);
        Assert.Empty(arrayRoot.Items);

        File.WriteAllText(temp.Path, "{\"hello\":\"world\",\"print_queue\":\"not-array\"}", Encoding.UTF8);
        var noQueue = PrintQueueStore.Read(temp.Path);
        Assert.True(noQueue.Readable);
        Assert.Null(noQueue.Error);
        Assert.False(noQueue.HasQueue);
    }

    [Fact]
    public void Read_sanitizes_legacy_queue_and_preserves_unknown_fields_and_jobs()
    {
        using var temp = new TempConfig();
        File.WriteAllText(temp.Path, """
        {
          "unknown_top": {"中文": true, "n": [1, 2]},
          "print_queue": [
            {"id": "7", "tab": "t1", "created": "12.5", "custom_batch": {"keep": [1, "二"]},
             "jobs": [{"display_name": "a.pdf", "extra_job": 42}, "junk", {"display_name": "b.pdf"}]},
            {"id": 2, "tab": "empty", "jobs": []},
            {"id": 3, "jobs": ["not-object"]},
            {"id": 4, "created": 0, "resume": 0, "jobs": [{"display_name": "c.pdf"}]},
            {"id": 5, "jobs": [{"display_name": "d.pdf"}], "resume": false},
            {"id": 6, "jobs": [{"display_name": "e.pdf"}], "resume": 1},
            "bad"
          ]
        }
        """, Encoding.UTF8);
        var read = PrintQueueStore.Read(temp.Path);
        Assert.True(read.Readable);
        Assert.Null(read.Error);
        Assert.Equal(4, read.Count);
        Assert.Equal(new[] { 7, 4, 5, 6 }, read.Items.Select(i => i.Id));

        var first = read.Items[0];
        Assert.Equal("t1", first.Tab);
        Assert.Equal(12.5, first.Created);
        Assert.True(first.Resume); // 缺省 true
        Assert.Equal(2, first.Jobs.Count);
        Assert.Equal("a.pdf", first.Jobs[0].GetProperty("display_name").GetString());
        Assert.Equal(42, first.Jobs[0].GetProperty("extra_job").GetInt32());
        Assert.Equal("二", first.ExtensionData["custom_batch"].GetProperty("keep")[1].GetString());

        Assert.False(read.Items[1].Resume); // 显式 0/false 保持 false
        Assert.False(read.Items[2].Resume);
        Assert.True(read.Items[3].Resume); // 1 为真
    }

    [Fact]
    public void Enqueue_persists_atomically_preserves_top_level_and_enforces_resume_true()
    {
        using var temp = new TempConfig();
        File.WriteAllText(temp.Path, """
        {"printer":"Test Queue","price":{"bw":0.2},"print_queue":[
          {"id":9,"tab":"old","created":1.0,"resume":true,"jobs":[{"display_name":"old.pdf","old_extra":"keep"}]}
        ]}
        """, Encoding.UTF8);

        var batch = new QueuedPrintBatch
        {
            Tab = "忙时新单",
            Created = 100.5,
            Resume = false,
            Jobs = new List<JsonElement> { Job("new.pdf") },
        };
        batch.ExtensionData["batch_extra"] = JsonDocument.Parse("{\"a\":[1,\"二\"]}").RootElement.Clone();
        var queued = PrintQueueStore.Enqueue(temp.Path, batch);
        Assert.Equal(10, queued.Id);
        Assert.True(queued.Resume);
        Assert.Empty(Directory.GetFiles(temp.Dir, "*.tmp"));

        var text = File.ReadAllText(temp.Path);
        Assert.Contains("\"printer\": \"Test Queue\"", text);
        Assert.Contains("\"bw\": 0.2", text);
        Assert.Contains("\"printer\": \"Test Queue\"", text);
        using (var doc = JsonDocument.Parse(text))
        {
            Assert.Equal("Test Queue", doc.RootElement.GetProperty("printer").GetString());
            Assert.Equal(0.2, doc.RootElement.GetProperty("price").GetProperty("bw").GetDouble());
            var queue = doc.RootElement.GetProperty("print_queue");
            Assert.Equal(2, queue.GetArrayLength());
            Assert.Equal("keep", queue[0].GetProperty("jobs")[0].GetProperty("old_extra").GetString());
            Assert.Equal("二", queue[1].GetProperty("batch_extra").GetProperty("a")[1].GetString());
            Assert.Equal("new.pdf", queue[1].GetProperty("jobs")[0].GetProperty("display_name").GetString());
            Assert.Equal("二", queue[1].GetProperty("jobs")[0].GetProperty("future_job_field").GetProperty("nested")[1].GetString());
        }

        var read = PrintQueueStore.Read(temp.Path);
        Assert.Equal(new[] { 9, 10 }, read.Items.Select(i => i.Id));
        Assert.True(read.Items[1].Resume);

        // 缺省 id 自动递增；显式不冲突 id 保留；冲突 id 改分配
        var auto = PrintQueueStore.Enqueue(temp.Path, new QueuedPrintBatch { Jobs = new List<JsonElement> { Job("auto.pdf") } });
        Assert.Equal(11, auto.Id);
        var explicitId = PrintQueueStore.Enqueue(temp.Path, new QueuedPrintBatch { Id = 20, Jobs = new List<JsonElement> { Job("x.pdf") } });
        Assert.Equal(20, explicitId.Id);
        var duplicate = PrintQueueStore.Enqueue(temp.Path, new QueuedPrintBatch { Id = 20, Jobs = new List<JsonElement> { Job("y.pdf") } });
        Assert.Equal(21, duplicate.Id);
        Assert.Equal(22, PrintQueueStore.NextId(temp.Path));
        Assert.Equal(5, PrintQueueStore.Read(temp.Path).Count);
    }

    [Fact]
    public void Enqueue_rejects_empty_jobs_and_writes_nothing()
    {
        using var temp = new TempConfig();
        File.WriteAllText(temp.Path, "{\"printer\":\"Q\"}");
        var before = File.ReadAllBytes(temp.Path);
        var ex = Assert.Throws<ArgumentException>(() =>
            PrintQueueStore.Enqueue(temp.Path, new QueuedPrintBatch { Jobs = new List<JsonElement> { JsonDocument.Parse("1").RootElement.Clone() } }));
        Assert.Contains("空 jobs", ex.Message);
        Assert.Equal(before, File.ReadAllBytes(temp.Path));
        Assert.Empty(Directory.GetFiles(temp.Dir, "*.tmp"));
    }

    [Fact]
    public void Enqueue_creates_config_when_missing_and_remove_updates_queue_only()
    {
        using var temp = new TempConfig();
        var queued = PrintQueueStore.Enqueue(temp.Path, new QueuedPrintBatch { Tab = "t", Jobs = new List<JsonElement> { Job("a.pdf") } });
        Assert.Equal(1, queued.Id);
        Assert.True(File.Exists(temp.Path));
        Assert.True(PrintQueueStore.Remove(temp.Path, 1));
        var read = PrintQueueStore.Read(temp.Path);
        Assert.True(read.Readable);
        Assert.Empty(read.Items);
        using var doc = JsonDocument.Parse(File.ReadAllText(temp.Path));
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("print_queue").ValueKind);

        File.WriteAllText(temp.Path, "{\"unknown\":{\"k\":\"v\"},\"print_queue\":[{\"id\":1,\"tab\":\"t\",\"resume\":true,\"jobs\":[{\"display_name\":\"a.pdf\"}]},{\"id\":2,\"jobs\":[{\"display_name\":\"b.pdf\"}]}]}");
        var before = File.ReadAllText(temp.Path);
        Assert.False(PrintQueueStore.Remove(temp.Path, 99));
        Assert.Equal(before, File.ReadAllText(temp.Path));
        Assert.True(PrintQueueStore.Remove(temp.Path, 1));
        var remaining = PrintQueueStore.Read(temp.Path);
        Assert.Equal(new[] { 2 }, remaining.Items.Select(i => i.Id));
        Assert.Contains("unknown", File.ReadAllText(temp.Path));
        Assert.False(PrintQueueStore.Remove(temp.Path + ".missing", 1));
    }

    [Fact]
    public void Mutations_refuse_corrupt_or_non_object_config_without_overwriting()
    {
        using var temp = new TempConfig();
        foreach (var bad in new[] { "{ broken", "[]", "\"text\"" })
        {
            File.WriteAllText(temp.Path, bad, Encoding.UTF8);
            var before = File.ReadAllBytes(temp.Path);
            Assert.Throws<InvalidDataException>(() =>
                PrintQueueStore.Enqueue(temp.Path, new QueuedPrintBatch { Jobs = new List<JsonElement> { Job("a.pdf") } }));
            Assert.Throws<InvalidDataException>(() => PrintQueueStore.Remove(temp.Path, 1));
            Assert.Throws<InvalidDataException>(() =>
                PrintQueueStore.Write(temp.Path, new[] { new QueuedPrintBatch { Id = 1, Jobs = new List<JsonElement> { Job("a.pdf") } } }));
            Assert.Equal(before, File.ReadAllBytes(temp.Path));
            Assert.Empty(Directory.GetFiles(temp.Dir, "*.tmp"));
        }
    }
}
