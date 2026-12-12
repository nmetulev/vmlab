using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Xunit;

namespace Vmlab.Tests;

public class MsixPackaging
{
    static readonly string RepoRoot = Path.GetFullPath(Path.Combine(Ps.Scripts, "..", ".."));
    static readonly string MsixDir = Path.Combine(RepoRoot, "packaging", "msix");
    static readonly string ScriptPath = Path.Combine(MsixDir, "Build-MsixBundle.ps1");
    static readonly string TemplatePath = Path.Combine(MsixDir, "AppxManifest.xml");
    static readonly string AssetsDir = Path.Combine(MsixDir, "Assets");

    static string RunMsixFunctions(string[] functions, string call) =>
        Ps.RunFile(ScriptPath, functions, call, strict: true);

    static string? TryFindMakeAppx()
    {
        var kits = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10", "bin");
        if (!Directory.Exists(kits)) return null;
        return Directory.GetDirectories(kits)
            .Select(d => (Dir: d, Ok: Version.TryParse(Path.GetFileName(d), out var v), Ver: v))
            .Where(x => x.Ok)
            .OrderByDescending(x => x.Ver)
            .SelectMany(x => new[] { Path.Combine(x.Dir, "x64", "makeappx.exe"), Path.Combine(x.Dir, "arm64", "makeappx.exe") })
            .FirstOrDefault(File.Exists);
    }

    [Fact]
    public void BuildScriptParsesCleanlyAndVisualAssetsExist()
    {
        var escaped = ScriptPath.Replace("'", "''");
        var parseErrors = Ps.RunCode($"$e = $null; [void][Management.Automation.Language.Parser]::ParseFile('{escaped}', [ref]$null, [ref]$e); $e.Count");
        Assert.Equal("0", parseErrors);

        foreach (var png in new[] { "Square44x44Logo.png", "Square150x150Logo.png", "StoreLogo.png" })
        {
            var path = Path.Combine(AssetsDir, png);
            Assert.True(File.Exists(path), $"Missing MSIX asset: {path}");
            var header = File.ReadAllBytes(path);
            Assert.True(header.Length > 8);
            // Valid PNG signature: 89 50 4E 47 0D 0A 1A 0A
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, header[..8]);
        }
    }

    [Theory]
    [InlineData("0.6.0", "0.6.0.0")]
    [InlineData("v0.6.0", "0.6.0.0")]
    [InlineData("0.7.0-rc1", "0.7.0.0")]
    [InlineData("1.2.3+build.42", "1.2.3.0")]
    [InlineData("2.1", "2.1.0.0")]
    [InlineData("1.2.3.4", "1.2.3.4")]
    public void ConvertToMsixVersionNormalizesToFourPartQuad(string raw, string expected)
    {
        var actual = RunMsixFunctions(
            ["ConvertTo-MsixVersion"],
            $"ConvertTo-MsixVersion -RawVersion '{raw}'");
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("0.6.70000")]
    [InlineData("1")]
    [InlineData("1.2.3.4.5")]
    [InlineData("abc")]
    public void ConvertToMsixVersionRejectsInvalidVersions(string raw)
    {
        var err = RunMsixFunctions(
            ["ConvertTo-MsixVersion"],
            $"try {{ ConvertTo-MsixVersion -RawVersion '{raw}'; 'OK' }} catch {{ 'ERR:' + $_.Exception.Message }}");
        Assert.StartsWith("ERR:", err);
    }

    [Theory]
    [InlineData("CN=vmlab-dev", "vmlab-dev")]
    [InlineData("CN=Example Publisher, O=Example Publisher, L=Seattle, S=WA, C=US", "Example Publisher")]
    [InlineData("O=Example Corp, CN=\"Example, Inc.\", C=US", "Example, Inc.")]
    [InlineData("O=NoCommonNameOnly", "vmlab")]
    public void GetPublisherDisplayNameExtractsCnOrFallsBack(string subject, string expected)
    {
        var escaped = subject.Replace("'", "''");
        var actual = RunMsixFunctions(
            ["Get-PublisherDisplayName"],
            $"Get-PublisherDisplayName -Subject '{escaped}'");
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void FormatAppxManifestRendersValidXmlEscapesPublisherAndDeclaresExecutionAlias()
    {
        var tpl = TemplatePath.Replace("'", "''");
        const string trickyPublisher = "CN=Test & <Dev>, O=vmlab";
        var xmlText = RunMsixFunctions(
            ["ConvertTo-MsixVersion", "Get-PublisherDisplayName", "Format-AppxManifest"],
            $"Format-AppxManifest -TemplatePath '{tpl}' -Version '0.7.0-rc1' -Arch 'arm64' -Publisher '{trickyPublisher}'");

        Assert.Contains("&amp;", xmlText);
        Assert.Contains("&lt;Dev&gt;", xmlText);
        Assert.DoesNotContain("{{", xmlText);

        var doc = XDocument.Parse(xmlText);
        XNamespace f = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        XNamespace uap = "http://schemas.microsoft.com/appx/manifest/uap/windows10";
        XNamespace uap5 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/5";
        XNamespace rescap = "http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities";

        var identity = doc.Root!.Element(f + "Identity")!;
        Assert.Equal("nmetulev.vmlab", (string?)identity.Attribute("Name"));
        Assert.Equal(trickyPublisher, (string?)identity.Attribute("Publisher"));
        Assert.Equal("0.7.0.0", (string?)identity.Attribute("Version"));
        Assert.Equal("arm64", (string?)identity.Attribute("ProcessorArchitecture"));

        var props = doc.Root.Element(f + "Properties")!;
        Assert.Equal("vmlab", (string?)props.Element(f + "DisplayName"));
        Assert.Equal("Test & <Dev>", (string?)props.Element(f + "PublisherDisplayName"));
        Assert.Equal(@"Assets\StoreLogo.png", (string?)props.Element(f + "Logo"));

        var app = doc.Root.Element(f + "Applications")!.Element(f + "Application")!;
        Assert.Equal("vmlab", (string?)app.Attribute("Id"));
        Assert.Equal("vmlab.exe", (string?)app.Attribute("Executable"));
        Assert.Equal("Windows.FullTrustApplication", (string?)app.Attribute("EntryPoint"));

        var visual = app.Element(uap + "VisualElements")!;
        Assert.Equal("vmlab", (string?)visual.Attribute("DisplayName"));
        Assert.Equal(@"Assets\Square44x44Logo.png", (string?)visual.Attribute("Square44x44Logo"));
        Assert.Equal(@"Assets\Square150x150Logo.png", (string?)visual.Attribute("Square150x150Logo"));

        var aliasExt = app.Element(f + "Extensions")!.Element(uap5 + "Extension")!;
        Assert.Equal("windows.appExecutionAlias", (string?)aliasExt.Attribute("Category"));
        var alias = aliasExt.Element(uap5 + "AppExecutionAlias")!.Element(uap5 + "ExecutionAlias")!;
        Assert.Equal("vmlab.exe", (string?)alias.Attribute("Alias"));

        var cap = doc.Root.Element(f + "Capabilities")!.Element(rescap + "Capability")!;
        Assert.Equal("runFullTrust", (string?)cap.Attribute("Name"));
    }

    [Fact]
    public void PackagedModeSkipsMachinePathAndTailorsSetupPromptsAndStatus()
    {
        // Unpackaged test runner returns false cleanly via GetCurrentPackageFullName.
        Assert.False(Setup.IsPackaged());

        Assert.False(Setup.ShouldModifyMachinePath(isPackaged: true));
        Assert.True(Setup.ShouldModifyMachinePath(isPackaged: false));

        Assert.True(Setup.ParseArgs(["--packaged"]).Packaged);
        Assert.False(Setup.ParseArgs([]).Packaged);

        // NextStepMessage when packaged omits "Open a new terminal" and "added to PATH".
        var pkgWithImages = Setup.NextStepMessage(imageCount: 1, isArm64: false, sharedPc: false, packaged: true);
        Assert.Contains("vmlab new", pkgWithImages);
        Assert.DoesNotContain("Open a new terminal", pkgWithImages);

        var pkgZeroX64 = Setup.NextStepMessage(imageCount: 0, isArm64: false, sharedPc: false, packaged: true);
        Assert.Contains("already on PATH", pkgZeroX64);
        Assert.Contains("vmlab image add --eval", pkgZeroX64);
        Assert.DoesNotContain("Open a new terminal", pkgZeroX64);
        Assert.DoesNotContain("added to PATH", pkgZeroX64);

        var pkgZeroArm = Setup.NextStepMessage(imageCount: 0, isArm64: true, sharedPc: false, packaged: true);
        Assert.Contains("vmlab image add --source <windows-arm64.iso>", pkgZeroArm);
        Assert.DoesNotContain("added to PATH", pkgZeroArm);

        var pkgShared = Setup.NextStepMessage(imageCount: 0, isArm64: false, sharedPc: true, packaged: true);
        Assert.Contains("Administrator terminal", pkgShared);
        Assert.DoesNotContain("added to PATH", pkgShared);

        // Unpackaged keeps existing messages intact.
        Assert.Contains("Open a new terminal", Setup.NextStepMessage(imageCount: 1, isArm64: false, packaged: false));
        Assert.Contains("added to PATH", Setup.NextStepMessage(imageCount: 0, isArm64: false, packaged: false));

        // Interactive Start Menu / double-click prompt distinguishes packaged vs unpackaged.
        var pkgPrompt = Program.InteractiveInstallPrompt(packaged: true);
        Assert.Contains("background service", pkgPrompt);
        Assert.DoesNotContain("add 'vmlab' to PATH", pkgPrompt);

        var unpackagedPrompt = Program.InteractiveInstallPrompt(packaged: false);
        Assert.Contains("add 'vmlab' to PATH", unpackagedPrompt);

        var stdout = new StringWriter();
        int setupCalls = 0;
        int rc = Program.RunInteractiveInstall(new StringReader("y\n\n"), stdout, new StringWriter(), _ => { setupCalls++; return 0; }, packaged: true);
        Assert.Equal(0, rc);
        Assert.Equal(1, setupCalls);
        Assert.Contains("background service", stdout.ToString());
        Assert.DoesNotContain("add 'vmlab' to PATH", stdout.ToString());

        // Packaged WindowsApps path resolves to 'vmlab' in Help.SetupExecutable and Cli.FormatStatus.
        const string msixPath = @"C:\Program Files\WindowsApps\nmetulev.vmlab_0.6.0.0_x64__abc123def456\vmlab.exe";
        Assert.Equal("vmlab", Help.SetupExecutable(msixPath));

        var ping = new JsonObject
        {
            ["version"] = "0.6.0",
            ["defaultImage"] = "default",
            ["images"] = new JsonArray(new JsonObject { ["name"] = "default" }),
        };
        var list = new JsonObject { ["standby"] = "off", ["vms"] = new JsonArray() };
        var status = Cli.FormatStatus(ping, list, cliVersion: "0.7.0", today: new DateTime(2026, 12, 11), processPath: msixPath, osArch: Architecture.X64);
        Assert.Contains("Note: CLI is 0.7.0 but service is 0.6.0. Update with: vmlab setup", status);
    }

    [Fact]
    public void MakeAppxPacksAndBundlesValidMsixAndUnpacksCleanly()
    {
        var makeAppx = TryFindMakeAppx();
        if (makeAppx is null) return;

        var tmp = Path.Combine(Path.GetTempPath(), "vmlab-msix-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            // Use the current process executable bytes (valid PE binary) as test payloads for x64 and arm64.
            var sampleExe = Environment.ProcessPath!;
            var x64Exe = Path.Combine(tmp, "vmlab-x64.exe");
            var arm64Exe = Path.Combine(tmp, "vmlab-arm64.exe");
            File.Copy(sampleExe, x64Exe);
            File.Copy(sampleExe, arm64Exe);

            var singleOut = Path.Combine(tmp, "single-out");
            var bundleOut = Path.Combine(tmp, "bundle-out");
            var workSingle = Path.Combine(tmp, "work-single");
            var workBundle = Path.Combine(tmp, "work-bundle");

            // 1. Single-arch .msix build
            RunScript(ScriptPath, [
                "-Version", "0.6.0",
                "-Publisher", "CN=vmlab-test",
                "-X64Exe", x64Exe,
                "-OutDir", singleOut,
                "-WorkDir", workSingle,
                "-SingleArch",
                "-MakeAppxPath", makeAppx,
            ]);
            var singleMsix = Path.Combine(singleOut, "vmlab-x64.msix");
            Assert.True(File.Exists(singleMsix));

            var unpackedSingle = Path.Combine(tmp, "unpacked-single");
            RunTool(makeAppx, ["unpack", "/p", singleMsix, "/d", unpackedSingle, "/o"]);
            Assert.True(File.Exists(Path.Combine(unpackedSingle, "vmlab.exe")));
            Assert.True(File.Exists(Path.Combine(unpackedSingle, "AppxManifest.xml")));
            Assert.True(File.Exists(Path.Combine(unpackedSingle, "Assets", "Square44x44Logo.png")));
            Assert.True(File.Exists(Path.Combine(unpackedSingle, "Assets", "Square150x150Logo.png")));
            Assert.True(File.Exists(Path.Combine(unpackedSingle, "Assets", "StoreLogo.png")));

            // 2. Universal x64 + arm64 .msixbundle build
            RunScript(ScriptPath, [
                "-Version", "0.6.0",
                "-Publisher", "CN=vmlab-test",
                "-X64Exe", x64Exe,
                "-Arm64Exe", arm64Exe,
                "-OutDir", bundleOut,
                "-WorkDir", workBundle,
                "-MakeAppxPath", makeAppx,
            ]);
            var bundlePath = Path.Combine(bundleOut, "vmlab.msixbundle");
            Assert.True(File.Exists(bundlePath));

            var unbundled = Path.Combine(tmp, "unbundled");
            RunTool(makeAppx, ["unbundle", "/p", bundlePath, "/d", unbundled, "/o"]);
            Assert.True(File.Exists(Path.Combine(unbundled, "vmlab-x64.msix")));
            Assert.True(File.Exists(Path.Combine(unbundled, "vmlab-arm64.msix")));
            Assert.True(File.Exists(Path.Combine(unbundled, "AppxMetadata", "AppxBundleManifest.xml")));

            var bundleManifest = XDocument.Load(Path.Combine(unbundled, "AppxMetadata", "AppxBundleManifest.xml"));
            var arches = bundleManifest.Descendants()
                .Where(e => e.Name.LocalName == "Package")
                .Select(e => (string?)e.Attribute("Architecture"))
                .Where(a => a is not null)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("x64", arches);
            Assert.Contains("arm64", arches);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    static void RunScript(string script, string[] args)
    {
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.Environment.Remove("PSModulePath");
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
            psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var errTask = p.StandardError.ReadToEndAsync();
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = errTask.GetAwaiter().GetResult();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"Script failed (exit {p.ExitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
    }

    static void RunTool(string exe, string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var errTask = p.StandardError.ReadToEndAsync();
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = errTask.GetAwaiter().GetResult();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"{exe} failed (exit {p.ExitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
    }
}
