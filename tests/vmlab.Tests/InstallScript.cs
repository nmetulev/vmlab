using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

// Offline unit tests for root install.ps1: AST/safety invariants, arch detection, release URL validation,
// SHA256SUMS.txt parsing & mismatch rejection, Authenticode policy, setup argument forwarding, and PATH refresh.
public class InstallScript
{
    static readonly string RepoRoot = Path.GetFullPath(Path.Combine(Ps.Scripts, "..", ".."));
    static readonly string ScriptPath = Path.Combine(RepoRoot, "install.ps1");

    static string RunInstallFunctions(string[] functions, string call)
    {
        var path = ScriptPath.Replace("'", "''");
        var defs = string.Join(" ", functions.Select(f =>
            $". ([scriptblock]::Create($ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq '{f}' }}, $true).Extent.Text));"));
        var code = $"Set-StrictMode -Version Latest; $ErrorActionPreference = 'Stop'; $ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$null); {defs} {call}";
        return Ps.RunCode(code);
    }

    static string RunInstallFunction(string function, string call) =>
        RunInstallFunctions(new[] { function }, call);

    [Fact]
    public void InstallScriptParsesCleanlyAndEnforcesVerificationBeforeExecution()
    {
        var path = ScriptPath.Replace("'", "''");
        var res = JsonNode.Parse(Ps.RunCode(
            $"$errs = $null; $ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$errs); " +
            "$cmds = @($ast.FindAll({ param($a) $a -is [Management.Automation.Language.CommandAst] }, $true)); " +
            "$paramNames = @($ast.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath }); " +
            "$hasValidateSet = [bool]($ast.ParamBlock.Parameters | ForEach-Object { $_.Attributes } | Where-Object { $_.TypeName.Name -eq 'ValidateSet' }); " +
            "$strictMode = $cmds | Where-Object { $_.GetCommandName() -eq 'Set-StrictMode' } | Select-Object -First 1; " +
            "$hashCall = $cmds | Where-Object { $_.GetCommandName() -eq 'Assert-VmlabFileHash' } | Select-Object -First 1; " +
            "$sigCall = $cmds | Where-Object { $_.GetCommandName() -eq 'Assert-VmlabSignature' } | Select-Object -First 1; " +
            "$execCall = $cmds | Where-Object { $_.InvocationOperator -eq 'Ampersand' -and $_.Extent.Text -eq '& $exePath @setupArgs' } | Select-Object -First 1; " +
            "$trys = @($ast.FindAll({ param($a) $a -is [Management.Automation.Language.TryStatementAst] }, $true)); " +
            "$finallyCleanup = [bool]($trys | Where-Object { $_.Finally -and $_.Finally.Extent.Text -match 'Remove-Item' -and $_.Finally.Extent.Text -match '\\$tempDir' }); " +
            "$hasTls12 = $ast.Extent.Text -match 'SecurityProtocolType\\]::Tls12'; " +
            "$hasErrorActionStop = [bool]($ast.FindAll({ param($a) $a -is [Management.Automation.Language.AssignmentStatementAst] -and $a.Left.Extent.Text -eq '$ErrorActionPreference' -and $a.Right.Extent.Text -eq \"'Stop'\" }, $true)); " +
            "@{ " +
            "  parseErrors = $errs.Count; " +
            "  paramNames = $paramNames; " +
            "  hasValidateSet = $hasValidateSet; " +
            "  hasStrictMode = ($null -ne $strictMode); " +
            "  hasTls12 = $hasTls12; " +
            "  hasErrorActionStop = $hasErrorActionStop; " +
            "  hashBeforeExec = ($null -ne $hashCall -and $null -ne $execCall -and $hashCall.Extent.StartOffset -lt $execCall.Extent.StartOffset); " +
            "  sigBeforeExec = ($null -ne $sigCall -and $null -ne $execCall -and $sigCall.Extent.StartOffset -lt $execCall.Extent.StartOffset); " +
            "  finallyCleanup = $finallyCleanup " +
            "} | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(0, res["parseErrors"]!.GetValue<int>());
        var paramNames = res["paramNames"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "Version", "Eval", "Image", "Name", "Standby", "Force", "AllowUnsigned" }, paramNames);
        // Windows PowerShell 5.1 rejects [ValidateSet] on unbound params when executed via `irm ... | iex`.
        Assert.False(res["hasValidateSet"]!.GetValue<bool>());
        Assert.True(res["hasStrictMode"]!.GetValue<bool>());
        Assert.True(res["hasTls12"]!.GetValue<bool>());
        Assert.True(res["hasErrorActionStop"]!.GetValue<bool>());
        Assert.True(res["hashBeforeExec"]!.GetValue<bool>());
        Assert.True(res["sigBeforeExec"]!.GetValue<bool>());
        Assert.True(res["finallyCleanup"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("X64", "", "", "x64")]
    [InlineData("Arm64", "", "", "arm64")]
    [InlineData("", "AMD64", "x86", "x64")]
    [InlineData("", "ARM64", "x86", "arm64")]
    [InlineData("", "", "AMD64", "x64")]
    [InlineData("", "", "ARM64", "arm64")]
    public void ArchDetectionMaps64BitWindowsIncludingWow64Fallback(string osArch, string wow64, string procArch, string expected)
    {
        var actual = RunInstallFunction("Get-VmlabArch",
            $"Get-VmlabArch -OsArchitecture '{osArch}' -ProcessorArchitew6432 '{wow64}' -ProcessorArchitecture '{procArch}'");
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("X86", "", "")]
    [InlineData("Arm", "", "")]
    [InlineData("", "", "x86")]
    [InlineData("", "", "")]
    public void ArchDetectionRejectsUnsupportedArchitectures(string osArch, string wow64, string procArch)
    {
        var err = RunInstallFunction("Get-VmlabArch",
            $"try {{ $null = Get-VmlabArch -OsArchitecture '{osArch}' -ProcessorArchitew6432 '{wow64}' -ProcessorArchitecture '{procArch}'; 'OK' }} catch {{ $_.Exception.Message }}");
        Assert.Contains("Unsupported Windows CPU architecture", err);
    }

    [Theory]
    [InlineData("", "https://api.github.com/repos/nmetulev/vmlab/releases/latest")]
    [InlineData("v0.5.0", "https://api.github.com/repos/nmetulev/vmlab/releases/tags/v0.5.0")]
    [InlineData("0.5.0", "https://api.github.com/repos/nmetulev/vmlab/releases/tags/v0.5.0")]
    [InlineData("v0.5.0-rc1", "https://api.github.com/repos/nmetulev/vmlab/releases/tags/v0.5.0-rc1")]
    public void ReleaseApiUrlBuildsLatestOrTaggedEndpoint(string version, string expected)
    {
        var actual = RunInstallFunction("Get-VmlabReleaseApiUrl", $"Get-VmlabReleaseApiUrl -Version '{version}'");
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("../other/repo")]
    [InlineData("v0.5.0?foo=bar")]
    [InlineData("latest")]
    [InlineData("v1.0")]
    public void ReleaseApiUrlRejectsInvalidVersions(string version)
    {
        var err = RunInstallFunction("Get-VmlabReleaseApiUrl",
            $"try {{ $null = Get-VmlabReleaseApiUrl -Version '{version.Replace("'", "''")}'; 'OK' }} catch {{ $_.Exception.Message }}");
        Assert.Contains("Invalid version", err);
    }

    [Theory]
    [InlineData("https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe")]
    [InlineData("https://github.com/nmetulev/vmlab/releases/download/v0.5.0/SHA256SUMS.txt")]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-2e65be/12345/vmlab-x64.exe")]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/12345/vmlab-arm64.exe")]
    public void ReleaseUrlValidationAcceptsTrustedHttpsUrls(string url)
    {
        var result = RunInstallFunction("Assert-VmlabReleaseUrl",
            $"Assert-VmlabReleaseUrl -Url '{url}'; 'OK'");
        Assert.Equal("OK", result);
    }

    [Theory]
    [InlineData("http://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "non-HTTPS")]
    [InlineData("https://evil.example/vmlab-x64.exe", "untrusted host")]
    [InlineData("https://evilgithub.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "untrusted host")]
    [InlineData("https://github.com.evil.example/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "untrusted host")]
    [InlineData("https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1", "untrusted host")]
    [InlineData("https://user:pass@github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "embedded credentials")]
    [InlineData("https://github.com:8443/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "non-default port")]
    [InlineData("https://github.com/other/repo/releases/download/v0.5.0/vmlab-x64.exe", "outside")]
    [InlineData("https://github.com/nmetulev/vmlab/releases/download/../../../../other/repo/vmlab-x64.exe", "outside")]
    [InlineData("not-a-url", "Invalid download URL")]
    public void ReleaseUrlValidationRejectsUntrustedOrMalformedUrls(string url, string expectedFragment)
    {
        var err = RunInstallFunction("Assert-VmlabReleaseUrl",
            $"try {{ Assert-VmlabReleaseUrl -Url '{url.Replace("'", "''")}'; 'OK' }} catch {{ $_.Exception.Message }}");
        Assert.Contains(expectedFragment, err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReleaseAssetLookupResolvesTrustedAssetAndRejectsMissingOrUntrusted()
    {
        var res = JsonNode.Parse(RunInstallFunctions(new[] { "Assert-VmlabReleaseUrl", "Get-VmlabReleaseAssetUrl" },
            "$rel = [pscustomobject]@{ assets = @(" +
            "  [pscustomobject]@{ name = 'vmlab-x64.exe'; browser_download_url = 'https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe' }," +
            "  [pscustomobject]@{ name = 'evil.exe'; browser_download_url = 'https://evil.example/evil.exe' }" +
            ") }; " +
            "$ok = Get-VmlabReleaseAssetUrl -Release $rel -AssetName 'VMLAB-X64.EXE'; " +
            "$missing = try { $null = Get-VmlabReleaseAssetUrl -Release $rel -AssetName 'vmlab-arm64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$badHost = try { $null = Get-VmlabReleaseAssetUrl -Release $rel -AssetName 'evil.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "@{ ok = $ok; missing = $missing; badHost = $badHost } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal("https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", res["ok"]!.GetValue<string>());
        Assert.Contains("does not contain asset 'vmlab-arm64.exe'", res["missing"]!.GetValue<string>());
        Assert.Contains("untrusted host", res["badHost"]!.GetValue<string>());
    }

    [Fact]
    public void Sha256SumsParsingMatchesExactFilenameCaseInsensitivelyAndRejectsInvalidCases()
    {
        const string hashX64 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string hashArm = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

        var res = JsonNode.Parse(RunInstallFunction("Get-VmlabExpectedHash",
            $"$sums = \"{hashArm.ToUpperInvariant()}  vmlab-arm64.exe`r`n{hashX64}  *VMLAB-X64.EXE`r`n{hashArm}  vmlab-x64.exe.sig`r`n\"; " +
            "$x64 = Get-VmlabExpectedHash -SumsContent $sums -AssetName 'vmlab-x64.exe'; " +
            "$arm = Get-VmlabExpectedHash -SumsContent $sums -AssetName 'vmlab-arm64.exe'; " +
            "$missing = try { $null = Get-VmlabExpectedHash -SumsContent $sums -AssetName 'other.exe'; 'OK' } catch { $_.Exception.Message }; " +
            $"$partial = try {{ $null = Get-VmlabExpectedHash -SumsContent \"{hashX64}  prefix-vmlab-x64.exe\" -AssetName 'vmlab-x64.exe'; 'OK' }} catch {{ $_.Exception.Message }}; " +
            "$shortHash = try { $null = Get-VmlabExpectedHash -SumsContent \"deadbeef  vmlab-x64.exe\" -AssetName 'vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            $"$conflict = try {{ $null = Get-VmlabExpectedHash -SumsContent \"{hashX64}  vmlab-x64.exe`n{hashArm}  vmlab-x64.exe\" -AssetName 'vmlab-x64.exe'; 'OK' }} catch {{ $_.Exception.Message }}; " +
            "@{ x64 = $x64; arm = $arm; missing = $missing; partial = $partial; shortHash = $shortHash; conflict = $conflict } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(hashX64, res["x64"]!.GetValue<string>());
        Assert.Equal(hashArm, res["arm"]!.GetValue<string>());
        Assert.Contains("does not contain a valid SHA-256 entry", res["missing"]!.GetValue<string>());
        Assert.Contains("does not contain a valid SHA-256 entry", res["partial"]!.GetValue<string>());
        Assert.Contains("does not contain a valid SHA-256 entry", res["shortHash"]!.GetValue<string>());
        Assert.Contains("conflicting hashes", res["conflict"]!.GetValue<string>());
    }

    [Fact]
    public void FileHashAssertionAcceptsMatchingFileAndRejectsMismatch()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"vmlab-test-{Guid.NewGuid():N}.bin");
        try
        {
            var payload = "vmlab-installer-hash-test"u8.ToArray();
            File.WriteAllBytes(tempFile, payload);
            var goodHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            var badHash = new string('0', 64);
            var escaped = tempFile.Replace("'", "''");

            var res = JsonNode.Parse(RunInstallFunction("Assert-VmlabFileHash",
                $"Assert-VmlabFileHash -FilePath '{escaped}' -ExpectedHash '{goodHash.ToUpperInvariant()}'; " +
                $"$mismatch = try {{ Assert-VmlabFileHash -FilePath '{escaped}' -ExpectedHash '{badHash}'; 'OK' }} catch {{ $_.Exception.Message }}; " +
                $"$badFmt = try {{ Assert-VmlabFileHash -FilePath '{escaped}' -ExpectedHash 'not-hex'; 'OK' }} catch {{ $_.Exception.Message }}; " +
                "@{ ok = $true; mismatch = $mismatch; badFmt = $badFmt } | ConvertTo-Json -Compress"))!.AsObject();

            Assert.True(res["ok"]!.GetValue<bool>());
            Assert.Contains("SHA-256 mismatch", res["mismatch"]!.GetValue<string>());
            Assert.Contains(badHash, res["mismatch"]!.GetValue<string>());
            Assert.Contains(goodHash, res["mismatch"]!.GetValue<string>());
            Assert.Contains("Invalid expected SHA-256 hash", res["badFmt"]!.GetValue<string>());
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AuthenticodeVerificationRequiresValidUnlessAllowUnsignedOnNotSigned()
    {
        var res = JsonNode.Parse(RunInstallFunction("Assert-VmlabSignature",
            "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK' }; " +
            "function Get-AuthenticodeSignature { [CmdletBinding()] param([string]$LiteralPath) $script:mockSig }; " +
            "Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; " +
            "$script:mockSig = [pscustomobject]@{ Status = 'NotSigned'; StatusMessage = 'Not signed' }; " +
            "$unsignedBlocked = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$warnings = $null; Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe' -AllowUnsigned -WarningVariable warnings -WarningAction SilentlyContinue; " +
            "$script:mockSig = [pscustomobject]@{ Status = 'HashMismatch'; StatusMessage = 'Tampered' }; " +
            "$tamperedBlocked = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe' -AllowUnsigned; 'OK' } catch { $_.Exception.Message }; " +
            "@{ unsignedBlocked = $unsignedBlocked; unsignedWarning = ($warnings -join ' '); tamperedBlocked = $tamperedBlocked } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Contains("-AllowUnsigned", res["unsignedBlocked"]!.GetValue<string>());
        Assert.Contains("Skipping Authenticode verification", res["unsignedWarning"]!.GetValue<string>());
        Assert.Contains("HashMismatch", res["tamperedBlocked"]!.GetValue<string>());
    }

    [Fact]
    public void SetupArgumentsForwardSupportedFlagsAndRejectInvalidCombinations()
    {
        var res = JsonNode.Parse(RunInstallFunction("Get-VmlabSetupArguments",
            "$bare = @(Get-VmlabSetupArguments); " +
            "$evalArgs = @(Get-VmlabSetupArguments -Eval -Name 'win11-eval' -Standby ON -Force); " +
            "$imgArgs = @(Get-VmlabSetupArguments -Image 'C:\\My Images\\win11.iso' -Name 'custom' -Standby off); " +
            "$bothErr = try { $null = Get-VmlabSetupArguments -Eval -Image 'a.iso'; 'OK' } catch { $_.Exception.Message }; " +
            "$nameOnlyErr = try { $null = Get-VmlabSetupArguments -Name 'win11'; 'OK' } catch { $_.Exception.Message }; " +
            "$badStandbyErr = try { $null = Get-VmlabSetupArguments -Standby maybe; 'OK' } catch { $_.Exception.Message }; " +
            "@{ bare = $bare; evalArgs = $evalArgs; imgArgs = $imgArgs; bothErr = $bothErr; nameOnlyErr = $nameOnlyErr; badStandbyErr = $badStandbyErr } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal(new[] { "setup" }, res["bare"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--eval", "--name", "win11-eval", "--standby", "on", "--force" },
            res["evalArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--image", @"C:\My Images\win11.iso", "--name", "custom", "--standby", "off" },
            res["imgArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("either -Eval or -Image", res["bothErr"]!.GetValue<string>());
        Assert.Contains("-Name requires -Eval or -Image", res["nameOnlyErr"]!.GetValue<string>());
        Assert.Contains("-Standby must be 'on' or 'off'", res["badStandbyErr"]!.GetValue<string>());
    }

    [Fact]
    public void PathRefreshInstallDirAndNextStepHandleEdgeCases()
    {
        var res = JsonNode.Parse(RunInstallFunctions(new[] { "Get-VmlabInstallDir", "Add-VmlabPathEntry", "Get-VmlabNextStepMessage" },
            "$dirWow64 = Get-VmlabInstallDir -ProgramW6432 'C:\\Program Files' -ProgramFiles 'C:\\Program Files (x86)'; " +
            "$dirFallback = Get-VmlabInstallDir -ProgramW6432 '' -ProgramFiles 'C:\\Program Files'; " +
            "$added = Add-VmlabPathEntry -CurrentPath 'C:\\Windows\\System32;' -Directory 'C:\\Program Files\\vmlab'; " +
            "$dedup = Add-VmlabPathEntry -CurrentPath 'C:\\Windows;c:\\program files\\vmlab\\;C:\\Tools' -Directory 'C:\\Program Files\\vmlab'; " +
            "$empty = Add-VmlabPathEntry -CurrentPath '' -Directory 'C:\\Program Files\\vmlab'; " +
            "$nextReady = Get-VmlabNextStepMessage -HasImageFlag -Arch 'x64'; " +
            "$nextX64 = Get-VmlabNextStepMessage -Arch 'x64'; " +
            "$nextArm = Get-VmlabNextStepMessage -Arch 'arm64'; " +
            "@{ dirWow64 = $dirWow64; dirFallback = $dirFallback; added = $added; dedup = $dedup; empty = $empty; nextReady = $nextReady; nextX64 = $nextX64; nextArm = $nextArm } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(@"C:\Program Files\vmlab", res["dirWow64"]!.GetValue<string>());
        Assert.Equal(@"C:\Program Files\vmlab", res["dirFallback"]!.GetValue<string>());
        Assert.Equal(@"C:\Windows\System32;C:\Program Files\vmlab", res["added"]!.GetValue<string>());
        Assert.Equal(@"C:\Windows;c:\program files\vmlab\;C:\Tools", res["dedup"]!.GetValue<string>());
        Assert.Equal(@"C:\Program Files\vmlab", res["empty"]!.GetValue<string>());
        Assert.Contains("vmlab new", res["nextReady"]!.GetValue<string>());
        Assert.Contains("vmlab setup --eval", res["nextX64"]!.GetValue<string>());
        Assert.Contains("vmlab setup --image", res["nextArm"]!.GetValue<string>());
    }

    [Fact]
    public void EndToEndOfflineFlowSupportsIexAndScriptBlockAndCleansTempOnHashMismatch()
    {
        var path = ScriptPath.Replace("'", "''");
        var res = JsonNode.Parse(Ps.RunCode(
            $"$raw = [IO.File]::ReadAllText('{path}'); " +
            "$script:seenUris = [System.Collections.Generic.List[string]]::new(); " +
            "$script:createdDirs = [System.Collections.Generic.List[string]]::new(); " +
            "function Write-Host { param([Parameter(ValueFromRemainingArguments=$true)]$m) }; " +
            "function Invoke-RestMethod { [CmdletBinding()] param([string]$Uri, [hashtable]$Headers) $script:seenUris.Add($Uri); throw 'MOCK_NETWORK_STOP' }; " +
            "$iexErr = try { $raw | Invoke-Expression; 'OK' } catch { $_.Exception.Message }; " +
            "$leakedHelper = [bool](Get-Command Get-VmlabArch -ErrorAction SilentlyContinue); " +
            "$sbErr = try { & ([scriptblock]::Create($raw)) -Version 'v0.5.0' -Eval -Name 'testimg' -Standby off -Force; 'OK' } catch { $_.Exception.Message }; " +
            "function Invoke-RestMethod { [CmdletBinding()] param([string]$Uri, [hashtable]$Headers) " +
            "  [pscustomobject]@{ tag_name = 'v0.5.0'; assets = @(" +
            "    [pscustomobject]@{ name = 'vmlab-x64.exe'; browser_download_url = 'https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe' }," +
            "    [pscustomobject]@{ name = 'vmlab-arm64.exe'; browser_download_url = 'https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-arm64.exe' }," +
            "    [pscustomobject]@{ name = 'SHA256SUMS.txt'; browser_download_url = 'https://github.com/nmetulev/vmlab/releases/download/v0.5.0/SHA256SUMS.txt' }" +
            "  ) } }; " +
            "function Invoke-WebRequest { [CmdletBinding()] param([string]$Uri, [string]$OutFile, [hashtable]$Headers, [switch]$UseBasicParsing) " +
            "  $script:createdDirs.Add([IO.Path]::GetDirectoryName($OutFile)); " +
            "  if ($OutFile -like '*SHA256SUMS.txt') { [IO.File]::WriteAllText($OutFile, ('0' * 64) + '  vmlab-x64.exe' + \"`n\" + ('0' * 64) + '  vmlab-arm64.exe') } " +
            "  else { [IO.File]::WriteAllText($OutFile, 'not-a-valid-binary') } }; " +
            "$mismatchErr = try { & ([scriptblock]::Create($raw)) -Version 'v0.5.0'; 'OK' } catch { $_.Exception.Message }; " +
            "$tempDir = $script:createdDirs | Select-Object -First 1; " +
            "$tempStillExists = [bool]($tempDir -and (Test-Path -LiteralPath $tempDir)); " +
            "@{ iexErr = $iexErr; sbErr = $sbErr; uris = $script:seenUris; leakedHelper = $leakedHelper; mismatchErr = $mismatchErr; tempDir = $tempDir; tempStillExists = $tempStillExists } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal("MOCK_NETWORK_STOP", res["iexErr"]!.GetValue<string>());
        Assert.Equal("MOCK_NETWORK_STOP", res["sbErr"]!.GetValue<string>());
        Assert.Equal(new[]
        {
            "https://api.github.com/repos/nmetulev/vmlab/releases/latest",
            "https://api.github.com/repos/nmetulev/vmlab/releases/tags/v0.5.0"
        }, res["uris"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(res["leakedHelper"]!.GetValue<bool>());
        Assert.Contains("SHA-256 mismatch", res["mismatchErr"]!.GetValue<string>());
        Assert.Contains("vmlab-install-", res["tempDir"]!.GetValue<string>());
        Assert.False(res["tempStillExists"]!.GetValue<bool>());
    }
}
