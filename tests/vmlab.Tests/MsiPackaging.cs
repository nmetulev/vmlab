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

        var arpNoRepair = pkg.Elements(ns + "Property").Single(p => p.Attribute("Id")?.Value == "ARPNOREPAIR");
        Assert.Equal("yes", arpNoRepair.Attribute("Value")?.Value);

        var secureProps = pkg.Elements(ns + "Property")
            .Where(p => p.Attribute("Secure")?.Value == "yes")
            .Select(p => p.Attribute("Id")?.Value)
            .ToHashSet();
        Assert.Contains("VMLAB_USER_SID", secureProps);
        Assert.Contains("VMLAB_USER", secureProps);
        Assert.Contains("VMLAB_STANDBY", secureProps);
        Assert.Contains("VMLAB_PURGE", secureProps);
        Assert.Contains("VMLAB_INSTALLER_SID", secureProps);
        Assert.Contains("VMLAB_IS_UPGRADE", secureProps);
        Assert.Contains("VMLAB_IS_REINSTALL", secureProps);

        var setInstallerSid = pkg.Elements(ns + "SetProperty").Single(e => e.Attribute("Id")?.Value == "VMLAB_INSTALLER_SID");
        Assert.Contains("NOT VMLAB_INSTALLER_SID", setInstallerSid.Attribute("Condition")?.Value);
        Assert.Contains("NOT Installed", setInstallerSid.Attribute("Condition")?.Value);

        var setIsUpgrade = pkg.Elements(ns + "SetProperty").Single(e => e.Attribute("Id")?.Value == "VMLAB_IS_UPGRADE");
        Assert.Contains("OR Installed", setIsUpgrade.Attribute("Condition")?.Value);

        var setReinstall = pkg.Elements(ns + "SetProperty").Single(e => e.Attribute("Id")?.Value == "VMLAB_IS_REINSTALL");
        Assert.Equal("REINSTALL", setReinstall.Attribute("Condition")?.Value);

        // C1 + M6: Every unversioned script in src\scripts\ AND vmlab-ui.exe are bound to VmlabExe via CompanionFile="VmlabExe".
        var scriptFilesOnDisk = Directory.GetFiles(Path.Combine(RepoRoot, "src", "scripts"))
            .Select(Path.GetFileName)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var scriptsComponent = doc.Descendants(ns + "Component").Single(c => c.Attribute("Id")?.Value == "VmlabScriptsComponent");
        var companionScriptFiles = scriptsComponent.Elements(ns + "File")
            .Where(f => f.Attribute("CompanionFile")?.Value == "VmlabExe")
            .ToArray();
        Assert.All(companionScriptFiles, f => Assert.Equal("no", f.Attribute("KeyPath")?.Value));
        var companionNames = companionScriptFiles
            .Select(f => Path.GetFileName(f.Attribute("Source")!.Value))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.Equal(scriptFilesOnDisk, companionNames);

        var uiComponent = doc.Descendants(ns + "Component").Single(c => c.Attribute("Id")?.Value == "VmlabUiComponent");
        var uiFile = uiComponent.Element(ns + "File")!;
        Assert.Equal("VmlabExe", uiFile.Attribute("CompanionFile")?.Value);
        Assert.Equal("no", uiFile.Attribute("KeyPath")?.Value);
        var uiReg = uiComponent.Element(ns + "RegistryValue")!;
        Assert.Equal("UiInstalled", uiReg.Attribute("Name")?.Value);
        Assert.Equal("yes", uiReg.Attribute("KeyPath")?.Value);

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

        var rollbackMove = doc.Descendants(ns + "CustomAction").Single(e => e.Attribute("Id")?.Value == "RollbackMoveAsideExistingBinaries");
        Assert.Equal("rollback", rollbackMove.Attribute("Execute")?.Value);
        Assert.Equal("no", rollbackMove.Attribute("Impersonate")?.Value);
        Assert.Equal("ignore", rollbackMove.Attribute("Return")?.Value);

        var moveAside = doc.Descendants(ns + "CustomAction").Single(e => e.Attribute("Id")?.Value == "MoveAsideExistingBinaries");
        Assert.Equal("deferred", moveAside.Attribute("Execute")?.Value);
        Assert.Equal("no", moveAside.Attribute("Impersonate")?.Value);
        Assert.Equal("ignore", moveAside.Attribute("Return")?.Value);

        var commitCleanup = doc.Descendants(ns + "CustomAction").Single(e => e.Attribute("Id")?.Value == "CommitCleanupOldBinaries");
        Assert.Equal("commit", commitCleanup.Attribute("Execute")?.Value);
        Assert.Equal("no", commitCleanup.Attribute("Impersonate")?.Value);
        Assert.Equal("ignore", commitCleanup.Attribute("Return")?.Value);

        var postInstall = doc.Descendants(ns + "CustomAction").Single(e => e.Attribute("Id")?.Value == "MsiPostInstall");
        Assert.Equal("deferred", postInstall.Attribute("Execute")?.Value);
        Assert.Equal("no", postInstall.Attribute("Impersonate")?.Value);
        Assert.Equal("check", postInstall.Attribute("Return")?.Value);
        Assert.Contains("--msi-postinstall", postInstall.Attribute("ExeCommand")?.Value);
        Assert.Contains("--installer-sid=[VMLAB_INSTALLER_SID]", postInstall.Attribute("ExeCommand")?.Value);
        Assert.Contains("--is-upgrade=[VMLAB_IS_UPGRADE]", postInstall.Attribute("ExeCommand")?.Value);
        Assert.Contains("--ui-level=[UILevel]", postInstall.Attribute("ExeCommand")?.Value);
        Assert.Contains("--is-reinstall=[VMLAB_IS_REINSTALL]", postInstall.Attribute("ExeCommand")?.Value);

        var uninstallCleanup = doc.Descendants(ns + "CustomAction").Single(e => e.Attribute("Id")?.Value == "MsiUninstallCleanup");
        Assert.Equal("deferred", uninstallCleanup.Attribute("Execute")?.Value);
        Assert.Equal("no", uninstallCleanup.Attribute("Impersonate")?.Value);
        Assert.Equal("ignore", uninstallCleanup.Attribute("Return")?.Value);
        Assert.Equal("setup --msi-uninstall \"--purge=[VMLAB_PURGE]\"", uninstallCleanup.Attribute("ExeCommand")?.Value);

        var seq = doc.Descendants(ns + "InstallExecuteSequence").Single();
        var seqUninstall = seq.Elements(ns + "Custom").Single(e => e.Attribute("Action")?.Value == "MsiUninstallCleanup");
        Assert.Equal("StopServices", seqUninstall.Attribute("After")?.Value);
        Assert.Equal("REMOVE=\"ALL\" AND NOT UPGRADINGPRODUCTCODE", seqUninstall.Attribute("Condition")?.Value);

        var seqRollbackMove = seq.Elements(ns + "Custom").Single(e => e.Attribute("Action")?.Value == "RollbackMoveAsideExistingBinaries");
        Assert.Equal("MoveAsideExistingBinaries", seqRollbackMove.Attribute("Before")?.Value);
        Assert.Equal("NOT Installed AND NOT REMOVE=\"ALL\"", seqRollbackMove.Attribute("Condition")?.Value);

        var seqMove = seq.Elements(ns + "Custom").Single(e => e.Attribute("Action")?.Value == "MoveAsideExistingBinaries");
        Assert.Equal("InstallFiles", seqMove.Attribute("Before")?.Value);
        Assert.Equal("NOT Installed AND NOT REMOVE=\"ALL\"", seqMove.Attribute("Condition")?.Value);

        var seqInstall = seq.Elements(ns + "Custom").Single(e => e.Attribute("Action")?.Value == "MsiPostInstall");
        Assert.Equal("InstallServices", seqInstall.Attribute("After")?.Value);
        Assert.Equal("NOT REMOVE=\"ALL\"", seqInstall.Attribute("Condition")?.Value);

        var seqCommit = seq.Elements(ns + "Custom").Single(e => e.Attribute("Action")?.Value == "CommitCleanupOldBinaries");
        Assert.Equal("MsiPostInstall", seqCommit.Attribute("After")?.Value);
        Assert.Equal("NOT REMOVE=\"ALL\"", seqCommit.Attribute("Condition")?.Value);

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
  fileVersions = Query-Map 'SELECT File, Version FROM File'
  files = @(Query-Col 'SELECT FileName FROM File')
}} | ConvertTo-Json -Depth 4 -Compress");
                var info = JsonNode.Parse(json)!.AsObject();
                Assert.StartsWith(expectedArchPrefix, info["template"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
                Assert.Equal("0.8.53001", info["productVersion"]!.GetValue<string>());
                Assert.Equal("{7E93899B-82A1-4E53-9F9E-464212C75C16}", info["upgradeCode"]!.GetValue<string>());
                Assert.Contains("vmlab", info["services"]!.AsArray().Select(n => n!.GetValue<string>()));
                Assert.Contains(info["launchConditions"]!.AsArray().Select(n => n!.GetValue<string>()), c => c.Contains("WIN_EDITION_ID"));
                Assert.Contains("=-*PATH", info["envNames"]!.AsArray().Select(n => n!.GetValue<string>()));

                var fileVersions = info["fileVersions"]!.AsObject();
                Assert.Equal("VmlabExe", fileVersions["ScriptVmlabCore"]!.GetValue<string>());
                Assert.Equal("VmlabExe", fileVersions["ScriptUnattend"]!.GetValue<string>());
                Assert.Equal("VmlabExe", fileVersions["VmlabUiExe"]!.GetValue<string>());

                var caTargets = info["caTargets"]!.AsObject();
                Assert.Contains("--msi-postinstall", caTargets["MsiPostInstall"]!.GetValue<string>());
                Assert.Contains("--is-upgrade=[VMLAB_IS_UPGRADE]", caTargets["MsiPostInstall"]!.GetValue<string>());
                Assert.Contains("--is-reinstall=[VMLAB_IS_REINSTALL]", caTargets["MsiPostInstall"]!.GetValue<string>());
                Assert.Equal("setup --msi-uninstall \"--purge=[VMLAB_PURGE]\"", caTargets["MsiUninstallCleanup"]!.GetValue<string>());
                Assert.Contains("vmlab.exe", caTargets["MoveAsideExistingBinaries"]!.GetValue<string>());
                Assert.Contains(@"scripts\vmlab-ui.exe", caTargets["MoveAsideExistingBinaries"]!.GetValue<string>());
                Assert.Contains("vmlab.exe.[ProductCode].old", caTargets["RollbackMoveAsideExistingBinaries"]!.GetValue<string>());
                Assert.Contains(@"scripts\vmlab-ui.exe.[ProductCode].old", caTargets["RollbackMoveAsideExistingBinaries"]!.GetValue<string>());
                Assert.Contains("vmlab.exe.*.old", caTargets["CommitCleanupOldBinaries"]!.GetValue<string>());

                var seq = info["execSeq"]!.AsObject();
                int SeqOf(string name) => int.Parse(seq[name]!.GetValue<string>());
                Assert.True(SeqOf("StopServices") < SeqOf("MsiUninstallCleanup"));
                Assert.True(SeqOf("RollbackMoveAsideExistingBinaries") < SeqOf("MoveAsideExistingBinaries"));
                Assert.True(SeqOf("MoveAsideExistingBinaries") < SeqOf("InstallFiles"));
                Assert.True(SeqOf("InstallServices") < SeqOf("MsiPostInstall"));
                Assert.True(SeqOf("MsiPostInstall") < SeqOf("CommitCleanupOldBinaries"));
                Assert.True(SeqOf("MsiPostInstall") < SeqOf("ScheduleReboot"));

                // C1 + M5 + M6: Execute MoveAsideExistingBinaries, RollbackMoveAsideExistingBinaries, and
                // CommitCleanupOldBinaries against a spaced temp directory with an open handle inside scripts\.
                if (expectedArchPrefix == "x64;")
                {
                    var spacedInstall = Path.Combine(tmp, "Program Files Test", "vmlab") + "\\";
                    var fakeProductCode = "{11111111-2222-3333-4444-555555555555}";
                    Directory.CreateDirectory(Path.Combine(spacedInstall, "scripts"));
                    File.WriteAllText(Path.Combine(spacedInstall, "vmlab.exe"), "old-exe");
                    File.WriteAllText(Path.Combine(spacedInstall, "scripts", "vmlab-core.ps1"), "old-modified-script");
                    File.WriteAllText(Path.Combine(spacedInstall, "scripts", "vmlab-ui.exe"), "old-ui");

                    string ExpandCmd(string raw) => raw
                        .Replace("[INSTALLFOLDER]", spacedInstall)
                        .Replace("[ProductCode]", fakeProductCode);

                    static void RunCmd(string fullCmd)
                    {
                        var argsStr = fullCmd.StartsWith("cmd.exe ", StringComparison.OrdinalIgnoreCase)
                            ? fullCmd["cmd.exe ".Length..]
                            : fullCmd;
                        using var p = Process.Start(new ProcessStartInfo("cmd.exe", argsStr) { UseShellExecute = false, CreateNoWindow = true })!;
                        p.WaitForExit(15_000);
                        Assert.Equal(0, p.ExitCode);
                    }

                    // Keep an open file handle inside scripts\ while MoveAsideExistingBinaries runs (M6).
                    using (var openScript = File.Open(Path.Combine(spacedInstall, "scripts", "vmlab-core.ps1"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        RunCmd(ExpandCmd(caTargets["MoveAsideExistingBinaries"]!.GetValue<string>()));
                        Assert.False(File.Exists(Path.Combine(spacedInstall, "vmlab.exe")));
                        Assert.False(File.Exists(Path.Combine(spacedInstall, "scripts", "vmlab-ui.exe")));
                        Assert.True(File.Exists(Path.Combine(spacedInstall, "scripts", "vmlab-core.ps1")));
                        Assert.Equal("old-exe", File.ReadAllText(Path.Combine(spacedInstall, $"vmlab.exe.{fakeProductCode}.old")));
                        Assert.Equal("old-ui", File.ReadAllText(Path.Combine(spacedInstall, "scripts", $"vmlab-ui.exe.{fakeProductCode}.old")));

                        // Simulate partial InstallFiles before rollback, then execute RollbackMoveAsideExistingBinaries.
                        File.WriteAllText(Path.Combine(spacedInstall, "vmlab.exe"), "partial-new-exe");
                        File.WriteAllText(Path.Combine(spacedInstall, "scripts", "vmlab-ui.exe"), "partial-new-ui");

                        RunCmd(ExpandCmd(caTargets["RollbackMoveAsideExistingBinaries"]!.GetValue<string>()));
                        Assert.Equal("old-exe", File.ReadAllText(Path.Combine(spacedInstall, "vmlab.exe")));
                        Assert.Equal("old-ui", File.ReadAllText(Path.Combine(spacedInstall, "scripts", "vmlab-ui.exe")));
                        Assert.False(File.Exists(Path.Combine(spacedInstall, $"vmlab.exe.{fakeProductCode}.old")));
                        Assert.False(File.Exists(Path.Combine(spacedInstall, "scripts", $"vmlab-ui.exe.{fakeProductCode}.old")));

                        // Move aside again, write new files, and verify CommitCleanupOldBinaries deletes *.old backups (M5).
                        RunCmd(ExpandCmd(caTargets["MoveAsideExistingBinaries"]!.GetValue<string>()));
                        File.WriteAllText(Path.Combine(spacedInstall, "vmlab.exe"), "new-exe");
                        File.WriteAllText(Path.Combine(spacedInstall, "scripts", "vmlab-ui.exe"), "new-ui");
                        RunCmd(ExpandCmd(caTargets["CommitCleanupOldBinaries"]!.GetValue<string>()));
                        Assert.Equal("new-exe", File.ReadAllText(Path.Combine(spacedInstall, "vmlab.exe")));
                        Assert.Equal("new-ui", File.ReadAllText(Path.Combine(spacedInstall, "scripts", "vmlab-ui.exe")));
                        Assert.False(File.Exists(Path.Combine(spacedInstall, $"vmlab.exe.{fakeProductCode}.old")));
                        Assert.False(File.Exists(Path.Combine(spacedInstall, "scripts", $"vmlab-ui.exe.{fakeProductCode}.old")));
                    }
                }

                var files = info["files"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
                Assert.Contains(files, f => f.EndsWith("vmlab.exe", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(files, f => f.EndsWith("vmlab-ui.exe", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(files, f => f.EndsWith("vmlab-core.ps1", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(files, f => f.EndsWith("guest-helper.ps1", StringComparison.OrdinalIgnoreCase));
            }

            // C1 regression test: run Windows Installer CostInitialize/FileCost/CostFinalize in-memory against
            // a planted higher-version (10.0.x > 0.8.0.0) scripts\vmlab-ui.exe (simulating pre-MSI v0.7/v0.8
            // vmlab-ui.exe with default FileVersion 1.0.0.0) and verify VmlabExeComponent, VmlabScriptsComponent,
            // and VmlabUiComponent all cost RequestState == 3 (msiInstallStateLocal).
            var costTarget = Path.Combine(tmp, "cost-target");
            Directory.CreateDirectory(Path.Combine(costTarget, "scripts"));
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(costTarget, "scripts", "vmlab-ui.exe"), overwrite: true);
            var escX64Msi = x64Msi.Replace("'", "''");
            var escCostTarget = (costTarget + "\\").Replace("'", "''");
            var costJson = Ps.RunCode($@"
$wi = New-Object -ComObject WindowsInstaller.Installer
$session = $wi.GetType().InvokeMember('OpenPackage', 'InvokeMethod', $null, $wi, @('{escX64Msi}', 1))
$null = $session.GetType().InvokeMember('Property', 'SetProperty', $null, $session, @('INSTALLFOLDER', '{escCostTarget}'))
foreach ($act in 'CostInitialize', 'FileCost', 'CostFinalize') {{
    $rc = [int]$session.GetType().InvokeMember('DoAction', 'InvokeMethod', $null, $session, @($act))
    if ($rc -ne 1) {{ throw ""$act returned $rc"" }}
}}
@{{
    exe = [int]$session.GetType().InvokeMember('ComponentRequestState', 'GetProperty', $null, $session, @('VmlabExeComponent'))
    scripts = [int]$session.GetType().InvokeMember('ComponentRequestState', 'GetProperty', $null, $session, @('VmlabScriptsComponent'))
    ui = [int]$session.GetType().InvokeMember('ComponentRequestState', 'GetProperty', $null, $session, @('VmlabUiComponent'))
}} | ConvertTo-Json -Compress");
            var costStates = JsonNode.Parse(costJson)!.AsObject();
            Assert.Equal(3, costStates["exe"]!.GetValue<int>());
            Assert.Equal(3, costStates["scripts"]!.GetValue<int>());
            Assert.Equal(3, costStates["ui"]!.GetValue<int>());
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SetupParseArgsAndProgramMsiGuardRejectAdversarialPropertyInjection()
    {
        var post = Setup.ParseMsiArgs([
            "--msi-postinstall",
            "--user-sid=S-1-5-21-1-2-3-1001",
            "--user=",
            "--standby=off",
            "--installer-sid=S-1-5-21-9-8-7-1002",
            "--is-upgrade=1",
            "--ui-level=2",
            "--is-reinstall=1",
        ]);
        Assert.True(post.MsiPostInstall);
        Assert.False(post.MsiUninstall);
        Assert.Equal("S-1-5-21-1-2-3-1001", post.UserSid);
        Assert.Null(post.User);
        Assert.False(post.Standby);
        Assert.Equal("S-1-5-21-9-8-7-1002", post.MsiInstallerSid);
        Assert.True(post.MsiIsUpgrade);
        Assert.Equal(2, post.MsiUiLevel);
        Assert.True(post.MsiIsReinstall);

        var postEmpty = Setup.ParseMsiArgs([
            "--msi-postinstall", "--user-sid=", "--user=", "--standby=",
            "--installer-sid=", "--is-upgrade=", "--ui-level=", "--is-reinstall=",
        ]);
        Assert.True(postEmpty.MsiPostInstall);
        Assert.Null(postEmpty.UserSid);
        Assert.Null(postEmpty.User);
        Assert.Null(postEmpty.Standby);
        Assert.Null(postEmpty.MsiInstallerSid);
        Assert.False(postEmpty.MsiIsUpgrade);
        Assert.Null(postEmpty.MsiUiLevel);
        Assert.False(postEmpty.MsiIsReinstall);

        var postSpacedUser = Setup.ParseMsiArgs([
            "--msi-postinstall", "--user-sid=", "--user=CONTOSO\\Jane Doe", "--standby=on",
            "--installer-sid=", "--is-upgrade=0", "--ui-level=5", "--is-reinstall=0",
        ]);
        Assert.Equal(@"CONTOSO\Jane Doe", postSpacedUser.User);
        Assert.True(postSpacedUser.Standby);
        Assert.Equal(5, postSpacedUser.MsiUiLevel);
        Assert.False(postSpacedUser.MsiIsReinstall);

        var uninstDefault = Setup.ParseMsiArgs(["--msi-uninstall", "--purge="]);
        Assert.True(uninstDefault.MsiUninstall);
        Assert.False(uninstDefault.Purge);

        var uninstPurge = Setup.ParseMsiArgs(["--msi-uninstall", "--purge=1"]);
        Assert.True(uninstPurge.MsiUninstall);
        Assert.True(uninstPurge.Purge);

        // M1: Program.IsMsiSetupAction ensures injected '--help' cannot bypass MsiPostInstall.
        Assert.True(Program.IsMsiSetupAction(["setup", "--msi-postinstall", "--user-sid=", "--user=alice", "--help"]));
        Assert.True(Program.IsMsiSetupAction(["setup", "--msi-uninstall", "--purge=1"]));
        Assert.False(Program.IsMsiSetupAction(["setup", "--help"]));

        // M1/M8: Reject extra args, missing args, embedded quotes, control chars, trailing backslashes, invalid standby/upgrade/ui-level/reinstall/purge.
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs([]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-postinstall", "--msi-uninstall"]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-uninstall"]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-uninstall", "--purge=maybe"]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-uninstall", "--purge=1", "--extra"]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-postinstall", "--user-sid=", "--user=alice", "--help", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level=", "--is-reinstall="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-postinstall", "--user-sid=", "--user=CORP\\alice\\", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level=", "--is-reinstall="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-postinstall", "--user-sid=", "--user=CORP\\a\"b", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level=", "--is-reinstall="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-postinstall", "--user-sid=", "--user=-flag", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level=", "--is-reinstall="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-postinstall", "--user-sid=", "--user=a\nb", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level=", "--is-reinstall="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-postinstall", "--user-sid=", "--user=", "--standby=maybe", "--installer-sid=", "--is-upgrade=", "--ui-level=", "--is-reinstall="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-postinstall", "--user-sid=", "--user=", "--standby=", "--installer-sid=", "--is-upgrade=yes", "--ui-level=", "--is-reinstall="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-postinstall", "--user-sid=", "--user=", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level=abc", "--is-reinstall="]));
        Assert.Throws<ArgumentException>(() => Setup.ParseMsiArgs(["--msi-postinstall", "--user-sid=", "--user=", "--standby=", "--installer-sid=", "--is-upgrade=", "--ui-level=", "--is-reinstall=yes"]));
    }

    [Fact]
    public void ResolveMsiTargetSidEnforcesUserPrincipalTypeAndPreventsBystanderEnrollment()
    {
        const string explicitUserSid = "S-1-5-21-1-2-3-1001";
        const string propSid = "S-1-12-1-10-20-30-40";
        const string installerSid = "S-1-5-21-4-5-6-1003";
        const string consoleSid = "S-1-5-21-9-8-7-1002";
        static bool AlwaysUser(string _) => true;

        // Explicit --user beats --user-sid, installerSid, and console fallback (even on upgrade).
        Assert.Equal(explicitUserSid, Setup.ResolveMsiTargetSid(@"CORP\alice", propSid, installerSid, isUpgrade: true, hasExistingAllowedSids: true, uiLevel: 2, _ => explicitUserSid, () => consoleSid, AlwaysUser));
        // --user-sid beats installerSid and console fallback.
        Assert.Equal(propSid, Setup.ResolveMsiTargetSid(null, propSid, installerSid, isUpgrade: true, hasExistingAllowedSids: true, uiLevel: 2, _ => throw new Exception(), () => consoleSid, AlwaysUser));

        // H1: Upgrades, repairs, and existing non-empty AllowedSids NEVER enroll installerSid or console bystander.
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, installerSid, isUpgrade: true, hasExistingAllowedSids: false, uiLevel: 5, _ => throw new Exception(), () => consoleSid, AlwaysUser));
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, installerSid, isUpgrade: false, hasExistingAllowedSids: true, uiLevel: 5, _ => throw new Exception(), () => consoleSid, AlwaysUser));

        // Fresh install prefers MSI [UserSID] (installerSid) over console session (e.g. Admin A over RDP with User B on console).
        Assert.Equal(installerSid, Setup.ResolveMsiTargetSid(null, null, installerSid, isUpgrade: false, hasExistingAllowedSids: false, uiLevel: 2, _ => throw new Exception(), () => consoleSid, AlwaysUser));

        // M1: Fail closed on null uiLevel, silent (/qn = 2), AND Basic UI (/qb = 3).
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, "S-1-5-18", isUpgrade: false, hasExistingAllowedSids: false, uiLevel: null, _ => throw new Exception(), () => consoleSid, AlwaysUser));
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, "S-1-5-18", isUpgrade: false, hasExistingAllowedSids: false, uiLevel: 2, _ => throw new Exception(), () => consoleSid, AlwaysUser));
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, "S-1-5-18", isUpgrade: false, hasExistingAllowedSids: false, uiLevel: 3, _ => throw new Exception(), () => consoleSid, AlwaysUser));

        // Fresh reduced/full interactive UI install (UILevel >= 4) falls back to active console SID when installerSid is S-1-5-18.
        Assert.Equal(consoleSid, Setup.ResolveMsiTargetSid(null, null, "S-1-5-18", isUpgrade: false, hasExistingAllowedSids: false, uiLevel: 4, _ => throw new Exception(), () => consoleSid, AlwaysUser));
        Assert.Equal(consoleSid, Setup.ResolveMsiTargetSid(null, null, "S-1-5-18", isUpgrade: false, hasExistingAllowedSids: false, uiLevel: 5, _ => throw new Exception(), () => consoleSid, AlwaysUser));

        // M2: Rejects Everyone, Authenticated Users, Users, LocalSystem, service SIDs, domain group RIDs (512-999),
        // AND custom local/AD security groups with RID >= 1000 when LookupAccountSidW reports non-SidTypeUser!
        foreach (var badSid in new[] { "S-1-1-0", "S-1-5-11", "S-1-5-32-545", "S-1-5-18", "S-1-5-19", "S-1-5-20", "S-1-5-21-1-2-3-512", "S-1-5-21-1-2-3-513", "S-1-5-21-1-2-3-999", "not-a-sid" })
        {
            Assert.False(Setup.IsAllowedUserSid(badSid, AlwaysUser));
            Assert.Throws<ArgumentException>(() => Setup.ResolveMsiTargetSid(null, badSid, null, false, false, 5, _ => "", () => consoleSid, AlwaysUser));
            Assert.Throws<ArgumentException>(() => Setup.ResolveMsiTargetSid("Everyone", null, null, false, false, 5, _ => badSid, () => consoleSid, AlwaysUser));
        }

        // Custom group with RID >= 1000 passes shape check but fails SidTypeUser check (M2).
        const string customGroupSid = "S-1-5-21-1-2-3-1050";
        Assert.False(Setup.IsAllowedUserSid(customGroupSid, _ => false));
        Assert.Throws<ArgumentException>(() => Setup.ResolveMsiTargetSid(null, customGroupSid, null, false, false, 5, _ => "", () => consoleSid, _ => false));
        Assert.Throws<ArgumentException>(() => Setup.ResolveMsiTargetSid(@"CORP\CustomGroup", null, null, false, false, 5, _ => customGroupSid, () => consoleSid, _ => false));

        // Live LookupAccountSidW confirms current Windows user is SidTypeUser and Everyone (S-1-1-0) is not.
        var currentSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        Assert.True(Setup.IsSidTypeUser(currentSid));
        Assert.False(Setup.IsSidTypeUser("S-1-1-0"));

        // Accepts built-in admin RID 500, user RID >= 1000, and 4-subauthority Entra ID SIDs.
        Assert.True(Setup.IsAllowedUserSid("S-1-5-21-1-2-3-500", AlwaysUser));
        Assert.True(Setup.IsAllowedUserSid("S-1-5-21-1-2-3-1000", AlwaysUser));
        Assert.True(Setup.IsAllowedUserSid("S-1-12-1-1-2-3-4", AlwaysUser));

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
        IsSidTypeUser: _ => true,
        GetActiveConsoleUserSid: () => "S-1-5-21-1-2-3-1002",
        ServiceExists: _ => true,
        RepairInterruptedResets: () => { },
        SecureData: _ => { },
        SnapshotConfig: () => "{\"prior\":true}",
        RestoreConfig: _ => { },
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
        StopService: () => { },
        WaitForRunning: () => true,
        PingServiceVersion: () => "0.8.0",
        NotifyRunningService: (_, _, _) => { },
        Log: logs.Add,
        ExpectedVersion: "0.8.0");

    [Fact]
    public void MsiPostInstallEnforcesTrustHomeDismOrderingConfigRestoreAndBystanderProtection()
    {
        var baseOpts = Setup.ParseMsiArgs([
            "--msi-postinstall", "--user-sid=", "--user=", "--standby=",
            "--installer-sid=S-1-5-21-1-2-3-1001", "--is-upgrade=0", "--ui-level=5", "--is-reinstall=0",
        ]);

        // 1. Happy path verifies H2 ordering: ProbeHyperVHost -> UpdateConfig -> Start/Ping -> RemoveLegacyMsix & SweepTemps.
        var logs = new List<string>();
        var order = new List<string>();
        string? configuredSid = null;
        var okOps = DefaultPostInstallOps(logs) with
        {
            ProbeHyperVHost = () => { order.Add("probe"); return (true, true); },
            UpdateConfig = (sid, _) => { order.Add("config"); configuredSid = sid; return true; },
            ConfigureServiceFailureActions = () => order.Add("failure-actions"),
            StartService = () => order.Add("start"),
            PingServiceVersion = () => { order.Add("ping"); return "0.8.0"; },
            DeduplicateMachinePath = () => order.Add("dedup-path"),
            RemoveLegacyMsix = _ => order.Add("remove-msix"),
            SweepTemps = () => order.Add("sweep-temps"),
            NotifyRunningService = (sid, _, _) => { Assert.Equal("S-1-5-21-1-2-3-1001", sid); order.Add("notify"); },
        };
        Assert.Equal(0, Setup.MsiPostInstall(baseOpts, okOps));
        Assert.Equal("S-1-5-21-1-2-3-1001", configuredSid);
        Assert.True(order.IndexOf("probe") < order.IndexOf("config"));
        Assert.True(order.IndexOf("ping") < order.IndexOf("remove-msix"));
        Assert.True(order.IndexOf("ping") < order.IndexOf("sweep-temps"));

        // 2. H2: Hypervisor off / missing Default Switch aborts BEFORE touching config.json, legacy MSIX, or temps!
        foreach (var probeRes in new[] { (false, true), (true, false) })
        {
            bool cfgTouched = false, msixTouched = false, swept = false;
            Assert.Throws<InvalidOperationException>(() => Setup.MsiPostInstall(baseOpts, DefaultPostInstallOps([]) with
            {
                ProbeHyperVHost = () => probeRes,
                UpdateConfig = (_, _) => { cfgTouched = true; return true; },
                RemoveLegacyMsix = _ => msixTouched = true,
                SweepTemps = () => swept = true,
            }));
            Assert.False(cfgTouched);
            Assert.False(msixTouched);
            Assert.False(swept);
        }

        // 3. H2 + M5: Service start / ping failure stops the started service (releasing vmlab.exe lock for MSI rollback),
        // restores prior config.json, and NEVER removes legacy MSIX or sweeps temps!
        foreach (var mutate in new Func<Setup.MsiPostInstallOps, Setup.MsiPostInstallOps>[]
        {
            o => o with { WaitForRunning = () => false },
            o => o with { PingServiceVersion = () => null },
            o => o with { PingServiceVersion = () => "0.7.0" },
        })
        {
            var errLogs = new List<string>();
            string? restored = null;
            bool msixTouched = false, swept = false, stopped = false;
            var ops = mutate(DefaultPostInstallOps(errLogs)) with
            {
                StopService = () => stopped = true,
                RestoreConfig = prior => restored = prior,
                RemoveLegacyMsix = _ => msixTouched = true,
                SweepTemps = () => swept = true,
            };
            Assert.Throws<InvalidOperationException>(() => Setup.MsiPostInstall(baseOpts, ops));
            Assert.True(stopped, "MsiPostInstall must stop vmlab service on catch after StartService so rollback can restore binaries");
            Assert.Equal("{\"prior\":true}", restored);
            Assert.False(msixTouched);
            Assert.False(swept);
            Assert.Contains(errLogs, l => l.StartsWith("ERROR:", StringComparison.Ordinal));
        }

        // 4. Untrusted data dir aborts BEFORE touching config or logs; Windows Home throws.
        var untrustedLogs = new List<string>();
        Assert.Throws<InvalidOperationException>(() => Setup.MsiPostInstall(baseOpts, DefaultPostInstallOps(untrustedLogs) with
        {
            AssertDataDirTrusted = () => throw new InvalidOperationException("untrusted data dir"),
        }));
        Assert.Empty(untrustedLogs);

        Assert.Throws<InvalidOperationException>(() =>
            Setup.MsiPostInstall(baseOpts, DefaultPostInstallOps([]) with { IsWindowsHome = () => true }));

        // 5. vmms absent + DISM 3010 succeeds; DISM failure restores config.json and throws.
        var dismOkLogs = new List<string>();
        Assert.Equal(0, Setup.MsiPostInstall(baseOpts, DefaultPostInstallOps(dismOkLogs) with
        {
            ServiceExists = n => n != "vmms",
            EnableHyperVFeature = () => 3010,
        }));
        Assert.Contains(dismOkLogs, l => l.Contains("dism.exe exited with code 3010"));

        string? dismRestored = null;
        Assert.Throws<InvalidOperationException>(() => Setup.MsiPostInstall(baseOpts, DefaultPostInstallOps([]) with
        {
            ServiceExists = n => n != "vmms",
            EnableHyperVFeature = () => 50,
            RestoreConfig = prior => dismRestored = prior,
        }));
        Assert.Equal("{\"prior\":true}", dismRestored);

        // 6. Upgrade / existing AllowedSids does not enroll installerSid or console bystander (H1 + H4).
        string? upgradeSid = "sentinel";
        var upgOpts = Setup.ParseMsiArgs([
            "--msi-postinstall", "--user-sid=", "--user=", "--standby=",
            "--installer-sid=S-1-5-21-9-8-7-1099", "--is-upgrade=1", "--ui-level=2", "--is-reinstall=0",
        ]);
        Assert.Equal(0, Setup.MsiPostInstall(upgOpts, DefaultPostInstallOps([]) with
        {
            LoadExistingAllowedSids = () => ["S-1-5-21-1-2-3-1001"],
            UpdateConfig = (sid, _) => { upgradeSid = sid; return true; },
        }));
        Assert.Null(upgradeSid);

        // 7. M4: Maintenance repair (REINSTALL) ignores VMLAB_USER, VMLAB_USER_SID, VMLAB_INSTALLER_SID, and VMLAB_STANDBY.
        string? repairSid = "sentinel";
        bool? repairStandby = true;
        var repairOpts = Setup.ParseMsiArgs([
            "--msi-postinstall", "--user-sid=S-1-5-21-1-2-3-2002", "--user=CORP\\attacker", "--standby=off",
            "--installer-sid=S-1-5-21-1-2-3-2003", "--is-upgrade=1", "--ui-level=2", "--is-reinstall=1",
        ]);
        Assert.Equal(0, Setup.MsiPostInstall(repairOpts, DefaultPostInstallOps([]) with
        {
            LoadExistingAllowedSids = () => ["S-1-5-21-1-2-3-1001"],
            UpdateConfig = (sid, sb) => { repairSid = sid; repairStandby = sb; return true; },
        }));
        Assert.Null(repairSid);
        Assert.Null(repairStandby);
    }

    static Setup.MsiUninstallOps DefaultUninstallOps(List<string> calls) => new(
        IsAdmin: () => true,
        TryAcquireSetupMutex: () => new DummyLease(),
        DataDirExists: () => true,
        AssertDataDirTrusted: () => calls.Add("trust"),
        ServiceExists: _ => true,
        RepairInterruptedResetsFailClosed: () => calls.Add("repair"),
        RemoveUserVms: () => calls.Add("remove-user-vms"),
        RemoveStandbyVms: () => calls.Add("standby"),
        RemoveCreatingVms: () => calls.Add("creating"),
        RemoveProvisioningVms: () => calls.Add("provisioning"),
        RunUninstallBuildCleanup: () => calls.Add("build-cleanup"),
        ListUserVms: () => [],
        ListProvisioningVms: () => [],
        ListAttachedVhdxPaths: () => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        DeleteUnattachedCloneFiles: _ => calls.Add("clones"),
        PurgeDataDirPreservingAttached: _ => calls.Add("purge-data"),
        SweepOrphanTemps: () => calls.Add("orphan-temps"),
        ClearEvalCache: () => calls.Add("eval-cache"),
        CleanTmpAndLogsContents: () => calls.Add("tmp-logs"),
        SweepProgramTemps: () => calls.Add("prog-temps"));

    [Fact]
    public void MsiUninstallCleanupEnforcesFailClosedAttachedDiskGuardAndOptInPurge()
    {
        // 1. Mutex contention (H2): skips ALL destructive cleanup immediately.
        var mtxCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(false, DefaultUninstallOps(mtxCalls) with { TryAcquireSetupMutex = () => null }));
        Assert.Empty(mtxCalls);

        // 2. Untrusted data dir: skips ALL data cleanup.
        var untrustedCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(false, DefaultUninstallOps(untrustedCalls) with
        {
            AssertDataDirTrusted = () => throw new InvalidOperationException("junction"),
        }));
        Assert.DoesNotContain("standby", untrustedCalls);
        Assert.DoesNotContain("clones", untrustedCalls);

        // 3. vmms absent (C1): NEVER deletes clones\* and NEVER purges C:\ProgramData\vmlab even with purge=true!
        var noVmmsCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(true, DefaultUninstallOps(noVmmsCalls) with { ServiceExists = _ => false }));
        Assert.DoesNotContain("remove-user-vms", noVmmsCalls);
        Assert.DoesNotContain("purge-data", noVmmsCalls);
        Assert.DoesNotContain("clones", noVmmsCalls);
        Assert.Contains("tmp-logs", noVmmsCalls);

        // 4. Unresolved reset-*.notes journal: aborts VM removal, clone deletion, and purge.
        var resetCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(true, DefaultUninstallOps(resetCalls) with
        {
            RepairInterruptedResetsFailClosed = () => throw new InvalidOperationException("unresolved reset journal"),
        }));
        Assert.DoesNotContain("standby", resetCalls);
        Assert.DoesNotContain("purge-data", resetCalls);

        // 5. User VMs present, ListUserVms throws, or ListAttachedVhdxPaths throws (H2 + M4 + M7): preserves clones\* and aborts purge.
        var userVmCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(false, DefaultUninstallOps(userVmCalls) with
        {
            ListUserVms = () => [(Guid.NewGuid(), "my-vm")],
        }));
        Assert.Contains("standby", userVmCalls);
        Assert.DoesNotContain("clones", userVmCalls);

        var listUserFailDefaultCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(false, DefaultUninstallOps(listUserFailDefaultCalls) with
        {
            ListUserVms = () => throw new InvalidOperationException("Get-VM failed"),
        }));
        Assert.DoesNotContain("clones", listUserFailDefaultCalls);

        var attachFailCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(false, DefaultUninstallOps(attachFailCalls) with
        {
            ListAttachedVhdxPaths = () => throw new InvalidOperationException("Get-VMHardDiskDrive failed"),
        }));
        Assert.DoesNotContain("clones", attachFailCalls);

        // H2 + M7: purge=true fails closed if RemoveUserVms leaves any VM behind, ListUserVms throws, or ListAttachedVhdxPaths throws.
        var purgeLeftoverVmCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(true, DefaultUninstallOps(purgeLeftoverVmCalls) with
        {
            ListUserVms = () => [(Guid.NewGuid(), "still-alive-vm")],
        }));
        Assert.Contains("provisioning", purgeLeftoverVmCalls);
        Assert.DoesNotContain("purge-data", purgeLeftoverVmCalls);

        // Round-2 H2: provisioning VMs are removed in both branches, and leftover/failing ListProvisioningVms blocks purge & clone deletion.
        var purgeLeftoverProvCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(true, DefaultUninstallOps(purgeLeftoverProvCalls) with
        {
            ListProvisioningVms = () => [(Guid.NewGuid(), "stuck-prov")],
        }));
        Assert.Contains("provisioning", purgeLeftoverProvCalls);
        Assert.DoesNotContain("purge-data", purgeLeftoverProvCalls);

        var nonPurgeLeftoverProvCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(false, DefaultUninstallOps(nonPurgeLeftoverProvCalls) with
        {
            ListProvisioningVms = () => [(Guid.NewGuid(), "stuck-prov")],
        }));
        Assert.Contains("provisioning", nonPurgeLeftoverProvCalls);
        Assert.DoesNotContain("clones", nonPurgeLeftoverProvCalls);

        Assert.Contains("^vmlab-provisioning(;|$)", Setup.ProvisioningVmFilter);
        Assert.Contains("^vmlab(-provisioning)?(;|$)", Setup.StrandedClaimPred);
        Assert.Contains("remove-user-vms", purgeLeftoverVmCalls);
        Assert.DoesNotContain("purge-data", purgeLeftoverVmCalls);

        var purgeListVmFailCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(true, DefaultUninstallOps(purgeListVmFailCalls) with
        {
            ListUserVms = () => throw new InvalidOperationException("WMI timeout"),
        }));
        Assert.DoesNotContain("purge-data", purgeListVmFailCalls);

        var purgeAttachFailCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(true, DefaultUninstallOps(purgeAttachFailCalls) with
        {
            ListAttachedVhdxPaths = () => throw new InvalidOperationException("Get-VHD failed"),
        }));
        Assert.DoesNotContain("purge-data", purgeAttachFailCalls);

        // 6. Clean default uninstall passes attached-disk set to DeleteUnattachedCloneFiles and does NOT purge images.
        var cleanCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(false, DefaultUninstallOps(cleanCalls)));
        Assert.DoesNotContain("remove-user-vms", cleanCalls);
        Assert.DoesNotContain("purge-data", cleanCalls);
        Assert.Contains("standby", cleanCalls);
        Assert.Contains("clones", cleanCalls);
        Assert.Contains("tmp-logs", cleanCalls);

        // 7. VMLAB_PURGE=1 removes user VMs + standby/creating/build VMs and purges data dir preserving attached non-vmlab disks.
        var purgeCalls = new List<string>();
        Assert.Equal(0, Setup.MsiUninstallCleanup(true, DefaultUninstallOps(purgeCalls)));
        Assert.Contains("remove-user-vms", purgeCalls);
        Assert.Contains("standby", purgeCalls);
        Assert.Contains("purge-data", purgeCalls);
        Assert.Contains("prog-temps", purgeCalls);

        // 8. Real filesystem verification of DeleteUnattachedFilesInDir & PurgeDirectoryPreservingAttached (M4 + M7 nested junction).
        var tmp = Path.Combine(Path.GetTempPath(), $"vmlab-attach-guard-{Guid.NewGuid():N}");
        var outsideTarget = Path.Combine(Path.GetTempPath(), $"vmlab-junc-victim-{Guid.NewGuid():N}");
        var nestedJunction = Path.Combine(tmp, "nested-link");
        try
        {
            var clonesDir = Path.Combine(tmp, "clones");
            var imagesDir = Path.Combine(tmp, "images");
            Directory.CreateDirectory(clonesDir);
            Directory.CreateDirectory(imagesDir);
            Directory.CreateDirectory(outsideTarget);
            var outsideFile = Path.Combine(outsideTarget, "do-not-delete.txt");
            File.WriteAllText(outsideFile, "victim-data");
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{nestedJunction}\" \"{outsideTarget}\"") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                mk.WaitForExit(10_000);
                Assert.Equal(0, mk.ExitCode);
            }

            var attachedClone = Path.GetFullPath(Path.Combine(clonesDir, "edited-notes-vm.vhdx"));
            var orphanClone = Path.GetFullPath(Path.Combine(clonesDir, "orphan.vhdx"));
            var baseImg = Path.GetFullPath(Path.Combine(imagesDir, "default.vhdx"));
            File.WriteAllText(attachedClone, "in-use");
            File.WriteAllText(orphanClone, "orphan");
            File.WriteAllText(baseImg, "base");

            var attached = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attachedClone };
            Setup.DeleteUnattachedFilesInDir(clonesDir, attached);
            Assert.True(File.Exists(attachedClone), "attached .vhdx must never be deleted");
            Assert.False(File.Exists(orphanClone));

            // Purge skips the nested junction (never touching outsideTarget) AND preserves the attached disk.
            Assert.False(Setup.PurgeDirectoryPreservingAttached(tmp, attached));
            Assert.True(File.Exists(attachedClone));
            Assert.True(File.Exists(outsideFile), "nested junction target must never be deleted");
            Assert.False(File.Exists(baseImg));

            // Removing the nested junction and clearing attached disks allows complete directory removal.
            Directory.Delete(nestedJunction, false);
            Assert.True(Setup.PurgeDirectoryPreservingAttached(tmp, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
            Assert.False(Directory.Exists(tmp));
            Assert.True(File.Exists(outsideFile));
        }
        finally
        {
            if (Directory.Exists(nestedJunction)) try { Directory.Delete(nestedJunction, false); } catch { }
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            try { if (Directory.Exists(outsideTarget)) Directory.Delete(outsideTarget, true); } catch { }
        }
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

            // LegacyMsixCleanupScript and ListAttachedVhdxScript (H1) parse with 0 PowerShell AST errors.
            foreach (var script in new[] { Setup.LegacyMsixCleanupScript, Setup.ListAttachedVhdxScript })
            {
                var escaped = script.Replace("'", "''");
                var errCount = Ps.RunCode($"$e=$null; $null=[Management.Automation.Language.Parser]::ParseInput('{escaped}',[ref]$null,[ref]$e); $e.Count").Trim();
                Assert.Equal("0", errCount);
            }
            Assert.Contains("Get-VMSnapshot -VM $v -EA Stop", Setup.ListAttachedVhdxScript);
            Assert.Contains("Get-VMHardDiskDrive -VMSnapshot $s -EA Stop", Setup.ListAttachedVhdxScript);
            Assert.Contains("(Get-VHD -Path $cf -EA Stop).ParentPath", Setup.ListAttachedVhdxScript);

            // L2 + L4: Behavioral PowerShell execution of ListAttachedVhdxScript with stubbed Hyper-V cmdlets
            // verifying active VM disks, snapshot disks, multi-hop parent chains, cycle dedup, and >64-hop throw.
            var escapedListScript = Setup.ListAttachedVhdxScript.Replace("'", "''");
            var psJson = Ps.RunCode($@"
$scriptBlock = [scriptblock]::Create('{escapedListScript}')

# Case 1: active disk chain (leaf -> mid -> base), snapshot disk chain (snap -> base), and cyclic disks (cycA <-> cycB).
function Get-VM {{ param($ErrorAction) @([pscustomobject]@{{ Name='vm1' }}, [pscustomobject]@{{ Name='vm-cyc' }}) }}
function Get-VMSnapshot {{ param($VM, $ErrorAction) if ($VM.Name -eq 'vm1') {{ @([pscustomobject]@{{ Id='s1' }}) }} else {{ @() }} }}
function Get-VMHardDiskDrive {{
    param($VM, $VMSnapshot, $ErrorAction)
    if ($null -ne $VMSnapshot) {{ return @([pscustomobject]@{{ Path='C:\vhds\snap.avhdx' }}) }}
    if ($VM.Name -eq 'vm1') {{ return @([pscustomobject]@{{ Path='C:\vhds\leaf.vhdx' }}) }}
    return @([pscustomobject]@{{ Path='C:\vhds\cycA.vhdx' }})
}}
$parents = @{{
    'C:\vhds\leaf.vhdx'  = 'C:\vhds\mid.vhdx'
    'C:\vhds\mid.vhdx'   = 'C:\vhds\base.vhdx'
    'C:\vhds\base.vhdx'  = ''
    'C:\vhds\snap.avhdx' = 'C:\vhds\base.vhdx'
    'C:\vhds\cycA.vhdx'  = 'C:\vhds\cycB.vhdx'
    'C:\vhds\cycB.vhdx'  = 'C:\vhds\cycA.vhdx'
}}
function Get-VHD {{ param($Path, $ErrorAction) [pscustomobject]@{{ ParentPath = $parents[$Path] }} }}
$res1 = @(& $scriptBlock)

# Case 2: chain exceeding 64 hops throws fail-closed error (L2).
function Get-VM {{ param($ErrorAction) @([pscustomobject]@{{ Name='vm-deep' }}) }}
function Get-VMSnapshot {{ param($VM, $ErrorAction) @() }}
function Get-VMHardDiskDrive {{ param($VM, $VMSnapshot, $ErrorAction) @([pscustomobject]@{{ Path='C:\vhds\d0.vhdx' }}) }}
function Get-VHD {{
    param($Path, $ErrorAction)
    if ($Path -match 'd(\d+)\.vhdx$') {{
        $n = [int]$Matches[1]
        return [pscustomobject]@{{ ParentPath = if ($n -lt 70) {{ ""C:\vhds\d$($n + 1).vhdx"" }} else {{ '' }} }}
    }}
    return [pscustomobject]@{{ ParentPath = '' }}
}}
$deepErr = try {{ $null = & $scriptBlock; 'OK' }} catch {{ $_.Exception.Message }}

@{{ paths = $res1; deepErr = $deepErr }} | ConvertTo-Json -Compress");
            var psObj = JsonNode.Parse(psJson)!.AsObject();
            var returnedPaths = psObj["paths"]!.AsArray().Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var expected in new[] { @"C:\vhds\leaf.vhdx", @"C:\vhds\mid.vhdx", @"C:\vhds\base.vhdx", @"C:\vhds\snap.avhdx", @"C:\vhds\cycA.vhdx", @"C:\vhds\cycB.vhdx" })
                Assert.Contains(expected, returnedPaths);
            Assert.Equal(6, returnedPaths.Count);
            Assert.Contains("exceeded 64 hops", psObj["deepErr"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(junctionLogs)) try { Directory.Delete(junctionLogs, false); } catch { }
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
