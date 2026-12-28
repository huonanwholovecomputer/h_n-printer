using System.Text.Json.Nodes;
using Hn.Persistence;
using Xunit;

namespace Hn.Persistence.Tests;

public class Batch3PersistenceTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-batch3-persist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
    }

    [Fact]
    public void OfflineOrderStore_sqlite_roundtrips_enqueue_retry_sync_and_abandon()
    {
        var dir = MakeTempDir();
        try
        {
            var store = OfflineOrderStore.ForDataDirectory(dir);
            Assert.Equal(0, store.PendingCount());

            var payload1 = new JsonObject { ["order_number"] = "HN20261228-L001", ["total_cost"] = 3.50 };
            var id1 = store.Enqueue("HN20261228-L001", "TEST-MEMBER-A", payload1, "离线暂存");
            var id2 = store.Enqueue("HN20261228-L002", "TEST-MEMBER-B", new JsonObject { ["order_number"] = "HN20261228-L002", ["total_cost"] = 1.20 });
            Assert.True(id1 > 0 && id2 > id1);
            Assert.Equal(2, store.PendingCount());

            // 同单号重复入队更新载荷不产生重复行
            var sameId = store.Enqueue("HN20261228-L001", "TEST-MEMBER-A", new JsonObject { ["order_number"] = "HN20261228-L001", ["total_cost"] = 4.00 }, "再次暂存");
            Assert.Equal(id1, sameId);
            Assert.Equal(2, store.PendingCount());

            store.MarkAttemptFailed(id1, "HTTP 502");
            var pending = store.ListPending();
            Assert.Equal(2, pending.Count);
            Assert.Equal(1, pending[0].Attempts);
            Assert.Equal("HTTP 502", pending[0].LastError);
            Assert.Contains("4", pending[0].PayloadJson);

            store.MarkSynced(id1, "HN20261228-0088");
            Assert.Equal(1, store.PendingCount());

            store.MarkAbandoned(id2, "测试作废");
            Assert.Equal(0, store.PendingCount());
            Assert.Empty(store.ListPending());
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void WorkspaceStateStore_saves_loads_and_handles_corrupt_json_safely()
    {
        var dir = MakeTempDir();
        try
        {
            Assert.Null(WorkspaceStateStore.Load(dir));

            var state = new SavedWorkspaceState
            {
                SelectedPrinter = "TEST-HP-1020",
                GlobalDpi = 600,
                StackMode = true,
                AutoPopupPrintList = false,
                ActiveTabIndex = 1,
                Tabs =
                {
                    new SavedWorkspaceTab
                    {
                        Title = "一单",
                        OrderNumber = "HN20261228-0001",
                        IsOrderReserved = true,
                        OwnerName = "TEST-MEMBER",
                        DeliveryEnabled = true,
                        DeliveryLocation = "图书馆",
                        Urgency = "高",
                        CoverPageEnabled = true,
                        Remark = "TEST-备注",
                        Files =
                        {
                            new SavedWorkspaceFile
                            {
                                Path = @"C:\dummy\a.pdf",
                                StagedPath = @"C:\dummy\a.pdf",
                                CopiesText = "2",
                                Duplex = "on",
                                PageRange = "1-3",
                                SimplexPages = "1",
                                BundleId = "GRP-1",
                                PageCount = 4,
                            },
                        },
                    },
                },
            };

            WorkspaceStateStore.Save(dir, state);
            var loaded = WorkspaceStateStore.Load(dir);
            Assert.NotNull(loaded);
            Assert.Equal("TEST-HP-1020", loaded!.SelectedPrinter);
            Assert.Equal(600, loaded.GlobalDpi);
            Assert.True(loaded.StackMode);
            Assert.False(loaded.AutoPopupPrintList);
            Assert.Equal(1, loaded.ActiveTabIndex);
            var tab = Assert.Single(loaded.Tabs);
            Assert.Equal("HN20261228-0001", tab.OrderNumber);
            Assert.True(tab.IsOrderReserved);
            Assert.Equal("图书馆", tab.DeliveryLocation);
            var file = Assert.Single(tab.Files);
            Assert.Equal("2", file.CopiesText);
            Assert.Equal("GRP-1", file.BundleId);

            // 坏 JSON 返回 null 不抛异常
            File.WriteAllText(WorkspaceStateStore.PathForDataDirectory(dir), "{not-valid-json");
            Assert.Null(WorkspaceStateStore.Load(dir));
        }
        finally { Cleanup(dir); }
    }
}
