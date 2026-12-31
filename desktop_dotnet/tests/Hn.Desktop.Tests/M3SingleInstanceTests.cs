using System.Security.Principal;
using Hn.Desktop.Preferences;

namespace Hn.Desktop.Tests;

public class M3SingleInstanceTests
{
    [Fact]
    public void Probe_detects_legacy_and_sid_mutexes_and_does_not_leave_self_lock()
    {
        var names = PythonInstanceNames.ForTests("probe-" + Guid.NewGuid().ToString("N"));
        var legacy = names.HoldMutexNames[0];
        var sidLocal = names.HoldMutexNames[1];

        Assert.False(PythonInstanceInterop.ProbeMutexExists(legacy));
        Assert.False(PythonInstanceInterop.ProbeMutexExists(legacy)); // 第一次探测的临时句柄已关闭
        Assert.False(PythonInstanceInterop.ProbeAny(names.ProbeMutexNames));

        using (var held = new Mutex(false, legacy))
        {
            Assert.True(PythonInstanceInterop.ProbeMutexExists(legacy));
            Assert.True(PythonInstanceInterop.ProbeAny(names.ProbeMutexNames));
        }

        Assert.False(PythonInstanceInterop.ProbeMutexExists(legacy));
        using (var heldSid = new Mutex(false, sidLocal))
        {
            Assert.True(PythonInstanceInterop.ProbeMutexExists(sidLocal));
            Assert.True(PythonInstanceInterop.ProbeAny(new[] { sidLocal }));
        }

        Assert.False(PythonInstanceInterop.ProbeMutexExists(sidLocal));
    }

    [Fact]
    public void Acquire_holds_compatible_mutexes_blocks_second_instance_notifies_front_event_and_releases_on_dispose()
    {
        var names = PythonInstanceNames.ForTests("acquire-" + Guid.NewGuid().ToString("N"));
        using var frontEvent = new EventWaitHandle(false, EventResetMode.AutoReset, names.FrontEventNames[0]);

        var first = new LegacyPythonSingleInstance(names);
        Assert.True(first.TryAcquire());
        Assert.True(first.IsAcquired);
        Assert.Contains(names.HoldMutexNames[0], first.HeldMutexNames);
        Assert.Contains(names.HoldMutexNames[1], first.HeldMutexNames);
        Assert.True(PythonInstanceInterop.ProbeMutexExists(names.HoldMutexNames[0]));
        Assert.True(PythonInstanceInterop.ProbeMutexExists(names.HoldMutexNames[1]));

        var second = new LegacyPythonSingleInstance(names);
        Assert.True(second.IsOtherInstanceRunning());
        Assert.False(second.TryAcquire());
        Assert.False(second.IsAcquired);
        Assert.Empty(second.HeldMutexNames);
        Assert.True(frontEvent.WaitOne(TimeSpan.FromSeconds(2)), "占用时应向 Python 前端事件发信号");
        second.Dispose();

        first.Dispose();
        first.Dispose(); // 幂等
        Assert.False(first.IsAcquired);
        Assert.False(PythonInstanceInterop.ProbeMutexExists(names.HoldMutexNames[0]));
        Assert.False(PythonInstanceInterop.ProbeMutexExists(names.HoldMutexNames[1]));

        var third = new LegacyPythonSingleInstance(names);
        Assert.False(third.IsOtherInstanceRunning());
        Assert.True(third.TryAcquire());
        third.Dispose();
    }

    [Fact]
    public void Python_holding_legacy_or_sid_mutex_is_seen_as_occupied_and_csharp_does_not_hold_lock()
    {
        var names = PythonInstanceNames.ForTests("python-held-" + Guid.NewGuid().ToString("N"));
        using var frontEvent = new EventWaitHandle(false, EventResetMode.AutoReset, names.FrontEventNames[0]);
        using (var pythonLock = new Mutex(false, names.HoldMutexNames[0]))
        {
            var csharp = new LegacyPythonSingleInstance(names);
            Assert.True(csharp.IsOtherInstanceRunning());
            Assert.False(csharp.TryAcquire());
            Assert.False(csharp.IsAcquired);
            Assert.Empty(csharp.HeldMutexNames);
            Assert.True(frontEvent.WaitOne(TimeSpan.FromSeconds(2)));
            csharp.Dispose();
        }

        // 对端释放后不再判占用（探测本身没有遗留临时 Mutex）。
        var after = new LegacyPythonSingleInstance(names);
        Assert.False(after.IsOtherInstanceRunning());
        Assert.True(after.TryAcquire());
        after.Dispose();
    }

    [Fact]
    public void Default_names_match_python_sid_suffix_contract_and_test_names_are_isolated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value.Replace("-", string.Empty) ?? string.Empty;
        var expectedSuffix = sid.Length <= 16 ? sid : sid[^16..];
        Assert.Equal(expectedSuffix, PythonInstanceInterop.UserSidSuffix);

        var defaults = PythonInstanceInterop.DefaultProbeMutexNames.Concat(PythonInstanceInterop.DefaultHoldMutexNames)
            .Concat(PythonInstanceInterop.DefaultFrontEventNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(PythonInstanceInterop.LegacyMutexName, defaults);
        Assert.Contains(PythonInstanceInterop.LegacyEventName, defaults);
        Assert.Contains($@"Local\HN_Print_Tool_SingleInstance_Mutex_{expectedSuffix}", defaults);
        Assert.Contains($@"Global\HN_Print_Tool_SingleInstance_Mutex_{expectedSuffix}", defaults);
        Assert.Contains($@"Local\HN_Print_Tool_SingleInstance_Event_{expectedSuffix}", defaults);
        Assert.Contains($@"Global\HN_Print_Tool_SingleInstance_Event_{expectedSuffix}", defaults);

        var testNames = PythonInstanceNames.ForTests("unique-" + Guid.NewGuid().ToString("N"));
        Assert.All(testNames.ProbeMutexNames, name => Assert.DoesNotContain(name, defaults));
        Assert.All(testNames.HoldMutexNames, name => Assert.DoesNotContain(name, defaults));
        Assert.All(testNames.FrontEventNames, name => Assert.DoesNotContain(name, defaults));
    }
}
