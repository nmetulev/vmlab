using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

// Offline unit, loopback HTTP, and end-to-end regression tests for root install.ps1.
public class InstallScript
{
    static readonly string RepoRoot = Path.GetFullPath(Path.Combine(Ps.Scripts, "..", ".."));
    static readonly string ScriptPath = Path.Combine(RepoRoot, "install.ps1");

    static string RunInstallFunctions(string[] functions, string call) =>
        Ps.RunFile(ScriptPath, functions, call, strict: true);

    static string RunInstallFunction(string function, string call) =>
        Ps.RunFile(ScriptPath, new[] { function }, call, strict: true);

    static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d.Trim().Trim('"'), exe))
            .FirstOrDefault(File.Exists);

    static List<string> AvailableShells()
    {
        var shells = new List<string> { "powershell.exe" };
        if (FindOnPath("pwsh.exe") is { } pwshExe) shells.Add(pwshExe);
        return shells;
    }

    static string RunPsFile(string shell, string filePath)
    {
        var psi = new ProcessStartInfo(shell) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", filePath })
            psi.ArgumentList.Add(arg);
        psi.Environment.Remove("PSModulePath");
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0 && stderr.Length == 0, $"shell={shell} exit={proc.ExitCode} err={stderr} out={stdout}");
        return stdout.Trim();
    }

    [Fact]
    public void InstallScriptParsesCleanlyAndDeclaresNonPositionalParametersAndHelp()
    {
        var path = ScriptPath.Replace("'", "''");
        var res = JsonNode.Parse(Ps.RunCode(
            $"$errs = $null; $ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$errs); " +
            "$cmds = @($ast.FindAll({ param($a) $a -is [Management.Automation.Language.CommandAst] }, $true)); " +
            "$paramNames = @($ast.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath }); " +
            "$hasValidateSet = [bool]($ast.ParamBlock.Parameters | ForEach-Object { $_.Attributes } | Where-Object { $_.TypeName.Name -eq 'ValidateSet' }); " +
            "$cmdInfo = Get-Command -Name '" + path + "'; " +
            "$versionPos = $cmdInfo.Parameters['Version'].Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] } | ForEach-Object { $_.Position } | Select-Object -First 1; " +
            "$posErr = try { & ([scriptblock]::Create([IO.File]::ReadAllText('" + path + "'))) --eval; 'OK' } catch { $_.Exception.Message }; " +
            "$strictMode = $cmds | Where-Object { $_.GetCommandName() -eq 'Set-StrictMode' } | Select-Object -First 1; " +
            "$hasErrorActionStop = [bool]($ast.FindAll({ param($a) $a -is [Management.Automation.Language.AssignmentStatementAst] -and $a.Left.Extent.Text -eq '$ErrorActionPreference' -and $a.Right.Extent.Text -eq \"'Stop'\" }, $true)); " +
            "$help = $ast.GetHelpContent(); " +
            "$documentedParams = @($help.Parameters.Keys); " +
            "@{ " +
            "  parseErrors = $errs.Count; " +
            "  paramNames = $paramNames; " +
            "  hasValidateSet = $hasValidateSet; " +
            "  versionPos = $versionPos; " +
            "  posErr = $posErr; " +
            "  hasStrictMode = ($null -ne $strictMode); " +
            "  hasErrorActionStop = $hasErrorActionStop; " +
            "  documentedParams = $documentedParams; " +
            "  exampleCount = @($help.Examples).Count " +
            "} | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(0, res["parseErrors"]!.GetValue<int>());
        var paramNames = res["paramNames"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "Version", "Eval", "Image", "Name", "User", "Standby", "Force", "AllowUnsigned" }, paramNames);
        // Windows PowerShell 5.1 rejects [ValidateSet] on unbound params when executed via `irm ... | iex`.
        Assert.False(res["hasValidateSet"]!.GetValue<bool>());
        Assert.Contains("positional parameter", res["posErr"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.True(res["hasStrictMode"]!.GetValue<bool>());
        Assert.True(res["hasErrorActionStop"]!.GetValue<bool>());
        var documented = new HashSet<string>(res["documentedParams"]!.AsArray().Select(n => n!.GetValue<string>()), StringComparer.OrdinalIgnoreCase);
        foreach (var p in paramNames) Assert.Contains(p, documented);
        Assert.True(res["exampleCount"]!.GetValue<int>() >= 4);

        if (FindOnPath("pwsh.exe") is { } pwshPath)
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

    [Fact]
    public void ArchDetectionPrefersNativeRegistryAndArchitew6432AndRejectsUnsupported()
    {
        var res = JsonNode.Parse(RunInstallFunction("Get-VmlabArch",
            "$validCases = @(" +
            "  @{ reg='ARM64'; os='X64'; wow=''; proc='AMD64'; exp='arm64' }," +
            "  @{ reg='AMD64'; os='X86'; wow=''; proc='x86'; exp='x64' }," +
            "  @{ reg=''; os='X64'; wow=''; proc=''; exp='x64' }," +
            "  @{ reg=''; os='Arm64'; wow=''; proc=''; exp='arm64' }," +
            "  @{ reg=''; os=''; wow='AMD64'; proc='x86'; exp='x64' }," +
            "  @{ reg=''; os=''; wow='ARM64'; proc='x86'; exp='arm64' }," +
            "  @{ reg=''; os='X86'; wow='AMD64'; proc='x86'; exp='x64' }," +
            "  @{ reg=''; os='X86'; wow='ARM64'; proc='x86'; exp='arm64' }," +
            "  @{ reg=''; os='X64'; wow='ARM64'; proc='AMD64'; exp='arm64' }," +
            "  @{ reg=''; os=''; wow=''; proc='AMD64'; exp='x64' }," +
            "  @{ reg=''; os=''; wow=''; proc='ARM64'; exp='arm64' }" +
            "); " +
            "$valid = @($validCases | ForEach-Object { @{ exp = $_.exp; actual = (Get-VmlabArch -RegistryArchitecture $_.reg -OsArchitecture $_.os -ProcessorArchitew6432 $_.wow -ProcessorArchitecture $_.proc) } }); " +
            "$badCases = @(@{ reg=''; os='X86'; wow=''; proc='' }, @{ reg=''; os='Arm'; wow=''; proc='' }, @{ reg=''; os=''; wow=''; proc='x86' }, @{ reg=''; os=''; wow=''; proc='' }); " +
            "$bad = @($badCases | ForEach-Object { $e = try { $null = Get-VmlabArch -RegistryArchitecture $_.reg -OsArchitecture $_.os -ProcessorArchitew6432 $_.wow -ProcessorArchitecture $_.proc; 'OK' } catch { $_.Exception.Message }; $e }); " +
            "@{ valid = $valid; bad = $bad } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        foreach (var item in res["valid"]!.AsArray())
            Assert.Equal(item!["exp"]!.GetValue<string>(), item["actual"]!.GetValue<string>());
        foreach (var err in res["bad"]!.AsArray())
            Assert.Contains("Unsupported Windows CPU architecture", err!.GetValue<string>());
    }

    [Fact]
    public void NormalizedTagHandlesCasePrefixesAndRejectsInvalidVersions()
    {
        var res = JsonNode.Parse(RunInstallFunction("Get-VmlabNormalizedTag",
            "$valid = @('v0.5.0','V0.5.0','0.5.0','v0.5.0-rc1' | ForEach-Object { Get-VmlabNormalizedTag -Version $_ }); " +
            "$bad = @('','../other/repo','v0.5.0?foo=bar','latest','v1.0' | ForEach-Object { try { $null = Get-VmlabNormalizedTag -Version $_; 'OK' } catch { $_.Exception.Message } }); " +
            "@{ valid = $valid; bad = $bad } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(new[] { "v0.5.0", "v0.5.0", "v0.5.0", "v0.5.0-rc1" },
            res["valid"]!.AsArray().Select(n => n!.GetValue<string>()));
        foreach (var err in res["bad"]!.AsArray())
            Assert.Contains("Invalid version", err!.GetValue<string>());
    }

    [Fact]
    public void ReleaseUrlValidationEnforcesExactInitialGitHubAndRedirectCdnRules()
    {
        var res = JsonNode.Parse(RunInstallFunctions(new[] { "Get-VmlabNormalizedTag", "Assert-VmlabReleaseUrl" },
            "$okCases = @(" +
            "  @{ url='https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false }," +
            "  @{ url='https://github.com/nmetulev/vmlab/releases/download/v0.5.0/SHA256SUMS.txt'; tag='v0.5.0'; asset='SHA256SUMS.txt'; cdn=$false }," +
            "  @{ url='https://objects.githubusercontent.com/github-production-release-asset-2e65be/12345/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$true }," +
            "  @{ url='https://release-assets.githubusercontent.com/github-production-release-asset/12345/vmlab-arm64.exe'; tag='v0.5.0'; asset='vmlab-arm64.exe'; cdn=$true }" +
            "); " +
            "$ok = @($okCases | ForEach-Object { Assert-VmlabReleaseUrl -Url $_.url -Tag $_.tag -AssetName $_.asset -AllowCdn:$_.cdn; 'OK' }); " +
            "$badCases = @(" +
            "  @{ url='http://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false; exp='non-HTTPS' }," +
            "  @{ url='https://objects.githubusercontent.com/arbitrary/path'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false; exp='untrusted host' }," +
            "  @{ url='https://release-assets.githubusercontent.com/arbitrary/path'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false; exp='untrusted host' }," +
            "  @{ url='https://evil.example/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$true; exp='untrusted host' }," +
            "  @{ url='https://evilgithub.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$true; exp='untrusted host' }," +
            "  @{ url='https://github.com.evil.example/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$true; exp='untrusted host' }," +
            "  @{ url='https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$true; exp='untrusted host' }," +
            "  @{ url='https://user:pass@github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$true; exp='embedded credentials' }," +
            "  @{ url='https://github.com:8443/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$true; exp='non-default port' }," +
            "  @{ url='https://github.com/other/repo/releases/download/v0.5.0/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false; exp='outside' }," +
            "  @{ url='https://github.com/nmetulev/vmlab/releases/download/v0.4.0/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false; exp='outside' }," +
            "  @{ url='https://github.com/nmetulev/vmlab/releases/download/v0.5.0/other.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false; exp='outside' }," +
            "  @{ url='https://github.com/nmetulev/vmlab/releases/download/v0.5.0/%2e%2e/v0.4.0/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false; exp='encoded path' }," +
            "  @{ url='https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe%2fextra'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false; exp='encoded path' }," +
            "  @{ url='https://github.com/nmetulev/vmlab/releases/download/../../../../other/repo/vmlab-x64.exe'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false; exp='outside' }," +
            "  @{ url='https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe'; tag='../bad'; asset='vmlab-x64.exe'; cdn=$false; exp='Invalid version' }," +
            "  @{ url='not-a-url'; tag='v0.5.0'; asset='vmlab-x64.exe'; cdn=$false; exp='Invalid download URL' }" +
            "); " +
            "$bad = @($badCases | ForEach-Object { $e = try { Assert-VmlabReleaseUrl -Url $_.url -Tag $_.tag -AssetName $_.asset -AllowCdn:$_.cdn; 'OK' } catch { $_.Exception.Message }; @{ exp = $_.exp; err = $e } }); " +
            "@{ ok = $ok; bad = $bad } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.All(res["ok"]!.AsArray(), n => Assert.Equal("OK", n!.GetValue<string>()));
        foreach (var item in res["bad"]!.AsArray())
            Assert.Contains(item!["exp"]!.GetValue<string>(), item["err"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RedirectAndLatestTagLocationParsingEnforceHostSchemeAndTagRules()
    {
        var res = JsonNode.Parse(RunInstallFunctions(
            new[] { "Get-VmlabNormalizedTag", "Assert-VmlabReleaseUrl", "Resolve-VmlabRedirectUrl", "Get-VmlabTagFromLatestLocation" },
            "$cur = 'https://github.com/nmetulev/vmlab/releases/download/v0.5.0/vmlab-x64.exe'; " +
            "$okCdn = Resolve-VmlabRedirectUrl -CurrentUrl $cur -Location 'https://release-assets.githubusercontent.com/github-production-release-asset/12345/vmlab-x64.exe?sig=abc' -Tag 'v0.5.0' -AssetName 'vmlab-x64.exe'; " +
            "$httpErr = try { $null = Resolve-VmlabRedirectUrl -CurrentUrl $cur -Location 'http://objects.githubusercontent.com/x' -Tag 'v0.5.0' -AssetName 'vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$evilErr = try { $null = Resolve-VmlabRedirectUrl -CurrentUrl $cur -Location 'https://evil.example/vmlab-x64.exe' -Tag 'v0.5.0' -AssetName 'vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$crossTagErr = try { $null = Resolve-VmlabRedirectUrl -CurrentUrl $cur -Location '/nmetulev/vmlab/releases/download/v0.4.0/vmlab-x64.exe' -Tag 'v0.5.0' -AssetName 'vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$emptyErr = try { $null = Resolve-VmlabRedirectUrl -CurrentUrl $cur -Location '' -Tag 'v0.5.0' -AssetName 'vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
            "$latestOk = Get-VmlabTagFromLatestLocation -LatestUrl 'https://github.com/nmetulev/vmlab/releases/latest' -Location 'https://github.com/nmetulev/vmlab/releases/tag/v0.5.0'; " +
            "$latestRelOk = Get-VmlabTagFromLatestLocation -LatestUrl 'https://github.com/nmetulev/vmlab/releases/latest' -Location '/nmetulev/vmlab/releases/tag/v0.5.1-rc1'; " +
            "$latestEvil = try { $null = Get-VmlabTagFromLatestLocation -LatestUrl 'https://github.com/nmetulev/vmlab/releases/latest' -Location 'https://evil.example/nmetulev/vmlab/releases/tag/v0.5.0'; 'OK' } catch { $_.Exception.Message }; " +
            "$latestWrongRepo = try { $null = Get-VmlabTagFromLatestLocation -LatestUrl 'https://github.com/nmetulev/vmlab/releases/latest' -Location 'https://github.com/other/repo/releases/tag/v0.5.0'; 'OK' } catch { $_.Exception.Message }; " +
            "@{ okCdn = $okCdn; httpErr = $httpErr; evilErr = $evilErr; crossTagErr = $crossTagErr; emptyErr = $emptyErr; latestOk = $latestOk; latestRelOk = $latestRelOk; latestEvil = $latestEvil; latestWrongRepo = $latestWrongRepo } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.StartsWith("https://release-assets.githubusercontent.com/", res["okCdn"]!.GetValue<string>());
        Assert.Contains("non-HTTPS", res["httpErr"]!.GetValue<string>());
        Assert.Contains("untrusted host", res["evilErr"]!.GetValue<string>());
        Assert.Contains("outside", res["crossTagErr"]!.GetValue<string>());
        Assert.Contains("Location header", res["emptyErr"]!.GetValue<string>());
        Assert.Equal("v0.5.0", res["latestOk"]!.GetValue<string>());
        Assert.Equal("v0.5.1-rc1", res["latestRelOk"]!.GetValue<string>());
        Assert.Contains("untrusted release redirect", res["latestEvil"]!.GetValue<string>());
        Assert.Contains("Unexpected release redirect path", res["latestWrongRepo"]!.GetValue<string>());
    }

    [Fact]
    public async Task LoopbackHttpTestsExerciseRealInvokeVmlabDownloadAndLatestTagInPs51AndPs7()
    {
        // Hermetic pure-managed TcpListener HTTP/1.1 loopback server testing real Invoke-VmlabDownload and
        // Resolve-VmlabLatestTag across both Windows PowerShell 5.1 and PowerShell 7 without hitting GitHub.
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        var prefix = $"http://127.0.0.1:{port}/";
        var workRoot = Path.Combine(Path.GetTempPath(), $"vmlab-http-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);
        using var cts = new CancellationTokenSource();

        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await tcp.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            using var stream = client.GetStream();
                            var reqBuf = new byte[4096];
                            int total = 0;
                            while (total < reqBuf.Length)
                            {
                                int n = await stream.ReadAsync(reqBuf.AsMemory(total, reqBuf.Length - total), cts.Token);
                                if (n <= 0) break;
                                total += n;
                                if (Encoding.ASCII.GetString(reqBuf, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                            }
                            var firstLine = Encoding.ASCII.GetString(reqBuf, 0, total).Split("\r\n")[0];
                            var parts = firstLine.Split(' ');
                            var method = parts.Length > 0 ? parts[0] : "GET";
                            var reqPath = parts.Length > 1 ? parts[1] : "/";

                            int status;
                            string reason;
                            string? location = null;
                            byte[] body = [];
                            switch (reqPath)
                            {
                                case "/releases/latest":
                                    status = 302; reason = "Found";
                                    location = "https://github.com/nmetulev/vmlab/releases/tag/v0.5.0";
                                    break;
                                case "/releases/latest-404":
                                    status = 404; reason = "Not Found";
                                    break;
                                case "/ok-bin":
                                    status = 200; reason = "OK";
                                    body = "VMLAB-BINARY-PAYLOAD"u8.ToArray();
                                    break;
                                case "/ok-bom":
                                    status = 200; reason = "OK";
                                    body = new byte[] { 0xEF, 0xBB, 0xBF }.Concat("abc  vmlab-x64.exe\n"u8.ToArray()).ToArray();
                                    break;
                                case "/huge-sums":
                                    status = 200; reason = "OK";
                                    body = new byte[70 * 1024];
                                    Array.Fill(body, (byte)'a');
                                    break;
                                case "/redir-302":
                                    status = 302; reason = "Found";
                                    location = $"{prefix}ok-bin";
                                    break;
                                case "/redir-307":
                                    status = 307; reason = "Temporary Redirect";
                                    location = $"{prefix}redir-308";
                                    break;
                                case "/redir-308":
                                    status = 308; reason = "Permanent Redirect";
                                    location = $"{prefix}ok-bin";
                                    break;
                                case "/redir-loop":
                                    status = 302; reason = "Found";
                                    location = $"{prefix}redir-loop";
                                    break;
                                case "/redir-evil":
                                    status = 302; reason = "Found";
                                    location = "https://evil.example/vmlab-x64.exe";
                                    break;
                                case "/err-404":
                                    status = 404; reason = "Not Found";
                                    break;
                                case "/err-500":
                                    status = 500; reason = "Internal Server Error";
                                    break;
                                case "/drop":
                                    client.Close();
                                    return;
                                default:
                                    status = 404; reason = "Not Found";
                                    break;
                            }

                            var hdr = new StringBuilder();
                            hdr.Append($"HTTP/1.1 {status} {reason}\r\n");
                            if (location is not null) hdr.Append($"Location: {location}\r\n");
                            hdr.Append($"Content-Length: {body.Length}\r\n");
                            hdr.Append("Connection: close\r\n\r\n");
                            var hdrBytes = Encoding.ASCII.GetBytes(hdr.ToString());
                            await stream.WriteAsync(hdrBytes, cts.Token);
                            if (method != "HEAD" && body.Length > 0)
                                await stream.WriteAsync(body, cts.Token);
                            await stream.FlushAsync(cts.Token);
                        }
                        catch { }
                    }
                });
            }
        });

        try
        {
            var scriptEsc = ScriptPath.Replace("'", "''");
            var workEsc = workRoot.Replace("'", "''");
            var ps = $@"
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile('{scriptEsc}', [ref]$null, [ref]$null)
foreach ($fn in 'Get-VmlabNormalizedTag','Assert-VmlabReleaseUrl','Resolve-VmlabRedirectUrl','Get-VmlabTagFromLatestLocation','Resolve-VmlabLatestTag','Invoke-VmlabDownload') {{
    . ([scriptblock]::Create($ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }}, $true).Extent.Text))
}}

# Wrap Assert-VmlabReleaseUrl to permit only our local loopback test server while delegating all other URLs to the real validator.
$realAssert = (Get-Item Function:\Assert-VmlabReleaseUrl).ScriptBlock
function Assert-VmlabReleaseUrl {{
    param([string]$Url, [string]$Repo = 'nmetulev/vmlab', [string]$Tag = '', [string]$AssetName = '', [switch]$AllowCdn)
    if ($Url.StartsWith('{prefix}', [StringComparison]::OrdinalIgnoreCase)) {{ return }}
    & $realAssert -Url $Url -Repo $Repo -Tag $Tag -AssetName $AssetName -AllowCdn:$AllowCdn
}}

$base = '{prefix}'
$outDir = Join-Path '{workEsc}' ([guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($outDir)

$latestTag = Resolve-VmlabLatestTag -LatestUrl ($base + 'releases/latest')
$latest404 = try {{ $null = Resolve-VmlabLatestTag -LatestUrl ($base + 'releases/latest-404'); 'OK' }} catch {{ $_.Exception.Message }}

$f1 = Join-Path $outDir 'ok.bin'
Invoke-VmlabDownload -Url ($base + 'ok-bin') -OutFile $f1 -Tag 'v0.5.0'
$okBytes = [IO.File]::ReadAllText($f1)
$createNewErr = try {{ Invoke-VmlabDownload -Url ($base + 'ok-bin') -OutFile $f1 -Tag 'v0.5.0'; 'OK' }} catch {{ $_.Exception.Message }}

$bomText = Invoke-VmlabDownload -Url ($base + 'ok-bom') -AsString -Tag 'v0.5.0'
$hugeErr = try {{ $null = Invoke-VmlabDownload -Url ($base + 'huge-sums') -AsString -Tag 'v0.5.0'; 'OK' }} catch {{ $_.Exception.Message }}

$f2 = Join-Path $outDir 'r302.bin'
Invoke-VmlabDownload -Url ($base + 'redir-302') -OutFile $f2 -Tag 'v0.5.0'
$r302Bytes = [IO.File]::ReadAllText($f2)

$f3 = Join-Path $outDir 'r307.bin'
Invoke-VmlabDownload -Url ($base + 'redir-307') -OutFile $f3 -Tag 'v0.5.0'
$r307Bytes = [IO.File]::ReadAllText($f3)

$loopErr = try {{ Invoke-VmlabDownload -Url ($base + 'redir-loop') -OutFile (Join-Path $outDir 'loop.bin') -Tag 'v0.5.0'; 'OK' }} catch {{ $_.Exception.Message }}
$evilErr = try {{ Invoke-VmlabDownload -Url ($base + 'redir-evil') -OutFile (Join-Path $outDir 'evil.bin') -Tag 'v0.5.0'; 'OK' }} catch {{ $_.Exception.Message }}
$err404 = try {{ Invoke-VmlabDownload -Url ($base + 'err-404') -OutFile (Join-Path $outDir 'e404.bin') -Tag 'v0.5.0'; 'OK' }} catch {{ $_.Exception.Message }}
$err500 = try {{ Invoke-VmlabDownload -Url ($base + 'err-500') -OutFile (Join-Path $outDir 'e500.bin') -Tag 'v0.5.0'; 'OK' }} catch {{ $_.Exception.Message }}
$dropErr = try {{ Invoke-VmlabDownload -Url ($base + 'drop') -OutFile (Join-Path $outDir 'drop.bin') -Tag 'v0.5.0'; 'OK' }} catch {{ $_.Exception.Message }}

@{{
    latestTag = $latestTag
    latest404 = $latest404
    okBytes = $okBytes
    createNewErr = $createNewErr
    bomText = $bomText
    hugeErr = $hugeErr
    r302Bytes = $r302Bytes
    r307Bytes = $r307Bytes
    loopErr = $loopErr
    evilErr = $evilErr
    err404 = $err404
    err500 = $err500
    dropErr = $dropErr
}} | ConvertTo-Json -Compress
";
            var runner = Path.Combine(workRoot, "http-test.ps1");
            File.WriteAllText(runner, ps);

            foreach (var shell in AvailableShells())
            {
                var res = JsonNode.Parse(RunPsFile(shell, runner))!.AsObject();
                Assert.Equal("v0.5.0", res["latestTag"]!.GetValue<string>());
                Assert.Contains("No published release", res["latest404"]!.GetValue<string>());
                Assert.Equal("VMLAB-BINARY-PAYLOAD", res["okBytes"]!.GetValue<string>());
                Assert.NotEqual("OK", res["createNewErr"]!.GetValue<string>());
                Assert.Equal("abc  vmlab-x64.exe\n", res["bomText"]!.GetValue<string>());
                Assert.Contains("exceeded 65536 bytes", res["hugeErr"]!.GetValue<string>());
                Assert.Equal("VMLAB-BINARY-PAYLOAD", res["r302Bytes"]!.GetValue<string>());
                Assert.Equal("VMLAB-BINARY-PAYLOAD", res["r307Bytes"]!.GetValue<string>());
                Assert.Contains("Too many redirects", res["loopErr"]!.GetValue<string>());
                Assert.Contains("untrusted host", res["evilErr"]!.GetValue<string>());
                Assert.Contains("HTTP 404", res["err404"]!.GetValue<string>());
                Assert.Contains("HTTP 500", res["err500"]!.GetValue<string>());
                Assert.Contains($"Failed to download '{prefix}drop'", res["dropErr"]!.GetValue<string>());
            }
        }
        finally
        {
            cts.Cancel();
            tcp.Stop();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        }
    }

    [Fact]
    public void TlsPolicyPreservesSystemDefaultAndCoreAndFixesLegacyDesktop()
    {
        var res = JsonNode.Parse(RunInstallFunction("Test-VmlabNeedsTls12",
            "$cases = @(" +
            "  @{ ed='Core'; p=0; exp=$false }," +
            "  @{ ed='Core'; p=240; exp=$false }," +
            "  @{ ed='Desktop'; p=0; exp=$false }," +
            "  @{ ed='Desktop'; p=3072; exp=$false }," +
            "  @{ ed='Desktop'; p=3312; exp=$false }," +
            "  @{ ed='Desktop'; p=240; exp=$true }" +
            "); " +
            "@($cases | ForEach-Object { @{ exp = $_.exp; actual = (Test-VmlabNeedsTls12 -Edition $_.ed -CurrentProtocol $_.p) } }) | ConvertTo-Json -Compress"))!.AsArray();

        foreach (var item in res)
            Assert.Equal(item!["exp"]!.GetValue<bool>(), item["actual"]!.GetValue<bool>());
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
    public void AuthenticodeVerificationPinsX500PublisherTimestampSignatureTypeAndRealCmdlet()
    {
        var tempUnsigned = Path.Combine(Path.GetTempPath(), $"vmlab-unsigned-{Guid.NewGuid():N}.ps1");
        try
        {
            File.WriteAllText(tempUnsigned, "# unsigned test file\n");
            var unsignedEsc = tempUnsigned.Replace("'", "''");
            var comSpecEsc = (Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe").Replace("'", "''");

            // Build real ASN.1 DER bytes for a Subject with L="X\nCN=Nikola Metulev\nO=Nikola Metulev\n" (M2).
            var craftedVal = Encoding.UTF8.GetBytes("X\nCN=Nikola Metulev\nO=Nikola Metulev\n");
            byte[] utf8Str = [0x0C, (byte)craftedVal.Length, .. craftedVal];
            byte[] oidL = [0x06, 0x03, 0x55, 0x04, 0x07]; // 2.5.4.7 (L)
            byte[] atv = [0x30, (byte)(oidL.Length + utf8Str.Length), .. oidL, .. utf8Str];
            byte[] rdnSet = [0x31, (byte)atv.Length, .. atv];
            byte[] dnDer = [0x30, (byte)rdnSet.Length, .. rdnSet];
            var dnB64 = Convert.ToBase64String(dnDer);

            var res = JsonNode.Parse(RunInstallFunction("Assert-VmlabSignature",
                // First exercise real Get-AuthenticodeSignature (unmocked) on an unsigned file and on cmd.exe (L2).
                $"$realUnsignedErr = try {{ Assert-VmlabSignature -FilePath '{unsignedEsc}'; 'OK' }} catch {{ $_.Exception.Message }}; " +
                $"$realWarnings = $null; Assert-VmlabSignature -FilePath '{unsignedEsc}' -AllowUnsigned -WarningVariable realWarnings -WarningAction SilentlyContinue; " +
                $"$realOsErr = try {{ Assert-VmlabSignature -FilePath '{comSpecEsc}'; 'OK' }} catch {{ $_.Exception.Message }}; " +
                // Now exercise all X.500 SubjectName, RDN, DER newline, timestamp, and signature-type branches.
                "$mkSigner = { param([string]$s) [pscustomobject]@{ Subject = $s; SubjectName = (New-Object System.Security.Cryptography.X509Certificates.X500DistinguishedName $s) } }; " +
                "$goodSigner = & $mkSigner 'CN=Nikola Metulev, O=Nikola Metulev, L=Redmond, S=wa, C=US'; " +
                $"$derDn = New-Object System.Security.Cryptography.X509Certificates.X500DistinguishedName (,[Convert]::FromBase64String('{dnB64}')); " +
                "$newlineSigner = [pscustomobject]@{ Subject = $derDn.Name; SubjectName = $derDn }; " +
                "$tsCert = [pscustomobject]@{ Subject = 'CN=Microsoft Time-Stamp Service' }; " +
                "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Authenticode'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }; " +
                "function Get-AuthenticodeSignature { [CmdletBinding()] param([string]$LiteralPath) $script:mockSig }; " +
                "Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; " +
                "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Authenticode'; IsOSBinary = $false; SignerCertificate = (& $mkSigner 'CN=Unrelated Third Party, O=Other Corp'); TimeStamperCertificate = $tsCert }; " +
                "$thirdParty = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
                "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Authenticode'; IsOSBinary = $false; SignerCertificate = (& $mkSigner 'CN=Evil, O=\"Corp, CN=Nikola Metulev, O=Nikola Metulev, Inc.\"'); TimeStamperCertificate = $tsCert }; " +
                "$quotedComma = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
                "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Authenticode'; IsOSBinary = $false; SignerCertificate = (& $mkSigner 'CN=Evil, CN=Nikola Metulev, O=Evil, O=Nikola Metulev'); TimeStamperCertificate = $tsCert }; " +
                "$dupRdn = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
                "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Authenticode'; IsOSBinary = $false; SignerCertificate = $newlineSigner; TimeStamperCertificate = $tsCert }; " +
                "$derNewline = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
                "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Catalog'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }; " +
                "$catalogSig = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
                "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Authenticode'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $null }; " +
                "$noTimestamp = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
                "$script:mockSig = [pscustomobject]@{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Authenticode'; IsOSBinary = $true; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }; " +
                "$osBinary = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
                "$script:mockSig = [pscustomobject]@{ Status = 'NotSigned'; StatusMessage = 'Not signed'; SignatureType = 'None'; IsOSBinary = $false; SignerCertificate = $null; TimeStamperCertificate = $null }; " +
                "$unsignedBlocked = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe'; 'OK' } catch { $_.Exception.Message }; " +
                "$warnings = $null; Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe' -AllowUnsigned -WarningVariable warnings -WarningAction SilentlyContinue; " +
                "$script:mockSig = [pscustomobject]@{ Status = 'HashMismatch'; StatusMessage = 'Tampered'; SignatureType = 'Authenticode'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }; " +
                "$tamperedBlocked = try { Assert-VmlabSignature -FilePath 'C:\\tmp\\vmlab-x64.exe' -AllowUnsigned; 'OK' } catch { $_.Exception.Message }; " +
                "@{ realUnsignedErr = $realUnsignedErr; realUnsignedWarn = ($realWarnings -join ' '); realOsErr = $realOsErr; thirdParty = $thirdParty; quotedComma = $quotedComma; dupRdn = $dupRdn; derNewline = $derNewline; catalogSig = $catalogSig; noTimestamp = $noTimestamp; osBinary = $osBinary; unsignedBlocked = $unsignedBlocked; unsignedWarning = ($warnings -join ' '); tamperedBlocked = $tamperedBlocked } | ConvertTo-Json -Compress"))!.AsObject();

            Assert.Contains("NotSigned", res["realUnsignedErr"]!.GetValue<string>());
            Assert.Contains("Skipping Authenticode verification", res["realUnsignedWarn"]!.GetValue<string>());
            Assert.Contains("Authenticode signature check failed", res["realOsErr"]!.GetValue<string>());
            Assert.Contains("unexpected signer", res["thirdParty"]!.GetValue<string>());
            Assert.Contains("unexpected signer", res["quotedComma"]!.GetValue<string>());
            Assert.Contains("unexpected signer", res["dupRdn"]!.GetValue<string>());
            Assert.Contains("invalid newline", res["derNewline"]!.GetValue<string>());
            Assert.Contains("SignatureType 'Authenticode'", res["catalogSig"]!.GetValue<string>());
            Assert.Contains("missing a trusted timestamp", res["noTimestamp"]!.GetValue<string>());
            Assert.Contains("OS catalog binary", res["osBinary"]!.GetValue<string>());
            Assert.Contains("-AllowUnsigned", res["unsignedBlocked"]!.GetValue<string>());
            Assert.Contains("Skipping Authenticode verification", res["unsignedWarning"]!.GetValue<string>());
            Assert.Contains("HashMismatch", res["tamperedBlocked"]!.GetValue<string>());
        }
        finally
        {
            if (File.Exists(tempUnsigned)) File.Delete(tempUnsigned);
        }
    }

    [Fact]
    public void DowngradeGuardBlocksPre050AndV050OverAdminUserReservedNamesAndCorruptConfig()
    {
        var workRoot = Path.Combine(Path.GetTempPath(), $"vmlab-compat-{Guid.NewGuid():N}");
        var v05Dir = Path.Combine(workRoot, "v05");
        var v05AdminDir = Path.Combine(workRoot, "v05-admin");
        var psBaseDir = Path.Combine(workRoot, "psbase");
        var keysDir = Path.Combine(workRoot, "keys");
        var corruptDir = Path.Combine(workRoot, "corrupt");
        var arrayRootDir = Path.Combine(workRoot, "array-root");
        var hugeDir = Path.Combine(workRoot, "huge");
        var juncTargetDir = Path.Combine(workRoot, "junc-target");
        var juncDir = Path.Combine(workRoot, "junc-data");
        var fileAsDataDir = Path.Combine(workRoot, "file-as-data");
        var cfgIsDir = Path.Combine(workRoot, "cfg-is-dir");
        var cfgIsJuncParent = Path.Combine(workRoot, "cfg-is-junc");
        var cfgIsJuncPath = Path.Combine(cfgIsJuncParent, "config.json");
        var missingDir = Path.Combine(workRoot, "does-not-exist");
        var v04Dir = Path.Combine(workRoot, "v04");
        var emptyDir = Path.Combine(workRoot, "empty");
        foreach (var d in new[] { v05Dir, v05AdminDir, psBaseDir, keysDir, corruptDir, arrayRootDir, hugeDir, juncTargetDir, cfgIsDir, Path.Combine(cfgIsDir, "config.json"), cfgIsJuncParent, v04Dir, emptyDir })
            Directory.CreateDirectory(d);
        File.WriteAllText(fileAsDataDir, "not-a-directory");

        foreach (var (link, target) in new[] { (juncDir, juncTargetDir), (cfgIsJuncPath, juncTargetDir) })
        {
            using var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
            mk.WaitForExit();
            Assert.Equal(0, mk.ExitCode);
        }

        var v05Json = """{"allowedSids":["S-1-5-21-1"],"defaultImage":"default","images":{"default":{"file":"master.vhdx","password":"secret","adminUser":"vmlab"}}}""";
        var v05AdminJson = """{"allowedSids":["S-1-5-21-1"],"defaultImage":"default","images":{"default":{"file":"master.vhdx","password":"secret","adminUser":"vmlab-admin"}}}""";
        var psBaseJson = """{"allowedSids":["S-1-5-21-1"],"defaultImage":"PSBase","images":{"PSBase":{"file":"PSBase.vhdx","password":"secret","adminUser":"vmlab-admin"}}}""";
        var keysJson = """{"allowedSids":["S-1-5-21-1"],"defaultImage":"default","images":{"Keys":{"file":"Keys.vhdx","password":"p1","adminUser":"vmlab-admin"},"default":{"file":"master.vhdx","password":"p2","adminUser":"vmlab-admin"}}}""";
        var corruptWithSecret = """{"allowedSids":["S-1-5-21-1"],"images":{"default":{"file":"master.vhdx","password":"SENTINEL-PASSWORD-XYZ","adminUser":"vmlab-admin"}""";
        var v05Config = Path.Combine(v05Dir, "config.json");
        var v05AdminConfig = Path.Combine(v05AdminDir, "config.json");
        File.WriteAllText(v05Config, v05Json);
        File.WriteAllText(v05AdminConfig, v05AdminJson);
        File.WriteAllText(Path.Combine(psBaseDir, "config.json"), psBaseJson);
        File.WriteAllText(Path.Combine(keysDir, "config.json"), keysJson);
        File.WriteAllText(Path.Combine(corruptDir, "config.json"), corruptWithSecret);
        File.WriteAllText(Path.Combine(arrayRootDir, "config.json"), "[]");
        File.WriteAllText(Path.Combine(hugeDir, "config.json"), new string(' ', 1024 * 1024 + 64));
        File.WriteAllText(Path.Combine(juncTargetDir, "config.json"), v05AdminJson);
        File.WriteAllText(Path.Combine(v04Dir, "config.json"), """{"allowedSids":["S-1-5-21-1"],"password":"secret"}""");

        try
        {
            var scriptEsc = ScriptPath.Replace("'", "''");
            var runner = Path.Combine(workRoot, "compat-test.ps1");
            File.WriteAllText(runner, $@"
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile('{scriptEsc}', [ref]$null, [ref]$null)
$usesConvertFromJson = [bool]($ast.FindAll({{ param($a) $a -is [Management.Automation.Language.CommandAst] -and $a.GetCommandName() -eq 'ConvertFrom-Json' }}, $true))
foreach ($fn in 'Assert-VmlabDataDirTrusted','Assert-VmlabVersionCompatible','Get-VmlabDataDir') {{
    . ([scriptblock]::Create($ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }}, $true).Extent.Text))
}}

# Read the actual owner SID of the newly created temp folder so the test works both non-elevated (user SID)
# and elevated on windows-latest CI runners (BUILTIN\Administrators S-1-5-32-544).
$dirOwner = (Get-Acl -LiteralPath '{v05Dir.Replace("'", "''")}').GetOwner([Security.Principal.SecurityIdentifier]).Value
$trustMe = @($dirOwner)
$syntheticNonMatching = @('S-1-5-21-0-0-0-99999')

# H1 & M3: Trust checks for missing dir, file-as-dir, NTFS junction, directory/junction config.json, untrusted owner, and oversized config.json.
$missingTrusted = Assert-VmlabDataDirTrusted -DataDir '{missingDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe
$fileDataErr = try {{ $null = Assert-VmlabDataDirTrusted -DataDir '{fileAsDataDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$cfgDirErr = try {{ $null = Assert-VmlabDataDirTrusted -DataDir '{cfgIsDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$cfgJuncErr = try {{ $null = Assert-VmlabDataDirTrusted -DataDir '{cfgIsJuncParent.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$juncErr = try {{ Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{juncDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$untrustedOwnerErr = try {{ Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{v05Dir.Replace("'", "''")}' -TrustedOwnerSids $syntheticNonMatching; 'OK' }} catch {{ $_.Exception.Message }}
$hugeErr = try {{ Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{hugeDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}

$v04OverV05 = try {{ Assert-VmlabVersionCompatible -Tag 'v0.4.0' -DataDir '{v05Dir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{v05Dir.Replace("'", "''")}' -TrustedOwnerSids $trustMe
Assert-VmlabVersionCompatible -Tag 'v0.5.0-rc1' -DataDir '{v05Dir.Replace("'", "''")}' -TrustedOwnerSids $trustMe
Assert-VmlabVersionCompatible -Tag 'v0.6.0' -DataDir '{v05Dir.Replace("'", "''")}' -TrustedOwnerSids $trustMe

$v05OverAdmin = try {{ Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{v05AdminDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$v04OverAdmin = try {{ Assert-VmlabVersionCompatible -Tag 'v0.4.0' -DataDir '{v05AdminDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
Assert-VmlabVersionCompatible -Tag 'v0.5.1' -DataDir '{v05AdminDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe
Assert-VmlabVersionCompatible -Tag 'v0.6.0' -DataDir '{v05AdminDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe

$v04OverPsBase = try {{ Assert-VmlabVersionCompatible -Tag 'v0.4.0' -DataDir '{psBaseDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$v05OverPsBase = try {{ Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{psBaseDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
Assert-VmlabVersionCompatible -Tag 'v0.6.0' -DataDir '{psBaseDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe

$v05OverKeys = try {{ Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{keysDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$v04WithName = try {{ Assert-VmlabVersionCompatible -Tag 'v0.4.0' -DataDir '{emptyDir.Replace("'", "''")}' -Name 'extra' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$v04WithStandby = try {{ Assert-VmlabVersionCompatible -Tag 'v0.4.0' -DataDir '{emptyDir.Replace("'", "''")}' -Standby 'off' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$rc1WithStandby = try {{ Assert-VmlabVersionCompatible -Tag 'v0.5.0-rc1' -DataDir '{emptyDir.Replace("'", "''")}' -Standby 'off' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
Assert-VmlabVersionCompatible -Tag 'v0.5.0-rc1' -DataDir '{emptyDir.Replace("'", "''")}' -Name 'extra' -TrustedOwnerSids $trustMe
Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{emptyDir.Replace("'", "''")}' -Name 'extra' -Standby 'off' -TrustedOwnerSids $trustMe

# M1: Verify malformed config.json leaks zero secret text into thrown error OR $global:Error,
# EVEN when $global:Error is already full at $MaximumErrorCount (256-entry ring buffer).
$global:Error.Clear()
$maxErr = if (Get-Variable -Name MaximumErrorCount -ErrorAction SilentlyContinue) {{ [int]$MaximumErrorCount }} else {{ 256 }}
for ($i = 0; $i -lt $maxErr; $i++) {{
    Write-Error ""fill-$i"" -ErrorAction SilentlyContinue
}}
$corruptV04 = try {{ Assert-VmlabVersionCompatible -Tag 'v0.4.0' -DataDir '{corruptDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$corruptV05 = try {{ Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{corruptDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}
$globalErrorText = ($global:Error | ForEach-Object {{ $_.ToString() }}) -join ""`n""
$arrayRootV05 = try {{ Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{arrayRootDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe; 'OK' }} catch {{ $_.Exception.Message }}

Assert-VmlabVersionCompatible -Tag 'v0.4.0' -DataDir '{v04Dir.Replace("'", "''")}' -TrustedOwnerSids $trustMe
Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{v04Dir.Replace("'", "''")}' -TrustedOwnerSids $trustMe
Assert-VmlabVersionCompatible -Tag 'v0.4.0' -DataDir '{emptyDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe
Assert-VmlabVersionCompatible -Tag 'v0.5.0' -DataDir '{emptyDir.Replace("'", "''")}' -TrustedOwnerSids $trustMe

# Verify Get-VmlabDataDir uses CommonApplicationData rather than an overridden ProgramData env var (M2).
$origPd = $env:ProgramData
try {{
    $env:ProgramData = 'C:\TempOverriddenProgramData'
    $dataDir = Get-VmlabDataDir
}} finally {{
    $env:ProgramData = $origPd
}}
$expectedDataDir = [IO.Path]::Combine([Environment]::GetFolderPath('CommonApplicationData'), 'vmlab')

@{{
    usesConvertFromJson = $usesConvertFromJson
    missingTrusted = $missingTrusted
    fileDataErr = $fileDataErr
    cfgDirErr = $cfgDirErr
    cfgJuncErr = $cfgJuncErr
    juncErr = $juncErr
    untrustedOwnerErr = $untrustedOwnerErr
    hugeErr = $hugeErr
    v04OverV05 = $v04OverV05
    v05OverAdmin = $v05OverAdmin
    v04OverAdmin = $v04OverAdmin
    v04OverPsBase = $v04OverPsBase
    v05OverPsBase = $v05OverPsBase
    v05OverKeys = $v05OverKeys
    v04WithName = $v04WithName
    v04WithStandby = $v04WithStandby
    rc1WithStandby = $rc1WithStandby
    corruptV04 = $corruptV04
    corruptV05 = $corruptV05
    globalErrorText = $globalErrorText
    arrayRootV05 = $arrayRootV05
    dataDirMatchesKnownFolder = ($dataDir -eq $expectedDataDir)
}} | ConvertTo-Json -Compress
");

            foreach (var shell in AvailableShells())
            {
                var res = JsonNode.Parse(RunPsFile(shell, runner))!.AsObject();
                // M1: install.ps1 must never invoke ConvertFrom-Json (avoids PS 7 Event 4103 Module Logging).
                Assert.False(res["usesConvertFromJson"]!.GetValue<bool>());
                // H1/M3: Verify all DataDir and config.json trust checks.
                Assert.False(res["missingTrusted"]!.GetValue<bool>());
                Assert.Contains("is not a directory", res["fileDataErr"]!.GetValue<string>());
                Assert.Contains("is not a file", res["cfgDirErr"]!.GetValue<string>());
                Assert.Contains("is a link (junction or symlink)", res["cfgJuncErr"]!.GetValue<string>());
                Assert.Contains("is a link (junction or symlink)", res["juncErr"]!.GetValue<string>());
                Assert.Contains("was not created by an administrator", res["untrustedOwnerErr"]!.GetValue<string>());
                Assert.Contains("exceeds 1048576 bytes", res["hugeErr"]!.GetValue<string>());

                Assert.Contains("Refusing to install v0.4.0 over a v0.5+ config", res["v04OverV05"]!.GetValue<string>());
                Assert.Contains("post-v0.5.0 config", res["v05OverAdmin"]!.GetValue<string>());
                Assert.Contains("vmlab-admin", res["v05OverAdmin"]!.GetValue<string>());
                Assert.Contains("Refusing to install v0.4.0 over a v0.5+ config", res["v04OverAdmin"]!.GetValue<string>());
                Assert.Contains("Refusing to install v0.4.0 over a v0.5+ config", res["v04OverPsBase"]!.GetValue<string>());
                Assert.Contains("PSBase", res["v05OverPsBase"]!.GetValue<string>());
                Assert.Contains("vmlab-admin", res["v05OverPsBase"]!.GetValue<string>());
                Assert.Contains("post-v0.5.0 config", res["v05OverKeys"]!.GetValue<string>());
                Assert.Contains("vmlab-admin", res["v05OverKeys"]!.GetValue<string>());
                Assert.Contains("does not support -Name", res["v04WithName"]!.GetValue<string>());
                Assert.Contains("does not support -Standby", res["v04WithStandby"]!.GetValue<string>());
                Assert.Contains("does not support -Standby", res["rc1WithStandby"]!.GetValue<string>());
                // H1/M1: Malformed config.json fails closed and NEVER leaks plaintext VM passwords even when $global:Error is full.
                Assert.Contains("Cannot verify existing vmlab config", res["corruptV04"]!.GetValue<string>());
                Assert.Contains("Cannot verify existing vmlab config", res["corruptV05"]!.GetValue<string>());
                Assert.DoesNotContain("SENTINEL-PASSWORD-XYZ", res["corruptV04"]!.GetValue<string>());
                Assert.DoesNotContain("SENTINEL-PASSWORD-XYZ", res["corruptV05"]!.GetValue<string>());
                Assert.DoesNotContain("SENTINEL-PASSWORD-XYZ", res["globalErrorText"]!.GetValue<string>());
                Assert.Contains("unexpected JSON root", res["arrayRootV05"]!.GetValue<string>());
                Assert.True(res["dataDirMatchesKnownFolder"]!.GetValue<bool>());
            }

            Assert.Equal(v05Json, File.ReadAllText(v05Config));
            Assert.Equal(v05AdminJson, File.ReadAllText(v05AdminConfig));
        }
        finally
        {
            if (Directory.Exists(juncDir)) Directory.Delete(juncDir, false);
            if (Directory.Exists(cfgIsJuncPath)) Directory.Delete(cfgIsJuncPath, false);
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        }
    }

    [Fact]
    public void PreconditionsAndImagePathResolutionEnforceArchFilesystemProviderAndHomeExpansion()
    {
        var workRoot = Path.Combine(Path.GetTempPath(), $"vmlab-img-{Guid.NewGuid():N}");
        var realDir = Path.Combine(workRoot, "real");
        var subDir = Path.Combine(realDir, "sub");
        var juncDir = Path.Combine(workRoot, "junc");
        var juncDenyDir = Path.Combine(workRoot, "junc-deny");
        var juncDenyReaDir = Path.Combine(workRoot, "junc-deny-rea");
        var juncDenyRDir = Path.Combine(workRoot, "junc-deny-r");
        Directory.CreateDirectory(subDir);
        var tempImg = Path.Combine(subDir, "win.iso");
        try
        {
            File.WriteAllText(tempImg, "dummy");
            foreach (var j in new[] { juncDir, juncDenyDir, juncDenyReaDir, juncDenyRDir })
            {
                using var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{j}\" \"{realDir}\"") { CreateNoWindow = true, UseShellExecute = false })!;
                mk.WaitForExit();
                Assert.Equal(0, mk.ExitCode);
            }
            // H1/H2: Deny RD, Deny REA, and Deny R on junctions (Deny R causes PS 7 .LinkTarget to return $null).
            foreach (var (jd, perm) in new[] { (juncDenyDir, "(RD)"), (juncDenyReaDir, "(REA)"), (juncDenyRDir, "(R)") })
            {
                using var deny = Process.Start(new ProcessStartInfo("icacls.exe", $"\"{jd}\" /L /deny \"*S-1-1-0:{perm}\"") { CreateNoWindow = true, UseShellExecute = false })!;
                deny.WaitForExit();
                Assert.Equal(0, deny.ExitCode);
            }

            var scriptEsc = ScriptPath.Replace("'", "''");
            var escaped = tempImg.Replace("'", "''");
            var juncDirEsc = juncDir.Replace("'", "''");
            var juncImgEsc = Path.Combine(juncDir, "sub", "win.iso").Replace("'", "''");
            var juncMissingChildEsc = Path.Combine(juncDir, "missing-child", "win.iso").Replace("'", "''");
            var juncDenyImgEsc = Path.Combine(juncDenyDir, "sub", "win.iso").Replace("'", "''");
            var juncDenyReaImgEsc = Path.Combine(juncDenyReaDir, "sub", "win.iso").Replace("'", "''");
            var juncDenyRImgEsc = Path.Combine(juncDenyRDir, "sub", "win.iso").Replace("'", "''");
            var realDirEsc = realDir.Replace("'", "''");

            var runner = Path.Combine(workRoot, "precond-test.ps1");
            File.WriteAllText(runner, $@"
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile('{scriptEsc}', [ref]$null, [ref]$null)
foreach ($fn in 'Assert-VmlabInstallPreconditions', 'Test-VmlabReparsePointIsLink', 'Resolve-VmlabImagePath') {{
    . ([scriptblock]::Create($ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }}, $true).Extent.Text))
}}

$armEval = try {{ Assert-VmlabInstallPreconditions -Arch 'arm64' -Eval; 'OK' }} catch {{ $_.Exception.Message }}
$freshX64 = try {{ Assert-VmlabInstallPreconditions -Arch 'x64' -HasExistingInstall $false; 'OK' }} catch {{ $_.Exception.Message }}
$freshArm = try {{ Assert-VmlabInstallPreconditions -Arch 'arm64' -HasExistingInstall $false; 'OK' }} catch {{ $_.Exception.Message }}
Assert-VmlabInstallPreconditions -Arch 'x64' -HasExistingInstall $true
Assert-VmlabInstallPreconditions -Arch 'x64' -Eval -HasExistingInstall $false
$resolved = Resolve-VmlabImagePath -Image '  {escaped}  '
$envErr = try {{ Push-Location Env:\; try {{ $null = Resolve-VmlabImagePath -Image 'Env:\PATH'; 'OK' }} finally {{ Pop-Location }} }} catch {{ $_.Exception.Message }}
$uncErr = try {{ $null = Resolve-VmlabImagePath -Image '\\server\share\win.iso'; 'OK' }} catch {{ $_.Exception.Message }}
$uncFwdErr = try {{ $null = Resolve-VmlabImagePath -Image '//server/share/win.iso'; 'OK' }} catch {{ $_.Exception.Message }}
$netDriveErr = try {{ $null = Resolve-VmlabImagePath -Image '{escaped}' -DriveType ([IO.DriveType]::Network); 'OK' }} catch {{ $_.Exception.Message }}
$juncAncestorErr = try {{ $null = Resolve-VmlabImagePath -Image '{juncImgEsc}'; 'OK' }} catch {{ $_.Exception.Message }}
$juncTopDownErr = try {{ $null = Resolve-VmlabImagePath -Image '{juncMissingChildEsc}'; 'OK' }} catch {{ $_.Exception.Message }}
$juncDenyErr = try {{ $null = Resolve-VmlabImagePath -Image '{juncDenyImgEsc}'; 'OK' }} catch {{ $_.Exception.Message }}
$juncDenyReaErr = try {{ $null = Resolve-VmlabImagePath -Image '{juncDenyReaImgEsc}'; 'OK' }} catch {{ $_.Exception.Message }}
$juncDenyRErr = try {{ $null = Resolve-VmlabImagePath -Image '{juncDenyRImgEsc}'; 'OK' }} catch {{ $_.Exception.Message }}
$juncDirectErr = try {{ $null = Resolve-VmlabImagePath -Image '{juncDirEsc}'; 'OK' }} catch {{ $_.Exception.Message }}
$dirErr = try {{ $null = Resolve-VmlabImagePath -Image '{realDirEsc}'; 'OK' }} catch {{ $_.Exception.Message }}
$trailingSlashImgErr = try {{ $null = Resolve-VmlabImagePath -Image '{escaped}\'; 'OK' }} catch {{ $_.Exception.Message }}
$regHomeErr = try {{ Push-Location HKLM:\SOFTWARE; try {{ $null = Resolve-VmlabImagePath -Image '~\nonexistent-vmlab-image-12345.iso'; 'OK' }} finally {{ Pop-Location }} }} catch {{ $_.Exception.Message }}

# M4: Verify live inbox fsutil.exe reparsepoint query exits 0 and reports the real 0xA0000003 junction tag.
$fsutilExe = [IO.Path]::Combine([Environment]::GetFolderPath('System'), 'fsutil.exe')
$fsutilOut = (@(& $fsutilExe reparsepoint query '{juncDirEsc}' 2>&1) | ForEach-Object {{ $_.ToString() }}) -join ""`n""
$fsutilExit = $LASTEXITCODE

# H1: Verify reparse-tag classification on Archive|ReparsePoint (0x420) allows hydrated OneDrive & CompactOS and rejects symlinks/junctions/unparseable output.
$rpAttrs = [IO.FileAttributes]::Archive -bor [IO.FileAttributes]::ReparsePoint
$tagOneDrive = Test-VmlabReparsePointIsLink -Path '{escaped}' -Attributes $rpAttrs -ReparseQueryOutput 'Reparse Tag Value : 0x9000101a'
$tagCompactOs = Test-VmlabReparsePointIsLink -Path '{escaped}' -Attributes $rpAttrs -ReparseQueryOutput 'Reparse Tag Value : 0x80000017'
$tagSymlink = Test-VmlabReparsePointIsLink -Path '{escaped}' -Attributes $rpAttrs -ReparseQueryOutput 'Reparse Tag Value : 0xa000000c'
$tagJunction = Test-VmlabReparsePointIsLink -Path '{escaped}' -Attributes $rpAttrs -ReparseQueryOutput 'Reparse Tag Value : 0xa0000003'
$tagUnparseable = Test-VmlabReparsePointIsLink -Path '{escaped}' -Attributes $rpAttrs -ReparseQueryOutput 'Error: Access is denied.'

@{{
    armEval = $armEval
    freshX64 = $freshX64
    freshArm = $freshArm
    resolved = $resolved
    envErr = $envErr
    uncErr = $uncErr
    uncFwdErr = $uncFwdErr
    netDriveErr = $netDriveErr
    juncAncestorErr = $juncAncestorErr
    juncTopDownErr = $juncTopDownErr
    juncDenyErr = $juncDenyErr
    juncDenyReaErr = $juncDenyReaErr
    juncDenyRErr = $juncDenyRErr
    juncDirectErr = $juncDirectErr
    dirErr = $dirErr
    trailingSlashImgErr = $trailingSlashImgErr
    regHomeErr = $regHomeErr
    fsutilExit = $fsutilExit
    fsutilOut = $fsutilOut
    tagOneDrive = $tagOneDrive
    tagCompactOs = $tagCompactOs
    tagSymlink = $tagSymlink
    tagJunction = $tagJunction
    tagUnparseable = $tagUnparseable
}} | ConvertTo-Json -Compress
", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            foreach (var shell in AvailableShells())
            {
                var res = JsonNode.Parse(RunPsFile(shell, runner))!.AsObject();
                Assert.Contains("only available for x64", res["armEval"]!.GetValue<string>());
                Assert.Contains("-Eval", res["freshX64"]!.GetValue<string>());
                Assert.Contains("-Image", res["freshX64"]!.GetValue<string>());
                Assert.DoesNotContain("Administrator PowerShell", res["freshX64"]!.GetValue<string>());
                Assert.Contains("-Image", res["freshArm"]!.GetValue<string>());
                Assert.DoesNotContain("-Eval", res["freshArm"]!.GetValue<string>());
                Assert.DoesNotContain("Administrator PowerShell", res["freshArm"]!.GetValue<string>());
                Assert.Equal(Path.GetFullPath(tempImg), res["resolved"]!.GetValue<string>());
                Assert.Contains("local filesystem path", res["envErr"]!.GetValue<string>());
                Assert.Contains("local filesystem path", res["uncErr"]!.GetValue<string>());
                Assert.Contains("local filesystem path", res["uncFwdErr"]!.GetValue<string>());
                Assert.Contains("network drive", res["netDriveErr"]!.GetValue<string>());
                Assert.Contains("cannot go through a link", res["juncAncestorErr"]!.GetValue<string>());
                Assert.Contains("cannot go through a link", res["juncTopDownErr"]!.GetValue<string>());
                Assert.Contains("cannot go through a link", res["juncDenyErr"]!.GetValue<string>());
                Assert.Contains("cannot go through a link", res["juncDenyReaErr"]!.GetValue<string>());
                Assert.Contains("cannot go through a link", res["juncDenyRErr"]!.GetValue<string>());
                Assert.Contains("cannot use a link", res["juncDirectErr"]!.GetValue<string>());
                Assert.Contains("Image file not found", res["dirErr"]!.GetValue<string>());
                Assert.Contains("Image file not found", res["trailingSlashImgErr"]!.GetValue<string>());
                Assert.Contains("Image file not found", res["regHomeErr"]!.GetValue<string>());
                Assert.DoesNotContain("~", res["regHomeErr"]!.GetValue<string>());
                Assert.Equal(0, res["fsutilExit"]!.GetValue<int>());
                Assert.Contains("0xa0000003", res["fsutilOut"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
                Assert.False(res["tagOneDrive"]!.GetValue<bool>());
                Assert.False(res["tagCompactOs"]!.GetValue<bool>());
                Assert.True(res["tagSymlink"]!.GetValue<bool>());
                Assert.True(res["tagJunction"]!.GetValue<bool>());
                Assert.True(res["tagUnparseable"]!.GetValue<bool>());
            }
        }
        finally
        {
            foreach (var jd in new[] { juncDenyDir, juncDenyReaDir, juncDenyRDir })
            {
                if (Directory.Exists(jd))
                {
                    try
                    {
                        using var restore = Process.Start(new ProcessStartInfo("icacls.exe", $"\"{jd}\" /L /remove:d \"*S-1-1-0\"") { CreateNoWindow = true, UseShellExecute = false })!;
                        restore.WaitForExit();
                    }
                    catch { }
                    Directory.Delete(jd, false);
                }
            }
            if (Directory.Exists(juncDir)) Directory.Delete(juncDir, false);
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        }
    }

    [Fact]
    public void SetupArgumentsForwardSupportedFlagsAndRejectNameOrUserInjection()
    {
        var res = JsonNode.Parse(RunInstallFunctions(new[] { "Test-VmlabUserSid", "Get-VmlabValidatedSetupOptions", "Get-VmlabSetupArguments" },
            "$bare = @(Get-VmlabSetupArguments); " +
            "$evalArgs = @(Get-VmlabSetupArguments -Eval -Name 'win11-eval' -User 'CORP\\alice' -Standby ON -Force); " +
            "$sidArgs = @(Get-VmlabSetupArguments -Eval -UserSid 'S-1-12-1-123-456-789-1001'); " +
            "$localSidArgs = @(Get-VmlabSetupArguments -Eval -UserSid 'S-1-5-21-100-200-300-1001'); " +
            "$adminRidArgs = @(Get-VmlabSetupArguments -Eval -UserSid 'S-1-5-21-100-200-300-500'); " +
            "$userWinsOverSid = @(Get-VmlabSetupArguments -Eval -User 'CORP\\alice' -UserSid 'S-1-5-21-1-2-3-1001'); " +
            "$imgArgs = @(Get-VmlabSetupArguments -Image 'C:\\My Images\\win11.iso' -Name 'custom' -Standby false); " +
            "$trueArgs = @(Get-VmlabSetupArguments -Eval -Standby True); " +
            "$bothErr = try { $null = Get-VmlabSetupArguments -Eval -Image 'a.iso'; 'OK' } catch { $_.Exception.Message }; " +
            "$nameOnlyErr = try { $null = Get-VmlabSetupArguments -Name 'win11'; 'OK' } catch { $_.Exception.Message }; " +
            "$nameInjectErr = try { $null = Get-VmlabSetupArguments -Eval -Name 'win11\\\" --force --user DOMAIN\\other --name win11'; 'OK' } catch { $_.Exception.Message }; " +
            "$userDashErr = try { $null = Get-VmlabSetupArguments -Eval -User '--force'; 'OK' } catch { $_.Exception.Message }; " +
            "$userQuoteErr = try { $null = Get-VmlabSetupArguments -Eval -User 'CORP\\a\" --force'; 'OK' } catch { $_.Exception.Message }; " +
            "$userTrailingSlashErr = try { $null = Get-VmlabSetupArguments -Eval -User 'CORP\\alice\\'; 'OK' } catch { $_.Exception.Message }; " +
            "$badSidErrs = @('S-1-5-21-1 --force', 'S-1-1-0', 'S-1-5-11', 'S-1-5-32-545', 'S-1-5-18', 'S-1-5-21-1-2-3-512', 'S-1-5-21-1-2-3-513', 'S-1-5-21-1-2-3-999', 'S-1-5-21-1-2-3-4294967296' | ForEach-Object { try { $null = Get-VmlabSetupArguments -Eval -UserSid $_; 'OK' } catch { $_.Exception.Message } }); " +
            "$badStandbyErr = try { $null = Get-VmlabSetupArguments -Standby maybe; 'OK' } catch { $_.Exception.Message }; " +
            "@{ bare = $bare; evalArgs = $evalArgs; sidArgs = $sidArgs; localSidArgs = $localSidArgs; adminRidArgs = $adminRidArgs; userWinsOverSid = $userWinsOverSid; imgArgs = $imgArgs; trueArgs = $trueArgs; bothErr = $bothErr; nameOnlyErr = $nameOnlyErr; nameInjectErr = $nameInjectErr; userDashErr = $userDashErr; userQuoteErr = $userQuoteErr; userTrailingSlashErr = $userTrailingSlashErr; badSidErrs = $badSidErrs; badStandbyErr = $badStandbyErr } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal(new[] { "setup" }, res["bare"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--eval", "--name", "win11-eval", "--user", @"CORP\alice", "--standby", "on", "--force" },
            res["evalArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--eval", "--user-sid", "S-1-12-1-123-456-789-1001" },
            res["sidArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--eval", "--user-sid", "S-1-5-21-100-200-300-1001" },
            res["localSidArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--eval", "--user-sid", "S-1-5-21-100-200-300-500" },
            res["adminRidArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--eval", "--user", @"CORP\alice" },
            res["userWinsOverSid"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--image", @"C:\My Images\win11.iso", "--name", "custom", "--standby", "off" },
            res["imgArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "setup", "--eval", "--standby", "on" },
            res["trueArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("either -Eval or -Image", res["bothErr"]!.GetValue<string>());
        Assert.Contains("-Name requires -Eval or -Image", res["nameOnlyErr"]!.GetValue<string>());
        Assert.Contains("Invalid image name", res["nameInjectErr"]!.GetValue<string>());
        Assert.Contains("Invalid user name", res["userDashErr"]!.GetValue<string>());
        Assert.Contains("Invalid user name", res["userQuoteErr"]!.GetValue<string>());
        Assert.Contains("Invalid user name", res["userTrailingSlashErr"]!.GetValue<string>());
        foreach (var sidErr in res["badSidErrs"]!.AsArray())
            Assert.Contains("Invalid user SID", sidErr!.GetValue<string>());
        Assert.Contains("-Standby must be 'on' or 'off'", res["badStandbyErr"]!.GetValue<string>());
    }

    [Fact]
    public void InstallerAssetResolutionAndMsiArgumentsPreferMsiAndFallbackToLegacyExe()
    {
        var msiHash = new string('a', 64);
        var msiHash2 = new string('c', 64);
        var exeHash = new string('b', 64);
        var res = JsonNode.Parse(RunInstallFunctions(
            new[] { "Test-VmlabUserSid", "Get-VmlabExpectedHash", "Get-VmlabValidatedSetupOptions", "Resolve-VmlabInstallerAsset", "Get-VmlabMsiArguments", "Format-VmlabMsiArguments", "Assert-VmlabSupportedWindowsEdition", "Get-VmlabNextStepMessage" },
            $"$both = Resolve-VmlabInstallerAsset -SumsContent \"{msiHash}  vmlab-x64.msi`n{exeHash}  vmlab-x64.exe\" -Arch 'x64'; " +
            $"$msiOnly = Resolve-VmlabInstallerAsset -SumsContent \"{msiHash}  vmlab-arm64.msi\" -Arch 'arm64'; " +
            $"$exeOnly = Resolve-VmlabInstallerAsset -SumsContent \"{exeHash}  vmlab-x64.exe\" -Arch 'x64'; " +
            $"$conflictErr = try {{ $null = Resolve-VmlabInstallerAsset -SumsContent \"{msiHash}  vmlab-x64.msi`n{msiHash2}  vmlab-x64.msi\" -Arch 'x64'; 'OK' }} catch {{ $_.Exception.Message }}; " +
            "$missErr = try { $null = Resolve-VmlabInstallerAsset -SumsContent 'deadbeef' -Arch 'x64'; 'OK' } catch { $_.Exception.Message }; " +
            "$argsSid = @(Get-VmlabMsiArguments -MsiPath 'C:\\Temp\\vmlab-x64.msi' -UserSid 'S-1-5-21-1-2-3-1001' -Standby off -LogPath 'C:\\Temp\\msi.log'); " +
            "$argsUser = @(Get-VmlabMsiArguments -MsiPath 'C:\\My Temp\\vmlab-x64.msi' -User 'CORP\\Jane Doe' -UserSid 'S-1-5-21-1-2-3-1001' -Standby on); " +
            "$quoted = @(Format-VmlabMsiArguments -Arguments $argsUser); " +
            "$badSidErr = try { $null = Get-VmlabMsiArguments -MsiPath 'C:\\Temp\\vmlab-x64.msi' -UserSid 'S-1-1-0'; 'OK' } catch { $_.Exception.Message }; " +
            "$homeErr = try { Assert-VmlabSupportedWindowsEdition -EditionId 'CoreSingleLanguage'; 'OK' } catch { $_.Exception.Message }; " +
            "$proOk = try { Assert-VmlabSupportedWindowsEdition -EditionId 'Professional'; 'OK' } catch { $_.Exception.Message }; " +
            "$fileInUseMsg = Get-VmlabNextStepMessage -Installed $false -RebootRequired -FileInUseReboot; " +
            "@{ both = $both; msiOnly = $msiOnly; exeOnly = $exeOnly; conflictErr = $conflictErr; missErr = $missErr; argsSid = $argsSid; quoted = $quoted; badSidErr = $badSidErr; homeErr = $homeErr; proOk = $proOk; fileInUseMsg = $fileInUseMsg } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal("vmlab-x64.msi", res["both"]!["AssetName"]!.GetValue<string>());
        Assert.Equal("msi", res["both"]!["Kind"]!.GetValue<string>());
        Assert.Equal(msiHash, res["both"]!["ExpectedHash"]!.GetValue<string>());

        Assert.Equal("vmlab-arm64.msi", res["msiOnly"]!["AssetName"]!.GetValue<string>());
        Assert.Equal("msi", res["msiOnly"]!["Kind"]!.GetValue<string>());

        Assert.Equal("vmlab-x64.exe", res["exeOnly"]!["AssetName"]!.GetValue<string>());
        Assert.Equal("exe", res["exeOnly"]!["Kind"]!.GetValue<string>());

        Assert.Contains("conflicting hashes", res["conflictErr"]!.GetValue<string>());
        Assert.Contains("does not contain a valid SHA-256 entry", res["missErr"]!.GetValue<string>());
        Assert.Equal(
            new[] { "/i", @"C:\Temp\vmlab-x64.msi", "/qn", "/norestart", "/l*v", @"C:\Temp\msi.log", "VMLAB_INSTALLER_SID=S-1-5-21-1-2-3-1001", "VMLAB_STANDBY=off" },
            res["argsSid"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(
            new[] { "/i", "\"C:\\My Temp\\vmlab-x64.msi\"", "/qn", "/norestart", "VMLAB_USER=\"CORP\\Jane Doe\"", "VMLAB_STANDBY=on" },
            res["quoted"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("Invalid user SID", res["badSidErr"]!.GetValue<string>());
        Assert.Contains("Windows Home does not include Hyper-V", res["homeErr"]!.GetValue<string>());
        Assert.Equal("OK", res["proOk"]!.GetValue<string>());
        Assert.Contains("in-use file", res["fileInUseMsg"]!.GetValue<string>());
        Assert.DoesNotContain("Hyper-V enabled", res["fileInUseMsg"]!.GetValue<string>());
    }

    [Fact]
    public void OfflineEndToEndMsiFlowHandlesExit0Exit3010Exit1603LocalSystemAndSpacedUser()
    {
        var workRoot = Path.Combine(Path.GetTempPath(), $"vmlab-msi-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);
        try
        {
            var scriptText = File.ReadAllText(ScriptPath);
            var msiBytes = Encoding.UTF8.GetBytes("fake-msi-payload-0.9.0");
            var msiHash = Convert.ToHexString(SHA256.HashData(msiBytes)).ToLowerInvariant();
            var installDir = Path.Combine(workRoot, "ProgramFiles", "vmlab");
            var dataDir = Path.Combine(workRoot, "ProgramData", "vmlab");
            var stagingBase = Path.Combine(workRoot, "Temp");
            Directory.CreateDirectory(stagingBase);

            var runner = Path.Combine(workRoot, "msi-e2e.ps1");
            var escScript = ScriptPath.Replace("'", "''");
            var escInstall = installDir.Replace("'", "''");
            var escData = dataDir.Replace("'", "''");
            var escStage = stagingBase.Replace("'", "''");
            File.WriteAllText(runner, $@"
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$raw = [IO.File]::ReadAllText('{escScript}')
$mockScript = $raw
$mockScript = $mockScript.Replace('function Test-VmlabIsAdmin {{', 'function Test-VmlabIsAdmin {{ return $true }}; function __UnusedIsAdmin {{')
$mockScript = $mockScript.Replace('function Assert-VmlabSupportedWindowsEdition {{', 'function Assert-VmlabSupportedWindowsEdition {{ return }}; function __UnusedEdition {{')
$mockScript = $mockScript.Replace('function Get-VmlabInstallDir {{', ""function Get-VmlabInstallDir {{ return '{escInstall}' }}; function __UnusedInstallDir {{"")
$mockScript = $mockScript.Replace('function Get-VmlabDataDir {{', ""function Get-VmlabDataDir {{ return '{escData}' }}; function __UnusedDataDir {{"")
$mockScript = $mockScript.Replace('function New-VmlabStagingDir {{', ""function New-VmlabStagingDir {{ `$d = Join-Path '{escStage}' ([guid]::NewGuid().ToString('N')); New-Item -ItemType Directory -Force `$d | Out-Null; return `$d }}; function __UnusedStage {{"")
$mockScript = $mockScript.Replace('function Assert-VmlabSignature {{', 'function Assert-VmlabSignature {{ param([string]$FilePath, [switch]$AllowUnsigned) }}; function __UnusedSig {{')
$mockScript = $mockScript.Replace('function Resolve-VmlabLatestTag {{', ""function Resolve-VmlabLatestTag {{ return 'v0.9.0' }}; function __UnusedLatest {{"")
$mockScript = $mockScript.Replace('function Test-VmlabHyperVServicePresent {{', 'function Test-VmlabHyperVServicePresent {{ return [bool]$global:__mockVmms }}; function __UnusedVmms {{')
$mockScript = $mockScript.Replace('function Get-VmlabCurrentUserSid {{', 'function Get-VmlabCurrentUserSid {{ return [string]$global:__mockSid }}; function __UnusedSid {{')
$mockScript = $mockScript.Replace('function Invoke-VmlabDownload {{', @'
function Invoke-VmlabDownload {{
    param([string]$Url, [string]$OutFile = '', [switch]$AsString, [string]$Repo = '', [string]$Tag = '', [string]$AssetName = '')
    if ($AsString) {{ return ""{msiHash}  vmlab-x64.msi`n{msiHash}  vmlab-arm64.msi"" }}
    [IO.File]::WriteAllBytes($OutFile, [Text.Encoding]::UTF8.GetBytes('fake-msi-payload-0.9.0'))
}}; function __UnusedDl {{
'@)

function Run-Scenario([int]$MockExit, [bool]$MockVmms, [string]$MockSid, [hashtable]$Params, [bool]$WriteInstalledExe, [string]$MockLogLine = '') {{
    $global:__mockVmms = $MockVmms
    $global:__mockSid = $MockSid
    $global:__capturedArgs = @()
    $global:__capturedOut = [System.Collections.Generic.List[string]]::new()
    if (Test-Path '{escInstall}') {{ Remove-Item '{escInstall}' -Recurse -Force }}
    $origPath = $env:PATH
    $env:PATH = 'C:\Windows\System32'
    function Write-Host {{
        param([Parameter(Position=0, ValueFromRemainingArguments=$true)]$Object)
        $global:__capturedOut.Add(((@($Object) | % {{ [string]$_ }}) -join ' '))
    }}
    function Start-Process {{
        param([string]$FilePath, [string[]]$ArgumentList, [string]$WorkingDirectory, [switch]$NoNewWindow, [switch]$Wait, [switch]$PassThru)
        $global:__capturedArgs = @($ArgumentList)
        for ($i = 0; $i -lt $ArgumentList.Count - 1; $i++) {{
            if ($ArgumentList[$i] -eq '/l*v' -and $MockLogLine) {{
                $lp = $ArgumentList[$i + 1].Trim('""')
                [IO.File]::WriteAllText($lp, $MockLogLine)
            }}
        }}
        if ($WriteInstalledExe) {{
            New-Item -ItemType Directory -Force '{escInstall}' | Out-Null
            [IO.File]::WriteAllText((Join-Path '{escInstall}' 'vmlab.exe'), 'installed')
        }}
        return [pscustomobject]@{{ ExitCode = $MockExit }}
    }}
    $errMsg = ''
    try {{
        & ([scriptblock]::Create($mockScript)) @Params
    }} catch {{
        $errMsg = $_.Exception.Message
    }}
    $pathAfter = $env:PATH
    $env:PATH = $origPath
    return @{{
        args = $global:__capturedArgs
        out = ($global:__capturedOut -join ""`n"")
        err = $errMsg
        pathAfter = $pathAfter
        lastExit = $global:LASTEXITCODE
    }}
}}

$scOk = Run-Scenario -MockExit 0 -MockVmms $true -MockSid 'S-1-5-21-1-2-3-1001' -Params @{{ User = 'CONTOSO\Jane Doe'; Standby = 'off' }} -WriteInstalledExe $true
$scSys = Run-Scenario -MockExit 0 -MockVmms $true -MockSid 'S-1-5-18' -Params @{{}} -WriteInstalledExe $true
$sc3010Hv = Run-Scenario -MockExit 3010 -MockVmms $false -MockSid 'S-1-5-21-1-2-3-1001' -Params @{{}} -WriteInstalledExe $true
$sc3010Lock = Run-Scenario -MockExit 3010 -MockVmms $true -MockSid 'S-1-5-21-1-2-3-1001' -Params @{{}} -WriteInstalledExe $true
$sc1603 = Run-Scenario -MockExit 1603 -MockVmms $true -MockSid 'S-1-5-21-1-2-3-1001' -Params @{{}} -WriteInstalledExe $false -MockLogLine (""MSI (s) (00:00) [12:00:00:000]: Doing action: LaunchConditions`r`nAction ended 12:00:00: LaunchConditions. Return value 1.`r`nError 1722. There is a problem with this Windows Installer package. MsiPostInstall failed.`r`nAction ended 12:00:01: MsiPostInstall. Return value 3.`r`nAction ended 12:00:02: InstallFinalize. Return value 3.`r`nAction ended 12:00:02: INSTALL. Return value 3."")
$sc1603Rv3 = Run-Scenario -MockExit 1603 -MockVmms $true -MockSid 'S-1-5-21-1-2-3-1001' -Params @{{}} -WriteInstalledExe $false -MockLogLine (""MSI (s) (00:00) [12:00:00:000]: Doing action: LaunchConditions`r`nAction ended 12:00:00: LaunchConditions. Return value 1.`r`nAction ended 12:00:01: MsiPostInstall. Return value 3.`r`nAction ended 12:00:02: INSTALL. Return value 3."")
$sc1603LaunchFail = Run-Scenario -MockExit 1603 -MockVmms $true -MockSid 'S-1-5-21-1-2-3-1001' -Params @{{}} -WriteInstalledExe $false -MockLogLine (""MSI (s) (00:00) [12:00:00:000]: Doing action: LaunchConditions`r`nAction ended 12:00:00: LaunchConditions. Return value 3.`r`nAction ended 12:00:00: INSTALL. Return value 3."")

@{{ ok = $scOk; sys = $scSys; hv3010 = $sc3010Hv; lock3010 = $sc3010Lock; err1603 = $sc1603; err1603Rv3 = $sc1603Rv3; err1603LaunchFail = $sc1603LaunchFail }} | ConvertTo-Json -Depth 5 -Compress
", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var res = JsonNode.Parse(RunPsFile("powershell.exe", runner))!.AsObject();

            // 1. Spaced user + exit 0 refreshes PATH cleanly.
            var ok = res["ok"]!.AsObject();
            Assert.Equal("", ok["err"]!.GetValue<string>());
            Assert.Contains("VMLAB_USER=\"CONTOSO\\Jane Doe\"", ok["args"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Contains("VMLAB_STANDBY=off", ok["args"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Contains("/l*v", ok["args"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Contains(installDir, ok["pathAfter"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

            // 2. LocalSystem (S-1-5-18) omits VMLAB_INSTALLER_SID and VMLAB_USER_SID without crashing (H4 + H6).
            var sys = res["sys"]!.AsObject();
            Assert.Equal("", sys["err"]!.GetValue<string>());
            Assert.DoesNotContain(sys["args"]!.AsArray().Select(n => n!.GetValue<string>()), a => a.StartsWith("VMLAB_USER_SID=", StringComparison.Ordinal) || a.StartsWith("VMLAB_INSTALLER_SID=", StringComparison.Ordinal));

            // 3. Exit 3010 without vmms -> Hyper-V enabled message; exit 3010 with vmms -> in-use file message (H5).
            //    Also verify non-admin / implicit caller SID is passed via VMLAB_INSTALLER_SID (never VMLAB_USER_SID) (H4).
            var hv3010 = res["hv3010"]!.AsObject();
            Assert.Equal("", hv3010["err"]!.GetValue<string>());
            Assert.Contains("VMLAB_INSTALLER_SID=S-1-5-21-1-2-3-1001", hv3010["args"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.DoesNotContain(hv3010["args"]!.AsArray().Select(n => n!.GetValue<string>()), a => a.StartsWith("VMLAB_USER_SID=", StringComparison.Ordinal));
            Assert.Contains("Hyper-V enabled", hv3010["out"]!.GetValue<string>());
            Assert.Equal(3010, hv3010["lastExit"]!.GetValue<int>());

            var lock3010 = res["lock3010"]!.AsObject();
            Assert.Equal("", lock3010["err"]!.GetValue<string>());
            Assert.Contains("in-use file", lock3010["out"]!.GetValue<string>());
            Assert.DoesNotContain("Hyper-V enabled", lock3010["out"]!.GetValue<string>());
            Assert.Equal(3010, lock3010["lastExit"]!.GetValue<int>());

            // 4. H3 + M3: Exit 1603 ignores passing 'Doing action: LaunchConditions', surfaces specific Error 1722
            //    line (NOT trailing INSTALL Return value 3) + msi-setup.log hint, and still catches LaunchConditions Return value 3.
            var err1603 = res["err1603"]!.AsObject();
            Assert.Contains("exit code 1603", err1603["err"]!.GetValue<string>());
            Assert.Contains("Error 1722", err1603["err"]!.GetValue<string>());
            Assert.Contains("msi-setup.log", err1603["err"]!.GetValue<string>());
            Assert.DoesNotContain("Doing action: LaunchConditions", err1603["err"]!.GetValue<string>());
            Assert.DoesNotContain("INSTALL. Return value 3", err1603["err"]!.GetValue<string>());

            var err1603Rv3 = res["err1603Rv3"]!.AsObject();
            Assert.Contains("MsiPostInstall. Return value 3", err1603Rv3["err"]!.GetValue<string>());
            Assert.Contains("msi-setup.log", err1603Rv3["err"]!.GetValue<string>());
            Assert.DoesNotContain("Doing action: LaunchConditions", err1603Rv3["err"]!.GetValue<string>());
            Assert.DoesNotContain("INSTALL. Return value 3", err1603Rv3["err"]!.GetValue<string>());

            var err1603LaunchFail = res["err1603LaunchFail"]!.AsObject();
            Assert.Contains("LaunchConditions. Return value 3", err1603LaunchFail["err"]!.GetValue<string>());
            Assert.DoesNotContain("msi-setup.log", err1603LaunchFail["err"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        }
    }

    [Fact]
    public void PathRefreshInstallDirRerunCommandEscapingAndNextStepHandleEdgeCases()
    {
        var res = JsonNode.Parse(RunInstallFunctions(new[] { "Format-VmlabPowerShellString", "Get-VmlabInstallDir", "Add-VmlabPathEntry", "Get-VmlabRerunCommand", "Get-VmlabNextStepMessage" },
            "$dirWow64 = Get-VmlabInstallDir -ProgramW6432 'C:\\Program Files' -ProgramFiles 'C:\\Program Files (x86)'; " +
            "$dirFallback = Get-VmlabInstallDir -ProgramW6432 '' -ProgramFiles 'C:\\Program Files'; " +
            "$added = Add-VmlabPathEntry -CurrentPath 'C:\\Windows\\System32;' -Directory 'C:\\Program Files\\vmlab'; " +
            "$dedup = Add-VmlabPathEntry -CurrentPath 'C:\\Windows;c:\\program files\\vmlab\\;C:\\Tools' -Directory 'C:\\Program Files\\vmlab'; " +
            "$dedupQuoted = Add-VmlabPathEntry -CurrentPath 'C:\\Windows;\"C:\\Program Files\\vmlab\"' -Directory 'C:\\Program Files\\vmlab'; " +
            "$dedupQuotedSlash = Add-VmlabPathEntry -CurrentPath 'C:\\Windows;\"C:\\Program Files\\vmlab\\\"' -Directory 'C:\\Program Files\\vmlab'; " +
            "$semiOnly = Add-VmlabPathEntry -CurrentPath ';;;' -Directory 'C:\\Program Files\\vmlab'; " +
            "$empty = Add-VmlabPathEntry -CurrentPath '' -Directory 'C:\\Program Files\\vmlab'; " +
            "$rerunBare = Get-VmlabRerunCommand; " +
            "$smartQuoteImg = \"C:\\tmp\\a$([char]0x2019) ; Write-Output INJECTED; #win.iso\"; " +
            "$rerunSmart = Get-VmlabRerunCommand -Version 'v0.5.0' -Image $smartQuoteImg -Name 'win11' -User 'CORP\\alice' -Standby off -Force; " +
            "$parseErrs = $null; $parsedRerun = [Management.Automation.Language.Parser]::ParseInput($rerunSmart, [ref]$null, [ref]$parseErrs); " +
            "$stmtCount = $parsedRerun.EndBlock.Statements.Count; " +
            "$newlineErr = try { $null = Get-VmlabRerunCommand -Image \"a`nb\"; 'OK' } catch { $_.Exception.Message }; " +
            "$nextReady = Get-VmlabNextStepMessage -Installed $true; " +
            "$nextNamed = Get-VmlabNextStepMessage -Installed $true -Name 'custom'; " +
            "$nextDefault = Get-VmlabNextStepMessage -Installed $true -Name 'default'; " +
            "$nextEval = Get-VmlabNextStepMessage -Installed $true -Eval; " +
            "$nextEvalNamed = Get-VmlabNextStepMessage -Installed $true -Name 'win11' -Eval; " +
            "$nextNeedsImgX64 = Get-VmlabNextStepMessage -Installed $true -NeedsImage $true -Arch 'x64'; " +
            "$nextNeedsImgShared = Get-VmlabNextStepMessage -Installed $true -NeedsImage $true -Arch 'x64' -SharedPc $true; " +
            "$nextNeedsImgArm64 = Get-VmlabNextStepMessage -Installed $true -NeedsImage $true -Arch 'arm64'; " +
            "$nextReboot = Get-VmlabNextStepMessage -Installed $false -RerunCommand $rerunSmart; " +
            "@{ dirWow64 = $dirWow64; dirFallback = $dirFallback; added = $added; dedup = $dedup; dedupQuoted = $dedupQuoted; dedupQuotedSlash = $dedupQuotedSlash; semiOnly = $semiOnly; empty = $empty; rerunBare = $rerunBare; rerunSmart = $rerunSmart; parseErrCount = $parseErrs.Count; stmtCount = $stmtCount; newlineErr = $newlineErr; nextReady = $nextReady; nextNamed = $nextNamed; nextDefault = $nextDefault; nextEval = $nextEval; nextEvalNamed = $nextEvalNamed; nextNeedsImgX64 = $nextNeedsImgX64; nextNeedsImgShared = $nextNeedsImgShared; nextNeedsImgArm64 = $nextNeedsImgArm64; nextReboot = $nextReboot } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(@"C:\Program Files\vmlab", res["dirWow64"]!.GetValue<string>());
        Assert.Equal(@"C:\Program Files\vmlab", res["dirFallback"]!.GetValue<string>());
        Assert.Equal(@"C:\Windows\System32;C:\Program Files\vmlab", res["added"]!.GetValue<string>());
        Assert.Equal(@"C:\Windows;c:\program files\vmlab\;C:\Tools", res["dedup"]!.GetValue<string>());
        Assert.Equal(@"C:\Windows;""C:\Program Files\vmlab""", res["dedupQuoted"]!.GetValue<string>());
        Assert.Equal(@"C:\Windows;""C:\Program Files\vmlab\""", res["dedupQuotedSlash"]!.GetValue<string>());
        Assert.Equal(@"C:\Program Files\vmlab", res["semiOnly"]!.GetValue<string>());
        Assert.Equal(@"C:\Program Files\vmlab", res["empty"]!.GetValue<string>());
        Assert.Equal("irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex", res["rerunBare"]!.GetValue<string>());
        Assert.Contains("-User 'CORP\\alice'", res["rerunSmart"]!.GetValue<string>());
        Assert.Contains("[char]8217", res["rerunSmart"]!.GetValue<string>());
        // Unicode smart-quote U+2019 must be escaped losslessly so the printed command parses as exactly one statement.
        Assert.Equal(0, res["parseErrCount"]!.GetValue<int>());
        Assert.Equal(1, res["stmtCount"]!.GetValue<int>());
        Assert.Contains("line breaks", res["newlineErr"]!.GetValue<string>());
        Assert.EndsWith("Next: vmlab new", res["nextReady"]!.GetValue<string>());
        Assert.EndsWith("Next: vmlab new --image custom", res["nextNamed"]!.GetValue<string>());
        Assert.EndsWith("Next: vmlab new", res["nextDefault"]!.GetValue<string>());
        Assert.Contains("Next: vmlab new (run vmlab status to see evaluation expiry)", res["nextEval"]!.GetValue<string>());
        Assert.Contains("Next: vmlab new --image win11 (run vmlab status to see evaluation expiry)", res["nextEvalNamed"]!.GetValue<string>());
        Assert.Contains("Next: vmlab image add --eval", res["nextNeedsImgX64"]!.GetValue<string>());
        Assert.Contains("Administrator terminal", res["nextNeedsImgShared"]!.GetValue<string>());
        Assert.DoesNotContain("no need to open a new one", res["nextNeedsImgShared"]!.GetValue<string>());
        Assert.Contains("vmlab image add --source <windows-arm64.iso>", res["nextNeedsImgArm64"]!.GetValue<string>());
        Assert.DoesNotContain("--eval", res["nextNeedsImgArm64"]!.GetValue<string>());
        Assert.DoesNotContain("no need to open a new one", res["nextNeedsImgArm64"]!.GetValue<string>());
        Assert.Contains("After restarting", res["nextReboot"]!.GetValue<string>());
        Assert.DoesNotContain("vmlab is ready", res["nextReboot"]!.GetValue<string>());
    }

    [Fact]
    public void StagingDirRejectsJunctionReparsePointsAndCreatesAtomicProtectedAcls()
    {
        var workRoot = Path.Combine(Path.GetTempPath(), $"vmlab-stage-{Guid.NewGuid():N}");
        var realTarget = Path.Combine(workRoot, "real-target");
        var sentinelFile = Path.Combine(realTarget, "keep.txt");
        var junctionPath = Path.Combine(workRoot, "junction-dir");
        var safeBase = Path.Combine(workRoot, "safe-base");
        Directory.CreateDirectory(realTarget);
        Directory.CreateDirectory(safeBase);
        File.WriteAllText(sentinelFile, "precious");

        try
        {
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{realTarget}\"") { CreateNoWindow = true, UseShellExecute = false })!)
            {
                mk.WaitForExit();
                Assert.Equal(0, mk.ExitCode);
            }

            var scriptEsc = ScriptPath.Replace("'", "''");
            var jEsc = junctionPath.Replace("'", "''");
            var bEsc = safeBase.Replace("'", "''");
            var runner = Path.Combine(workRoot, "stage-test.ps1");
            File.WriteAllText(runner, $@"
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile('{scriptEsc}', [ref]$null, [ref]$null)
foreach ($fn in 'New-VmlabAdminDirectorySecurity','New-VmlabStagingDir','Remove-VmlabStagingDir') {{
    . ([scriptblock]::Create($ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }}, $true).Extent.Text))
}}

$adminAcl = New-VmlabAdminDirectorySecurity
$owner = $adminAcl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value
$protected = $adminAcl.AreAccessRulesProtected
$sids = @($adminAcl.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]) | ForEach-Object {{ $_.IdentityReference.Value + ':' + $_.FileSystemRights + ':' + $_.AccessControlType }} | Sort-Object)

$jErr = try {{ $null = New-VmlabStagingDir -BaseDir '{jEsc}' -Acl $adminAcl; 'OK' }} catch {{ $_.Exception.Message }}
Remove-VmlabStagingDir -Path '{jEsc}'

# Exercise the real atomic CreateDirectory(dir, acl) path in both PS 5.1 and PS 7 using a non-admin-writable ACL.
$meAcl = New-Object System.Security.AccessControl.DirectorySecurity
$meSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
$meAcl.SetAccessRuleProtection($true, $false)
$meAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule ($meSid, [System.Security.AccessControl.FileSystemRights]::FullControl, ([System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit), [System.Security.AccessControl.PropagationFlags]::None, [System.Security.AccessControl.AccessControlType]::Allow)))
$created = New-VmlabStagingDir -BaseDir '{bEsc}' -Acl $meAcl
$createdAclProtected = (Get-Acl -LiteralPath $created).AreAccessRulesProtected
Remove-VmlabStagingDir -Path $created
$createdRemoved = -not (Test-Path -LiteralPath $created)

@{{ jErr = $jErr; owner = $owner; protected = $protected; sids = $sids; createdAclProtected = $createdAclProtected; createdRemoved = $createdRemoved }} | ConvertTo-Json -Compress
");

            foreach (var shell in AvailableShells())
            {
                var res = JsonNode.Parse(RunPsFile(shell, runner))!.AsObject();
                Assert.Contains("reparse point", res["jErr"]!.GetValue<string>());
                Assert.True(File.Exists(sentinelFile), "Remove-VmlabStagingDir must never follow a junction to delete target files.");
                Assert.Equal("S-1-5-32-544", res["owner"]!.GetValue<string>());
                Assert.True(res["protected"]!.GetValue<bool>());
                Assert.Equal(new[]
                {
                    "S-1-5-18:FullControl:Allow",
                    "S-1-5-32-544:FullControl:Allow"
                }, res["sids"]!.AsArray().Select(n => n!.GetValue<string>()));
                Assert.True(res["createdAclProtected"]!.GetValue<bool>());
                Assert.True(res["createdRemoved"]!.GetValue<bool>());
            }
        }
        finally
        {
            if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, false);
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        }
    }

    [Fact]
    public void EndToEndOfflineFlowCoversAdminGateLocksTlsSwitchRebootUpgradeAndScopeIsolation()
    {
        var workRoot = Path.Combine(Path.GetTempPath(), $"vmlab-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);
        try
        {
            var scriptEsc = ScriptPath.Replace("'", "''");
            var workEsc = workRoot.Replace("'", "''");

            // Build a real console stub .exe offline and substitute only network + admin-staging host edges
            // while keeping Assert-VmlabReleaseUrl, FileShare.Read lock, SHA-256, Authenticode, TLS switch/restore,
            // installed-binary hash verification, PATH refresh, and cleanup completely real.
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
        // Windows allows renaming a running .exe unless an open handle omits FileShare.Delete.
        var renameBlocked = false;
        try {{ File.Move(self, self + "".moved""); }} catch {{ renameBlocked = true; }}
        if (!string.IsNullOrEmpty(log)) {{
            File.WriteAllText(log, (renameBlocked ? ""RENAME_BLOCKED"" : ""RENAME_ALLOWED"") + ""|"" + Environment.CurrentDirectory + ""|"" + string.Join("" "", args));
        }}
        var stderrMsg = Environment.GetEnvironmentVariable(""VMLAB_STUB_STDERR"");
        if (!string.IsNullOrEmpty(stderrMsg)) {{
            Console.Error.WriteLine(stderrMsg);
        }}
        var createPath = Environment.GetEnvironmentVariable(""VMLAB_STUB_CREATE_EXE"");
        if (!string.IsNullOrEmpty(createPath)) {{
            Directory.CreateDirectory(Path.GetDirectoryName(createPath));
            File.Copy(self, createPath, true);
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
$replacements = @(
    @{{ Name = 'Resolve-VmlabLatestTag'; Body = 'function Resolve-VmlabLatestTag {{ param([string]$Repo = ''nmetulev/vmlab'', [string]$LatestUrl = '''') $script:netCalls++; return $script:mockLatestTag }}' }},
    @{{ Name = 'Invoke-VmlabDownload'; Body = 'function Invoke-VmlabDownload {{ param([string]$Url, [string]$OutFile = '''', [switch]$AsString, [int]$MaxStringBytes = 65536, [string]$Repo = ''nmetulev/vmlab'', [string]$Tag = '''', [string]$AssetName = '''') $script:netCalls++; $script:protoInsideDownload = [Net.ServicePointManager]::SecurityProtocol; Assert-VmlabReleaseUrl -Url $Url -Repo $Repo -Tag $Tag -AssetName $AssetName; if ($AsString) {{ return $script:mockSums }}; $script:lastTempDir = [IO.Path]::GetDirectoryName($OutFile); [IO.File]::Copy($script:mockExeSource, $OutFile, $true) }}' }},
    @{{ Name = 'Test-VmlabIsAdmin'; Body = 'function Test-VmlabIsAdmin {{ return $script:mockIsAdmin }}' }},
    @{{ Name = 'Test-VmlabIsInteractive'; Body = 'function Test-VmlabIsInteractive {{ return $true }}' }},
    @{{ Name = 'Get-VmlabCurrentUserSid'; Body = 'function Get-VmlabCurrentUserSid {{ return $script:mockCallerSid }}' }},
    @{{ Name = 'Start-VmlabElevatedProcess'; Body = 'function Start-VmlabElevatedProcess {{ param([string]$FilePath, [string[]]$ArgumentList, [string]$WorkingDirectory = '''', [string]$LogPipe = '''', [hashtable]$State = $null) $script:elevCalls++; $script:lastElevFile = $FilePath; $script:lastElevArgs = $ArgumentList; $script:lastElevWorkDir = $WorkingDirectory; $script:lastElevPipe = $LogPipe; if ($script:elevCreateExe) {{ [void][IO.Directory]::CreateDirectory((Split-Path $script:elevCreateExe)); [IO.File]::WriteAllText($script:elevCreateExe, ''installed'') }}; return $script:elevExitCode }}' }},
    @{{ Name = 'Test-VmlabHyperVServicePresent'; Body = 'function Test-VmlabHyperVServicePresent {{ return $script:mockHasVmms }}' }},
    @{{ Name = 'Get-VmlabDataDir'; Body = 'function Get-VmlabDataDir {{ return $script:mockDataDir }}' }},
    @{{ Name = 'Assert-VmlabDataDirTrusted'; Body = 'function Assert-VmlabDataDirTrusted {{ param([string]$DataDir, [string[]]$TrustedOwnerSids = @()) try {{ $a = [IO.File]::GetAttributes($DataDir) }} catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {{ return $false }}; if (($a -band [IO.FileAttributes]::ReparsePoint) -ne 0) {{ throw ""$DataDir is a link (junction or symlink)"" }}; return (($a -band [IO.FileAttributes]::Directory) -ne 0) }}' }},
    @{{ Name = 'New-VmlabStagingDir'; Body = 'function New-VmlabStagingDir {{ param([string]$BaseDir = '''', [System.Security.AccessControl.DirectorySecurity]$Acl = $null) $d = [IO.Path]::Combine($script:stageRoot, ''vmlab-install-'' + [guid]::NewGuid().ToString(''N'')); [void][IO.Directory]::CreateDirectory($d); return $d }}' }}
)
$nodes = @($replacements | ForEach-Object {{
    $n = $_
    $fn = $ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $n.Name }}, $true)
    if ($null -eq $fn) {{ throw ""Function not found: $($n.Name)"" }}
    [pscustomobject]@{{ Start = $fn.Extent.StartOffset; End = $fn.Extent.EndOffset; Body = $n.Body }}
}} | Sort-Object Start -Descending)

$testScript = $raw
foreach ($item in $nodes) {{
    $testScript = $testScript.Substring(0, $item.Start) + $item.Body + $testScript.Substring($item.End)
}}

# Reuse install.ps1's own Get-VmlabArch so E2E arch detection matches under x64-emulated Arm64 too (M3).
$archFnAst = $ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Get-VmlabArch' }}, $true)
$detectedArch = & ([scriptblock]::Create($archFnAst.Extent.Text + '; Get-VmlabArch'))

$script:hostLog = [System.Collections.Generic.List[string]]::new()
$script:netCalls = 0
$script:lastTempDir = ''
$script:stageRoot = Join-Path $work 'stage'
[void][IO.Directory]::CreateDirectory($script:stageRoot)
$script:mockIsAdmin = $true
$script:mockLatestTag = 'v0.5.0'
$script:mockCallerSid = 'S-1-5-21-100-200-300-1001'
$script:elevCalls = 0
$script:lastElevFile = ''
$script:lastElevArgs = @()
$script:lastElevWorkDir = ''
$script:elevCreateExe = ''
$script:elevExitCode = 0
$script:mockHasVmms = $true
$script:mockDataDir = Join-Path $work 'empty-data'
$script:mockExeSource = $stubExe
$script:mockSums = ""$stubHash  vmlab-x64.exe`n$stubHash  vmlab-arm64.exe`n""
$script:protoInsideDownload = $null
$script:sigLockWriteBlocked = $false
$script:sigLockRenameBlocked = $false
$goodSigner = [pscustomobject]@{{ Subject = 'CN=Nikola Metulev, O=Nikola Metulev, L=Redmond, S=wa, C=US'; SubjectName = (New-Object System.Security.Cryptography.X509Certificates.X500DistinguishedName 'CN=Nikola Metulev, O=Nikola Metulev, L=Redmond, S=wa, C=US') }}
$tsCert = [pscustomobject]@{{ Subject = 'CN=Microsoft Time-Stamp Service' }}
$script:mockSig = [pscustomobject]@{{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Authenticode'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }}

function Write-Host {{ param([Parameter(ValueFromRemainingArguments=$true)]$m) $script:hostLog.Add(($m -join ' ')) }}
function Get-AuthenticodeSignature {{
    [CmdletBinding()] param([string]$LiteralPath)
    # Non-tautological FileShare.Read lock check BEFORE the exe process is ever launched (M6).
    $script:sigLockWriteBlocked = $false
    try {{ $fs = [IO.File]::OpenWrite($LiteralPath); $fs.Dispose() }} catch {{ $script:sigLockWriteBlocked = $true }}
    $script:sigLockRenameBlocked = $false
    try {{ [IO.File]::Move($LiteralPath, $LiteralPath + '.pre') }} catch {{ $script:sigLockRenameBlocked = $true }}
    $script:mockSig
}}

$origPf = $env:ProgramW6432
$origPath = $env:PATH
$origProto = [Net.ServicePointManager]::SecurityProtocol
$origPwd = $PWD.ProviderPath
$isDesktop = $PSVersionTable.ContainsKey('PSEdition') -and $PSVersionTable['PSEdition'] -eq 'Desktop'
try {{
    $dummyIso = Join-Path $work 'win.iso'
    [IO.File]::WriteAllText($dummyIso, 'iso')
    $isX64 = ($detectedArch -eq 'x64')
    $imgParams = if ($isX64) {{ @{{ Eval = $true }} }} else {{ @{{ Image = $dummyIso }} }}
    $expectedImgArgs = if ($isX64) {{ '--eval' }} else {{ ""--image $dummyIso"" }}
    $expectedRerunFlag = if ($isX64) {{ '-Eval' }} else {{ '-Image' }}

    # 1. Fresh PC behavior for <= v0.6.0 vs >= v0.7.0:
    #    - Explicit -Version v0.6.0 without image fails fast before any network call (0 netCalls)
    #    - Bare iex when latest resolves to v0.5.0/v0.6.0 fails after Resolve-VmlabLatestTag (1 netCall) before downloading
    #    - Explicit -Version v0.7.0 -Eval (or -Image/-Name/-Force) fails fast before any network call with vmlab image add hint
    #    - Bare iex when latest resolves to v0.7.0 succeeds on a fresh PC with zero image flags and prints vmlab image add next step
    $pf1 = Join-Path $work 'pf1'
    $env:ProgramW6432 = $pf1
    $script:mockDataDir = Join-Path $pf1 'pd\vmlab'
    $env:PATH = 'C:\Windows\System32'
    $script:netCalls = 0
    $script:mockIsAdmin = $true
    $script:mockHasVmms = $true
    $freshV06ExplicitErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.6.0'; 'OK' }} catch {{ $_.Exception.Message }}
    $freshV06ExplicitNetCalls = $script:netCalls
    $freshV07EvalErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.7.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    $freshV07ForceErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.7.0' -Force; 'OK' }} catch {{ $_.Exception.Message }}
    $freshV07RejectNetCalls = $script:netCalls
    $script:mockLatestTag = 'v0.6.0'
    $freshIexErr = try {{ $testScript | Invoke-Expression; 'OK' }} catch {{ $_.Exception.Message }}
    $freshNetCalls = $script:netCalls

    # Fresh PC bare iex when latest resolves to v0.7.0 installs image-less setup and prints vmlab image add guidance
    $pf1v07 = Join-Path $work 'pf1v07'
    $env:ProgramW6432 = $pf1v07
    $script:mockDataDir = Join-Path $pf1v07 'pd\vmlab'
    $env:PATH = 'C:\Windows\System32'
    $log1v07 = Join-Path $work 'log1v07.txt'
    $env:VMLAB_STUB_LOG = $log1v07
    $env:VMLAB_STUB_CREATE_EXE = Join-Path $pf1v07 'vmlab\vmlab.exe'
    $env:VMLAB_STUB_EXIT = '0'
    $env:VMLAB_STUB_STDERR = ''
    $script:mockLatestTag = 'v0.7.0'
    $script:hostLog.Clear()
    $testScript | Invoke-Expression
    $v07FreshLog = [IO.File]::ReadAllText($log1v07)
    $v07FreshPath = $env:PATH
    $v07FreshMsg = ($script:hostLog -join ""`n"")
    $script:netCalls = 0
    $v07LatestEvalErr = try {{ & ([scriptblock]::Create($testScript)) @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    $v07LatestEvalNetCalls = $script:netCalls
    $script:mockLatestTag = 'v0.5.0'

    # 2. Non-admin auto-elevates without network calls or staging, and refreshes caller PATH on exit 0
    $pf2 = Join-Path $work 'pf2'
    $env:ProgramW6432 = $pf2
    $script:mockDataDir = Join-Path $pf2 'pd\vmlab'
    $env:PATH = 'C:\Windows\System32'
    $script:netCalls = 0
    $script:elevCalls = 0
    $script:lastTempDir = ''
    $script:elevCreateExe = Join-Path $pf2 'vmlab\vmlab.exe'
    $script:elevExitCode = 0
    $script:hostLog.Clear()
    $script:mockIsAdmin = $false
    & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams
    $nonAdminNetCalls = $script:netCalls
    $nonAdminElevCalls = $script:elevCalls
    $nonAdminTempDir = $script:lastTempDir
    $nonAdminPath = $env:PATH
    $nonAdminMsg = ($script:hostLog -join ""`n"")
    $script:elevCreateExe = ''
    $script:mockIsAdmin = $true

    # 3. Happy path + CWD isolation + legacy PS 5.1 TLS switch/restore + pre-launch & in-process lock checks (H2, H3, M6)
    $pf3 = Join-Path $work 'pf3'
    $env:ProgramW6432 = $pf3
    $env:PATH = 'C:\Windows\System32'
    $log3 = Join-Path $work 'log3.txt'
    $env:VMLAB_STUB_LOG = $log3
    $env:VMLAB_STUB_CREATE_EXE = Join-Path $pf3 'vmlab\vmlab.exe'
    $env:VMLAB_STUB_EXIT = '0'
    $env:VMLAB_STUB_STDERR = ''
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    $script:protoInsideDownload = $null
    if ($isDesktop) {{ [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls }}
    & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams -Name 'win11' -User 'CORP\alice' -Standby false -Force
    $pwdRestored = ($PWD.ProviderPath -eq $origPwd)
    $protoAfterHappy = [Net.ServicePointManager]::SecurityProtocol
    $tlsSwitchedAndRestored = if ($isDesktop) {{ ($script:protoInsideDownload -eq [Net.SecurityProtocolType]::Tls12) -and ($protoAfterHappy -eq [Net.SecurityProtocolType]::Tls) }} else {{ $true }}
    if ($isDesktop) {{ [Net.ServicePointManager]::SecurityProtocol = $origProto }}
    $happyLog = [IO.File]::ReadAllText($log3)
    $happyStageDir = $script:lastTempDir
    $happyPath = $env:PATH
    $happyTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $happyMsg = ($script:hostLog -join ""`n"")
    $happyPreLockWrite = $script:sigLockWriteBlocked
    $happyPreLockRename = $script:sigLockRenameBlocked

    # 4. Hyper-V reboot path on fresh install: exit 0 with no vmlab.exe installed (H4)
    $pf4 = Join-Path $work 'pf4'
    $env:ProgramW6432 = $pf4
    $env:PATH = 'C:\Windows\System32'
    $log4 = Join-Path $work 'log4.txt'
    $env:VMLAB_STUB_LOG = $log4
    $env:VMLAB_STUB_CREATE_EXE = ''
    $env:VMLAB_STUB_EXIT = '0'
    $env:VMLAB_STUB_STDERR = ''
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams
    $rebootPath = $env:PATH
    $rebootTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $rebootMsg = ($script:hostLog -join ""`n"")

    # 5. Hyper-V reboot path on upgrade: old vmlab.exe exists and is NOT replaced by stub (M4)
    $pf5 = Join-Path $work 'pf5'
    $oldExe5 = Join-Path $pf5 'vmlab\vmlab.exe'
    [void][IO.Directory]::CreateDirectory((Split-Path $oldExe5))
    [IO.File]::WriteAllText($oldExe5, 'old-version-binary')
    $env:ProgramW6432 = $pf5
    $env:PATH = 'C:\Windows\System32'
    $log5 = Join-Path $work 'log5.txt'
    $env:VMLAB_STUB_LOG = $log5
    $env:VMLAB_STUB_CREATE_EXE = ''
    $env:VMLAB_STUB_EXIT = '0'
    $env:VMLAB_STUB_STDERR = ''
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    $testScript | Invoke-Expression
    $upgradeRebootPath = $env:PATH
    $upgradeRebootMsg = ($script:hostLog -join ""`n"")

    # 6. Signature gate blocks before stub runs and restores legacy TLS even on failure (H2, H3, H5)
    $pf6 = Join-Path $work 'pf6'
    $env:ProgramW6432 = $pf6
    $env:PATH = 'C:\Windows\System32'
    $log6 = Join-Path $work 'log6.txt'
    $env:VMLAB_STUB_LOG = $log6
    $env:VMLAB_STUB_CREATE_EXE = Join-Path $pf6 'vmlab\vmlab.exe'
    $env:VMLAB_STUB_STDERR = ''
    $script:mockSig = [pscustomobject]@{{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Authenticode'; IsOSBinary = $false; SignerCertificate = [pscustomobject]@{{ Subject = 'CN=Evil, O=""Corp, CN=Nikola Metulev, O=Nikola Metulev, Inc.""' }}; TimeStamperCertificate = $tsCert }}
    $script:lastTempDir = ''
    if ($isDesktop) {{ [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls }}
    $sigGateErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    $tlsRestoredOnFail = if ($isDesktop) {{ [Net.ServicePointManager]::SecurityProtocol -eq [Net.SecurityProtocolType]::Tls }} else {{ $true }}
    if ($isDesktop) {{ [Net.ServicePointManager]::SecurityProtocol = $origProto }}
    $sigRanStub = Test-Path -LiteralPath $log6
    $sigTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $sigPath = $env:PATH
    $script:mockSig = [pscustomobject]@{{ Status = 'Valid'; StatusMessage = 'OK'; SignatureType = 'Authenticode'; IsOSBinary = $false; SignerCertificate = $goodSigner; TimeStamperCertificate = $tsCert }}

    # 7. Non-zero setup exit is not masked by caller-local LASTEXITCODE (M6, H5)
    $pf7 = Join-Path $work 'pf7'
    $env:ProgramW6432 = $pf7
    $env:PATH = 'C:\Windows\System32'
    $log7 = Join-Path $work 'log7.txt'
    $env:VMLAB_STUB_LOG = $log7
    $env:VMLAB_STUB_CREATE_EXE = ''
    $env:VMLAB_STUB_EXIT = '42'
    $env:VMLAB_STUB_STDERR = ''
    $script:lastTempDir = ''
    $exitErr = & {{
        $LASTEXITCODE = 0
        try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    }}
    $exitTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $exitPath = $env:PATH

    # 8. Bare iex reinstall after uninstall without --purge + real iex caller-scope isolation checks (M3, M4)
    $pf8 = Join-Path $work 'pf8'
    $pd8 = Join-Path $pf8 'pd\vmlab'
    [void][IO.Directory]::CreateDirectory($pd8)
    $installed8 = Join-Path $pf8 'vmlab\vmlab.exe'
    $env:ProgramW6432 = $pf8
    $script:mockDataDir = $pd8
    $env:PATH = 'C:\Windows\System32'
    $log8 = Join-Path $work 'log8.txt'
    $env:VMLAB_STUB_LOG = $log8
    $env:VMLAB_STUB_CREATE_EXE = $installed8
    $env:VMLAB_STUB_EXIT = '0'
    $env:VMLAB_STUB_STDERR = ''
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    $iexScope = & {{
        $ErrorActionPreference = 'Continue'
        $ProgressPreference = 'Continue'
        $testScript | Invoke-Expression
        $strictLeaked = $false
        try {{ $null = $__vmlabStrictModeLeakProbe }} catch {{ $strictLeaked = $true }}
        @{{
            eaPreserved = ($ErrorActionPreference -eq 'Continue')
            progPreserved = ($ProgressPreference -eq 'Continue')
            helperLeaked = [bool](Get-Command Get-VmlabArch -ErrorAction SilentlyContinue)
            strictLeaked = $strictLeaked
        }}
    }}
    $upgradeLog = [IO.File]::ReadAllText($log8)
    $upgradeStageDir = $script:lastTempDir
    $upgradePath = $env:PATH
    $upgradeTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $upgradeMsg = ($script:hostLog -join ""`n"")

    # 9. Published v0.5.0 Hyper-V DISM 3010 (exit 1 when vmms absent) prints restart message instead of throwing (H3)
    $pf9 = Join-Path $work 'pf9'
    $env:ProgramW6432 = $pf9
    $script:mockDataDir = Join-Path $pf9 'pd\vmlab'
    $env:PATH = 'C:\Windows\System32'
    $log9 = Join-Path $work 'log9.txt'
    $env:VMLAB_STUB_LOG = $log9
    $env:VMLAB_STUB_CREATE_EXE = ''
    $env:VMLAB_STUB_EXIT = '1'
    $env:VMLAB_STUB_STDERR = 'vmlab: dism.exe /online /enable-feature /featurename:Microsoft-Hyper-V-All /all /norestart failed (3010)'
    $script:mockHasVmms = $false
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams
    $dism3010Path = $env:PATH
    $dism3010TempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $dism3010Msg = ($script:hostLog -join ""`n"")

    # 10. Non-3010 exit 1 when vmms is absent still throws, cleans temp, and leaves PATH unchanged (M4)
    $pf10b = Join-Path $work 'pf10b'
    $env:ProgramW6432 = $pf10b
    $script:mockDataDir = Join-Path $pf10b 'pd\vmlab'
    $env:PATH = 'C:\Windows\System32'
    $log10b = Join-Path $work 'log10b.txt'
    $env:VMLAB_STUB_LOG = $log10b
    $env:VMLAB_STUB_CREATE_EXE = ''
    $env:VMLAB_STUB_EXIT = '1'
    $env:VMLAB_STUB_STDERR = 'vmlab: Windows Home does not include Hyper-V.'
    $script:mockHasVmms = $false
    $script:lastTempDir = ''
    $non3010Err = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    $non3010Path = $env:PATH
    $non3010TempGone = -not (Test-Path -LiteralPath $script:lastTempDir)

    # 11. Same-version rerun when Hyper-V is off (vmms absent, existing vmlab.exe has identical hash, exit 0) prints restart message (H3)
    $pf10 = Join-Path $work 'pf10'
    $sameExe10 = Join-Path $pf10 'vmlab\vmlab.exe'
    [void][IO.Directory]::CreateDirectory((Split-Path $sameExe10))
    [IO.File]::Copy($stubExe, $sameExe10, $true)
    $env:ProgramW6432 = $pf10
    $script:mockDataDir = Join-Path $pf10 'pd\vmlab'
    $env:PATH = 'C:\Windows\System32'
    $log10 = Join-Path $work 'log10.txt'
    $env:VMLAB_STUB_LOG = $log10
    $env:VMLAB_STUB_CREATE_EXE = ''
    $env:VMLAB_STUB_EXIT = '0'
    $env:VMLAB_STUB_STDERR = ''
    $script:mockHasVmms = $false
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    $testScript | Invoke-Expression
    $sameVerRebootPath = $env:PATH
    $sameVerRebootMsg = ($script:hostLog -join ""`n"")
    $script:mockHasVmms = $true

    # 12. Downgrade guard fast-fails before any network call on explicit -Version AND after Resolve-VmlabLatestTag on bare iex (H1, M4, L1)
    $pf12 = Join-Path $work 'pf12'
    $pd12 = Join-Path $pf12 'pd\vmlab'
    [void][IO.Directory]::CreateDirectory($pd12)
    [IO.File]::WriteAllText((Join-Path $pd12 'config.json'), '{{""allowedSids"":[""S-1-5-21-1""],""defaultImage"":""default"",""images"":{{""default"":{{""file"":""master.vhdx"",""password"":""secret"",""adminUser"":""vmlab-admin""}}}}}}')
    $env:ProgramW6432 = $pf12
    $script:mockDataDir = $pd12
    $env:PATH = 'C:\Windows\System32'
    $log12 = Join-Path $work 'log12.txt'
    $env:VMLAB_STUB_LOG = $log12
    $script:netCalls = 0
    $downgradeV04Err = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.4.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    $downgradeV05Err = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    $downgradeNetCalls = $script:netCalls
    $script:netCalls = 0
    $downgradeBareErr = try {{ $testScript | Invoke-Expression; 'OK' }} catch {{ $_.Exception.Message }}
    $downgradeBareNetCalls = $script:netCalls
    $downgradeRanStub = Test-Path -LiteralPath $log12

    # 13. Elevated bootstrap contract (in-memory $__vmlabBootstrap): ambient env vars are ignored on direct admin runs (H1);
    # in-memory bootstrap forwards --user-sid and signals installed / reboot / stale not-installed outcomes (H1, H5)
    $pf13 = Join-Path $work 'pf13'
    $env:ProgramW6432 = $pf13
    $script:mockDataDir = Join-Path $pf13 'pd\vmlab'
    $env:PATH = 'C:\Windows\System32'
    $log13env = Join-Path $work 'log13env.txt'
    $env:VMLAB_STUB_LOG = $log13env
    $env:VMLAB_STUB_CREATE_EXE = Join-Path $pf13 'vmlab\vmlab.exe'
    $env:VMLAB_STUB_EXIT = '0'
    $env:VMLAB_STUB_STDERR = ''
    $script:mockHasVmms = $true
    [Environment]::SetEnvironmentVariable('VMLAB_INSTALL_ELEVATED', '1', 'Process')
    [Environment]::SetEnvironmentVariable('VMLAB_INSTALL_USER_SID', 'S-1-1-0', 'Process')
    try {{
        & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams
    }} finally {{
        [Environment]::SetEnvironmentVariable('VMLAB_INSTALL_ELEVATED', $null, 'Process')
        [Environment]::SetEnvironmentVariable('VMLAB_INSTALL_USER_SID', $null, 'Process')
    }}
    $directAdminEnvIgnoredLog = [IO.File]::ReadAllText($log13env)

    $log13a = Join-Path $work 'log13a.txt'
    $env:VMLAB_STUB_LOG = $log13a
    $env:VMLAB_STUB_CREATE_EXE = Join-Path $pf13 'vmlab\vmlab.exe'
    $env:PATH = 'C:\Windows\System32'
    $script:hostLog.Clear()
    $__vmlabBootstrap = @{{ Elevated = $true; UserSid = 'S-1-12-1-111-222-333-444'; Outcome = '' }}
    try {{
        & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams
        $bootSidLog = [IO.File]::ReadAllText($log13a)
        $bootOutcomeInstalled = [string]$__vmlabBootstrap['Outcome']
        $bootInstalledHostLog = ($script:hostLog -join ""`n"")
        $bootInstalledPath = $env:PATH

        # Stale binary upgrade under elevated bootstrap (Hyper-V is ON, old vmlab.exe stays stale): outcome must be 'not-installed' (H5)
        $pf13b = Join-Path $work 'pf13b'
        $staleExe13b = Join-Path $pf13b 'vmlab\vmlab.exe'
        [void][IO.Directory]::CreateDirectory((Split-Path $staleExe13b))
        [IO.File]::WriteAllText($staleExe13b, 'stale-old-binary')
        $env:ProgramW6432 = $pf13b
        $script:mockDataDir = Join-Path $pf13b 'pd\vmlab'
        $env:VMLAB_STUB_LOG = Join-Path $work 'log13b.txt'
        $env:VMLAB_STUB_CREATE_EXE = ''
        $env:VMLAB_STUB_EXIT = '0'
        $env:VMLAB_STUB_STDERR = ''
        $script:mockHasVmms = $true
        $__vmlabBootstrap = @{{ Elevated = $true; UserSid = ''; Outcome = '' }}
        $testScript | Invoke-Expression
        $bootOutcomeStale = [string]$__vmlabBootstrap['Outcome']

        # Hyper-V restart under elevated bootstrap (vmms absent): outcome must be 'reboot' (H5), no duplicate next-step message (L2)
        $pf13c = Join-Path $work 'pf13c'
        $env:ProgramW6432 = $pf13c
        $script:mockDataDir = Join-Path $pf13c 'pd\vmlab'
        $env:PATH = 'C:\Windows\System32'
        $env:VMLAB_STUB_LOG = Join-Path $work 'log13c.txt'
        $env:VMLAB_STUB_CREATE_EXE = ''
        $env:VMLAB_STUB_EXIT = '0'
        $script:mockHasVmms = $false
        $script:hostLog.Clear()
        $__vmlabBootstrap = @{{ Elevated = $true; UserSid = ''; Outcome = '' }}
        & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams
        $bootOutcomeReboot = [string]$__vmlabBootstrap['Outcome']
        $bootRebootHostLog = ($script:hostLog -join ""`n"")
        $bootRebootPath = $env:PATH

        # M1: Broken pipe before vmlab setup starts aborts cleanly without launching stub and cleans staging dir.
        $pf13d = Join-Path $work 'pf13d'
        $env:ProgramW6432 = $pf13d
        $script:mockDataDir = Join-Path $pf13d 'pd\vmlab'
        $log13d = Join-Path $work 'log13d.txt'
        $env:VMLAB_STUB_LOG = $log13d
        $env:VMLAB_STUB_CREATE_EXE = ''
        $env:VMLAB_STUB_EXIT = '0'
        $script:mockHasVmms = $true
        $script:lastTempDir = ''
        $__vmlabBootstrap = @{{ Elevated = $true; UserSid = ''; Outcome = ''; PipeBroken = $true }}
        $bootPipeBrokenErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
        $bootPipeBrokenRanStub = Test-Path -LiteralPath $log13d
        $bootPipeBrokenTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    }} finally {{
        Remove-Variable -Name '__vmlabBootstrap' -ErrorAction SilentlyContinue
        $script:mockHasVmms = $true
    }}

    # 14. SHA-256 mismatch blocks execution before stub runs and cleans temp (H5)
    $pf11 = Join-Path $work 'pf11'
    $env:ProgramW6432 = $pf11
    $script:mockDataDir = Join-Path $pf11 'pd\vmlab'
    $env:PATH = 'C:\Windows\System32'
    $log11 = Join-Path $work 'log11.txt'
    $env:VMLAB_STUB_LOG = $log11
    $env:VMLAB_STUB_CREATE_EXE = ''
    $env:VMLAB_STUB_STDERR = ''
    $script:mockSums = ('0' * 64) + ""  vmlab-x64.exe`n"" + ('0' * 64) + ""  vmlab-arm64.exe`n""
    $script:lastTempDir = ''
    $hashGateErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.5.0' @imgParams; 'OK' }} catch {{ $_.Exception.Message }}
    $hashRanStub = Test-Path -LiteralPath $log11
    $hashTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)

    @{{
        expectedImgArgs = $expectedImgArgs
        expectedRerunFlag = $expectedRerunFlag
        freshV06ExplicitErr = $freshV06ExplicitErr
        freshV06ExplicitNetCalls = $freshV06ExplicitNetCalls
        freshV07EvalErr = $freshV07EvalErr
        freshV07ForceErr = $freshV07ForceErr
        freshV07RejectNetCalls = $freshV07RejectNetCalls
        freshIexErr = $freshIexErr
        freshNetCalls = $freshNetCalls
        v07FreshLog = $v07FreshLog
        v07FreshPath = $v07FreshPath
        v07FreshMsg = $v07FreshMsg
        v07LatestEvalErr = $v07LatestEvalErr
        v07LatestEvalNetCalls = $v07LatestEvalNetCalls
        nonAdminNetCalls = $nonAdminNetCalls
        nonAdminElevCalls = $nonAdminElevCalls
        nonAdminTempDir = $nonAdminTempDir
        nonAdminPath = $nonAdminPath
        nonAdminMsg = $nonAdminMsg
        happyLog = $happyLog
        happyStageDir = $happyStageDir
        happyPath = $happyPath
        happyTempGone = $happyTempGone
        happyMsg = $happyMsg
        happyPreLockWrite = $happyPreLockWrite
        happyPreLockRename = $happyPreLockRename
        pwdRestored = $pwdRestored
        tlsSwitchedAndRestored = $tlsSwitchedAndRestored
        iexEaPreserved = $iexScope.eaPreserved
        iexProgPreserved = $iexScope.progPreserved
        iexHelperLeaked = $iexScope.helperLeaked
        iexStrictLeaked = $iexScope.strictLeaked
        rebootPath = $rebootPath
        rebootTempGone = $rebootTempGone
        rebootMsg = $rebootMsg
        upgradeRebootPath = $upgradeRebootPath
        upgradeRebootMsg = $upgradeRebootMsg
        sigGateErr = $sigGateErr
        tlsRestoredOnFail = $tlsRestoredOnFail
        sigRanStub = $sigRanStub
        sigTempGone = $sigTempGone
        sigPath = $sigPath
        exitErr = $exitErr
        exitTempGone = $exitTempGone
        exitPath = $exitPath
        upgradeLog = $upgradeLog
        upgradeStageDir = $upgradeStageDir
        upgradePath = $upgradePath
        upgradeTempGone = $upgradeTempGone
        upgradeMsg = $upgradeMsg
        dism3010Path = $dism3010Path
        dism3010TempGone = $dism3010TempGone
        dism3010Msg = $dism3010Msg
        non3010Err = $non3010Err
        non3010Path = $non3010Path
        non3010TempGone = $non3010TempGone
        sameVerRebootPath = $sameVerRebootPath
        sameVerRebootMsg = $sameVerRebootMsg
        downgradeV04Err = $downgradeV04Err
        downgradeV05Err = $downgradeV05Err
        downgradeNetCalls = $downgradeNetCalls
        downgradeBareErr = $downgradeBareErr
        downgradeBareNetCalls = $downgradeBareNetCalls
        downgradeRanStub = $downgradeRanStub
        directAdminEnvIgnoredLog = $directAdminEnvIgnoredLog
        bootSidLog = $bootSidLog
        bootOutcomeInstalled = $bootOutcomeInstalled
        bootInstalledHostLog = $bootInstalledHostLog
        bootInstalledPath = $bootInstalledPath
        bootOutcomeStale = $bootOutcomeStale
        bootOutcomeReboot = $bootOutcomeReboot
        bootRebootHostLog = $bootRebootHostLog
        bootRebootPath = $bootRebootPath
        bootPipeBrokenErr = $bootPipeBrokenErr
        bootPipeBrokenRanStub = $bootPipeBrokenRanStub
        bootPipeBrokenTempGone = $bootPipeBrokenTempGone
        hashGateErr = $hashGateErr
        hashRanStub = $hashRanStub
        hashTempGone = $hashTempGone
    }} | ConvertTo-Json -Compress
}} finally {{
    $env:ProgramW6432 = $origPf
    $env:PATH = $origPath
    [Net.ServicePointManager]::SecurityProtocol = $origProto
    Remove-Item Env:VMLAB_STUB_LOG, Env:VMLAB_STUB_CREATE_EXE, Env:VMLAB_STUB_EXIT, Env:VMLAB_STUB_STDERR -ErrorAction SilentlyContinue
}}
";
            var runnerPath = Path.Combine(workRoot, "runner.ps1");
            File.WriteAllText(runnerPath, ps);

            foreach (var shell in AvailableShells())
            {
                foreach (var sub in new[] { "pf1", "pf1v07", "pf2", "pf3", "pf4", "pf5", "pf6", "pf7", "pf8", "pf9", "pf10", "pf10b", "pf11", "pf12", "pf13", "pf13b", "pf13c", "pf13d" })
                {
                    var p = Path.Combine(workRoot, sub);
                    if (Directory.Exists(p)) Directory.Delete(p, true);
                }
                foreach (var logFile in Directory.GetFiles(workRoot, "log*.txt")) File.Delete(logFile);

                var res = JsonNode.Parse(RunPsFile(shell, runnerPath))!.AsObject();
                var expectedImgArgs = res["expectedImgArgs"]!.GetValue<string>();
                var expectedRerunFlag = res["expectedRerunFlag"]!.GetValue<string>();
                var happyStageDir = res["happyStageDir"]!.GetValue<string>();
                var upgradeStageDir = res["upgradeStageDir"]!.GetValue<string>();

                // 1. Fresh PC <= v0.6.0 vs >= v0.7.0 behavior
                Assert.Contains("First-time install", res["freshV06ExplicitErr"]!.GetValue<string>());
                Assert.Equal(0, res["freshV06ExplicitNetCalls"]!.GetValue<int>());
                Assert.Contains("vmlab image add", res["freshV07EvalErr"]!.GetValue<string>());
                Assert.Contains("vmlab image add", res["freshV07ForceErr"]!.GetValue<string>());
                Assert.Equal(0, res["freshV07RejectNetCalls"]!.GetValue<int>());
                Assert.Contains("First-time install", res["freshIexErr"]!.GetValue<string>());
                Assert.Equal(1, res["freshNetCalls"]!.GetValue<int>());
                Assert.EndsWith("|setup", res["v07FreshLog"]!.GetValue<string>());
                Assert.Equal($@"C:\Windows\System32;{Path.Combine(workRoot, "pf1v07", "vmlab")}", res["v07FreshPath"]!.GetValue<string>());
                Assert.Contains("vmlab image add", res["v07FreshMsg"]!.GetValue<string>());
                Assert.Contains("vmlab image add", res["v07LatestEvalErr"]!.GetValue<string>());
                Assert.Equal(1, res["v07LatestEvalNetCalls"]!.GetValue<int>());

                // 2. Non-admin auto-elevation
                Assert.Equal(0, res["nonAdminNetCalls"]!.GetValue<int>());
                Assert.Equal(1, res["nonAdminElevCalls"]!.GetValue<int>());
                Assert.Equal("", res["nonAdminTempDir"]!.GetValue<string>());
                Assert.Equal($@"C:\Windows\System32;{Path.Combine(workRoot, "pf2", "vmlab")}", res["nonAdminPath"]!.GetValue<string>());
                Assert.Contains("Asking for administrator permission...", res["nonAdminMsg"]!.GetValue<string>());
                Assert.Contains("PATH refreshed - vmlab is ready in this terminal", res["nonAdminMsg"]!.GetValue<string>());

                // 3. Happy path + CWD isolation + locks + TLS
                Assert.Equal($@"RENAME_BLOCKED|{happyStageDir}|setup {expectedImgArgs} --name win11 --user CORP\alice --standby off --force", res["happyLog"]!.GetValue<string>());
                Assert.True(res["pwdRestored"]!.GetValue<bool>());
                Assert.True(res["happyPreLockWrite"]!.GetValue<bool>());
                Assert.True(res["happyPreLockRename"]!.GetValue<bool>());
                Assert.Equal($@"C:\Windows\System32;{Path.Combine(workRoot, "pf3", "vmlab")}", res["happyPath"]!.GetValue<string>());
                Assert.True(res["happyTempGone"]!.GetValue<bool>());
                Assert.Contains("PATH refreshed - vmlab is ready in this terminal (no need to open a new one). Next: vmlab new --image win11", res["happyMsg"]!.GetValue<string>());
                Assert.True(res["tlsSwitchedAndRestored"]!.GetValue<bool>());

                // 4. Hyper-V reboot path (fresh)
                Assert.Equal(@"C:\Windows\System32", res["rebootPath"]!.GetValue<string>());
                Assert.True(res["rebootTempGone"]!.GetValue<bool>());
                Assert.Contains("After restarting", res["rebootMsg"]!.GetValue<string>());
                Assert.Contains(expectedRerunFlag, res["rebootMsg"]!.GetValue<string>());
                Assert.DoesNotContain("vmlab is ready", res["rebootMsg"]!.GetValue<string>());

                // 5. Hyper-V reboot path (upgrade where old vmlab.exe wasn't replaced)
                Assert.Equal(@"C:\Windows\System32", res["upgradeRebootPath"]!.GetValue<string>());
                Assert.Contains("After restarting", res["upgradeRebootMsg"]!.GetValue<string>());
                Assert.DoesNotContain("vmlab is ready", res["upgradeRebootMsg"]!.GetValue<string>());

                // 6. Signature gate + TLS restore on failure
                Assert.Contains("unexpected signer", res["sigGateErr"]!.GetValue<string>());
                Assert.True(res["tlsRestoredOnFail"]!.GetValue<bool>());
                Assert.False(res["sigRanStub"]!.GetValue<bool>());
                Assert.True(res["sigTempGone"]!.GetValue<bool>());
                Assert.Equal(@"C:\Windows\System32", res["sigPath"]!.GetValue<string>());

                // 7. Non-zero setup exit
                Assert.Contains("exit code 42", res["exitErr"]!.GetValue<string>());
                Assert.True(res["exitTempGone"]!.GetValue<bool>());
                Assert.Equal(@"C:\Windows\System32", res["exitPath"]!.GetValue<string>());

                // 8. Bare iex upgrade + real Invoke-Expression caller-scope isolation (M4)
                Assert.Equal($@"RENAME_BLOCKED|{upgradeStageDir}|setup", res["upgradeLog"]!.GetValue<string>());
                Assert.Equal($@"C:\Windows\System32;{Path.Combine(workRoot, "pf8", "vmlab")}", res["upgradePath"]!.GetValue<string>());
                Assert.True(res["upgradeTempGone"]!.GetValue<bool>());
                Assert.Contains("PATH refreshed - vmlab is ready in this terminal (no need to open a new one). Next: vmlab new", res["upgradeMsg"]!.GetValue<string>());
                Assert.True(res["iexEaPreserved"]!.GetValue<bool>());
                Assert.True(res["iexProgPreserved"]!.GetValue<bool>());
                Assert.False(res["iexHelperLeaked"]!.GetValue<bool>());
                Assert.False(res["iexStrictLeaked"]!.GetValue<bool>());

                // 9. Published v0.5.0 Hyper-V DISM 3010 handling (H3)
                Assert.Equal(@"C:\Windows\System32", res["dism3010Path"]!.GetValue<string>());
                Assert.True(res["dism3010TempGone"]!.GetValue<bool>());
                Assert.Contains("After restarting", res["dism3010Msg"]!.GetValue<string>());
                Assert.Contains(expectedRerunFlag, res["dism3010Msg"]!.GetValue<string>());
                Assert.DoesNotContain("vmlab is ready", res["dism3010Msg"]!.GetValue<string>());

                // 10. Non-3010 exit 1 when vmms absent still throws (M4)
                Assert.Contains("exit code 1", res["non3010Err"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["non3010Path"]!.GetValue<string>());
                Assert.True(res["non3010TempGone"]!.GetValue<bool>());

                // 11. Same-version rerun when Hyper-V is off (H3)
                Assert.Equal(@"C:\Windows\System32", res["sameVerRebootPath"]!.GetValue<string>());
                Assert.Contains("After restarting", res["sameVerRebootMsg"]!.GetValue<string>());
                Assert.DoesNotContain("vmlab is ready", res["sameVerRebootMsg"]!.GetValue<string>());

                // 12. Downgrade guard fast-fails before any network call on explicit -Version and after Resolve-VmlabLatestTag on bare iex (H1, M4, L1)
                Assert.Contains("Refusing to install v0.4.0 over a v0.5+ config", res["downgradeV04Err"]!.GetValue<string>());
                Assert.Contains("post-v0.5.0 config", res["downgradeV05Err"]!.GetValue<string>());
                Assert.Equal(0, res["downgradeNetCalls"]!.GetValue<int>());
                Assert.Contains("post-v0.5.0 config", res["downgradeBareErr"]!.GetValue<string>());
                Assert.Equal(1, res["downgradeBareNetCalls"]!.GetValue<int>());
                Assert.False(res["downgradeRanStub"]!.GetValue<bool>());

                // 13. Elevated bootstrap contract: ambient env vars ignored on direct admin runs; in-memory bootstrap forwards SID & outcomes and suppresses duplicate caller output/PATH edits (L2)
                Assert.DoesNotContain("--user-sid", res["directAdminEnvIgnoredLog"]!.GetValue<string>());
                Assert.Contains($"setup {expectedImgArgs} --user-sid S-1-12-1-111-222-333-444", res["bootSidLog"]!.GetValue<string>());
                Assert.Equal("installed", res["bootOutcomeInstalled"]!.GetValue<string>());
                Assert.DoesNotContain("PATH refreshed", res["bootInstalledHostLog"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["bootInstalledPath"]!.GetValue<string>());
                Assert.Equal("not-installed", res["bootOutcomeStale"]!.GetValue<string>());
                Assert.Equal("reboot", res["bootOutcomeReboot"]!.GetValue<string>());
                Assert.DoesNotContain("After restarting", res["bootRebootHostLog"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["bootRebootPath"]!.GetValue<string>());
                Assert.Contains("pipe closed before setup started", res["bootPipeBrokenErr"]!.GetValue<string>());
                Assert.False(res["bootPipeBrokenRanStub"]!.GetValue<bool>());
                Assert.True(res["bootPipeBrokenTempGone"]!.GetValue<bool>());

                // 14. SHA-256 mismatch gate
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

    [Fact]
    public async Task AutoElevationEncodesPinnedScriptSafelyAndHandlesCancelErrorsAndPathRefresh()
    {
        // Hermetic loopback HTTP/1.1 server exercising the real [Net.HttpWebRequest] bootstrap
        // in New-VmlabElevatedScript (redirects, size cap, empty body, SHA-256 mismatch, real
        // -EncodedCommand invocation, PSModulePath pinning, TLS 1.2 upgrade, and outcome exit codes)
        // across both Windows PowerShell 5.1 and PowerShell 7 without hitting GitHub.
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        var prefix = $"http://127.0.0.1:{port}/";
        var workRoot = Path.Combine(Path.GetTempPath(), $"vmlab-elev-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);
        using var cts = new CancellationTokenSource();

        // Payloads served by the loopback server (with known SHA-256 computed in C#).
        static string Sha256Norm(string text)
        {
            var norm = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace("\r", "\n");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm))).ToLowerInvariant();
        }

        var rtFile = Path.Combine(workRoot, "roundtrip.json");
        var rtFileAscii = Path.Combine(workRoot, "roundtrip-ascii.json");
        var rtEsc = rtFile.Replace("'", "''");
        var rtEscAscii = rtFileAscii.Replace("'", "''");

        string okScriptBody =
            "param([string]$Version='', [switch]$Eval, [string]$Image='', [string]$Name='', [string]$User='', [string]$Standby='', [switch]$Force, [switch]$AllowUnsigned)\n" +
            "$b = (Get-Variable -Name '__vmlabBootstrap' -ErrorAction SilentlyContinue).Value\n" +
            "Write-Host 'PIPE_PROGRESS_LINE'\n" +
            "Write-Warning 'PIPE_WARNING_LINE'\n" +
            "$dbgMode = if ($null -ne $Host -and $null -ne $Host.Runspace -and $null -ne $Host.Runspace.Debugger) { [string]$Host.Runspace.Debugger.DebugMode } else { '' }\n" +
            "$dbgEnabled = if ($null -ne $Host) { [bool]$Host.DebuggerEnabled } else { $false }\n" +
            "$json = @{ Version = $Version; Eval = [bool]$Eval; Image = $Image; Name = $Name; User = $User; UserSid = [string]$b['UserSid']; Standby = $Standby; Force = [bool]$Force; AllowUnsigned = [bool]$AllowUnsigned; PsModulePath = $env:PSModulePath; TlsProto = [int][Net.ServicePointManager]::SecurityProtocol; DebuggerEnabled = $dbgEnabled; DebugMode = $dbgMode } | ConvertTo-Json -Compress\n" +
            $"[IO.File]::WriteAllText('{rtEsc}', $json, (New-Object Text.UTF8Encoding $false))\n" +
            "$b['Outcome'] = 'installed'\n";
        string okScriptHash = Sha256Norm(okScriptBody);

        string asciiScriptBody =
            "param([string]$Image='', [string]$User='')\n" +
            "$b = (Get-Variable -Name '__vmlabBootstrap' -ErrorAction SilentlyContinue).Value\n" +
            "$json = @{ Image = $Image; User = $User; UserSid = [string]$b['UserSid'] } | ConvertTo-Json -Compress\n" +
            $"[IO.File]::WriteAllText('{rtEscAscii}', $json, (New-Object Text.UTF8Encoding $false))\n" +
            "$b['Outcome'] = 'installed'\n";
        string asciiScriptHash = Sha256Norm(asciiScriptBody);

        string rebootScriptBody =
            "param([switch]$Eval)\n" +
            "$b = (Get-Variable -Name '__vmlabBootstrap' -ErrorAction SilentlyContinue).Value\n" +
            "$b['Outcome'] = 'reboot'\n";
        string rebootScriptHash = Sha256Norm(rebootScriptBody);

        string staleScriptBody =
            "param([switch]$Eval)\n" +
            "$b = (Get-Variable -Name '__vmlabBootstrap' -ErrorAction SilentlyContinue).Value\n" +
            "$b['Outcome'] = 'not-installed'\n";
        string staleScriptHash = Sha256Norm(staleScriptBody);

        var pipeBreakFile = Path.Combine(workRoot, "pipe-break.json");
        var pipeBreakEsc = pipeBreakFile.Replace("'", "''");
        var pipeClosedSignal = Path.Combine(workRoot, "pipe-closed.signal");
        var pipeClosedSignalEsc = pipeClosedSignal.Replace("'", "''");
        string pipeBreakScriptBody =
            "param([switch]$Eval)\n" +
            "$b = (Get-Variable -Name '__vmlabBootstrap' -ErrorAction SilentlyContinue).Value\n" +
            "Write-Host 'FIRST_LINE_BEFORE_CLOSE'\n" +
            "$sw = [Diagnostics.Stopwatch]::StartNew()\n" +
            $"while (-not (Test-Path -LiteralPath '{pipeClosedSignalEsc}') -and $sw.Elapsed.TotalSeconds -lt 5) {{ Start-Sleep -Milliseconds 25 }}\n" +
            "Write-Host 'LINE_AFTER_CLOSE_1'\n" +
            "Write-Host 'LINE_AFTER_CLOSE_2'\n" +
            "$json = @{ PipeBroken = [bool]$b['PipeBroken'] } | ConvertTo-Json -Compress\n" +
            $"[IO.File]::WriteAllText('{pipeBreakEsc}', $json, (New-Object Text.UTF8Encoding $false))\n" +
            "if ([bool]$b['PipeBroken']) { throw 'Installer output pipe closed before setup started.' }\n" +
            "$b['Outcome'] = 'installed'\n";
        string pipeBreakScriptHash = Sha256Norm(pipeBreakScriptBody);

        string differentMainBody = "param([switch]$Eval)\nWrite-Host 'mutated-main'\n";

        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await tcp.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            using var stream = client.GetStream();
                            var reqBuf = new byte[4096];
                            int total = 0;
                            while (total < reqBuf.Length)
                            {
                                int n = await stream.ReadAsync(reqBuf.AsMemory(total, reqBuf.Length - total), cts.Token);
                                if (n <= 0) break;
                                total += n;
                                if (Encoding.ASCII.GetString(reqBuf, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                            }
                            var firstLine = Encoding.ASCII.GetString(reqBuf, 0, total).Split("\r\n")[0];
                            var parts = firstLine.Split(' ');
                            var reqPath = parts.Length > 1 ? parts[1] : "/";

                            int status = 200;
                            string reason = "OK";
                            string? location = null;
                            byte[] body = [];
                            switch (reqPath)
                            {
                                case "/ok":
                                    body = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(okScriptBody.Replace("\n", "\r\n"))).ToArray();
                                    break;
                                case "/ok-ascii":
                                    body = Encoding.UTF8.GetBytes(asciiScriptBody);
                                    break;
                                case "/reboot":
                                    body = Encoding.UTF8.GetBytes(rebootScriptBody);
                                    break;
                                case "/stale":
                                    body = Encoding.UTF8.GetBytes(staleScriptBody);
                                    break;
                                case "/pipe-break":
                                    body = Encoding.UTF8.GetBytes(pipeBreakScriptBody);
                                    break;
                                case "/mismatch":
                                    body = Encoding.UTF8.GetBytes(differentMainBody);
                                    break;
                                case "/empty":
                                    body = "   \r\n  "u8.ToArray();
                                    break;
                                case "/redirect":
                                    status = 302; reason = "Found";
                                    location = prefix + "ok";
                                    break;
                                case "/oversized":
                                    body = Encoding.ASCII.GetBytes(new string('#', 524288 + 128));
                                    break;
                                case "/error500":
                                    status = 500; reason = "Internal Server Error";
                                    break;
                                case "/drop":
                                    return;
                                default:
                                    status = 404; reason = "Not Found";
                                    break;
                            }

                            var hdr = new StringBuilder();
                            hdr.Append($"HTTP/1.1 {status} {reason}\r\n");
                            if (location is not null) hdr.Append($"Location: {location}\r\n");
                            hdr.Append($"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                            var hdrBytes = Encoding.ASCII.GetBytes(hdr.ToString());
                            await stream.WriteAsync(hdrBytes, cts.Token);
                            if (body.Length > 0) await stream.WriteAsync(body, cts.Token);
                            await stream.FlushAsync(cts.Token);
                        }
                        catch { }
                    }
                }, cts.Token);
            }
        }, cts.Token);

        try
        {
            var scriptEsc = ScriptPath.Replace("'", "''");
            var workEsc = workRoot.Replace("'", "''");

            // Create two tricky image files: one with ASCII special chars (single-quoted literal branch)
            // and one also containing a Unicode smart quote U+2019 (lossless Base64 branch).
            var trickyDir = Path.Combine(workRoot, "O'Brien $(throw 'INJECTED') `iso` $env");
            Directory.CreateDirectory(trickyDir);
            var trickyAsciiIso = Path.Combine(trickyDir, "win11.iso");
            var trickyIso = Path.Combine(trickyDir, "win\u201911.iso");
            File.WriteAllText(trickyAsciiIso, "iso");
            File.WriteAllText(trickyIso, "iso");

            var relDir = Path.Combine(workRoot, "rel-cwd");
            Directory.CreateDirectory(relDir);
            var relIso = Path.Combine(relDir, "local.iso");
            File.WriteAllText(relIso, "iso");

            // Fake System32 layout for testing Get-VmlabPowerShellPath (H2: never returns Sysnative).
            var fakeWin = Path.Combine(workRoot, "fake-win");
            var fakeSys = Path.Combine(fakeWin, "System32");
            Directory.CreateDirectory(fakeSys);

            // Fake poisoned module dir to verify bootstrap pins $env:PSModulePath (H1).
            var poisonedMods = Path.Combine(workRoot, "poisoned-mods");
            Directory.CreateDirectory(poisonedMods);

            var ps = $@"
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$work = '{workEsc}'
$prefix = '{prefix}'
$trickyAsciiIso = '{trickyAsciiIso.Replace("'", "''")}'
$trickyIso = Join-Path '{trickyDir.Replace("'", "''")}' ('win' + [char]0x2019 + '11.iso')
$relDir = '{relDir.Replace("'", "''")}'
$fakeSys = '{fakeSys.Replace("'", "''")}'
$poisonedMods = '{poisonedMods.Replace("'", "''")}'
$okScriptHash = '{okScriptHash}'
$asciiScriptHash = '{asciiScriptHash}'
$rebootScriptHash = '{rebootScriptHash}'
$staleScriptHash = '{staleScriptHash}'
$pipeBreakScriptHash = '{pipeBreakScriptHash}'
$rtFile = '{rtEsc}'
$rtFileAscii = '{rtEscAscii}'

$raw = [IO.File]::ReadAllText('{scriptEsc}')
$ast = [Management.Automation.Language.Parser]::ParseInput($raw, [ref]$null, [ref]$null)

# 1. Unit-test Format-VmlabPowerShellString, Test-VmlabUserSid, Get-VmlabPowerShellPath, Test-VmlabIsImageLessRelease,
# Test-VmlabIsInteractive, Get-VmlabTextSha256, Get-VmlabRerunCommand, Assert-VmlabInstallPreconditions, Assert-VmlabVersionCompatible,
# and New-VmlabElevatedScript negative/empty cases.
foreach ($fn in 'Format-VmlabPowerShellString', 'Test-VmlabUserSid', 'Get-VmlabPowerShellPath', 'Test-VmlabIsImageLessRelease', 'Test-VmlabIsInteractive', 'Get-VmlabTextSha256', 'Get-VmlabRerunCommand', 'Assert-VmlabInstallPreconditions', 'Assert-VmlabVersionCompatible', 'New-VmlabElevatedScript') {{
    . ([scriptblock]::Create($ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }}, $true).Extent.Text))
}}

$imgLessChecks = @{{
    empty = Test-VmlabIsImageLessRelease -Tag ''
    v060 = Test-VmlabIsImageLessRelease -Tag 'v0.6.0'
    v061 = Test-VmlabIsImageLessRelease -Tag 'v0.6.1'
    v070rc1 = Test-VmlabIsImageLessRelease -Tag 'v0.7.0-rc1'
    v070 = Test-VmlabIsImageLessRelease -Tag 'v0.7.0'
    v100 = Test-VmlabIsImageLessRelease -Tag 'v1.0.0'
}}
# H2: Migration and legacy error hints preserve explicit -Version, -User, -Standby, -AllowUnsigned, and Arm64 guidance.
$v07Rc1HintErr = try {{ Assert-VmlabVersionCompatible -Tag 'v0.7.0-rc1' -DataDir $work -Eval -RequestedVersion 'v0.7.0-rc1' -User 'CORP\alice' -Standby 'off' -AllowUnsigned -Arch 'x64'; 'OK' }} catch {{ $_.Exception.Message }}
$v07ArmHintErr = try {{ Assert-VmlabVersionCompatible -Tag 'v0.7.0' -DataDir $work -Image 'C:\win.iso' -Name 'custom' -Arch 'arm64'; 'OK' }} catch {{ $_.Exception.Message }}
$v06HintErr = try {{ Assert-VmlabInstallPreconditions -Arch 'x64' -HasExistingInstall $false -RequiresImage $true -RequestedVersion 'v0.6.0' -User 'CORP\alice' -Standby 'off'; 'OK' }} catch {{ $_.Exception.Message }}
$armEvalV07Err = try {{ Assert-VmlabInstallPreconditions -Arch 'arm64' -Eval -RequiresImage $false; 'OK' }} catch {{ $_.Exception.Message }}

$startElevatedSrc = $ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Start-VmlabElevatedProcess' }}, $true).Extent.Text

$psPathSystem = Get-VmlabPowerShellPath -SystemDir $fakeSys
$psPathDefault = Get-VmlabPowerShellPath
$interactiveTrue = Test-VmlabIsInteractive -UserInteractive $true -CommandLineArgs @('powershell.exe', '-NoProfile') -HostName 'ConsoleHost' -IsInputRedirected $false
$interactiveNoDesktop = Test-VmlabIsInteractive -UserInteractive $false -CommandLineArgs @('powershell.exe') -HostName 'ConsoleHost' -IsInputRedirected $false
$interactiveNonI = Test-VmlabIsInteractive -UserInteractive $true -CommandLineArgs @('powershell.exe', '-NonI') -HostName 'ConsoleHost' -IsInputRedirected $false
$interactiveNonInteractive = Test-VmlabIsInteractive -UserInteractive $true -CommandLineArgs @('pwsh.exe', '-NonInteractive') -HostName 'ConsoleHost' -IsInputRedirected $false
$interactiveDblDashNonI = Test-VmlabIsInteractive -UserInteractive $true -CommandLineArgs @('pwsh.exe', '--noni') -HostName 'ConsoleHost' -IsInputRedirected $false
$interactiveDblDashNonInteractive = Test-VmlabIsInteractive -UserInteractive $true -CommandLineArgs @('pwsh.exe', '--noninteractive') -HostName 'ConsoleHost' -IsInputRedirected $false
$interactiveRedirected = Test-VmlabIsInteractive -UserInteractive $true -CommandLineArgs @('powershell.exe') -HostName 'ConsoleHost' -IsInputRedirected $true
$realNonInteractiveResult = Test-VmlabIsInteractive

$hashLf = Get-VmlabTextSha256 -Text ""line1`nline2""
$hashCrLf = Get-VmlabTextSha256 -Text ""line1`r`nline2""
$hashCr = Get-VmlabTextSha256 -Text ""line1`rline2""
$hashBom = Get-VmlabTextSha256 -Text (([char]0xFEFF) + ""line1`r`nline2"")

$badUrls = @(
    'http://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1',
    'https://evil.example/nmetulev/vmlab/main/install.ps1',
    'https://raw.githubusercontent.com/other/vmlab/main/install.ps1',
    'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1?x=1',
    'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1#frag',
    'https://user:pass@raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1',
    'https://raw.githubusercontent.com:443/nmetulev/vmlab/main/install.ps1',
    'https://raw.githubusercontent.com/nmetulev/vmlab/main/%2e%2e/main/install.ps1',
    'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1%5cextra'
)
$badUrlErrs = @($badUrls | ForEach-Object {{ try {{ $null = New-VmlabElevatedScript -Eval -ExpectedScriptHash $okScriptHash -ScriptUrl $_; 'OK' }} catch {{ $_.Exception.Message }} }})
$badCtrlErrs = @(
    $(try {{ $null = New-VmlabElevatedScript -Image ""a`nb"" -ExpectedScriptHash $okScriptHash; 'OK' }} catch {{ $_.Exception.Message }}),
    $(try {{ $null = New-VmlabElevatedScript -Image ""a`rb"" -ExpectedScriptHash $okScriptHash; 'OK' }} catch {{ $_.Exception.Message }}),
    $(try {{ $null = New-VmlabElevatedScript -Image (""a"" + [char]0 + ""b"") -ExpectedScriptHash $okScriptHash; 'OK' }} catch {{ $_.Exception.Message }})
)
$badHashErr = try {{ $null = New-VmlabElevatedScript -Eval -ExpectedScriptHash 'not-a-hash'; 'OK' }} catch {{ $_.Exception.Message }}
$badSidErrs = @('bad-sid', 'S-1-1-0', 'S-1-5-11', 'S-1-5-32-545', 'S-1-5-18', 'S-1-5-21-1-2-3-512', 'S-1-5-21-1-2-3-513', 'S-1-5-21-1-2-3-4294967296' | ForEach-Object {{ try {{ $null = New-VmlabElevatedScript -Eval -UserSid $_ -ExpectedScriptHash $okScriptHash; 'OK' }} catch {{ $_.Exception.Message }} }})
$badPipeErr = try {{ $null = New-VmlabElevatedScript -Eval -ExpectedScriptHash $okScriptHash -LogPipe 'not-a-valid-pipe'; 'OK' }} catch {{ $_.Exception.Message }}
$badPipeOwnerErr = try {{ $null = New-VmlabElevatedScript -Eval -ExpectedScriptHash $okScriptHash -PipeOwnerSid 'S-1-1-0'; 'OK' }} catch {{ $_.Exception.Message }}
$missingPipeOwnerErr = try {{ $null = New-VmlabElevatedScript -Eval -ExpectedScriptHash $okScriptHash -LogPipe ('vmlab-install-' + ('a' * 32)); 'OK' }} catch {{ $_.Exception.Message }}
$emptySplatScript = New-VmlabElevatedScript -ExpectedScriptHash $okScriptHash

# Helper to execute an actual -EncodedCommand payload in the current shell is run from C# below.

# 2. Build full-script harness with only host edges mocked (never downloads or touches real staging / Process::Start).
$replacements = @(
    @{{ Name = 'Get-VmlabArch'; Body = 'function Get-VmlabArch {{ return $script:mockArch }}' }},
    @{{ Name = 'Test-VmlabIsAdmin'; Body = 'function Test-VmlabIsAdmin {{ return $false }}' }},
    @{{ Name = 'Test-VmlabIsInteractive'; Body = 'function Test-VmlabIsInteractive {{ return $script:mockInteractive }}' }},
    @{{ Name = 'Get-VmlabCurrentUserSid'; Body = 'function Get-VmlabCurrentUserSid {{ return $script:mockCallerSid }}' }},
    @{{ Name = 'Test-VmlabHyperVServicePresent'; Body = 'function Test-VmlabHyperVServicePresent {{ return $script:mockHasVmms }}' }},
    @{{ Name = 'Get-VmlabDataDir'; Body = 'function Get-VmlabDataDir {{ return $script:mockDataDir }}' }},
    @{{ Name = 'Assert-VmlabDataDirTrusted'; Body = 'function Assert-VmlabDataDirTrusted {{ param([string]$DataDir, [string[]]$TrustedOwnerSids = @()) $script:trustCalls++; return $true }}' }},
    @{{ Name = 'Resolve-VmlabLatestTag'; Body = 'function Resolve-VmlabLatestTag {{ $script:latestCalls++; return $script:mockLatestTag }}' }},
    @{{ Name = 'Invoke-VmlabDownload'; Body = 'function Invoke-VmlabDownload {{ $script:netCalls++; throw ''should not download when non-admin'' }}' }},
    @{{ Name = 'New-VmlabStagingDir'; Body = 'function New-VmlabStagingDir {{ $script:stageCalls++; throw ''should not stage when non-admin'' }}' }},
    @{{ Name = 'Start-VmlabElevatedProcess'; Body = 'function Start-VmlabElevatedProcess {{ param([string]$FilePath, [string[]]$ArgumentList, [string]$WorkingDirectory = '''', [string]$LogPipe = '''', [hashtable]$State = $null) $script:elevCalls++; $script:lastFile = $FilePath; $script:lastArgs = $ArgumentList; $script:lastWorkDir = $WorkingDirectory; $script:lastLogPipe = $LogPipe; if ($null -ne $script:elevAction) {{ return (& $script:elevAction $FilePath $ArgumentList $WorkingDirectory $State) }}; return 0 }}' }}
)
$nodes = @($replacements | ForEach-Object {{
    $n = $_
    $fn = $ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $n.Name }}, $true)
    if ($null -eq $fn) {{ throw ""Function not found: $($n.Name)"" }}
    [pscustomobject]@{{ Start = $fn.Extent.StartOffset; End = $fn.Extent.EndOffset; Body = $n.Body }}
}} | Sort-Object Start -Descending)

$testScript = $raw
foreach ($item in $nodes) {{
    $testScript = $testScript.Substring(0, $item.Start) + $item.Body + $testScript.Substring($item.End)
}}

$script:hostLog = [System.Collections.Generic.List[string]]::new()
function Write-Host {{ param([Parameter(ValueFromRemainingArguments=$true)]$m) $script:hostLog.Add(($m -join ' ')) }}

$script:mockArch = 'x64'
$script:mockLatestTag = 'v0.6.0'
$script:mockInteractive = $true
$script:mockCallerSid = 'S-1-12-1-123-456-789-1001'
$script:mockHasVmms = $true
$script:mockDataDir = Join-Path $work 'empty-pd'
$script:trustCalls = 0
$script:latestCalls = 0
$script:netCalls = 0
$script:stageCalls = 0
$script:elevCalls = 0
$script:lastFile = ''
$script:lastArgs = @()
$script:lastWorkDir = ''
$script:lastLogPipe = ''
$script:elevAction = $null

$origPf = $env:ProgramW6432
$origPath = $env:PATH
$isDesktop = $PSVersionTable.ContainsKey('PSEdition') -and $PSVersionTable['PSEdition'] -eq 'Desktop'
try {{
    # A. Invalid args, local file runs (H4), non-interactive sessions (M3), and missing/invalid caller SIDs (H3) fail fast BEFORE UAC.
    $pfA = Join-Path $work 'pfA'
    $env:ProgramW6432 = $pfA
    $env:PATH = 'C:\Windows\System32'
    $script:elevCalls = 0; $script:netCalls = 0; $script:stageCalls = 0

    $script:mockArch = 'arm64'
    $armEvalErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $script:mockArch = 'x64'
    $bothErr = try {{ & ([scriptblock]::Create($testScript)) -Eval -Image $trickyIso; 'OK' }} catch {{ $_.Exception.Message }}
    $badVerErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'not-a-tag' -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $badNameErr = try {{ & ([scriptblock]::Create($testScript)) -Eval -Name 'bad name!'; 'OK' }} catch {{ $_.Exception.Message }}
    $badStandbyErr = try {{ & ([scriptblock]::Create($testScript)) -Eval -Standby 'maybe'; 'OK' }} catch {{ $_.Exception.Message }}
    $badVerNameErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.4.0' -Eval -Name 'extra'; 'OK' }} catch {{ $_.Exception.Message }}
    $missingImgErr = try {{ & ([scriptblock]::Create($testScript)) -Image (Join-Path $work 'does-not-exist.iso'); 'OK' }} catch {{ $_.Exception.Message }}
    $freshV06BareErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.6.0'; 'OK' }} catch {{ $_.Exception.Message }}
    # H1: Unpinned fresh non-admin bare iex checks releases/latest (v0.6.0) and fails BEFORE UAC!
    $script:mockLatestTag = 'v0.6.0'
    $freshLatestV06BareErr = try {{ $testScript | Invoke-Expression; 'OK' }} catch {{ $_.Exception.Message }}
    # H1 + M3: Unpinned -Eval against latest=v0.7.0 fails BEFORE UAC, and explicit -Version v0.7.0 -Name / -Image missing fail with vmlab image add!
    $script:mockLatestTag = 'v0.7.0'
    $latestV07EvalPreErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $v07EvalPreErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.7.0' -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $v07NamePreErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.7.0' -Name 'win11'; 'OK' }} catch {{ $_.Exception.Message }}
    $v07MissingImgPreErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.7.0' -Image (Join-Path $work 'missing-v07.iso'); 'OK' }} catch {{ $_.Exception.Message }}
    $v07ForcePreErr = try {{ & ([scriptblock]::Create($testScript)) -Version 'v0.7.0' -Force; 'OK' }} catch {{ $_.Exception.Message }}
    $script:mockLatestTag = 'v0.6.0'

    # H4: Local file execution refuses auto-elevation before UAC.
    $localScriptPath = Join-Path $work 'local-install.ps1'
    $emptyPdEsc = (Join-Path $work 'empty-pd').Replace([string][char]39, ([string][char]39 + [char]39))
    $localScriptText = $testScript.Replace('return $script:mockArch', ""return 'x64'"").Replace('return $script:mockDataDir', ""return '$emptyPdEsc'"").Replace('$script:latestCalls++; return $script:mockLatestTag', ""return 'v0.6.0'"").Replace('$script:elevCalls++', ""throw 'should not elevate local file'"")
    [IO.File]::WriteAllText($localScriptPath, $localScriptText, (New-Object Text.UTF8Encoding $true))
    $localFileErr = try {{ & $localScriptPath -Eval; 'OK' }} catch {{ $_.Exception.Message }}

    # M3: Non-interactive session fails fast with rerun command before UAC.
    $script:mockInteractive = $false
    $nonInteractiveErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $script:mockInteractive = $true

    # H1/H3: Empty, non-SID, or group caller SIDs fail closed before UAC (never silently fall back to approving admin).
    $script:mockCallerSid = ''
    $emptySidErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $script:mockCallerSid = 'CORP\alice'
    $invalidSidErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $script:mockCallerSid = 'S-1-1-0'
    $groupSidErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $script:mockCallerSid = 'S-1-12-1-123-456-789-1001'

    # L3: Re-elevation loop guard stops immediately if already running under $__vmlabBootstrap while non-admin.
    $__vmlabBootstrap = @{{ Elevated = $true; UserSid = ''; Outcome = '' }}
    $loopGuardErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    Remove-Variable -Name '__vmlabBootstrap' -ErrorAction SilentlyContinue

    $fastFailElevCalls = $script:elevCalls
    $fastFailNetCalls = $script:netCalls
    $fastFailStageCalls = $script:stageCalls

    $expectedTestScriptHash = Get-VmlabTextSha256 -Text $testScript

    # B0. Fresh PC non-admin bare iex when latest=v0.7.0 auto-elevates cleanly, refreshes PATH, and prints vmlab image add next step.
    $pfB0 = Join-Path $work 'pfB0'
    $env:ProgramW6432 = $pfB0
    $env:PATH = 'C:\Windows\System32'
    $script:mockLatestTag = 'v0.7.0'
    $script:elevCalls = 0; $script:hostLog.Clear()
    $script:elevAction = {{ param($fp, $al, $wd) return 0 }}
    $testScript | Invoke-Expression
    $b0ElevCalls = $script:elevCalls
    $b0Path = $env:PATH
    $b0HostLog = ($script:hostLog -join ""`n"")
    $script:mockLatestTag = 'v0.6.0'

    # B. Special characters in -Image (v0.6.0), caller SID forwarding (H3), inbox powershell.exe + System32 CWD (H2), no -ExecutionPolicy Bypass (H1).
    $pfB = Join-Path $work 'pfB'
    $env:ProgramW6432 = $pfB
    $env:PATH = 'C:\Windows\System32'
    $script:elevCalls = 0; $script:netCalls = 0; $script:stageCalls = 0; $script:hostLog.Clear()
    $script:elevAction = {{ param($fp, $al, $wd) return 0 }}
    & ([scriptblock]::Create($testScript)) -Version 'v0.6.0' -Image $trickyIso -Name 'win_11-test' -Standby 'OFF' -Force -AllowUnsigned
    $bElevCalls = $script:elevCalls
    $bNetCalls = $script:netCalls
    $bStageCalls = $script:stageCalls
    $bFile = $script:lastFile
    $bArgs = $script:lastArgs
    $bWorkDir = $script:lastWorkDir
    $bLogPipe = $script:lastLogPipe
    $bPath = $env:PATH
    $bHostLog = ($script:hostLog -join ""`n"")

    $decodedB = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($bArgs[3]))
    $parseErrsB = $null
    $null = [Management.Automation.Language.Parser]::ParseInput($decodedB, [ref]$null, [ref]$parseErrsB)

    # Generate bootstrap scripts for C# to run via real -NoProfile -NonInteractive -EncodedCommand against the loopback server.
    $currentUserSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $testPipeName = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
    $testErrPipeName = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
    $testWrongOwnerPipeName = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
    $testUnlistenedPipeName = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
    $testBreakPipeName = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
    $rtScriptForOk = New-VmlabElevatedScript -Version 'v0.6.0' -Image $trickyIso -Name 'win_11-test' -UserSid 'S-1-12-1-123-456-789-1001' -Standby 'OFF' -Force -AllowUnsigned -ExpectedScriptHash $okScriptHash -LogPipe $testPipeName -PipeOwnerSid $currentUserSid
    $rtScriptAscii = New-VmlabElevatedScript -Image $trickyAsciiIso -User ""AzureAD\Alice O'Brien"" -ExpectedScriptHash $asciiScriptHash
    $rtScriptEvalOk = New-VmlabElevatedScript -Eval -ExpectedScriptHash $okScriptHash
    $rtScriptMismatchPipe = New-VmlabElevatedScript -Eval -ExpectedScriptHash $okScriptHash -LogPipe $testErrPipeName -PipeOwnerSid $currentUserSid
    $rtScriptWrongOwner = New-VmlabElevatedScript -Eval -ExpectedScriptHash $okScriptHash -LogPipe $testWrongOwnerPipeName -PipeOwnerSid 'S-1-5-21-9-9-9-1999'
    $rtScriptUnlistenedPipe = New-VmlabElevatedScript -Eval -ExpectedScriptHash $okScriptHash -LogPipe $testUnlistenedPipeName -PipeOwnerSid $currentUserSid
    $rtScriptPipeBreak = New-VmlabElevatedScript -Eval -ExpectedScriptHash $pipeBreakScriptHash -LogPipe $testBreakPipeName -PipeOwnerSid $currentUserSid
    $rtScriptReboot = New-VmlabElevatedScript -Eval -ExpectedScriptHash $rebootScriptHash
    $rtScriptStale = New-VmlabElevatedScript -Eval -ExpectedScriptHash $staleScriptHash

    # C. Relative -Image path resolves before elevating; explicit -User is forwarded and VMLAB_INSTALL_USER_SID is cleared.
    $pfC = Join-Path $work 'pfC'
    $env:ProgramW6432 = $pfC
    $env:PATH = 'C:\Windows\System32'
    $script:elevAction = {{ param($fp, $al, $wd) return 0 }}
    Push-Location -LiteralPath $relDir
    try {{
        & ([scriptblock]::Create($testScript)) -Image '.\local.iso' -User 'CORP\explicit'
    }} finally {{
        Pop-Location
    }}
    $decodedC = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($script:lastArgs[3]))

    # D. Non-admin -Version v0.5.0 upgrade with existing DataDir exercises -SkipConfigCheck:$true without calling Assert-VmlabDataDirTrusted (M5).
    $pfD = Join-Path $work 'pfD'
    $pdD = Join-Path $pfD 'pd\vmlab'
    [void][IO.Directory]::CreateDirectory($pdD)
    $env:ProgramW6432 = $pfD
    $script:mockDataDir = $pdD
    $env:PATH = 'C:\Windows\System32'
    $script:trustCalls = 0
    $script:elevCalls = 0
    $script:elevAction = {{ param($fp, $al, $wd) return 0 }}
    & ([scriptblock]::Create($testScript)) -Version 'v0.5.0'
    $dTrustCalls = $script:trustCalls
    $dElevCalls = $script:elevCalls
    $dPath = $env:PATH
    $script:mockDataDir = Join-Path $work 'empty-pd'

    # E. UAC cancellation (1223 direct/wrapped, OperationCanceledException) vs non-1223 Win32Exception propagation (M1, L2).
    $pfE = Join-Path $work 'pfE'
    $env:ProgramW6432 = $pfE
    $env:PATH = 'C:\Windows\System32'
    $script:elevAction = {{ param($fp, $al, $wd) throw (New-Object System.ComponentModel.Win32Exception (1223)) }}
    $uacDirectErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $uacDirectPath = $env:PATH

    $script:elevAction = {{ param($fp, $al, $wd) throw (New-Object System.InvalidOperationException ('Wrapped cancel', (New-Object System.ComponentModel.Win32Exception (1223)))) }}
    $uacWrappedErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $uacWrappedPath = $env:PATH

    $script:elevAction = {{ param($fp, $al, $wd) throw (New-Object System.OperationCanceledException) }}
    $uacCancelExErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $uacCancelExPath = $env:PATH

    $script:elevAction = {{ param($fp, $al, $wd) throw (New-Object System.ComponentModel.Win32Exception (5, 'ERR5_ACCESS_DENIED')) }}
    $win32AccessDeniedErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $win32AccessDeniedPath = $env:PATH

    $script:elevAction = {{ param($fp, $al, $wd) throw (New-Object System.ComponentModel.Win32Exception (1260, 'ERR1260_POLICY_BLOCKED')) }}
    $win32BlockedErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $win32BlockedPath = $env:PATH

    # F. Non-zero exit (42), stale-binary upgrade exit (1 even with old vmlab.exe on disk, H5), closed window (-1073741510, M4), and reboot (3010, H5).
    $pfF = Join-Path $work 'pfF'
    $oldExeF = Join-Path $pfF 'vmlab\vmlab.exe'
    [void][IO.Directory]::CreateDirectory((Split-Path $oldExeF))
    [IO.File]::WriteAllText($oldExeF, 'stale-vmlab-exe')
    $env:ProgramW6432 = $pfF
    $env:PATH = 'C:\Windows\System32'
    $script:elevAction = {{ param($fp, $al, $wd) return 42 }}
    $nonZeroErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $nonZeroPath = $env:PATH

    $script:elevAction = {{ param($fp, $al, $wd, $st) if ($null -ne $st) {{ $st['LastError'] = 'mock elevated root cause' }}; return 1 }}
    $staleUpgradeErr = try {{ $testScript | Invoke-Expression; 'OK' }} catch {{ $_.Exception.Message }}
    $staleUpgradePath = $env:PATH
    $decodedIex = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($script:lastArgs[3]))

    $script:elevAction = {{ param($fp, $al, $wd) return -1073741510 }}
    $closedWindowErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $closedWindowPath = $env:PATH

    $script:elevAction = {{ param($fp, $al, $wd) return 2 }}
    $pipeConnectFailErr = try {{ & ([scriptblock]::Create($testScript)) -Eval; 'OK' }} catch {{ $_.Exception.Message }}
    $pipeConnectFailPath = $env:PATH
    $pipeConnectFailBareErr = try {{ $testScript | Invoke-Expression; 'OK' }} catch {{ $_.Exception.Message }}
    $pipeConnectFailExplicitUserErr = try {{ & ([scriptblock]::Create($testScript)) -Eval -User 'CORP\bob'; 'OK' }} catch {{ $_.Exception.Message }}

    $script:hostLog.Clear()
    $script:mockHasVmms = $false
    $script:elevAction = {{ param($fp, $al, $wd) return 3010 }}
    & ([scriptblock]::Create($testScript)) -Eval
    $script:mockHasVmms = $true
    $hvRebootPath = $env:PATH
    $hvRebootMsg = ($script:hostLog -join ""`n"")

    @{{
        startElevatedSrc = $startElevatedSrc
        imgLessChecks = $imgLessChecks
        v07Rc1HintErr = $v07Rc1HintErr
        v07ArmHintErr = $v07ArmHintErr
        v06HintErr = $v06HintErr
        armEvalV07Err = $armEvalV07Err
        psPathSystem = $psPathSystem
        psPathDefault = $psPathDefault
        interactiveTrue = $interactiveTrue
        interactiveNoDesktop = $interactiveNoDesktop
        interactiveNonI = $interactiveNonI
        interactiveNonInteractive = $interactiveNonInteractive
        interactiveDblDashNonI = $interactiveDblDashNonI
        interactiveDblDashNonInteractive = $interactiveDblDashNonInteractive
        interactiveRedirected = $interactiveRedirected
        realNonInteractiveResult = $realNonInteractiveResult
        hashLf = $hashLf
        hashCrLf = $hashCrLf
        hashCr = $hashCr
        hashBom = $hashBom
        expectedTestScriptHash = $expectedTestScriptHash
        badUrlErrs = $badUrlErrs
        badCtrlErrs = $badCtrlErrs
        badHashErr = $badHashErr
        badSidErrs = $badSidErrs
        badPipeErr = $badPipeErr
        badPipeOwnerErr = $badPipeOwnerErr
        missingPipeOwnerErr = $missingPipeOwnerErr
        emptySplatScript = $emptySplatScript
        armEvalErr = $armEvalErr
        bothErr = $bothErr
        badVerErr = $badVerErr
        badNameErr = $badNameErr
        badStandbyErr = $badStandbyErr
        badVerNameErr = $badVerNameErr
        missingImgErr = $missingImgErr
        freshV06BareErr = $freshV06BareErr
        freshLatestV06BareErr = $freshLatestV06BareErr
        latestV07EvalPreErr = $latestV07EvalPreErr
        v07EvalPreErr = $v07EvalPreErr
        v07NamePreErr = $v07NamePreErr
        v07MissingImgPreErr = $v07MissingImgPreErr
        v07ForcePreErr = $v07ForcePreErr
        localFileErr = $localFileErr
        nonInteractiveErr = $nonInteractiveErr
        emptySidErr = $emptySidErr
        invalidSidErr = $invalidSidErr
        groupSidErr = $groupSidErr
        loopGuardErr = $loopGuardErr
        fastFailElevCalls = $fastFailElevCalls
        fastFailNetCalls = $fastFailNetCalls
        fastFailStageCalls = $fastFailStageCalls
        b0ElevCalls = $b0ElevCalls
        b0Path = $b0Path
        b0HostLog = $b0HostLog
        bElevCalls = $bElevCalls
        bNetCalls = $bNetCalls
        bStageCalls = $bStageCalls
        bFile = $bFile
        bArgsCount = $bArgs.Count
        bArgsPrefix = @($bArgs[0..2])
        bWorkDir = $bWorkDir
        bLogPipe = $bLogPipe
        testPipeName = $testPipeName
        testErrPipeName = $testErrPipeName
        testWrongOwnerPipeName = $testWrongOwnerPipeName
        testBreakPipeName = $testBreakPipeName
        bPath = $bPath
        bHostLog = $bHostLog
        parseErrCountB = $parseErrsB.Count
        decodedB = $decodedB
        decodedIex = $decodedIex
        rtScriptForOk = $rtScriptForOk
        rtScriptAscii = $rtScriptAscii
        rtScriptEvalOk = $rtScriptEvalOk
        rtScriptMismatchPipe = $rtScriptMismatchPipe
        rtScriptWrongOwner = $rtScriptWrongOwner
        rtScriptUnlistenedPipe = $rtScriptUnlistenedPipe
        rtScriptPipeBreak = $rtScriptPipeBreak
        rtScriptReboot = $rtScriptReboot
        rtScriptStale = $rtScriptStale
        decodedC = $decodedC
        dTrustCalls = $dTrustCalls
        dElevCalls = $dElevCalls
        dPath = $dPath
        uacDirectErr = $uacDirectErr
        uacDirectPath = $uacDirectPath
        uacWrappedErr = $uacWrappedErr
        uacWrappedPath = $uacWrappedPath
        uacCancelExErr = $uacCancelExErr
        uacCancelExPath = $uacCancelExPath
        win32AccessDeniedErr = $win32AccessDeniedErr
        win32AccessDeniedPath = $win32AccessDeniedPath
        win32BlockedErr = $win32BlockedErr
        win32BlockedPath = $win32BlockedPath
        nonZeroErr = $nonZeroErr
        nonZeroPath = $nonZeroPath
        staleUpgradeErr = $staleUpgradeErr
        staleUpgradePath = $staleUpgradePath
        closedWindowErr = $closedWindowErr
        closedWindowPath = $closedWindowPath
        pipeConnectFailErr = $pipeConnectFailErr
        pipeConnectFailPath = $pipeConnectFailPath
        pipeConnectFailBareErr = $pipeConnectFailBareErr
        pipeConnectFailExplicitUserErr = $pipeConnectFailExplicitUserErr
        hvRebootPath = $hvRebootPath
        hvRebootMsg = $hvRebootMsg
    }} | ConvertTo-Json -Depth 4 -Compress
}} finally {{
    $env:ProgramW6432 = $origPf
    $env:PATH = $origPath
}}
";
            var runnerPath = Path.Combine(workRoot, "elev-runner.ps1");
            File.WriteAllText(runnerPath, ps, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var expectedSysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);

            foreach (var shell in AvailableShells())
            {
                foreach (var sub in new[] { "pfA", "pfB0", "pfB", "pfC", "pfD", "pfE", "pfF" })
                {
                    var p = Path.Combine(workRoot, sub);
                    if (Directory.Exists(p)) Directory.Delete(p, true);
                }
                if (File.Exists(rtFile)) File.Delete(rtFile);
                if (File.Exists(rtFileAscii)) File.Delete(rtFileAscii);

                var res = JsonNode.Parse(RunPsFile(shell, runnerPath))!.AsObject();

                // 1. Inbox PowerShell path resolution, image-less release detection (M4), flag-preserving hints (H2),
                // interactive detection, SHA-256 normalization, and strict URL/hash/SID/control-char validation
                var imgLess = res["imgLessChecks"]!.AsObject();
                Assert.False(imgLess["empty"]!.GetValue<bool>());
                Assert.False(imgLess["v060"]!.GetValue<bool>());
                Assert.False(imgLess["v061"]!.GetValue<bool>());
                Assert.True(imgLess["v070rc1"]!.GetValue<bool>());
                Assert.True(imgLess["v070"]!.GetValue<bool>());
                Assert.True(imgLess["v100"]!.GetValue<bool>());

                Assert.Contains("-Version 'v0.7.0-rc1'", res["v07Rc1HintErr"]!.GetValue<string>());
                Assert.Contains("-User 'CORP\\alice'", res["v07Rc1HintErr"]!.GetValue<string>());
                Assert.Contains("-Standby off", res["v07Rc1HintErr"]!.GetValue<string>());
                Assert.Contains("-AllowUnsigned", res["v07Rc1HintErr"]!.GetValue<string>());
                Assert.Contains("vmlab image add --eval", res["v07Rc1HintErr"]!.GetValue<string>());
                Assert.Contains("vmlab image add --source <windows-arm64.iso>", res["v07ArmHintErr"]!.GetValue<string>());
                Assert.Contains("-Image, -Name", res["v07ArmHintErr"]!.GetValue<string>());
                Assert.Contains("-Version 'v0.6.0'", res["v06HintErr"]!.GetValue<string>());
                Assert.Contains("-User 'CORP\\alice'", res["v06HintErr"]!.GetValue<string>());
                Assert.Contains("-Standby off", res["v06HintErr"]!.GetValue<string>());
                Assert.Contains("vmlab image add --source <windows-arm64.iso>", res["armEvalV07Err"]!.GetValue<string>());
                Assert.DoesNotContain("-Image <path>", res["armEvalV07Err"]!.GetValue<string>());

                Assert.Equal(Path.Combine(fakeSys, "WindowsPowerShell", "v1.0", "powershell.exe"), res["psPathSystem"]!.GetValue<string>());
                Assert.Equal(Path.Combine(expectedSysDir, "WindowsPowerShell", "v1.0", "powershell.exe"), res["psPathDefault"]!.GetValue<string>());
                Assert.DoesNotContain("Sysnative", res["psPathDefault"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
                Assert.True(res["interactiveTrue"]!.GetValue<bool>());
                Assert.False(res["interactiveNoDesktop"]!.GetValue<bool>());
                Assert.False(res["interactiveNonI"]!.GetValue<bool>());
                Assert.False(res["interactiveNonInteractive"]!.GetValue<bool>());
                Assert.False(res["interactiveDblDashNonI"]!.GetValue<bool>());
                Assert.False(res["interactiveDblDashNonInteractive"]!.GetValue<bool>());
                Assert.False(res["interactiveRedirected"]!.GetValue<bool>());
                // RunPsFile launches with -NonInteractive, so real Test-VmlabIsInteractive must return false (M1).
                Assert.False(res["realNonInteractiveResult"]!.GetValue<bool>());
                // H1: Start-VmlabElevatedProcess launches hidden with one-way named-pipe log streaming.
                Assert.Contains("ProcessWindowStyle]::Hidden", res["startElevatedSrc"]!.GetValue<string>());
                Assert.Contains("NamedPipeServerStream", res["startElevatedSrc"]!.GetValue<string>());

                var expectedLineHash = Sha256Norm("line1\nline2");
                Assert.Equal(expectedLineHash, res["hashLf"]!.GetValue<string>());
                Assert.Equal(expectedLineHash, res["hashCrLf"]!.GetValue<string>());
                Assert.Equal(expectedLineHash, res["hashCr"]!.GetValue<string>());
                Assert.Equal(expectedLineHash, res["hashBom"]!.GetValue<string>());

                foreach (var err in res["badUrlErrs"]!.AsArray())
                    Assert.Contains("untrusted installer script URL", err!.GetValue<string>());
                foreach (var err in res["badCtrlErrs"]!.AsArray())
                    Assert.Contains("line breaks or NUL", err!.GetValue<string>());
                Assert.Contains("Invalid expected installer script SHA-256 hash", res["badHashErr"]!.GetValue<string>());
                foreach (var err in res["badSidErrs"]!.AsArray())
                    Assert.Contains("Invalid user SID", err!.GetValue<string>());
                Assert.Contains("Invalid log pipe name", res["badPipeErr"]!.GetValue<string>());
                Assert.Contains("Invalid pipe owner SID", res["badPipeOwnerErr"]!.GetValue<string>());
                Assert.Contains("PipeOwnerSid is required", res["missingPipeOwnerErr"]!.GetValue<string>());
                Assert.Contains("$__params = @{}", res["emptySplatScript"]!.GetValue<string>());

                // A. Pre-elevation validation, local file refusal (H4), non-interactive refusal (M1), SID fail-closed (H1), loop guard (L3)
                Assert.Contains("only available for x64", res["armEvalErr"]!.GetValue<string>());
                Assert.Contains("either -Eval or -Image", res["bothErr"]!.GetValue<string>());
                Assert.Contains("Invalid version", res["badVerErr"]!.GetValue<string>());
                Assert.Contains("Invalid image name", res["badNameErr"]!.GetValue<string>());
                Assert.Contains("-Standby must be 'on' or 'off'", res["badStandbyErr"]!.GetValue<string>());
                Assert.Contains("does not support -Name", res["badVerNameErr"]!.GetValue<string>());
                Assert.Contains("Image file not found", res["missingImgErr"]!.GetValue<string>());
                Assert.Contains("First-time install", res["freshV06BareErr"]!.GetValue<string>());
                Assert.Contains("First-time install", res["freshLatestV06BareErr"]!.GetValue<string>());
                Assert.Contains("vmlab image add", res["latestV07EvalPreErr"]!.GetValue<string>());
                Assert.Contains("vmlab image add", res["v07EvalPreErr"]!.GetValue<string>());
                Assert.Contains("vmlab image add", res["v07NamePreErr"]!.GetValue<string>());
                Assert.Contains("vmlab image add", res["v07MissingImgPreErr"]!.GetValue<string>());
                Assert.Contains("vmlab image add", res["v07ForcePreErr"]!.GetValue<string>());
                Assert.Contains("local install.ps1 file", res["localFileErr"]!.GetValue<string>());
                Assert.Contains("non-interactive session", res["nonInteractiveErr"]!.GetValue<string>());
                Assert.Contains("-Eval", res["nonInteractiveErr"]!.GetValue<string>());
                Assert.Contains("Windows user SID", res["emptySidErr"]!.GetValue<string>());
                Assert.Contains("Windows user SID", res["invalidSidErr"]!.GetValue<string>());
                Assert.Contains("Windows user SID", res["groupSidErr"]!.GetValue<string>());
                Assert.Contains("Administrator permission is required", res["loopGuardErr"]!.GetValue<string>());
                Assert.Contains("-Eval", res["loopGuardErr"]!.GetValue<string>());
                Assert.Equal(0, res["fastFailElevCalls"]!.GetValue<int>());
                Assert.Equal(0, res["fastFailNetCalls"]!.GetValue<int>());
                Assert.Equal(0, res["fastFailStageCalls"]!.GetValue<int>());

                // B0. Fresh PC non-admin bare iex (v0.7.0+ image-less) auto-elevates cleanly, refreshes PATH, and prints vmlab image add next step
                Assert.Equal(1, res["b0ElevCalls"]!.GetValue<int>());
                Assert.Equal($@"C:\Windows\System32;{Path.Combine(workRoot, "pfB0", "vmlab")}", res["b0Path"]!.GetValue<string>());
                Assert.Contains("Asking for administrator permission...", res["b0HostLog"]!.GetValue<string>());
                Assert.Contains("Next: vmlab image add --eval", res["b0HostLog"]!.GetValue<string>());

                // B. Elevation args, inbox powershell.exe + System32 CWD (H2), in-memory bootstrap SID (H1), embedded script SHA-256 (M2), tailored next-step (M4)
                var expectedTestHash = res["expectedTestScriptHash"]!.GetValue<string>();
                var decodedBText = res["decodedB"]!.GetValue<string>();
                var decodedIexText = res["decodedIex"]!.GetValue<string>();
                Assert.Equal(1, res["bElevCalls"]!.GetValue<int>());
                Assert.Equal(0, res["bNetCalls"]!.GetValue<int>());
                Assert.Equal(0, res["bStageCalls"]!.GetValue<int>());
                Assert.Equal(Path.Combine(expectedSysDir, "WindowsPowerShell", "v1.0", "powershell.exe"), res["bFile"]!.GetValue<string>());
                Assert.Equal(expectedSysDir, res["bWorkDir"]!.GetValue<string>());
                Assert.Matches("^vmlab-install-[0-9a-f]{32}$", res["bLogPipe"]!.GetValue<string>());
                Assert.Equal(4, res["bArgsCount"]!.GetValue<int>());
                Assert.Equal(new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand" },
                    res["bArgsPrefix"]!.AsArray().Select(n => n!.GetValue<string>()));
                Assert.Equal(0, res["parseErrCountB"]!.GetValue<int>());
                Assert.Contains("https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1", decodedBText);
                Assert.Contains("AllowAutoRedirect = $false", decodedBText);
                Assert.Contains("SetDebugMode([Management.Automation.DebugModes]::None)", decodedBText);
                Assert.Contains("$Host.DebuggerEnabled = $false", decodedBText);
                Assert.Contains("TokenImpersonationLevel]::Identification", decodedBText);
                Assert.DoesNotContain("Read-Host", decodedBText);
                Assert.Contains($"$__actualHash -ne '{expectedTestHash}'", decodedBText);
                Assert.Contains($"$__actualHash -ne '{expectedTestHash}'", decodedIexText);
                Assert.Contains("$__vmlabBootstrap = @{ Elevated = $true; UserSid = 'S-1-12-1-123-456-789-1001'; Outcome = ''; PipeBroken = $script:__pipeBroken }", decodedBText);
                Assert.DoesNotContain("VMLAB_INSTALL_USER_SID", decodedBText);
                Assert.DoesNotContain("User =", decodedBText);
                Assert.Equal($@"C:\Windows\System32;{Path.Combine(workRoot, "pfB", "vmlab")}", res["bPath"]!.GetValue<string>());
                Assert.Contains("Asking for administrator permission...", res["bHostLog"]!.GetValue<string>());
                Assert.Contains("Next: vmlab new --image win_11-test", res["bHostLog"]!.GetValue<string>());

                static void AssertNoStdErrErrors(string stderr)
                {
                    if (stderr.Length == 0) return;
                    // Windows PowerShell 5.1 serializes progress/information (Write-Host) records as CLIXML on stderr under -EncodedCommand.
                    Assert.StartsWith("#< CLIXML", stderr);
                    Assert.DoesNotContain("S=\"Error\"", stderr, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("ErrorRecord", stderr, StringComparison.OrdinalIgnoreCase);
                }

                // M3 + H1: Run full bootstrap payloads in inbox powershell.exe (matching production and PS 7.4 LTS)
                // using real -NoProfile -NonInteractive -EncodedCommand with explicit PipeSecurity (C1 + H1).
                async Task<(int ExitCode, string StdOut, string StdErr, string PipeOut)> RunBootstrapEncodedAsync(string scriptText, string loopbackPath, bool seedAmbientSid = false, string? pipeName = null, bool closeAfterFirstLine = false, string? closedSignalPath = null)
                {
                    var swapped = scriptText.Replace("https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1", prefix + loopbackPath);
                    var enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(swapped));
                    System.IO.Pipes.NamedPipeServerStream? pipeSrv = null;
                    using var pipeCts = new CancellationTokenSource();
                    Task<string>? pipeReadTask = null;
                    if (!string.IsNullOrEmpty(pipeName))
                    {
                        // C1 + H1: Explicit PipeSecurity owner = TokenUser and ReadAttributes on Administrators ACE.
                        var meSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
                        var sysSid = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
                        var admSid = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
                        var pipeSec = new System.IO.Pipes.PipeSecurity();
                        pipeSec.SetOwner(meSid);
                        pipeSec.SetAccessRuleProtection(true, false);
                        pipeSec.AddAccessRule(new System.IO.Pipes.PipeAccessRule(meSid, System.IO.Pipes.PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
                        pipeSec.AddAccessRule(new System.IO.Pipes.PipeAccessRule(sysSid, System.IO.Pipes.PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
                        pipeSec.AddAccessRule(new System.IO.Pipes.PipeAccessRule(admSid, System.IO.Pipes.PipeAccessRights.WriteData | System.IO.Pipes.PipeAccessRights.ReadPermissions | System.IO.Pipes.PipeAccessRights.ReadAttributes | System.IO.Pipes.PipeAccessRights.Synchronize, System.Security.AccessControl.AccessControlType.Allow));
                        pipeSrv = System.IO.Pipes.NamedPipeServerStreamAcl.Create(
                            pipeName,
                            System.IO.Pipes.PipeDirection.In,
                            1,
                            System.IO.Pipes.PipeTransmissionMode.Byte,
                            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.FirstPipeInstance,
                            4096,
                            4096,
                            pipeSec);
                        pipeReadTask = Task.Run(async () =>
                        {
                            try
                            {
                                await pipeSrv.WaitForConnectionAsync(pipeCts.Token);
                                using var sr = new StreamReader(pipeSrv, Encoding.UTF8);
                                if (closeAfterFirstLine)
                                {
                                    var firstLine = (await sr.ReadLineAsync()) ?? "";
                                    sr.Dispose();
                                    pipeSrv.Dispose();
                                    if (!string.IsNullOrEmpty(closedSignalPath))
                                        File.WriteAllText(closedSignalPath, "closed");
                                    return firstLine;
                                }
                                return await sr.ReadToEndAsync();
                            }
                            catch (OperationCanceledException)
                            {
                                return "";
                            }
                        });
                    }
                    try
                    {
                        // Production always launches the elevated bootstrap in inbox Windows PowerShell 5.1 (M3).
                        var childShell = Path.Combine(expectedSysDir, "WindowsPowerShell", "v1.0", "powershell.exe");
                        var psi = new ProcessStartInfo(childShell)
                        {
                            RedirectStandardInput = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false
                        };
                        psi.ArgumentList.Add("-NoProfile");
                        psi.ArgumentList.Add("-NonInteractive");
                        psi.ArgumentList.Add("-EncodedCommand");
                        psi.ArgumentList.Add(enc);
                        var existingMod = Environment.GetEnvironmentVariable("PSModulePath") ?? "";
                        psi.Environment["PSModulePath"] = poisonedMods + ";" + existingMod;
                        if (seedAmbientSid)
                            psi.Environment["VMLAB_INSTALL_USER_SID"] = "S-1-1-0";
                        using var p = Process.Start(psi)!;
                        p.StandardInput.Close();
                        var outTask = p.StandardOutput.ReadToEndAsync();
                        var errTask = p.StandardError.ReadToEndAsync();
                        await p.WaitForExitAsync();
                        if (pipeReadTask is not null && !pipeReadTask.IsCompleted && pipeSrv is not null && !pipeSrv.IsConnected)
                            pipeCts.Cancel();
                        var pipeOut = pipeReadTask is not null ? await pipeReadTask : "";
                        return (p.ExitCode, await outTask, await errTask, pipeOut);
                    }
                    finally
                    {
                        pipeCts.Cancel();
                        pipeSrv?.Dispose();
                    }
                }

                bool isDesktopShell = shell.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase);

                // Real -NoProfile -NonInteractive -EncodedCommand loopback execution:
                // debugger disabled (H1), one-way pipe streams Write-Host + Write-Warning (H1), PSModulePath pinned, special chars + SID round-trip cleanly
                var rtRes = await RunBootstrapEncodedAsync(res["rtScriptForOk"]!.GetValue<string>(), "ok", pipeName: res["testPipeName"]!.GetValue<string>());
                Assert.True(rtRes.ExitCode == 0, $"exit={rtRes.ExitCode} pipe=[{rtRes.PipeOut}] out=[{rtRes.StdOut}] err=[{rtRes.StdErr}]");
                AssertNoStdErrErrors(rtRes.StdErr);
                Assert.Contains("PIPE_PROGRESS_LINE", rtRes.PipeOut);
                Assert.Contains("WARNING: PIPE_WARNING_LINE", rtRes.PipeOut);
                Assert.Contains("[char]8217", decodedBText);
                Assert.DoesNotContain("FromBase64String", decodedBText);
                var rt = JsonNode.Parse(File.ReadAllText(rtFile))!.AsObject();
                Assert.Equal("v0.6.0", rt["Version"]!.GetValue<string>());
                Assert.False(rt["Eval"]!.GetValue<bool>());
                Assert.Equal(trickyIso, rt["Image"]!.GetValue<string>());
                Assert.Equal("win_11-test", rt["Name"]!.GetValue<string>());
                Assert.Equal("", rt["User"]!.GetValue<string>());
                Assert.Equal("S-1-12-1-123-456-789-1001", rt["UserSid"]!.GetValue<string>());
                Assert.Equal("off", rt["Standby"]!.GetValue<string>());
                Assert.True(rt["Force"]!.GetValue<bool>());
                Assert.True(rt["AllowUnsigned"]!.GetValue<bool>());
                Assert.DoesNotContain(poisonedMods, rt["PsModulePath"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
                Assert.False(rt["DebuggerEnabled"]!.GetValue<bool>());
                Assert.Equal("None", rt["DebugMode"]!.GetValue<string>());

                // Behavioral PS 5.1 TLS 1.2 upgrade check on the bootstrap TLS guard (without raw-IP download cradle prefix in -EncodedCommand).
                if (isDesktopShell)
                {
                    var tlsLines = string.Join("\n", decodedBText.Split('\n').SkipWhile(l => !l.Contains("PSVersion.Major -lt 6")).Take(6));
                    var tlsCheck =
                        "[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls\n" +
                        tlsLines + "\n" +
                        "[int][Net.ServicePointManager]::SecurityProtocol\n";
                    var tlsPsi = new ProcessStartInfo(shell)
                    {
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false
                    };
                    tlsPsi.ArgumentList.Add("-NoProfile");
                    tlsPsi.ArgumentList.Add("-EncodedCommand");
                    tlsPsi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(tlsCheck)));
                    using var tp = Process.Start(tlsPsi)!;
                    tp.StandardInput.Close();
                    var tOut = tp.StandardOutput.ReadToEndAsync();
                    var tErr = tp.StandardError.ReadToEndAsync();
                    await tp.WaitForExitAsync();
                    Assert.Equal(0, tp.ExitCode);
                    AssertNoStdErrErrors(await tErr);
                    Assert.True((int.Parse((await tOut).Trim()) & (int)SecurityProtocolType.Tls12) != 0);
                }

                // B2. ASCII-only tricky path uses plain single-quoted literal; explicit -User leaves bootstrap UserSid empty even with ambient env var seeded (H1, L2)
                var rtScriptAsciiText = res["rtScriptAscii"]!.GetValue<string>();
                var asciiSplatLine = rtScriptAsciiText.Split('\n').Select(l => l.Trim()).First(l => l.StartsWith("$__params = "));
                Assert.DoesNotContain("[char]", asciiSplatLine);
                var rtAsciiRes = await RunBootstrapEncodedAsync(rtScriptAsciiText, "ok-ascii", seedAmbientSid: true);
                Assert.Equal(0, rtAsciiRes.ExitCode);
                AssertNoStdErrErrors(rtAsciiRes.StdErr);
                var rtAscii = JsonNode.Parse(File.ReadAllText(rtFileAscii))!.AsObject();
                Assert.Equal(trickyAsciiIso, rtAscii["Image"]!.GetValue<string>());
                Assert.Equal(@"AzureAD\Alice O'Brien", rtAscii["User"]!.GetValue<string>());
                Assert.True(string.IsNullOrEmpty(rtAscii["UserSid"]?.GetValue<string>()));

                // B3. Loopback bootstrap security & error-path gates via real -EncodedCommand (H4, H5, M2, M3, M4)
                var evalOkScript = res["rtScriptEvalOk"]!.GetValue<string>();
                var redirectRes = await RunBootstrapEncodedAsync(evalOkScript, "redirect");
                Assert.Equal(1, redirectRes.ExitCode);
                AssertNoStdErrErrors(redirectRes.StdErr);
                Assert.Contains("unexpected HTTP 302", redirectRes.StdOut);

                var notFoundRes = await RunBootstrapEncodedAsync(evalOkScript, "missing-404");
                Assert.Equal(1, notFoundRes.ExitCode);
                AssertNoStdErrErrors(notFoundRes.StdErr);
                Assert.Contains("unexpected HTTP 404", notFoundRes.StdOut);

                var serverErrRes = await RunBootstrapEncodedAsync(evalOkScript, "error500");
                Assert.Equal(1, serverErrRes.ExitCode);
                AssertNoStdErrErrors(serverErrRes.StdErr);
                Assert.Contains("unexpected HTTP 500", serverErrRes.StdOut);

                var dropRes = await RunBootstrapEncodedAsync(evalOkScript, "drop");
                Assert.Equal(1, dropRes.ExitCode);
                AssertNoStdErrErrors(dropRes.StdErr);
                Assert.Contains("Failed to download installer script:", dropRes.StdOut);

                var oversizedRes = await RunBootstrapEncodedAsync(evalOkScript, "oversized");
                Assert.Equal(1, oversizedRes.ExitCode);
                AssertNoStdErrErrors(oversizedRes.StdErr);
                Assert.Contains("exceeded 524288 bytes", oversizedRes.StdOut);

                var emptyRes = await RunBootstrapEncodedAsync(evalOkScript, "empty");
                Assert.Equal(1, emptyRes.ExitCode);
                AssertNoStdErrErrors(emptyRes.StdErr);
                Assert.Contains("Downloaded empty installer script.", emptyRes.StdOut);

                var mismatchRes = await RunBootstrapEncodedAsync(evalOkScript, "mismatch");
                Assert.Equal(1, mismatchRes.ExitCode);
                AssertNoStdErrErrors(mismatchRes.StdErr);
                Assert.Contains("does not match the script you started", mismatchRes.StdOut);

                // M4: Failing bootstrap with -LogPipe streams ERROR: line over the named pipe.
                var mismatchPipeRes = await RunBootstrapEncodedAsync(res["rtScriptMismatchPipe"]!.GetValue<string>(), "mismatch", pipeName: res["testErrPipeName"]!.GetValue<string>());
                Assert.Equal(1, mismatchPipeRes.ExitCode);
                AssertNoStdErrErrors(mismatchPipeRes.StdErr);
                Assert.Contains("ERROR: Downloaded main/install.ps1 does not match", mismatchPipeRes.PipeOut);

                // H2 + L1: Pipe owner mismatch and unlistened pipe fail closed with exit code 2 before downloading.
                var wrongOwnerRes = await RunBootstrapEncodedAsync(res["rtScriptWrongOwner"]!.GetValue<string>(), "ok", pipeName: res["testWrongOwnerPipeName"]!.GetValue<string>());
                Assert.Equal(2, wrongOwnerRes.ExitCode);
                Assert.Equal("", wrongOwnerRes.PipeOut);

                var unlistenedRes = await RunBootstrapEncodedAsync(res["rtScriptUnlistenedPipe"]!.GetValue<string>(), "ok");
                Assert.Equal(2, unlistenedRes.ExitCode);

                // M1: Real closed-pipe test verifying __WriteVmlabPipeLine flips PipeBroken=$true without throwing on subsequent writes.
                if (File.Exists(pipeBreakFile)) File.Delete(pipeBreakFile);
                if (File.Exists(pipeClosedSignal)) File.Delete(pipeClosedSignal);
                var pipeBreakRes = await RunBootstrapEncodedAsync(res["rtScriptPipeBreak"]!.GetValue<string>(), "pipe-break", pipeName: res["testBreakPipeName"]!.GetValue<string>(), closeAfterFirstLine: true, closedSignalPath: pipeClosedSignal);
                Assert.Equal(1, pipeBreakRes.ExitCode);
                AssertNoStdErrErrors(pipeBreakRes.StdErr);
                Assert.Equal("FIRST_LINE_BEFORE_CLOSE", pipeBreakRes.PipeOut);
                var pipeBreakObj = JsonNode.Parse(File.ReadAllText(pipeBreakFile))!.AsObject();
                Assert.True(pipeBreakObj["PipeBroken"]!.GetValue<bool>());

                var rebootBootRes = await RunBootstrapEncodedAsync(res["rtScriptReboot"]!.GetValue<string>(), "reboot");
                Assert.Equal(3010, rebootBootRes.ExitCode);
                AssertNoStdErrErrors(rebootBootRes.StdErr);

                var staleBootRes = await RunBootstrapEncodedAsync(res["rtScriptStale"]!.GetValue<string>(), "stale");
                Assert.Equal(1, staleBootRes.ExitCode);
                AssertNoStdErrErrors(staleBootRes.StdErr);
                Assert.Contains("not installed or updated to the expected release", staleBootRes.StdOut);

                // C. Relative -Image resolved before elevating; explicit -User preserved & bootstrap UserSid empty
                Assert.Contains(relIso, res["decodedC"]!.GetValue<string>());
                Assert.Contains(@"User = 'CORP\explicit'", res["decodedC"]!.GetValue<string>());
                Assert.Contains("$__vmlabBootstrap = @{ Elevated = $true; UserSid = ''; Outcome = ''; PipeBroken = $script:__pipeBroken }", res["decodedC"]!.GetValue<string>());

                // D. Non-admin -Version v0.5.0 upgrade exercises -SkipConfigCheck:$true without reading config.json
                Assert.Equal(0, res["dTrustCalls"]!.GetValue<int>());
                Assert.Equal(1, res["dElevCalls"]!.GetValue<int>());
                Assert.Equal($@"C:\Windows\System32;{Path.Combine(workRoot, "pfD", "vmlab")}", res["dPath"]!.GetValue<string>());

                // E. UAC cancellation (1223) gives friendly error; non-1223 Win32Exception (5, 1260) propagates exact message (M1, L2)
                Assert.Equal("Administrator permission is required to install vmlab.", res["uacDirectErr"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["uacDirectPath"]!.GetValue<string>());
                Assert.Equal("Administrator permission is required to install vmlab.", res["uacWrappedErr"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["uacWrappedPath"]!.GetValue<string>());
                Assert.Equal("Administrator permission is required to install vmlab.", res["uacCancelExErr"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["uacCancelExPath"]!.GetValue<string>());
                Assert.Contains("ERR5_ACCESS_DENIED", res["win32AccessDeniedErr"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["win32AccessDeniedPath"]!.GetValue<string>());
                Assert.Contains("ERR1260_POLICY_BLOCKED", res["win32BlockedErr"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["win32BlockedPath"]!.GetValue<string>());

                // F. Non-zero exit (42), stale-binary upgrade exit (1 with old vmlab.exe on disk), closed window (-1073741510), and reboot (3010)
                Assert.Contains("Elevated installer failed (exit code 42).", res["nonZeroErr"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["nonZeroPath"]!.GetValue<string>());
                Assert.Contains("Elevated installer failed (exit code 1): mock elevated root cause", res["staleUpgradeErr"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["staleUpgradePath"]!.GetValue<string>());
                Assert.Equal("Elevated installer was interrupted before installation finished.", res["closedWindowErr"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["closedWindowPath"]!.GetValue<string>());
                Assert.Contains("Could not connect to the elevated installer output stream", res["pipeConnectFailErr"]!.GetValue<string>());
                Assert.Contains("-Eval", res["pipeConnectFailErr"]!.GetValue<string>());
                Assert.Contains("also pass -User <DOMAIN\\name>", res["pipeConnectFailErr"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["pipeConnectFailPath"]!.GetValue<string>());
                // L1: Bare iex form gives scriptblock::Create syntax for -User; explicit -User omits the extra hint.
                Assert.Contains("scriptblock]::Create((irm", res["pipeConnectFailBareErr"]!.GetValue<string>());
                Assert.Contains("-User <DOMAIN\\name>", res["pipeConnectFailBareErr"]!.GetValue<string>());
                Assert.DoesNotContain("different administrator account", res["pipeConnectFailExplicitUserErr"]!.GetValue<string>());
                Assert.Equal(@"C:\Windows\System32", res["hvRebootPath"]!.GetValue<string>());
                Assert.Contains("Hyper-V enabled", res["hvRebootMsg"]!.GetValue<string>());
                Assert.Contains("After restarting", res["hvRebootMsg"]!.GetValue<string>());
                Assert.DoesNotContain("vmlab is ready", res["hvRebootMsg"]!.GetValue<string>());
            }
        }
        finally
        {
            cts.Cancel();
            tcp.Stop();
            try { await serverTask; } catch { }
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        }
    }

    [Fact]
    public void StartVmlabElevatedProcessStreamsPipeOutputAndHandlesNoConnectAndStartFailure()
    {
        // H3 + M2: Behavioral tests exercising install.ps1's real Start-VmlabElevatedProcess
        // PowerShell NamedPipeServerStream, async connect/exit loop, 200ms polling ReadLineAsync
        // relay, WaitForExit loop, and finally cleanup in both Windows PowerShell 5.1 and PowerShell 7.
        var workRoot = Path.Combine(Path.GetTempPath(), $"vmlab-pipe-srv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);
        try
        {
            var scriptEsc = ScriptPath.Replace("'", "''");
            var runner = Path.Combine(workRoot, "pipe-srv-test.ps1");
            File.WriteAllText(runner, $@"
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$raw = [IO.File]::ReadAllText('{scriptEsc}')
$ast = [Management.Automation.Language.Parser]::ParseInput($raw, [ref]$null, [ref]$null)
$fn = $ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Start-VmlabElevatedProcess' }}, $true)
# Patch only Verb=runas and UseShellExecute so the test runs a harmless non-elevated child
# while exercising 100% of the real pipe server, polling relay, and disposal logic.
$fnSrc = $fn.Extent.Text.Replace('$psi.UseShellExecute = $true', '$psi.UseShellExecute = $false').Replace('$psi.Verb = ''runas''', '# non-elevated test').Replace('$psi.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden', '$psi.CreateNoWindow = $true')
. ([scriptblock]::Create($fnSrc))

$script:relayed = [System.Collections.Generic.List[string]]::new()
$script:relayedWarnings = [System.Collections.Generic.List[string]]::new()
$script:throwOnHost = $false
function Write-Host {{ [CmdletBinding(PositionalBinding=$false)] param([Parameter(Position=0, ValueFromRemainingArguments=$true)]$m, [ConsoleColor]$ForegroundColor) if ($script:throwOnHost) {{ throw 'SIMULATED_CTRL_C' }}; $script:relayed.Add(($m -join ' ')) }}
function Write-Warning {{ param([Parameter(Position=0)]$Message) $script:relayedWarnings.Add([string]$Message) }}

# M3: Production always launches the elevated child in inbox Windows PowerShell 5.1.
$childExe = [IO.Path]::Combine([Environment]::GetFolderPath('System'), 'WindowsPowerShell', 'v1.0', 'powershell.exe')

# 1. Live streaming, Write-Warning routing (M4), ERROR: capture (M4), protected PipeSecurity with exact ACEs & ReadAttributes (H1, M2).
$pipe1 = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
$child1 = ""
`$rights = [IO.Pipes.PipeAccessRights]::WriteData -bor [IO.Pipes.PipeAccessRights]::ReadPermissions
`$c = New-Object System.IO.Pipes.NamedPipeClientStream ('.', '$pipe1', `$rights, [IO.Pipes.PipeOptions]::None, [Security.Principal.TokenImpersonationLevel]::Identification, [IO.HandleInheritability]::None)
`$c.Connect(5000)
`$aclExt = 'System.IO.Pipes.PipesAclExtensions' -as [type]
`$sec = if (`$null -ne `$aclExt) {{ `$aclExt::GetAccessControl(`$c) }} else {{ `$c.GetAccessControl() }}
`$owner = `$sec.GetOwner([Security.Principal.SecurityIdentifier]).Value
`$rules = @(`$sec.GetAccessRules(`$true, `$true, [Security.Principal.SecurityIdentifier]))
`$admRule = `$rules | Where-Object {{ `$_.IdentityReference.Value -eq 'S-1-5-32-544' }} | Select-Object -First 1
`$admHasReadAttr = (`$null -ne `$admRule) -and ((`$admRule.PipeAccessRights -band [IO.Pipes.PipeAccessRights]::ReadAttributes) -ne 0)
`$admHasReadData = (`$null -ne `$admRule) -and ((`$admRule.PipeAccessRights -band [IO.Pipes.PipeAccessRights]::ReadData) -ne 0)
`$sids = @(`$rules | ForEach-Object {{ `$_.IdentityReference.Value }})
`$w = New-Object IO.StreamWriter (`$c, (New-Object Text.UTF8Encoding `$false))
`$w.AutoFlush = `$true
`$w.WriteLine('OWNER:' + `$owner)
`$w.WriteLine('PROTECTED:' + `$sec.AreAccessRulesProtected)
`$w.WriteLine('RULE_COUNT:' + `$rules.Count)
`$w.WriteLine('ADM_READ_ATTR:' + `$admHasReadAttr)
`$w.WriteLine('ADM_READ_DATA:' + `$admHasReadData)
`$w.WriteLine('HAS_EVERYONE:' + (`$sids -contains 'S-1-1-0'))
`$w.WriteLine('STREAM_LINE_1')
`$w.WriteLine('WARNING: STREAM_WARN')
`$w.WriteLine('ERROR: STREAM_ERR_1')
`$w.WriteLine('ERROR: STREAM_ERR_2')
`$w.Dispose()
`$c.Dispose()
exit 0
""
$enc1 = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($child1))
$script:relayed.Clear()
$script:relayedWarnings.Clear()
$state1 = @{{ LastError = '' }}
$exit1 = Start-VmlabElevatedProcess -FilePath $childExe -ArgumentList @('-NoProfile', '-NonInteractive', '-EncodedCommand', $enc1) -LogPipe $pipe1 -State $state1
$lines1 = @($script:relayed)
$warns1 = @($script:relayedWarnings)
$meSidVal = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value

# 1b. H1 over-the-shoulder ACL regression: verify a client holding ONLY $admRights (no FullControl) can Connect, GetOwner, and WriteLine.
$otsPipe = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
$meSidObj = [Security.Principal.WindowsIdentity]::GetCurrent().User
$otsSec = New-Object System.IO.Pipes.PipeSecurity
$otsSec.SetOwner($meSidObj)
$otsSec.SetAccessRuleProtection($true, $false)
$otsRights = [IO.Pipes.PipeAccessRights]::WriteData -bor [IO.Pipes.PipeAccessRights]::ReadPermissions -bor [IO.Pipes.PipeAccessRights]::ReadAttributes -bor [IO.Pipes.PipeAccessRights]::Synchronize
$otsSec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule ($meSidObj, $otsRights, [Security.AccessControl.AccessControlType]::Allow)))
$aclType = 'System.IO.Pipes.NamedPipeServerStreamAcl' -as [type]
$otsSrv = if ($null -ne $aclType) {{
    $aclType::Create($otsPipe, [IO.Pipes.PipeDirection]::In, 1, [IO.Pipes.PipeTransmissionMode]::Byte, [IO.Pipes.PipeOptions]::Asynchronous, 4096, 4096, $otsSec)
}} else {{
    New-Object System.IO.Pipes.NamedPipeServerStream ($otsPipe, [IO.Pipes.PipeDirection]::In, 1, [IO.Pipes.PipeTransmissionMode]::Byte, [IO.Pipes.PipeOptions]::Asynchronous, 4096, 4096, $otsSec)
}}
$otsLine = ''
try {{
    $otsWait = $otsSrv.WaitForConnectionAsync()
    $otsChild = ""
`$rights = [IO.Pipes.PipeAccessRights]::WriteData -bor [IO.Pipes.PipeAccessRights]::ReadPermissions
`$c = New-Object System.IO.Pipes.NamedPipeClientStream ('.', '$otsPipe', `$rights, [IO.Pipes.PipeOptions]::None, [Security.Principal.TokenImpersonationLevel]::Identification, [IO.HandleInheritability]::None)
`$c.Connect(5000)
`$aclExt = 'System.IO.Pipes.PipesAclExtensions' -as [type]
`$s = if (`$null -ne `$aclExt) {{ `$aclExt::GetAccessControl(`$c) }} else {{ `$c.GetAccessControl() }}
`$o = `$s.GetOwner([Security.Principal.SecurityIdentifier]).Value
`$w = New-Object IO.StreamWriter (`$c, (New-Object Text.UTF8Encoding `$false))
`$w.AutoFlush = `$true
`$w.WriteLine('OTS_OK:' + `$o)
`$w.Dispose()
`$c.Dispose()
exit 0
""
    $otsEnc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($otsChild))
    $otsPsi = New-Object Diagnostics.ProcessStartInfo ($childExe)
    $otsPsi.Arguments = ""-NoProfile -NonInteractive -EncodedCommand $otsEnc""
    $otsPsi.UseShellExecute = $false
    $otsPsi.CreateNoWindow = $true
    $otsProc = [Diagnostics.Process]::Start($otsPsi)
    while (-not $otsWait.IsCompleted -and -not $otsProc.WaitForExit(100)) {{ }}
    if ($otsWait.Status -eq [Threading.Tasks.TaskStatus]::RanToCompletion) {{
        $otsReader = New-Object IO.StreamReader ($otsSrv, [Text.Encoding]::UTF8)
        try {{ $otsLine = $otsReader.ReadLine() }} finally {{ $otsReader.Dispose() }}
    }}
    $otsProc.WaitForExit()
    $otsExit = $otsProc.ExitCode
    $otsProc.Dispose()
}} finally {{
    $otsSrv.Dispose()
}}

# 2. Child exits immediately without connecting to the pipe (must not hang and must return child exit code).
$pipe2 = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
$enc2 = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes('exit 7'))
$script:relayed.Clear()
$exit2 = Start-VmlabElevatedProcess -FilePath $childExe -ArgumentList @('-NoProfile', '-NonInteractive', '-EncodedCommand', $enc2) -LogPipe $pipe2
$lines2 = @($script:relayed)

# 3. Process::Start failure disposes the pipe cleanly (verified by immediately rebinding the exact same pipe name).
$pipe3 = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
$startErr = try {{ $null = Start-VmlabElevatedProcess -FilePath 'C:\nonexistent-vmlab-probe-99999.exe' -ArgumentList @('-NoProfile') -LogPipe $pipe3; 'OK' }} catch {{ $_.Exception.Message }}
$rebindOk = $false
$probeSrv = $null
try {{
    $probeSrv = New-Object System.IO.Pipes.NamedPipeServerStream ($pipe3, [IO.Pipes.PipeDirection]::In, 1, [IO.Pipes.PipeTransmissionMode]::Byte, [IO.Pipes.PipeOptions]::Asynchronous, 4096, 4096)
    $rebindOk = $true
}} finally {{
    if ($null -ne $probeSrv) {{ $probeSrv.Dispose() }}
}}

# 4. H2: If caller interrupts while elevated child is still running, finally writes background notice to [Console]::Error.
$pipe4 = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
$child4 = ""
`$rights = [IO.Pipes.PipeAccessRights]::WriteData -bor [IO.Pipes.PipeAccessRights]::ReadPermissions
`$c = New-Object System.IO.Pipes.NamedPipeClientStream ('.', '$pipe4', `$rights, [IO.Pipes.PipeOptions]::None, [Security.Principal.TokenImpersonationLevel]::Identification, [IO.HandleInheritability]::None)
`$c.Connect(5000)
`$w = New-Object IO.StreamWriter (`$c, (New-Object Text.UTF8Encoding `$false))
`$w.AutoFlush = `$true
`$w.WriteLine('TRIGGER_INTERRUPT')
Start-Sleep -Milliseconds 1500
`$w.Dispose()
`$c.Dispose()
exit 0
""
$enc4 = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($child4))
$origErr = [Console]::Error
$errCapture = New-Object IO.StringWriter
[Console]::SetError($errCapture)
$script:throwOnHost = $true
try {{
    $null = Start-VmlabElevatedProcess -FilePath $childExe -ArgumentList @('-NoProfile', '-NonInteractive', '-EncodedCommand', $enc4) -LogPipe $pipe4
}} catch {{
    # Expected simulated interrupt
}} finally {{
    $script:throwOnHost = $false
    [Console]::SetError($origErr)
}}
$interruptNotice = $errCapture.ToString()

@{{
    meSidVal = $meSidVal
    exit1 = $exit1
    lines1 = $lines1
    warns1 = $warns1
    lastErr1 = $state1['LastError']
    otsExit = $otsExit
    otsLine = $otsLine
    exit2 = $exit2
    lines2Count = $lines2.Count
    startErr = $startErr
    rebindOk = $rebindOk
    interruptNotice = $interruptNotice
}} | ConvertTo-Json -Depth 4 -Compress
", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            foreach (var shell in AvailableShells())
            {
                var res = JsonNode.Parse(RunPsFile(shell, runner))!.AsObject();
                var meSidVal = res["meSidVal"]!.GetValue<string>();
                Assert.Equal(0, res["exit1"]!.GetValue<int>());
                Assert.Equal(new[] { "OWNER:" + meSidVal, "PROTECTED:True", "RULE_COUNT:3", "ADM_READ_ATTR:True", "ADM_READ_DATA:False", "HAS_EVERYONE:False", "STREAM_LINE_1", "ERROR: STREAM_ERR_1", "ERROR: STREAM_ERR_2" },
                    res["lines1"]!.AsArray().Select(n => n!.GetValue<string>()));
                Assert.Equal(new[] { "STREAM_WARN" }, res["warns1"]!.AsArray().Select(n => n!.GetValue<string>()));
                Assert.Equal("STREAM_ERR_1\nSTREAM_ERR_2", res["lastErr1"]!.GetValue<string>());
                Assert.Equal(0, res["otsExit"]!.GetValue<int>());
                Assert.Equal("OTS_OK:" + meSidVal, res["otsLine"]!.GetValue<string>());
                Assert.Equal(7, res["exit2"]!.GetValue<int>());
                Assert.Equal(0, res["lines2Count"]!.GetValue<int>());
                Assert.NotEqual("OK", res["startErr"]!.GetValue<string>());
                Assert.True(res["rebindOk"]!.GetValue<bool>());
                Assert.Contains("still finishing in the background", res["interruptNotice"]!.GetValue<string>());
            }
        }
        finally
        {
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        }
    }

    [Fact]
    public void InstallScriptRecognizesExitCode3010AcrossPowerShell51And7()
    {
        var workRoot = Path.Combine(Path.GetTempPath(), $"vmlab-3010-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);
        try
        {
            var stubExe = Path.Combine(workRoot, "stub-setup.exe");
            var stubCs = Path.Combine(workRoot, "StubSetup.cs");
            File.WriteAllText(stubCs, @"
using System;
class StubSetup {
    static int Main(string[] args) {
        Console.WriteLine(""Hyper-V isn't enabled. Enabling it now..."");
        Console.WriteLine(""Restart your PC, then run this setup again."");
        int code = 0;
        int.TryParse(Environment.GetEnvironmentVariable(""VMLAB_STUB_EXIT""), out code);
        return code;
    }
}");
            // Probe FrameworkArm64, Framework64, and Framework for csc.exe so tests work natively on both x64 and Arm64.
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var csc = new[] { "FrameworkArm64", "Framework64", "Framework" }
                .Select(f => Path.Combine(winDir, "Microsoft.NET", f, @"v4.0.30319\csc.exe"))
                .FirstOrDefault(File.Exists);
            Assert.False(string.IsNullOrEmpty(csc), "Could not locate inbox .NET Framework csc.exe");
            var cscPsi = new ProcessStartInfo(csc!, $"/nologo /t:exe /out:\"{stubExe}\" \"{stubCs}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using (var cp = Process.Start(cscPsi)!)
            {
                var cOut = cp.StandardOutput.ReadToEnd();
                var cErr = cp.StandardError.ReadToEnd();
                cp.WaitForExit();
                Assert.True(cp.ExitCode == 0, $"csc failed ({cp.ExitCode}): {cOut} {cErr}");
            }

            var stubHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(stubExe))).ToLowerInvariant();
            var scriptEsc = ScriptPath.Replace("'", "''");
            var stubEsc = stubExe.Replace("'", "''");
            var workEsc = workRoot.Replace("'", "''");

            var runner = Path.Combine(workRoot, "test-3010.ps1");
            File.WriteAllText(runner, $@"
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$raw = [IO.File]::ReadAllText('{scriptEsc}')
$ast = [Management.Automation.Language.Parser]::ParseInput($raw, [ref]$null, [ref]$null)

# 1. Direct unit tests for Test-VmlabSetupRebootRequired and Get-VmlabNextStepMessage -RebootRequired
foreach ($fn in 'Test-VmlabIsImageLessRelease', 'Test-VmlabSetupRebootRequired', 'Get-VmlabNextStepMessage') {{
    $def = $ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }}, $true)
    . ([scriptblock]::Create($def.Extent.Text))
}}

$u3010v07 = Test-VmlabSetupRebootRequired -ExitCode 3010 -HadVmmsBefore $false -SawLegacyDism3010 $false -Tag 'v0.7.0-rc1'
$u3010VmmsTrue = Test-VmlabSetupRebootRequired -ExitCode 3010 -HadVmmsBefore $true -SawLegacyDism3010 $false -Tag 'v0.7.0'
$uLegacyV05 = Test-VmlabSetupRebootRequired -ExitCode 1 -HadVmmsBefore $false -SawLegacyDism3010 $true -Tag 'v0.5.0'
$uLegacyV06 = Test-VmlabSetupRebootRequired -ExitCode 1 -HadVmmsBefore $false -SawLegacyDism3010 $true -Tag 'v0.6.0'
$uLegacyV07Rc1Err = try {{ $null = Test-VmlabSetupRebootRequired -ExitCode 1 -HadVmmsBefore $false -SawLegacyDism3010 $true -Tag 'v0.7.0-rc1'; 'OK' }} catch {{ $_.Exception.Message }}
$uLegacyV07Err = try {{ $null = Test-VmlabSetupRebootRequired -ExitCode 1 -HadVmmsBefore $false -SawLegacyDism3010 $true -Tag 'v0.7.0'; 'OK' }} catch {{ $_.Exception.Message }}
$uZeroNoVmms = Test-VmlabSetupRebootRequired -ExitCode 0 -HadVmmsBefore $false -SawLegacyDism3010 $false -Tag 'v0.6.0'
$uZeroOk = Test-VmlabSetupRebootRequired -ExitCode 0 -HadVmmsBefore $true -SawLegacyDism3010 $false -Tag 'v0.7.0'
$uFailErr = try {{ $null = Test-VmlabSetupRebootRequired -ExitCode 42 -HadVmmsBefore $true -SawLegacyDism3010 $false -Tag 'v0.7.0'; 'OK' }} catch {{ $_.Exception.Message }}
$rebootMsgUnit = Get-VmlabNextStepMessage -Installed $false -RebootRequired -RerunCommand 'irm https://example/install.ps1 | iex'

# 2. End-to-end install.ps1 execution when vmlab setup exits 3010 (both direct admin and elevated bootstrap)
function Patch-Fn([string]$src, [string]$name, [string]$newBody) {{
    $pAst = [Management.Automation.Language.Parser]::ParseInput($src, [ref]$null, [ref]$null)
    $f = $pAst.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $name }}, $true)
    return $src.Substring(0, $f.Extent.StartOffset) + $newBody + $src.Substring($f.Extent.EndOffset)
}}

$script:hostLog = [System.Collections.Generic.List[string]]::new()
$script:lastTempDir = ''
$script:mockDataDir = Join-Path '{workEsc}' 'pd\vmlab'
$patched = $raw
foreach ($p in @(
    @{{ Name = 'Test-VmlabIsAdmin'; Body = 'function Test-VmlabIsAdmin {{ return $true }}' }},
    @{{ Name = 'Test-VmlabHyperVServicePresent'; Body = 'function Test-VmlabHyperVServicePresent {{ return $false }}' }},
    @{{ Name = 'Assert-VmlabDataDirTrusted'; Body = 'function Assert-VmlabDataDirTrusted {{ param([string]$DataDir) return $false }}' }},
    @{{ Name = 'Get-VmlabDataDir'; Body = 'function Get-VmlabDataDir {{ return ''{workEsc}\pd\vmlab'' }}' }},
    @{{ Name = 'Assert-VmlabSignature'; Body = 'function Assert-VmlabSignature {{ param([string]$FilePath, [switch]$AllowUnsigned) }}' }},
    @{{ Name = 'New-VmlabStagingDir'; Body = 'function New-VmlabStagingDir {{ $d = Join-Path ''{workEsc}'' (''stg-'' + [guid]::NewGuid().ToString(''N'')); [void][IO.Directory]::CreateDirectory($d); $script:lastTempDir = $d; return $d }}' }},
    @{{ Name = 'Invoke-VmlabDownload'; Body = 'function Invoke-VmlabDownload {{ param([string]$Url, [string]$OutFile, [switch]$AsString, [string]$Repo, [string]$Tag, [string]$AssetName) if ($AsString) {{ return ""{stubHash}  vmlab-x64.exe`n{stubHash}  vmlab-arm64.exe`n"" }}; [IO.File]::Copy(''{stubEsc}'', $OutFile, $true) }}' }}
)) {{
    $patched = Patch-Fn $patched $p.Name $p.Body
}}
function Write-Host {{ [CmdletBinding(PositionalBinding=$false)] param([Parameter(Position=0, ValueFromRemainingArguments=$true)]$m, [ConsoleColor]$ForegroundColor) $script:hostLog.Add(($m -join ' ')) }}

$origPf = $env:ProgramW6432
$origPath = $env:PATH
try {{
    $env:ProgramW6432 = Join-Path '{workEsc}' 'pf-direct'
    $env:PATH = 'C:\Windows\System32'
    $env:VMLAB_STUB_EXIT = '3010'
    $global:LASTEXITCODE = 0
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    & ([scriptblock]::Create($patched)) -Version 'v0.7.0-rc1'
    $directLastExit = $global:LASTEXITCODE
    $directPath = $env:PATH
    $directTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $directMsg = ($script:hostLog -join ""`n"")

    # M3: Direct -File invocation of install.ps1 exits process with 3010 on Hyper-V reboot.
    $directFilePs1 = Join-Path '{workEsc}' 'patched-install.ps1'
    [IO.File]::WriteAllText($directFilePs1, $patched, (New-Object Text.UTF8Encoding $true))
    $env:ProgramW6432 = Join-Path '{workEsc}' 'pf-file'
    $env:VMLAB_STUB_EXIT = '3010'
    $curShell = (Get-Process -Id $PID).Path
    $fPsi = New-Object Diagnostics.ProcessStartInfo $curShell
    $fPsi.UseShellExecute = $false
    $fPsi.CreateNoWindow = $true
    $fPsi.RedirectStandardOutput = $true
    $fPsi.RedirectStandardError = $true
    $fPsi.Arguments = ""-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `""$directFilePs1`"" -Version v0.7.0-rc1""
    $fProc = [Diagnostics.Process]::Start($fPsi)
    $fileOut = $fProc.StandardOutput.ReadToEnd()
    $null = $fProc.StandardError.ReadToEnd()
    $null = $fProc.WaitForExit(30000)
    $fileExitCode = $fProc.ExitCode
    $fProc.Dispose()

    $env:ProgramW6432 = Join-Path '{workEsc}' 'pf-boot'
    $env:PATH = 'C:\Windows\System32'
    $env:VMLAB_STUB_EXIT = '3010'
    $script:hostLog.Clear()
    $script:lastTempDir = ''
    $__vmlabBootstrap = @{{ Elevated = $true; UserSid = ''; Outcome = '' }}
    try {{
        & ([scriptblock]::Create($patched)) -Version 'v0.7.0-rc1'
        $bootOutcome = [string]$__vmlabBootstrap['Outcome']
    }} finally {{
        $__vmlabBootstrap = $null
    }}
    $bootTempGone = -not (Test-Path -LiteralPath $script:lastTempDir)
    $bootPath = $env:PATH
}} finally {{
    $env:ProgramW6432 = $origPf
    $env:PATH = $origPath
    $env:VMLAB_STUB_EXIT = $null
}}

@{{
    u3010v07 = $u3010v07
    u3010VmmsTrue = $u3010VmmsTrue
    uLegacyV05 = $uLegacyV05
    uLegacyV06 = $uLegacyV06
    uLegacyV07Rc1Err = $uLegacyV07Rc1Err
    uLegacyV07Err = $uLegacyV07Err
    uZeroNoVmms = $uZeroNoVmms
    uZeroOk = $uZeroOk
    uFailErr = $uFailErr
    rebootMsgUnit = $rebootMsgUnit
    directLastExit = $directLastExit
    directPath = $directPath
    directTempGone = $directTempGone
    directMsg = $directMsg
    fileExitCode = $fileExitCode
    fileOut = $fileOut
    bootOutcome = $bootOutcome
    bootTempGone = $bootTempGone
    bootPath = $bootPath
}} | ConvertTo-Json -Compress
", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var shells = AvailableShells();
            foreach (var shell in shells)
            {
                var res = JsonNode.Parse(RunPsFile(shell, runner))!.AsObject();
                Assert.True(res["u3010v07"]!.GetValue<bool>());
                Assert.True(res["u3010VmmsTrue"]!.GetValue<bool>());
                Assert.True(res["uLegacyV05"]!.GetValue<bool>());
                Assert.True(res["uLegacyV06"]!.GetValue<bool>());
                Assert.Contains("exit code 1", res["uLegacyV07Rc1Err"]!.GetValue<string>());
                Assert.Contains("exit code 1", res["uLegacyV07Err"]!.GetValue<string>());
                Assert.True(res["uZeroNoVmms"]!.GetValue<bool>());
                Assert.False(res["uZeroOk"]!.GetValue<bool>());
                Assert.Contains("exit code 42", res["uFailErr"]!.GetValue<string>());
                Assert.Contains("Hyper-V enabled", res["rebootMsgUnit"]!.GetValue<string>());
                Assert.Contains("After restarting", res["rebootMsgUnit"]!.GetValue<string>());

                Assert.Equal(3010, res["directLastExit"]!.GetValue<int>());
                Assert.Equal(@"C:\Windows\System32", res["directPath"]!.GetValue<string>());
                Assert.True(res["directTempGone"]!.GetValue<bool>());
                Assert.Contains("Hyper-V enabled", res["directMsg"]!.GetValue<string>());
                Assert.Contains("After restarting", res["directMsg"]!.GetValue<string>());
                Assert.DoesNotContain("vmlab is ready", res["directMsg"]!.GetValue<string>());

                Assert.Equal(3010, res["fileExitCode"]!.GetValue<int>());
                Assert.Contains("Hyper-V enabled", res["fileOut"]!.GetValue<string>());

                Assert.Equal("reboot", res["bootOutcome"]!.GetValue<string>());
                Assert.True(res["bootTempGone"]!.GetValue<bool>());
                Assert.Equal(@"C:\Windows\System32", res["bootPath"]!.GetValue<string>());
            }
        }
        finally
        {
            if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
        }
    }
}
