using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Station;

namespace Hn.Station.Console.Tests;

public class StationSettingsLogTests
{
    [Fact]
    public void Settings_defaults_follow_config_and_cloud_contract()
    {
        var preview = ConsoleScenarios.Create("awaiting_flip");
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Printers = preview.Printers,
        };
        var vm = new StationSettingsViewModel(controller, preview.CloudState);
        Assert.True(vm.IsConfigOk);
        Assert.True(vm.IsRealMode);
        Assert.False(vm.IsDryRun);
        Assert.Equal("TEST-Printer-A4", vm.SelectedPrinter);
        Assert.Equal("A4", vm.SelectedPaperRaw);
        Assert.Equal("manual", vm.SelectedDuplex);
        Assert.True(vm.IsDuplexManual);
        Assert.False(vm.IsDuplexNone);
        Assert.False(vm.IsDuplexAuto);
        Assert.False(vm.IsAutoStartMode);
        Assert.True(vm.IsManualStartMode);
        Assert.Equal("TEST 主机 A", vm.StationName);
        Assert.Equal("TEST-OWNER", vm.OwnerName);
        Assert.Equal("一楼大厅", vm.Location);
        Assert.Equal("20", vm.MaxQueueText);
        Assert.Equal("保存并同步云端", vm.SaveButtonText);
        Assert.Equal("", vm.FeedbackMessage);
        Assert.True(vm.CanSave);
        Assert.True(vm.CanEdit);
        Assert.True(vm.CanCancel);
        Assert.False(vm.IsSaved);
        Assert.False(vm.IsBusy);
        Assert.Equal(3, vm.Printers.Count);
        Assert.Equal(new[] { "none", "auto", "manual" }, vm.DuplexChoices.Select(x => x.Value).ToArray());
        Assert.Equal(new[] { "仅单面（拒接双面单）", "自动双面（无人值守）", "手动双面（第 2 趟人工翻纸）" }, vm.DuplexChoices.Select(x => x.Label).ToArray());
        Assert.Equal("默认（跟随打印机）", vm.PaperChoices.Single(x => x.Value == "").Label);
        Assert.Equal("A4", vm.PaperChoices[0].ToString());
        Assert.Contains(vm.PaperChoices, x => x.Value == "LETTER" && x.Label == "Letter");

        // 无 cloud：回退 config；原配置的打印机不在列表时保留到首位。
        using var workspace = new TempWorkspace();
        var cfg = workspace.SaveConfig(c =>
        {
            c.DryRun = true;
            c.PrinterName = "OLD-QUEUE";
            c.Paper = "";
            c.StationName = "TEST 旧主机";
        });
        var controller2 = new FakeConsoleController
        {
            Config = cfg,
            ConfigPath = workspace.ConfigPath,
            Printers = new[] { "TEST-Printer-A4" },
        };
        var vm2 = new StationSettingsViewModel(controller2, null);
        Assert.True(vm2.IsDryRun);
        Assert.False(vm2.IsRealMode);
        Assert.Equal("OLD-QUEUE", vm2.Printers[0]);
        Assert.Equal("OLD-QUEUE", vm2.SelectedPrinter);
        Assert.Equal("A4", vm2.SelectedPaperRaw);
        Assert.Equal("none", vm2.SelectedDuplex);
        Assert.True(vm2.IsAutoStartMode);
        Assert.False(vm2.IsManualStartMode);
        Assert.Equal("TEST 旧主机", vm2.StationName);
        Assert.Equal("", vm2.OwnerName);
        Assert.Equal("", vm2.Location);
        Assert.Equal("20", vm2.MaxQueueText);
    }

    [Fact]
    public async Task Settings_config_missing_validation_and_save_feedback()
    {
        using var workspace = new TempWorkspace();
        var missing = new FakeConsoleController
        {
            Config = null,
            ConfigPath = Path.Combine(workspace.Root, "missing.json"),
            Printers = Array.Empty<string>(),
        };
        var broken = new StationSettingsViewModel(missing, null);
        Assert.False(broken.IsConfigOk);
        Assert.False(broken.CanSave);
        Assert.False(broken.CanEdit);
        Assert.True(broken.CanCancel);
        Assert.Equal("error", broken.FeedbackTone);
        Assert.Contains("读取配置失败", broken.FeedbackMessage);
        Assert.False(await broken.SaveAsync());
        Assert.Empty(missing.SettingsDrafts);

        var preview = ConsoleScenarios.Create("awaiting_flip");
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Printers = preview.Printers,
        };
        var vm = new StationSettingsViewModel(controller, preview.CloudState);
        vm.MaxQueueText = "abc";
        Assert.False(await vm.SaveAsync());
        Assert.Equal("队列上限必须是整数（1..100）", vm.FeedbackMessage);
        Assert.Equal("error", vm.FeedbackTone);
        Assert.Empty(controller.SettingsDrafts);

        vm.MaxQueueText = "0";
        Assert.False(await vm.SaveAsync());
        Assert.Equal("队列上限必须在 1..100 之间", vm.FeedbackMessage);
        vm.MaxQueueText = "101";
        Assert.False(await vm.SaveAsync());
        Assert.Equal("队列上限必须在 1..100 之间", vm.FeedbackMessage);
        Assert.Empty(controller.SettingsDrafts);

        vm.MaxQueueText = "20";
        vm.SelectedPrinter = "";
        Assert.False(await vm.SaveAsync());
        Assert.Equal("真机模式必须选择或填写 Windows 打印队列名", vm.FeedbackMessage);
        Assert.Empty(controller.SettingsDrafts);

        vm.DryRun = true;
        vm.SelectedPrinter = "";
        vm.SelectedPaperRaw = "LETTER";
        vm.SelectedDuplex = "auto";
        vm.AutoStart = false;
        vm.StationName = "  TEST 主机 B  ";
        vm.OwnerName = "  TEST-OWNER  ";
        vm.Location = "  二楼  ";
        vm.MaxQueueText = " 35 ";
        Assert.False(vm.IsRealMode);
        Assert.True(vm.IsDryRun);

        var gate = new TaskCompletionSource<ControlResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SaveSettingsHandler = (_, _) => gate.Task;
        var saving = vm.SaveAsync();
        Assert.True(vm.IsBusy);
        Assert.False(vm.CanSave);
        Assert.False(vm.CanEdit);
        Assert.False(vm.CanCancel);
        Assert.Equal("正在保存…", vm.SaveButtonText);
        Assert.Equal("正在写入配置并同步云端档案…", vm.FeedbackMessage);
        Assert.Equal("info", vm.FeedbackTone);
        Assert.False(await vm.SaveAsync());
        Assert.Equal("正在保存，请稍候…", vm.FeedbackMessage);
        Assert.Single(controller.SettingsDrafts);

        gate.SetResult(new ControlResult(true, "站点档案与能力已同步到云端 · 本机配置已更新（如切换真机/打印机，重启后台任务生效）"));
        Assert.True(await saving);
        var draft = Assert.Single(controller.SettingsDrafts);
        Assert.True(draft.DryRun);
        Assert.Equal("", draft.PrinterName);
        Assert.Equal("LETTER", draft.Paper);
        Assert.Equal("auto", draft.DuplexMode);
        Assert.False(draft.AutoStart);
        Assert.Equal("TEST 主机 B", draft.StationName);
        Assert.Equal("TEST-OWNER", draft.OwnerName);
        Assert.Equal("二楼", draft.Location);
        Assert.Equal(35, draft.MaxQueue);
        Assert.False(vm.IsBusy);
        Assert.True(vm.IsSaved);
        Assert.Equal("站点档案与能力已同步到云端 · 本机配置已更新（如切换真机/打印机，重启后台任务生效）", vm.SavedMessage);
        Assert.Equal("ok", vm.FeedbackTone);
        Assert.True(vm.CanSave);
        Assert.Equal("保存并同步云端", vm.SaveButtonText);

        // 失败反馈：保持窗口（VM 不关闭）、恢复可保存。
        controller.SaveSettingsHandler = (_, _) => Task.FromResult(new ControlResult(false, "真机校验失败：打印队列不存在", "PRINTER_NOT_FOUND"));
        Assert.False(await vm.SaveAsync());
        Assert.False(vm.IsSaved);
        Assert.False(vm.IsBusy);
        Assert.Equal("真机校验失败：打印队列不存在", vm.FeedbackMessage);
        Assert.Equal("error", vm.FeedbackTone);
        Assert.True(vm.CanSave);
        Assert.Equal(2, controller.SettingsDrafts.Count);

        controller.SaveSettingsHandler = (_, _) => Task.FromException<ControlResult>(new InvalidOperationException("boom"));
        Assert.False(await vm.SaveAsync());
        Assert.Equal("保存失败：boom", vm.FeedbackMessage);
        Assert.Equal("error", vm.FeedbackTone);
        Assert.True(vm.CanSave);
    }

    [Fact]
    public async Task Settings_close_cancels_inflight_save_and_is_idempotent()
    {
        var preview = ConsoleScenarios.Create("awaiting_flip");
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Printers = preview.Printers,
            SaveSettingsHandler = async (_, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new ControlResult(true, "never");
            },
        };
        var vm = new StationSettingsViewModel(controller, preview.CloudState);
        var save = vm.SaveAsync();
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (controller.SettingsDrafts.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Single(controller.SettingsDrafts);
        vm.Close();
        Assert.True(vm.IsClosed);
        Assert.False(vm.CanSave);
        Assert.False(vm.CanEdit);
        Assert.False(vm.CanCancel);
        Assert.False(await save.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(await vm.SaveAsync());
        Assert.Single(controller.SettingsDrafts);
        vm.Close();
        Assert.True(vm.IsClosed);
    }

    [Fact]
    public async Task Log_view_model_loads_150_lines_copies_reports_and_closes()
    {
        using var workspace = new TempWorkspace();
        var cfg = workspace.SaveConfig();
        var lines = new[] { "2026-12-30 20:00:00 INFO line-1", "2026-12-30 20:00:01 WARNING line-2", "2026-12-30 20:00:02 ERROR 中文行" };
        var controller = new FakeConsoleController
        {
            Config = cfg,
            ConfigPath = workspace.ConfigPath,
            Logs = lines,
        };
        var vm = new StationLogViewModel(controller);
        Assert.Equal(Path.Combine(cfg.LogsDir, "station.log"), vm.LogPathText);
        Assert.Equal("", vm.LogText);
        Assert.Equal(0, vm.LineCount);
        Assert.False(vm.CanCopy);
        await vm.LoadAsync();
        Assert.Equal(1, controller.ReadLogsCount);
        Assert.Equal(150, controller.LastReadLogMaxLines);
        Assert.Equal(3, vm.LineCount);
        Assert.Equal(string.Join(Environment.NewLine, lines), vm.LogText);
        Assert.Equal(vm.LogText, vm.CopyText);
        Assert.True(vm.CanCopy);
        Assert.Equal("已加载最近 3 行", vm.FeedbackMessage);
        Assert.Equal("ok", vm.FeedbackTone);
        vm.NotifyCopied();
        Assert.Equal("已复制全部日志（3 行）", vm.FeedbackMessage);
        Assert.Equal("ok", vm.FeedbackTone);
        vm.NotifyCopyFailed("剪贴板被占用");
        Assert.Equal("复制失败：剪贴板被占用", vm.FeedbackMessage);
        Assert.Equal("error", vm.FeedbackTone);

        controller.Logs = Array.Empty<string>();
        await vm.LoadAsync();
        Assert.Equal(0, vm.LineCount);
        Assert.Equal(StationLogViewModel.EmptyText, vm.LogText);
        Assert.Equal("", vm.CopyText);
        Assert.False(vm.CanCopy);
        Assert.Equal("暂无日志", vm.FeedbackMessage);
        Assert.Equal("muted", vm.FeedbackTone);
        vm.NotifyCopied();
        Assert.Equal("当前没有可复制的日志", vm.FeedbackMessage);
        Assert.Equal("warn", vm.FeedbackTone);

        controller.ReadLogsHandler = () => throw new IOException("读取被拒绝");
        await vm.LoadAsync();
        Assert.Equal(StationLogViewModel.EmptyText, vm.LogText);
        Assert.Equal("读取被拒绝", vm.LastLoadError);
        Assert.Equal("读取日志失败：读取被拒绝", vm.FeedbackMessage);
        Assert.Equal("error", vm.FeedbackTone);

        vm.Close();
        Assert.True(vm.IsClosed);
        Assert.False(vm.CanRefresh);
        Assert.False(vm.CanCopy);
        var before = controller.ReadLogsCount;
        await vm.LoadAsync();
        Assert.Equal(before, controller.ReadLogsCount);
        vm.Close();
        Assert.True(vm.IsClosed);
    }

    [Fact]
    public async Task Log_view_model_close_discards_late_load_result()
    {
        using var workspace = new TempWorkspace();
        var cfg = workspace.SaveConfig();
        using var gate = new ManualResetEventSlim(false);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new FakeConsoleController
        {
            Config = cfg,
            ConfigPath = workspace.ConfigPath,
            ReadLogsHandler = () =>
            {
                started.TrySetResult(true);
                gate.Wait(TimeSpan.FromSeconds(5));
                return new[] { "late line" };
            },
        };
        var vm = new StationLogViewModel(controller);
        var load = vm.LoadAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        vm.Close();
        gate.Set();
        await load.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.IsClosed);
        Assert.Equal("", vm.LogText);
        Assert.Equal(0, vm.LineCount);
        Assert.Equal("正在读取日志…", vm.FeedbackMessage);
    }

    [Fact]
    public async Task Station_console_controller_save_settings_updates_local_and_syncs_cloud()
    {
        using var workspace = new TempWorkspace();
        var cfg = workspace.SaveConfig(c =>
        {
            c.StationId = "station-ui-test";
            c.StationName = "TEST 旧名称";
            c.Token = "TEST-TOKEN";
            c.DryRun = true;
            c.PrinterName = "";
            c.Paper = "A4";
            c.DuplexMode = "none";
            c.AutoStart = true;
        });
        var transport = new FakeCloudTransport();
        var control = new StationControl(cfg, transport, queueChecker: _ => new PrinterQueueStatus(true, "打印队列正常"));
        var controller = new StationConsoleController(workspace.ConfigPath, control);
        var vm = new StationSettingsViewModel(controller, null);
        vm.DryRun = false;
        vm.SelectedPrinter = "TEST-QUEUE-A4";
        vm.SelectedPaperRaw = "LETTER";
        vm.SelectedDuplex = "manual";
        vm.AutoStart = false;
        vm.StationName = "TEST 主机 B";
        vm.OwnerName = "TEST-OWNER";
        vm.Location = "二楼";
        vm.MaxQueueText = "30";

        Assert.True(await vm.SaveAsync());
        Assert.Equal(2, transport.Requests.Count);
        var register = transport.Requests[0];
        Assert.Equal("POST", register.Method);
        Assert.EndsWith("/api/station/register", register.Url);
        Assert.Equal("1", register.Headers!["X-Station-API"]);
        Assert.Equal("TEST-TOKEN", register.Headers["X-Printer-Token"]);
        Assert.Equal("station-ui-test", register.Headers["X-Station-Id"]);
        var body = JsonNode.Parse(Encoding.UTF8.GetString(register.Body!))!.AsObject();
        Assert.Equal("station-ui-test", body["station_id"]?.GetValue<string>());
        Assert.Equal("TEST 主机 B", body["name"]?.GetValue<string>());
        Assert.Equal("TEST-OWNER", body["owner_name"]?.GetValue<string>());
        Assert.Equal("二楼", body["location"]?.GetValue<string>());
        Assert.Equal(30, body["max_queue"]?.GetValue<int>());
        Assert.False(body["auto_start"]?.GetValue<bool>());
        Assert.Equal("manual", body["capabilities"]!["duplex"]?.GetValue<string>());
        Assert.False(body["capabilities"]!["auto_start"]?.GetValue<bool>());

        var bind = transport.Requests[1];
        Assert.Equal("POST", bind.Method);
        Assert.EndsWith("/api/printer/bind_owner", bind.Url);
        var bindBody = JsonNode.Parse(Encoding.UTF8.GetString(bind.Body!))!.AsObject();
        Assert.Equal("station-ui-test", bindBody["client_id"]?.GetValue<string>());
        Assert.Equal("TEST-OWNER", bindBody["owner_name"]?.GetValue<string>());

        var savedCfg = StationConfig.Load(workspace.ConfigPath);
        Assert.False(savedCfg.DryRun);
        Assert.Equal("TEST-QUEUE-A4", savedCfg.PrinterName);
        Assert.Equal("LETTER", savedCfg.Paper);
        Assert.Equal("TEST 主机 B", savedCfg.StationName);
        Assert.Equal("manual", savedCfg.DuplexMode);
        Assert.False(savedCfg.AutoStart);
        Assert.False(controller.Config!.DryRun);
        Assert.Equal("TEST-QUEUE-A4", controller.Config.PrinterName);
        Assert.Contains("站点档案与能力已同步到云端", vm.SavedMessage);
        Assert.Contains("本机配置已更新", vm.SavedMessage);
    }

    [Fact]
    public async Task Station_console_controller_cloud_failure_keeps_local_changes_and_empty_owner_skips_bind()
    {
        using var workspace = new TempWorkspace();
        var cfg = workspace.SaveConfig(c =>
        {
            c.StationId = "station-ui-test";
            c.DryRun = true;
            c.PrinterName = "";
            c.Paper = "A4";
        });
        var transport = new FakeCloudTransport { FailRegister = true };
        var control = new StationControl(cfg, transport, queueChecker: _ => new PrinterQueueStatus(true, "打印队列正常"));
        var controller = new StationConsoleController(workspace.ConfigPath, control);
        var vm = new StationSettingsViewModel(controller, null)
        {
            DryRun = false,
            SelectedPrinter = "TEST-QUEUE-A4",
            SelectedPaperRaw = "A4",
            SelectedDuplex = "none",
            AutoStart = true,
            StationName = "TEST 主机 C",
            OwnerName = "",
            Location = "",
            MaxQueueText = "20",
        };
        Assert.False(await vm.SaveAsync());
        Assert.Equal("error", vm.FeedbackTone);
        Assert.Contains("本机配置已保存，但云端能力同步失败：", vm.FeedbackMessage);
        Assert.Single(transport.Requests);
        Assert.EndsWith("/api/station/register", transport.Requests[0].Url);
        var savedCfg = StationConfig.Load(workspace.ConfigPath);
        Assert.False(savedCfg.DryRun);
        Assert.Equal("TEST-QUEUE-A4", savedCfg.PrinterName);
        Assert.Equal("TEST 主机 C", savedCfg.StationName);

        // 所有者留空：只注册站点档案，不调用 bind_owner。
        transport.FailRegister = false;
        transport.Requests.Clear();
        Assert.True(await vm.SaveAsync());
        Assert.Single(transport.Requests);
        Assert.EndsWith("/api/station/register", transport.Requests[0].Url);
        var body = JsonNode.Parse(Encoding.UTF8.GetString(transport.Requests[0].Body!))!.AsObject();
        Assert.Equal("", body["owner_name"]?.GetValue<string>());
    }

    private sealed class FakeCloudTransport : ICloudTransport
    {
        public List<(string Method, string Url, Dictionary<string, string>? Headers, byte[]? Body)> Requests { get; } = new();
        public bool FailRegister { get; set; }

        public Task<CloudHttpResponse> RequestAsync(
            string method, string url, IReadOnlyDictionary<string, string>? headers = null,
            byte[]? body = null, CancellationToken ct = default)
        {
            var copy = headers is null ? null : new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
            Requests.Add((method, url, copy, body));
            if (url.EndsWith("/api/station/register", StringComparison.Ordinal) && FailRegister)
            {
                var fail = new JsonObject
                {
                    ["success"] = false,
                    ["code"] = "CODE_INVALID",
                    ["message"] = "模拟云端失败",
                };
                return Task.FromResult(new CloudHttpResponse(400, Encoding.UTF8.GetBytes(fail.ToJsonString())));
            }
            var ok = url.EndsWith("/api/printer/bind_owner", StringComparison.Ordinal)
                ? new JsonObject { ["success"] = true, ["message"] = "所有者已绑定" }
                : new JsonObject { ["success"] = true, ["message"] = "站点档案与能力已同步到云端" };
            return Task.FromResult(new CloudHttpResponse(200, Encoding.UTF8.GetBytes(ok.ToJsonString())));
        }

        public Task<CloudDownloadResult> DownloadToFileAsync(
            string url, string destinationPath, IReadOnlyDictionary<string, string>? headers = null,
            long maxBytes = 100 * 1024 * 1024, CancellationToken ct = default)
            => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
