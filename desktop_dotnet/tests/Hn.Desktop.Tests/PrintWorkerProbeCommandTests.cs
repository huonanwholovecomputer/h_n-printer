using System.IO;
using Hn.Desktop.Diagnostics;

namespace Hn.Desktop.Tests;

public class PrintWorkerProbeCommandTests
{
    [Fact]
    public void Probe_runs_record_only_manual_two_pass_with_continue_gate_and_four_recorded_sides()
    {
        using var writer = new StringWriter();
        var code = PrintWorkerProbeCommand.Run(writer);
        var output = writer.ToString();
        Assert.Equal(0, code);
        Assert.Contains("PRINTWORKER OK", output);
        Assert.Contains("phase=Completed", output);
        Assert.Contains("pass1Sides=2", output);
        Assert.Contains("pass2Sides=2", output);
        Assert.Contains("pagesRecorded=4", output);
        Assert.Contains("gatedBeforeContinue=True", output);
        Assert.Contains("printAttempted=False", output);
    }
}
