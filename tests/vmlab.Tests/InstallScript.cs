using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

// Offline unit and end-to-end regression tests for root install.ps1.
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
    public void InstallScriptParsesCleanlyAndDeclaresExpectedParametersAndHelp()
    {
        var path = ScriptPath.Replace("'", "''");
        var res = JsonNode.Parse(Ps.RunCode(
            $"$errs = $null; $ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$errs); " +
            "$cmds = @($ast.FindAll({ param($a) $a -is [Management.Automation.Language.CommandAst] }, $true)); " +
            "$paramNames = @($ast.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath }); " +
            "$hasValidateSet = [bool]($ast.ParamBlock.Parameters | ForEach-Object { $_.Attributes } | Where-Object { $_.TypeName.Name -eq 'ValidateSet' }); " +
            "$strictMode = $cmds | Where-Object { $_.GetCommandName() -eq 'Set-StrictMode' } | Select-Object -First 1; " +
            "$hasErrorActionStop = [bool]($ast.FindAll({ param($a) $a -is [Management.Automation.Language.AssignmentStatementAst] -and $a.Left.Extent.Text -eq '$ErrorActionPreference' -and $a.Right.Extent.Text -eq \"'Stop'\" }, $true)); " +
            "$help = $ast.GetHelpContent(); " +
            "$documentedParams = @($help.Parameters.Keys); " +
            "@{ " +
            "  parseErrors = $errs.Count; " +
            "  paramNames = $paramNames; " +
            "  hasValidateSet = $hasValidateSet; " +
            "  hasStrictMode = ($null -ne $strictMode); " +
            "  hasErrorActionStop = $hasErrorActionStop; " +
            "  documentedParams = $documentedParams; " +
            "  exampleCount = @($help.Examples).Count " +
            "} | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(0, res["parseErrors"]!.GetValue<int>());
        var paramNames = res["paramNames"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "Version", "Eval", "Image", "Name", "Standby", "Force", "AllowUnsigned" }, paramNames);
        // Windows PowerShell 5.1 rejects [ValidateSet] on unbound params when executed via `irm ... | iex`.
        Assert.False(res["hasValidateSet"]!.GetValue<bool>());
        Assert.True(res["hasStrictMode"]!.GetValue<bool>());
        Assert.True(res["hasErrorActionStop"]!.GetValue<bool>());
        var documented = new HashSet<string>(res["documentedParams"]!.AsArray().Select(n => n!.GetValue<string>()), StringComparer.OrdinalIgnoreCase);
        foreach (var p in paramNames) Assert.Contains(p, documented);
        Assert.True(res["exampleCount"]!.GetValue<int>() >= 4);

        // If PowerShell 7 (pwsh) is installed, verify zero parse errors there too.
        var pwshPath = FindOnPath("pwsh.exe");
        if (pwshPath is not null)
        {
            var psi = new ProcessStartInfo(pwshPath) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", $"$e=$null; $null=[Management.Automation.Language.Parser]::ParseFile('{path}',[ref]$null,[ref]$e); $e.Count" })
                psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd().Trim();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0 && stderr.Length == 0, stderr);
            Assert.Equal("0", stdout);
        }
    }

    static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d.Trim().Trim('"'), exe))
            .FirstOrDefault(File.Exists);

    [Theory]
    [InlineData("X64", "", "", "x64")]
    [InlineData("Arm64", "", "", "arm64")]
    [InlineData("", "AMD64", "x86", "x64")]
    [InlineData("", "ARM64", "x86", "arm64")]
    [InlineData("X86", "AMD64", "x86", "x64")]
    [InlineData("X86", "ARM64", "x86", "arm64")]
    [InlineData("X64", "ARM64", "AMD64", "arm64")]
    [InlineData("", "", "AMD64", "x64")]
    [InlineData("", "", "ARM64", "arm64")]
    public void ArchDetectionPrefersArchitew6432AndMaps64BitWindows(string osArch, string wow64, string procArch, string expected)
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
    [InlineData("V0.5.0", "https://api.github.com/repos/nmetulev/vmlab/releases/tags/v0.5.0")]
    [InlineData("0.5.0", "https://api.github.com/repos/nmetulev/vmlab/releases/tags/v0.5.0")]
    [InlineData("v0.5.0-rc1", "https://api.github.com/repos/nmetulev/vmlab/releases/tags/v0.5.0-rc1")]
    public void ReleaseApiUrlBuildsLatestOrNormalizedTaggedEndpoint(string version, string expected)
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
    [InlineData("https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "v0.5.0")]
    [InlineData("https://github.com/nmetulev/vmlab/releases/download/v0.5.0/SHA256SUMS.txt", "v0.5.0")]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-2e65be/12345/vmlab-x64.exe", "v0.5.0")]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/12345/vmlab-arm64.exe", "v0.5.0")]
    public void ReleaseUrlValidationAcceptsTrustedHttpsUrls(string url, string tag)
    {
        var result = RunInstallFunction("Assert-VmlabReleaseUrl",
            $"Assert-VmlabReleaseUrl -Url '{url}' -Tag '{tag}'; 'OK'");
        Assert.Equal("OK", result);
    }

    [Theory]
    [InlineData("http://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "v0.5.0", "non-HTTPS")]
    [InlineData("https://evil.example/vmlab-x64.exe", "v0.5.0", "untrusted host")]
    [InlineData("https://evilgithub.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "v0.5.0", "untrusted host")]
    [InlineData("https://github.com.evil.example/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "v0.5.0", "untrusted host")]
    [InlineData("https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1", "v0.5.0", "untrusted host")]
    [InlineData("https://user:pass@github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "v0.5.0", "embedded credentials")]
    [InlineData("https://github.com:8443/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "v0.5.0", "non-default port")]
    [InlineData("https://github.com/other/repo/releases/download/v0.5.0/vmlab-x64.exe", "v0.5.0", "outside")]
    [InlineData("https://github.com/nmetulev/vmlab/releases/download/v0.4.0/vmlab-x64.exe", "v0.5.0", "outside")]
    [InlineData("https://github.com/nmetulev/vmlab/releases/download/../../../../other/repo/vmlab-x64.exe", "v0.5.0", "outside")]
    [InlineData("https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", "../bad", "Invalid release tag")]
    [InlineData("not-a-url", "v0.5.0", "Invalid download URL")]
    public void ReleaseUrlValidationRejectsUntrustedWrongTagOrMalformedUrls(string url, string tag, string expectedFragment)
    {
        var err = RunInstallFunction("Assert-VmlabReleaseUrl",
            $"try {{ Assert-VmlabReleaseUrl -Url '{url.Replace("'", "''")}' -Tag '{tag.Replace("'", "''")}'; 'OK' }} catch {{ $_.Exception.Message }}");
        Assert.Contains(expectedFragment, err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RedirectResolutionAllowsTrustedCdnHopsAndRejectsDowngradesOrUntrustedHosts()
    {
        var res = JsonNode.Parse(RunInstallFunctions(new[] { "Assert-VmlabReleaseUrl", "Resolve-VmlabRedirectUrl" },
            "$cur = 'https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe'; " +
            "$okCdn = Resolve-VmlabRedirectUrl -CurrentUrl $cur -Location 'https://release-assets.githubusercontent.com/github-production-release-asset/12345/vmlab-x64.exe?sig=abc' -Tag 'v0.5.0'; " +
            "$httpErr = try { $null = Resolve-VmlabRedirectUrl -CurrentUrl $cur -Location 'http://objects.githubusercontent.com/x' -Tag 'v0.5.0'; 'OK' } catch { $_.Exception.Message }; " +
            "$evilErr = try { $null = Resolve-VmlabRedirectUrl -CurrentUrl $cur -Location 'https://evil.example/vmlab-x64.exe' -Tag 'v0.5.0'; 'OK' } catch { $_.Exception.Message }; " +
            "$crossTagErr = try { $null = Resolve-VmlabRedirectUrl -CurrentUrl $cur -Location '/nmetulev/vmlab/releases/download/v0.4.0/vmlab-x64.exe' -Tag 'v0.5.0'; 'OK' } catch { $_.Exception.Message }; " +
            "$emptyErr = try { $null = Resolve-VmlabRedirectUrl -CurrentUrl $cur -Location '' -Tag 'v0.5.0'; 'OK' } catch { $_.Exception.Message }; " +
            "@{ okCdn = $okCdn; httpErr = $httpErr; evilErr = $evilErr; crossTagErr = $crossTagErr; emptyErr = $emptyErr } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.StartsWith("https://release-assets.githubusercontent.com/", res["okCdn"]!.GetValue<string>());
        Assert.Contains("non-HTTPS", res["httpErr"]!.GetValue<string>());
        Assert.Contains("untrusted host", res["evilErr"]!.GetValue<string>());
        Assert.Contains("outside", res["crossTagErr"]!.GetValue<string>());
        Assert.Contains("Location header", res["emptyErr"]!.GetValue<string>());
    }

    [Fact]
    public void ReleaseMetadataTranslates404AndRateLimitErrors()
    {
        var res = JsonNode.Parse(RunInstallFunction("Get-VmlabReleaseMetadata",
            "$script:code = 404; " +
            "function Invoke-RestMethod { [CmdletBinding()] param($Uri, $Headers) " +
            "  $ex = New-Object System.Exception 'HTTP error'; " +
            "  $ex | Add-Member -NotePropertyName Response -NotePropertyValue ([pscustomobject]@{ StatusCode = $script:code }); " +
            "  throw $ex }; " +
            "$err404 = try { $null = Get-VmlabReleaseMetadata -ApiUrl 'https://api.github.com/repos/nmetulev/vmlab/releases/tags/v9.9.9' -Headers @{} -RequestedVersion 'v9.9.9'; 'OK' } catch { $_.Exception.Message }; " +
            "$script:code = 403; " +
            "$err403 = try { $null = Get-VmlabReleaseMetadata -ApiUrl 'https://api.github.com/repos/nmetulev/vmlab/releases/latest' -Headers @{}; 'OK' } catch { $_.Exception.Message }; " +
            "$script:code = 429; " +
            "$err429 = try { $null = Get-VmlabReleaseMetadata -ApiUrl 'https://api.github.com/repos/nmetulev/vmlab/releases/latest' -Headers @{}; 'OK' } catch { $_.Exception.Message }; " +
            "@{ err404 = $err404; err403 = $err403; err429 = $err429 } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Contains("Release 'v9.9.9' was not found", res["err404"]!.GetValue<string>());
        Assert.Contains("rate limit", res["err403"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rate limit", res["err429"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Core", 0, "False")]
    [InlineData("Core", 240, "False")]
    [InlineData("Desktop", 0, "False")]       // SystemDefault: never clobber
    [InlineData("Desktop", 3072, "False")]    // Tls12 already enabled
    [InlineData("Desktop", 3312, "False")]    // Ssl3|Tls|Tls12 already includes Tls12
    [InlineData("Desktop", 240, "True")]      // Ssl3|Tls only: must switch to Tls12
    public void TlsPolicyPreservesSystemDefaultAndCoreAndFixesLegacyDesktop(string edition, int currentProto, string expected)
    {
        var actual = RunInstallFunction("Test-VmlabNeedsTls12",
            $"Test-VmlabNeedsTls12 -Edition '{edition}' -CurrentProtocol {currentProto}");
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ReleaseAssetLookupResolvesTrustedAssetAndRejectsMissingWrongTagOrUntrusted()
    {
        var res = JsonNode.Parse(RunInstallFunctions(new[] { "Assert-VmlabReleaseUrl", "Get-VmlabReleaseAssetUrl" },
            "$rel = [pscustomobject]@{ assets = @(" +
            "  [pscustomobject]@{ name = 'vmlab-x64.exe'; browser_download_url = 'https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe' }," +
            "  [pscustomobject]@{ name = 'other-tag.exe'; browser_download_url = 'https://github.com/nmetulev/vmlab/releases/download/v0.4.0/vmlab-x64.exe' }," +
            "  [pscustomobject]@{ name = 'evil.exe'; browser_download_url = 'https://evil.example/evil.exe' }" +
            ") }; " +
            "$ok = Get-VmlabReleaseAssetUrl -Release $rel -AssetName 'VMLAB-X64.EXE' -Tag 'v0.5.0'; " +
            "$missing = try { $null = Get-VmlabReleaseAssetUrl -Release $rel -AssetName 'vmlab-arm64.exe' -Tag 'v0.5.0'; 'OK' } catch { $_.Exception.Message }; " +
            "$wrongTag = try { $null = Get-VmlabReleaseAssetUrl -Release $rel -AssetName 'other-tag.exe' -Tag 'v0.5.0'; 'OK' } catch { $_.Exception.Message }; " +
            "$badHost = try { $null = Get-VmlabReleaseAssetUrl -Release $rel -AssetName 'evil.exe' -Tag 'v0.5.0'; 'OK' } catch { $_.Exception.Message }; " +
            "@{ ok = $ok; missing = $missing; wrongTag = $wrongTag; badHost = $badHost } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal("https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe", res["ok"]!.GetValue<string>());
        Assert.Contains("does not contain asset 'vmlab-arm64.exe'", res["missing"]!.GetValue<string>());
        Assert.Contains("outside", res["wrongTag"]!.GetValue<string>());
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
    public void AuthenticodeVerificationPinsPublisherTimestampAndRejectsCatalogOrThirdParty()
    {
        var res = JsonNode.Parse(RunInstallFunction("Assert-VmlabSignature",
            "$goodSigner = [pscustomobject]@{ Subject = 'CN=Nikola Metulev, O=Nikola Metulev, L=Redmond, S=wa, C=US' }; " +
            "$tsCert = [pscustomobject]@{ Subject = 'CN=Microsoft Time-Stamp Service' }; " +
            "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }; " +
            "function Get-AuthenticodeSignature { [CmdletBinding()] param([string]$LiteralPath) $script:mockSig }; " +
            "Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; " +
            "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; IsOSBinary = $false; SignerCertificate = [pscustomobject]@{ Subject = 'CN=Unrelated Third Party, O=Other Corp' }; TimeStamperCertificate = $tsCert }; " +
            "$thirdParty = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; IsOSBinary = $false; SignerCertificate = [pscustomobject]@{ Subject = 'CN=Nikola Metulev Fake, O=Nikola Metulev' }; TimeStamperCertificate = $tsCert }; " +
            "$spoofedCn = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $null }; " +
            "$noTimestamp = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; IsOSBinary = $true; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }; " +
            "$osBinary = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$script:mockSig = [pscustomobject]@{ Status = 'NotSigned'; StatusMessage = 'Not signed'; IsOSBinary = $false; SignerCertificate = $null; TimeStamperCertificate = $null }; " +
            "$unsignedBlocked = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$warnings = $null; Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe' -AllowUnsigned -WarningVariable warnings -WarningAction SilentlyContinue; " +
            "$script:mockSig = [pscustomobject]@{ Status = 'HashMismatch'; StatusMessage = 'Tampered'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }; " +
            "$tamperedBlocked = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe' -AllowUnsigned; 'OK' } catch { $_.Exception.Message }; " +
            "@{ thirdParty = $thirdParty; spoofedCn = $spoofedCn; noTimestamp = $noTimestamp; osBinary = $osBinary; unsignedBlocked = $unsignedBlocked; unsignedWarning = ($warnings -join ' '); tamperedBlocked = $tamperedBlocked } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Contains("unexpected signer", res["thirdParty"]!.GetValue<string>());
        Assert.Contains("unexpected signer", res["spoofedCn"]!.GetValue<string>());
        Assert.Contains("missing a trusted timestamp", res["noTimestamp"]!.GetValue<string>());
        Assert.Contains("OS catalog binary", res["osBinary"]!.GetValue<string>());
        Assert.Contains("-AllowUnsigned", res["unsignedBlocked"]!.GetValue<string>());
        Assert.Contains("Skipping Authenticode verification", res["unsignedWarning"]!.GetValue<string>());
        Assert.Contains("HashMismatch", res["tamperedBlocked"]!.GetValue<string>());
    }

    [Fact]
    public void PreconditionsAndImagePathResolutionFailFastBeforeDownload()
    {
        var tempImg = Path.Combine(Path.GetTempPath(), $"vmlab-img-{Guid.NewGuid():N}.iso");
        try
        {
            File.WriteAllText(tempImg, "dummy");
            var escaped = tempImg.Replace("'", "''");
            var res = JsonNode.Parse(RunInstallFunctions(new[] { "Assert-VmlabInstallPreconditions", "Resolve-VmlabImagePath" },
                "$armEval = try { Assert-VmlabInstallPreconditions -Arch 'arm64' -Eval; 'OK' } catch { $_.Exception.Message }; " +
                "$freshX64 = try { Assert-VmlabInstallPreconditions -Arch 'x64' -InstalledExeExists $false; 'OK' } catch { $_.Exception.Message }; " +
                "$freshArm = try { Assert-VmlabInstallPreconditions -Arch 'arm64' -InstalledExeExists $false; 'OK' } catch { $_.Exception.Message }; " +
                "Assert-VmlabInstallPreconditions -Arch 'x64' -InstalledExeExists $true; " +
                "Assert-VmlabInstallPreconditions -Arch 'x64' -Eval -InstalledExeExists $false; " +
                $"$resolved = Resolve-VmlabImagePath -Image '{escaped}'; " +
                "$missingImg = try { $null = Resolve-VmlabImagePath -Image '~\\nonexistent-vmlab-image-12345.iso'; 'OK' } catch { $_.Exception.Message }; " +
                "@{ armEval = $armEval; freshX64 = $freshX64; freshArm = $freshArm; resolved = $resolved; missingImg = $missingImg } | ConvertTo-Json -Compress"))!.AsObject();

            Assert.Contains("only available for x64", res["armEval"]!.GetValue<string>());
            Assert.Contains("-Eval", res["freshX64"]!.GetValue<string>());
            Assert.Contains("-Image", res["freshX64"]!.GetValue<string>());
            Assert.Contains("-Image", res["freshArm"]!.GetValue<string>());
            Assert.DoesNotContain("-Eval", res["freshArm"]!.GetValue<string>());
            Assert.Equal(Path.GetFullPath(tempImg), res["resolved"]!.GetValue<string>());
            Assert.Contains("Image file not found", res["missingImg"]!.GetValue<string>());
            Assert.DoesNotContain("~", res["missingImg"]!.GetValue<string>());
        }
        finally
        {
            if (File.Exists(tempImg)) File.Delete(tempImg);
        }
    }

    [Fact]
    public void SetupArgumentsForwardSupportedFlagsAndNormalizeStandby()
    {
        var res = JsonNode.Parse(RunInstallFunction("Get-VmlabSetupArguments",
            "$bare = @(Get-VmlabSetupArguments); " +
            "$evalArgs = @(Get-VmlabSetupArguments -Eval -Name 'win11-eval' -Standby ON -Force); " +
            "$imgArgs = @(Get-VmlabSetupArguments -Image 'C:\\My Images\\win11.iso' -Name 'custom' -Standby false); " +
            "$trueArgs = @(Get-VmlabSetupArguments -Eval -Standby True); " +
            "$bothErr = try { $null = Get-VmlabSetupArguments -Eval -Image 'a.iso'; 'OK' } catch { $_.Exception.Message }; " +
            "$nameOnlyErr = try { $null = Get-VmlabSetupArguments -Name 'win11'; 'OK' } catch { $_.Exception.Message }; " +
            "$badStandbyErr = try { $null = Get-VmlabSetupArguments -Standby maybe; 'OK' } catch { $_.Exception.Message }; " +
            "@{ bare = $bare; evalArgs = $evalArgs; imgArgs = $imgArgs; trueArgs = $trueArgs; bothErr = $bothErr; nameOnlyErr = $nameOnlyErr; badStandbyErr = $badStandbyErr } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal(new[] { "setup" }, res["bare"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--eval", "--name", "win11-eval", "--standby", "on", "--force" },
            res["evalArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--image", @"C:\My Images\win11.iso", "--name", "custom", "--standby", "off" },
            res["imgArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--eval", "--standby", "on" },
            res["trueArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("either -Eval or -Image", res["bothErr"]!.GetValue<string>());
        Assert.Contains("-Name requires -Eval or -Image", res["nameOnlyErr"]!.GetValue<string>());
        Assert.Contains("-Standby must be 'on' or 'off'", res["badStandbyErr"]!.GetValue<string>());
    }

    [Fact]
    public void PathRefreshInstallDirRerunCommandAndNextStepHandleEdgeCases()
    {
        var res = JsonNode.Parse(RunInstallFunctions(new[] { "Get-VmlabInstallDir", "Add-VmlabPathEntry", "Get-VmlabRerunCommand", "Get-VmlabNextStepMessage" },
            "$dirWow64 = Get-VmlabInstallDir -ProgramW6432 'C:\\Program Files' -ProgramFiles 'C:\\Program Files (x86)'; " +
            "$dirFallback = Get-VmlabInstallDir -ProgramW6432 '' -ProgramFiles 'C:\\Program Files'; " +
            "$added = Add-VmlabPathEntry -CurrentPath 'C:\\Windows\\System32;' -Directory 'C:\\Program Files\\vmlab'; " +
            "$dedup = Add-VmlabPathEntry -CurrentPath 'C:\\Windows;c:\\program files\\vmlab\\;C:\\Tools' -Directory 'C:\\Program Files\\vmlab'; " +
            "$dedupQuoted = Add-VmlabPathEntry -CurrentPath 'C:\\Windows;\"C:\\Program Files\\vmlab\"' -Directory 'C:\\Program Files\\vmlab'; " +
            "$dedupQuotedSlash = Add-VmlabPathEntry -CurrentPath 'C:\\Windows;\"C:\\Program Files\\vmlab\\\"' -Directory 'C:\\Program Files\\vmlab'; " +
            "$semiOnly = Add-VmlabPathEntry -CurrentPath ';;;' -Directory 'C:\\Program Files\\vmlab'; " +
            "$empty = Add-VmlabPathEntry -CurrentPath '' -Directory 'C:\\Program Files\\vmlab'; " +
            "$rerunBare = Get-VmlabRerunCommand; " +
            "$rerunFlags = Get-VmlabRerunCommand -Version 'v0.5.0' -Image \"C:\\My O'Images\\win.iso\" -Name 'win11' -Standby off -Force; " +
            "$nextReady = Get-VmlabNextStepMessage -Installed $true; " +
            "$nextReboot = Get-VmlabNextStepMessage -Installed $false -RerunCommand $rerunFlags; " +
            "@{ dirWow64 = $dirWow64; dirFallback = $dirFallback; added = $added; dedup = $dedup; dedupQuoted = $dedupQuoted; dedupQuotedSlash = $dedupQuotedSlash; semiOnly = $semiOnly; empty = $empty; rerunBare = $rerunBare; rerunFlags = $rerunFlags; nextReady = $nextReady; nextReboot = $nextReboot } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(@"C:\Program Files\vmlab", res["dirWow64"]!.GetValue<string>());
        Assert.Equal(@"C:\Program Files\vmlab", res["dirFallback"]!.GetValue<string>());
        Assert.Equal(@"C:\Windows\System32;C:\Program Files\vmlab", res["added"]!.GetValue<string>());
        Assert.Equal(@"C:\Windows;c:\program files\vmlab\;C:\Tools", res["dedup"]!.GetValue<string>());
        Assert.Equal(@"C:\Windows;""C:\Program Files\vmlab""", res["dedupQuoted"]!.GetValue<string>());
        Assert.Equal(@"C:\Windows;""C:\Program Files\vmlab\""", res["dedupQuotedSlash"]!.GetValue<string>());
        Assert.Equal(@"C:\Program Files\vmlab", res["semiOnly"]!.GetValue<string>());
        Assert.Equal(@"C:\Program Files\vmlab", res["empty"]!.GetValue<string>());
        Assert.Equal("irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex", res["rerunBare"]!.GetValue<string>());
        Assert.Contains("-Version 'v0.5.0'", res["rerunFlags"]!.GetValue<string>());
        Assert.Contains("-Image 'C:\\My O''Images\\win.iso'", res["rerunFlags"]!.GetValue<string>());
        Assert.Contains("vmlab new", res["nextReady"]!.GetValue<string>());
        Assert.Contains("After restarting", res["nextReboot"]!.GetValue<string>());
        Assert.DoesNotContain("vmlab is ready", res["nextReboot"]!.GetValue<string>());
    }

    [Fact]
    public void EndToEndOfflineFlowCoversHappyPathRebootSignatureGateLockExitCodeAndUpgrade()
    {
        var workRoot = Path.Combine(Path.GetTempPath(), $"vmlab-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);
        try
        {
            var scriptEsc = ScriptPath.Replace("'", "''");
            var workEsc = workRoot.Replace("'", "''");

            // Build a tiny real console stub .exe offline and substitute only Invoke-VmlabDownload in memory
            // (preserving Assert-VmlabReleaseUrl) so the entire real install.ps1 flow runs end-to-end without
            // network access, Hyper-V, or touching C:\Program Files\vmlab.
            var ps = $@"
$ErrorActionPreference = 'Stop'
$work = '{workEsc}'
$stubExe = Join-Path $work 'stub.exe'
$stubSrc = @'
using System;
using System.IO;
public class StubMain {{
    public static int Main(string[] args) {{
        var log = Environment.GetEnvironmentVariable(""VMLAB_STUB_LOG"");
        var self = System.Reflection.Assembly.GetExecutingAssembly().Location;
        var writeBlocked = false;
        try {{ File.AppendAllText(self, ""x""); }} catch {{ writeBlocked = true; }}
        if (!string.IsNullOrEmpty(log)) {{
            File.WriteAllText(log, (writeBlocked ? ""LOCKED"" : ""UNLOCKED"") + ""|"" + string.Join("" "", args));
        }}
        var createPath = Environment.GetEnvironmentVariable(""VMLAB_STUB_CREATE_EXE"");
        if (!string.IsNullOrEmpty(createPath)) {{
            Directory.CreateDirectory(Path.GetDirectoryName(createPath));
            File.WriteAllText(createPath, ""installed"");
        }}
        var exitStr = Environment.GetEnvironmentVariable(""VMLAB_STUB_EXIT"");
        return string.IsNullOrEmpty(exitStr) ? 0 : int.Parse(exitStr);
    }}
}}
'@
if (-not (Test-Path -LiteralPath $stubExe)) {{
    Add-Type -TypeDefinition $stubSrc -OutputAssembly $stubExe -OutputType ConsoleApplication
}}
$stubHash = (Get-FileHash -LiteralPath $stubExe -Algorithm SHA256).Hash.ToLowerInvariant()

$raw = [IO.File]::ReadAllText('{scriptEsc}')
$ast = [Management.Automation.Language.Parser]::ParseInput($raw, [ref]$null, [ref]$null)
$dlFn = $ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Invoke-VmlabDownload' }}, $true)
if ($null -eq $dlFn) {{ throw 'Invoke-VmlabDownload not found' }}
$mockDl = 'function Invoke-VmlabDownload {{ param([string]$Url, [string]$OutFile, [string]$Repo = ''nmetulev/vmlab'', [string]$Tag = '''') Assert-VmlabReleaseUrl -Url $Url -Repo $Repo -Tag $Tag; $script:lastTempDir = [IO.Path]::GetDirectoryName($OutFile); if ($OutFile -like ''*SHA256SUMS.txt'') {{ [IO.File]::WriteAllText($OutFile, $script:mockSums) }} else {{ [IO.File]::Copy($script:mockExeSource, $OutFile, $true) }} }}'
$testScript = $raw.Substring(0, $dlFn.Extent.StartOffset) + $mockDl + $raw.Substring($dlFn.Extent.EndOffset)

$script:hostLog = [System.Collections.Generic.List[string]]::new()
$script:apiCalls = 0
$script:lastTempDir = ''
$script:mockExeSource = $stubExe
$script:mockSums = ""$stubHash  vmlab-x64.exe`n$stubHash  vmlab-arm64.exe`n""
$goodSigner = [pscustomobject]@{{ Subject = 'CN=Nikola Metulev, O=Nikola Metulev, L=Redmond, S=wa, C=US' }}
$tsCert = [pscustomobject]@{{ Subject = 'CN=Microsoft Time-Stamp Service' }}
$script:mockSig = [pscustomobject]@{{ Status = 'Valid'; StatusMessage = 'OK'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }}

function Write-Host {{ param([Parameter(ValueFromRemainingArguments=$true)]$m) $script:hostLog.Add(($m -join ' ')) }}
function Invoke-RestMethod {{
    [CmdletBinding()] param([string]$Uri, [hashtable]$Headers)
    $script:apiCalls++
    [pscustomobject]@{{
        tag_name = 'v0.5.0'
        assets = @(
            [pscustomobject]@{{ name = 'vmlab-x64.exe'; browser_download_url = 'https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe' }},
            [pscustomobject]@{{ name = 'vmlab-arm64.exe'; browser_download_url = 'https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-arm64.exe' }},
            [pscustomobject]@{{ name = 'SHA256SUMS.txt'; browser_download_url = 'https://github.com/nmetulev/vmlab/releases/download/v0.5.0/SHA256SUMS.txt' }}
        )
    }}
}}
function Get-AuthenticodeSignature {{ [CmdletBinding()] param([string]$LiteralPath) $script:mockSig }}

$origPf = $env:ProgramW6432
$origPath = $env:PATH
$origProto = [Net.ServicePointManager]::SecurityProtocol
try {{
    $dummyIso = Join-Path $work 'win.iso'
    [IO.File]::WriteAllText($dummyIso, 'iso')
    $isX64 = ([Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITEW6432') -in 'AMD64','X64') -or
             ([string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITEW6432')) -and [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::X64)
    $imgParams = if ($isX64) {{ @{{ Eval = $true }} }} else {{ @{{ Image = $dummyIso }} }}
    $expectedImgArgs = if ($isX64) {{ '--eval' }} else {{ ""--image $dummyIso"" }}
    $expectedRerunFlag = if ($isX64) {{ '-Eval' }} else {{ '-Image' }}

    # 1. Fresh bare iex fails fast before any API call (H1)
    $pf1 = Join-Path $work 'pf1'
    $env:ProgramW6432 = $pf1
    $env:PATH = 'C:\Windows\System32'
    $script:apiCalls = 0
    $freshIexErr = try {{ $testScript | Invoke-Expression; 'OK' }} catch {{ $_.Exception.Message }}
    $freshApiCalls = $script:apiCalls

    # 2. Happy path: -Eval/-Image -Name win11 -Standby false -Force (H3, H5, M2)
    $pf2 = Join-Path $work 'pf2'
    $env:ProgramW6432 = $pf2
    $env:PATH = 'C:\Windows\System32'
    $log2 = Join-Path $work 'log2.txt'
    $env:VMLAB_STUB_LOG = $log2
    $env:VMLAB_STUB_CREATE_EXE = Join-Path $pf2 'vmlab\vmlab.exe'
    $env:VMLAB_STUB_EXIT = '0'
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams -Name 'win11' -Standby false -Force
    $happyLog = [IO.File]::ReadAllText($log2)
    $happyPath = $env:PATH
    $happyTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $happyMsg = ($script:hostLog -join ""`n"")
    $protoUnchanged = ([Net.ServicePointManager]::SecurityProtocol -eq $origProto)

    # 3. Hyper-V reboot path: exit 0 with no vmlab.exe installed (H4)
    $pf3 = Join-Path $work 'pf3'
    $env:ProgramW6432 = $pf3
    $env:PATH = 'C:\Windows\System32'
    $log3 = Join-Path $work 'log3.txt'
    $env:VMLAB_STUB_LOG = $log3
    $env:VMLAB_STUB_CREATE_EXE = ''
    $env:VMLAB_STUB_EXIT = '0'
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams
    $rebootPath = $env:PATH
    $rebootTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $rebootMsg = ($script:hostLog -join ""`n"")

    # 4. Signature gate blocks execution before running stub and cleans temp (H2, H5)
    $pf4 = Join-Path $work 'pf4'
    $env:ProgramW6432 = $pf4
    $env:PATH = 'C:\Windows\System32'
    $log4 = Join-Path $work 'log4.txt'
    $env:VMLAB_STUB_LOG = $log4
    $env:VMLAB_STUB_CREATE_EXE = Join-Path $pf4 'vmlab\vmlab.exe'
    $script:mockSig = [pscustomobject]@{{ Status = 'Valid'; StatusMessage = 'OK'; IsOSBinary = $false; SignerCertificate = [pscustomobject]@{{ Subject = 'CN=Other, O=Other' }}; TimeStamperCertificate = $tsCert }}
    $script:lastTempDir = ''
    $sigGateErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    $sigRanStub = Test-Path -LiteralPath $log4
    $sigTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $sigPath = $env:PATH
    $script:mockSig = [pscustomobject]@{{ Status = 'Valid'; StatusMessage = 'OK'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }}

    # 5. Non-zero setup exit is not masked by caller-local LASTEXITCODE (M6, H5)
    $pf5 = Join-Path $work 'pf5'
    $env:ProgramW6432 = $pf5
    $env:PATH = 'C:\Windows\System32'
    $log5 = Join-Path $work 'log5.txt'
    $env:VMLAB_STUB_LOG = $log5
    $env:VMLAB_STUB_CREATE_EXE = ''
    $env:VMLAB_STUB_EXIT = '42'
    $script:lastTempDir = ''
    $exitErr = & {{
        $LASTEXITCODE = 0
        try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    }}
    $exitTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $exitPath = $env:PATH

    # 6. Upgrade via bare iex when vmlab.exe already exists (H1, H5)
    $pf6 = Join-Path $work 'pf6'
    $installed6 = Join-Path $pf6 'vmlab\vmlab.exe'
    New-Item -ItemType Directory -Path (Split-Path $installed6) -Force | Out-Null
    [IO.File]::WriteAllText($installed6, 'old')
    $env:ProgramW6432 = $pf6
    $env:PATH = 'C:\Windows\System32'
    $log6 = Join-Path $work 'log6.txt'
    $env:VMLAB_STUB_LOG = $log6
    $env:VMLAB_STUB_CREATE_EXE = $installed6
    $env:VMLAB_STUB_EXIT = '0'
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    $testScript | Invoke-Expression
    $upgradeLog = [IO.File]::ReadAllText($log6)
    $upgradePath = $env:PATH
    $upgradeTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $upgradeMsg = ($script:hostLog -join ""`n"")

    # 7. SHA-256 mismatch blocks execution before running stub and cleans temp (H5)
    $pf7 = Join-Path $work 'pf7'
    $env:ProgramW6432 = $pf7
    $env:PATH = 'C:\Windows\System32'
    $log7 = Join-Path $work 'log7.txt'
    $env:VMLAB_STUB_LOG = $log7
    $env:VMLAB_STUB_CREATE_EXE = ''
    $script:mockSums = ('0' * 64) + ""  vmlab-x64.exe`n"" + ('0' * 64) + ""  vmlab-arm64.exe`n""
    $script:lastTempDir = ''
    $hashGateErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    $hashRanStub = Test-Path -LiteralPath $log7
    $hashTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)

    @{{
        expectedImgArgs = $expectedImgArgs
        expectedRerunFlag = $expectedRerunFlag
        freshIexErr = $freshIexErr
        freshApiCalls = $freshApiCalls
        happyLog = $happyLog
        happyPath = $happyPath
        happyTempGone = $happyTempGone
        happyMsg = $happyMsg
        protoUnchanged = $protoUnchanged
        rebootPath = $rebootPath
        rebootTempGone = $rebootTempGone
        rebootMsg = $rebootMsg
        sigGateErr = $sigGateErr
        sigRanStub = $sigRanStub
        sigTempGone = $sigTempGone
        sigPath = $sigPath
        exitErr = $exitErr
        exitTempGone = $exitTempGone
        exitPath = $exitPath
        upgradeLog = $upgradeLog
        upgradePath = $upgradePath
        upgradeTempGone = $upgradeTempGone
        upgradeMsg = $upgradeMsg
        hashGateErr = $hashGateErr
        hashRanStub = $hashRanStub
        hashTempGone = $hashTempGone
    }} | ConvertTo-Json -Compress
}} finally {{
    $env:ProgramW6432 = $origPf
    $env:PATH = $origPath
    Remove-Item Env:VMLAB_STUB_LOG, Env:VMLAB_STUB_CREATE_EXE, Env:VMLAB_STUB_EXIT -ErrorAction SilentlyContinue
}}
";
            var runnerPath = Path.Combine(workRoot, "runner.ps1");
            File.WriteAllText(runnerPath, ps);

            var shells = new List<string> { "powershell.exe" };
            if (FindOnPath("pwsh.exe") is { } pwshExe) shells.Add(pwshExe);

            foreach (var shell in shells)
            {
                // Clean per-shell subdirs so each shell starts from identical fresh state.
                foreach (var sub in new[] { "pf1", "pf2", "pf3", "pf4", "pf5", "pf6", "pf7" })
                {
                    var p = Path.Combine(workRoot, sub);
                    if (Directory.Exists(p)) Directory.Delete(p, true);
                }
                foreach (var logFile in Directory.GetFiles(workRoot, "log*.txt")) File.Delete(logFile);

                var psi = new ProcessStartInfo(shell) { RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", runnerPath })
                    psi.ArgumentList.Add(arg);
                psi.Environment.Remove("PSModulePath");
                using var proc = Process.Start(psi)!;
                var stdout = proc.StandardOutput.ReadToEnd();
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                Assert.True(proc.ExitCode == 0 && stderr.Length == 0, $"shell={shell} exit={proc.ExitCode} err={stderr} out={stdout}");
                var res = JsonNode.Parse(stdout.Trim())!.AsObject();
                var expectedImgArgs = res["expectedImgArgs"]!.GetValue<string>();
                var expectedRerunFlag = res["expectedRerunFlag"]!.GetValue<string>();

                // 1. Fresh bare iex
                Assert.Contains("First-time install", res["freshIexErr"]!.GetValue<string>());
                Assert.Equal(0, res["freshApiCalls"]!.GetValue<int>());

                // 2. Happy path
                Assert.Equal($"LOCKED|setup {expectedImgArgs} --name win11 --standby off --force", res["happyLog"]!.GetValue<string>());
                Assert.Equal($@"C:\Windows\System32;{Path.Combine(workRoot, "pf2", "vmlab")}", res["happyPath"]!.GetValue<string>());
                Assert.True(res["happyTempGone"]!.GetValue<bool>());
                Assert.Contains("vmlab is ready in this terminal. Next: vmlab new", res["happyMsg"]!.GetValue<string>());
                Assert.True(res["protoUnchanged"]!.GetValue<bool>());

                // 3. Hyper-V reboot path
                Assert.Equal(@"C:\Windows\System32", res["rebootPath"]!.GetValue<string>());
                Assert.True(res["rebootTempGone"]!.GetValue<bool>());
                Assert.Contains("After restarting", res["rebootMsg"]!.GetValue<string>());
                Assert.Contains(expectedRerunFlag, res["rebootMsg"]!.GetValue<string>());
                Assert.DoesNotContain("vmlab is ready", res["rebootMsg"]!.GetValue<string>());

                // 4. Signature gate
                Assert.Contains("unexpected signer", res["sigGateErr"]!.GetValue<string>());
                Assert.False(res["sigRanStub"]!.GetValue<bool>());
                Assert.True(res["sigTempGone"]!.GetValue<bool>());
                Assert.Equal(@"C:\Windows\System32", res["sigPath"]!.GetValue<string>());

                // 5. Non-zero setup exit
                Assert.Contains("exit code 42", res["exitErr"]!.GetValue<string>());
                Assert.True(res["exitTempGone"]!.GetValue<bool>());
                Assert.Equal(@"C:\Windows\System32", res["exitPath"]!.GetValue<string>());

                // 6. Bare iex upgrade
                Assert.Equal("LOCKED|setup", res["upgradeLog"]!.GetValue<string>());
                Assert.Equal($@"C:\Windows\System32;{Path.Combine(workRoot, "pf6", "vmlab")}", res["upgradePath"]!.GetValue<string>());
                Assert.True(res["upgradeTempGone"]!.GetValue<bool>());
                Assert.Contains("vmlab is ready in this terminal. Next: vmlab new", res["upgradeMsg"]!.GetValue<string>());

                // 7. SHA-256 mismatch gate
                Assert.Contains("SHA-256 mismatch", res["hashGateErr"]!.GetValue<string>());
                Assert.False(res["hashRanStub"]!.GetValue<bool>());
                Assert.True(res["hashTempGone"]!.GetValue<bool>());
            }
        }
        finally
        {
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        }
    }
}
