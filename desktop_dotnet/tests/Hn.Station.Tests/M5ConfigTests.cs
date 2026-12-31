using System.Text;
using System.Text.Json.Nodes;
using Hn.Station;

namespace Hn.Station.Tests;

public class M5ConfigTests
{
    private static StationConfig ValidConfig(string dataDir = "data") => new()
    {
        StationId = "STATION-T3-TEST",
        Token = "TEST-TOKEN",
        ApiUrl = "http://127.0.0.1:5000",
        DataDir = dataDir,
        DryRun = true,
    };

    [Fact]
    public void Defaults_MatchPythonContract()
    {
        var cfg = new StationConfig();
        Assert.Equal("", cfg.StationId);
        Assert.Equal("", cfg.StationName);
        Assert.Equal(StationConfig.DefaultApiUrl, cfg.ApiUrl);
        Assert.Equal("http://127.0.0.1:5000", cfg.ApiUrl);
        Assert.Equal("", cfg.Token);
        Assert.True(cfg.DryRun);
        Assert.Equal("data", cfg.DataDir);
        Assert.Equal(5.0, cfg.PollIntervalSeconds);
        Assert.Equal(10.0, cfg.HttpTimeoutSeconds);
        Assert.Equal(1, cfg.MaxTasksPerPoll);
        Assert.Equal("/api/pull_queued_orders", cfg.PullPath);
        Assert.Equal("/api/station/event", cfg.EventPath);
        Assert.False(cfg.AllowRemote);
        Assert.Equal("INFO", cfg.LogLevel);
        Assert.Equal("", cfg.PrinterName);
        Assert.Equal("A4", cfg.Paper);
        Assert.Equal("none", cfg.DuplexMode);
        Assert.True(cfg.AutoStart);
        Assert.True(cfg.SecondRotate180);
        Assert.Equal("", cfg.ConfigPath);
        Assert.Equal(StationConfig.DefaultConfigName, "station_config.json");
        Assert.Equal("STATION-T3-DRYRUN", StationConfig.DefaultStationId);
        Assert.Equal("CHANGE-ME-LOCAL-TOKEN", StationConfig.DefaultToken);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "station_config.json"), StationConfig.DefaultConfigPath());
        Assert.Throws<ArgumentException>(() => cfg.Validate());
    }

    [Fact]
    public void SaveLoad_RoundTrip_Atomic_AndRelativeDataDir()
    {
        using var temp = new TempDir();
        var configPath = Path.Combine(temp.Path, "nested", "station.json");
        var cfg = new StationConfig
        {
            StationId = "STATION-T3-TEST",
            StationName = "T3 验证站点",
            ApiUrl = "http://127.0.0.1:5000",
            Token = "TEST-TOKEN",
            DryRun = true,
            DataDir = "data-rel",
            PollIntervalSeconds = 0.2,
            HttpTimeoutSeconds = 2.0,
            MaxTasksPerPoll = 5,
            LogLevel = "debug",
            PrinterName = "  TEST-PRINTER  ",
            Paper = "a4",
            DuplexMode = "MANUAL",
            AutoStart = false,
            SecondRotate180 = false,
        };

        var written = cfg.Save(configPath);
        Assert.Equal(Path.GetFullPath(configPath), written);
        Assert.True(File.Exists(configPath));
        Assert.False(File.Exists(configPath + ".tmp"));
        Assert.Equal(Path.GetFullPath(configPath), cfg.ConfigPath);

        var raw = File.ReadAllText(configPath, Encoding.UTF8);
        Assert.Contains("T3 验证站点", raw);
        Assert.DoesNotContain("\\u", raw);
        Assert.Contains("\"dry_run\": true", raw);
        Assert.DoesNotContain("config_path", raw);

        var loaded = StationConfig.Load(configPath);
        Assert.Equal(cfg.StationId, loaded.StationId);
        Assert.Equal("T3 验证站点", loaded.StationName);
        Assert.Equal(cfg.ApiUrl, loaded.ApiUrl);
        Assert.Equal(cfg.Token, loaded.Token);
        Assert.True(loaded.DryRun);
        Assert.Equal(0.2, loaded.PollIntervalSeconds);
        Assert.Equal(2.0, loaded.HttpTimeoutSeconds);
        Assert.Equal(5, loaded.MaxTasksPerPoll);
        Assert.Equal("DEBUG", loaded.LogLevel);
        Assert.Equal("TEST-PRINTER", loaded.PrinterName);
        Assert.Equal("A4", loaded.Paper);
        Assert.Equal("manual", loaded.DuplexMode);
        Assert.False(loaded.AutoStart);
        Assert.False(loaded.SecondRotate180);
        Assert.Equal(Path.GetFullPath(configPath), loaded.ConfigPath);
        Assert.Equal(Path.GetFullPath(Path.Combine(temp.Path, "nested", "data-rel")), loaded.DataDirPath);
        Assert.Equal(Path.Combine(loaded.DataDirPath, "files"), loaded.FilesDir);
        Assert.Equal(Path.Combine(loaded.DataDirPath, "dryrun"), loaded.DryrunDir);
        Assert.Equal(Path.Combine(loaded.DataDirPath, "logs"), loaded.LogsDir);
        Assert.Equal(Path.Combine(loaded.DataDirPath, "station_ledger.sqlite3"), loaded.LedgerPath);

        // 原子保存会覆盖旧内容且不留临时文件
        loaded.StationName = "第二次保存";
        loaded.Save();
        Assert.False(File.Exists(configPath + ".tmp"));
        Assert.Equal("第二次保存", StationConfig.Load(configPath).StationName);

        // UTF-8 BOM 可读
        var bomPath = Path.Combine(temp.Path, "nested", "bom.json");
        File.WriteAllText(bomPath, File.ReadAllText(configPath, Encoding.UTF8), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal("第二次保存", StationConfig.Load(bomPath).StationName);

        // 未知键被忽略
        var extraPath = Path.Combine(temp.Path, "nested", "extra.json");
        File.WriteAllText(extraPath, raw.Replace("{\n", "{\n  \"future_key\": 42,\n"), Encoding.UTF8);
        Assert.Equal(cfg.StationId, StationConfig.Load(extraPath).StationId);

        // EnsureDirs
        var dirCfg = new StationConfig
        {
            StationId = "STATION-T3-TEST",
            Token = "TEST-TOKEN",
            ConfigPath = Path.Combine(temp.Path, "cfgdir", "station.json"),
            DataDir = "data",
        };
        dirCfg.EnsureDirs();
        Assert.True(Directory.Exists(dirCfg.DataDirPath));
        Assert.True(Directory.Exists(dirCfg.FilesDir));
        Assert.True(Directory.Exists(dirCfg.DryrunDir));
        Assert.True(Directory.Exists(dirCfg.LogsDir));
        Assert.Equal(Path.GetFullPath(Path.Combine(temp.Path, "cfgdir", "data")), dirCfg.DataDirPath);
    }

    [Fact]
    public void Load_ErrorPaths_AndFromJsonObject_StrictTypes()
    {
        using var temp = new TempDir();
        Assert.Throws<FileNotFoundException>(() => StationConfig.Load(Path.Combine(temp.Path, "missing.json")));

        var badJson = Path.Combine(temp.Path, "bad.json");
        File.WriteAllText(badJson, "{not json", Encoding.UTF8);
        Assert.Throws<ArgumentException>(() => StationConfig.Load(badJson));

        var arrayJson = Path.Combine(temp.Path, "array.json");
        File.WriteAllText(arrayJson, "[1,2,3]", Encoding.UTF8);
        Assert.Throws<ArgumentException>(() => StationConfig.Load(arrayJson));

        var invalidCfg = Path.Combine(temp.Path, "invalid.json");
        File.WriteAllText(invalidCfg, "{\"station_id\":\"STATION-T3-TEST\",\"token\":\"T\",\"api_url\":\"http://192.0.2.1:5000\"}", Encoding.UTF8);
        Assert.Throws<ArgumentException>(() => StationConfig.Load(invalidCfg));

        var defaults = StationConfig.FromJsonObject((JsonObject)JsonNode.Parse("{\"station_id\":\"STATION-T3-TEST\"}")!);
        Assert.Equal("STATION-T3-TEST", defaults.StationId);
        Assert.Equal(StationConfig.DefaultApiUrl, defaults.ApiUrl);
        Assert.True(defaults.DryRun);
        Assert.Equal("data", defaults.DataDir);
        Assert.Equal(1, defaults.MaxTasksPerPoll);
        Assert.Equal("A4", defaults.Paper);
        Assert.Equal("", defaults.ConfigPath);

        var invalidDocs = new[]
        {
            "{\"station_id\":123}",
            "{\"dry_run\":\"true\"}",
            "{\"poll_interval_seconds\":\"5\"}",
            "{\"poll_interval_seconds\":true}",
            "{\"http_timeout_seconds\":false}",
            "{\"max_tasks_per_poll\":1.5}",
            "{\"max_tasks_per_poll\":true}",
            "{\"max_tasks_per_poll\":\"1\"}",
            "{\"log_level\":5}",
            "{\"paper\":null}",
            "{\"allow_remote\":0}",
            "{\"second_rotate_180\":\"yes\"}",
            "{\"pull_path\":[\"/x\"]}",
        };
        foreach (var doc in invalidDocs)
        {
            var obj = (JsonObject)JsonNode.Parse(doc)!;
            Assert.Throws<ArgumentException>(() => StationConfig.FromJsonObject(obj));
        }

        // 合法 int 可作 float 读取；合法 bool/字符串/数字各归其位
        var ok = StationConfig.FromJsonObject((JsonObject)JsonNode.Parse(
            "{\"poll_interval_seconds\":5,\"http_timeout_seconds\":10,\"max_tasks_per_poll\":3,\"paper\":\"B5\",\"duplex_mode\":\"auto\"}")!);
        Assert.Equal(5.0, ok.PollIntervalSeconds);
        Assert.Equal(10.0, ok.HttpTimeoutSeconds);
        Assert.Equal(3, ok.MaxTasksPerPoll);
        Assert.Equal("B5", ok.Paper);
        Assert.Equal("auto", ok.DuplexMode);
    }

    [Fact]
    public void Validate_RulesTable()
    {
        // 首先确认基准配置能通过
        ValidConfig().Validate();

        void Bad(Action<StationConfig> mutate, string label)
        {
            var cfg = ValidConfig();
            mutate(cfg);
            var ex = Record.Exception(() => cfg.Validate());
            Assert.True(ex is ArgumentException, $"{label}: 期望 ArgumentException，实际 {ex?.GetType().Name ?? "无异常"}");
        }

        Bad(c => c.StationId = "bad id", "station id 空格");
        Bad(c => c.StationId = "", "station id 空");
        Bad(c => c.StationId = "-station", "station id 首字符");
        Bad(c => c.StationId = new string('a', 65), "station id 过长");
        Bad(c => c.Token = "", "token 空");
        Bad(c => c.Token = "   ", "token 空白");
        Bad(c => c.ApiUrl = "ftp://127.0.0.1:5000", "url scheme ftp");
        Bad(c => c.ApiUrl = "127.0.0.1:5000", "url 无 scheme");
        Bad(c => c.ApiUrl = "http://", "url 无主机");
        Bad(c => c.ApiUrl = "http:///path", "url 空 authority");
        Bad(c => c.ApiUrl = "http://127.0.0.1:5000?a=1", "url query");
        Bad(c => c.ApiUrl = "http://127.0.0.1:5000#frag", "url fragment");
        Bad(c => c.ApiUrl = "http://192.0.2.1:5000", "非回环地址默认拒绝");
        Bad(c => c.ApiUrl = "http://example.com", "域名默认拒绝");
        Bad(c => c.DataDir = "", "data_dir 空");
        Bad(c => c.DataDir = "   ", "data_dir 空白");
        Bad(c => c.PollIntervalSeconds = 0.049, "poll 下界");
        Bad(c => c.PollIntervalSeconds = 3600.1, "poll 上界");
        Bad(c => c.PollIntervalSeconds = double.NaN, "poll NaN");
        Bad(c => c.HttpTimeoutSeconds = 0.09, "timeout 下界");
        Bad(c => c.HttpTimeoutSeconds = 300.1, "timeout 上界");
        Bad(c => c.MaxTasksPerPoll = 0, "max tasks 下界");
        Bad(c => c.MaxTasksPerPoll = 101, "max tasks 上界");
        Bad(c => c.PullPath = "api/x", "pull_path 不以 / 开头");
        Bad(c => c.PullPath = "/api://x", "pull_path 含 ://");
        Bad(c => c.PullPath = "/api?x=1", "pull_path 含 ?");
        Bad(c => c.EventPath = "event", "event_path 不以 / 开头");
        Bad(c => c.EventPath = "/event://x", "event_path 含 ://");
        Bad(c => c.EventPath = "/event?x=1", "event_path 含 ?");
        Bad(c => c.LogLevel = "verbose", "log_level 非法");
        Bad(c => c.LogLevel = "", "log_level 空");
        Bad(c => c.Paper = "A6", "paper 非法");
        Bad(c => c.Paper = "B5X", "paper 非法 2");
        Bad(c => c.DuplexMode = "double", "duplex_mode 非法");
        Bad(c => { c.DryRun = false; c.PrinterName = ""; }, "真机打印缺 printer_name");
        Bad(c => { c.DryRun = false; c.PrinterName = "   "; }, "真机打印 printer_name 空白");

        // 通过的边界与归一化
        var ok = ValidConfig();
        ok.ApiUrl = "https://localhost:5443";
        ok.PollIntervalSeconds = 0.05;
        ok.HttpTimeoutSeconds = 0.1;
        ok.MaxTasksPerPoll = 100;
        ok.LogLevel = " warning ";
        ok.Paper = " letter ";
        ok.DuplexMode = " AUTO ";
        ok.DryRun = false;
        ok.PrinterName = "  TEST-PRINTER  ";
        ok.Validate();
        Assert.Equal("WARNING", ok.LogLevel);
        Assert.Equal("LETTER", ok.Paper);
        Assert.Equal("auto", ok.DuplexMode);
        Assert.Equal("TEST-PRINTER", ok.PrinterName);

        foreach (var loopback in new[]
                 {
                     "http://localhost:5000", "http://localhost.:5000", "http://127.0.0.1:5000",
                     "http://127.8.9.10:5000", "http://[::1]:5000", "https://[::1]",
                 })
        {
            var cfg = ValidConfig();
            cfg.ApiUrl = loopback;
            cfg.Validate();
        }

        // allow_remote 打开后接受远程地址
        var remote = ValidConfig();
        remote.ApiUrl = "http://192.0.2.1:5000";
        remote.AllowRemote = true;
        remote.Validate();

        // 空 query / fragment 分隔符不算带内容（与 Python urlparse 一致）
        var emptyQuery = ValidConfig();
        emptyQuery.ApiUrl = "http://127.0.0.1:5000?";
        emptyQuery.Validate();

        // 空 duplex 归一为 none；空 paper 允许
        var empties = ValidConfig();
        empties.DuplexMode = "";
        empties.Paper = "";
        empties.Validate();
        Assert.Equal("none", empties.DuplexMode);
        Assert.Equal("", empties.Paper);
    }

    [Fact]
    public void IsLoopbackHost_Table()
    {
        foreach (var host in new[]
                 {
                     "localhost", "LOCALHOST", "localhost.", "127.0.0.1", "127.8.9.10",
                     "::1", "[::1]", " [::1] ",
                 })
        {
            Assert.True(StationConfig.IsLoopbackHost(host), $"应判定回环：{host}");
        }
        foreach (var host in new[] { "example.com", "192.0.2.1", "::2", "[::2]", "", null, "localhost.localdomain" })
        {
            Assert.False(StationConfig.IsLoopbackHost(host), $"不应判定回环：{host}");
        }
    }
}
