using System.Diagnostics;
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
    [InlineData("Git.Git\n")]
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
    public void TrailingNewlineRejectedInVmNameImageNameAndWinGetId()
    {
        Assert.False(Config.ValidName("web-dev\n"));
        Assert.False(Config.ValidName("win11\n"));
        Assert.Throws<ArgumentException>(() => Config.ValidateVmName("web-dev\n"));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("{\"name\": \"web-dev\\n\"}", @"C:\work\demo\vmlab.json"));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("{\"image\": \"win11\\n\"}", @"C:\work\demo\vmlab.json"));
        Assert.Throws<ArgumentException>(() => Up.ParseConfig("{\"winget\": [\"Git.Git\\n\"]}", @"C:\work\demo\vmlab.json"));
    }

    [Fact]
    public void ResolveConfigPathAndLoadConfigRejectUncDevicePathsAndJunctions()
    {
        var proj = MakeProjectDir("sec-proj");

        // UNC and device paths rejected on --file and currentDirectory
        Assert.Contains("UNC", Assert.Throws<ArgumentException>(() => Up.ResolveConfigPath(@"\\server\share\vmlab.json", proj)).Message);
        Assert.Contains("UNC", Assert.Throws<ArgumentException>(() => Up.ResolveConfigPath("//server/share/vmlab.json", proj)).Message);
        Assert.Contains("UNC", Assert.Throws<ArgumentException>(() => Up.ResolveConfigPath(@"\\.\CON", proj)).Message);
        Assert.Contains("UNC", Assert.Throws<ArgumentException>(() => Up.ResolveConfigPath(null, @"\\server\share")).Message);

        // Directory junction for .vmlab rejected (no admin needed for NTFS junctions via mklink /J)
        var outside = MakeProjectDir("outside-target");
        File.WriteAllText(Path.Combine(outside, "vmlab.json"), """{"name": "from-junction"}""");
        var juncProj = MakeProjectDir("junc-proj");
        var juncDir = Path.Combine(juncProj, ".vmlab");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncDir}\" \"{outside}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using (var p = Process.Start(psi)!)
        {
            Assert.True(p.WaitForExit(10_000));
            Assert.Equal(0, p.ExitCode);
        }

        try
        {
            var juncEx = Assert.Throws<ArgumentException>(() => Up.ResolveConfigPath(null, juncProj));
            Assert.Contains("junction", juncEx.Message, StringComparison.OrdinalIgnoreCase);

            var explicitJuncEx = Assert.Throws<ArgumentException>(() => Up.ResolveConfigPath(@".vmlab\vmlab.json", juncProj));
            Assert.Contains("link", explicitJuncEx.Message, StringComparison.OrdinalIgnoreCase);

            var loadJuncEx = Assert.Throws<ArgumentException>(() => Up.LoadConfig(Path.Combine(juncDir, "vmlab.json")));
            Assert.Contains("link", loadJuncEx.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            // Remove junction cleanly without deleting outside target
            try { Directory.Delete(juncDir, recursive: false); } catch { }
        }
    }

    [Fact]
    public void LoadConfigStripsUtf8Bom()
    {
        var proj = MakeProjectDir("bom-proj");
        var file = Path.Combine(proj, "vmlab.json");
        var bomBytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("""{"name": "bom-vm", "cpu": 2}""")).ToArray();
        File.WriteAllBytes(file, bomBytes);

        var cfg = Up.LoadConfig(file);
        Assert.Equal("bom-vm", cfg.Name);
        Assert.Equal(2, cfg.Cpu);

        var fromStr = Up.ParseConfig("\uFEFF{\"name\": \"bom-str\"}", file);
        Assert.Equal("bom-str", fromStr.Name);
    }

    [Fact]
    public void ParseConfigConfinesProvisionPathToProjectRoot()
    {
        var dotCfg = @"C:\work\demo\.vmlab\vmlab.json";
        var rootCfg = @"C:\work\demo\vmlab.json";

        // Allowed: inside project root (including ..\\setup.ps1 from .vmlab)
        Assert.Equal(@"C:\work\demo\setup.ps1", Up.ParseConfig("""{"provision": "..\\setup.ps1"}""", dotCfg).ProvisionPath);
        Assert.Equal(@"C:\work\demo\.vmlab\dev.dsc.yaml", Up.ParseConfig("""{"provision": "dev.dsc.yaml"}""", dotCfg).ProvisionPath);
        Assert.Equal(@"C:\work\demo\scripts\init.ps1", Up.ParseConfig("""{"provision": "scripts\\init.ps1"}""", rootCfg).ProvisionPath);

        // Rejected: UNC, rooted, drive-relative, traversal above project root, and sibling prefix escape
        foreach (var bad in new[]
        {
            @"\\server\share\setup.ps1",
            "//server/share/setup.ps1",
            @"C:\Windows\setup.ps1",
            @"\setup.ps1",
            @"C:setup.ps1",
            @"..\..\outside.ps1",
            @"..\..\demo2\evil.ps1",
        })
        {
            var json = $"{{\"provision\": {JsonValue.Create(bad)!.ToJsonString()}}}";
            Assert.Throws<ArgumentException>(() => Up.ParseConfig(json, dotCfg));
        }

        Assert.Throws<ArgumentException>(() => Up.ParseConfig("""{"provision": "..\\outside.ps1"}""", rootCfg));
    }

    [Fact]
    public void BuildNewRequestForwardsAllOptionsAndReadsRealOnDiskProvisionFile()
    {
        var proj = MakeProjectDir("real-prov-proj");
        Directory.CreateDirectory(Path.Combine(proj, ".vmlab"));
        var setupPs1 = Path.Combine(proj, "setup.ps1");
        File.WriteAllText(setupPs1, "Write-Host 'hello'");
        var cfgPath = Path.Combine(proj, ".vmlab", "vmlab.json");

        // All VM options forwarded + real on-disk ReadProvisionFile
        var cfg = Up.ParseConfig("""
        {
          "name": "full-vm",
          "image": "win11-dev",
          "cpu": 6,
          "memoryGB": 12,
          "staticMemory": true,
          "offline": true,
          "noSecureBoot": true,
          "provision": "..\\setup.ps1"
        }
        """, cfgPath);

        var req = Up.BuildNewRequest(cfg);
        Assert.Equal("new", req["verb"]?.GetValue<string>());
        Assert.Equal("full-vm", req["name"]?.GetValue<string>());
        Assert.Equal("win11-dev", req["image"]?.GetValue<string>());
        Assert.Equal(6, req["cpu"]?.GetValue<int>());
        Assert.Equal(12, req["memGB"]?.GetValue<int>());
        Assert.True(req["staticMemory"]?.GetValue<bool>());
        Assert.True(req["offline"]?.GetValue<bool>());
        Assert.True(req["noSecureBoot"]?.GetValue<bool>());
        Assert.Equal("setup.ps1", req["provisionName"]?.GetValue<string>());
        Assert.Equal(".ps1", req["provisionExt"]?.GetValue<string>());
        Assert.Equal("Write-Host 'hello'", Encoding.UTF8.GetString(Convert.FromBase64String(req["provisionContentBase64"]!.GetValue<string>())));

        // Defaults omitted when false/unset
        var minimal = Up.ParseConfig("""{"name": "min-vm"}""", cfgPath);
        var minReq = Up.BuildNewRequest(minimal);
        Assert.Null(minReq["image"]);
        Assert.Null(minReq["cpu"]);
        Assert.Null(minReq["memGB"]);
        Assert.Null(minReq["staticMemory"]);
        Assert.Null(minReq["offline"]);
        Assert.Null(minReq["noSecureBoot"]);
        Assert.Null(minReq["provisionName"]);

        // Unsupported extension uses 'provision' label, never '--provision' (L2)
        var badFile = Path.Combine(proj, "notes.txt");
        File.WriteAllText(badFile, "text");
        var badCfg = Up.ParseConfig("""{"name": "bad-prov", "provision": "..\\notes.txt"}""", cfgPath);
        var badEx = Assert.Throws<ArgumentException>(() => Up.BuildNewRequest(badCfg));
        Assert.Contains("'provision'", badEx.Message);
        Assert.DoesNotContain("--provision", badEx.Message);
    }

    [Fact]
    public void GenerateWinGetProvisionScriptProducesMachineScopeScriptThatStagesThroughImageBuilder()
    {
        var script = Up.GenerateWinGetProvisionScript(["Microsoft.DotNet.SDK.10", "OpenJS.NodeJS.LTS"]);
        Assert.Contains(Up.LoadGuestWinGetHelpers(), script);
        Assert.Contains("function Resolve-WingetExe", script);
        Assert.Contains("function Ensure-WingetSource", script);
        Assert.Contains("$winget = Resolve-WingetExe", script);
        Assert.Contains("Ensure-WingetSource -Diagnostics $wgSrcDiag\n", script);
        Assert.Contains("Microsoft.DesktopAppInstaller", script);
        Assert.Contains("Microsoft.Winget.Source_8wekyb3d8bbwe", script);
        Assert.Contains("Add-AppxPackage -Path $tmp -Stage", script);
        Assert.Contains("--scope machine", script);
        Assert.Contains("--exact", script);
        Assert.Contains("--source winget", script);
        Assert.Contains("--silent", script);
        Assert.Contains("--accept-package-agreements", script);
        Assert.Contains("--accept-source-agreements", script);
        Assert.Contains("--disable-interactivity", script);
        Assert.Contains("-1978335189", script);
        Assert.Contains("'Microsoft.DotNet.SDK.10'", script);
        Assert.Contains("'OpenJS.NodeJS.LTS'", script);
        Assert.Contains("postCreateCommand", script);

        // Generated winget.ps1 parses with zero PowerShell AST syntax errors and exact helper set.
        var scriptB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(script));
        var parseRes = JsonNode.Parse(Ps.Run("provision.ps1", "Resolve-WingetExe",
            $"$text = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{scriptB64}')); " +
            "$errs = $null; $ast = [Management.Automation.Language.Parser]::ParseInput($text, [ref]$null, [ref]$errs); " +
            "$fns = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] }, $true) | ForEach-Object Name); " +
            "@{ errCount = $errs.Count; fns = $fns } | ConvertTo-Json -Compress"))!.AsObject();
        Assert.Equal(0, parseRes["errCount"]!.GetValue<int>());
        var fns = parseRes["fns"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(["Resolve-WingetExe", "Ensure-WingetSource"], fns);

        // Execute generated winget.ps1 in PowerShell with mocked cmdlets (M5 + M3 + H1):
        // 1) Happy path verifies call order with unpadded MDD/MMDD version and mocked AppInstaller policy.
        // 2) Missing winget exits 1 without calling Ensure-WingetSource.
        // 3) Already-installed (-1978335189) suppresses bootstrap warning; install failure emits warning + postCreateCommand hint.
        var execDir = MakeProjectDir("winget-exec");
        var ps1Path = Path.Combine(execDir, "winget.ps1");
        File.WriteAllText(ps1Path, script, new UTF8Encoding(false));
        static string Q(string s) => s.Replace("'", "''");
        var execRes = JsonNode.Parse(Ps.RunCode($$"""
            $ErrorActionPreference = 'Stop'
            $fam = 'Microsoft.Winget.Source_8wekyb3d8bbwe'
            $nowUtc = [DateTime]::UtcNow
            $freshVer = "$($nowUtc.Year).$($nowUtc.Month * 100 + $nowUtc.Day).1.0"

            # 1) Happy path: Resolve-WingetExe -> Ensure-WingetSource -> winget install (mocked policy key)
            $global:order = New-Object System.Collections.Generic.List[string]
            function Test-Path { [CmdletBinding()] param([string]$LiteralPath, [string]$PathType) if ($LiteralPath -eq 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppInstaller') { return $false }; if ($PathType) { Microsoft.PowerShell.Management\Test-Path -LiteralPath $LiteralPath -PathType $PathType } else { Microsoft.PowerShell.Management\Test-Path -LiteralPath $LiteralPath } }
            function Get-ItemProperty { [CmdletBinding()] param([string]$LiteralPath) if ($LiteralPath -eq 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppInstaller') { return $null }; Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $LiteralPath }
            function Get-Command { [CmdletBinding()] param([string]$Name) $global:order.Add('Resolve:' + $Name); [pscustomobject]@{ Name = 'mock-up-winget'; Source = 'mock-up-winget' } }
            function Get-AppxPackage { [CmdletBinding()] param([switch]$AllUsers, [string]$Name) $global:order.Add('Appx:' + $Name); [pscustomobject]@{ Name = $Name; PackageFamilyName = $fam; Version = $freshVer } }
            function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) $global:order.Add('AddAppx') }
            function mock-up-winget { $global:order.Add('Install:' + $args[2]); $global:LASTEXITCODE = 0 }
            $null = @(& '{{Q(ps1Path)}}')
            $okOrder = @($global:order)

            # 2) Missing winget exits 1 without invoking Ensure-WingetSource (no Microsoft.Winget.Source lookup)
            $harness = '{{Q(Path.Combine(execDir, "missing-harness.ps1"))}}'
            @'
            $global:seen = New-Object System.Collections.Generic.List[string]
            $env:LOCALAPPDATA = ''
            function Get-Command { [CmdletBinding()] param([string]$Name) $global:seen.Add('Cmd:' + $Name); $null }
            function Get-AppxPackage { [CmdletBinding()] param([switch]$AllUsers, [string]$Name) $global:seen.Add('Appx:' + $Name); $null }
            try {
              & '{{Q(ps1Path)}}'
              $rc = $LASTEXITCODE
            } finally {
              [IO.File]::WriteAllText('{{Q(Path.Combine(execDir, "missing-seen.txt"))}}', ($global:seen -join '|'))
            }
            exit $rc
            '@ | Set-Content -LiteralPath $harness -Encoding utf8
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            $missOut = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $harness 2>&1
            $missCode = $LASTEXITCODE
            $missSeen = [IO.File]::ReadAllText('{{Q(Path.Combine(execDir, "missing-seen.txt"))}}')

            # 3) Already-installed (-1978335189) suppresses bootstrap warning; failure emits bootstrap warning + postCreateCommand hint
            $diagHarness = '{{Q(Path.Combine(execDir, "diag-harness.ps1"))}}'
            @'
            param([int]$MockExitCode)
            function global:Get-Command { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = 'mock-diag-winget'; Source = 'mock-diag-winget' } }
            function global:Mock-EnsureWingetSource { param([hashtable]$Diagnostics) if ($Diagnostics) { $Diagnostics['error'] = 'simulated cdn failure' } }
            Set-Alias -Name Ensure-WingetSource -Value Mock-EnsureWingetSource -Scope Global
            $global:exitToReturn = $MockExitCode
            function global:mock-diag-winget { $global:LASTEXITCODE = $global:exitToReturn }
            & '{{Q(ps1Path)}}'
            exit $LASTEXITCODE
            '@ | Set-Content -LiteralPath $diagHarness -Encoding utf8
            $alreadyOut = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $diagHarness -MockExitCode -1978335189 2>&1
            $alreadyCode = $LASTEXITCODE
            $failOut = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $diagHarness -MockExitCode -1978335217 2>&1
            $failCode = $LASTEXITCODE
            $ErrorActionPreference = $prevEap

            @{ okOrder = $okOrder; missCode = $missCode; missSeen = $missSeen; missErr = ($missOut -join "`n");
               alreadyCode = $alreadyCode; alreadyOut = ($alreadyOut -join "`n");
               failCode = $failCode; failOut = ($failOut -join "`n") } | ConvertTo-Json -Depth 4 -Compress
            """))!.AsObject();

        var okOrder = execRes["okOrder"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(["Resolve:winget.exe", "Appx:Microsoft.Winget.Source", "Install:Microsoft.DotNet.SDK.10", "Install:OpenJS.NodeJS.LTS"], okOrder);
        Assert.Equal(1, execRes["missCode"]!.GetValue<int>());
        var missSeen = execRes["missSeen"]!.GetValue<string>();
        Assert.Contains("Cmd:winget.exe", missSeen);
        Assert.Contains("Appx:Microsoft.DesktopAppInstaller", missSeen);
        Assert.DoesNotContain("Microsoft.Winget.Source", missSeen);
        Assert.Contains("winget.exe is not installed", execRes["missErr"]!.GetValue<string>());
        Assert.Equal(0, execRes["alreadyCode"]!.GetValue<int>());
        Assert.DoesNotContain("WinGet source bootstrap warning:", execRes["alreadyOut"]!.GetValue<string>());
        Assert.Equal(1, execRes["failCode"]!.GetValue<int>());
        var failOut = execRes["failOut"]!.GetValue<string>();
        Assert.Contains("WinGet source bootstrap warning: simulated cdn failure", failOut);
        Assert.Contains("postCreateCommand", failOut);

        var cfg = Up.ParseConfig("""{"name": "dev1", "winget": ["Microsoft.DotNet.SDK.10", "OpenJS.NodeJS.LTS"]}""", @"C:\work\demo\vmlab.json");
        var req = Up.BuildNewRequest(cfg);
        Assert.Equal("new", req["verb"]?.GetValue<string>());
        Assert.Equal("dev1", req["name"]?.GetValue<string>());
        Assert.Equal("winget.ps1", req["provisionName"]?.GetValue<string>());
        Assert.Equal(".ps1", req["provisionExt"]?.GetValue<string>());

        var stageDir = MakeProjectDir("stage-check");
        var stagedPath = ImageBuilder.StageProvisionPayload(
            req["provisionName"]!.GetValue<string>(),
            req["provisionExt"]!.GetValue<string>(),
            req["provisionContentBase64"]!.GetValue<string>(),
            stageDir);
        Assert.Equal(Path.Combine(stageDir, "provision.ps1"), stagedPath);
        Assert.Equal(script, File.ReadAllText(stagedPath, Encoding.UTF8));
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
                progress?.Invoke("Provisioning web-dev with winget.ps1");
                return Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["name"] = "web-dev",
                    ["image"] = "default",
                    ["windows"] = "Windows 11 Enterprise, 26100.1742",
                    ["cpu"] = 4,
                    ["memGB"] = 8,
                    ["sec"] = 42,
                    ["provision"] = "winget.ps1",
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
        Assert.Equal("winget.ps1", newCall.Req["provisionName"]?.GetValue<string>());

        var execCall = calls[2];
        Assert.Equal("exec", execCall.Req["verb"]?.GetValue<string>());
        Assert.Equal("web-dev", execCall.Req["name"]?.GetValue<string>());
        Assert.Equal("dotnet --info", execCall.Req["script"]?.GetValue<string>());

        Assert.Contains(".NET SDK 10.0.100", stdout.ToString());
        Assert.Contains("web-dev is ready (42 s)", stdout.ToString());
        Assert.Contains("provisioned with 'winget.ps1'", stdout.ToString());
        Assert.Contains("Provisioning web-dev with winget.ps1...", stderr.ToString());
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
            Assert.Contains("app-vm is ready (started existing VM", stdout.ToString());
        }

        // Transitional state (including Provisioning) -> fails clearly
        foreach (var transState in new[] { "Creating", "Provisioning" })
        {
            var transEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Up.Run(["up"], proj, new StringWriter(), new StringWriter(), call: (_, _, _) =>
                    Task.FromResult(new JsonObject
                    {
                        ["ok"] = true,
                        ["vms"] = new JsonArray(new JsonObject { ["name"] = "app-vm", ["state"] = transState, ["image"] = "default" }),
                    })));
            Assert.Contains(transState, transEx.Message);
            Assert.Contains("--recreate", transEx.Message);
        }
    }

    [Fact]
    public async Task RunWarnsOnConfigDriftAndFailsOnOfflineConflictWithFileHint()
    {
        var proj = MakeProjectDir("drift-proj");
        var cfgDir = Path.Combine(proj, "my configs");
        Directory.CreateDirectory(cfgDir);
        var cfgPath = Path.Combine(cfgDir, "vmlab.json");
        File.WriteAllText(cfgPath, """
        {
          "name": "drift-vm",
          "image": "win11-dev",
          "cpu": 8,
          "memoryGB": 16,
          "staticMemory": true
        }
        """);

        var existingVm = new JsonObject
        {
            ["name"] = "drift-vm",
            ["state"] = "Running",
            ["image"] = "default",
            ["cpu"] = 4,
            ["memGB"] = 8,
            ["dynamicMemory"] = true,
        };

        // Plain mode emits drift warnings on stderr and preserves quoted --file path in hints (L3)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await Up.Run(["up", "--file", @"my configs\vmlab.json"], proj, stdout, stderr, call: (_, _, _) =>
                Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray(existingVm.DeepClone()) }));
            Assert.Equal(0, exit);
            var err = stderr.ToString();
            Assert.Contains("image 'default'", err);
            Assert.Contains("4 CPU(s)", err);
            Assert.Contains("8 GB memory", err);
            Assert.Contains("dynamic memory", err);
            Assert.Contains("vmlab up --file \"my configs\\vmlab.json\" --recreate", err);
            Assert.Contains("vmlab up --file \"my configs\\vmlab.json\" --recreate", stdout.ToString());
        }

        // JSON mode includes warnings array
        {
            var stdout = new StringWriter();
            int exit = await Up.Run(["up", "--file", @"my configs\vmlab.json", "--json"], proj, stdout, new StringWriter(), call: (_, _, _) =>
                Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray(existingVm.DeepClone()) }));
            Assert.Equal(0, exit);
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.True(json["ok"]?.GetValue<bool>());
            Assert.Equal(4, json["warnings"]!.AsArray().Count);
        }

        // offline: true fails clearly when existing VM has network enabled, succeeds when net is off
        File.WriteAllText(cfgPath, """{"name": "drift-vm", "offline": true}""");
        var onlineEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Up.Run(["up", "-f", @"my configs\vmlab.json"], proj, new StringWriter(), new StringWriter(), call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                if (v == "list")
                    return Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray(existingVm.DeepClone()) });
                if (v == "net")
                    return Task.FromResult(new JsonObject { ["ok"] = true, ["name"] = "drift-vm", ["state"] = "on" });
                throw new InvalidOperationException($"unexpected verb {v}");
            }));
        Assert.Contains("offline", onlineEx.Message);
        Assert.Contains("vmlab up --file \"my configs\\vmlab.json\" --recreate", onlineEx.Message);

        var okOut = new StringWriter();
        int offlineOk = await Up.Run(["up", "-f", @"my configs\vmlab.json"], proj, okOut, new StringWriter(), call: (req, _, _) =>
        {
            var v = req["verb"]!.GetValue<string>();
            if (v == "list")
                return Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray(existingVm.DeepClone()) });
            if (v == "net")
                return Task.FromResult(new JsonObject { ["ok"] = true, ["name"] = "drift-vm", ["state"] = "off" });
            throw new InvalidOperationException($"unexpected verb {v}");
        });
        Assert.Equal(0, offlineOk);
    }

    [Fact]
    public async Task RunRecreateValidatesProvisionAndTargetImageBeforeRm()
    {
        var proj = MakeProjectDir("recreate-proj");
        Directory.CreateDirectory(Path.Combine(proj, ".vmlab"));
        var scriptPath = Path.Combine(proj, "setup.ps1");
        File.WriteAllText(scriptPath, "Write-Host 'setup'");
        File.WriteAllText(Path.Combine(proj, ".vmlab", "vmlab.json"), """
        {
          "name": "dev-vm",
          "image": "win11-dev",
          "provision": "..\\setup.ps1",
          "postCreateCommand": "Write-Host 'done'"
        }
        """);

        // 1) Missing provision file fails BEFORE calling images or rm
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

        // 2) Unknown target image fails BEFORE calling rm (M7)
        File.WriteAllText(scriptPath, "Write-Host 'setup'");
        var missingImgVerbs = new List<string>();
        var imgEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Up.Run(["up", "--recreate"], proj, new StringWriter(), new StringWriter(), call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                missingImgVerbs.Add(v);
                return Task.FromResult(v switch
                {
                    "list" => new JsonObject { ["ok"] = true, ["vms"] = new JsonArray(new JsonObject { ["name"] = "dev-vm", ["state"] = "Running", ["image"] = "default" }) },
                    "images" => new JsonObject { ["ok"] = true, ["images"] = new JsonArray(new JsonObject { ["name"] = "default", ["default"] = true, ["exists"] = true }) },
                    _ => throw new InvalidOperationException($"unexpected verb {v}"),
                });
            }));
        Assert.Equal(["list", "images"], missingImgVerbs);
        Assert.Contains("win11-dev", imgEx.Message);

        // 3) Target image with exists == false fails BEFORE calling rm (M7)
        var brokenImgVerbs = new List<string>();
        var brokenEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Up.Run(["up", "--recreate"], proj, new StringWriter(), new StringWriter(), call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                brokenImgVerbs.Add(v);
                return Task.FromResult(v switch
                {
                    "list" => new JsonObject { ["ok"] = true, ["vms"] = new JsonArray(new JsonObject { ["name"] = "dev-vm", ["state"] = "Running", ["image"] = "default" }) },
                    "images" => new JsonObject { ["ok"] = true, ["images"] = new JsonArray(new JsonObject { ["name"] = "win11-dev", ["default"] = false, ["exists"] = false }) },
                    _ => throw new InvalidOperationException($"unexpected verb {v}"),
                });
            }));
        Assert.Equal(["list", "images"], brokenImgVerbs);
        Assert.Contains("missing its disk file", brokenEx.Message);

        // 4) Failed rm aborts before calling new (M8)
        var rmFailVerbs = new List<string>();
        var rmEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Up.Run(["up", "--recreate"], proj, new StringWriter(), new StringWriter(), call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                rmFailVerbs.Add(v);
                return Task.FromResult(v switch
                {
                    "list" => new JsonObject { ["ok"] = true, ["vms"] = new JsonArray(new JsonObject { ["name"] = "dev-vm", ["state"] = "Running", ["image"] = "default" }) },
                    "images" => new JsonObject { ["ok"] = true, ["images"] = new JsonArray(new JsonObject { ["name"] = "win11-dev", ["default"] = false, ["exists"] = true }) },
                    "rm" => new JsonObject { ["ok"] = false, ["error"] = "VM is locked" },
                    _ => throw new InvalidOperationException($"unexpected verb {v}"),
                });
            }));
        Assert.Equal(["list", "images", "rm"], rmFailVerbs);
        Assert.Contains("VM is locked", rmEx.Message);

        // 5) With provision and target image present, --recreate runs list -> images -> rm -> new -> exec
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
                    "images" => new JsonObject
                    {
                        ["ok"] = true,
                        ["images"] = new JsonArray(new JsonObject { ["name"] = "win11-dev", ["default"] = false, ["exists"] = true }),
                    },
                    "rm" => new JsonObject { ["ok"] = true },
                    "new" => new JsonObject
                    {
                        ["ok"] = true,
                        ["name"] = "dev-vm",
                        ["image"] = "win11-dev",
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
        Assert.Equal(["list", "images", "rm", "new", "exec"], verbs);
        Assert.Equal(scriptPath, readProvisionPath);

        var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
        Assert.True(json["ok"]?.GetValue<bool>());
        Assert.Equal("dev-vm", json["name"]?.GetValue<string>());
        Assert.Equal("recreated", json["action"]?.GetValue<string>());
        Assert.Equal("win11-dev", json["image"]?.GetValue<string>());
        Assert.Equal("setup.ps1", json["provision"]?.GetValue<string>());
        Assert.Equal(0, json["postCreateExit"]?.GetValue<int>());
        Assert.Equal("done\n", json["postCreateOutput"]?.GetValue<string>());
    }

    [Fact]
    public async Task RunHandlesFailedNewProvisionOutputInPlainAndJsonModes()
    {
        var proj = MakeProjectDir("fail-new-proj");
        File.WriteAllText(Path.Combine(proj, "vmlab.json"), """
        {
          "name": "prov-fail",
          "winget": ["Git.Git"],
          "postCreateCommand": "echo should-not-run"
        }
        """);

        Task<JsonObject> MockFailNew(JsonObject req, int timeout, Action<string>? progress)
        {
            var v = req["verb"]!.GetValue<string>();
            if (v == "list")
                return Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() });
            if (v == "new")
                return Task.FromResult(new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = "winget configure failed with exit code 1",
                    ["provisionOutput"] = "Package Git.Git failed to install",
                });
            throw new InvalidOperationException($"unexpected verb {v}");
        }

        // Plain mode: writes provisionOutput to stderr, throws error, never calls exec (M8)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Up.Run(["up"], proj, stdout, stderr, call: MockFailNew));
            Assert.Contains("winget configure failed", ex.Message);
            Assert.Contains("Package Git.Git failed to install", stderr.ToString());
            Assert.Equal("", stdout.ToString());
        }

        // JSON mode: emits structured JSON error with provisionOutput and exits 1 (H6)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, stderr, call: MockFailNew);
            Assert.Equal(1, exit);
            Assert.Equal("", stderr.ToString());
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.False(json["ok"]?.GetValue<bool>());
            Assert.Equal("prov-fail", json["name"]?.GetValue<string>());
            Assert.Equal("created", json["action"]?.GetValue<string>());
            Assert.Equal("winget configure failed with exit code 1", json["error"]?.GetValue<string>());
            Assert.Equal("Package Git.Git failed to install", json["provisionOutput"]?.GetValue<string>());
        }
    }

    [Fact]
    public async Task RunCreatesMinimalVmWithoutPostCreateCommandInPlainAndJsonModes()
    {
        var proj = MakeProjectDir("minimal-proj");
        File.WriteAllText(Path.Combine(proj, "vmlab.json"), """{"name": "min-vm"}""");

        var calls = new List<(string Verb, int Timeout)>();
        Task<JsonObject> MockMinimal(JsonObject req, int timeout, Action<string>? _)
        {
            var v = req["verb"]!.GetValue<string>();
            calls.Add((v, timeout));
            if (v == "list")
                return Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() });
            if (v == "new")
                return Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["name"] = "min-vm",
                    ["image"] = "default",
                    ["windows"] = "Windows 11",
                    ["cpu"] = 4,
                    ["memGB"] = 4,
                    ["sec"] = 12,
                });
            throw new InvalidOperationException($"unexpected verb {v}");
        }

        // Plain mode (M9)
        {
            calls.Clear();
            var stdout = new StringWriter();
            int exit = await Up.Run(["up"], proj, stdout, new StringWriter(), call: MockMinimal);
            Assert.Equal(0, exit);
            Assert.Equal([("list", Client.DefaultTimeoutSec), ("new", Client.DefaultTimeoutSec)], calls);
            Assert.Contains("min-vm is ready (12 s)", stdout.ToString());
        }

        // JSON mode (M9)
        {
            calls.Clear();
            var stdout = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, new StringWriter(), call: MockMinimal);
            Assert.Equal(0, exit);
            Assert.Equal([("list", Client.DefaultTimeoutSec), ("new", Client.DefaultTimeoutSec)], calls);
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.True(json["ok"]?.GetValue<bool>());
            Assert.Equal("min-vm", json["name"]?.GetValue<string>());
            Assert.Equal("created", json["action"]?.GetValue<string>());
            Assert.Null(json["postCreateExit"]);
            Assert.Null(json["postCreateOutput"]);
        }
    }

    [Fact]
    public async Task RunCleansUpVmOnPostCreateCommandFailureInPlainAndJsonModes()
    {
        var proj = MakeProjectDir("fail-post-proj");
        File.WriteAllText(Path.Combine(proj, "vmlab.json"), """
        {
          "name": "ci-vm",
          "postCreateCommand": "exit 7"
        }
        """);

        // Plain mode: surfaces output, removes half-initialized VM, exits with guest exit code 7 (M12)
        {
            var verbs = new List<string>();
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await Up.Run(["up"], proj, stdout, stderr, call: (req, _, progress) =>
            {
                var v = req["verb"]!.GetValue<string>();
                verbs.Add(v);
                if (v == "list")
                    return Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() });
                if (v == "new")
                {
                    progress?.Invoke("Creating ci-vm");
                    return Task.FromResult(new JsonObject
                    {
                        ["ok"] = true, ["name"] = "ci-vm", ["image"] = "default", ["windows"] = "Windows 11", ["cpu"] = 4, ["memGB"] = 4, ["sec"] = 20,
                    });
                }
                if (v == "exec")
                    return Task.FromResult(new JsonObject { ["ok"] = true, ["exit"] = "7", ["stdout"] = "step 1\n", ["stderr"] = "boom\n" });
                if (v == "rm")
                    return Task.FromResult(new JsonObject { ["ok"] = true });
                throw new InvalidOperationException($"unexpected verb {v}");
            });
            Assert.Equal(7, exit);
            Assert.Equal(["list", "new", "exec", "rm"], verbs);
            Assert.Contains("step 1", stdout.ToString());
            Assert.Contains("boom", stderr.ToString());
            Assert.Contains("exit code 7", stderr.ToString());
            Assert.Contains("Removed half-initialized VM 'ci-vm'", stderr.ToString());
        }

        // JSON mode: emits single JSON object with ok:false, removed:true, postCreateExit:7, postCreateOutput
        {
            var verbs = new List<string>();
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, stderr, call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                verbs.Add(v);
                return Task.FromResult(v switch
                {
                    "list" => new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() },
                    "new" => new JsonObject { ["ok"] = true, ["name"] = "ci-vm", ["image"] = "default", ["windows"] = "Windows 11", ["cpu"] = 4, ["memGB"] = 4, ["sec"] = 20 },
                    "exec" => new JsonObject { ["ok"] = true, ["exit"] = "7", ["stdout"] = "step 1\n", ["stderr"] = "boom\n" },
                    "rm" => new JsonObject { ["ok"] = true },
                    _ => throw new InvalidOperationException($"unexpected verb {v}"),
                });
            });
            Assert.Equal(7, exit);
            Assert.Equal(["list", "new", "exec", "rm"], verbs);
            Assert.Equal("", stderr.ToString());
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.False(json["ok"]?.GetValue<bool>());
            Assert.Equal("ci-vm", json["name"]?.GetValue<string>());
            Assert.Equal("created", json["action"]?.GetValue<string>());
            Assert.Equal(7, json["postCreateExit"]?.GetValue<int>());
            Assert.Equal("step 1\nboom\n", json["postCreateOutput"]?.GetValue<string>());
            Assert.True(json["removed"]?.GetValue<bool>());
        }

        // Cleanup rm failure is surfaced without losing original postCreateCommand exit code
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, stderr, call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                return Task.FromResult(v switch
                {
                    "list" => new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() },
                    "new" => new JsonObject { ["ok"] = true, ["name"] = "ci-vm", ["image"] = "default", ["cpu"] = 4, ["memGB"] = 4, ["sec"] = 20 },
                    "exec" => new JsonObject { ["ok"] = true, ["exit"] = "7", ["stdout"] = "", ["stderr"] = "fail" },
                    "rm" => new JsonObject { ["ok"] = false, ["error"] = "rm timed out" },
                    _ => throw new InvalidOperationException($"unexpected verb {v}"),
                });
            });
            Assert.Equal(7, exit);
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.False(json["removed"]?.GetValue<bool>());
            Assert.Equal("rm timed out", json["cleanupError"]?.GetValue<string>());
        }
    }

    [Fact]
    public async Task RunHandlesPostCreateTimeoutTransportExceptionAndVmError()
    {
        var proj = MakeProjectDir("post-err-proj");
        File.WriteAllText(Path.Combine(proj, "vmlab.json"), """{"name": "err-vm", "postCreateCommand": "Start-Sleep 999"}""");

        // 1) Timeout (exit: "timeout") -> asserts exec timeout=600, pipe timeout=780, postCreateError, exit 1, rm cleanup (M11)
        {
            int observedReqTimeout = 0, observedPipeTimeout = 0;
            var verbs = new List<string>();
            var stdout = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, new StringWriter(), call: (req, pipeTimeout, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                verbs.Add(v);
                if (v == "exec")
                {
                    observedReqTimeout = req["timeout"]!.GetValue<int>();
                    observedPipeTimeout = pipeTimeout;
                    return Task.FromResult(new JsonObject { ["ok"] = true, ["exit"] = "timeout", ["stdout"] = "partial\n", ["stderr"] = "" });
                }
                return Task.FromResult(v switch
                {
                    "list" => new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() },
                    "new" => new JsonObject { ["ok"] = true, ["name"] = "err-vm", ["image"] = "default", ["cpu"] = 4, ["memGB"] = 4, ["sec"] = 10 },
                    "rm" => new JsonObject { ["ok"] = true },
                    _ => throw new InvalidOperationException($"unexpected verb {v}"),
                });
            });
            Assert.Equal(1, exit);
            Assert.Equal(Up.PostCreateTimeoutSec, observedReqTimeout);
            Assert.Equal(Up.PostCreateTimeoutSec + 180, observedPipeTimeout);
            Assert.Equal(["list", "new", "exec", "rm"], verbs);
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.False(json["ok"]?.GetValue<bool>());
            Assert.Null(json["postCreateExit"]);
            Assert.Contains("timed out", json["postCreateError"]?.GetValue<string>());
            Assert.True(json["removed"]?.GetValue<bool>());
        }

        // 2) Transport exception thrown from exec -> caught, emits postCreateError and cleans up VM (M11)
        {
            var stderr = new StringWriter();
            var verbs = new List<string>();
            int exit = await Up.Run(["up"], proj, new StringWriter(), stderr, call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                verbs.Add(v);
                if (v == "exec") throw new IOException("pipe disconnected");
                return Task.FromResult(v switch
                {
                    "list" => new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() },
                    "new" => new JsonObject { ["ok"] = true, ["name"] = "err-vm", ["image"] = "default", ["cpu"] = 4, ["memGB"] = 4, ["sec"] = 10 },
                    "rm" => new JsonObject { ["ok"] = true },
                    _ => throw new InvalidOperationException($"unexpected verb {v}"),
                });
            });
            Assert.Equal(1, exit);
            Assert.Equal(["list", "new", "exec", "rm"], verbs);
            Assert.Contains("pipe disconnected", stderr.ToString());
            Assert.Contains("Removed half-initialized VM 'err-vm'", stderr.ToString());
        }

        // 3) vm_error (exec returns ok: false) -> exit 1, postCreateError in JSON, rm cleanup (M11)
        {
            var stdout = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, new StringWriter(), call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                return Task.FromResult(v switch
                {
                    "list" => new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() },
                    "new" => new JsonObject { ["ok"] = true, ["name"] = "err-vm", ["image"] = "default", ["cpu"] = 4, ["memGB"] = 4, ["sec"] = 10 },
                    "exec" => new JsonObject { ["ok"] = false, ["error"] = "guest helper crashed" },
                    "rm" => new JsonObject { ["ok"] = true },
                    _ => throw new InvalidOperationException($"unexpected verb {v}"),
                });
            });
            Assert.Equal(1, exit);
            var json = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.False(json["ok"]?.GetValue<bool>());
            Assert.Equal("guest helper crashed", json["postCreateError"]?.GetValue<string>());
            Assert.True(json["removed"]?.GetValue<bool>());
        }
    }

    [Fact]
    public void ProvisionedNewReportsProvisioningStateInListUntilProvisioningSucceeds()
    {
        // H5 regression test: while Invoke-VmProvision is running, VM Notes stay 'vmlab-provisioning;<Owner>'
        // so concurrent 'list' / 'vmlab up' observes state 'Provisioning' (not 'Running'), and Notes promote to
        // 'vmlab;<Owner>' only after Invoke-VmProvision succeeds.
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var dir = MakeProjectDir("h5-prov-state");
        var imgDir = Path.Combine(dir, "images");
        var cloneDir = Path.Combine(dir, "clones");
        Directory.CreateDirectory(imgDir);
        Directory.CreateDirectory(cloneDir);
        File.WriteAllText(Path.Combine(imgDir, "default.vhdx"), "base");
        var dscPath = Path.Combine(dir, "winget.dsc.yaml");
        File.WriteAllText(dscPath, "properties: {}");
        var rNew = Path.Combine(dir, "new.json");
        var rListMid = Path.Combine(dir, "list-mid.json");
        var rListAfter = Path.Combine(dir, "list-after.json");

        static string Q(string s) => s.Replace("'", "''");
        var code = $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
            foreach ($fn in 'Clear-VmCache','Test-Owner','Test-UserVmlabVm','Test-CreatingVm','Test-ProvisioningVm','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','Get-VmMemoryInfo','Get-HostTotalMemoryGB','Test-StandbyBlockedByLowRam','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Progress','Invoke-Request') {
              . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
            }
            $images = '{{Q(imgDir)}}'; $clones = '{{Q(cloneDir)}}'
            $script:standbyMutexName = 'Local\vmlab-h5-{{Guid.NewGuid():N}}'
            $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
            $script:vms = New-Object 'System.Collections.Generic.List[object]'
            function Read-Images {
              $script:cfg = [pscustomobject]@{ standby = $false }
              $script:defaultImage = 'default'
              $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11' } }
            }
            function Resolve-ProvisionFile($p) { [pscustomobject]@{ Path = $p; Extension = '.dsc.yaml'; Kind = 'winget' } }
            function Image-Of($n) { 'default' }
            function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB; TotalVisibleMemorySize = 32MB } }
            function Get-FreeDiskGB($p) { 50.0 }
            function New-VHD { param($Path, $ParentPath, [switch]$Differencing) }
            function Set-VMMemory { param($VMName, [bool]$DynamicMemoryEnabled, $StartupBytes, $MinimumBytes, $MaximumBytes, $Buffer) }
            function Set-VMKeyProtector { param($VMName, [switch]$NewLocalKeyProtector) }
            function Enable-VMTPM { param($VMName) }
            function Set-VMVideo { param($VMName, $HorizontalResolution, $VerticalResolution, $ResolutionType) }
            function Set-InternetOnly($n) { }
            function Enable-VMIntegrationService { param($VMName, $Name) }
            function Get-VM {
              param([string]$Name, [Nullable[guid]]$Id = $null, $ErrorAction)
              $arr = $script:vms.ToArray()
              if ($null -ne $Id) { return @($arr | Where-Object { $_.Id -eq $Id }) }
              if ($Name) { return @($arr | Where-Object { $_.Name -ieq $Name }) }
              return $arr
            }
            function New-VM {
              param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName)
              $v = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $Name; Notes = ''; State = 'Off'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 2GB }
              $script:vms.Add($v)
              $v
            }
            function Set-VM {
              param($VM, $Name, $ProcessorCount, $CheckpointType, $AutomaticCheckpointsEnabled, $AutomaticStopAction, $AutomaticStartAction, $Notes)
              $t = if ($VM) { $VM } else { $script:vms | Where-Object { $_.Name -ieq $Name } | Select-Object -First 1 }
              if ($t -and $Notes) { $t.Notes = $Notes }
            }
            function Start-VM { param($Name) ($script:vms | Where-Object { $_.Name -ieq $Name } | Select-Object -First 1).State = 'Running' }
            function Wait-Desktop { param($VmId) }
            function Invoke-VmProvision {
              param($provInfo, $provLabel, $VmId)
              # Simulate a concurrent 'list' while winget configure is running
              Invoke-Request -Verb 'list' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Q(rListMid)}}'
            }

            Invoke-Request -Verb 'new' -Name 'proj-vm' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'false' -Provision '{{Q(dscPath)}}' -ProvisionName 'winget.dsc.yaml' -Result '{{Q(rNew)}}'
            Invoke-Request -Verb 'list' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Q(rListAfter)}}'
            """;

        Ps.RunCode(code);
        var newRaw = File.ReadAllText(rNew);
        var newJson = JsonNode.Parse(newRaw)!.AsObject();
        Assert.True(newJson["ok"]?.GetValue<bool>() == true, $"new failed: {newRaw}");

        var midRaw = File.ReadAllText(rListMid);
        var midJson = JsonNode.Parse(midRaw)!.AsObject();
        Assert.True(midJson["ok"]?.GetValue<bool>() == true, $"mid list failed: {midRaw}");
        var midList = midJson["vms"]!.AsArray();
        var midVm = Assert.Single(midList)!.AsObject();
        Assert.Equal("proj-vm", midVm["name"]!.GetValue<string>());
        Assert.Equal("Provisioning", midVm["state"]!.GetValue<string>());

        var afterRaw = File.ReadAllText(rListAfter);
        var afterJson = JsonNode.Parse(afterRaw)!.AsObject();
        Assert.True(afterJson["ok"]?.GetValue<bool>() == true, $"after list failed: {afterRaw}");
        var afterList = afterJson["vms"]!.AsArray();
        var afterVm = Assert.Single(afterList)!.AsObject();
        Assert.Equal("proj-vm", afterVm["name"]!.GetValue<string>());
        Assert.Equal("Running", afterVm["state"]!.GetValue<string>());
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
    public async Task RunPostCreateCancellationTriggersSingleGuidRollbackAndSingleJsonObject()
    {
        // H4 + M4: Cancellation during postCreateCommand triggers atomic GUID-targeted rm cleanup
        // and emits exactly one JSON object with exit 130 (and cleans up in plain mode too).
        var proj = MakeProjectDir("cancel-proj");
        File.WriteAllText(Path.Combine(proj, "vmlab.json"), """{"name": "cancel-vm", "postCreateCommand": "Start-Sleep 60"}""");
        var vmGuid = Guid.NewGuid().ToString("D");

        // JSON mode
        {
            using var cts = new CancellationTokenSource();
            var rmRequests = new List<JsonObject>();
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await Up.Run(
                ["up", "--json"],
                proj,
                stdout,
                stderr,
                callCancellable: (req, _, _, ct) =>
                {
                    var v = req["verb"]!.GetValue<string>();
                    if (v == "list")
                        return Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() });
                    if (v == "new")
                        return Task.FromResult(new JsonObject { ["ok"] = true, ["name"] = "cancel-vm", ["vmId"] = vmGuid, ["image"] = "default", ["cpu"] = 4, ["memGB"] = 4, ["sec"] = 5 });
                    if (v == "exec")
                    {
                        cts.Cancel();
                        ct.ThrowIfCancellationRequested();
                    }
                    if (v == "rm")
                    {
                        Assert.False(ct.IsCancellationRequested);
                        rmRequests.Add(req.DeepClone().AsObject());
                        return Task.FromResult(new JsonObject { ["ok"] = true });
                    }
                    throw new InvalidOperationException($"unexpected verb {v}");
                },
                cancel: cts.Token);

            Assert.Equal(130, exit);
            Assert.Equal("", stderr.ToString());
            var rmReq = Assert.Single(rmRequests);
            Assert.Equal("cancel-vm", rmReq["name"]?.GetValue<string>());
            Assert.Equal(vmGuid, rmReq["vmId"]?.GetValue<string>());

            var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var singleLine = Assert.Single(lines);
            var json = JsonNode.Parse(singleLine)!.AsObject();
            Assert.False(json["ok"]?.GetValue<bool>());
            Assert.Equal("cancelled", json["postCreateError"]?.GetValue<string>());
            Assert.True(json["removed"]?.GetValue<bool>());
        }

        // Plain mode
        {
            using var cts = new CancellationTokenSource();
            var rmRequests = new List<JsonObject>();
            var stderr = new StringWriter();
            int exit = await Up.Run(
                ["up"],
                proj,
                new StringWriter(),
                stderr,
                callCancellable: (req, _, _, ct) =>
                {
                    var v = req["verb"]!.GetValue<string>();
                    if (v == "list")
                        return Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() });
                    if (v == "new")
                        return Task.FromResult(new JsonObject { ["ok"] = true, ["name"] = "cancel-vm", ["vmId"] = vmGuid, ["image"] = "default", ["cpu"] = 4, ["memGB"] = 4, ["sec"] = 5 });
                    if (v == "exec")
                    {
                        cts.Cancel();
                        ct.ThrowIfCancellationRequested();
                    }
                    if (v == "rm")
                    {
                        rmRequests.Add(req.DeepClone().AsObject());
                        return Task.FromResult(new JsonObject { ["ok"] = true });
                    }
                    throw new InvalidOperationException($"unexpected verb {v}");
                },
                cancel: cts.Token);

            Assert.Equal(130, exit);
            var rmReq = Assert.Single(rmRequests);
            Assert.Equal(vmGuid, rmReq["vmId"]?.GetValue<string>());
            Assert.Contains("cancelled", stderr.ToString());
            Assert.Contains("Removed half-initialized VM 'cancel-vm'", stderr.ToString());
        }
    }

    [Fact]
    public async Task RunJsonEmitsStructuredErrorForOperationalFailuresAndLockContention()
    {
        // M2 + M3: Operational errors under --json emit single structured JSON with ok:false and exit 1.
        var proj = MakeProjectDir("json-err-proj");
        var cfgPath = Path.Combine(proj, "vmlab.json");
        File.WriteAllText(cfgPath, """{"name": "ops-vm", "offline": true}""");

        // 1) Transitional state
        {
            var stdout = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, new StringWriter(), call: (_, _, _) =>
                Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray(new JsonObject { ["name"] = "ops-vm", ["state"] = "Provisioning" }) }));
            Assert.Equal(1, exit);
            var j = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.False(j["ok"]?.GetValue<bool>());
            Assert.Equal("ops-vm", j["name"]?.GetValue<string>());
            Assert.Equal(cfgPath, j["config"]?.GetValue<string>());
            Assert.Contains("Provisioning", j["error"]?.GetValue<string>());
        }

        // 2) offline: true conflict
        {
            var stdout = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, new StringWriter(), call: (req, _, _) =>
            {
                var v = req["verb"]!.GetValue<string>();
                if (v == "list")
                    return Task.FromResult(new JsonObject { ["ok"] = true, ["vms"] = new JsonArray(new JsonObject { ["name"] = "ops-vm", ["state"] = "Running" }) });
                return Task.FromResult(new JsonObject { ["ok"] = true, ["name"] = "ops-vm", ["state"] = "on" });
            });
            Assert.Equal(1, exit);
            var j = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.False(j["ok"]?.GetValue<bool>());
            Assert.Contains("offline", j["error"]?.GetValue<string>());
        }

        // 3) Transport exception
        {
            var stdout = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, new StringWriter(), call: (_, _, _) => throw new IOException("pipe unreachable"));
            Assert.Equal(1, exit);
            var j = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.False(j["ok"]?.GetValue<bool>());
            Assert.Equal("pipe unreachable", j["error"]?.GetValue<string>());
        }

        // 4) Per-VM mutex contention (M3) - both injected and real OS mutex
        {
            var stdout = new StringWriter();
            int exit = await Up.Run(["up", "--json"], proj, stdout, new StringWriter(), tryAcquireVmLock: _ => null);
            Assert.Equal(1, exit);
            var j = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
            Assert.False(j["ok"]?.GetValue<bool>());
            Assert.Contains("already running", j["error"]?.GetValue<string>());

            var uniqueVm = $"lock-test-{Guid.NewGuid():N}"[..24];
            using var first = Up.TryAcquireVmLock(uniqueVm);
            Assert.NotNull(first);
            Assert.Null(Up.TryAcquireVmLock(uniqueVm.ToUpperInvariant()));
            first!.Dispose();
            using var afterRelease = Up.TryAcquireVmLock(uniqueVm);
            Assert.NotNull(afterRelease);
        }
    }

    [Fact]
    public void DriveRootConfigAndValidateTargetImageExistsAndStatusLoadWorkCleanly()
    {
        // L3: Drive-root vmlab.json preserves drive root (C:\) cleanly
        Assert.Equal(@"C:\", Up.GetProjectRoot(@"C:\vmlab.json"));
        Assert.Equal(@"C:\", Up.GetProjectRoot(@"C:\.vmlab\vmlab.json"));
        var rootCfg = Up.ParseConfig("""{"name": "root-vm", "provision": "setup.ps1"}""", @"C:\vmlab.json");
        Assert.Equal(@"C:\setup.ps1", rootCfg.ProvisionPath);
        Assert.Contains("Set \"name\"", Assert.Throws<ArgumentException>(() => Up.DeriveVmName(@"C:\vmlab.json")).Message);

        // L4: ValidateTargetImageExists edge cases
        Assert.Throws<InvalidOperationException>(() =>
            Up.ValidateTargetImageExists(new JsonObject { ["images"] = new JsonArray() }, null, isArm64: false));

        // Resolves default: true when requestedImage is null
        Up.ValidateTargetImageExists(new JsonObject
        {
            ["images"] = new JsonArray(
                new JsonObject { ["name"] = "win10", ["default"] = false, ["exists"] = true },
                new JsonObject { ["name"] = "win11", ["default"] = true, ["exists"] = true }),
        }, null, isArm64: false);

        // Falls back to name == "default" when no image has default: true
        Up.ValidateTargetImageExists(new JsonObject
        {
            ["images"] = new JsonArray(new JsonObject { ["name"] = "default", ["exists"] = true }),
        }, null, isArm64: false);

        // Fails on exists: false for default image
        var missingDefEx = Assert.Throws<InvalidOperationException>(() =>
            Up.ValidateTargetImageExists(new JsonObject
            {
                ["images"] = new JsonArray(new JsonObject { ["name"] = "win11", ["default"] = true, ["exists"] = false }),
            }, null, isArm64: false));
        Assert.Contains("win11", missingDefEx.Message);
        Assert.Contains("missing its disk file", missingDefEx.Message);

        // L1: Cli.StatusLoad reports Provisioning VMs
        Assert.Equal("No VMs running (1 provisioning).", Cli.StatusLoad(new JsonArray(
            new JsonObject { ["name"] = "p1", ["state"] = "Provisioning", ["cpu"] = 4, ["memGB"] = 4 })));
        Assert.Equal("1 VM running (4 cores, 4 GB) (1 provisioning, 1 sleeping).", Cli.StatusLoad(new JsonArray(
            new JsonObject { ["name"] = "r1", ["state"] = "Running", ["cpu"] = 4, ["memGB"] = 4 },
            new JsonObject { ["name"] = "p1", ["state"] = "Provisioning", ["cpu"] = 4, ["memGB"] = 4 },
            new JsonObject { ["name"] = "s1", ["state"] = "Saved", ["cpu"] = 4, ["memGB"] = 4 })));
    }

    [Fact]
    public void ProvisioningVmEnforcesOwnershipIsolationImageDependenciesLowRamAndStrictPromotion()
    {
        // H5 + H6 + M5 + M7 + L5 behavioral PowerShell test on vmlab-core.ps1
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var dir = MakeProjectDir("r2-core-behavior");
        var imgDir = Path.Combine(dir, "images");
        var cloneDir = Path.Combine(dir, "clones");
        Directory.CreateDirectory(imgDir);
        Directory.CreateDirectory(cloneDir);
        File.WriteAllText(Path.Combine(imgDir, "default.vhdx"), "base");
        var dscPath = Path.Combine(dir, "winget.ps1");
        File.WriteAllText(dscPath, "Write-Output ok");
        static string Q(string s) => s.Replace("'", "''");

        var rBobRmName = Path.Combine(dir, "bob-rm-name.json");
        var rBobRmGuid = Path.Combine(dir, "bob-rm-guid.json");
        var rAliceStart = Path.Combine(dir, "alice-start.json");
        var rAliceStop = Path.Combine(dir, "alice-stop.json");
        var rAliceExec = Path.Combine(dir, "alice-exec.json");
        var rBobList = Path.Combine(dir, "bob-list.json");
        var rImages = Path.Combine(dir, "images.json");
        var rImgRmBob = Path.Combine(dir, "img-rm-bob.json");
        var rImgRmAlice = Path.Combine(dir, "img-rm-alice.json");
        var rAliceRm = Path.Combine(dir, "alice-rm.json");
        var rAdminRm = Path.Combine(dir, "admin-rm.json");
        var rH6Replaced = Path.Combine(dir, "h6-replaced.json");

        var code = $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
            foreach ($fn in 'Clear-VmCache','Test-Owner','Test-UserVmlabVm','Test-CreatingVm','Test-ProvisioningVm','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','Get-VmMemoryInfo','Get-HostTotalMemoryGB','Test-StandbyBlockedByLowRam','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Progress','Invoke-Request') {
              . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
            }
            $images = '{{Q(imgDir)}}'; $clones = '{{Q(cloneDir)}}'; $data = '{{Q(dir)}}'
            $script:standbyMutexName = 'Local\vmlab-r2-{{Guid.NewGuid():N}}'
            $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
            $alice = 'S-1-5-21-ALICE'; $bob = 'S-1-5-21-BOB'
            $vm1Id = [guid]::NewGuid()
            $vm2Id = [guid]::NewGuid()
            $script:vms = New-Object 'System.Collections.Generic.List[object]'
            $script:vms.Add([pscustomobject]@{ Id = $vm1Id; Name = 'alice-prov'; Notes = "vmlab-provisioning;$alice"; State = 'Running'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 2GB })
            $script:vms.Add([pscustomobject]@{ Id = $vm2Id; Name = 'alice-prov2'; Notes = "vmlab-provisioning;$alice"; State = 'Running'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 2GB })
            $script:vms.Add([pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'custom-prov'; Notes = 'vmlab-provisioning-custom'; State = 'Running'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 2GB })

            function Read-Images {
              $script:cfg = [pscustomobject]@{ standby = $false }
              $script:defaultImage = 'default'
              $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11' } }
            }
            function Image-Of($n) { if ($n -like 'alice-prov*') { 'default' } else { '' } }
            function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB; TotalVisibleMemorySize = 16MB } }
            function Get-FreeDiskGB($p) { 50.0 }
            function Get-VM {
              param([string]$Name, [Nullable[guid]]$Id = $null, $ErrorAction)
              $arr = $script:vms.ToArray()
              if ($null -ne $Id) { return @($arr | Where-Object { $_.Id -eq $Id }) }
              if ($Name) { return @($arr | Where-Object { $_.Name -ieq $Name }) }
              return $arr
            }
            function Remove-VmAndDisks {
              param([string]$vmName, [string]$FallbackVhd = '', [switch]$IgnoreMissing, [Nullable[guid]]$VmId = $null)
              for ($i = $script:vms.Count - 1; $i -ge 0; $i--) {
                if (($null -ne $VmId -and $script:vms[$i].Id -eq $VmId) -or ($null -eq $VmId -and $script:vms[$i].Name -ieq $vmName)) {
                  $script:vms.RemoveAt($i)
                }
              }
            }

            # H5(5): Test-ProvisioningVm rejects 'vmlab-provisioning-custom' and stranded standby claims (M4), and L5 low-RAM blocks standby while provisioning VM runs
            $customMatch = Test-ProvisioningVm ([pscustomobject]@{ Name = 'custom-prov'; Notes = 'vmlab-provisioning-custom' })
            $strandedProvMatch = Test-ProvisioningVm ([pscustomobject]@{ Name = 'vmlab-standby-abc123'; Notes = "vmlab-provisioning;$alice"; State = 'Saved' })
            $lowRamBlocked = Test-StandbyBlockedByLowRam 16.0 @([pscustomobject]@{ Name = 'alice-prov'; Notes = "vmlab-provisioning;$alice"; State = 'Running' })

            # H5(1): Bob denied rm by name and by -VmId
            Invoke-Request -Verb 'rm' -Name 'alice-prov' -Owner $bob -Admin 'false' -Result '{{Q(rBobRmName)}}'
            Invoke-Request -Verb 'rm' -Name 'alice-prov' -VmId $vm1Id.ToString('D') -Owner $bob -Admin 'false' -Result '{{Q(rBobRmGuid)}}'
            # H5(3): Non-rm verbs fail even for Alice
            Invoke-Request -Verb 'start' -Name 'alice-prov' -Owner $alice -Admin 'false' -Result '{{Q(rAliceStart)}}'
            Invoke-Request -Verb 'stop' -Name 'alice-prov' -Owner $alice -Admin 'false' -Result '{{Q(rAliceStop)}}'
            Invoke-Request -Verb 'exec' -Name 'alice-prov' -Script '{{Q(dscPath)}}' -Owner $alice -Admin 'false' -Result '{{Q(rAliceExec)}}'
            # H5(4): Bob's list hides Alice's provisioning VMs
            Invoke-Request -Verb 'list' -Owner $bob -Admin 'false' -Result '{{Q(rBobList)}}'
            # M7: images counts provisioning VMs, and image-rm blocks both Bob (other user) and Alice (own VMs)
            Invoke-Request -Verb 'images' -Owner $alice -Admin 'false' -Result '{{Q(rImages)}}'
            Invoke-Request -Verb 'image-rm' -Image 'default' -Owner $bob -Admin 'false' -Result '{{Q(rImgRmBob)}}'
            Invoke-Request -Verb 'image-rm' -Image 'default' -Owner $alice -Admin 'false' -Result '{{Q(rImgRmAlice)}}'
            # H5(2): Alice can rm alice-prov; admin can rm alice-prov2
            Invoke-Request -Verb 'rm' -Name 'alice-prov' -Owner $alice -Admin 'false' -Result '{{Q(rAliceRm)}}'
            Invoke-Request -Verb 'rm' -Name 'alice-prov2' -VmId $vm2Id.ToString('D') -Owner $bob -Admin 'true' -Result '{{Q(rAdminRm)}}'

            # H6: Promotion after Invoke-VmProvision fails closed if the VM GUID was replaced with another VM of the same name
            function Resolve-ProvisionFile($p) { [pscustomobject]@{ Path = $p; Extension = '.ps1'; Kind = 'ps1' } }
            function New-VHD { param($Path, $ParentPath, [switch]$Differencing) }
            function Set-VMMemory { param($VMName, [bool]$DynamicMemoryEnabled, $StartupBytes, $MinimumBytes, $MaximumBytes, $Buffer) }
            function Set-VMKeyProtector { param($VMName, [switch]$NewLocalKeyProtector) }
            function Enable-VMTPM { param($VMName) }
            function Set-VMVideo { param($VMName, $HorizontalResolution, $VerticalResolution, $ResolutionType) }
            function Set-InternetOnly($n) { }
            function Enable-VMIntegrationService { param($VMName, $Name) }
            $script:replacementId = [guid]::NewGuid()
            function New-VM {
              param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName)
              $v = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $Name; Notes = ''; State = 'Off'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 2GB }
              $script:vms.Add($v)
              $v
            }
            $script:promotedByName = $false
            function Set-VM {
              param($VM, $Name, $ProcessorCount, $CheckpointType, $AutomaticCheckpointsEnabled, $AutomaticStopAction, $AutomaticStartAction, $Notes)
              if (-not $VM -and $Name -and $Notes -eq "vmlab;$alice") { $script:promotedByName = $true }
              $t = if ($VM) { $VM } else { $script:vms | Where-Object { $_.Name -ieq $Name } | Select-Object -First 1 }
              if ($t -and $Notes) { $t.Notes = $Notes }
            }
            function Start-VM { param($Name) }
            function Wait-Desktop { param($VmId) }
            function Invoke-VmProvision {
              param($provInfo, $provLabel, $VmId)
              # Replace VM with a different GUID sharing the same name (owned by Bob)
              Remove-VmAndDisks 'h6-vm' -VmId $VmId
              $script:vms.Add([pscustomobject]@{ Id = $script:replacementId; Name = 'h6-vm'; Notes = "vmlab;$bob"; State = 'Running' })
            }
            $null = @(Invoke-Request -Verb 'new' -Name 'h6-vm' -Owner $alice -Admin 'false' -AllowStandby 'false' -Provision '{{Q(dscPath)}}' -ProvisionName 'winget.ps1' -Result '{{Q(rH6Replaced)}}')
            $bobReplacementNotes = ($script:vms | Where-Object { $_.Id -eq $script:replacementId }).Notes

            @{
              customMatch = $customMatch
              strandedProvMatch = $strandedProvMatch
              lowRamBlocked = $lowRamBlocked
              promotedByName = $script:promotedByName
              bobReplacementNotes = $bobReplacementNotes
            } | ConvertTo-Json -Compress
            """;

        var summary = JsonNode.Parse(Ps.RunCode(code))!.AsObject();
        Assert.False(summary["customMatch"]!.GetValue<bool>());
        Assert.False(summary["strandedProvMatch"]!.GetValue<bool>());
        Assert.True(summary["lowRamBlocked"]!.GetValue<bool>());
        Assert.False(summary["promotedByName"]!.GetValue<bool>());
        Assert.Equal("vmlab;S-1-5-21-BOB", summary["bobReplacementNotes"]!.GetValue<string>());

        Assert.False(JsonNode.Parse(File.ReadAllText(rBobRmName))!["ok"]!.GetValue<bool>());
        Assert.False(JsonNode.Parse(File.ReadAllText(rBobRmGuid))!["ok"]!.GetValue<bool>());
        Assert.False(JsonNode.Parse(File.ReadAllText(rAliceStart))!["ok"]!.GetValue<bool>());
        Assert.False(JsonNode.Parse(File.ReadAllText(rAliceStop))!["ok"]!.GetValue<bool>());
        Assert.False(JsonNode.Parse(File.ReadAllText(rAliceExec))!["ok"]!.GetValue<bool>());
        Assert.Empty(JsonNode.Parse(File.ReadAllText(rBobList))!["vms"]!.AsArray());

        var imgEntry = Assert.Single(JsonNode.Parse(File.ReadAllText(rImages))!["images"]!.AsArray())!.AsObject();
        Assert.Equal(2, imgEntry["vms"]!.GetValue<int>());
        var bobImgRm = JsonNode.Parse(File.ReadAllText(rImgRmBob))!.AsObject();
        Assert.False(bobImgRm["ok"]!.GetValue<bool>());
        Assert.Contains("another user", bobImgRm["error"]!.GetValue<string>());
        var aliceImgRm = JsonNode.Parse(File.ReadAllText(rImgRmAlice))!.AsObject();
        Assert.False(aliceImgRm["ok"]!.GetValue<bool>());
        Assert.Contains("alice-prov", aliceImgRm["error"]!.GetValue<string>());

        Assert.True(JsonNode.Parse(File.ReadAllText(rAliceRm))!["ok"]!.GetValue<bool>());
        Assert.True(JsonNode.Parse(File.ReadAllText(rAdminRm))!["ok"]!.GetValue<bool>());

        var h6Res = JsonNode.Parse(File.ReadAllText(rH6Replaced))!.AsObject();
        Assert.False(h6Res["ok"]!.GetValue<bool>());
        Assert.Contains("replaced or removed during provisioning", h6Res["error"]!.GetValue<string>());
    }

    [Fact]
    public void PipeServerAppendRmArgsValidatesVmIdStrictly()
    {
        // Omitted or null vmId -> name-based rm (no -VmId flag added)
        var omittedArgs = new List<string>();
        PipeServer.AppendRmArgs(new JsonObject { ["verb"] = "rm", ["name"] = "vm1" }, omittedArgs);
        Assert.Empty(omittedArgs);

        var nullArgs = new List<string>();
        PipeServer.AppendRmArgs(new JsonObject { ["verb"] = "rm", ["name"] = "vm1", ["vmId"] = null }, nullArgs);
        Assert.Empty(nullArgs);

        // Valid GUID -> forwards normalized -VmId
        var id = Guid.NewGuid();
        var validArgs = new List<string>();
        PipeServer.AppendRmArgs(new JsonObject { ["verb"] = "rm", ["name"] = "vm1", ["vmId"] = id.ToString("N") }, validArgs);
        Assert.Equal(["-VmId", id.ToString("D")], validArgs);

        // Blank, non-string, invalid, or empty GUID rejected with ArgumentException (never silently falls back)
        Assert.Throws<ArgumentException>(() => PipeServer.AppendRmArgs(new JsonObject { ["vmId"] = "" }, []));
        Assert.Throws<ArgumentException>(() => PipeServer.AppendRmArgs(new JsonObject { ["vmId"] = "   " }, []));
        Assert.Throws<ArgumentException>(() => PipeServer.AppendRmArgs(new JsonObject { ["vmId"] = 123 }, []));
        Assert.Throws<ArgumentException>(() => PipeServer.AppendRmArgs(new JsonObject { ["vmId"] = true }, []));
        Assert.Throws<ArgumentException>(() => PipeServer.AppendRmArgs(new JsonObject { ["vmId"] = new JsonObject() }, []));
        Assert.Throws<ArgumentException>(() => PipeServer.AppendRmArgs(new JsonObject { ["vmId"] = "not-a-guid" }, []));
        Assert.Throws<ArgumentException>(() => PipeServer.AppendRmArgs(new JsonObject { ["vmId"] = Guid.Empty.ToString("D") }, []));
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
