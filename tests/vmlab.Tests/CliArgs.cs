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
        Assert.False(before.Help);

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
    public void ExecForwardsJsonAndDashCommandsAfterSeparator()
    {
        var afterSep = Cli.ParseExecArgs(["exec", "vm1", "--", "mytool", "--json"]);
        Assert.False(afterSep.Json);
        Assert.Equal("mytool --json", afterSep.Script);

        var both = Cli.ParseExecArgs(["exec", "--json", "vm1", "--", "mytool", "--json", "--help"]);
        Assert.True(both.Json);
        Assert.False(both.Help);
        Assert.Equal("mytool --json --help", both.Script);

        var bareCmd = Cli.ParseExecArgs(["exec", "vm1", "mytool", "--json"]);
        Assert.False(bareCmd.Json);
        Assert.Equal("mytool --json", bareCmd.Script);

        var dashCmd = Cli.ParseExecArgs(["exec", "vm1", "--", "-Command", "echo"]);
        Assert.Equal("-Command echo", dashCmd.Script);
        var noSepDash = Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "-Command", "echo"]));
        Assert.Contains("-Command", noSepDash.Message);
        Assert.Contains("'--'", noSepDash.Message);
    }

    [Fact]
    public void ExecValidatesTimeoutFileAndEmptyScript()
    {
        Assert.Contains("10 to 3600", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--timeout", "9", "--", "echo hi"])).Message);
        Assert.Contains("10 to 3600", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--timeout", "3601", "--", "echo hi"])).Message);
        Assert.Contains("10 to 3600", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--timeout"])).Message);
        Assert.Contains("10 to 3600", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "--timeout", "--help", "vm1", "--", "echo hi"])).Message);

        Assert.Contains("--file", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--file"])).Message);
        Assert.Contains("--file", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--file", "a.ps1", "--file", "b.ps1"], _ => "ok")).Message);
        Assert.Contains("after --file", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--file", "a.ps1", "--", "echo hi"], _ => "ok")).Message);
        Assert.Contains("after --file", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--file", "a.ps1", "extra"], _ => "ok")).Message);

        Assert.Contains("nothing to run", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--"])).Message);
        Assert.Contains("nothing to run", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "--json", "vm1", "--", "   "])).Message);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1"])).Message);
    }

    [Fact]
    public void UiAcceptsJsonSeparatorOptionValuesAndComputesTimeout()
    {
        var before = Cli.ParseUiArgs(["ui", "--json", "vm1", "list-windows"]);
        var middle = Cli.ParseUiArgs(["ui", "vm1", "--json", "list-windows"]);
        var after = Cli.ParseUiArgs(["ui", "vm1", "list-windows", "--json"]);
        var withSep = Cli.ParseUiArgs(["ui", "--json", "vm1", "--", "list-windows"]);

        Assert.Equal("vm1", before.Vm);
        Assert.True(before.Json);
        Assert.False(before.Help);
        Assert.Equal(["list-windows"], before.Args);
        Assert.Equal(after.Vm, before.Vm);
        Assert.Equal(after.Json, before.Json);
        Assert.Equal(after.Args, before.Args);
        Assert.Equal(middle.Args, before.Args);
        Assert.True(middle.Json);
        Assert.Equal(before.Args, withSep.Args);
        Assert.True(withSep.Json);

        // Explicit '--' right after <vm> stops vmlab flag extraction and is consumed, not forwarded.
        var jsonAfterSep = Cli.ParseUiArgs(["ui", "vm1", "--", "list-windows", "--json"]);
        Assert.False(jsonAfterSep.Json);
        Assert.Equal(["list-windows", "--json"], jsonAfterSep.Args);

        // '--' appearing later as a vmlab-ui option value is preserved and does not block trailing '--json'.
        var dashDashVal = Cli.ParseUiArgs(["ui", "vm1", "wait-for", "Status", "--value", "--", "-a", "App", "--json"]);
        Assert.True(dashDashVal.Json);
        Assert.Equal(["wait-for", "Status", "--value", "--", "-a", "App"], dashDashVal.Args);

        var uiHelp = Cli.ParseUiArgs(["ui", "--json", "vm1", "--help"]);
        Assert.Equal("vm1", uiHelp.Vm);
        Assert.True(uiHelp.Json);
        Assert.False(uiHelp.Help);
        Assert.Equal(["--help"], uiHelp.Args);

        var wait = Cli.ParseUiArgs(["ui", "--json", "vm1", "wait-for", "Done", "-t", "120000"]);
        Assert.Equal(180, wait.Timeout);

        // Missing command or trailing bare '--' fails locally with usage.
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseUiArgs(["ui", "--json"])).Message);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseUiArgs(["ui", "--json", "vm1"])).Message);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseUiArgs(["ui", "vm1", "--"])).Message);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseUiArgs(["ui", "--json", "vm1", "--"])).Message);
    }

    [Fact]
    public void CpAndListAcceptJsonRespectSeparatorAndValidateArgs()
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

        var cpOut = Cli.ParseCpArgs(["cp", "--json", @"vm1:C:\x", @".\out"]);
        Assert.True(cpOut.Json);
        Assert.Equal("vm1", cpOut.Vm);
        Assert.Equal("cp-out", cpOut.Req["verb"]?.GetValue<string>());

        var literalDashSrc = Cli.ParseCpArgs(["cp", "--", "--json", @"vm1:C:\x"]);
        Assert.False(literalDashSrc.Json);
        Assert.EndsWith("--json", literalDashSrc.Req["src"]!.GetValue<string>());

        var literalDashDst = Cli.ParseCpArgs(["cp", @"vm1:C:\x", "--", "--json"]);
        Assert.False(literalDashDst.Json);
        Assert.EndsWith("--json", literalDashDst.Req["dst"]!.GetValue<string>());

        Assert.Contains("exactly one side", Assert.Throws<ArgumentException>(() => Cli.ParseCpArgs(["cp", @".\a", @".\b"])).Message);
        Assert.Contains("exactly one side", Assert.Throws<ArgumentException>(() => Cli.ParseCpArgs(["cp", @"vm1:C:\a", @"vm2:C:\b"])).Message);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseCpArgs(["cp", @"vm1:C:\x"])).Message);

        Assert.False(Cli.ParseListArgs(["list"]));
        Assert.True(Cli.ParseListArgs(["list", "--json"]));
        var listErr = Assert.Throws<ArgumentException>(() => Cli.ParseListArgs(["list", "--badflag"]));
        Assert.Contains("--badflag", listErr.Message);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseListArgs(["list", "vm1"])).Message);
    }

    [Theory]
    [InlineData("--badflag", "exec", "--badflag", "vm1", "--", "echo hi")]
    [InlineData("--badflag", "exec", "--json", "--badflag", "vm1", "--", "echo hi")]
    [InlineData("--badflag", "exec", "vm1", "--badflag", "--", "echo hi")]
    [InlineData("--badflag", "exec", "--badflag", "--help")]
    [InlineData("missing VM name", "exec", "--", "--json")]
    [InlineData("missing VM name", "exec", "--json", "--", "echo hi")]
    [InlineData("--badflag", "ui", "--badflag", "vm1", "list-windows")]
    [InlineData("--badflag", "ui", "--json", "--badflag", "vm1", "list-windows")]
    [InlineData("--badflag", "ui", "--badflag", "--help")]
    [InlineData("'--'", "ui", "--", "vm1", "list-windows")]
    [InlineData("'--'", "ui", "--", "--help")]
    [InlineData("--badflag", "cp", "--badflag", @".\app", @"vm1:C:\app")]
    [InlineData("--badflag", "screenshot", "--badflag", "vm1", "out.png")]
    [InlineData("--badflag", "screenshot", "--badflag", "out.png")]
    [InlineData("--json", "screenshot", "vm1", "--json", "out.png")]
    [InlineData("-out.png", "screenshot", "vm1", "-out.png")]
    [InlineData("--badflag", "record", "--badflag", "--start")]
    [InlineData("--badflag", "record", "--badflag", "--stop", "out.mp4")]
    [InlineData("--json", "record", "--json", "vm1", "--start")]
    [InlineData("put the VM name first", "record", "--start", "vm1")]
    [InlineData("-out.mp4", "record", "vm1", "--stop", "-out.mp4")]
    [InlineData("--badflag", "start", "--badflag")]
    [InlineData("--json", "start", "--json", "vm1")]
    [InlineData("--json", "start", "vm1", "--json")]
    [InlineData("--badflag", "stop", "--badflag")]
    [InlineData("--badflag", "sleep", "--badflag")]
    [InlineData("--badflag", "reset", "--badflag")]
    [InlineData("--badflag", "open", "--badflag")]
    [InlineData("--badflag", "rm", "--badflag")]
    [InlineData("--badflag", "rm", "--badflag", "vm1")]
    [InlineData("--badflag", "rm", "vm1", "--badflag")]
    [InlineData("--badflag", "image", "save", "--badflag", "--name", "img1")]
    [InlineData("--json", "image", "save", "--json", "vm1", "--name", "img1")]
    [InlineData("put the VM name first", "image", "save", "--name", "img1", "vm1")]
    [InlineData("-img", "image", "save", "vm1", "--name", "-img")]
    [InlineData("--badflag", "image", "rm", "--badflag")]
    [InlineData("--json", "image", "rm", "img1", "--json")]
    [InlineData("--badflag", "image", "default", "--badflag")]
    [InlineData("--json", "image", "default", "img1", "--json")]
    [InlineData("--badflag", "image", "--badflag")]
    public void FlagLikeVmOrOptionMistakesGiveClearUsageErrors(string expectedDetail, params string[] argv)
    {
        var ex = Assert.Throws<ArgumentException>(() => ParseByVerb(argv));
        Assert.Contains("usage:", ex.Message);
        Assert.Contains(expectedDetail, ex.Message);
        Assert.DoesNotContain("VM names are", ex.Message);
    }

    [Fact]
    public void UnsupportedFlagsBeforeVmOnRecordAndImageSaveDoNotSuggestReordering()
    {
        var rec = Assert.Throws<ArgumentException>(() => Cli.ParseRecordArgs(["record", "--json", "vm1", "--start"]));
        Assert.Contains("unknown option '--json'", rec.Message);
        Assert.DoesNotContain("put the VM name first", rec.Message);

        var img = Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "save", "--json", "vm1", "--name", "img1"]));
        Assert.Contains("unknown option '--json'", img.Message);
        Assert.DoesNotContain("put the VM name first", img.Message);
    }

    [Fact]
    public void ValidNonJsonVmCommandsStillParseAndRejectBadArity()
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
        Assert.Throws<ArgumentException>(() => Cli.ParseRmArgs(["rm", "vm1", "--all"]));

        var (verb, target, newImg) = Cli.ParseImageArgs(["image", "save", "vm1", "--name", "myimg"]);
        Assert.Equal(("image-save", "vm1", "myimg"), (verb, target, newImg));
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "rm", "img1", "extra"])).Message);
    }

    [Fact]
    public void HelpDetectionHandlesEmptyArgsAndFileValueSkipping()
    {
        Assert.True(Program.ShouldShowHelp([]));

        bool readCalled = false;
        var fileHelp = Cli.ParseExecArgs(["exec", "--file", "s.ps1", "--help"], _ => { readCalled = true; return ""; });
        Assert.True(fileHelp.Help);
        Assert.False(readCalled);

        var fileNamedHelp = Cli.ParseExecArgs(["exec", "--file", "--help", "vm1"], path => $"loaded:{path}");
        Assert.False(fileNamedHelp.Help);
        Assert.Equal("loaded:--help", fileNamedHelp.Script);
    }

    [Theory]
    [InlineData(true, "help")]
    [InlineData(true, "--help")]
    [InlineData(true, "-h")]
    [InlineData(true, "/?")]
    [InlineData(true, "cp", "--json", "--help")]
    [InlineData(false, "cp", "--", "--help", @"vm1:C:\x")]
    [InlineData(true, "screenshot", "--help")]
    [InlineData(true, "list", "-h")]
    [InlineData(true, "LIST", "/?")]
    [InlineData(true, "exec", "--help")]
    [InlineData(true, "exec", "-h")]
    [InlineData(true, "exec", "/?")]
    [InlineData(true, "EXEC", "--help")]
    [InlineData(true, "exec", "--json", "--help")]
    [InlineData(true, "exec", "--json", "vm1", "--help")]
    [InlineData(true, "exec", "vm1", "--admin", "--help")]
    [InlineData(true, "exec", "--timeout", "60", "vm1", "--help")]
    [InlineData(false, "exec", "--json", "vm1", "--", "--help")]
    [InlineData(false, "exec", "vm1", "--", "-h")]
    [InlineData(false, "exec", "--json", "vm1", "git", "--help")]
    [InlineData(true, "ui", "--help")]
    [InlineData(true, "ui", "-h")]
    [InlineData(true, "ui", "/?")]
    [InlineData(true, "UI", "--help")]
    [InlineData(true, "ui", "--json", "--help")]
    [InlineData(true, "ui", "--json", "-h")]
    [InlineData(true, "ui", "--json", "/?")]
    [InlineData(false, "ui", "vm1", "--help")]
    [InlineData(false, "ui", "--json", "vm1", "--help")]
    [InlineData(false, "ui", "--json", "vm1", "list-windows", "--help")]
    [InlineData(false, "ui", "vm1", "--", "--help")]
    public void HelpDetectionStaysAccurateWithFlagsBeforeVm(bool expected, params string[] argv) =>
        Assert.Equal(expected, IsVmlabHelp(argv));

    static bool IsVmlabHelp(string[] argv)
    {
        if (Program.ShouldShowHelp(argv)) return true;
        return argv[0].ToLowerInvariant() switch
        {
            "exec" => Cli.ParseExecArgs(argv, _ => "ok").Help,
            "ui" => Cli.ParseUiArgs(argv).Help,
            _ => false,
        };
    }

    static void ParseByVerb(string[] a)
    {
        switch (a[0].ToLowerInvariant())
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
