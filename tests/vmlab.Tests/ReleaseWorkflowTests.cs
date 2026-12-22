using System.Diagnostics;
using System.Security.Cryptography;
using System.Xml.Linq;
using Xunit;

namespace Vmlab.Tests;

public class ReleaseWorkflowTests
{
    static readonly string RepoRoot = Path.GetFullPath(Path.Combine(Ps.Scripts, "..", ".."));
    static readonly string ReleaseWorkflowPath = Path.Combine(RepoRoot, ".github", "workflows", "release.yml");
    static readonly string CsprojPath = Path.Combine(RepoRoot, "src", "vmlab.csproj");
    static readonly string UiCsprojPath = Path.Combine(RepoRoot, "ui", "vmlab-ui.csproj");

    static readonly string[] AllSigningVars =
    [
        "AZURE_CLIENT_ID",
        "AZURE_TENANT_ID",
        "AZURE_SUBSCRIPTION_ID",
        "ARTIFACT_SIGNING_ENDPOINT",
        "ARTIFACT_SIGNING_ACCOUNT",
        "ARTIFACT_SIGNING_PROFILE",
    ];

    static string ExtractStepBlock(string stepName)
    {
        var lines = File.ReadAllLines(ReleaseWorkflowPath);
        int stepLine = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() == $"- name: {stepName}")
            {
                stepLine = i;
                break;
            }
        }
        Assert.True(stepLine >= 0, $"Could not find step '{stepName}' in release.yml.");

        int stepIndent = lines[stepLine].TakeWhile(c => c == ' ').Count();
        var blockLines = new List<string> { lines[stepLine] };
        for (int i = stepLine + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!string.IsNullOrWhiteSpace(line))
            {
                int leading = line.TakeWhile(c => c == ' ').Count();
                if (leading < stepIndent)
                    break;
                if (leading == stepIndent && line.TrimStart().StartsWith("- ", StringComparison.Ordinal))
                    break;
            }
            blockLines.Add(line);
        }

        return string.Join("\n", blockLines).TrimEnd();
    }

    static string ExtractStepRunScript(string stepName)
    {
        var lines = File.ReadAllLines(ReleaseWorkflowPath);
        int stepLine = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() == $"- name: {stepName}")
            {
                stepLine = i;
                break;
            }
        }
        Assert.True(stepLine >= 0, $"Could not find step '{stepName}' in release.yml.");

        int runLine = -1;
        for (int i = stepLine + 1; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith("- name:", StringComparison.Ordinal) || trimmed.StartsWith("- uses:", StringComparison.Ordinal))
                break;
            if (trimmed == "run: |")
            {
                runLine = i;
                break;
            }
        }
        Assert.True(runLine >= 0, $"Step '{stepName}' does not have a multiline 'run: |' block.");

        int? indent = null;
        var scriptLines = new List<string>();
        for (int i = runLine + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                scriptLines.Add("");
                continue;
            }
            int leading = line.TakeWhile(c => c == ' ').Count();
            indent ??= leading;
            if (leading < indent.Value)
                break;
            scriptLines.Add(line[indent.Value..]);
        }

        var script = string.Join("\n", scriptLines).TrimEnd();
        Assert.False(string.IsNullOrWhiteSpace(script), $"Extracted empty script for step '{stepName}'.");
        return script;
    }

    static (int ExitCode, string Stdout, string Stderr) RunPowerShellScript(
        string script,
        string workingDirectory,
        Dictionary<string, string?>? env = null)
    {
        var tempScript = Path.Combine(workingDirectory, $"test-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(tempScript, "Set-StrictMode -Version Latest\n$ErrorActionPreference = 'Stop'\n" + script);
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", tempScript })
                psi.ArgumentList.Add(arg);
            psi.Environment.Remove("PSModulePath");
            if (env is not null)
            {
                foreach (var (k, v) in env)
                {
                    if (v is null) psi.Environment.Remove(k);
                    else psi.Environment[k] = v;
                }
            }
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, stdout.Trim(), stderr.Trim());
        }
        finally
        {
            if (File.Exists(tempScript)) File.Delete(tempScript);
        }
    }

    static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"vmlab-release-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    static string WriteDistArtifacts(string dir, string[]? omitFiles = null, string? omitHashForFile = null)
    {
        var omit = new HashSet<string>(omitFiles ?? [], StringComparer.OrdinalIgnoreCase);
        var dist = Path.Combine(dir, "dist");
        Directory.CreateDirectory(dist);

        var signedFiles = new[] { "vmlab-x64.msi", "vmlab-arm64.msi" };
        var sumLines = new List<string>();
        foreach (var file in signedFiles)
        {
            var content = System.Text.Encoding.UTF8.GetBytes($"dummy-{file}");
            var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            if (!omit.Contains(file))
                File.WriteAllBytes(Path.Combine(dist, file), content);
            if (!string.Equals(omitHashForFile, file, StringComparison.OrdinalIgnoreCase))
                sumLines.Add($"{hash}  {file}");
        }

        if (!omit.Contains("SHA256SUMS.txt"))
            File.WriteAllLines(Path.Combine(dist, "SHA256SUMS.txt"), sumLines);

        return dist;
    }

    [Fact]
    public void CsprojVersionMatchesProgramVersion()
    {
        foreach (var path in new[] { CsprojPath, UiCsprojPath })
        {
            var doc = XDocument.Load(path);
            var csprojVersion = doc.Root?
                .Elements("PropertyGroup")
                .Elements("Version")
                .Select(e => e.Value.Trim())
                .FirstOrDefault(v => !string.IsNullOrEmpty(v));

            Assert.Equal(Program.Version, csprojVersion);
        }
    }

    [Theory]
    [InlineData("0.7.0", "0.7.0", "0.7.0", "v0.7.0", true)]
    [InlineData("0.7.0-rc1", "0.7.0-rc1", "0.7.0-rc1", "v0.7.0-rc1", true)]
    [InlineData("0.7.0", "0.7.0", "0.7.0", "v0.7.0-rc1", false)]
    [InlineData("0.7.0-rc1", "0.7.0-rc1", "0.7.0-rc1", "v0.7.0", false)]
    [InlineData("0.7.0", "0.7.0", "0.7.0", "V0.7.0", false)]
    [InlineData("0.7.0-rc1", "0.5.0", "0.7.0-rc1", "v0.7.0-rc1", false)]
    [InlineData("0.7.0-rc1", "0.7.0-rc1", "0.7.0", "v0.7.0-rc1", false)]
    public void TagVersionCheckRequiresExactAgreementWithProgramAndCsproj(
        string programVersion,
        string csprojVersion,
        string uiCsprojVersion,
        string tag,
        bool shouldPass)
    {
        var dir = CreateTempDir();
        try
        {
            var src = Path.Combine(dir, "src");
            var ui = Path.Combine(dir, "ui");
            Directory.CreateDirectory(src);
            Directory.CreateDirectory(ui);
            File.WriteAllText(Path.Combine(src, "Program.cs"), $"namespace Vmlab; static class Program {{ public const string Version = \"{programVersion}\"; }}");
            File.WriteAllText(Path.Combine(src, "vmlab.csproj"), $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><Version>{csprojVersion}</Version></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(ui, "vmlab-ui.csproj"), $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><Version>{uiCsprojVersion}</Version></PropertyGroup></Project>");

            var script = ExtractStepRunScript("Check the tag matches the version");
            var (exitCode, _, stderr) = RunPowerShellScript(script, dir, new() { ["TAG"] = tag });

            if (shouldPass)
                Assert.True(exitCode == 0, $"Expected exact match to pass, but failed: {stderr}");
            else
                Assert.NotEqual(0, exitCode);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("ARTIFACT_SIGNING_PROFILE", false)]
    [InlineData("AZURE_CLIENT_ID", false)]
    [InlineData("ALL", false)]
    public void CheckSigningSettingsFailsReleaseWhenAnySettingIsMissing(string? missingVar, bool shouldPass)
    {
        var dir = CreateTempDir();
        try
        {
            var outputFile = Path.Combine(dir, "github_output.txt");
            var env = new Dictionary<string, string?> { ["GITHUB_OUTPUT"] = outputFile };
            foreach (var name in AllSigningVars)
            {
                bool isMissing = missingVar == "ALL" || string.Equals(missingVar, name, StringComparison.Ordinal);
                env[name] = isMissing ? "false" : "true";
            }

            var script = ExtractStepRunScript("Check signing settings");
            var (exitCode, _, stderr) = RunPowerShellScript(script, dir, env);

            if (shouldPass)
            {
                Assert.True(exitCode == 0, $"Expected all signing settings present to pass, got: {stderr}");
                Assert.Contains("enabled=true", File.ReadAllText(outputFile));
            }
            else
            {
                Assert.NotEqual(0, exitCode);
                Assert.Contains("enabled=false", File.ReadAllText(outputFile));
                if (missingVar != "ALL")
                    Assert.Contains(missingVar!, stderr);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void VerifyRequiredReleaseArtifactsPassesWhenSignedAndComplete()
    {
        var dir = CreateTempDir();
        try
        {
            WriteDistArtifacts(dir);
            var stub = "function Get-AuthenticodeSignature([string]$FilePath) { [pscustomobject]@{ Status = 'Valid'; TimeStamperCertificate = [pscustomobject]@{ Subject = 'CN=Timestamp' } } }\n";
            var script = stub + ExtractStepRunScript("Verify required release artifacts");

            var (exitCode, _, stderr) = RunPowerShellScript(script, dir, new() { ["SIGNED"] = "true" });
            Assert.True(exitCode == 0, $"Expected valid signed artifacts to pass, got: {stderr}");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("false", null, null, "Valid", true, null)]
    [InlineData("true", "vmlab-x64.msi", null, "Valid", true, null)]
    [InlineData("true", "vmlab-arm64.msi", null, "Valid", true, null)]
    [InlineData("true", "SHA256SUMS.txt", null, "Valid", true, null)]
    [InlineData("true", null, "vmlab-x64.msi", "NotSigned", true, null)]
    [InlineData("true", null, "vmlab-arm64.msi", "NotSigned", true, null)]
    [InlineData("true", null, null, "Valid", false, null)]
    [InlineData("true", null, null, "Valid", true, "vmlab-x64.msi")]
    [InlineData("true", null, null, "Valid", true, "vmlab-arm64.msi")]
    public void VerifyRequiredReleaseArtifactsRejectsUnsignedMissingOrUnhashedAssets(
        string signedEnv,
        string? missingFile,
        string? badSigFile,
        string badSigStatus,
        bool hasTimestamp,
        string? omitHashForFile)
    {
        var dir = CreateTempDir();
        try
        {
            WriteDistArtifacts(dir, missingFile is null ? null : [missingFile], omitHashForFile);
            var tsExpr = hasTimestamp ? "[pscustomobject]@{ Subject = 'CN=Timestamp' }" : "$null";
            var badMatch = badSigFile is null ? "$false" : $"$FilePath -like '*{badSigFile}'";
            var stub = $@"
function Get-AuthenticodeSignature([string]$FilePath) {{
  $st = if ({badMatch}) {{ '{badSigStatus}' }} else {{ 'Valid' }}
  [pscustomobject]@{{ Status = $st; TimeStamperCertificate = {tsExpr} }}
}}
";
            var script = stub + ExtractStepRunScript("Verify required release artifacts");
            var (exitCode, _, _) = RunPowerShellScript(script, dir, new() { ["SIGNED"] = signedEnv });
            Assert.NotEqual(0, exitCode);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("vmlab-x64.msi", true, false)]
    [InlineData("vmlab-arm64.msi", true, false)]
    [InlineData(null, false, false)]
    public void CheckMsiSignaturesStepValidatesBothInstallers(string? badSigFile, bool hasTimestamp, bool shouldPass)
    {
        var dir = CreateTempDir();
        try
        {
            var tsExpr = hasTimestamp ? "[pscustomobject]@{ Subject = 'CN=Timestamp' }" : "$null";
            var badMatch = badSigFile is null ? "$false" : $"$FilePath -like '*{badSigFile}'";
            var stub = $@"
function Get-AuthenticodeSignature([string]$FilePath) {{
  $st = if ({badMatch}) {{ 'NotSigned' }} else {{ 'Valid' }}
  [pscustomobject]@{{ Status = $st; SignerCertificate = [pscustomobject]@{{ Subject = 'CN=vmlab' }}; TimeStamperCertificate = {tsExpr} }}
}}
";
            var script = stub + ExtractStepRunScript("Check MSI signatures");
            var (exitCode, stdout, stderr) = RunPowerShellScript(script, dir);
            if (shouldPass)
            {
                Assert.True(exitCode == 0, $"Expected valid signatures to pass, got: {stderr}");
                Assert.Contains("dist\\vmlab-x64.msi", stdout);
                Assert.Contains("dist\\vmlab-arm64.msi", stdout);
            }
            else
            {
                Assert.NotEqual(0, exitCode);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("v0.9.0", "--latest")]
    [InlineData("v0.9.0-rc1", "--prerelease")]
    public void CreateReleaseStepPublishesMsiInstallersAndChecksumsAndRejectsUnsigned(string tag, string expectedKindFlag)
    {
        var dir = CreateTempDir();
        try
        {
            var stepScript = ExtractStepRunScript("Create the release");
            var stub = "function gh { Write-Output ($args -join '|') }\n";

            // Unsigned release must fail without calling gh.
            var (unsignedExit, unsignedOut, _) = RunPowerShellScript(
                stub + stepScript,
                dir,
                new() { ["SIGNED"] = "false", ["TAG"] = tag });
            Assert.NotEqual(0, unsignedExit);
            Assert.Equal("", unsignedOut);

            // Signed release must pass both MSI installers and SHA256SUMS.txt only.
            var (signedExit, signedOut, signedErr) = RunPowerShellScript(
                stub + stepScript,
                dir,
                new() { ["SIGNED"] = "true", ["TAG"] = tag });
            Assert.True(signedExit == 0, $"Expected signed release creation to succeed, got: {signedErr}");

            var args = signedOut.Split('|');
            Assert.Contains("dist\\vmlab-x64.msi", args);
            Assert.Contains("dist\\vmlab-arm64.msi", args);
            Assert.Contains("dist\\SHA256SUMS.txt", args);
            Assert.DoesNotContain("dist\\vmlab-x64.exe", args);
            Assert.DoesNotContain("dist\\vmlab-arm64.exe", args);
            Assert.DoesNotContain("dist\\vmlab-x64.msix", args);
            Assert.DoesNotContain("dist\\vmlab-arm64.msix", args);
            Assert.Contains(expectedKindFlag, args);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WorkflowKeepsUnsignedBuildOnDispatchAndGatesReleaseToTags()
    {
        var yaml = File.ReadAllText(ReleaseWorkflowPath);
        Assert.Contains("workflow_dispatch:", yaml);
        Assert.Contains("name: vmlab-unsigned", yaml);
        Assert.Contains("if: github.ref_type == 'tag' && startsWith(github.ref_name, 'v')", yaml);
        Assert.DoesNotContain("The release will be unsigned", yaml);
        Assert.DoesNotContain("StartsWith(\"$version-\")", yaml);
        Assert.DoesNotContain("msix", yaml, StringComparison.OrdinalIgnoreCase);

        // Verify Sign MSI installers step explicitly signs both per-architecture .msi files.
        var signBlock = ExtractStepBlock("Sign MSI installers");
        Assert.Contains("uses: azure/artifact-signing-action@v2", signBlock);
        Assert.Contains(@"${{ github.workspace }}\dist\vmlab-x64.msi", signBlock);
        Assert.Contains(@"${{ github.workspace }}\dist\vmlab-arm64.msi", signBlock);
    }

    [Fact]
    public void BuildScriptSumsAndMsiStepsMatchReleaseGate()
    {
        var dir = CreateTempDir();
        try
        {
            File.Copy(Path.Combine(RepoRoot, "build.ps1"), Path.Combine(dir, "build.ps1"));
            var msiDir = Path.Combine(dir, "packaging", "msi");
            Directory.CreateDirectory(msiDir);
            File.Copy(Path.Combine(RepoRoot, "packaging", "msi", "Build-Msi.ps1"), Path.Combine(msiDir, "Build-Msi.ps1"));
            File.Copy(Path.Combine(RepoRoot, "packaging", "msi", "vmlab.wxs"), Path.Combine(msiDir, "vmlab.wxs"));
            var scriptsDir = Path.Combine(dir, "src", "scripts");
            Directory.CreateDirectory(scriptsDir);
            File.WriteAllText(Path.Combine(scriptsDir, "vmlab-core.ps1"), "# dummy");

            var dist = Path.Combine(dir, "dist");
            Directory.CreateDirectory(dist);
            var expectedFiles = new[] { "vmlab-x64.msi", "vmlab-arm64.msi" };
            foreach (var f in expectedFiles)
                File.WriteAllText(Path.Combine(dist, f), $"dummy-{f}");
            // Decoy files must be excluded from SHA256SUMS.txt.
            File.WriteAllText(Path.Combine(dist, "vmlab-x64.exe"), "decoy-exe");
            File.WriteAllText(Path.Combine(dist, "vmlab-x64.msix"), "decoy-msix");

            // 1. build.ps1 -Step Sums hashes .msi only and satisfies the release artifact gate.
            var (sumsExit, _, sumsErr) = RunPowerShellScript(@"& '.\build.ps1' -Step Sums", dir);
            Assert.True(sumsExit == 0, $"build.ps1 -Step Sums failed: {sumsErr}");

            var sumsText = File.ReadAllText(Path.Combine(dist, "SHA256SUMS.txt"));
            foreach (var f in expectedFiles)
                Assert.Contains($"  {f}", sumsText);
            Assert.DoesNotContain(".exe", sumsText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".msix", sumsText, StringComparison.OrdinalIgnoreCase);

            var validSigStub = "function Get-AuthenticodeSignature([string]$FilePath) { [pscustomobject]@{ Status = 'Valid'; TimeStamperCertificate = [pscustomobject]@{ Subject = 'CN=Timestamp' } } }\n";
            var (gateExit, _, gateErr) = RunPowerShellScript(
                validSigStub + ExtractStepRunScript("Verify required release artifacts"),
                dir,
                new() { ["SIGNED"] = "true" });
            Assert.True(gateExit == 0, $"Release gate rejected build.ps1 -Step Sums output: {gateErr}");

            // 2. build.ps1 -Step Msi fails fast if either arch exe is missing.
            Directory.CreateDirectory(Path.Combine(dir, "out", "x64"));
            Directory.CreateDirectory(Path.Combine(dir, "out", "arm64"));
            Directory.CreateDirectory(Path.Combine(dir, "out", "ui-x64"));
            Directory.CreateDirectory(Path.Combine(dir, "out", "ui-arm64"));
            File.WriteAllText(Path.Combine(dir, "out", "x64", "vmlab.exe"), "dummy");
            File.WriteAllText(Path.Combine(dir, "out", "ui-x64", "vmlab-ui.exe"), "dummy");
            File.WriteAllText(Path.Combine(dir, "out", "ui-arm64", "vmlab-ui.exe"), "dummy");

            var (missArmExit, _, missArmErr) = RunPowerShellScript(@"& '.\build.ps1' -Step Msi -Version 'v0.9.0'", dir);
            Assert.NotEqual(0, missArmExit);
            Assert.Contains("arm64 executable not found", missArmErr, StringComparison.OrdinalIgnoreCase);

            File.WriteAllText(Path.Combine(dir, "out", "arm64", "vmlab.exe"), "dummy");
            File.Delete(Path.Combine(dir, "out", "x64", "vmlab.exe"));
            var (missX64Exit, _, missX64Err) = RunPowerShellScript(@"& '.\build.ps1' -Step Msi -Version 'v0.9.0'", dir);
            Assert.NotEqual(0, missX64Exit);
            Assert.Contains("x64 executable not found", missX64Err, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
