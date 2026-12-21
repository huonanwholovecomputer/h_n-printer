using Hn.Desktop.ViewModels;
using Hn.Update;

namespace Hn.Desktop.ViewModels.Tests;

public class UpdateCheckViewModelTests
{
    private static ValidatedUpdateManifest Manifest(string version, string notes = "TEST notes") => new(
        version, $"https://hn-space.cn/updates/h_n_printer_setup_{version}.exe", "sha256", new string('a', 64), "ed25519", "TEST-SIG", notes, new System.Text.Json.Nodes.JsonObject());

    [Fact]
    public async Task Check_available_then_download_progress_ready_and_install_requires_explicit_confirm()
    {
        var manifest = Manifest("9.9.9", "更新说明中文 TEST");
        var writes = 0;
        TaskCompletionSource<UpdatePrepareResult>? pending = null;
        var vm = new UpdateCheckViewModel(
            _ => Task.FromResult(new UpdateCheckResult(true, true, "3.0.0", "9.9.9", manifest, null)),
            (_, _) => (pending = new TaskCompletionSource<UpdatePrepareResult>()).Task,
            (setup, exe) => { writes++; Assert.Equal("TEST-staged", setup); Assert.Equal("TEST-exe", exe); return "TEST-update.cmd"; },
            "3.0.0", "D:\\TEST-Install");
        Assert.Equal(UpdateUiState.Idle, vm.State);
        Assert.False(vm.CanInstall);
        Assert.Equal(0, writes);

        await vm.CheckAsync();
        Assert.Equal(UpdateUiState.Available, vm.State);
        Assert.Equal("9.9.9", vm.LatestVersion);
        Assert.Contains("更新说明中文", vm.Notes);
        Assert.True(vm.CanDownload);
        Assert.False(vm.CanInstall);
        Assert.Equal(0, writes);

        var download = vm.DownloadAsync();
        Assert.Equal(UpdateUiState.Downloading, vm.State);
        vm.ReportProgress(50, 100);
        Assert.Equal(50, vm.ProgressPercent);
        vm.ReportProgress(100, 100);
        Assert.Equal(100, vm.ProgressPercent);
        pending!.SetResult(new UpdatePrepareResult(true, null, "9.9.9", "TEST-staged", "TEST-rollback-note.txt"));
        Assert.True(await download);
        Assert.Equal(UpdateUiState.Ready, vm.State);
        Assert.True(vm.CanInstall);
        Assert.Contains("previous", vm.RollbackHint);
        Assert.Contains("不会自动安装", vm.RollbackHint);
        Assert.Equal(0, writes); // 下载/ready 不写 update.cmd、不启动安装器

        var cmd = vm.ConfirmInstall("TEST-exe");
        Assert.Equal("TEST-update.cmd", cmd);
        Assert.Equal(1, writes);
        Assert.Equal("TEST-update.cmd", vm.CommandPath);
    }

    [Fact]
    public async Task Up_to_date_failure_and_not_ready_cannot_install()
    {
        var current = new UpdateCheckViewModel(
            _ => Task.FromResult(new UpdateCheckResult(true, false, "3.0.0", "3.0.0", Manifest("3.0.0"), null)),
            (_, _) => throw new InvalidOperationException("must not download"),
            (_, _) => { throw new InvalidOperationException("must not write command"); }, "3.0.0", "D:\\TEST");
        await current.CheckAsync();
        Assert.Equal(UpdateUiState.UpToDate, current.State);
        Assert.False(current.CanDownload);
        Assert.False(current.CanInstall);
        Assert.Null(current.ConfirmInstall("TEST-exe"));

        var failing = new UpdateCheckViewModel(
            _ => Task.FromResult(new UpdateCheckResult(false, false, "3.0.0", null, null, "TEST manifest rejected")),
            (_, _) => throw new InvalidOperationException("must not download"),
            (_, _) => "never", "3.0.0", "D:\\TEST");
        await failing.CheckAsync();
        Assert.Equal(UpdateUiState.Failed, failing.State);
        Assert.Contains("TEST manifest rejected", failing.Error);

        var downloadFail = new UpdateCheckViewModel(
            _ => Task.FromResult(new UpdateCheckResult(true, true, "3.0.0", "9.9.9", Manifest("9.9.9"), null)),
            (_, _) => Task.FromResult(new UpdatePrepareResult(false, "TEST hash mismatch", "9.9.9", null, null)),
            (_, _) => "never", "3.0.0", "D:\\TEST");
        await downloadFail.CheckAsync();
        Assert.False(await downloadFail.DownloadAsync());
        Assert.Equal(UpdateUiState.Failed, downloadFail.State);
        Assert.Contains("TEST hash mismatch", downloadFail.Error);
        Assert.False(downloadFail.CanInstall);
    }
}
