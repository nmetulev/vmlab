using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public class UpTests : IDisposable
{
    readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"vmlab-up-tests-{Guid.NewGuid():N}");

    public UpTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    string MakeProjectDir(string folderName)
    {
        var dir = Path.Combine(_tempDir, folderName);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ParseArgsAcceptsValidFlagsAndRejectsUnknownOrExtraArgs()
    {
        var bare = Up.ParseArgs(["up"]);
        Assert.Null(bare.File);
        Assert.False(bare.Recreate);
        Assert.False(bare.Json);

        var shortFlag = Up.ParseArgs(["up", "-f", @".\custom.json", "--recreate", "--json"]);
        Assert.Equal(@".\custom.json", shortFlag.File);
        Assert.True(shortFlag.Recreate);
        Assert.True(shortFlag.Json);

        var longFlag = Up.ParseArgs(["up", "--json", "--file", @"C:\repo\vmlab.json"]);
        Assert.Equal(@"C:\repo\vmlab.json", longFlag.File);
        Assert.False(longFlag.Recreate);
        Assert.True(longFlag.Json);

        Assert.Contains("needs a file path", Assert.Throws<ArgumentException>(() => Up.ParseArgs(["up", "--file"])).Message);
        Assert.Contains("needs a file path", Assert.Throws<ArgumentException>(() => Up.ParseArgs(["up", "-f", "--recreate"])).Message);
        Assert.Contains("needs a file path", Assert.Throws<ArgumentException>(() => Up.ParseArgs(["up", "--file", "   "])).Message);
        Assert.Contains("already specified", Assert.Throws<ArgumentException>(() => Up.ParseArgs(["up", "-f", "a.json", "--file", "b.json"])).Message);
        Assert.Contains("--bogus", Assert.Throws<ArgumentException>(() => Up.ParseArgs(["up", "--bogus"])).Message);
        Assert.Contains("extra", Assert.Throws<ArgumentException>(() => Up.ParseArgs(["up", "extra"])).Message);
    }

    [Fact]
    public void ResolveConfigPathDiscoversFilesAndHandlesAmbiguousOrMissingCases()
    {
        var emptyDir = MakeProjectDir("empty-proj");
        var missingEx = Assert.Throws<FileNotFoundException>(() => Up.ResolveConfigPath(null, emptyDir));
        Assert.Contains(".vmlab\\vmlab.json", missingEx.Message);
        Assert.Contains("vmlab.json", missingEx.Message);
        Assert.Contains("\"winget\"", missingEx.Message);

        // Only .vmlab\vmlab.json
        var dotProj = MakeProjectDir("dot-proj");
        Directory.CreateDirectory(Path.Combine(dotProj, ".vmlab"));
        var dotFile = Path.Combine(dotProj, ".vmlab", "vmlab.json");
        File.WriteAllText(dotFile, "{}");
        Assert.Equal(dotFile, Up.ResolveConfigPath(null, dotProj));

        // Only root vmlab.json
        var rootProj = MakeProjectDir("root-proj");
        var rootFile = Path.Combine(rootProj, "vmlab.json");
        File.WriteAllText(rootFile, "{}");
        Assert.Equal(rootFile, Up.ResolveConfigPath(null, rootProj));

        // Both exist -> fail clearly telling user to pass --file
        var bothProj = MakeProjectDir("both-proj");
        Directory.CreateDirectory(Path.Combine(bothProj, ".vmlab"));
        var bothDot = Path.Combine(bothProj, ".vmlab", "vmlab.json");
        var bothRoot = Path.Combine(bothProj, "vmlab.json");
        File.WriteAllText(bothDot, "{}");
        File.WriteAllText(bothRoot, "{}");
        var bothEx = Assert.Throws<ArgumentException>(() => Up.ResolveConfigPath(null, bothProj));
        Assert.Contains("--file", bothEx.Message);

        // Explicit --file resolves even when both exist, and rejects missing files or directories
        Assert.Equal(bothDot, Up.ResolveConfigPath(@".vmlab\vmlab.json", bothProj));
        Assert.Throws<FileNotFoundException>(() => Up.ResolveConfigPath("missing.json", bothProj));
        Assert.Contains("directory", Assert.Throws<ArgumentException>(() => Up.ResolveConfigPath(".vmlab", bothProj)).Message);
    }

    [Fact]
    public void DeriveVmNameUsesProjectRootAndSanitizesCleanly()
    {
        // Parent of .vmlab is the project root
        Assert.Equal("my-web-app", Up.DeriveVmName(@"C:\work\My Web App!\.vmlab\vmlab.json"));
        // Directory containing root vmlab.json is the project root
        Assert.Equal("my_app.v2", Up.DeriveVmName(@"C:\work\...My_App.v2...\vmlab.json"));
        // Long directory names are truncated to <= 40 chars
        var longDerived = Up.DeriveVmName($@"C:\work\{new string('a', 55)}\.vmlab\vmlab.json");
        Assert.Equal(40, longDerived.Length);
        Cli.ValidateVmName(longDerived);

        // Un-derivable names (too short or reserved standby prefix) fail clearly
        Assert.Contains("Set \"name\"", Assert.Throws<ArgumentException>(() => Up.DeriveVmName(@"C:\work\a\vmlab.json")).Message);
        Assert.Contains("Set \"name\"", Assert.Throws<ArgumentException>(() => Up.DeriveVmName(@"C:\work\!!!\vmlab.json")).Message);
        Assert.Contains("Set \"name\"", Assert.Throws<ArgumentException>(() => Up.DeriveVmName(@"C:\work\vmlab-standby-app\.vmlab\vmlab.json")).Message);
    }

    [Fact]
    public void ParseConfigValidatesStrictSchemaTypesBoundsAndConflicts()
    {
        var cfgPath = @"C:\work\demo\.vmlab\vmlab.json";

        // Full valid config with winget
        var full = Up.ParseConfig("""
        {
          "name": "web-dev",
          "image": "default",
          "cpu": 4,
          "memoryGB": 8,
          "staticMemory": true,
          "noSecureBoot": true,
          "winget": [
            "Microsoft.DotNet.SDK.10",
            "OpenJS.NodeJS.LTS",
            "7zip.7zip",
            "Notepad++.Notepad++",
            "microsoft.dotnet.sdk.10"
          ],
          "postCreateCommand": "dotnet --info"
        }
        """, cfgPath);
        Assert.Equal("web-dev", full.Name);
        Assert.Null(full.Image); // "default" omits image so service default is used
        Assert.Equal(4, full.Cpu);
        Assert.Equal(8, full.MemoryGB);
        Assert.True(full.StaticMemory);
        Assert.False(full.Offline);
        Assert.True(full.NoSecureBoot);
        Assert.Equal(["Microsoft.DotNet.SDK.10", "OpenJS.NodeJS.LTS", "7zip.7zip", "Notepad++.Notepad++"], full.Winget);
        Assert.Equal("dotnet --info", full.PostCreateCommand);

        // Custom image name is preserved
        var customImg = Up.ParseConfig("""{"image": "win11-dev"}""", cfgPath);
        Assert.Equal("demo", customImg.Name);
        Assert.Equal("win11-dev", customImg.Image);

        // Unknown keys rejected naming the offending property (catches typos like memory vs memoryGB)
        var typoEx = Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"memory": 8}""", cfgPath));
        Assert.Contains("unknown property 'memory'", typoEx.Message);
        Assert.Contains("memoryGB", typoEx.Message);

        // Malformed JSON and non-object root
        Assert.Contains("invalid JSON", Assert.Throws<ArgumentException>(() => Up.ParseConfig("{bad", cfgPath)).Message);
        Assert.Contains("JSON object", Assert.Throws<ArgumentException>(() => Up.ParseConfig("[]", cfgPath)).Message);

        // Duplicate property rejected
        Assert.Contains("duplicate property 'cpu'", Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"cpu": 2, "cpu": 4}""", cfgPath)).Message);

        // Type & range errors
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"cpu": "4"}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"cpu": 4.5}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"cpu": 0}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"cpu": 17}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"memoryGB": 1}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"memoryGB": 33}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"offline": "true"}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"staticMemory": 1}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"noSecureBoot": "false"}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"name": "x"}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"name": "vmlab-standby-1"}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"image": "bad image!"}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"winget": "Git.Git"}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"winget": [123]}""", cfgPath));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"postCreateCommand": "   "}""", cfgPath));

        // offline + non-empty winget rejected; offline + empty winget allowed
        var offlineWingetEx = Assert.Throws<ArgumentException>(() =>
            Up.ParseConfig("""{"offline": true, "winget": ["Git.Git"]}""", cfgPath));
        Assert.Contains("offline", offlineWingetEx.Message);
        Assert.Contains("winget", offlineWingetEx.Message);

        var offlineEmpty = Up.ParseConfig("""{"offline": true, "winget": []}""", cfgPath);
        Assert.True(offlineEmpty.Offline);
        Assert.Empty(offlineEmpty.Winget);

        // winget + provision mutually exclusive; empty winget + provision allowed
        var bothProvEx = Assert.Throws<ArgumentException>(() =>
            Up.ParseConfig("""{"winget": ["Git.Git"], "provision": "setup.ps1"}""", cfgPath));
        Assert.Contains("winget", bothProvEx.Message);
        Assert.Contains("provision", bothProvEx.Message);

        var provOnly = Up.ParseConfig("""{"winget": [], "provision": "..\\setup.ps1"}""", cfgPath);
        Assert.Equal(@"C:\work\demo\setup.ps1", provOnly.ProvisionPath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Git.Git --override")]
    [InlineData("Git.Git\n- resource: Evil")]
    [InlineData("Git.Git\r\nid: evil")]
    [InlineData("Git.Git: latest")]
    [InlineData("\"Git.Git\"")]
    [InlineData("'Git.Git'")]
    [InlineData("Git.Git # comment")]
    [InlineData("-leading-dash")]
    [InlineData(".leading-dot")]
    [InlineData("Bad..Id")]
    [InlineData("Pkg$Name")]
    public void ValidateWinGetPackageIdRejectsUnsafeOrYamlInjectionIds(string badId)
    {
        var ex = Assert.Throws<ArgumentException>(() => Up.ValidateWinGetPackageId(badId));
        Assert.Contains("invalid WinGet package ID", ex.Message);
    }

    [Fact]
    public void GenerateWinGetDscYamlProducesValidConfigurationThatStagesThroughImageBuilder()
    {
        var yaml = Up.GenerateWinGetDscYaml(["Microsoft.DotNet.SDK.10", "OpenJS.NodeJS.LTS"]);
        Assert.Contains("configurationVersion: 0.2.0", yaml);
        Assert.Contains("resource: Microsoft.WinGet.DSC/WinGetPackage", yaml);
        Assert.Contains("id: pkg-1", yaml);
        Assert.Contains("id: \"Microsoft.DotNet.SDK.10\"", yaml);
        Assert.Contains("id: pkg-2", yaml);
        Assert.Contains("id: \"OpenJS.NodeJS.LTS\"", yaml);
        Assert.Contains("source: winget", yaml);
        Assert.Contains("allowPrerelease: true", yaml);

        var cfg = Up.ParseConfig("""{"name": "dev1", "winget": ["Microsoft.DotNet.SDK.10", "OpenJS.NodeJS.LTS"]}""", @"C:\work\demo\vmlab.json");
        var req = Up.BuildNewRequest(cfg);
        Assert.Equal("new", req["verb"]?.GetValue<string>());
        Assert.Equal("dev1", req["name"]?.GetValue<string>());
        Assert.Equal("winget.dsc.yaml", req["provisionName"]?.GetValue<string>());
        Assert.Equal(".dsc.yaml", req["provisionExt"]?.GetValue<string>());

        var stageDir = MakeProjectDir("stage-check");
        var stagedPath = ImageBuilder.StageProvisionPayload(
            req["provisionName"]!.GetValue<string>(),
            req["provisionExt"]!.GetValue<string>(),
            req["provisionContentBase64"]!.GetValue<string>(),
            stageDir);
        Assert.Equal(Path.Combine(stageDir, "provision.dsc.yaml"), stagedPath);
        Assert.Equal(yaml, File.ReadAllText(stagedPath, Encoding.UTF8));
    }

    [Fact]
    public void LoadConfigRejectsOversizedFile()
    {
        var proj = MakeProjectDir("oversized");
        var file = Path.Combine(proj, "vmlab.json");
        File.WriteAllText(file, new string(' ', 2048));
        Assert.Contains("too large", Assert.Throws<ArgumentException>(() => Up.LoadConfig(file, maxBytes: 1024)).Message);
    }

    [Fact]
    public async Task RunCreatesNewVmWithWinGetAndRunsPostCreateCommand()
    {
        var proj = MakeProjectDir("web-dev-proj");
        Directory.CreateDirectory(Path.Combine(proj, ".vmlab"));
        var cfgFile = Path.Combine(proj, ".vmlab", "vmlab.json");
        File.WriteAllText(cfgFile, """
        {
          "name": "web-dev",
          "image": "default",
          "cpu": 4,
          "memoryGB": 8,
          "winget": ["Microsoft.DotNet.SDK.10", "OpenJS.NodeJS.LTS"],
          "postCreateCommand": "dotnet --info"
        }
        """);

        var calls = new List<(JsonObject Req, int Timeout)>();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        int exit = await Up.Run(["up"], proj, stdout, stderr, call: (req, timeout, progress) =>
        {
            calls.Add((req.DeepClone().AsObject(), timeout));
            var verb = req["verb"]!.GetValue<string>();
            if (verb == "list")
                return Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() });
            if (verb == "new")
            {
                progress?.Invoke("Provisioning web-dev with winget.dsc.yaml");
                return Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["name"] = "web-dev",
                    ["image"] = "default",
                    ["windows"] = "Windows 11 Enterprise, 26100.1742",
                    ["cpu"] = 4,
                    ["memGB"] = 8,
                    ["sec"] = 42,
                    ["provision"] = "winget.dsc.yaml",
                });
            }
            if (verb == "exec")
                return Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["exit"] = "0",
                    ["stdout"] = ".NET SDK 10.0.100\n",
                    ["stderr"] = "",
                });
            throw new InvalidOperationException($"unexpected verb {verb}");
        });

        Assert.Equal(0, exit);
        Assert.Equal(["list", "new", "exec"], calls.Select(c => c.Req["verb"]!.GetValue<string>()));

        var newCall = calls[1];
        Assert.Equal(Client.ProvisionNewTimeoutSec, newCall.Timeout);
        Assert.Equal("web-dev", newCall.Req["name"]?.GetValue<string>());
        Assert.Null(newCall.Req["image"]);
        Assert.Equal(4, newCall.Req["cpu"]?.GetValue<int>());
        Assert.Equal(8, newCall.Req["memGB"]?.GetValue<int>());
        Assert.Equal("winget.dsc.yaml", newCall.Req["provisionName"]?.GetValue<string>());

        var execCall = calls[2];
        Assert.Equal("exec", execCall.Req["verb"]?.GetValue<string>());
        Assert.Equal("web-dev", execCall.Req["name"]?.GetValue<string>());
        Assert.Equal("dotnet --info", execCall.Req["script"]?.GetValue<string>());

        Assert.Contains(".NET SDK 10.0.100", stdout.ToString());
        Assert.Contains("web-dev is ready (42 s)", stdout.ToString());
        Assert.Contains("provisioned with 'winget.dsc.yaml'", stdout.ToString());
        Assert.Contains("Provisioning web-dev with winget.dsc.yaml...", stderr.ToString());
    }

    [Fact]
    public async Task RunIsIdempotentForRunningOffSavedAndRejectsTransitionalState()
    {
        var proj = MakeProjectDir("idempotent-proj");
        File.WriteAllText(Path.Combine(proj, "vmlab.json"), """
        {
          "name": "app-vm",
          "postCreateCommand": "echo should-not-run-on-start"
        }
        """);

        // Already Running -> no start, no new, no exec
        {
            var verbs = new List<string>();
            var stdout = new StringWriter();
            int exit = await Up.Run(["up"], proj, stdout, new StringWriter(), call: (req, _, _) =>
            {
                verbs.Add(req["verb"]!.GetValue<string>());
                return Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["vms"] = new JsonArray(new JsonObject { ["name"] = "App-VM", ["state"] = "Running", ["image"] = "default", ["cpu"] = 4, ["memGB"] = 4 }),
                });
            });
            Assert.Equal(0, exit);
            Assert.Equal(["list"], verbs);
            Assert.Contains("App-VM is already running", stdout.ToString());
            Assert.Contains("--recreate", stdout.ToString());
        }

        // Off and Saved -> calls start only, never runs postCreateCommand
        foreach (var state in new[] { "Off", "Saved" })
        {
            var verbs = new List<string>();
            var stdout = new StringWriter();
            int exit = await Up.Run(["up"], proj, stdout, new StringWriter(), call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                verbs.Add(v);
                if (v == "list")
                    return Task.FromResult(new JsonObject
                    {
                        ["ok"] = true,
                        ["vms"] = new JsonArray(new JsonObject { ["name"] = "app-vm", ["state"] = state, ["image"] = "default", ["cpu"] = 4, ["memGB"] = 4 }),
                    });
                if (v == "start")
                {
                    Assert.Equal("app-vm", req["name"]?.GetValue<string>());
                    return Task.FromResult(new JsonObject { ["ok"] = true });
                }
                throw new InvalidOperationException($"unexpected verb {v}");
            });
            Assert.Equal(0, exit);
            Assert.Equal(["list", "start"], verbs);
            Assert.Contains("app-vm is ready (started existing VM)", stdout.ToString());
        }

        // Transitional state -> fails clearly
        var transEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Up.Run(["up"], proj, new StringWriter(), new StringWriter(), call: (_, _, _) =>
                Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["vms"] = new JsonArray(new JsonObject { ["name"] = "app-vm", ["state"] = "Creating", ["image"] = "default" }),
                })));
        Assert.Contains("Creating", transEx.Message);
        Assert.Contains("--recreate", transEx.Message);
    }

    [Fact]
    public async Task RunRecreateRemovesExistingVmAndValidatesProvisionBeforeRm()
    {
        var proj = MakeProjectDir("recreate-proj");
        Directory.CreateDirectory(Path.Combine(proj, ".vmlab"));
        var scriptPath = Path.Combine(proj, "setup.ps1");
        File.WriteAllText(scriptPath, "Write-Host 'setup'");
        File.WriteAllText(Path.Combine(proj, ".vmlab", "vmlab.json"), """
        {
          "name": "dev-vm",
          "provision": "..\\setup.ps1",
          "postCreateCommand": "Write-Host 'done'"
        }
        """);

        // Missing provision file fails BEFORE calling rm so existing VM is preserved
        File.Delete(scriptPath);
        var failedVerbs = new List<string>();
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            Up.Run(["up", "--recreate"], proj, new StringWriter(), new StringWriter(), call: (req, _, _) =>
            {
                failedVerbs.Add(req["verb"]!.GetValue<string>());
                return Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["vms"] = new JsonArray(new JsonObject { ["name"] = "dev-vm", ["state"] = "Running", ["image"] = "default" }),
                });
            }));
        Assert.Equal(["list"], failedVerbs);

        // With provision file present, --recreate runs list -> rm -> new -> exec and reports action "recreated"
        File.WriteAllText(scriptPath, "Write-Host 'setup'");
        var verbs = new List<string>();
        string? readProvisionPath = null;
        var stdout = new StringWriter();
        int exit = await Up.Run(
            ["up", "--recreate", "--json"],
            proj,
            stdout,
            new StringWriter(),
            call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                verbs.Add(v);
                return Task.FromResult(v switch
                {
                    "list" => new JsonObject
                    {
                        ["ok"] = true,
                        ["vms"] = new JsonArray(new JsonObject { ["name"] = "dev-vm", ["state"] = "Running", ["image"] = "default" }),
                    },
                    "rm" => new JsonObject { ["ok"] = true },
                    "new" => new JsonObject
                    {
                        ["ok"] = true,
                        ["name"] = "dev-vm",
                        ["image"] = "default",
                        ["windows"] = "Windows 11 Enterprise, 26100.1742",
                        ["cpu"] = 4,
                        ["memGB"] = 4,
                        ["sec"] = 30,
                        ["provision"] = "setup.ps1",
                    },
                    "exec" => new JsonObject { ["ok"] = true, ["exit"] = "0", ["stdout"] = "done\n", ["stderr"] = "" },
                    _ => throw new InvalidOperationException($"unexpected verb {v}"),
                });
            },
            readProvision: p =>
            {
                readProvisionPath = p;
                return new ImageBuilder.ProvisionPayload("setup.ps1", ".ps1", Convert.ToBase64String(Encoding.UTF8.GetBytes("Write-Host 'setup'")));
            });

        Assert.Equal(0, exit);
        Assert.Equal(["list", "rm", "new", "exec"], verbs);
        Assert.Equal(scriptPath, readProvisionPath);

        var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
        Assert.Equal("dev-vm", json["name"]?.GetValue<string>());
        Assert.Equal("recreated", json["action"]?.GetValue<string>());
        Assert.Equal("default", json["image"]?.GetValue<string>());
        Assert.Equal("setup.ps1", json["provision"]?.GetValue<string>());
        Assert.Equal(0, json["postCreateExit"]?.GetValue<int>());
        Assert.Equal("done\n", json["postCreateOutput"]?.GetValue<string>());
    }

    [Fact]
    public async Task RunSurfacesPostCreateCommandFailureInPlainAndJsonModes()
    {
        var proj = MakeProjectDir("fail-post-proj");
        File.WriteAllText(Path.Combine(proj, "vmlab.json"), """
        {
          "name": "ci-vm",
          "postCreateCommand": "exit 7"
        }
        """);

        Task<JsonObject> MockCall(JsonObject req, int _, Action<string>? progress)
        {
            var v = req["verb"]!.GetValue<string>();
            if (v == "list")
                return Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() });
            if (v == "new")
            {
                progress?.Invoke("Creating ci-vm");
                return Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["name"] = "ci-vm",
                    ["image"] = "default",
                    ["windows"] = "Windows 11",
                    ["cpu"] = 4,
                    ["memGB"] = 4,
                    ["sec"] = 20,
                });
            }
            if (v == "exec")
                return Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["exit"] = "7",
                    ["stdout"] = "step 1\n",
                    ["stderr"] = "boom\n",
                });
            throw new InvalidOperationException($"unexpected verb {v}");
        }

        // Plain mode: surfaces output, prints VM-created hint, exits with guest exit code 7
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await Up.Run(["up"], proj, stdout, stderr, call: MockCall);
            Assert.Equal(7, exit);
            Assert.Contains("step 1", stdout.ToString());
            Assert.Contains("boom", stderr.ToString());
            Assert.Contains("exit code 7", stderr.ToString());
            Assert.Contains("vmlab exec ci-vm", stderr.ToString());
            Assert.Contains("vmlab up --recreate", stderr.ToString());
        }

        // JSON mode: suppresses progress, emits single JSON object with postCreateExit and postCreateOutput, exits 7
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, stderr, call: MockCall);
            Assert.Equal(7, exit);
            Assert.Equal("", stderr.ToString());
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.Equal("ci-vm", json["name"]?.GetValue<string>());
            Assert.Equal("created", json["action"]?.GetValue<string>());
            Assert.Equal("default", json["image"]?.GetValue<string>());
            Assert.Equal(7, json["postCreateExit"]?.GetValue<int>());
            Assert.Equal("step 1\nboom\n", json["postCreateOutput"]?.GetValue<string>());
        }
    }

    [Fact]
    public async Task RunJsonModeCoversStartedAndRunningWithoutPostCreateFields()
    {
        var proj = MakeProjectDir("json-state-proj");
        File.WriteAllText(Path.Combine(proj, "vmlab.json"), """{"name": "stat-vm", "postCreateCommand": "echo hi"}""");

        // Running
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, stderr, call: (_, _, _) =>
                Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["vms"] = new JsonArray(new JsonObject { ["name"] = "stat-vm", ["state"] = "Running", ["image"] = "win11", ["cpu"] = 6, ["memGB"] = 12 }),
                }));
            Assert.Equal(0, exit);
            Assert.Equal("", stderr.ToString());
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.Equal("stat-vm", json["name"]?.GetValue<string>());
            Assert.Equal("running", json["action"]?.GetValue<string>());
            Assert.Equal("win11", json["image"]?.GetValue<string>());
            Assert.Equal(6, json["cpu"]?.GetValue<int>());
            Assert.Equal(12, json["memoryGB"]?.GetValue<int>());
            Assert.Null(json["postCreateExit"]);
            Assert.Null(json["postCreateOutput"]);
        }

        // Started (from Saved)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, stderr, call: (req, _, progress) =>
            {
                if (req["verb"]!.GetValue<string>() == "list")
                    return Task.FromResult(new JsonObject
                    {
                        ["ok"] = true,
                        ["vms"] = new JsonArray(new JsonObject { ["name"] = "stat-vm", ["state"] = "Saved", ["image"] = "win11", ["cpu"] = 4, ["memGB"] = 8 }),
                    });
                progress?.Invoke("Waking stat-vm");
                return Task.FromResult(new JsonObject { ["ok"] = true });
            });
            Assert.Equal(0, exit);
            Assert.Equal("", stderr.ToString());
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.Equal("started", json["action"]?.GetValue<string>());
            Assert.Null(json["postCreateExit"]);
        }
    }

    [Fact]
    public void UpHelpDocumentsOptionsAndSupportedFields()
    {
        var help = Help.ForCommand("up")!;
        Assert.Contains("vmlab up [options]", help);
        Assert.Contains("--file", help);
        Assert.Contains("--recreate", help);
        Assert.Contains("--json", help);
        Assert.Contains("winget", help);
        Assert.Contains("postCreateCommand", help);
        Assert.DoesNotContain("\u2014", help);
    }
}
