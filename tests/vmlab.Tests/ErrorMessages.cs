using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public class ErrorMessages
{
    [Fact]
    public void ServiceNotRunningDistinguishesNotInstalledStoppedStartPendingAndExeName()
    {
        var notInstalledDefault = Errors.ServiceNotRunning(Client.ServiceState.NotInstalled, @"C:\Program Files\vmlab\vmlab.exe");
        Assert.Contains("the vmlab service is not installed on this PC", notInstalledDefault);
        Assert.Contains("  vmlab setup", notInstalledDefault);
        Assert.DoesNotContain("sc start vmlab", notInstalledDefault);

        var notInstalledDownload = Errors.ServiceNotRunning(Client.ServiceState.NotInstalled, @"C:\Users\alice\Downloads\vmlab-x64.exe");
        Assert.Contains("the vmlab service is not installed on this PC", notInstalledDownload);
        Assert.Contains(@"  .\vmlab-x64.exe setup", notInstalledDownload);

        var notInstalledArm = Errors.ServiceNotRunning(Client.ServiceState.NotInstalled, @"C:\Users\alice\Downloads\vmlab-arm64.exe");
        Assert.Contains(@"  .\vmlab-arm64.exe setup", notInstalledArm);

        var stopped = Errors.ServiceNotRunning(Client.ServiceState.Stopped, @"C:\Program Files\vmlab\vmlab.exe");
        Assert.Contains("the vmlab service is stopped", stopped);
        Assert.Contains("  sc start vmlab", stopped);
        Assert.Contains("  vmlab setup", stopped);

        var stoppedDownload = Errors.ServiceNotRunning(Client.ServiceState.Stopped, @"C:\Downloads\vmlab-x64.exe");
        Assert.Contains("  sc start vmlab", stoppedDownload);
        Assert.Contains(@"  .\vmlab-x64.exe setup", stoppedDownload);

        var startPending = Errors.ServiceNotRunning(Client.ServiceState.StartPending);
        Assert.Contains("still starting", startPending);
        Assert.Contains("Wait a few seconds", startPending);

        var runningTimeout = Errors.ServiceNotRunning(Client.ServiceState.Running);
        Assert.Contains("did not answer in time", runningTimeout);
        Assert.Contains("sc stop vmlab && sc start vmlab", runningTimeout);

        var unknown = Errors.ServiceNotRunning(Client.ServiceState.Unknown, @"C:\Downloads\vmlab-x64.exe");
        Assert.Contains(@"  .\vmlab-x64.exe setup", unknown);
        Assert.Contains("  sc start vmlab", unknown);
    }

    [Fact]
    public void ClientScmStateMappingAndMissingServiceQueryWork()
    {
        Assert.Equal(Client.ServiceState.Stopped, Client.MapScmState(1));
        Assert.Equal(Client.ServiceState.StartPending, Client.MapScmState(2));
        Assert.Equal(Client.ServiceState.Stopped, Client.MapScmState(3));
        Assert.Equal(Client.ServiceState.Running, Client.MapScmState(4));
        Assert.Equal(Client.ServiceState.StartPending, Client.MapScmState(5));
        Assert.Equal(Client.ServiceState.Stopped, Client.MapScmState(7));
        Assert.Equal(Client.ServiceState.Unknown, Client.MapScmState(99));

        Assert.Equal(Client.ServiceState.NotInstalled, Client.QueryServiceState("vmlab-no-such-service-" + Guid.NewGuid().ToString("N")[..8]));
    }

    [Fact]
    public void AccessDeniedIncludesCallerIdentityAndQuotesSpaces()
    {
        var simple = Errors.AccessDenied(@"CONTOSO\alice");
        Assert.Contains("you are not allowed to use vmlab on this PC", simple);
        Assert.Contains(@"  vmlab setup --user CONTOSO\alice", simple);

        var spaced = Errors.AccessDenied(@"CONTOSO\Ada Lovelace");
        Assert.Contains("  vmlab setup --user \"CONTOSO\\Ada Lovelace\"", spaced);

        var fallback = Errors.AccessDenied(null);
        Assert.Contains(@"  vmlab setup --user <DOMAIN\name>", fallback);
    }

    [Fact]
    public void NoBaseImagesIsArchitectureAware()
    {
        var x64 = Errors.NoBaseImages(isArm64: false);
        Assert.Contains("no base images yet.", x64);
        Assert.Contains("vmlab image add --eval", x64);
        Assert.Contains("vmlab image add --source <windows.iso>", x64);

        var arm64 = Errors.NoBaseImages(isArm64: true);
        Assert.Contains("no base images yet.", arm64);
        Assert.Contains("vmlab image add --source <windows-arm64.iso>", arm64);
        Assert.DoesNotContain("--eval", arm64);

        // Config.Image with 0 images uses the same architecture-aware guidance.
        var empty = new Config();
        var exX64 = Assert.Throws<ArgumentException>(() => empty.Image("default", isArm64: false));
        Assert.Equal(x64, exX64.Message);
        var exArm = Assert.Throws<ArgumentException>(() => empty.Image("default", isArm64: true));
        Assert.Equal(arm64, exArm.Message);
    }

    [Fact]
    public void UnknownImageListsAvailableImagesAndSuggestsCommands()
    {
        var cfg = new Config();
        cfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p" };
        cfg.Images["win10"] = new ImageInfo { File = "win10.vhdx", Password = "p" };

        var exX64 = Assert.Throws<ArgumentException>(() => cfg.Image("dev", isArm64: false));
        Assert.Contains("no image named 'dev'. Available images: default, win10.", exX64.Message);
        Assert.Contains("vmlab image list", exX64.Message);
        Assert.Contains("vmlab image add --eval --name dev", exX64.Message);
        Assert.Contains("vmlab image add --source <windows.iso> --name dev", exX64.Message);

        var exArm = Assert.Throws<ArgumentException>(() => cfg.Image("dev", isArm64: true));
        Assert.Contains("no image named 'dev'. Available images: default, win10.", exArm.Message);
        Assert.Contains("vmlab image add --source <windows-arm64.iso> --name dev", exArm.Message);
        Assert.DoesNotContain("--eval", exArm.Message);

        // Default image name omits redundant --name default.
        var exDef = Errors.UnknownImage("default", ["win10"], isArm64: false);
        Assert.Contains("vmlab image add --eval\n", exDef);
        Assert.DoesNotContain("--name default", exDef);
    }

    [Fact]
    public void MissingImageFileCoversWithAndWithoutOtherValidImagesAcrossArchitectures()
    {
        const string defPath = @"C:\ProgramData\vmlab\images\default.vhdx";
        var x64Alone = Errors.MissingImageFile("default", defPath, [], isArm64: false);
        Assert.Contains($"base image 'default' is missing its disk file ({defPath}).", x64Alone);
        Assert.Contains("  vmlab image add --eval --force", x64Alone);
        Assert.Contains("  vmlab image add --source <windows.iso> --force", x64Alone);
        Assert.Contains("  vmlab image rm default", x64Alone);
        Assert.DoesNotContain("--name default", x64Alone);
        Assert.DoesNotContain("Or use another image", x64Alone);

        var x64WithOthers = Errors.MissingImageFile("lab", @"C:\ProgramData\vmlab\images\lab.vhdx", ["win10", "win11"], isArm64: false);
        Assert.Contains("base image 'lab' is missing its disk file", x64WithOthers);
        Assert.Contains("  vmlab image add --eval --name lab --force", x64WithOthers);
        Assert.Contains("  vmlab image add --source <windows.iso> --name lab --force", x64WithOthers);
        Assert.Contains("available: win10, win11", x64WithOthers);
        Assert.Contains("  vmlab new --image win10", x64WithOthers);
        Assert.Contains("  vmlab image default win10", x64WithOthers);
        Assert.Contains("  vmlab image rm lab", x64WithOthers);

        var arm64 = Errors.MissingImageFile("lab", @"C:\ProgramData\vmlab\images\lab.vhdx", ["win11-arm"], isArm64: true);
        Assert.Contains("  vmlab image add --source <windows-arm64.iso> --name lab --force", arm64);
        Assert.DoesNotContain("--eval", arm64);
        Assert.Contains("  vmlab new --image win11-arm", arm64);
        Assert.Contains("  vmlab image default win11-arm", arm64);
    }

    [Fact]
    public void ValidateNewImageAndValidateImageRemoveHandleMissingDiskFilesCleanly()
    {
        const string alice = "S-1-5-21-1-1001";
        const string bob = "S-1-5-21-1-1002";

        var cfg = new Config { AllowedSids = [alice], DefaultImage = "default" };
        cfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = alice };
        cfg.Images["good"] = new ImageInfo { File = "good.vhdx", Password = "p", Owner = alice };
        cfg.Images["also-broken"] = new ImageInfo { File = "also-broken.vhdx", Password = "p", Owner = alice };

        // ValidateNewImage filters out other broken images and suggests only valid ones on disk.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            PipeServer.ValidateNewImage(cfg, requestedImage: null, fileExists: p => p.EndsWith("good.vhdx", StringComparison.OrdinalIgnoreCase), isArm64: false));
        Assert.Contains("base image 'default' is missing its disk file", ex.Message);
        Assert.Contains("available: good", ex.Message);
        Assert.DoesNotContain("also-broken", ex.Message);
        Assert.Contains("vmlab new --image good", ex.Message);

        // ValidateNewImage passes when the requested image file exists.
        PipeServer.ValidateNewImage(cfg, requestedImage: "good", fileExists: p => p.EndsWith("good.vhdx", StringComparison.OrdinalIgnoreCase), isArm64: false);

        // ValidateImageRemove rejects removing the default image when other images exist, suggesting switching default.
        var rmDef = Assert.Throws<ArgumentException>(() =>
            PipeServer.ValidateImageRemove(cfg, "default", alice, admin: false, fileExists: _ => false));
        Assert.Contains("is the default image", rmDef.Message);
        Assert.Contains("vmlab image default", rmDef.Message);

        // When default is the ONLY image and its disk file is missing, single-user owner can remove the broken entry.
        var soleBroken = new Config { AllowedSids = [alice], DefaultImage = "default" };
        soleBroken.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = alice };
        PipeServer.ValidateImageRemove(soleBroken, "default", alice, admin: false, fileExists: _ => false);

        // If the sole default image's file DOES exist, removing it is still refused.
        Assert.Throws<ArgumentException>(() =>
            PipeServer.ValidateImageRemove(soleBroken, "default", alice, admin: false, fileExists: _ => true));

        // On a shared PC, non-admin still cannot remove the sole broken default image.
        var sharedBroken = new Config { AllowedSids = [alice, bob], DefaultImage = "default" };
        sharedBroken.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = alice };
        Assert.Throws<UnauthorizedAccessException>(() =>
            PipeServer.ValidateImageRemove(sharedBroken, "default", alice, admin: false, fileExists: _ => false));
        PipeServer.ValidateImageRemove(sharedBroken, "default", bob, admin: true, fileExists: _ => false);
    }

    [Fact]
    public void UnknownVmIncludesNextStepHint()
    {
        var none = Errors.UnknownVm("demo", []);
        Assert.Contains("no VM named 'demo'. You have no VMs yet.", none);
        Assert.Contains("Run 'vmlab list' to see your VMs, or 'vmlab new demo' to create one.", none);

        var some = Errors.UnknownVm("demo", ["vm1", "vm2"]);
        Assert.Contains("no VM named 'demo'. Your VMs: vm1, vm2.", some);
        Assert.Contains("Run 'vmlab list' to see your VMs, or 'vmlab new demo' to create one.", some);

        var reserved = Errors.UnknownVm("vmlab-standby-abc123", []);
        Assert.Contains("no VM named 'vmlab-standby-abc123'", reserved);
        Assert.Contains("vmlab new <vm>", reserved);
        Assert.DoesNotContain("vmlab new vmlab-standby-abc123", reserved);
    }

    [Fact]
    public void VmlabCoreFallbackErrorsCoverMissingImageOnNewAndResetAndUnknownVm()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-err-core-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(imgDir);
            // Only 'good.vhdx' exists; 'default.vhdx' is missing on disk.
            File.WriteAllText(Path.Combine(imgDir, "good.vhdx"), "stub");
            File.WriteAllText(Path.Combine(dir, "config.json"), """
                {
                  "allowedSids": ["S-1-5-21-1-1001"],
                  "defaultImage": "default",
                  "images": {
                    "default": { "file": "default.vhdx", "password": "pw", "adminUser": "vmlab-admin" },
                    "good": { "file": "good.vhdx", "password": "pw", "adminUser": "vmlab-admin" }
                  }
                }
                """);

            var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
            var qDir = dir.Replace("'", "''");
            var script = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fnName in 'Clear-VmCache', 'Read-Images', 'Test-Owner', 'Test-UserVmlabVm', 'Get-VmMemoryConfig', 'Invoke-Request') {
                  $fn = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $fnName }, $true)
                  . ([scriptblock]::Create($fn.Extent.Text))
                }
                $data = '{{qDir}}'
                $images = Join-Path $data 'images'
                $clones = Join-Path $data 'clones'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:cleanCheckpoint = 'vmlab-clean'
                function Done([hashtable]$o) { $o['ok'] = $true; $o | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $Result -Encoding UTF8 }
                function Progress($m) { }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                $script:mockVm = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'myvm'; Notes = 'vmlab;S-1-5-21-1-1001'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(1) }
                function Get-VM { param([string]$Name, $ErrorAction) if (-not $Name) { @($script:mockVm) } elseif ($Name -eq 'myvm') { $script:mockVm } }
                function Get-VMSnapshot { param([string]$VMName, [string]$Name, $ErrorAction) $null }
                function Get-VMHardDiskDrive { param([string]$VMName) @([pscustomobject]@{ Path = 'C:\clones\myvm.vhdx' }) }
                function Image-Of($n) { 'default' }
                function Call-Verb([hashtable]$p) {
                  $rf = Join-Path '{{qDir}}' ("r-" + [guid]::NewGuid().ToString('N') + '.json')
                  $p['Result'] = $rf
                  Invoke-Request @p
                  Get-Content -LiteralPath $rf -Raw | ConvertFrom-Json
                }
                $rNewMissing = Call-Verb @{ Verb = 'new'; Name = 'vm2'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rNewUnknown = Call-Verb @{ Verb = 'new'; Name = 'vm2'; Image = 'nope'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rResetMissing = Call-Verb @{ Verb = 'reset'; Name = 'myvm'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rUnknownVm = Call-Verb @{ Verb = 'start'; Name = 'missing-vm'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                @{
                  newMissing = "$($rNewMissing.error)"
                  newUnknown = "$($rNewUnknown.error)"
                  resetMissing = "$($rResetMissing.error)"
                  unknownVm = "$($rUnknownVm.error)"
                } | ConvertTo-Json -Compress
                """;
            var res = JsonNode.Parse(Ps.RunCode(script))!.AsObject();

            var newMissing = res["newMissing"]!.GetValue<string>();
            Assert.Contains("base image 'default' is missing its disk file", newMissing);
            Assert.Contains("vmlab new --image good", newMissing);
            Assert.Contains("vmlab image default good", newMissing);
            Assert.Contains("vmlab image rm default", newMissing);

            var newUnknown = res["newUnknown"]!.GetValue<string>();
            Assert.Contains("no image named 'nope'. Available images: default, good.", newUnknown);
            Assert.Contains("vmlab image list", newUnknown);

            var resetMissing = res["resetMissing"]!.GetValue<string>();
            Assert.Contains("base image 'default' is missing its disk file", resetMissing);
            Assert.Contains("vmlab image add", resetMissing);
            Assert.Contains("vmlab image rm default", resetMissing);

            var unknownVm = res["unknownVm"]!.GetValue<string>();
            Assert.Contains("no VM named 'missing-vm'. Your VMs: myvm.", unknownVm);
            Assert.Contains("Run 'vmlab list' to see your VMs, or 'vmlab new missing-vm' to create one.", unknownVm);
        }
        finally { Directory.Delete(dir, true); }
    }
}
