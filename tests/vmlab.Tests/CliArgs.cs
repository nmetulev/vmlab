using System.Diagnostics;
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

        var fileBefore = Cli.ParseExecArgs(["exec", "--json", "--file", "s.ps1", "vm1"]);
        var fileAfter = Cli.ParseExecArgs(["exec", "vm1", "--json", "--file", "s.ps1"]);
        Assert.Equal(fileAfter, fileBefore);
        Assert.Equal("s.ps1", fileBefore.ScriptFile);
        Assert.Null(fileBefore.Script);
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
        Assert.Contains("--file", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--file", "a.ps1", "--file", "b.ps1"])).Message);
        Assert.Contains("after --file", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--file", "a.ps1", "--", "echo hi"])).Message);
        Assert.Contains("after --file", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--file", "a.ps1", "extra"])).Message);

        Assert.Contains("nothing to run", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1", "--"])).Message);
        Assert.Contains("nothing to run", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "--json", "vm1", "--", "   "])).Message);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseExecArgs(["exec", "vm1"])).Message);
    }

    [Fact]
    public async Task ExecJsonFileMissingEmitsValidOutcomeJsonOnStdoutAndNonJsonWritesStderr()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"vmlab-missing-{Guid.NewGuid():N}.ps1");
        Assert.False(File.Exists(missingPath));

        // In-process RunExec with --json before or after <vm> emits one Outcome JSON on stdout and never calls the service.
        foreach (var argv in new[]
        {
            new[] { "exec", "vm1", "--json", "--file", missingPath },
            new[] { "exec", "--json", "vm1", "--file", missingPath },
            new[] { "exec", "--json", "--timeout", "120", "--file", missingPath, "vm1" },
        })
        {
            bool pipeCalled = false;
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = await Cli.RunExec(argv, stdout, stderr, call: (_, _, _) => { pipeCalled = true; return Task.FromResult(new JsonObject()); });

            Assert.Equal(1, exit);
            Assert.False(pipeCalled);
            Assert.Equal("", stderr.ToString());
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.Equal("vm1", json["vm"]?.GetValue<string>());
            Assert.Equal("vm_error", json["outcome"]?.GetValue<string>());
            Assert.Null(json["exit"]);
            Assert.Equal(argv.Contains("120") ? 120 : 600, json["timeoutSec"]?.GetValue<int>());
            Assert.False(string.IsNullOrWhiteSpace(json["error"]?.GetValue<string>()));
        }

        // Empty script file with --json also reports a valid vm_error Outcome JSON on stdout.
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = await Cli.RunExec(["exec", "vm1", "--json", "--file", "empty.ps1"], stdout, stderr, readFile: _ => "   ");
            Assert.Equal(1, exit);
            Assert.Equal("", stderr.ToString());
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.Equal("vm_error", json["outcome"]?.GetValue<string>());
            Assert.Equal("nothing to run", json["error"]?.GetValue<string>());
        }

        // Non-JSON RunExec leaves stdout empty and throws so Program.Main prints 'vmlab: <error>' to stderr.
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                Cli.RunExec(["exec", "vm1", "--file", missingPath], stdout, stderr, call: (_, _, _) => Task.FromResult(new JsonObject())));
            Assert.Equal("", stdout.ToString());
        }

        // End-to-end CLI process check capturing real stdout, stderr, and exit code through Program.Main.
        var exe = Path.Combine(AppContext.BaseDirectory, "vmlab.exe");
        Assert.True(File.Exists(exe), $"Expected test output executable at {exe}");

        static (int ExitCode, string Stdout, string Stderr) RunExe(string exePath, params string[] args)
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var p = Process.Start(psi)!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            Assert.True(p.WaitForExit(15_000));
            return (p.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
        }

        var jsonRun = RunExe(exe, "exec", "vm1", "--json", "--file", missingPath);
        Assert.NotEqual(0, jsonRun.ExitCode);
        Assert.Equal("", jsonRun.Stderr);
        var cliOutcome = JsonNode.Parse(jsonRun.Stdout.Trim())!.AsObject();
        Assert.Equal("vm1", cliOutcome["vm"]?.GetValue<string>());
        Assert.Equal("vm_error", cliOutcome["outcome"]?.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(cliOutcome["error"]?.GetValue<string>()));

        var jsonBeforeVmRun = RunExe(exe, "exec", "--json", "vm1", "--file", missingPath);
        Assert.NotEqual(0, jsonBeforeVmRun.ExitCode);
        Assert.Equal("", jsonBeforeVmRun.Stderr);
        Assert.Equal("vm_error", JsonNode.Parse(jsonBeforeVmRun.Stdout.Trim())!["outcome"]?.GetValue<string>());

        var plainRun = RunExe(exe, "exec", "vm1", "--file", missingPath);
        Assert.NotEqual(0, plainRun.ExitCode);
        Assert.Equal("", plainRun.Stdout);
        Assert.StartsWith("vmlab: ", plainRun.Stderr);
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

        Assert.False(Cli.ParseImagesArgs(["images"]));
        Assert.True(Cli.ParseImagesArgs(["images", "--json"]));
        var imagesErr = Assert.Throws<ArgumentException>(() => Cli.ParseImagesArgs(["images", "--badflag"]));
        Assert.Contains("--badflag", imagesErr.Message);
        Assert.Contains("usage:", imagesErr.Message);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseImagesArgs(["images", "extra"])).Message);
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
    [InlineData("--badflag", "net", "--badflag")]
    [InlineData("--badflag", "net", "--badflag", "on")]
    [InlineData("--json", "net", "vm1", "--json")]
    [InlineData("--json", "net", "vm1", "on", "--json")]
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
    [InlineData("--badflag", "image", "list", "--badflag")]
    [InlineData("--badflag", "images", "--badflag")]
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

        var imgSave = Cli.ParseImageArgs(["image", "save", "vm1", "--name", "myimg"]);
        Assert.Equal(("image-save", "vm1", "myimg"), (imgSave.Verb, imgSave.Target, imgSave.NewImage));
        var imgList = Cli.ParseImageArgs(["image", "list"]);
        Assert.Equal("images", imgList.Verb);
        Assert.False(imgList.Json);
        var imgListJson = Cli.ParseImageArgs(["image", "list", "--json"]);
        Assert.Equal("images", imgListJson.Verb);
        Assert.True(imgListJson.Json);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "list", "extra"])).Message);
        var imgListBadFlag = Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "list", "--badflag"]));
        Assert.Contains("--badflag", imgListBadFlag.Message);
        Assert.Contains("usage:", imgListBadFlag.Message);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "rm", "img1", "extra"])).Message);
    }

    [Fact]
    public async Task ListImagesAsyncOutputsJsonArrayOrPlainText()
    {
        var emptyOut = new StringWriter();
        int emptyCode = await Cli.ListImagesAsync(
            json: true,
            stdout: emptyOut,
            call: req =>
            {
                Assert.Equal("images", req["verb"]?.GetValue<string>());
                return Task.FromResult(new JsonObject { ["ok"] = true, ["images"] = new JsonArray() });
            },
            isArm64: false);
        Assert.Equal(0, emptyCode);
        Assert.Equal("[]", emptyOut.ToString().Trim());

        var populatedResponse = new JsonObject
        {
            ["ok"] = true,
            ["images"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "default",
                    ["id"] = "7f8c3d2e-9a41-4b5e-8c1a-2e6f0a9b3d4c",
                    ["created"] = "2026-04-10T18:22:05Z",
                    ["windows"] = "Windows 11 Enterprise, 26100.1742",
                    ["sizeGB"] = 19.9,
                    ["vms"] = 2,
                    ["default"] = true,
                    ["evalExpires"] = null,
                    ["adminUser"] = "vmlab-admin",
                    ["exists"] = true,
                }),
        };

        var jsonOut = new StringWriter();
        int jsonCode = await Cli.ListImagesAsync(
            json: true,
            stdout: jsonOut,
            call: _ => Task.FromResult(populatedResponse.DeepClone().AsObject()),
            isArm64: false);
        Assert.Equal(0, jsonCode);
        var parsed = JsonNode.Parse(jsonOut.ToString().Trim())!.AsArray();
        var item = Assert.Single(parsed)!.AsObject();
        Assert.Equal("default", item["name"]!.GetValue<string>());
        Assert.Equal("7f8c3d2e-9a41-4b5e-8c1a-2e6f0a9b3d4c", item["id"]!.GetValue<string>());
        Assert.Equal("2026-04-10T18:22:05Z", item["created"]!.GetValue<string>());
        Assert.True(item["default"]!.GetValue<bool>());

        var plainOut = new StringWriter();
        int plainCode = await Cli.ListImagesAsync(
            json: false,
            stdout: plainOut,
            call: _ => Task.FromResult(populatedResponse.DeepClone().AsObject()),
            isArm64: false);
        Assert.Equal(0, plainCode);
        Assert.Contains("default", plainOut.ToString());
        Assert.DoesNotContain("7f8c3d2e-9a41-4b5e-8c1a-2e6f0a9b3d4c", plainOut.ToString());

        // MCP vm_images exposes id and created when present.
        var (mcpPopText, mcpPopErr) = Mcp.Format("vm_images", new JsonObject(), populatedResponse.DeepClone().AsObject());
        Assert.False(mcpPopErr);
        Assert.Contains("id=7f8c3d2e-9a41-4b5e-8c1a-2e6f0a9b3d4c", mcpPopText);
        Assert.Contains("created=2026-04-10T18:22:05Z", mcpPopText);
    }

    [Fact]
    public void ImageAddArgsParseValidOptionsAndRejectInvalidCombinations()
    {
        var evalDefault = Cli.ParseImageArgs(["image", "add", "--eval"]);
        Assert.Equal("image-add", evalDefault.Verb);
        Assert.Equal("default", evalDefault.Target);
        Assert.True(evalDefault.Eval);
        Assert.Null(evalDefault.Source);
        Assert.Null(evalDefault.Provision);
        Assert.False(evalDefault.Force);

        var full = Cli.ParseImageArgs(["image", "add", "--source", @".\win11.iso", "--name", "win11", "--provision", @".\tools.ps1", "--force"]);
        Assert.Equal("image-add", full.Verb);
        Assert.Equal("win11", full.Target);
        Assert.False(full.Eval);
        Assert.Equal(@".\win11.iso", full.Source);
        Assert.Equal(@".\tools.ps1", full.Provision);
        Assert.True(full.Force);

        // Both --eval and --source rejected
        Assert.Contains("not both", Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "add", "--eval", "--source", "a.iso"])).Message);
        // Neither --eval nor --source rejected
        Assert.Contains("--eval or --source", Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "add", "--name", "foo"])).Message);
        // Legacy --image flag gets helpful hint
        Assert.Contains("--source", Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "add", "--image", "a.iso"])).Message);
        // Missing values & invalid names
        Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "add", "--source"]));
        Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "add", "--source", "--force"]));
        Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "add", "--eval", "--name"]));
        Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "add", "--eval", "--name", "x"]));
        Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "add", "--eval", "--provision"]));
        Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "add", "--eval", "--bogus"]));
        Assert.Throws<ArgumentException>(() => Cli.ParseImageArgs(["image", "add", "--eval", "extra"]));

        // Request builder checks Arm64 --eval, requires admin for --source, resolves source, and loads provision payload client-side
        var armEx = Assert.Throws<ArgumentException>(() => Cli.BuildImageAddRequest(evalDefault, osArch: Architecture.Arm64));
        Assert.Contains("x64", armEx.Message, StringComparison.OrdinalIgnoreCase);

        var nonAdminSrc = Assert.Throws<UnauthorizedAccessException>(() =>
            Cli.BuildImageAddRequest(full, osArch: Architecture.X64, isAdmin: false));
        Assert.Contains("administrator", nonAdminSrc.Message, StringComparison.OrdinalIgnoreCase);

        var req = Cli.BuildImageAddRequest(
            full,
            osArch: Architecture.X64,
            readProvision: _ => new ImageBuilder.ProvisionPayload("tools.ps1", ".ps1", "dGVzdA=="),
            validateSource: _ => @"C:\iso\win11.iso",
            isAdmin: true);
        Assert.Equal("image-add", req["verb"]?.GetValue<string>());
        Assert.Equal("win11", req["image"]?.GetValue<string>());
        Assert.Equal(@"C:\iso\win11.iso", req["source"]?.GetValue<string>());
        Assert.Equal("tools.ps1", req["provisionName"]?.GetValue<string>());
        Assert.Equal(".ps1", req["provisionExt"]?.GetValue<string>());
        Assert.Equal("dGVzdA==", req["provisionContentBase64"]?.GetValue<string>());
        Assert.True(req["force"]?.GetValue<bool>());

        // Success formatting for default eval and named non-eval images (no duplicate 'vmlab new --image' line).
        var evalOut = Cli.FormatImageAddSuccess(new JsonObject { ["image"] = "default", ["default"] = true, ["evalExpires"] = "2027-03-05" });
        Assert.Contains("Image 'default' is ready (the default).", evalOut);
        Assert.Contains("expires on 2027-03-05", evalOut);
        Assert.Contains("vmlab image add --eval --force", evalOut);
        Assert.Contains("Try: vmlab new", evalOut);

        var namedOut = Cli.FormatImageAddSuccess(new JsonObject { ["image"] = "win10", ["default"] = false });
        Assert.Contains("Image 'win10' is ready.", namedOut);
        Assert.DoesNotContain("evaluation", namedOut);
        Assert.Contains("Try: vmlab new --image win10", namedOut);
        Assert.Single(namedOut.Split("vmlab new --image win10"), s => s.Contains("Image 'win10' is ready."));

        // FormatImageList handles 0 images cleanly for both x64 and Arm64, and lists existing images.
        var emptyX64 = Cli.FormatImageList([], isArm64: false);
        Assert.Contains("vmlab image add --eval", emptyX64);
        Assert.Contains("vmlab image add --source", emptyX64);
        var emptyArm = Cli.FormatImageList([], isArm64: true);
        Assert.Contains("vmlab image add --source <windows-arm64.iso>", emptyArm);
        Assert.DoesNotContain("--eval", emptyArm);
        var nonEmpty = Cli.FormatImageList(new JsonArray(new JsonObject { ["name"] = "default", ["default"] = true, ["windows"] = "Win 11", ["sizeGB"] = 18.0, ["vms"] = 1, ["adminUser"] = "vmlab-admin", ["exists"] = true }), isArm64: false);
        Assert.Contains("default", nonEmpty);

        // MCP vm_images with 0 images points to vmlab image add.
        var (mcpZeroText, mcpZeroErr) = Mcp.Format("vm_images", new JsonObject(), new JsonObject { ["ok"] = true, ["images"] = new JsonArray() });
        Assert.False(mcpZeroErr);
        Assert.Contains("vmlab image add", mcpZeroText);
    }

    [Fact]
    public async Task DoubleClickConsoleDetectionAndInteractiveInstallPromptWorkCleanly()
    {
        // Only no-args + non-redirected + single console process triggers interactive install.
        Assert.True(Program.ShouldPromptInteractiveInstall([], isInputRedirected: false, isOutputRedirected: false, () => 1));
        Assert.False(Program.ShouldPromptInteractiveInstall([], isInputRedirected: false, isOutputRedirected: false, () => 2));
        Assert.False(Program.ShouldPromptInteractiveInstall([], isInputRedirected: false, isOutputRedirected: false, () => 0));
        Assert.False(Program.ShouldPromptInteractiveInstall([], isInputRedirected: true, isOutputRedirected: false, () => 1));
        Assert.False(Program.ShouldPromptInteractiveInstall([], isInputRedirected: false, isOutputRedirected: true, () => 1));

        bool queriedConsole = false;
        Assert.False(Program.ShouldPromptInteractiveInstall(["--help"], false, false, () => { queriedConsole = true; return 1; }));
        Assert.False(Program.ShouldPromptInteractiveInstall(["list"], false, false, () => { queriedConsole = true; return 1; }));
        Assert.False(queriedConsole);

        static Task<Program.InteractiveServiceStatus> NotInstalledProbe(string _) =>
            Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.NotInstalled,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.NotReachable)));

        // Enter (default Y) runs setup(["--no-next-step"]), re-probes, prints quick-start commands, and keeps the terminal open via runShell.
        int setupCalls = 0, shellCalls = 0, enterProbes = 0;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int codeEnter = await Program.RunInteractiveInstallAsync(
            new StringReader("\n"),
            stdout,
            stderr,
            a => { setupCalls++; Assert.Equal(["--no-next-step"], a); return 0; },
            packaged: false,
            probe: v => Task.FromResult(++enterProbes == 1
                ? new Program.InteractiveServiceStatus(Client.ServiceState.NotInstalled, new Cli.PipeProbeResult(Cli.PipeProbeStatus.NotReachable))
                : new Program.InteractiveServiceStatus(Client.ServiceState.Running, new Cli.PipeProbeResult(Cli.PipeProbeStatus.Ok, ServiceVersion: v, ImageCount: 0))),
            runShell: _ => shellCalls++,
            isArm64: false,
            getPackagedPathNote: _ => null);
        Assert.Equal(0, codeEnter);
        Assert.Equal(1, setupCalls);
        Assert.Equal(1, shellCalls);
        Assert.Contains($"vmlab {Program.Version}", stdout.ToString());
        Assert.Contains("Install vmlab to", stdout.ToString());
        Assert.Contains("Try these commands:", stdout.ToString());
        Assert.Contains("vmlab image add --eval", stdout.ToString());
        Assert.Contains("Type 'exit' or close this window when done.", stdout.ToString());
        Assert.DoesNotContain("Press Enter to close...", stdout.ToString());
        Assert.DoesNotContain("could not verify the vmlab service after setup", stdout.ToString());
        Assert.Equal("", stderr.ToString());

        // M2: Setup.ParseArgs supports --no-next-step and BuildInstallElevateArgs forwards it.
        Assert.False(Setup.ParseArgs([]).SuppressNextStep);
        Assert.True(Setup.ParseArgs(["--no-next-step"]).SuppressNextStep);
        Assert.Contains("--no-next-step", Setup.BuildInstallElevateArgs(["--no-next-step"], "S-1-5-21-1-2-3-1000", packaged: true));

        // 'YES' runs setup and launches the interactive shell.
        setupCalls = 0;
        shellCalls = 0;
        Assert.Equal(0, await Program.RunInteractiveInstallAsync(
            new StringReader("YES\n"),
            new StringWriter(),
            new StringWriter(),
            _ => { setupCalls++; return 0; },
            packaged: false,
            probe: NotInstalledProbe,
            runShell: _ => shellCalls++,
            isArm64: false,
            getPackagedPathNote: _ => null));
        Assert.Equal(1, setupCalls);
        Assert.Equal(1, shellCalls);

        // 'n' and EOF cancel without calling setup or launching the shell.
        setupCalls = 0;
        shellCalls = 0;
        var cancelOut = new StringWriter();
        Assert.Equal(0, await Program.RunInteractiveInstallAsync(
            new StringReader("n\n\n"),
            cancelOut,
            new StringWriter(),
            _ => { setupCalls++; return 0; },
            packaged: false,
            probe: NotInstalledProbe,
            runShell: _ => shellCalls++,
            getPackagedPathNote: _ => null));
        Assert.Equal(0, setupCalls);
        Assert.Equal(0, shellCalls);
        Assert.Contains("Canceled. Nothing was changed.", cancelOut.ToString());
        Assert.Contains("Press Enter to close...", cancelOut.ToString());

        setupCalls = 0;
        shellCalls = 0;
        var eofOut = new StringWriter();
        Assert.Equal(0, await Program.RunInteractiveInstallAsync(
            new StringReader(""),
            eofOut,
            new StringWriter(),
            _ => { setupCalls++; return 0; },
            packaged: false,
            probe: NotInstalledProbe,
            runShell: _ => shellCalls++,
            getPackagedPathNote: _ => null));
        Assert.Equal(0, setupCalls);
        Assert.Equal(0, shellCalls);
        Assert.Contains("Canceled. Nothing was changed.", eofOut.ToString());

        // Reboot-required (3010) and non-zero setup exit codes do not launch the shell and wait for Enter.
        shellCalls = 0;
        var rebootOut = new StringWriter();
        int rebootCode = await Program.RunInteractiveInstallAsync(
            new StringReader("y\n\n"),
            rebootOut,
            new StringWriter(),
            _ => Setup.ExitRebootRequired,
            packaged: true,
            probe: NotInstalledProbe,
            runShell: _ => shellCalls++,
            getPackagedPathNote: _ => null);
        Assert.Equal(Setup.ExitRebootRequired, rebootCode);
        Assert.Equal(0, shellCalls);
        Assert.Contains("Press Enter to close...", rebootOut.ToString());

        shellCalls = 0;
        var failOut = new StringWriter();
        int failExitCode = await Program.RunInteractiveInstallAsync(
            new StringReader("y\n\n"),
            failOut,
            new StringWriter(),
            _ => 1,
            packaged: true,
            probe: NotInstalledProbe,
            runShell: _ => shellCalls++,
            getPackagedPathNote: _ => null);
        Assert.Equal(1, failExitCode);
        Assert.Equal(0, shellCalls);
        Assert.Contains("Press Enter to close...", failOut.ToString());

        // Setup exception prints error to stderr, skips shell, and waits at 'Press Enter to close...'.
        shellCalls = 0;
        var errOut = new StringWriter();
        var errErr = new StringWriter();
        int failCode = await Program.RunInteractiveInstallAsync(
            new StringReader("y\n\n"),
            errOut,
            errErr,
            _ => throw new InvalidOperationException("administrator permission is needed for setup"),
            packaged: false,
            probe: NotInstalledProbe,
            runShell: _ => shellCalls++,
            getPackagedPathNote: _ => null);
        Assert.Equal(1, failCode);
        Assert.Equal(0, shellCalls);
        Assert.Contains("administrator permission is needed for setup", errErr.ToString());
        Assert.Contains("Press Enter to close...", errOut.ToString());
    }

    [Theory]
    [InlineData("Running", "Ok", "0.8.0", "0.8.0", "Ready")]
    [InlineData("Running", "Ok", null, "0.8.0", "UpdateService")]
    [InlineData("Running", "Ok", "   ", "0.8.0", "UpdateService")]
    [InlineData("Running", "VersionMismatch", "unknown", "0.8.0", "UpdateService")]
    [InlineData("Running", "VersionMismatch", "not-semver", "0.8.0", "UpdateService")]
    [InlineData("Running", "VersionMismatch", "0.7.0", "0.8.0", "UpdateService")]
    [InlineData("Running", "VersionMismatch", "0.9.0", "0.8.0", "CliOlderThanService")]
    [InlineData("Running", "AccessDenied", null, "0.8.0", "EnableAccess")]
    [InlineData("NotInstalled", "NotReachable", null, "0.8.0", "InstallService")]
    [InlineData("NotInstalled", "Error", null, "0.8.0", "InstallService")]
    [InlineData("Stopped", "NotReachable", null, "0.8.0", "RepairService")]
    [InlineData("Unknown", "Error", null, "0.8.0", "RepairService")]
    [InlineData("StartPending", "NotReachable", null, "0.8.0", "ServicePending")]
    [InlineData("StopPending", "NotReachable", null, "0.8.0", "ServicePending")]
    [InlineData("Running", "NotReachable", null, "0.8.0", "ServiceUnreachable")]
    [InlineData("Running", "Error", null, "0.8.0", "ServiceUnreachable")]
    public void ClassifyInteractiveLaunchHandlesAllServiceAndPipeStates(
        string svcStateName,
        string pipeStatusName,
        string? svcVer,
        string cliVer,
        string expectedName)
    {
        var svcState = Enum.Parse<Client.ServiceState>(svcStateName);
        var pipeStatus = Enum.Parse<Cli.PipeProbeStatus>(pipeStatusName);
        var expected = Enum.Parse<Program.InteractiveLaunchAction>(expectedName);
        var status = new Program.InteractiveServiceStatus(svcState, new Cli.PipeProbeResult(pipeStatus, ServiceVersion: svcVer));
        Assert.Equal(expected, Program.ClassifyInteractiveLaunch(status, cliVer));
    }

    [Fact]
    public async Task InteractiveLaunchWhenServiceIsReadySkipsSetupAndOpensShell()
    {
        // 0 base images on x64
        int setupCalls = 0, shellCalls = 0;
        var x64ZeroOut = new StringWriter();
        var x64ZeroErr = new StringWriter();
        int rc0 = await Program.RunInteractiveInstallAsync(
            new StringReader(""),
            x64ZeroOut,
            x64ZeroErr,
            _ => { setupCalls++; return 0; },
            packaged: true,
            probe: v => Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.Running,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.Ok, ServiceVersion: v, ImageCount: 0))),
            runShell: packaged => { Assert.True(packaged); shellCalls++; },
            isArm64: false,
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(0, rc0);
        Assert.Equal(0, setupCalls);
        Assert.Equal(1, shellCalls);
        Assert.Equal("", x64ZeroErr.ToString());
        var x64ZeroText = x64ZeroOut.ToString();
        Assert.Contains("vmlab 0.8.0 - throwaway Windows VMs on Hyper-V", x64ZeroText);
        Assert.Contains("Service: running (v0.8.0), 0 base images", x64ZeroText);
        Assert.Contains("vmlab image add --eval", x64ZeroText);
        Assert.Contains("vmlab image add --source <windows.iso>", x64ZeroText);
        Assert.Contains("vmlab status", x64ZeroText);
        Assert.Contains("vmlab doctor", x64ZeroText);
        Assert.Contains("vmlab --help", x64ZeroText);
        Assert.Contains("Type 'exit' or close this window when done.", x64ZeroText);
        Assert.DoesNotContain("[Y/n]", x64ZeroText);
        Assert.DoesNotContain("Press Enter to close...", x64ZeroText);

        // 0 base images on Arm64 omits --eval and points to Arm64 ISO in Administrator terminal.
        shellCalls = 0;
        var armZeroOut = new StringWriter();
        int rcArm = await Program.RunInteractiveInstallAsync(
            new StringReader(""),
            armZeroOut,
            new StringWriter(),
            _ => { setupCalls++; return 0; },
            packaged: true,
            probe: v => Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.Running,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.Ok, ServiceVersion: v, ImageCount: 0))),
            runShell: _ => shellCalls++,
            isArm64: true,
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(0, rcArm);
        Assert.Equal(0, setupCalls);
        Assert.Equal(1, shellCalls);
        var armZeroText = armZeroOut.ToString();
        Assert.Contains("vmlab image add --source <windows-arm64.iso>", armZeroText);
        Assert.Contains("Administrator terminal", armZeroText);
        Assert.DoesNotContain("--eval", armZeroText);

        // >= 1 base image shows day-to-day VM commands and packaged PATH note when alias is missing.
        shellCalls = 0;
        var readyOut = new StringWriter();
        int rcReady = await Program.RunInteractiveInstallAsync(
            new StringReader(""),
            readyOut,
            new StringWriter(),
            _ => { setupCalls++; return 0; },
            packaged: true,
            probe: v => Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.Running,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.Ok, ServiceVersion: v, ImageCount: 2))),
            runShell: _ => shellCalls++,
            isArm64: false,
            cliVersion: "0.8.0",
            getPackagedPathNote: p => Program.InteractivePackagedPathNote(p, @"C:\Windows\System32", _ => false));
        Assert.Equal(0, rcReady);
        Assert.Equal(0, setupCalls);
        Assert.Equal(1, shellCalls);
        var readyText = readyOut.ToString();
        Assert.Contains("Service: running (v0.8.0), 2 base images", readyText);
        Assert.Contains("vmlab new", readyText);
        Assert.Contains("vmlab list", readyText);
        Assert.Contains("vmlab open <vm>", readyText);
        Assert.Contains("vmlab exec <vm> -- <cmd>", readyText);
        Assert.Contains("Note: 'vmlab' is not on PATH", readyText);
        Assert.DoesNotContain("vmlab image add --eval", readyText);
        Assert.DoesNotContain("Press Enter to close...", readyText);

        // Shell launch failure falls back cleanly to 'Press Enter to close...'.
        var fallbackOut = new StringWriter();
        var fallbackErr = new StringWriter();
        int rcFallback = await Program.RunInteractiveInstallAsync(
            new StringReader("\n"),
            fallbackOut,
            fallbackErr,
            _ => 0,
            packaged: true,
            probe: v => Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.Running,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.Ok, ServiceVersion: v, ImageCount: 1))),
            runShell: _ => throw new InvalidOperationException("shell missing"),
            isArm64: false,
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(1, rcFallback);
        Assert.Contains("shell missing", fallbackErr.ToString());
        Assert.Contains("Press Enter to close...", fallbackOut.ToString());
    }

    [Fact]
    public async Task InteractiveLaunchHandlesVersionMismatchAccessDeniedServiceStatesAndRecovery()
    {
        // Service older than CLI -> prompts update, runs setup, re-probes, and opens shell.
        int setupCalls = 0, shellCalls = 0, probeCalls = 0;
        var updateOut = new StringWriter();
        int rcUpdate = await Program.RunInteractiveInstallAsync(
            new StringReader("y\n"),
            updateOut,
            new StringWriter(),
            _ => { setupCalls++; return 0; },
            packaged: true,
            probe: v =>
            {
                probeCalls++;
                return Task.FromResult(probeCalls == 1
                    ? new Program.InteractiveServiceStatus(
                        Client.ServiceState.Running,
                        new Cli.PipeProbeResult(Cli.PipeProbeStatus.VersionMismatch, ServiceVersion: "0.7.0", ImageCount: 1))
                    : new Program.InteractiveServiceStatus(
                        Client.ServiceState.Running,
                        new Cli.PipeProbeResult(Cli.PipeProbeStatus.Ok, ServiceVersion: v, ImageCount: 1)));
            },
            runShell: _ => shellCalls++,
            isArm64: false,
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(0, rcUpdate);
        Assert.Equal(1, setupCalls);
        Assert.Equal(1, shellCalls);
        Assert.Contains("Update the vmlab background service (v0.7.0 to v0.8.0)? [Y/n] ", updateOut.ToString());
        Assert.Contains("vmlab new", updateOut.ToString());
        Assert.DoesNotContain("Press Enter to close...", updateOut.ToString());

        // Service newer than CLI -> does NOT prompt downgrade, prints mismatch message, waits for Enter.
        setupCalls = 0;
        shellCalls = 0;
        var olderOut = new StringWriter();
        var olderErr = new StringWriter();
        int rcOlder = await Program.RunInteractiveInstallAsync(
            new StringReader("\n"),
            olderOut,
            olderErr,
            _ => { setupCalls++; return 0; },
            packaged: true,
            probe: _ => Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.Running,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.VersionMismatch, ServiceVersion: "0.9.0", ImageCount: 1))),
            runShell: _ => shellCalls++,
            isArm64: false,
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(1, rcOlder);
        Assert.Equal(0, setupCalls);
        Assert.Equal(0, shellCalls);
        Assert.Contains(Errors.ServiceVersionMismatch("0.9.0", "0.8.0"), olderErr.ToString());
        Assert.DoesNotContain("[Y/n]", olderOut.ToString());
        Assert.Contains("Press Enter to close...", olderOut.ToString());

        // H3 & H2: Setup.AssertNotDowngradingService refuses downgrades (including +gitsha ProductVersion) and
        // ResolveInstalledServiceVersion falls back to on-disk exe version when stopped or ping fails.
        var downgradeEx = Assert.Throws<InvalidOperationException>(() => Setup.AssertNotDowngradingService("0.9.0", "0.8.0"));
        Assert.Contains(Errors.ServiceVersionMismatch("0.9.0", "0.8.0"), downgradeEx.Message);
        Assert.Contains("vmlab setup", downgradeEx.Message);
        Assert.Throws<InvalidOperationException>(() => Setup.AssertNotDowngradingService("0.9.0+abc123", "0.8.0"));
        Assert.Throws<InvalidOperationException>(() => Setup.AssertNotDowngradingService("0.8.0", "0.8.0-rc1"));
        Setup.AssertNotDowngradingService("0.8.0", "0.8.0");
        Setup.AssertNotDowngradingService("0.8.0+abc123", "0.8.0");
        Setup.AssertNotDowngradingService("0.7.0", "0.8.0");
        Setup.AssertNotDowngradingService(null, "0.8.0");
        Setup.AssertNotDowngradingService("unknown", "0.8.0");

        // Stopped service falls back to on-disk ProductVersion without pinging.
        bool pingCalledWhenStopped = false;
        var stoppedVer = Setup.ResolveInstalledServiceVersion(
            isServiceRunning: () => false,
            tryPingVersion: () => { pingCalledWhenStopped = true; return "0.7.0"; },
            installedExeExists: () => true,
            readInstalledExeVersion: () => "0.9.0+abc123");
        Assert.False(pingCalledWhenStopped);
        Assert.Equal("0.9.0+abc123", stoppedVer);
        Assert.Throws<InvalidOperationException>(() => Setup.AssertNotDowngradingService(stoppedVer, "0.8.0"));

        // Running service whose ping fails or returns null falls back to on-disk ProductVersion.
        var pingFailVer = Setup.ResolveInstalledServiceVersion(
            isServiceRunning: () => true,
            tryPingVersion: () => throw new TimeoutException("ping timed out"),
            installedExeExists: () => true,
            readInstalledExeVersion: () => "0.9.0+deadbeef");
        Assert.Equal("0.9.0+deadbeef", pingFailVer);
        Assert.Throws<InvalidOperationException>(() => Setup.AssertNotDowngradingService(pingFailVer, "0.8.0"));

        var pingNullVer = Setup.ResolveInstalledServiceVersion(
            isServiceRunning: () => true,
            tryPingVersion: () => null,
            installedExeExists: () => true,
            readInstalledExeVersion: () => "0.9.0+1234");
        Assert.Equal("0.9.0+1234", pingNullVer);

        // Live ping wins when available; unreadable/missing exe returns null safely.
        Assert.Equal("0.8.0", Setup.ResolveInstalledServiceVersion(
            isServiceRunning: () => true,
            tryPingVersion: () => "0.8.0",
            installedExeExists: () => true,
            readInstalledExeVersion: () => "0.9.0+abc123"));
        Assert.Null(Setup.ResolveInstalledServiceVersion(
            isServiceRunning: () => false,
            tryPingVersion: () => null,
            installedExeExists: () => true,
            readInstalledExeVersion: () => throw new InvalidOperationException("reparse point")));
        Assert.Null(Setup.ResolveInstalledServiceVersion(
            isServiceRunning: () => false,
            tryPingVersion: () => null,
            installedExeExists: () => false,
            readInstalledExeVersion: () => "0.9.0"));

        // H3: AccessDenied on an older CLI -> elevated setup refuses downgrade, skips shell, waits for Enter.
        shellCalls = 0;
        var downgradeOut = new StringWriter();
        var downgradeErr = new StringWriter();
        int rcDowngrade = await Program.RunInteractiveInstallAsync(
            new StringReader("y\n\n"),
            downgradeOut,
            downgradeErr,
            _ => { Setup.AssertNotDowngradingService("0.9.0", "0.8.0"); return 0; },
            packaged: true,
            probe: _ => Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.Running,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.AccessDenied))),
            runShell: _ => shellCalls++,
            isArm64: false,
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(1, rcDowngrade);
        Assert.Equal(0, shellCalls);
        Assert.Contains("refusing to downgrade", downgradeErr.ToString());
        Assert.Contains("Press Enter to close...", downgradeOut.ToString());

        // Pipe access denied -> prompts to enable non-admin access, runs setup, opens shell.
        setupCalls = 0;
        shellCalls = 0;
        int accessProbes = 0;
        var accessOut = new StringWriter();
        int rcAccess = await Program.RunInteractiveInstallAsync(
            new StringReader("\n"),
            accessOut,
            new StringWriter(),
            _ => { setupCalls++; return 0; },
            packaged: true,
            probe: v => Task.FromResult(++accessProbes == 1
                ? new Program.InteractiveServiceStatus(Client.ServiceState.Running, new Cli.PipeProbeResult(Cli.PipeProbeStatus.AccessDenied))
                : new Program.InteractiveServiceStatus(Client.ServiceState.Running, new Cli.PipeProbeResult(Cli.PipeProbeStatus.Ok, ServiceVersion: v, ImageCount: 0))),
            runShell: _ => shellCalls++,
            isArm64: false,
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(0, rcAccess);
        Assert.Equal(1, setupCalls);
        Assert.Equal(1, shellCalls);
        Assert.Contains("Enable non-admin access for your account on the vmlab service? [Y/n] ", accessOut.ToString());
        Assert.DoesNotContain("Press Enter to close...", accessOut.ToString());

        // M1 & M4: Service stopped -> says "stopped", surfaces Detail, runs setup, reports non-Ok re-probe note, opens shell.
        setupCalls = 0;
        shellCalls = 0;
        var stoppedOut = new StringWriter();
        int rcStopped = await Program.RunInteractiveInstallAsync(
            new StringReader("y\n"),
            stoppedOut,
            new StringWriter(),
            _ => { setupCalls++; return 0; },
            packaged: true,
            probe: _ => Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.Stopped,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.NotReachable, Detail: "pipe closed"))),
            runShell: _ => shellCalls++,
            isArm64: false,
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(0, rcStopped);
        Assert.Equal(1, setupCalls);
        Assert.Equal(1, shellCalls);
        Assert.Contains("Details: pipe closed", stoppedOut.ToString());
        Assert.Contains("The vmlab service is stopped. Run setup to start or repair it? [Y/n] ", stoppedOut.ToString());
        Assert.Contains("Note: could not verify the vmlab service after setup (NotReachable)", stoppedOut.ToString());

        // M1: Running + unresponsive pipe -> does NOT say "not running" or invoke setup; surfaces Detail and waits for Enter.
        setupCalls = 0;
        shellCalls = 0;
        var runningErrOut = new StringWriter();
        int rcRunningErr = await Program.RunInteractiveInstallAsync(
            new StringReader("\n"),
            runningErrOut,
            new StringWriter(),
            _ => { setupCalls++; return 0; },
            packaged: true,
            probe: _ => Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.Running,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.Error, Detail: "ping timed out"))),
            runShell: _ => shellCalls++,
            isArm64: false,
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(1, rcRunningErr);
        Assert.Equal(0, setupCalls);
        Assert.Equal(0, shellCalls);
        Assert.Contains("The vmlab service is running, but did not answer the pipe check.", runningErrOut.ToString());
        Assert.Contains("Details: ping timed out", runningErrOut.ToString());
        Assert.DoesNotContain("is not running", runningErrOut.ToString());
        Assert.Contains("Press Enter to close...", runningErrOut.ToString());

        // M1: StartPending -> says "still starting", does NOT say "not running", waits for Enter.
        var startingOut = new StringWriter();
        int rcStarting = await Program.RunInteractiveInstallAsync(
            new StringReader("\n"),
            startingOut,
            new StringWriter(),
            _ => 0,
            packaged: true,
            probe: _ => Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.StartPending,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.NotReachable))),
            runShell: _ => { },
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(1, rcStarting);
        Assert.Contains("still starting", startingOut.ToString());
        Assert.DoesNotContain("is not running", startingOut.ToString());
        Assert.Contains("Press Enter to close...", startingOut.ToString());

        // M6/L2: Initial probe throws -> falls back to Unknown status prompt with Detail; post-setup re-probe throws ->
        // prints vmlab doctor note, preserves pre-setup ImageCount, and shell failure after setup returns fallbackExitCode 0.
        int initProbeCalls = 0;
        var initThrowOut = new StringWriter();
        int rcInitThrow = await Program.RunInteractiveInstallAsync(
            new StringReader("n\n\n"),
            initThrowOut,
            new StringWriter(),
            _ => 0,
            packaged: true,
            probe: _ => { initProbeCalls++; throw new InvalidOperationException("scm offline"); },
            runShell: _ => { },
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(0, rcInitThrow);
        Assert.Equal(1, initProbeCalls);
        Assert.Contains("Details: scm offline", initThrowOut.ToString());
        Assert.Contains("Could not check the vmlab service status.", initThrowOut.ToString());

        int reprobeCalls = 0;
        var reprobeOut = new StringWriter();
        var reprobeErr = new StringWriter();
        int rcReprobe = await Program.RunInteractiveInstallAsync(
            new StringReader("y\n\n"),
            reprobeOut,
            reprobeErr,
            _ => 0,
            packaged: true,
            probe: _ =>
            {
                reprobeCalls++;
                if (reprobeCalls == 1)
                    return Task.FromResult(new Program.InteractiveServiceStatus(
                        Client.ServiceState.Running,
                        new Cli.PipeProbeResult(Cli.PipeProbeStatus.VersionMismatch, ServiceVersion: "0.7.0", ImageCount: 2)));
                throw new InvalidOperationException("transient pipe error");
            },
            runShell: _ => throw new InvalidOperationException("pwsh crashed"),
            isArm64: false,
            cliVersion: "0.8.0",
            getPackagedPathNote: _ => null);
        Assert.Equal(0, rcReprobe);
        Assert.Contains("vmlab doctor", reprobeOut.ToString());
        Assert.Contains("transient pipe error", reprobeOut.ToString());
        Assert.Contains("vmlab new", reprobeOut.ToString());
        Assert.Contains("pwsh crashed", reprobeErr.ToString());
        Assert.Contains("Press Enter to close...", reprobeOut.ToString());
    }

    [Fact]
    public void InteractiveShellResolutionWorkingDirectoryAndPathRefreshWorkCleanly()
    {
        const string profile = @"C:\Users\alice";
        const string sysDir = @"C:\Windows\System32";
        const string winDir = @"C:\Windows";
        const string pfDir = @"C:\Program Files";
        const string localApp = @"C:\Users\alice\AppData\Local";
        const string progDir = @"C:\Program Files\vmlab";

        static string ResolveDir(string dir, Func<string, bool>? exists = null, bool isPackaged = false, string? processPath = null) =>
            Program.ResolveInteractiveWorkingDirectory(
                dir,
                userProfile: profile,
                systemDir: sysDir,
                windowsDir: winDir,
                programFilesDir: pfDir,
                localAppDataDir: localApp,
                programDir: progDir,
                dirExists: exists ?? (_ => true),
                isPackaged: isPackaged,
                processPath: processPath);

        Assert.Equal(profile, ResolveDir(@"C:\Windows\System32"));
        Assert.Equal(profile, ResolveDir(@"C:\Windows"));
        Assert.Equal(profile, ResolveDir(@"C:\Program Files\WindowsApps\nmetulev.vmlab_0.8.0.10000_x64__abc123"));
        Assert.Equal(profile, ResolveDir(@"C:\Users\alice\AppData\Local\Microsoft\WindowsApps"));
        Assert.Equal(profile, ResolveDir(@"C:\Program Files\vmlab"));
        // L3: Secondary package volume (e.g. D:\WindowsApps\...) maps to UserProfile when packaged.
        Assert.Equal(
            profile,
            ResolveDir(
                @"D:\WindowsApps\nmetulev.vmlab_0.8.0.10000_x64__abc123",
                isPackaged: true,
                processPath: @"D:\WindowsApps\nmetulev.vmlab_0.8.0.10000_x64__abc123\vmlab.exe"));
        Assert.Equal(@"C:\Users\alice\source", ResolveDir(@"C:\Users\alice\source"));
        Assert.Equal(@"C:\Windows2\work", ResolveDir(@"C:\Windows2\work"));
        Assert.Equal(@"C:\Windows\System32", ResolveDir(@"C:\Windows\System32", _ => false));

        // H1/M1/M3: ResolveInteractiveShell checks %ProgramFiles%\PowerShell\7\pwsh.exe and otherwise falls back to Windows PowerShell (no PATH scan).
        Assert.Equal(
            @"C:\Program Files\PowerShell\7\pwsh.exe",
            Program.ResolveInteractiveShell(
                p => string.Equals(p, @"C:\Program Files\PowerShell\7\pwsh.exe", StringComparison.OrdinalIgnoreCase),
                programFilesDir: pfDir));
        Assert.Equal(
            Setup.PowerShellExe,
            Program.ResolveInteractiveShell(_ => false, programFilesDir: pfDir));
        Assert.Equal(
            Setup.PowerShellExe,
            Program.ResolveInteractiveShell(_ => true, programFilesDir: ""));

        // M5: LaunchShellWithFallback retries once with Setup.PowerShellExe on Win32Exception or IOException.
        var tried = new List<string>();
        var retryPsi = new ProcessStartInfo(@"C:\Program Files\PowerShell\7\pwsh.exe");
        Program.LaunchShellWithFallback(retryPsi, p =>
        {
            tried.Add(p.FileName);
            if (tried.Count == 1) throw new System.ComponentModel.Win32Exception(1920);
        });
        Assert.Equal([@"C:\Program Files\PowerShell\7\pwsh.exe", Setup.PowerShellExe], tried);

        var ioTried = new List<string>();
        Program.LaunchShellWithFallback(new ProcessStartInfo(@"C:\Program Files\PowerShell\7\pwsh.exe"), p =>
        {
            ioTried.Add(p.FileName);
            if (ioTried.Count == 1) throw new IOException("broken alias");
        });
        Assert.Equal([@"C:\Program Files\PowerShell\7\pwsh.exe", Setup.PowerShellExe], ioTried);

        int psAttempts = 0;
        Assert.Throws<System.ComponentModel.Win32Exception>(() =>
            Program.LaunchShellWithFallback(new ProcessStartInfo(Setup.PowerShellExe), _ =>
            {
                psAttempts++;
                throw new System.ComponentModel.Win32Exception(2);
            }));
        Assert.Equal(1, psAttempts);

        // M2/M4/M6: Setup.PathContainsDir, Setup.WithoutDir, EnsureProgramDirOnPath, and RemoveProgramDirFromPath
        // handle quoted, padded, forward-slash, multi-trailing-slash, drive-root, %ProgramFiles%, relative '.', and empty PATH.
        Assert.Equal(@"C:\", Setup.TrimTrailingSeparators(@"C:\"));
        Assert.Equal(@"C:\", Setup.TrimTrailingSeparators(@"C:\\\"));
        Assert.Equal(@"C:\Program Files\vmlab", Setup.TrimTrailingSeparators(@"C:\Program Files\vmlab\\"));

        const string quotedPath = @"""C:\Program Files\vmlab"";C:\Windows\System32";
        const string paddedPath = @"""  C:\Program Files\vmlab  "";C:\Windows\System32";
        const string multiSlashPath = @"C:\Program Files\vmlab\\;C:\Windows\System32";
        const string forwardSlashPath = @"C:/Program Files/vmlab//;C:\Windows\System32";
        Assert.True(Setup.PathContainsDir(quotedPath, progDir));
        Assert.True(Setup.PathContainsDir(paddedPath, progDir));
        Assert.True(Setup.PathContainsDir(multiSlashPath, progDir));
        Assert.True(Setup.PathContainsDir(forwardSlashPath, progDir));
        Assert.Equal(@"C:\Windows\System32", Setup.WithoutDir(quotedPath, progDir));
        Assert.Equal(@"C:\Windows\System32", Setup.WithoutDir(paddedPath, progDir));
        Assert.Equal(@"C:\Windows\System32", Setup.WithoutDir(multiSlashPath, progDir));
        Assert.Equal(@"C:\Windows\System32", Setup.WithoutDir(forwardSlashPath, progDir));

        var cwd = Environment.CurrentDirectory;
        Assert.Equal($"{cwd};.;C:\\Windows\\System32", Program.EnsureProgramDirOnPath(@".;C:\Windows\System32", cwd));
        Assert.Equal(progDir, Program.EnsureProgramDirOnPath("", progDir));
        Assert.Equal(@"C:\Windows\System32;""  C:\Program Files\vmlab  """, Program.EnsureProgramDirOnPath(@"C:\Windows\System32;""  C:\Program Files\vmlab  """, progDir));
        Assert.Equal(@"%ProgramFiles%\vmlab;C:\Windows\System32", Program.EnsureProgramDirOnPath(@"%ProgramFiles%\vmlab;C:\Windows\System32", Paths.Program));
        Assert.Equal(@"C:\Windows\System32", Program.RemoveProgramDirFromPath(@"""  C:\Program Files\vmlab\\  "";C:\Windows\System32", progDir));
        Assert.Equal(@"C:\Windows\System32", Program.RemoveProgramDirFromPath(@"%ProgramFiles%\vmlab;C:\Windows\System32", Paths.Program));
        Assert.Equal(@".;C:\Windows\System32", Program.RemoveProgramDirFromPath(@".;C:\Windows\System32", cwd));
        Assert.Equal("", Program.RemoveProgramDirFromPath("", progDir));
        Assert.Equal("", Program.RemoveProgramDirFromPath(null, progDir));

        // Unpackaged standalone shell prepends Paths.Program to PATH when missing, keeping a single PATH key.
        var standaloneCfg = Program.BuildInteractiveShellConfig(
            isPackaged: false,
            pathEnv: @"C:\Windows\System32",
            currentDir: @"C:\Windows\System32",
            userProfile: profile,
            programDir: progDir,
            fileExists: _ => false,
            dirExists: _ => true);
        var standalonePsi = standaloneCfg.StartInfo;
        Assert.True(standaloneCfg.ModifiedEnvironment);
        Assert.False(standalonePsi.UseShellExecute);
        Assert.False(standalonePsi.RedirectStandardInput);
        Assert.False(standalonePsi.RedirectStandardOutput);
        Assert.False(standalonePsi.RedirectStandardError);
        Assert.Equal(["-NoLogo"], standalonePsi.ArgumentList);
        Assert.Equal(profile, standalonePsi.WorkingDirectory);
        Assert.True(standalonePsi.Environment.TryGetValue("PATH", out var standalonePath));
        Assert.Equal($@"{progDir};C:\Windows\System32", standalonePath);
        Assert.Single(standalonePsi.Environment.Keys, k => k.Equals("PATH", StringComparison.OrdinalIgnoreCase));

        // M3 & M4: Packaged shell strips stale programDir ONLY when alias is ready and Machine PATH no longer has it.
        const string uniqueProgDir = @"C:\vmlab-test-packaged-dir";
        var stalePath = $@"{uniqueProgDir};C:\Users\alice\AppData\Local\Microsoft\WindowsApps;C:\Windows\System32";
        var migratedCfg = Program.BuildInteractiveShellConfig(
            isPackaged: true,
            pathEnv: stalePath,
            currentDir: @"C:\Program Files\WindowsApps\nmetulev.vmlab_0.8.0.10000_x64__abc123",
            userProfile: profile,
            programDir: uniqueProgDir,
            fileExists: _ => false,
            dirExists: _ => true,
            userAliasReady: true,
            machinePathHasProgramDir: false);
        Assert.True(migratedCfg.ModifiedEnvironment);
        Assert.Equal(profile, migratedCfg.StartInfo.WorkingDirectory);
        Assert.True(migratedCfg.StartInfo.Environment.TryGetValue("PATH", out var migratedPath));
        Assert.Equal(@"C:\Users\alice\AppData\Local\Microsoft\WindowsApps;C:\Windows\System32", migratedPath);

        // Preserve-PATH guard: alias not ready -> do not strip programDir.
        var aliasDisabledCfg = Program.BuildInteractiveShellConfig(
            isPackaged: true,
            pathEnv: stalePath,
            currentDir: @"C:\Users\alice\source",
            userProfile: profile,
            programDir: uniqueProgDir,
            fileExists: _ => false,
            dirExists: _ => true,
            userAliasReady: false,
            machinePathHasProgramDir: false);
        Assert.False(aliasDisabledCfg.ModifiedEnvironment);
        Assert.Equal(stalePath, aliasDisabledCfg.EffectivePath);

        // Preserve-PATH guard: Machine PATH still has programDir (e.g. shared PC) -> do not strip programDir.
        var machineKeptCfg = Program.BuildInteractiveShellConfig(
            isPackaged: true,
            pathEnv: stalePath,
            currentDir: @"C:\Users\alice\source",
            userProfile: profile,
            programDir: uniqueProgDir,
            fileExists: _ => false,
            dirExists: _ => true,
            userAliasReady: true,
            machinePathHasProgramDir: true);
        Assert.False(machineKeptCfg.ModifiedEnvironment);
        Assert.Equal(stalePath, machineKeptCfg.EffectivePath);

        // Packaged shell leaves PATH unmodified when programDir is not stale.
        var cleanPkgCfg = Program.BuildInteractiveShellConfig(
            isPackaged: true,
            pathEnv: @"C:\Windows\System32",
            currentDir: @"C:\Program Files\WindowsApps\nmetulev.vmlab_0.8.0.10000_x64__abc123",
            userProfile: profile,
            programDir: uniqueProgDir,
            fileExists: _ => false,
            dirExists: _ => true,
            userAliasReady: true,
            machinePathHasProgramDir: false);
        Assert.False(cleanPkgCfg.ModifiedEnvironment);
        if (cleanPkgCfg.StartInfo.Environment.TryGetValue("PATH", out var cleanPkgPath))
            Assert.DoesNotContain(uniqueProgDir, cleanPkgPath ?? "", StringComparison.OrdinalIgnoreCase);

        // M3: InteractivePackagedPathNote returns null when unpackaged or vmlab.exe is found on PATH.
        Assert.Null(Program.InteractivePackagedPathNote(isPackaged: false, @"C:\Windows\System32", _ => false));
        Assert.Null(Program.InteractivePackagedPathNote(
            isPackaged: true,
            @"C:\Users\alice\AppData\Local\Microsoft\WindowsApps",
            p => string.Equals(p, @"C:\Users\alice\AppData\Local\Microsoft\WindowsApps\vmlab.exe", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("Note: 'vmlab' is not on PATH", Program.InteractivePackagedPathNote(isPackaged: true, @"C:\Windows\System32", _ => false));
    }

    [Fact]
    public void HelpDetectionHandlesEmptyArgsAndFileValueSkipping()
    {
        Assert.True(Program.ShouldShowHelp([]));

        var fileHelp = Cli.ParseExecArgs(["exec", "--file", "s.ps1", "--help"]);
        Assert.True(fileHelp.Help);
        Assert.Null(fileHelp.ScriptFile);

        var fileNamedHelp = Cli.ParseExecArgs(["exec", "--file", "--help", "vm1"]);
        Assert.False(fileNamedHelp.Help);
        Assert.Equal("--help", fileNamedHelp.ScriptFile);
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
            "exec" => Cli.ParseExecArgs(argv).Help,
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
            case "net": Cli.ParseNetArgs(a); break;
            case "images": Cli.ParseImagesArgs(a); break;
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
        Assert.Contains("  vmlab setup", installedX64);
        Assert.Contains("  vmlab image add --eval", installedX64);
        Assert.Contains("Work in a VM:", installedX64);
        Assert.Contains("Manage VMs:", installedX64);
        Assert.Contains("Images & setup:", installedX64);
        Assert.Contains("Run 'vmlab <command> --help' for options and examples.", installedX64);

        // Uninstalled downloaded x64 binary uses its own exe name in the setup step.
        var portableX64 = Help.Root(@"C:\Users\alice\Downloads\vmlab-x64.exe", Architecture.X64);
        Assert.Contains(@"  .\vmlab-x64.exe setup", portableX64);
        Assert.Contains("  vmlab image add --eval", portableX64);
        Assert.Contains("  vmlab new myvm", portableX64);

        // Arm64 (by binary name or OS architecture) leads with 'image add --source' instead of x64-only '--eval'.
        var portableArm = Help.Root(@"C:\Users\alice\Downloads\vmlab-arm64.exe", Architecture.X64);
        Assert.Contains(@"  .\vmlab-arm64.exe setup", portableArm);
        Assert.Contains("  vmlab image add --source <iso>", portableArm);
        Assert.DoesNotContain("image add --eval", portableArm);

        var installedArm = Help.Root(@"C:\Program Files\vmlab\vmlab.exe", Architecture.Arm64);
        Assert.Contains("  vmlab setup", installedArm);
        Assert.Contains("  vmlab image add --source <iso>", installedArm);
        Assert.DoesNotContain("image add --eval", installedArm);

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
        Assert.Equal(21, Help.Commands.Count);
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
        Assert.Equal(Help.ForCommand("image"), Help.ForArgs(["image", "add", "--help"]));
        Assert.Equal(Help.ForCommand("cp"), Help.ForArgs(["cp", "--json", "--help"]));

        // Setup per-command help adapts to uninstalled binary name and focuses on host install/standby/user.
        var setupPortableX64 = Help.ForArgs(["setup", "--help"], @"C:\Downloads\vmlab-x64.exe", Architecture.X64);
        Assert.Contains(@".\vmlab-x64.exe setup", setupPortableX64);
        Assert.Contains("vmlab image add", setupPortableX64);
        Assert.DoesNotContain("--provision", setupPortableX64);

        // Image per-command help documents image add, --provision, --force, --json, and adapts to Arm64.
        var imagesHelp = Help.ForArgs(["images", "--help"], @"C:\Program Files\vmlab\vmlab.exe", Architecture.X64);
        Assert.Contains("vmlab images [--json]", imagesHelp);
        Assert.Contains("--json", imagesHelp);

        var imageX64 = Help.ForArgs(["image", "--help"], @"C:\Program Files\vmlab\vmlab.exe", Architecture.X64);
        Assert.Contains("vmlab image add --eval", imageX64);
        Assert.Contains("--provision <file>", imageX64);
        Assert.Contains("vmlab image list [--json]", imageX64);
        Assert.Contains("writes progress to stderr", imageX64);

        var imageArm = Help.ForArgs(["image", "--help"], @"C:\Downloads\vmlab-arm64.exe", Architecture.Arm64);
        Assert.Contains(@"vmlab image add --source .\win11-arm64.iso", imageArm);
        Assert.Contains("--provision <file>", imageArm);
        Assert.Contains("vmlab image list [--json]", imageArm);
        Assert.Contains("writes progress to stderr", imageArm);
        Assert.DoesNotContain("vmlab image add --eval", imageArm);
        foreach (var line in imageArm.Split('\n'))
            Assert.True(line.TrimEnd('\r').Length <= 85, $"Arm64 image help line exceeds 85 columns ({line.TrimEnd('\r').Length}): {line}");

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
    [InlineData("network", "net")]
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
                new JsonObject { ["name"] = "with-tools", ["evalExpires"] = "2026-12-22" },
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
        Assert.Equal("Images:   3 installed (default: default; see 'vmlab images')", lines[3]);
        Assert.Equal("", lines[4]);
        Assert.Contains("Note: Image 'default' uses Windows 11 Enterprise evaluation: 85 days left (until 2027-03-05). Build a new image under another name and reapply any customizations; replacing an image deletes its VMs.", output);
        Assert.Contains("Note: Image 'with-tools' uses Windows 11 Enterprise evaluation: 12 days left (until 2026-12-22). Build a new image under another name and reapply any customizations; replacing an image deletes its VMs.", output);
        Assert.Contains("Note: Image 'old-eval' uses Windows 11 Enterprise evaluation: expired on 2026-12-01 (VMs shut down every hour). Build a new image under another name and reapply any customizations; replacing an image deletes its VMs.", output);
        Assert.DoesNotContain("--force", output);
        Assert.DoesNotContain("Renew:", output);
        Assert.DoesNotContain("versions differ", output);

        // Clean status with no eval/mismatch has exactly 4 lines.
        var cleanPing = new JsonObject
        {
            ["version"] = "0.4.0",
            ["defaultImage"] = "default",
            ["images"] = new JsonArray(new JsonObject { ["name"] = "default" }),
        };
        var cleanList = new JsonObject { ["standby"] = "off", ["vms"] = new JsonArray() };
        var matched = Cli.FormatStatus(cleanPing, cleanList, cliVersion: "0.4.0", today: new DateTime(2026, 12, 10));
        Assert.Equal(4, matched.Split(Environment.NewLine).Length);

        // M8: 0 images shows waiting-for-first-image standby and adapts Images hint for x64 vs Arm64.
        var zeroImagesPing = new JsonObject { ["version"] = "0.5.0", ["standbyEnabled"] = true, ["images"] = new JsonArray() };
        var fallbackOn = Cli.FormatStatus(zeroImagesPing, new JsonObject { ["vms"] = new JsonArray() }, cliVersion: "0.5.0", osArch: Architecture.X64);
        Assert.Contains("Standby:  on (waiting for first image)", fallbackOn);
        Assert.Contains("Images:   0 installed (run 'vmlab image add --eval' or 'vmlab image add --source <file>')", fallbackOn);

        var fallbackArm = Cli.FormatStatus(zeroImagesPing, new JsonObject { ["vms"] = new JsonArray() }, cliVersion: "0.5.0", osArch: Architecture.Arm64);
        Assert.Contains("Standby:  on (waiting for first image)", fallbackArm);
        Assert.Contains("Images:   0 installed (run 'vmlab image add --source <windows-arm64.iso>' as admin)", fallbackArm);
        Assert.DoesNotContain("--eval", fallbackArm);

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
        Assert.Contains("1 day left (until 2026-12-11)", preparing);
        Assert.DoesNotContain("--force", preparing);

        var pausedAndDayZero = Cli.FormatStatus(
            new JsonObject { ["version"] = "0.5.0", ["defaultImage"] = "default", ["images"] = new JsonArray(new JsonObject { ["name"] = "default", ["evalExpires"] = "2026-12-10" }) },
            new JsonObject { ["standby"] = "paused-low-ram", ["vms"] = new JsonArray() },
            cliVersion: "0.5.0",
            today: new DateTime(2026, 12, 10));
        Assert.Contains("Standby:  paused (<=16 GB RAM; resumes when no VMs are running)", pausedAndDayZero);
        Assert.Contains("expired on 2026-12-10 (VMs shut down every hour)", pausedAndDayZero);
        Assert.DoesNotContain("--force", pausedAndDayZero);
    }

    [Theory]
    [InlineData("0.6.0", "0.7.0", @"C:\Downloads\vmlab-x64.exe")]
    [InlineData("0.7.0", "0.6.0", @"C:\Program Files\vmlab\vmlab.exe")]
    [InlineData("0.7.0-rc1", "0.7.0", @"C:\Downloads\vmlab-x64.exe")]
    [InlineData("0.7.0", "0.7.0-rc1", @"C:\Downloads\vmlab-x64.exe")]
    public void StatusVersionMismatchPrintsNeutralNoteWithoutInvokingBinarySetupCommand(string cliVersion, string serviceVersion, string processPath)
    {
        var ping = new JsonObject
        {
            ["version"] = serviceVersion,
            ["defaultImage"] = "default",
            ["images"] = new JsonArray(new JsonObject { ["name"] = "default" }),
        };
        var list = new JsonObject { ["standby"] = "off", ["vms"] = new JsonArray() };

        var output = Cli.FormatStatus(ping, list, cliVersion: cliVersion, today: new DateTime(2026, 12, 10), processPath: processPath);
        Assert.Contains($"Note: CLI and service versions differ (this CLI is {cliVersion}, service is {serviceVersion}). Run 'setup' from the newer package.", output);
        Assert.DoesNotContain("Update with:", output);
        Assert.DoesNotContain(@"vmlab-x64.exe setup", output);
        Assert.DoesNotContain("vmlab setup", output);
    }

    [Fact]
    public void FormatDoctorCoversHealthyAccessDeniedMissingServiceVersionMismatchShadowedPathAndLogs()
    {
        static Cli.DoctorReport BaseReport() => new(
            CliVersion: "0.8.0",
            ProcessPath: @"C:\Program Files\vmlab\vmlab.exe",
            IsPackaged: false,
            PathResolvedExe: @"C:\Program Files\vmlab\vmlab.exe",
            PathResolvedTarget: null,
            UserName: @"MYPC\alice",
            UserSid: "S-1-5-21-1-2-3-1001",
            IsAdmin: false,
            IsHyperVAdmin: true,
            VmmsState: Client.ServiceState.Running,
            ServiceState: Client.ServiceState.Running,
            ServicePid: 4242,
            InstalledExePath: @"C:\Program Files\vmlab\vmlab.exe",
            InstalledExeExists: true,
            Pipe: new Cli.PipeProbeResult(Cli.PipeProbeStatus.Ok, "0.8.0", "default", 1, true),
            LogPath: @"C:\ProgramData\vmlab\logs\service.log",
            LogStatus: Cli.LogReadStatus.Ok,
            RecentLogLines: ["2026-12-18 service started", "2026-12-18 ready"]);

        // 1. Healthy MSIX install with matching WindowsApps AppExecLink target: no PATH warning, no Next step.
        var healthyMsix = BaseReport() with
        {
            ProcessPath = @"C:\Program Files\WindowsApps\nmetulev.vmlab_0.8.0.0_x64__abc\vmlab.exe",
            IsPackaged = true,
            PathResolvedExe = @"C:\Users\alice\AppData\Local\Microsoft\WindowsApps\vmlab.exe",
            PathResolvedTarget = @"C:\Program Files\WindowsApps\nmetulev.vmlab_0.8.0.0_x64__abc\vmlab.exe",
        };
        var healthyOut = Cli.FormatDoctor(healthyMsix);
        Assert.Contains("CLI:      v0.8.0 (C:\\Program Files\\WindowsApps\\nmetulev.vmlab_0.8.0.0_x64__abc\\vmlab.exe, MSIX)", healthyOut);
        Assert.DoesNotContain("Warning: 'vmlab' on PATH", healthyOut);
        Assert.Contains(@"Account:  MYPC\alice (S-1-5-21-1-2-3-1001), standard user, Hyper-V Administrators: yes", healthyOut);
        Assert.Contains("Hyper-V:  running", healthyOut);
        Assert.Contains(@"Service:  running (PID 4242), binary: C:\Program Files\vmlab\vmlab.exe (present)", healthyOut);
        Assert.Contains("Pipe:     ok (v0.8.0, default image: default, standby: on)", healthyOut);
        Assert.Contains(@"Recent log: C:\ProgramData\vmlab\logs\service.log (last 2 lines)", healthyOut);
        Assert.Contains("  2026-12-18 service started", healthyOut);
        Assert.DoesNotContain("Next step:", healthyOut);

        // 2. Access-denied pipe with spaced username and unreadable log.
        var accessDenied = BaseReport() with
        {
            UserName = @"MYPC\Ada L",
            IsHyperVAdmin = false,
            Pipe = new Cli.PipeProbeResult(Cli.PipeProbeStatus.AccessDenied),
            LogStatus = Cli.LogReadStatus.NotReadable,
            RecentLogLines = [],
        };
        var deniedOut = Cli.FormatDoctor(accessDenied);
        Assert.Contains("Hyper-V Administrators: no (needed for 'vmlab open')", deniedOut);
        Assert.Contains("Pipe:     access denied", deniedOut);
        Assert.Contains("Recent log: (not readable)", deniedOut);
        Assert.Contains("Next step: Run 'vmlab setup' to grant non-admin access for \"MYPC\\Ada L\"", deniedOut);
        Assert.Contains("vmlab setup --user \"MYPC\\Ada L\"", deniedOut);

        // 3. Missing service and missing log file.
        var missingSvc = BaseReport() with
        {
            ProcessPath = @"C:\Users\alice\Downloads\vmlab-x64.exe",
            PathResolvedExe = null,
            ServiceState = Client.ServiceState.NotInstalled,
            ServicePid = 0,
            InstalledExeExists = false,
            Pipe = new Cli.PipeProbeResult(Cli.PipeProbeStatus.NotReachable),
            LogStatus = Cli.LogReadStatus.NotFound,
            RecentLogLines = [],
        };
        var missingOut = Cli.FormatDoctor(missingSvc);
        Assert.Contains(@"Service:  not installed, binary: C:\Program Files\vmlab\vmlab.exe (missing)", missingOut);
        Assert.Contains("Pipe:     not reachable", missingOut);
        Assert.Contains("Recent log: (no log file yet)", missingOut);
        Assert.Contains(@"Next step: Install the vmlab service once (asks for admin permission): .\vmlab-x64.exe setup", missingOut);

        // 4. Version mismatch (CLI newer vs CLI older).
        var newerCli = BaseReport() with
        {
            CliVersion = "0.8.0",
            Pipe = new Cli.PipeProbeResult(Cli.PipeProbeStatus.VersionMismatch, "0.7.0", "default", 1, false),
        };
        var newerCliOut = Cli.FormatDoctor(newerCli);
        Assert.Contains("Pipe:     version mismatch (service v0.7.0, CLI v0.8.0)", newerCliOut);
        Assert.Contains("Next step: Update the vmlab service to match this CLI (asks for admin permission): vmlab setup", newerCliOut);

        var olderCli = BaseReport() with
        {
            CliVersion = "0.7.0",
            Pipe = new Cli.PipeProbeResult(Cli.PipeProbeStatus.VersionMismatch, "0.8.0", "default", 1, false),
        };
        var olderCliOut = Cli.FormatDoctor(olderCli);
        Assert.Contains("Pipe:     version mismatch (service v0.8.0, CLI v0.7.0)", olderCliOut);
        Assert.Contains("Next step: Open a new terminal or run the newer vmlab installation", olderCliOut);

        // 5. Shadowed PATH (running MSIX binary while old Program Files binary is first on PATH).
        var shadowedMsixOk = BaseReport() with
        {
            ProcessPath = @"C:\Program Files\WindowsApps\nmetulev.vmlab_0.8.0.0_x64__abc\vmlab.exe",
            IsPackaged = true,
            PathResolvedExe = @"C:\Program Files\vmlab\vmlab.exe",
            PathResolvedTarget = null,
        };
        var shadowedMsixOut = Cli.FormatDoctor(shadowedMsixOk);
        Assert.Contains(@"Warning: 'vmlab' on PATH points to C:\Program Files\vmlab\vmlab.exe", shadowedMsixOut);
        Assert.Contains(@"remove 'C:\Program Files\vmlab' from PATH so the WindowsApps alias takes precedence", shadowedMsixOut);
        Assert.DoesNotContain(@"WindowsApps\nmetulev.vmlab_0.8.0.0_x64__abc", shadowedMsixOut.Split("Next step:")[1]);

        var shadowedStandaloneOk = BaseReport() with
        {
            ProcessPath = @"C:\Downloads\vmlab-x64.exe",
            IsPackaged = false,
            PathResolvedExe = @"C:\Program Files\vmlab\vmlab.exe",
            PathResolvedTarget = null,
        };
        var shadowedStandaloneOut = Cli.FormatDoctor(shadowedStandaloneOk);
        Assert.Contains(@"Run '& ""C:\Downloads\vmlab-x64.exe"" setup' to update the installed binary or open a new terminal.", shadowedStandaloneOut);

        // 6. VersionMismatch + shadowed PATH uses explicit setup command (never bare 'vmlab setup').
        var mismatchShadowedMsix = shadowedMsixOk with
        {
            CliVersion = "0.8.0",
            Pipe = new Cli.PipeProbeResult(Cli.PipeProbeStatus.VersionMismatch, "0.7.0", "default", 1, false),
        };
        var mismatchMsixOut = Cli.FormatDoctor(mismatchShadowedMsix);
        Assert.Contains(@"Next step: Update the vmlab service to match this CLI (asks for admin permission): & ""$env:LOCALAPPDATA\Microsoft\WindowsApps\vmlab.exe"" setup", mismatchMsixOut);
        Assert.DoesNotContain(": vmlab setup", mismatchMsixOut);

        var mismatchShadowedStandalone = shadowedStandaloneOk with
        {
            CliVersion = "0.8.0",
            Pipe = new Cli.PipeProbeResult(Cli.PipeProbeStatus.VersionMismatch, "0.7.0", "default", 1, false),
        };
        var mismatchStandaloneOut = Cli.FormatDoctor(mismatchShadowedStandalone);
        Assert.Contains(@"Next step: Update the vmlab service to match this CLI (asks for admin permission): & ""C:\Downloads\vmlab-x64.exe"" setup", mismatchStandaloneOut);
        Assert.DoesNotContain(": vmlab setup", mismatchStandaloneOut);

        // 7. Healthy install with vmlab missing from PATH prints a helpful Note under CLI.
        var noPathHealthy = BaseReport() with { PathResolvedExe = null };
        var noPathOut = Cli.FormatDoctor(noPathHealthy);
        Assert.Contains("Note: 'vmlab' was not found on PATH in this terminal.", noPathOut);
        Assert.DoesNotContain("Warning: 'vmlab' on PATH", noPathOut);

        // 8. Additional Next step & log branches: unsafe/null username, VmmsState, ServiceState, 0 images x64/Arm64, Pipe error, empty log.
        var unsafeDenied = BaseReport() with
        {
            UserName = @"CONTOSO\a&calc",
            Pipe = new Cli.PipeProbeResult(Cli.PipeProbeStatus.AccessDenied),
            LogStatus = Cli.LogReadStatus.Ok,
            RecentLogLines = [],
        };
        var unsafeDeniedOut = Cli.FormatDoctor(unsafeDenied);
        Assert.Contains("Recent log: (empty)", unsafeDeniedOut);
        Assert.Contains(@"vmlab setup --user <DOMAIN\name>", unsafeDeniedOut);
        Assert.DoesNotContain("a&calc", unsafeDeniedOut.Split("Next step:")[1]);

        Assert.Contains("Hyper-V is not installed", Cli.FormatDoctor(BaseReport() with { VmmsState = Client.ServiceState.NotInstalled }));
        Assert.Contains("net start vmms", Cli.FormatDoctor(BaseReport() with { VmmsState = Client.ServiceState.Stopped }));
        Assert.Contains("Hyper-V (vmms) to finish changing state", Cli.FormatDoctor(BaseReport() with { VmmsState = Client.ServiceState.StartPending }));

        // VmmsState.Unknown falls through to Service / Pipe checks rather than claiming Hyper-V is down.
        var vmmsUnknown = Cli.FormatDoctor(BaseReport() with
        {
            VmmsState = Client.ServiceState.Unknown,
            ServiceState = Client.ServiceState.Stopped,
        });
        Assert.Contains("Start the vmlab service as administrator ('net start vmlab')", vmmsUnknown);
        Assert.DoesNotContain("net start vmms", vmmsUnknown);

        Assert.Contains("vmlab service to finish changing state", Cli.FormatDoctor(BaseReport() with { ServiceState = Client.ServiceState.StartPending }));

        var pipeErrOut = Cli.FormatDoctor(BaseReport() with
        {
            Pipe = new Cli.PipeProbeResult(Cli.PipeProbeStatus.Error, Detail: "unexpected pipe failure"),
        });
        Assert.Contains("Pipe:     error (unexpected pipe failure)", pipeErrOut);
        Assert.Contains("Restart the vmlab service as administrator", pipeErrOut);

        var zeroImages = BaseReport() with
        {
            Pipe = new Cli.PipeProbeResult(Cli.PipeProbeStatus.Ok, "0.8.0", "default", 0, true),
        };
        Assert.Contains("default image: none", Cli.FormatDoctor(zeroImages, Architecture.X64));
        Assert.Contains("Next step: Create your first base image: vmlab image add --eval", Cli.FormatDoctor(zeroImages, Architecture.X64));
        Assert.Contains("vmlab image add --source <windows-arm64.iso>", Cli.FormatDoctor(zeroImages, Architecture.Arm64));
    }

    [Fact]
    public void ParsePingProbeHandlesValidMismatchMissingVersionMalformedFieldsAndErrors()
    {
        var ok = Cli.ParsePingProbe(
            Client.PipePingKind.Ok,
            new JsonObject
            {
                ["version"] = "0.8.0",
                ["defaultImage"] = "default",
                ["standbyEnabled"] = true,
                ["images"] = new JsonArray(new JsonObject { ["name"] = "default" }),
            },
            null,
            "0.8.0");
        Assert.Equal(Cli.PipeProbeStatus.Ok, ok.Status);
        Assert.Equal("0.8.0", ok.ServiceVersion);
        Assert.Equal("default", ok.DefaultImage);
        Assert.Equal(1, ok.ImageCount);
        Assert.True(ok.StandbyEnabled);

        var mismatch = Cli.ParsePingProbe(
            Client.PipePingKind.Ok,
            new JsonObject { ["version"] = "0.7.0", ["images"] = new JsonArray() },
            null,
            "0.8.0");
        Assert.Equal(Cli.PipeProbeStatus.VersionMismatch, mismatch.Status);
        Assert.Equal("0.7.0", mismatch.ServiceVersion);

        // Missing or blank version defaults to "unknown" and triggers VersionMismatch.
        foreach (var missingVer in new[] { new JsonObject(), new JsonObject { ["version"] = "   " } })
        {
            var r = Cli.ParsePingProbe(Client.PipePingKind.Ok, missingVer, null, "0.8.0");
            Assert.Equal(Cli.PipeProbeStatus.VersionMismatch, r.Status);
            Assert.Equal("unknown", r.ServiceVersion);
        }

        // Malformed JSON field types never throw and return PipeProbeStatus.Error.
        foreach (var bad in new JsonObject?[]
        {
            null,
            new JsonObject { ["version"] = 123 },
            new JsonObject { ["version"] = "0.8.0", ["defaultImage"] = new JsonArray() },
            new JsonObject { ["version"] = "0.8.0", ["images"] = new JsonObject() },
            new JsonObject { ["version"] = "0.8.0", ["standbyEnabled"] = "yes" },
        })
        {
            var r = Cli.ParsePingProbe(Client.PipePingKind.Ok, bad, null, "0.8.0");
            Assert.Equal(Cli.PipeProbeStatus.Error, r.Status);
            Assert.False(string.IsNullOrWhiteSpace(r.Detail));
        }

        Assert.Equal(Cli.PipeProbeStatus.AccessDenied, Cli.ParsePingProbe(Client.PipePingKind.AccessDenied, null, null, "0.8.0").Status);
        Assert.Equal(Cli.PipeProbeStatus.NotReachable, Cli.ParsePingProbe(Client.PipePingKind.NotReachable, null, "timeout", "0.8.0").Status);
        var err = Cli.ParsePingProbe(Client.PipePingKind.Error, null, "bad pipe", "0.8.0");
        Assert.Equal(Cli.PipeProbeStatus.Error, err.Status);
        Assert.Equal("bad pipe", err.Detail);
    }

    [Fact]
    public async Task DoctorHelpPathLookupLogTailAndDashDashDoctorDispatchWork()
    {
        // Help.ForCommand("doctor") and --doctor help forms.
        var docHelp = Help.ForCommand("doctor");
        Assert.NotNull(docHelp);
        Assert.Contains("vmlab doctor", docHelp);
        Assert.Equal(docHelp, Help.ForArgs(["doctor", "--help"]));
        Assert.Equal(docHelp, Help.ForArgs(["--doctor", "--help"]));
        Assert.Equal(docHelp, Help.ForArgs(["help", "--doctor"]));

        // FindExecutableOnPath picks the first existing binary.
        var found = Cli.FindExecutableOnPath(
            @"C:\first; ""C:\second"" ;C:\third",
            "vmlab.exe",
            p => p.Equals(@"C:\second\vmlab.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(@"C:\second\vmlab.exe", found);
        Assert.Null(Cli.FindExecutableOnPath(@"C:\missing", "vmlab.exe", _ => false));

        // ReadRecentLogLines: missing file, blank-only file, sanitization, concurrent writer, >64 KB UTF-8 tail seek, and junction rejection.
        var tmp = Directory.CreateTempSubdirectory("vmlab-doc-log-").FullName;
        try
        {
            var dataDir = Path.Combine(tmp, "data");
            var logsDir = Path.Combine(dataDir, "logs");
            Directory.CreateDirectory(logsDir);

            var missing = Path.Combine(logsDir, "missing.log");
            Assert.Equal((Cli.LogReadStatus.NotFound, Array.Empty<string>()), Cli.ReadRecentLogLines(missing, requireTrustedOwner: false));

            var blankFile = Path.Combine(logsDir, "blank.log");
            File.WriteAllText(blankFile, "\r\n   \r\n\t\r\n");
            Assert.Equal((Cli.LogReadStatus.Ok, Array.Empty<string>()), Cli.ReadRecentLogLines(blankFile, requireTrustedOwner: false));

            var logFile = Path.Combine(logsDir, "service.log");
            var sampleLines = Enumerable.Range(1, 15).Select(i => $"line-{i}\x1b[31m-clean").ToArray();
            File.WriteAllLines(logFile, sampleLines);
            // Concurrent writer holding FileShare.ReadWrite must not block ReadRecentLogLines.
            using (var writerLock = new FileStream(logFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                var (status, lines) = Cli.ReadRecentLogLines(logFile, maxLines: 10, requireTrustedOwner: false);
                Assert.Equal(Cli.LogReadStatus.Ok, status);
                Assert.Equal(10, lines.Length);
                Assert.Equal("line-6-clean", lines[0]);
                Assert.Equal("line-15-clean", lines[^1]);
            }

            // >64 KB file with multi-byte UTF-8 characters cleanly skips partial first line after tail seek.
            var largeLog = Path.Combine(logsDir, "large.log");
            var utf8Pad = new string('\u00E9', 200); // 2-byte UTF-8 chars
            var largeLines = Enumerable.Range(1, 300).Select(i => $"entry-{i:D4}-{utf8Pad}").ToArray();
            File.WriteAllLines(largeLog, largeLines, new System.Text.UTF8Encoding(false));
            Assert.True(new FileInfo(largeLog).Length > 65536);
            var (largeStatus, tailLines) = Cli.ReadRecentLogLines(largeLog, maxLines: 10, requireTrustedOwner: false);
            Assert.Equal(Cli.LogReadStatus.Ok, largeStatus);
            Assert.Equal(10, tailLines.Length);
            Assert.Equal($"entry-0291-{utf8Pad}", tailLines[0]);
            Assert.Equal($"entry-0300-{utf8Pad}", tailLines[^1]);

            // NTFS junction on logs dir or parent data dir must be rejected as NotReadable without reading target.
            var victimDir = Path.Combine(tmp, "victim");
            Directory.CreateDirectory(victimDir);
            File.WriteAllText(Path.Combine(victimDir, "service.log"), "secret-target-line");

            var junctionLogs = Path.Combine(dataDir, "logs-link");
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionLogs}\" \"{victimDir}\"") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                mk.WaitForExit(10_000);
                Assert.Equal(0, mk.ExitCode);
            }
            var (jStatus, jLines) = Cli.ReadRecentLogLines(Path.Combine(junctionLogs, "service.log"), requireTrustedOwner: false);
            Assert.Equal(Cli.LogReadStatus.NotReadable, jStatus);
            Assert.Empty(jLines);
            Directory.Delete(junctionLogs, false);

            var junctionData = Path.Combine(tmp, "data-link");
            var victimNestedLogs = Path.Combine(victimDir, "logs");
            Directory.CreateDirectory(victimNestedLogs);
            File.WriteAllText(Path.Combine(victimNestedLogs, "service.log"), "secret-nested-line");
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionData}\" \"{victimDir}\"") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                mk.WaitForExit(10_000);
                Assert.Equal(0, mk.ExitCode);
            }
            var (jdStatus, jdLines) = Cli.ReadRecentLogLines(Path.Combine(junctionData, "logs", "service.log"), requireTrustedOwner: false);
            Assert.Equal(Cli.LogReadStatus.NotReadable, jdStatus);
            Assert.Empty(jdLines);
            Directory.Delete(junctionData, false);
        }
        finally { Directory.Delete(tmp, true); }

        // RunDoctor rejects extra args and accepts both "doctor" and "--doctor".
        await Assert.ThrowsAsync<ArgumentException>(() => Cli.RunDoctor(["doctor", "extra"]));
        var fakeReport = new Cli.DoctorReport(
            "0.8.0", @"C:\Program Files\vmlab\vmlab.exe", false, @"C:\Program Files\vmlab\vmlab.exe", null,
            @"MYPC\alice", "S-1-5-21-1-1001", false, false,
            Client.ServiceState.Running, Client.ServiceState.NotInstalled, 0,
            @"C:\Program Files\vmlab\vmlab.exe", false,
            new Cli.PipeProbeResult(Cli.PipeProbeStatus.NotReachable),
            @"C:\ProgramData\vmlab\logs\service.log", Cli.LogReadStatus.NotFound, []);
        using (var sw = new StringWriter())
        {
            Assert.Equal(0, await Cli.RunDoctor(["--doctor"], sw, () => Task.FromResult(fakeReport)));
            Assert.Contains("CLI:      v0.8.0", sw.ToString());
        }

        // End-to-end dispatch via built vmlab.exe for both 'doctor' and '--doctor'.
        var exe = Path.Combine(AppContext.BaseDirectory, "vmlab.exe");
        Assert.True(File.Exists(exe), $"Expected test output executable at {exe}");
        foreach (var flag in new[] { "doctor", "--doctor" })
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(flag);
            using var p = Process.Start(psi)!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            Assert.True(p.WaitForExit(15_000));
            var stdout = await outTask;
            var stderr = await errTask;
            Assert.Equal(0, p.ExitCode);
            Assert.Equal("", stderr);
            Assert.Contains("CLI:", stdout);
            Assert.Contains("Account:", stdout);
            Assert.Contains("Hyper-V:", stdout);
            Assert.Contains("Service:", stdout);
            Assert.Contains("Pipe:", stdout);
            Assert.Contains("Recent log:", stdout);
        }
    }
}
