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

        var secureProps = pkg.Elements(ns + "Property")
            .Where(p => p.Attribute("Secure")?.Value == "yes")
            .Select(p => p.Attribute("Id")?.Value)
            .ToHashSet();
        Assert.Contains("VMLAB_USER_SID", secureProps);
        Assert.Contains("VMLAB_USER", secureProps);
        Assert.Contains("VMLAB_STANDBY", secureProps);

        var svcInstall = doc.Descendants(ns + "ServiceInstall").Single();
        Assert.Equal("vmlab", svcInstall.Attribute("Name")?.Value);
        Assert.Equal("service", svcInstall.Attribute("Arguments")?.Value);
        Assert.Equal("LocalSystem", svcInstall.Attribute("Account")?.Value);
        Assert.Equal("auto", svcInstall.Attribute("Start")?.Value);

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

        var postInstall = doc.Descendants(ns + "CustomAction").Single(e => e.Attribute("Id")?.Value == "MsiPostInstall");
        Assert.Equal("deferred", postInstall.Attribute("Execute")?.Value);
        Assert.Equal("no", postInstall.Attribute("Impersonate")?.Value);
        Assert.Equal("check", postInstall.Attribute("Return")?.Value);
        Assert.Contains("--msi-postinstall", postInstall.Attribute("ExeCommand")?.Value);

        var uninstallCleanup = doc.Descendants(ns + "CustomAction").Single(e => e.Attribute("Id")?.Value == "MsiUninstallCleanup");
        Assert.Equal("deferred", uninstallCleanup.Attribute("Execute")?.Value);
        Assert.Equal("no", uninstallCleanup.Attribute("Impersonate")?.Value);
        Assert.Equal("ignore", uninstallCleanup.Attribute("Return")?.Value);
        Assert.Equal("setup --msi-uninstall", uninstallCleanup.Attribute("ExeCommand")?.Value);

        var seq = doc.Descendants(ns + "InstallExecuteSequence").Single();
        var seqUninstall = seq.Elements(ns + "Custom").Single(e => e.Attribute("Action")?.Value == "MsiUninstallCleanup");
        Assert.Equal("StopServices", seqUninstall.Attribute("After")?.Value);
        Assert.Equal("REMOVE=\"ALL\" AND NOT UPGRADINGPRODUCTCODE", seqUninstall.Attribute("Condition")?.Value);

        var seqInstall = seq.Elements(ns + "Custom").Single(e => e.Attribute("Action")?.Value == "MsiPostInstall");
        Assert.Equal("InstallServices", seqInstall.Attribute("After")?.Value);
        Assert.Equal("NOT REMOVE=\"ALL\"", seqInstall.Attribute("Condition")?.Value);
    }

    [Theory]
    [InlineData("0.8.0", "0.8.0")]
    [InlineData("v0.8.0", "0.8.0")]
    [InlineData("V1.2.3+build99", "1.2.3")]
    [InlineData("0.9", "0.9.0")]
    [InlineData("0.9.0-preview", "0.8.50001")]
    [InlineData("0.9.0-preview1", "0.8.50002")]
    [InlineData("0.9.0-alpha.2", "0.8.51002")]
    [InlineData("0.9.0-beta1", "0.8.52001")]
    [InlineData("0.9.0-rc1", "0.8.53001")]
    [InlineData("v0.9.0-rc.2", "0.8.53002")]
    [InlineData("1.0.0-rc1", "0.255.53001")]
    [InlineData("0.8.1-rc1", "0.8.1")]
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
    public void BuildMsiScriptProducesValidX64AndArm64InstallersWithExpectedTables()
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

            var psi = new ProcessStartInfo("powershell.exe")
            {
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in new[]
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
            })
            {
                psi.ArgumentList.Add(arg);
            }
            psi.Environment.Remove("PSModulePath");
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"Build-Msi.ps1 failed ({proc.ExitCode}): {stderr}\n{stdout}");

            var x64Msi = Path.Combine(outDir, "vmlab-x64.msi");
            var arm64Msi = Path.Combine(outDir, "vmlab-arm64.msi");
            Assert.True(File.Exists(x64Msi));
            Assert.True(File.Exists(arm64Msi));
            Assert.Empty(Directory.GetFiles(outDir, "*.wixpdb"));

            // Inspect built MSI tables via WindowsInstaller COM to verify version, service, PATH, CAs, and files.
            foreach (var msi in new[] { x64Msi, arm64Msi })
            {
                var escMsi = msi.Replace("'", "''");
                var json = Ps.RunCode($@"
$wi = New-Object -ComObject WindowsInstaller.Installer
$db = $wi.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $wi, @('{escMsi}', 0))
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
@{{
  productVersion = @(Query-Col ""SELECT Value FROM Property WHERE Property='ProductVersion'"")[0]
  upgradeCode = @(Query-Col ""SELECT Value FROM Property WHERE Property='UpgradeCode'"")[0]
  services = @(Query-Col 'SELECT Name FROM ServiceInstall')
  envNames = @(Query-Col 'SELECT Name FROM Environment')
  customActions = @(Query-Col 'SELECT Action FROM CustomAction')
  files = @(Query-Col 'SELECT FileName FROM File')
}} | ConvertTo-Json -Compress");
                var info = JsonNode.Parse(json)!.AsObject();
                Assert.Equal("0.8.53001", info["productVersion"]!.GetValue<string>());
                Assert.Equal("{7E93899B-82A1-4E53-9F9E-464212C75C16}", info["upgradeCode"]!.GetValue<string>());
                Assert.Contains("vmlab", info["services"]!.AsArray().Select(n => n!.GetValue<string>()));
                Assert.Contains("=-*PATH", info["envNames"]!.AsArray().Select(n => n!.GetValue<string>()));
                var cas = info["customActions"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
                Assert.Contains("MsiPostInstall", cas);
                Assert.Contains("MsiUninstallCleanup", cas);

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
    public void SetupParseArgsHandlesMsiFlagsAndEqualsValueSyntax()
    {
        var post = Setup.ParseArgs(["--msi-postinstall", "--user-sid=S-1-5-21-1-2-3-1001", "--user=", "--standby=off"]);
        Assert.True(post.MsiPostInstall);
        Assert.False(post.MsiUninstall);
        Assert.Equal("S-1-5-21-1-2-3-1001", post.UserSid);
        Assert.Null(post.User);
        Assert.False(post.Standby);

        var postEmpty = Setup.ParseArgs(["--msi-postinstall", "--user-sid=", "--user=", "--standby="]);
        Assert.True(postEmpty.MsiPostInstall);
        Assert.Null(postEmpty.UserSid);
        Assert.Null(postEmpty.User);
        Assert.Null(postEmpty.Standby);

        var postSpacedUser = Setup.ParseArgs(["--msi-postinstall", "--user=CONTOSO\\Jane Doe", "--standby=on"]);
        Assert.Equal(@"CONTOSO\Jane Doe", postSpacedUser.User);
        Assert.True(postSpacedUser.Standby);

        var uninst = Setup.ParseArgs(["--msi-uninstall"]);
        Assert.True(uninst.MsiUninstall);
        Assert.False(uninst.MsiPostInstall);

        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--msi-postinstall", "--msi-uninstall"]));
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(["--packaged"]));
    }

    [Fact]
    public void ResolveMsiTargetSidEnforcesPrecedenceAndFiltersServiceSids()
    {
        const string explicitUserSid = "S-1-5-21-1-2-3-1001";
        const string propSid = "S-1-12-1-10-20-30-40";
        const string consoleSid = "S-1-5-21-9-8-7-1002";

        // Explicit --user beats --user-sid and interactive session.
        Assert.Equal(explicitUserSid, Setup.ResolveMsiTargetSid(@"CORP\alice", propSid, _ => explicitUserSid, () => consoleSid));
        // --user-sid beats interactive session.
        Assert.Equal(propSid, Setup.ResolveMsiTargetSid(null, propSid, _ => throw new Exception(), () => consoleSid));
        // Interactive session SID is used when both explicit properties are empty.
        Assert.Equal(consoleSid, Setup.ResolveMsiTargetSid(null, null, _ => throw new Exception(), () => consoleSid));
        // LocalSystem / LocalService / NetworkService SIDs are never added as allowed users.
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, _ => throw new Exception(), () => "S-1-5-18"));
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, _ => throw new Exception(), () => "S-1-5-19"));
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, _ => throw new Exception(), () => "S-1-5-20"));
        // Unattended install with no logged-in user returns null cleanly.
        Assert.Null(Setup.ResolveMsiTargetSid(null, null, _ => throw new Exception(), () => null));
        // Invalid explicit --user-sid still fails fast.
        Assert.Throws<ArgumentException>(() => Setup.ResolveMsiTargetSid(null, "not-a-sid", _ => "", () => consoleSid));

        // MergeAllowedSids with null targetSid preserves existing SIDs unchanged.
        Assert.Equal(["S-1-5-21-1-2-3-1001"], Setup.MergeAllowedSids(["S-1-5-21-1-2-3-1001"], null));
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
