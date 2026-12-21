using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Xunit;

namespace Vmlab.Tests;

public class MsiPackaging
{
    static readonly string RepoRoot = Path.GetFullPath(Path.Combine(Ps.Scripts, "..", ".."));
    static readonly string WxsPath = Path.Combine(RepoRoot, "packaging", "msi", "vmlab.wxs");
    static readonly string BuildScriptPath = Path.Combine(RepoRoot, "packaging", "msi", "Build-Msi.ps1");
    static readonly string ToolManifestPath = Path.Combine(RepoRoot, ".config", "dotnet-tools.json");

    static string RunBuildMsiScript(string code)
    {
        var esc = BuildScriptPath.Replace("'", "''");
        return Ps.RunCode($". '{esc}'; {code}");
    }

    [Fact]
    public void ToolManifestPinsWixWithRollForward()
    {
        Assert.True(File.Exists(ToolManifestPath), ".config/dotnet-tools.json must exist.");
        var doc = JsonNode.Parse(File.ReadAllText(ToolManifestPath))!.AsObject();
        var wix = doc["tools"]!["wix"]!.AsObject();
        var version = wix["version"]!.GetValue<string>();
        Assert.Matches(@"^[56]\.\d+\.\d+$", version);
        Assert.True(wix["rollForward"]?.GetValue<bool>() == true);
    }

    [Fact]
    public void WxsDefinesPerMachineServicePathShortcutAndCustomActions()
    {
        var doc = XDocument.Load(WxsPath);
        XNamespace ns = "http://wixtoolset.org/schemas/v4/wxs";
        var pkg = doc.Root!.Element(ns + "Package")!;

        Assert.Equal("vmlab", pkg.Attribute("Name")?.Value);
        Assert.Equal("perMachine", pkg.Attribute("Scope")?.Value);
        Assert.Equal("7E93899B-82A1-4E53-9F9E-464212C75C16", pkg.Attribute("UpgradeCode")?.Value);

        var upgrade = pkg.Element(ns + "MajorUpgrade")!;
        Assert.Equal("yes", upgrade.Attribute("AllowSameVersionUpgrades")?.Value);
        Assert.Equal("afterInstallInitialize", upgrade.Attribute("Schedule")?.Value);

        var launch = pkg.Element(ns + "Launch")!;
        Assert.Contains("WIN_EDITION_ID", launch.Attribute("Condition")?.Value);
        Assert.Contains("Windows Home", launch.Attribute("Message")?.Value);

        var secureProps = pkg.Elements(ns + "Property")
            .Where(p => p.Attribute("Secure")?.Value == "yes")
            .Select(p => p.Attribute("Id")?.Value)
            .ToHashSet();
        Assert.Contains("VMLAB_USER_SID", secureProps);
        Assert.Contains("VMLAB_USER", secureProps);
        Assert.Contains("VMLAB_STANDBY", secureProps);
        Assert.Contains("VMLAB_INSTALLER_SID", secureProps);
        Assert.Contains("VMLAB_IS_UPGRADE", secureProps);

        var svcInstall = doc.Descendants(ns + "ServiceInstall").Single();
        Assert.Equal("vmlab", svcInstall.Attribute("Name")?.Value);
        Assert.Equal("service", svcInstall.Attribute("Arguments")?.Value);
        Assert.Equal("LocalSystem", svcInstall.Attribute("Account")?.Value);
        Assert.Equal("auto", svcInstall.Attribute("Start")?.Value);
        Assert.Null(svcInstall.Element(ns + "ServiceConfigFailureActions"));

        var svcControl = doc.Descendants(ns + "ServiceControl").Single();
        Assert.Equal("vmlab", svcControl.Attribute("Name")?.Value);
        Assert.Equal("both", svcControl.Attribute("Stop")?.Value);
        Assert.Equal("uninstall", svcControl.Attribute("Remove")?.Value);
        Assert.Equal("yes", svcControl.Attribute("Wait")?.Value);
        Assert.Null(svcControl.Attribute("Start"));

        var env = doc.Descendants(ns + "Environment").Single();
        Assert.Equal("PATH", env.Attribute("Name")?.Value);
        Assert.Equal("[INSTALLFOLDER]", env.Attribute("Value")?.Value);
        Assert.Equal("no", env.Attribute("Permanent")?.Value);
        Assert.Equal("yes", env.Attribute("System")?.Value);

        var shortcut = doc.Descendants(ns + "Shortcut").Single();
        Assert.Equal("vmlab", shortcut.Attribute("Name")?.Value);
        Assert.Equal("[INSTALLFOLDER]vmlab.exe", shortcut.Attribute("Target")?.Value);

        var moveAside = doc.Descendants(ns + "CustomAction").Single(e => e.Attribute("Id")?.Value == "MoveAsideExistingBinaries");
        Assert.Equal("deferred", moveAside.Attribute("Execute")?.Value);
        Assert.Equal("no", moveAside.Attribute("Impersonate")?.Value);
        Assert.Equal("ignore", moveAside.Attribute("Return")?.Value);

        var postInstall = doc.Descendants(ns + "CustomAction").Single(e => e.Attribute("Id")?.Value == "MsiPostInstall");
        Assert.Equal("deferred", postInstall.Attribute("Execute")?.Value);
        Assert.Equal("no", postInstall.Attribute("Impersonate")?.Value);
        Assert.Equal("check", postInstall.Attribute("Return")?.Value);
        Assert.Contains("--msi-postinstall", postInstall.Attribute("ExeCommand")?.Value);
        Assert.Contains("--installer-sid=[VMLAB_INSTALLER_SID]", postInstall.Attribute("ExeCommand")?.Value);
        Assert.Contains("--is-upgrade=[VMLAB_IS_UPGRADE]", postInstall.Attribute("ExeCommand")?.Value);
        Assert.Contains("--ui-level=[UILevel]", postInstall.Attribute("ExeCommand")?.Value);

        var uninstallCleanup = doc.Descendants(ns + "CustomAction").Single(e => e.Attribute("Id")?.Value == "MsiUninstallCleanup");
        Assert.Equal("deferred", uninstallCleanup.Attribute("Execute")?.Value);
        Assert.Equal("no", uninstallCleanup.Attribute("Impersonate")?.Value);
        Assert.Equal("ignore", uninstallCleanup.Attribute("Return")?.Value);
        Assert.Equal("setup --msi-uninstall", uninstallCleanup.Attribute("ExeCommand")?.Value);

        var seq = doc.Descendants(ns + "InstallExecuteSequence").Single();
        var seqUninstall = seq.Elements(ns + "Custom").Single(e => e.Attribute("Action")?.Value == "MsiUninstallCleanup");
        Assert.Equal("StopServices", seqUninstall.Attribute("After")?.Value);
        Assert.Equal("REMOVE=\"ALL\" AND NOT UPGRADINGPRODUCTCODE", seqUninstall.Attribute("Condition")?.Value);

        var seqMove = seq.Elements(ns + "Custom").Single(e => e.Attribute("Action")?.Value == "MoveAsideExistingBinaries");
        Assert.Equal("InstallFiles", seqMove.Attribute("Before")?.Value);
        Assert.Equal("NOT REMOVE=\"ALL\"", seqMove.Attribute("Condition")?.Value);

        var seqInstall = seq.Elements(ns + "Custom").Single(e => e.Attribute("Action")?.Value == "MsiPostInstall");
        Assert.Equal("InstallServices", seqInstall.Attribute("After")?.Value);
        Assert.Equal("NOT REMOVE=\"ALL\"", seqInstall.Attribute("Condition")?.Value);

        var seqReboot = seq.Element(ns + "ScheduleReboot")!;
        Assert.Equal("MsiPostInstall", seqReboot.Attribute("After")?.Value);
        Assert.Equal("NOT REMOVE=\"ALL\" AND NOT VMMS_IMAGE_PATH", seqReboot.Attribute("Condition")?.Value);
    }

    [Theory]
    [InlineData("0.8.0", "0.8.0")]
    [InlineData("v0.8.0", "0.8.0")]
    [InlineData("V1.2.3+build99", "1.2.3")]
    [InlineData("0.9", "0.9.0")]
    [InlineData("0.8.0.1", "0.8.0.1")]
    [InlineData("0.9.0-preview", "0.8.50001")]
    [InlineData("0.9.0-preview1", "0.8.50002")]
    [InlineData("0.9.0-preview998", "0.8.50999")]
    [InlineData("0.9.0-alpha.2", "0.8.51002")]
    [InlineData("0.9.0-beta1", "0.8.52001")]
    [InlineData("0.9.0-rc1", "0.8.53001")]
    [InlineData("v0.9.0-rc.2", "0.8.53002")]
    [InlineData("0.9.0-rc999", "0.8.53999")]
    [InlineData("1.0.0-rc1", "0.255.53001")]
    public void ConvertToMsiVersionMapsSemVerCleanly(string raw, string expected)
    {
        var actual = RunBuildMsiScript($"ConvertTo-MsiVersion -RawVersion '{raw}'").Trim();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ConvertToMsiVersionPreservesStrictMajorUpgradeOrderAcrossPrereleasesAndGa()
    {
        var ordered = new[]
        {
            "0.8.0",
            "0.8.1",
            "0.9.0-preview1",
            "0.9.0-alpha1",
            "0.9.0-beta1",
            "0.9.0-rc1",
            "0.9.0-rc2",
            "0.9.0",
            "1.0.0-rc1",
            "1.0.0",
        };
        var psList = string.Join(",", ordered.Select(v => $"'{v}'"));
        var msiVersions = RunBuildMsiScript($"@({psList}) | ForEach-Object {{ ConvertTo-MsiVersion -RawVersion $_ }}")
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Version.Parse)
            .ToArray();

        Assert.Equal(ordered.Length, msiVersions.Length);
        for (int i = 1; i < msiVersions.Length; i++)
        {
            Assert.True(msiVersions[i - 1] < msiVersions[i],
                $"Expected {ordered[i - 1]} ({msiVersions[i - 1]}) < {ordered[i]} ({msiVersions[i]})");
        }
    }

    [Theory]
    [InlineData("0.0.0")]
    [InlineData("0.0.0-rc1")]
    [InlineData("0.8.1-rc1")]
    [InlineData("0.8.50000.1")]
    [InlineData("0.9.0-preview999")]
    [InlineData("0.9.0-alpha1000")]
    [InlineData("0.9.0-beta1000")]
    [InlineData("0.9.0-rc1000")]
    [InlineData("256.0.0")]
    [InlineData("0.256.0")]
    [InlineData("0.8.50000")]
    [InlineData("0.8.0-dev1")]
    [InlineData("0.8.0.1-rc1")]
    [InlineData("not-a-version")]
    [InlineData("1")]
    public void ConvertToMsiVersionRejectsInvalidOrOutOfRangeVersions(string raw)
    {
        var outMsg = RunBuildMsiScript($"try {{ ConvertTo-MsiVersion -RawVersion '{raw}'; 'UNEXPECTED_OK' }} catch {{ $_.Exception.Message }}").Trim();
        Assert.NotEqual("UNEXPECTED_OK", outMsg);
    }

    [Fact]
    public void BuildMsiScriptRejectsEmptyManufacturerAndMissingUiBinary()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"vmlab-msi-err-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var dummyExe = Path.Combine(tmp, "vmlab.exe");
            File.WriteAllBytes(dummyExe, [0x4D, 0x5A, 0x90, 0x00]);
            var escExe = dummyExe.Replace("'", "''");
            var escMissing = Path.Combine(tmp, "missing-ui.exe").Replace("'", "''");
            var escOut = Path.Combine(tmp, "out.msi").Replace("'", "''");
            var escStage = Path.Combine(tmp, "stage").Replace("'", "''");
            var escWxs = WxsPath.Replace("'", "''");
            var escRepo = RepoRoot.Replace("'", "''");
            var escScripts = Path.Combine(RepoRoot, "src", "scripts").Replace("'", "''");

            var emptyManErr = RunBuildMsiScript(
                $"try {{ New-MsiPackage -RepoRoot '{escRepo}' -WxsPath '{escWxs}' -ExePath '{escExe}' -SourceScriptsDir '{escScripts}' -Arch x64 -Version '0.8.0' -Manufacturer '   ' -StageDir '{escStage}' -OutMsi '{escOut}'; 'OK' }} catch {{ $_.Exception.Message }}").Trim();
            Assert.Contains("Manufacturer must be non-empty", emptyManErr);

            var missUiErr = RunBuildMsiScript(
                $"try {{ New-MsiPackage -RepoRoot '{escRepo}' -WxsPath '{escWxs}' -ExePath '{escExe}' -UiExePath '{escMissing}' -SourceScriptsDir '{escScripts}' -Arch x64 -Version '0.8.0' -Manufacturer 'Nikola Metulev' -StageDir '{escStage}' -OutMsi '{escOut}'; 'OK' }} catch {{ $_.Exception.Message }}").Trim();
            Assert.Contains("vmlab-ui executable not found", missUiErr);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    static bool IsWixRestored()
    {
        try
        {
            var psi = new ProcessStartInfo("dotnet", "wix --version")
            {
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi)!;
            var errTask = p.StandardError.ReadToEndAsync();
            _ = p.StandardOutput.ReadToEnd();
            _ = errTask.GetAwaiter().GetResult();
            p.WaitForExit(15_000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    [Fact]
    public async Task BuildMsiScriptProducesValidX64AndArm64InstallersWithExpectedTables()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"vmlab-msi-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var dummyExe = Path.Combine(tmp, "vmlab.exe");
            var dummyUi = Path.Combine(tmp, "vmlab-ui.exe");
            File.WriteAllBytes(dummyExe, [0x4D, 0x5A, 0x90, 0x00]);
            File.WriteAllBytes(dummyUi, [0x4D, 0x5A, 0x90, 0x00]);
            var outDir = Path.Combine(tmp, "dist");
            var workDir = Path.Combine(tmp, "work");

            var args = new List<string>
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-File", BuildScriptPath,
                "-Version", "v0.9.0-rc1",
                "-X64Exe", dummyExe,
                "-Arm64Exe", dummyExe,
                "-X64UiExe", dummyUi,
                "-Arm64UiExe", dummyUi,
                "-OutDir", outDir,
                "-WorkDir", workDir,
            };
            if (IsWixRestored())
                args.Add("-SkipToolRestore");

            var psi = new ProcessStartInfo("powershell.exe")
            {
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            psi.Environment.Remove("PSModulePath");
            using var proc = Process.Start(psi)!;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            var stdout = await outTask;
            var stderr = await errTask;
            Assert.True(proc.ExitCode == 0, $"Build-Msi.ps1 failed ({proc.ExitCode}): {stderr}\n{stdout}");

            var x64Msi = Path.Combine(outDir, "vmlab-x64.msi");
            var arm64Msi = Path.Combine(outDir, "vmlab-arm64.msi");
            Assert.True(File.Exists(x64Msi));
            Assert.True(File.Exists(arm64Msi));
            Assert.Empty(Directory.GetFiles(outDir, "*.wixpdb"));

            // Inspect built MSI tables and SummaryInformation(7) via WindowsInstaller COM for both architectures.
            foreach (var (msi, expectedArchPrefix) in new[] { (x64Msi, "x64;"), (arm64Msi, "Arm64;") })
            {
                var escMsi = msi.Replace("'", "''");
                var json = Ps.RunCode($@"
$wi = New-Object -ComObject WindowsInstaller.Installer
$db = $wi.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $wi, @('{escMsi}', 0))
$sumInfo = $db.GetType().InvokeMember('SummaryInformation', 'GetProperty', $null, $db, @(0))
$template = [string]$sumInfo.GetType().InvokeMember('Property', 'GetProperty', $null, $sumInfo, @(7))
function Query-Col([string]$sql) {{
  $view = $db.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $db, @($sql))
  $null = $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null)
  $rows = @()
  while ($true) {{
    $rec = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
    if ($null -eq $rec) {{ break }}
    $rows += [string]$rec.GetType().InvokeMember('StringData', 'GetProperty', $null, $rec, @(1))
  }}
  $null = $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null)
  return $rows
}}
function Query-Map([string]$sql) {{
  $view = $db.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $db, @($sql))
  $null = $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null)
  $map = @{{}}
  while ($true) {{
    $rec = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
    if ($null -eq $rec) {{ break }}
    $k = [string]$rec.GetType().InvokeMember('StringData', 'GetProperty', $null, $rec, @(1))
    $v = [string]$rec.GetType().InvokeMember('StringData', 'GetProperty', $null, $rec, @(2))
    $map[$k] = $v
  }}
  $null = $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null)
  return $map
}}
@{{
  template = $template
  productVersion = @(Query-Col ""SELECT Value FROM Property WHERE Property='ProductVersion'"")[0]
  upgradeCode = @(Query-Col ""SELECT Value FROM Property WHERE Property='UpgradeCode'"")[0]
  services = @(Query-Col 'SELECT Name FROM ServiceInstall')
  launchConditions = @(Query-Col 'SELECT Condition FROM LaunchCondition')
  envNames = @(Query-Col 'SELECT Name FROM Environment')
  caTargets = Query-Map 'SELECT Action, Target FROM CustomAction'
  execSeq = Query-Map 'SELECT Action, Sequence FROM InstallExecuteSequence'
  files = @(Query-Col 'SELECT FileName FROM File')
}} | ConvertTo-Json -Depth 4 -Compress");
                var info = JsonNode.Parse(json)!.AsObject();
                Assert.StartsWith(expectedArchPrefix, info["template"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
                Assert.Equal("0.8.53001", info["productVersion"]!.GetValue<string>());
                Assert.Equal("{7E93899B-82A1-4E53-9F9E-464212C75C16}", info["upgradeCode"]!.GetValue<string>());
                Assert.Contains("vmlab", info["services"]!.AsArray().Select(n => n!.GetValue<string>()));
                Assert.Contains(info["launchConditions"]!.AsArray().Select(n => n!.GetValue<string>()), c => c.Contains("WIN_EDITION_ID"));
                Assert.Contains("=-*PATH", info["envNames"]!.AsArray().Select(n => n!.GetValue<string>()));

                var caTargets = info["caTargets"]!.AsObject();
                Assert.Contains("--msi-postinstall", caTargets["MsiPostInstall"]!.GetValue<string>());
                Assert.Contains("--is-upgrade=[VMLAB_IS_UPGRADE]", caTargets["MsiPostInstall"]!.GetValue<string>());
                Assert.Equal("setup --msi-uninstall", caTargets["MsiUninstallCleanup"]!.GetValue<string>());
                Assert.Contains("vmlab.exe", caTargets["MoveAsideExistingBinaries"]!.GetValue<string>());

                var seq = info["execSeq"]!.AsObject();
                int SeqOf(string name) => int.Parse(seq[name]!.GetValue<string>());
                Assert.True(SeqOf("StopServices") < SeqOf("MsiUninstallCleanup"));
                Assert.True(SeqOf("MoveAsideExistingBinaries") < SeqOf("InstallFiles"));
                Assert.True(SeqOf("InstallServices") < SeqOf("MsiPostInstall"));
                Assert.True(SeqOf("MsiPostInstall") < SeqOf("ScheduleReboot"));

                var files = info["files"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
                Assert.Contains(files, f => f.EndsWith("vmlab.exe", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(files, f => f.EndsWith("vmlab-ui.exe", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(files, f => f.EndsWith("vmlab-core.ps1", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(files, f => f.EndsWith("guest-helper.ps1", StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SetupParseArgsAndProgramMsiGuardRejectAdversarialPropertyInjection()
    {
        var post = Setup.ParseArgs([
            "--msi-postinstall",
            "--user-sid=S-1-5-21-1-2-3-1001",
            "--user=",
            "--standby=off",
            "--installer-sid=S-1-5-21-9-8-7-1002",
            "--is-upgrade=1",
            "--ui-level=2",
        ]);
        Assert.True(post.MsiPostInstall);
        Assert.False(post.MsiUninstall);
        Assert.Equal("S-1-5-21-1-2-3-1001", post.UserSid);
        Assert.Null(post.User);
        Assert.False(post.Standby);
        Assert.Equal("S-1-5-21-9-8-7-1002", post.MsiInstallerSid);
        Assert.True(post.MsiIsUpgrade);
        Assert.Equal(2, post.MsiUiLevel);

        var postEmpty = Setup.ParseArgs([
            "--msi-postinstall", "--user-sid=", "--user=", "--standby=",
            "--installer-sid=", "--is-upgrade=", "--ui-level=",
        ]);
        Assert.True(postEmpty.MsiPostInstall);
        Assert.Null(postEmpty.UserSid);
        Assert.Null(postEmpty.User);
        Assert.Null(postEmpty.Standby);
        Assert.Null(postEmpty.MsiInstallerSid);
        Assert.False(postEmpty.MsiIsUpgrade);
        Assert.Null(postEmpty.MsiUiLevel);

        var postSpacedUser = Setup.ParseArgs([
            "--msi-postinstall", "--user-sid=", "--user=CONTOSO\\Jane Doe", "--standby=on",
            "--installer-sid=", "--is-upgrade=0", "--ui-level=5",
        ]);
        Assert.Equal(@"CONTOSO\Jane Doe", postSpacedUser.User);
        Assert.True(postSpacedUser.Standby);
        Assert.Equal(5, postSpacedUser.MsiUiLevel);

        var uninst = Setup.ParseArgs(["--msi-uninstall"]);
        Assert.True(uninst.MsiUninstall);
        Assert.False(uninst.MsiPostInstall);

        // M1: Program.IsMsiSetupAction ensures injected '--help' cannot bypass MsiPostInstall.
        Assert.True(Program.IsMsiSetupAction(["setup", "--msi-postinstall", "--user-sid=", "--user=alice", "--help"]));
        Assert.True(Program.IsMsiSetupAction(["setup", "--msi-uninstall", "--help"]));
        Assert.False(Program.IsMsiSetupAction(["setup", "--help"]));

        // M1/M8: Reject extra args, missing args, embedded quotes, control chars, trailing backslashes, invalid standby/upgrade/ui-level, and legacy --packaged.
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-postinstall", "--msi-uninstall"]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-uninstall", "--extra"]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-postinstall", "--user-sid=", "--user=alice", "--help", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-postinstall", "--user-sid=", "--user=CORP\\alice\\", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-postinstall", "--user-sid=", "--user=CORP\\a\"b", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-postinstall", "--user-sid=", "--user=-flag", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-postinstall", "--user-sid=", "--user=a\nb", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-postinstall", "--user-sid=", "--user=", "--standby=maybe", "--installer-sid=", "--is-upgrade=", "--ui-level="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-postinstall", "--user-sid=", "--user=", "--standby=", "--installer-sid=", "--is-upgrade=yes", "--ui-level="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-postinstall", "--user-sid=", "--user=", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level=abc"]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--packaged"]));
    }

    [Fact]
    public void ResolveMsiTargetSidEnforcesUserOnlySidsAndPreventsBystanderEnrollment()
    {
        const string explicitUserSid = "S-1-5-21-1-2-3-1001";
        const string propSid = "S-1-12-1-10-20-30-40";
        const string installerSid = "S-1-5-21-4-5-6-1003";
        const string consoleSid = "S-1-5-21-9-8-7-1002";

        // Explicit --user beats --user-sid, installerSid, and console fallback (even on upgrade).
        Assert.Equal(explicitUserSid, Setup.ResolveMsiTargetSid(@"CORP\alice", propSid, installerSid, isUpgrade: true, hasExistingAllowedSids: true, uiLevel: 2, _ => explicitUserSid, () => consoleSid));
        // --user-sid beats installerSid and console fallback.
        Assert.Equal(propSid, Setup.ResolveMsiTargetSid(null, propSid, installerSid, isUpgrade: true, hasExistingAllowedSids: true, uiLevel: 2, _ => throw new Exception(), () => consoleSid));

        // H1: Upgrades, repairs, and existing non-empty AllowedSids NEVER enroll installerSid or console bystander.
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, installerSid, isUpgrade: true, hasExistingAllowedSids: false, uiLevel: 5, _ => throw new Exception(), () => consoleSid));
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, installerSid, isUpgrade: false, hasExistingAllowedSids: true, uiLevel: 5, _ => throw new Exception(), () => consoleSid));

        // Fresh install prefers MSI [UserSID] (installerSid) over console session (e.g. Admin A over RDP with User B on console).
        Assert.Equal(installerSid, Setup.ResolveMsiTargetSid(null, null, installerSid, isUpgrade: false, hasExistingAllowedSids: false, uiLevel: 2, _ => throw new Exception(), () => consoleSid));

        // Silent LocalSystem install (UILevel == 2, installerSid == S-1-5-18) does NOT enroll console bystander.
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, "S-1-5-18", isUpgrade: false, hasExistingAllowedSids: false, uiLevel: 2, _ => throw new Exception(), () => consoleSid));

        // Fresh interactive UI install (UILevel >= 3) falls back to active console SID when installerSid is S-1-5-18.
        Assert.Equal(consoleSid, Setup.ResolveMsiTargetSid(null, null, "S-1-5-18", isUpgrade: false, hasExistingAllowedSids: false, uiLevel: 5, _ => throw new Exception(), () => consoleSid));

        // M2: Rejects Everyone, Authenticated Users, Users, LocalSystem, service SIDs, and domain group RIDs (512-999).
        foreach (var badSid in new[] { "S-1-1-0", "S-1-5-11", "S-1-5-32-545", "S-1-5-18", "S-1-5-19", "S-1-5-20", "S-1-5-21-1-2-3-512", "S-1-5-21-1-2-3-513", "S-1-5-21-1-2-3-999", "not-a-sid" })
        {
            Assert.False(Setup.IsAllowedUserSid(badSid));
            Assert.Throws<ArgumentException>(() => Setup.ResolveMsiTargetSid(null, badSid, null, false, false, 5, _ => "", () => consoleSid));
            Assert.Throws<ArgumentException>(() => Setup.ResolveMsiTargetSid("Everyone", null, null, false, false, 5, _ => badSid, () => consoleSid));
        }

        // Accepts built-in admin RID 500, user RID >= 1000, and 4-subauthority Entra ID SIDs.
        Assert.True(Setup.IsAllowedUserSid("S-1-5-21-1-2-3-500"));
        Assert.True(Setup.IsAllowedUserSid("S-1-5-21-1-2-3-1000"));
        Assert.True(Setup.IsAllowedUserSid("S-1-12-1-1-2-3-4"));

        // MergeAllowedSids with null targetSid preserves existing SIDs unchanged.
        Assert.Equal([explicitUserSid], Setup.MergeAllowedSids([explicitUserSid], null));
    }

    sealed class DummyLease : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    static Setup.MsiPostInstallOps DefaultPostInstallOps(List<string> logs) => new(
        IsAdmin: () => true,
        AcquireSetupMutex: () => new DummyLease(),
        AssertDataDirTrusted: () => { },
        IsWindowsHome: () => false,
        LoadExistingAllowedSids: () => [],
        TranslateAccount: _ => "S-1-5-21-1-2-3-1001",
        GetActiveConsoleUserSid: () => "S-1-5-21-1-2-3-1002",
        ServiceExists: _ => true,
        RepairInterruptedResets: () => { },
        SecureData: _ => { },
        SweepTemps: () => { },
        UpdateConfig: (_, _) => true,
        DeduplicateMachinePath: () => { },
        RemoveLegacyMsix: _ => { },
        ConfigureServiceFailureActions: () => { },
        EnableHyperVFeature: () => 3010,
        ProbeHyperVHost: () => (true, true),
        RemoveStandbyVms: () => { },
        IsServiceRunning: () => false,
        StartService: () => { },
        WaitForRunning: () => true,
        PingServiceVersion: () => "0.8.0",
        NotifyRunningService: (_, _, _) => { },
        Log: logs.Add,
        ExpectedVersion: "0.8.0");

    [Fact]
    public void MsiPostInstallEnforcesTrustHomeDismHyperVServicePingAndBystanderProtection()
    {
        var baseOpts = Setup.ParseArgs([
            "--msi-postinstall", "--user-sid=", "--user=", "--standby=",
            "--installer-sid=S-1-5-21-1-2-3-1001", "--is-upgrade=0", "--ui-level=5",
        ]);

        // 1. Happy path with Hyper-V running: secures data, updates config, dedups PATH, cleans legacy MSIX, starts & pings service.
        var logs = new List<string>();
        string? configuredSid = null;
        bool dedupCalled = false, msixCalled = false, started = false, notified = false;
        var okOps = DefaultPostInstallOps(logs) with
        {
            UpdateConfig = (sid, _) => { configuredSid = sid; return true; },
            DeduplicateMachinePath = () => dedupCalled = true,
            RemoveLegacyMsix = _ => msixCalled = true,
            StartService = () => started = true,
            NotifyRunningService = (sid, _, _) => { Assert.Equal("S-1-5-21-1-2-3-1001", sid); notified = true; },
        };
        Assert.Equal(0, Setup.MsiPostInstall(baseOpts, okOps));
        Assert.Equal("S-1-5-21-1-2-3-1001", configuredSid);
        Assert.True(dedupCalled && msixCalled && started && notified);

        // 2. Untrusted data dir aborts BEFORE touching config or logs.
        var untrustedLogs = new List<string>();
        bool configTouched = false;
        var untrustedOps = DefaultPostInstallOps(untrustedLogs) with
        {
            AssertDataDirTrusted = () => throw new InvalidOperationException("untrusted data dir"),
            UpdateConfig = (_, _) => { configTouched = true; return true; },
        };
        Assert.Throws<InvalidOperationException>(() => Setup.MsiPostInstall(baseOpts, untrustedOps));
        Assert.False(configTouched);
        Assert.Empty(untrustedLogs);

        // 3. Windows Home throws (H3).
        Assert.Throws<InvalidOperationException>(() =>
            Setup.MsiPostInstall(baseOpts, DefaultPostInstallOps([]) with { IsWindowsHome = () => true }));

        // 4. vmms absent + DISM 3010 succeeds (ScheduleReboot in MSI returns 3010); DISM failure throws (H3).
        var dismOkLogs = new List<string>();
        Assert.Equal(0, Setup.MsiPostInstall(baseOpts, DefaultPostInstallOps(dismOkLogs) with
        {
            ServiceExists = n => n != "vmms",
            EnableHyperVFeature = () => 3010,
        }));
        Assert.Contains(dismOkLogs, l => l.Contains("dism.exe exited with code 3010"));

        var dismFailLogs = new List<string>();
        Assert.Throws<InvalidOperationException>(() => Setup.MsiPostInstall(baseOpts, DefaultPostInstallOps(dismFailLogs) with
        {
            ServiceExists = n => n != "vmms",
            EnableHyperVFeature = () => 50,
        }));
        Assert.Contains(dismFailLogs, l => l.StartsWith("ERROR:", StringComparison.Ordinal));

        // 5. Hypervisor off, Default Switch missing, service fails to start, ping null, ping wrong version all throw & log ERROR (H3).
        foreach (var mutate in new Func<Setup.MsiPostInstallOps, Setup.MsiPostInstallOps>[]
        {
            o => o with { ProbeHyperVHost = () => (false, true) },
            o => o with { ProbeHyperVHost = () => (true, false) },
            o => o with { WaitForRunning = () => false },
            o => o with { PingServiceVersion = () => null },
            o => o with { PingServiceVersion = () => "0.7.0" },
        })
        {
            var errLogs = new List<string>();
            Assert.Throws<InvalidOperationException>(() => Setup.MsiPostInstall(baseOpts, mutate(DefaultPostInstallOps(errLogs))));
            Assert.Contains(errLogs, l => l.StartsWith("ERROR:", StringComparison.Ordinal));
        }

        // 6. Upgrade / existing AllowedSids does not enroll console bystander (H1).
        string? upgradeSid = "sentinel";
        var upgOpts = Setup.ParseArgs([
            "--msi-postinstall", "--user-sid=", "--user=", "--standby=",
            "--installer-sid=", "--is-upgrade=1", "--ui-level=2",
        ]);
        Assert.Equal(0, Setup.MsiPostInstall(upgOpts, DefaultPostInstallOps([]) with
        {
            LoadExistingAllowedSids = () => ["S-1-5-21-1-2-3-1001"],
            UpdateConfig = (sid, _) => { upgradeSid = sid; return true; },
        }));
        Assert.Null(upgradeSid);
    }

    static Setup.MsiUninstallOps DefaultUninstallOps(List<string> calls) => new(
        IsAdmin: () => true,
        TryAcquireSetupMutex: () => new DummyLease(),
        DataDirExists: () => true,
        AssertDataDirTrusted: () => calls.Add("trust"),
        ServiceExists: _ => true,
        RepairInterruptedResetsFailClosed: () => calls.Add("repair"),
        RemoveStandbyVms: () => calls.Add("standby"),
        RemoveCreatingVms: () => calls.Add("creating"),
        RunUninstallBuildCleanup: () => calls.Add("build-cleanup"),
        ListUserVms: () => [],
        DeleteCloneFiles: () => calls.Add("clones"),
        SweepOrphanTemps: () => calls.Add("orphan-temps"),
        ClearEvalCache: () => calls.Add("eval-cache"),
        CleanTmpDirContents: () => calls.Add("tmp"),
        SweepProgramTemps: () => calls.Add("prog-temps"));

    [Fact]
    public void MsiUninstallCleanupFailsClosedOnMutexContentionUntrustedDirMissingVmmsUnresolvedResetsAndUserVms()
    {
        // 1. Mutex contention (H2): skips ALL destructive cleanup immediately.
        var mtxCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(DefaultUninstallOps(mtxCalls) with { TryAcquireSetupMutex = () => null }));
        Assert.Empty(mtxCalls);

        // 2. Untrusted data dir: skips ALL data cleanup.
        var untrustedCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(DefaultUninstallOps(untrustedCalls) with
        {
            AssertDataDirTrusted = () => throw new InvalidOperationException("junction"),
        }));
        Assert.DoesNotContain("standby", untrustedCalls);
        Assert.DoesNotContain("clones", untrustedCalls);
        Assert.DoesNotContain("tmp", untrustedCalls);

        // 3. vmms absent (C1): NEVER deletes clones\*!
        var noVmmsCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(DefaultUninstallOps(noVmmsCalls) with { ServiceExists = _ => false }));
        Assert.DoesNotContain("standby", noVmmsCalls);
        Assert.DoesNotContain("clones", noVmmsCalls);
        Assert.Contains("tmp", noVmmsCalls);
        Assert.Contains("prog-temps", noVmmsCalls);

        // 4. Unresolved reset-*.notes journal (C1): aborts standby VM removal AND clone deletion!
        var resetCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(DefaultUninstallOps(resetCalls) with
        {
            RepairInterruptedResetsFailClosed = () => throw new InvalidOperationException("unresolved reset journal"),
        }));
        Assert.DoesNotContain("standby", resetCalls);
        Assert.DoesNotContain("clones", resetCalls);

        // 5. User VMs present or ListUserVms throws (C1): preserves clones\*.
        var userVmCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(DefaultUninstallOps(userVmCalls) with
        {
            ListUserVms = () => [(Guid.NewGuid(), "my-vm")],
        }));
        Assert.Contains("standby", userVmCalls);
        Assert.DoesNotContain("clones", userVmCalls);

        var enumFailCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(DefaultUninstallOps(enumFailCalls) with
        {
            ListUserVms = () => throw new InvalidOperationException("Get-VM failed"),
        }));
        Assert.DoesNotContain("clones", enumFailCalls);

        // 6. Clean zero-VM uninstall: removes standby/creating/build VMs, clones\, tmp\, and program temps.
        var cleanCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(DefaultUninstallOps(cleanCalls)));
        Assert.Contains("repair", cleanCalls);
        Assert.Contains("standby", cleanCalls);
        Assert.Contains("creating", cleanCalls);
        Assert.Contains("build-cleanup", cleanCalls);
        Assert.Contains("clones", cleanCalls);
        Assert.Contains("tmp", cleanCalls);
        Assert.Contains("prog-temps", cleanCalls);
    }

    [Fact]
    public void AppendMsiLogRejectsJunctionLogsDirAndLegacyMsixScriptParsesCleanly()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"vmlab-msilog-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(tmp, "data");
        var victimDir = Path.Combine(tmp, "victim");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(victimDir);
        var junctionLogs = Path.Combine(dataDir, "logs");
        try
        {
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionLogs}\" \"{victimDir}\"") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                mk.WaitForExit(10_000);
                Assert.Equal(0, mk.ExitCode);
            }
            Setup.AppendMsiLog("should-not-write", dataDir);
            Assert.False(File.Exists(Path.Combine(victimDir, "msi-setup.log")));
            Directory.Delete(junctionLogs, false);

            // Real logs dir writes cleanly.
            Directory.CreateDirectory(junctionLogs);
            Setup.AppendMsiLog("hello-msi", dataDir);
            Assert.Contains("hello-msi", File.ReadAllText(Path.Combine(junctionLogs, "msi-setup.log")));

            // LegacyMsixCleanupScript parses with 0 PowerShell AST errors.
            var escaped = Setup.LegacyMsixCleanupScript.Replace("'", "''");
            var errCount = Ps.RunCode($"$e=$null; $null=[Management.Automation.Language.Parser]::ParseInput('{escaped}',[ref]$null,[ref]$e); $e.Count").Trim();
            Assert.Equal("0", errCount);
        }
        finally
        {
            if (Directory.Exists(junctionLogs)) try { Directory.Delete(junctionLogs, false); } catch { }
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void ElevationAndUninstallHelpersProduceCleanNonMsixMessages()
    {
        Assert.Equal(["setup", "--standby", "off", "--user-sid", "S-1-5-21-1-2-3-1001"],
            Setup.BuildInstallElevateArgs(["--standby", "off"], "S-1-5-21-1-2-3-1001"));
        Assert.Equal(["uninstall", "--force"], Setup.BuildUninstallElevateArgs(["--force"]));

        var canceled = Setup.FormatElevationError(new Win32Exception(1223), "setup");
        Assert.Equal("administrator permission is needed for setup", canceled.Message);

        var kept = Setup.UninstallMessage(purge: false);
        Assert.Contains("base image is kept", kept);
        Assert.DoesNotContain("Installed Apps", kept);

        var purged = Setup.UninstallMessage(purge: true);
        Assert.Contains("including the base image", purged);
    }
}
