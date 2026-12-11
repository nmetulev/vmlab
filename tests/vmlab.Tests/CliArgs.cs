using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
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

public class CliHelpAndFormatting
{
    [Fact]
    public void RootHelpShowsGroupedCommandsGetStartedAndSmartSetupExecutable()
    {
        var installedX64 = Help.Root(@"C:\Program Files\vmlab\vmlab.exe", Architecture.X64);
        Assert.StartsWith($"vmlab {Program.Version} - throwaway Windows VMs on Hyper-V", installedX64);
        Assert.Contains("Get started:", installedX64);
        Assert.Contains("  vmlab setup --eval", installedX64);
        Assert.Contains("Work in a VM:", installedX64);
        Assert.Contains("Manage VMs:", installedX64);
        Assert.Contains("Images & setup:", installedX64);
        Assert.Contains("Run 'vmlab <command> --help' for options and examples.", installedX64);

        // Uninstalled downloaded x64 binary uses its own exe name in the setup step.
        var portableX64 = Help.Root(@"C:\Users\alice\Downloads\vmlab-x64.exe", Architecture.X64);
        Assert.Contains(@"  .\vmlab-x64.exe setup --eval", portableX64);
        Assert.Contains("  vmlab new myvm", portableX64);

        // H2: Arm64 (by binary name or OS architecture) leads with --image instead of x64-only --eval.
        var portableArm = Help.Root(@"C:\Users\alice\Downloads\vmlab-arm64.exe", Architecture.X64);
        Assert.Contains(@"  .\vmlab-arm64.exe setup --image <iso>", portableArm);
        Assert.DoesNotContain("setup --eval", portableArm);

        var installedArm = Help.Root(@"C:\Program Files\vmlab\vmlab.exe", Architecture.Arm64);
        Assert.Contains("  vmlab setup --image <iso>", installedArm);
        Assert.DoesNotContain("setup --eval", installedArm);

        // Non-vmlab hosts (e.g. dotnet/testhost) fall back to 'vmlab'.
        Assert.Equal("vmlab", Help.SetupExecutable(@"C:\Program Files\dotnet\dotnet.exe"));
        Assert.Equal("vmlab", Help.SetupExecutable(@"C:\Program Files\vmlab\vmlab.exe"));
        Assert.Equal(@".\vmlab-x64.exe", Help.SetupExecutable(@"D:\bin\vmlab-x64.exe"));

        // Every root help line fits comfortably within 85 columns on both x64 and Arm64.
        foreach (var text in new[] { installedX64, portableX64, portableArm, installedArm })
            foreach (var line in text.Split('\n'))
                Assert.True(line.TrimEnd('\r').Length <= 85, $"Line exceeds 85 columns ({line.TrimEnd('\r').Length}): {line}");
    }

    [Fact]
    public void EveryCommandHasConciseHelpAccessibleViaBothFlagsAndHelpSubcommand()
    {
        Assert.Equal(19, Help.Commands.Count);
        foreach (var cmd in Help.Commands)
        {
            var viaHelp = Help.ForArgs(["help", cmd], @"C:\Program Files\vmlab\vmlab.exe", Architecture.X64);
            var viaFlag = Help.ForArgs([cmd, "--help"], @"C:\Program Files\vmlab\vmlab.exe", Architecture.X64);
            Assert.Equal(viaHelp, viaFlag);
            Assert.Contains("Usage:", viaHelp);
            Assert.Contains("Options:", viaHelp);
            Assert.Contains("Examples:", viaHelp);
            foreach (var line in viaHelp.Split('\n'))
                Assert.True(line.TrimEnd('\r').Length <= 85, $"'{cmd}' help line exceeds 85 columns ({line.TrimEnd('\r').Length}): {line}");
        }

        // No-args, --help, bare 'help', 'help help', 'help version', and 'version --help' all render root help (M4, L5).
        var root = Help.Root(@"C:\Program Files\vmlab\vmlab.exe", Architecture.X64);
        foreach (var argv in new[]
        {
            Array.Empty<string>(),
            ["--help"],
            ["help"],
            ["help", "--help"],
            ["help", "help"],
            ["help", "HELP"],
            ["help", "version"],
            ["help", "--version"],
            ["version", "--help"],
            ["--version", "--help"],
        })
        {
            Assert.Equal(root, Help.ForArgs(argv, @"C:\Program Files\vmlab\vmlab.exe", Architecture.X64));
        }

        // Multi-argument help routing resolves to the command's help page (L5).
        Assert.Equal(Help.ForCommand("image"), Help.ForArgs(["image", "save", "--help"]));
        Assert.Equal(Help.ForCommand("cp"), Help.ForArgs(["cp", "--json", "--help"]));

        // Setup per-command help adapts to uninstalled binary name, documents --provision, and leads with --image on Arm64 (H2).
        var setupPortableX64 = Help.ForArgs(["setup", "--help"], @"C:\Downloads\vmlab-x64.exe", Architecture.X64);
        Assert.Contains(@".\vmlab-x64.exe setup --eval", setupPortableX64);
        Assert.Contains("--provision <file>", setupPortableX64);

        var setupPortableArm = Help.ForArgs(["setup", "--help"], @"C:\Downloads\vmlab-arm64.exe", Architecture.Arm64);
        Assert.Contains(@".\vmlab-arm64.exe setup --image .\win11-arm64.iso", setupPortableArm);
        Assert.Contains("--provision <file>", setupPortableArm);
        Assert.DoesNotContain(@".\vmlab-arm64.exe setup --eval", setupPortableArm);
        foreach (var line in setupPortableArm.Split('\n'))
            Assert.True(line.TrimEnd('\r').Length <= 85, $"Arm64 setup help line exceeds 85 columns ({line.TrimEnd('\r').Length}): {line}");

        // M5: record --help does not claim click highlights (disabled in Recorder).
        var recordHelp = Help.ForArgs(["record", "--help"]);
        Assert.Contains("--cursor", recordHelp);
        Assert.DoesNotContain("click highlight", recordHelp, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UiAndExecPreserveGuestHelpForwardingWhileShowingOwnHelp()
    {
        // vmlab ui --help and vmlab help ui show vmlab ui help; vmlab ui <vm> --help forwards to guest vmlab-ui.
        Assert.True(Cli.ParseUiArgs(["ui", "--help"]).Help);
        Assert.True(Cli.ParseUiArgs(["ui", "--json", "--help"]).Help);
        Assert.Contains("Drive app UI", Help.ForArgs(["help", "ui"]));

        var uiGuestHelp = Cli.ParseUiArgs(["ui", "vm1", "--help"]);
        Assert.False(uiGuestHelp.Help);
        Assert.Equal("vm1", uiGuestHelp.Vm);
        Assert.Equal(["--help"], uiGuestHelp.Args);

        // vmlab exec --help shows vmlab exec help; vmlab exec <vm> -- --help forwards to guest command.
        Assert.True(Cli.ParseExecArgs(["exec", "--help"]).Help);
        Assert.Contains("Run a PowerShell command", Help.ForArgs(["help", "exec"]));

        var execGuestHelp = Cli.ParseExecArgs(["exec", "vm1", "--", "--help"]);
        Assert.False(execGuestHelp.Help);
        Assert.Equal("vm1", execGuestHelp.Vm);
        Assert.Equal("--help", execGuestHelp.Script);
    }

    [Theory]
    [InlineData("ls", "list")]
    [InlineData("ps", "list")]
    [InlineData("vm", "list")]
    [InlineData("shot", "screenshot")]
    [InlineData("snap", "screenshot")]
    [InlineData("delete", "rm")]
    [InlineData("del", "rm")]
    [InlineData("remove", "rm")]
    [InlineData("run", "exec")]
    [InlineData("shell", "exec")]
    [InlineData("cmd", "exec")]
    [InlineData("copy", "cp")]
    [InlineData("create", "new")]
    [InlineData("wake", "start")]
    [InlineData("pause", "sleep")]
    [InlineData("suspend", "sleep")]
    [InlineData("install", "setup")]
    [InlineData("LS", "list")]
    [InlineData("lst", "list")]
    [InlineData("lisst", "list")]
    [InlineData("lisk", "list")]
    [InlineData("lsit", "list")]
    [InlineData("statu", "status")]
    [InlineData("exce", "exec")]
    [InlineData("recrod", "record")]
    [InlineData("screnshot", "screenshot")]
    [InlineData("uninstal", "uninstall")]
    [InlineData("mr", "rm")]
    [InlineData("pc", "cp")]
    [InlineData("iu", "ui")]
    public void UnknownCommandSuggestsAliasesAndSingleEditTypos(string input, string expected)
    {
        Assert.Equal(expected, Help.SuggestCommand(input));
        var msg = Help.UnknownCommandMessage(input);
        Assert.Equal($"unknown command '{input}'. Did you mean 'vmlab {expected}'? (Run 'vmlab --help' to see all commands.)", msg);

        // 'vmlab help <alias>' and 'vmlab <alias> --help' also emit the friendly suggestion.
        Assert.Equal(msg, Assert.Throws<ArgumentException>(() => Help.ForArgs(["help", input])).Message);
        Assert.Equal(msg, Assert.Throws<ArgumentException>(() => Help.ForArgs([input, "--help"])).Message);
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("reboot")]
    [InlineData("RESTART")]
    public void RestartAndRebootNeverSuggestDestructiveResetDirectly(string input)
    {
        // H1: restart/reboot must not steer users straight to destructive 'vmlab reset'.
        Assert.Null(Help.SuggestCommand(input));
        var msg = Help.UnknownCommandMessage(input);
        Assert.DoesNotContain("Did you mean 'vmlab reset'", msg);
        Assert.Contains("vmlab stop <vm>", msg);
        Assert.Contains("vmlab start <vm>", msg);
    }

    [Theory]
    [InlineData("completely-unknown")]
    [InlineData("foobar")]
    [InlineData("-m")]
    [InlineData("--bogus")]
    [InlineData("save")]
    [InlineData("purge")]
    [InlineData("r")]
    [InlineData("am")]
    [InlineData("lsix")]
    [InlineData("tsil")]
    [InlineData("listxx")]
    [InlineData("")]
    [InlineData("   ")]
    public void UnknownCommandWithoutCloseMatchOmitsSuggestion(string input)
    {
        Assert.Null(Help.SuggestCommand(input));
        Assert.Equal($"unknown command '{input}'. Run 'vmlab --help' to see all commands.", Help.UnknownCommandMessage(input));
    }

    [Fact]
    public void ListTableAlignsColumnsForLongNamesShortValuesAndMissingWindows()
    {
        Assert.Equal("no VMs", Cli.FormatListTable([]));

        var vms = new JsonArray(
            new JsonObject
            {
                ["name"] = "demo",
                ["state"] = "Running",
                ["uptime"] = 12,
                ["cpu"] = 4,
                ["memGB"] = 4,
                ["memAssignedMB"] = 2677,
                ["dynamicMemory"] = true,
                ["image"] = "default",
                ["windows"] = "Windows 11 Enterprise, 26100.1742",
            },
            new JsonObject
            {
                ["name"] = "my-very-long-feature-branch-vm-name",
                ["state"] = "Saved",
                ["uptime"] = 125,
                ["cpu"] = 8,
                ["memGB"] = 16,
                ["memAssignedMB"] = 0,
                ["dynamicMemory"] = false,
                ["image"] = "win10",
                ["windows"] = "Windows 10 Enterprise, 19044.1288",
            });

        var lines = Cli.FormatListTable(vms).Split(Environment.NewLine);
        Assert.Equal(3, lines.Length);

        // Header and every data row align on the exact same column start positions.
        int stateCol = lines[0].IndexOf("STATE", StringComparison.Ordinal);
        int uptimeCol = lines[0].IndexOf("UPTIME", StringComparison.Ordinal);
        int cpuCol = lines[0].IndexOf("CPU", StringComparison.Ordinal);
        int memCol = lines[0].IndexOf("MEMORY", StringComparison.Ordinal);
        int imgCol = lines[0].IndexOf("IMAGE", StringComparison.Ordinal);

        Assert.Equal(stateCol, lines[1].IndexOf("Running", StringComparison.Ordinal));
        Assert.Equal(stateCol, lines[2].IndexOf("Saved", StringComparison.Ordinal));
        Assert.Equal(uptimeCol, lines[1].IndexOf("12 min", StringComparison.Ordinal));
        Assert.Equal(uptimeCol, lines[2].IndexOf("125 min", StringComparison.Ordinal));
        Assert.Equal(cpuCol, lines[1].IndexOf("4 cores", StringComparison.Ordinal));
        Assert.Equal(cpuCol, lines[2].IndexOf("8 cores", StringComparison.Ordinal));
        Assert.Equal(memCol, lines[1].IndexOf("2.6/4 GB", StringComparison.Ordinal));
        Assert.Equal(memCol, lines[2].IndexOf("16 GB (static)", StringComparison.Ordinal));
        Assert.Equal(imgCol, lines[1].IndexOf("default (Windows 11", StringComparison.Ordinal));
        Assert.Equal(imgCol, lines[2].IndexOf("win10 (Windows 10", StringComparison.Ordinal));

        // L6: Rows narrower than headers still pad to header width, and missing 'windows' omits parentheses.
        var shortVm = new JsonArray(
            new JsonObject
            {
                ["name"] = "a",
                ["state"] = "Off",
                ["uptime"] = 0,
                ["cpu"] = 1,
                ["memGB"] = 4,
                ["image"] = "default",
            });
        var shortLines = Cli.FormatListTable(shortVm).Split(Environment.NewLine);
        Assert.Equal(2, shortLines.Length);
        Assert.Equal(shortLines[0].IndexOf("STATE", StringComparison.Ordinal), shortLines[1].IndexOf("Off", StringComparison.Ordinal));
        Assert.Equal(shortLines[0].IndexOf("IMAGE", StringComparison.Ordinal), shortLines[1].IndexOf("default", StringComparison.Ordinal));
        Assert.EndsWith("default", shortLines[1]);
        Assert.DoesNotContain("()", shortLines[1]);
    }

    [Fact]
    public void StatusFormatsMultiLineSummaryWithOptionalEvalStandbyAndVersionNotes()
    {
        var ping = new JsonObject
        {
            ["version"] = "0.5.0",
            ["defaultImage"] = "default",
            ["standbyEnabled"] = true,
            ["images"] = new JsonArray(
                new JsonObject { ["name"] = "default", ["evalExpires"] = "2027-03-05" },
                new JsonObject { ["name"] = "old-eval", ["evalExpires"] = "2026-12-01" }),
        };
        var list = new JsonObject
        {
            ["standby"] = "ready",
            ["vms"] = new JsonArray(
                new JsonObject { ["state"] = "Running", ["cpu"] = 4, ["memGB"] = 4, ["memAssignedMB"] = 2560, ["dynamicMemory"] = true },
                new JsonObject { ["state"] = "Saved", ["cpu"] = 4, ["memGB"] = 4, ["memAssignedMB"] = 0, ["dynamicMemory"] = true }),
        };

        var output = Cli.FormatStatus(ping, list, cliVersion: "0.5.0", today: new DateTime(2026, 12, 10));
        var lines = output.Split(Environment.NewLine);
        Assert.Equal("Service:  running (v0.5.0)", lines[0]);
        Assert.Equal("VMs:      1 VM running (4 cores, 2.5/4 GB) (1 sleeping)", lines[1]);
        Assert.Equal("Standby:  ready (default)", lines[2]);
        Assert.Equal("Images:   2 installed (default: default; see 'vmlab images')", lines[3]);
        Assert.Equal("", lines[4]);
        Assert.Contains("Image 'default' eval has 85 days left (until 2027-03-05)", output);
        Assert.Contains("Renew: vmlab setup --eval --force", output);
        Assert.Contains("Image 'old-eval' eval expired on 2026-12-01", output);
        Assert.Contains("Renew: vmlab setup --eval --name old-eval --force", output);
        Assert.DoesNotContain("CLI is", output);

        // L3: Version mismatch adapts to portable binary name; clean status with no eval/mismatch has exactly 4 lines.
        var cleanPing = new JsonObject
        {
            ["version"] = "0.4.0",
            ["defaultImage"] = "default",
            ["images"] = new JsonArray(new JsonObject { ["name"] = "default" }),
        };
        var cleanList = new JsonObject { ["standby"] = "off", ["vms"] = new JsonArray() };
        var mismatch = Cli.FormatStatus(cleanPing, cleanList, cliVersion: "0.5.0", today: new DateTime(2026, 12, 10), processPath: @"C:\Downloads\vmlab-x64.exe");
        Assert.Contains(@"Note: CLI is 0.5.0 but service is 0.4.0. Update with: .\vmlab-x64.exe setup", mismatch);

        var matched = Cli.FormatStatus(cleanPing, cleanList, cliVersion: "0.4.0", today: new DateTime(2026, 12, 10));
        Assert.Equal(4, matched.Split(Environment.NewLine).Length);

        // M8: 0 images, standbyEnabled fallback (true/false), preparing, paused-low-ram, and 1-day/0-day eval expiry.
        var zeroImagesPing = new JsonObject { ["version"] = "0.5.0", ["standbyEnabled"] = true, ["images"] = new JsonArray() };
        var fallbackOn = Cli.FormatStatus(zeroImagesPing, new JsonObject { ["vms"] = new JsonArray() }, cliVersion: "0.5.0");
        Assert.Contains("Standby:  on (prepares when idle)", fallbackOn);
        Assert.Contains("Images:   0 installed (run 'vmlab setup --eval' or 'vmlab setup --image <file>')", fallbackOn);

        var fallbackOff = Cli.FormatStatus(
            new JsonObject { ["version"] = "0.5.0", ["standbyEnabled"] = false, ["images"] = new JsonArray() },
            new JsonObject { ["vms"] = new JsonArray() },
            cliVersion: "0.5.0");
        Assert.Contains("Standby:  off", fallbackOff);

        var preparing = Cli.FormatStatus(
            new JsonObject { ["version"] = "0.5.0", ["defaultImage"] = "default", ["images"] = new JsonArray(new JsonObject { ["name"] = "default", ["evalExpires"] = "2026-12-11" }) },
            new JsonObject { ["standby"] = "preparing", ["vms"] = new JsonArray() },
            cliVersion: "0.5.0",
            today: new DateTime(2026, 12, 10));
        Assert.Contains("Standby:  preparing (default)", preparing);
        Assert.Contains("has 1 day left (until 2026-12-11)", preparing);

        var pausedAndDayZero = Cli.FormatStatus(
            new JsonObject { ["version"] = "0.5.0", ["defaultImage"] = "default", ["images"] = new JsonArray(new JsonObject { ["name"] = "default", ["evalExpires"] = "2026-12-10" }) },
            new JsonObject { ["standby"] = "paused-low-ram", ["vms"] = new JsonArray() },
            cliVersion: "0.5.0",
            today: new DateTime(2026, 12, 10));
        Assert.Contains("Standby:  paused (<=16 GB RAM; resumes when no VMs are running)", pausedAndDayZero);
        Assert.Contains("eval expired on 2026-12-10", pausedAndDayZero);
    }
}
