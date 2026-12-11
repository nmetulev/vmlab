using Xunit;

namespace Vmlab.Tests;

public class CliArgs
{
    [Fact]
    public void ExecAcceptsJsonAndOptionsBeforeOrAfterVm()
    {
        var before = Cli.ParseExecArgs(["exec", "--json", "vm1", "--", "echo hi"]);
        var after = Cli.ParseExecArgs(["exec", "vm1", "--json", "--", "echo hi"]);
        Assert.Equal(after, before);
        Assert.Equal("vm1", before.Vm);
        Assert.True(before.Json);
        Assert.False(before.Admin);
        Assert.Equal(600, before.Timeout);
        Assert.Equal("echo hi", before.Script);

        var optsBefore = Cli.ParseExecArgs(["exec", "--admin", "--timeout", "120", "--json", "vm1", "--", "whoami"]);
        var optsAfter = Cli.ParseExecArgs(["exec", "vm1", "--admin", "--timeout", "120", "--json", "--", "whoami"]);
        Assert.Equal(optsAfter, optsBefore);
        Assert.True(optsBefore.Admin);
        Assert.True(optsBefore.Json);
        Assert.Equal(120, optsBefore.Timeout);
        Assert.Equal("whoami", optsBefore.Script);

        var fileBefore = Cli.ParseExecArgs(["exec", "--json", "--file", "s.ps1", "vm1"], _ => "Write-Host ok");
        var fileAfter = Cli.ParseExecArgs(["exec", "vm1", "--json", "--file", "s.ps1"], _ => "Write-Host ok");
        Assert.Equal(fileAfter, fileBefore);
        Assert.Equal("Write-Host ok", fileBefore.Script);
    }

    [Fact]
    public void ExecForwardsJsonAfterSeparatorOrCommandUntouched()
    {
        var afterSep = Cli.ParseExecArgs(["exec", "vm1", "--", "mytool", "--json"]);
        Assert.False(afterSep.Json);
        Assert.Equal("mytool --json", afterSep.Script);

        var both = Cli.ParseExecArgs(["exec", "--json", "vm1", "--", "mytool", "--json", "--help"]);
        Assert.True(both.Json);
        Assert.Equal("mytool --json --help", both.Script);

        var bareCmd = Cli.ParseExecArgs(["exec", "vm1", "mytool", "--json"]);
        Assert.False(bareCmd.Json);
        Assert.Equal("mytool --json", bareCmd.Script);
    }

    [Fact]
    public void UiAcceptsJsonBeforeOrAfterVm()
    {
        var before = Cli.ParseUiArgs(["ui", "--json", "vm1", "list-windows"]);
        var middle = Cli.ParseUiArgs(["ui", "vm1", "--json", "list-windows"]);
        var after = Cli.ParseUiArgs(["ui", "vm1", "list-windows", "--json"]);

        Assert.Equal("vm1", before.Vm);
        Assert.True(before.Json);
        Assert.Equal(["list-windows"], before.Args);
        Assert.Equal(after.Vm, before.Vm);
        Assert.Equal(after.Json, before.Json);
        Assert.Equal(after.Args, before.Args);
        Assert.Equal(middle.Args, before.Args);
        Assert.True(middle.Json);

        var uiHelp = Cli.ParseUiArgs(["ui", "--json", "vm1", "--help"]);
        Assert.Equal("vm1", uiHelp.Vm);
        Assert.True(uiHelp.Json);
        Assert.Equal(["--help"], uiHelp.Args);
    }

    [Fact]
    public void CpAndListAcceptJsonAndRespectSeparator()
    {
        var before = Cli.ParseCpArgs(["cp", "--json", @".\app", @"vm1:C:\app"]);
        var middle = Cli.ParseCpArgs(["cp", @".\app", "--json", @"vm1:C:\app"]);
        var after = Cli.ParseCpArgs(["cp", @".\app", @"vm1:C:\app", "--json"]);
        Assert.True(before.Json);
        Assert.True(middle.Json);
        Assert.True(after.Json);
        Assert.Equal("vm1", before.Vm);
        Assert.Equal("cp-in", before.Req["verb"]?.GetValue<string>());
        Assert.Equal(after.Req.ToJsonString(), before.Req.ToJsonString());

        var literalDashFile = Cli.ParseCpArgs(["cp", "--", "--json", @"vm1:C:\x"]);
        Assert.False(literalDashFile.Json);
        Assert.EndsWith("--json", literalDashFile.Req["src"]!.GetValue<string>());

        Assert.False(Cli.ParseListArgs(["list"]));
        Assert.True(Cli.ParseListArgs(["list", "--json"]));
        var listErr = Assert.Throws<ArgumentException>(() => Cli.ParseListArgs(["list", "--badflag"]));
        Assert.Contains("--badflag", listErr.Message);
    }

    [Theory]
    [InlineData("exec", "--badflag", "vm1", "--", "echo hi")]
    [InlineData("exec", "--json", "--badflag", "vm1", "--", "echo hi")]
    [InlineData("exec", "vm1", "--badflag", "--", "echo hi")]
    [InlineData("exec", "--", "--json")]
    [InlineData("exec", "--json", "--", "echo hi")]
    [InlineData("ui", "--badflag", "vm1", "list-windows")]
    [InlineData("ui", "--json", "--badflag", "vm1", "list-windows")]
    [InlineData("cp", "--badflag", @".\app", @"vm1:C:\app")]
    [InlineData("screenshot", "--badflag", "vm1", "out.png")]
    [InlineData("screenshot", "--badflag", "out.png")]
    [InlineData("screenshot", "vm1", "--json", "out.png")]
    [InlineData("record", "--badflag", "--start")]
    [InlineData("record", "--badflag", "--stop", "out.mp4")]
    [InlineData("record", "--start", "vm1")]
    [InlineData("start", "--badflag")]
    [InlineData("start", "--json", "vm1")]
    [InlineData("stop", "--badflag")]
    [InlineData("sleep", "--badflag")]
    [InlineData("reset", "--badflag")]
    [InlineData("open", "--badflag")]
    [InlineData("rm", "--badflag")]
    [InlineData("rm", "--badflag", "vm1")]
    [InlineData("rm", "vm1", "--badflag")]
    [InlineData("image", "save", "--badflag", "--name", "img1")]
    [InlineData("image", "save", "--name", "img1", "vm1")]
    [InlineData("image", "rm", "--badflag")]
    [InlineData("image", "default", "--badflag")]
    public void FlagLikeVmOrOptionMistakesGiveClearUsageErrors(params string[] argv)
    {
        var ex = Assert.Throws<ArgumentException>(() => ParseByVerb(argv));
        Assert.Contains("usage:", ex.Message);
        Assert.DoesNotContain("VM names are", ex.Message);
    }

    [Fact]
    public void ValidNonJsonVmCommandsStillParse()
    {
        Assert.Equal("vm1", Cli.ParseSingleVmArgs(["start", "vm1"], "usage: vmlab start <vm>"));
        var (shotVm, shotDst) = Cli.ParseScreenshotArgs(["screenshot", "vm1", "out.png"]);
        Assert.Equal("vm1", shotVm);
        Assert.EndsWith("out.png", shotDst);

        var recStart = Cli.ParseRecordArgs(["record", "vm1", "--start", "--fps", "20", "--cursor"]);
        Assert.Equal("vm1", recStart.Vm);
        Assert.Null(recStart.StopDst);
        Assert.Equal(20, recStart.Req["fps"]?.GetValue<int>());
        Assert.True(recStart.Req["cursor"]?.GetValue<bool>());

        var recStop = Cli.ParseRecordArgs(["record", "vm1", "--stop", "cap.mp4"]);
        Assert.Equal("vm1", recStop.Vm);
        Assert.EndsWith("cap.mp4", recStop.StopDst);

        var (all, names) = Cli.ParseRmArgs(["rm", "--all"]);
        Assert.True(all);
        Assert.Empty(names);
        var (all2, names2) = Cli.ParseRmArgs(["rm", "vm1", "vm2"]);
        Assert.False(all2);
        Assert.Equal(["vm1", "vm2"], names2);
        Assert.Throws<ArgumentException>(() => Cli.ParseRmArgs(["rm", "--all", "vm1"]));

        var (verb, target, newImg) = Cli.ParseImageArgs(["image", "save", "vm1", "--name", "myimg"]);
        Assert.Equal(("image-save", "vm1", "myimg"), (verb, target, newImg));
    }

    [Theory]
    [InlineData(true, "help")]
    [InlineData(true, "--help")]
    [InlineData(true, "exec", "--help")]
    [InlineData(true, "exec", "--json", "--help")]
    [InlineData(true, "exec", "--json", "vm1", "--help")]
    [InlineData(true, "exec", "vm1", "--admin", "--help")]
    [InlineData(true, "exec", "--timeout", "60", "vm1", "--help")]
    [InlineData(false, "exec", "--json", "vm1", "--", "--help")]
    [InlineData(false, "exec", "vm1", "--", "--help")]
    [InlineData(false, "exec", "--json", "vm1", "git", "--help")]
    [InlineData(false, "exec", "--badflag", "vm1", "--", "--help")]
    [InlineData(true, "ui", "--help")]
    [InlineData(true, "ui", "--json", "--help")]
    [InlineData(false, "ui", "vm1", "--help")]
    [InlineData(false, "ui", "--json", "vm1", "--help")]
    [InlineData(false, "ui", "--json", "vm1", "list-windows", "--help")]
    [InlineData(true, "cp", "--json", "--help")]
    [InlineData(false, "cp", "--", "--help", @"vm1:C:\x")]
    [InlineData(true, "screenshot", "--help")]
    [InlineData(true, "list", "--help")]
    public void HelpDetectionStaysAccurateWithFlagsBeforeVm(bool expected, params string[] argv) =>
        Assert.Equal(expected, Program.ShouldShowHelp(argv));

    static void ParseByVerb(string[] a)
    {
        switch (a[0])
        {
            case "exec": Cli.ParseExecArgs(a); break;
            case "ui": Cli.ParseUiArgs(a); break;
            case "cp": Cli.ParseCpArgs(a); break;
            case "screenshot": Cli.ParseScreenshotArgs(a); break;
            case "record": Cli.ParseRecordArgs(a); break;
            case "rm": Cli.ParseRmArgs(a); break;
            case "image": Cli.ParseImageArgs(a); break;
            default: Cli.ParseSingleVmArgs(a, $"usage: vmlab {a[0]} <vm>"); break;
        }
    }
}
