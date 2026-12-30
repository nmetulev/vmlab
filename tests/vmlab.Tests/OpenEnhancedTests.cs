using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Xunit;

namespace Vmlab.Tests;

public class OpenEnhancedTests
{
    static readonly string ScriptsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "scripts"));

    static string RunPs(string script)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(30_000), "PowerShell test script timed out");
        var stdout = outTask.GetAwaiter().GetResult().Trim();
        var stderr = errTask.GetAwaiter().GetResult().Trim();
        Assert.True(p.ExitCode == 0, $"PowerShell exited {p.ExitCode}: {stderr}\n{stdout}");
        return stdout;
    }

    [Fact]
    public void ParseOpenArgsHandlesDefaultEnhancedAndErrors()
    {
        var basic = Cli.ParseOpenArgs(["open", "demo"]);
        Assert.Equal("demo", basic.Vm);
        Assert.False(basic.Enhanced);

        var after = Cli.ParseOpenArgs(["open", "demo", "--enhanced"]);
        var before = Cli.ParseOpenArgs(["open", "--enhanced", "demo"]);
        Assert.Equal(after, before);
        Assert.Equal("demo", after.Vm);
        Assert.True(after.Enhanced);

        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseOpenArgs(["open"])).Message);
        Assert.Contains("usage:", Assert.Throws<ArgumentException>(() => Cli.ParseOpenArgs(["open", "--enhanced"])).Message);
        Assert.Contains("--bogus", Assert.Throws<ArgumentException>(() => Cli.ParseOpenArgs(["open", "demo", "--bogus"])).Message);
        Assert.Contains("extra", Assert.Throws<ArgumentException>(() => Cli.ParseOpenArgs(["open", "demo", "extra"])).Message);
    }

    [Fact]
    public async Task RunOpenDispatchesBasicAndEnhancedRequestsCorrectly()
    {
        // Default Basic Session keeps existing request shape and skips vmconnect config writes.
        {
            JsonObject? sent = null;
            Guid? configuredId = null;
            string? launchedVm = null;
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int code = await Cli.RunOpen(
                ["open", "demo"],
                stdout, stderr,
                isHyperVAuthorized: () => true,
                call: (req, _) => { sent = req; return Task.FromResult(new JsonObject { ["ok"] = true }); },
                configureVmConnect: id => configuredId = id,
                launchVmConnect: vm => launchedVm = vm);

            Assert.Equal(0, code);
            Assert.NotNull(sent);
            Assert.Equal("console", sent!["verb"]?.GetValue<string>());
            Assert.Equal("demo", sent["name"]?.GetValue<string>());
            Assert.Null(sent["enhanced"]);
            Assert.Null(configuredId);
            Assert.Equal("demo", launchedVm);
            Assert.Contains("signed in as 'vmlab'", stdout.ToString());
            Assert.Equal("", stderr.ToString());
        }

        // Enhanced Session sends enhanced=true, configures vmconnect audio for vmId, and displays credentials.
        {
            var expectedGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
            JsonObject? sent = null;
            Guid? configuredId = null;
            string? launchedVm = null;
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int code = await Cli.RunOpen(
                ["open", "demo", "--enhanced"],
                stdout, stderr,
                isHyperVAuthorized: () => true,
                call: (req, _) =>
                {
                    sent = req;
                    return Task.FromResult(new JsonObject
                    {
                        ["ok"] = true,
                        ["enhanced"] = true,
                        ["user"] = "vmlab",
                        ["password"] = "Ab3k-Xm7p-Qr9w-Tz2n",
                        ["vmId"] = expectedGuid.ToString("D"),
                    });
                },
                configureVmConnect: id => configuredId = id,
                launchVmConnect: vm => launchedVm = vm);

            Assert.Equal(0, code);
            Assert.True(sent!["enhanced"]?.GetValue<bool>());
            Assert.Equal(expectedGuid, configuredId);
            Assert.Equal("demo", launchedVm);
            var text = stdout.ToString();
            Assert.Contains("Enhanced Session Mode", text);
            Assert.Contains("User:     vmlab", text);
            Assert.Contains("Password: Ab3k-Xm7p-Qr9w-Tz2n", text);
            Assert.Contains("vmlab open demo", text);
            Assert.Equal("", stderr.ToString());
        }

        // Legacy single-account image prints guidance instead of a blank password.
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int code = await Cli.RunOpen(
                ["open", "--enhanced", "legacy-vm"],
                stdout, stderr,
                isHyperVAuthorized: () => true,
                call: (_, _) => Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["enhanced"] = true,
                    ["user"] = "vmlab",
                    ["legacyImage"] = true,
                    ["vmId"] = Guid.NewGuid().ToString("D"),
                }),
                configureVmConnect: _ => { },
                launchVmConnect: _ => { });

            Assert.Equal(0, code);
            Assert.Contains("legacy single-account image", stdout.ToString());
            Assert.DoesNotContain("Password:", stdout.ToString());
        }

        // Config write failure warns on stderr without blocking vmconnect launch.
        {
            string? launchedVm = null;
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int code = await Cli.RunOpen(
                ["open", "demo", "--enhanced"],
                stdout, stderr,
                isHyperVAuthorized: () => true,
                call: (_, _) => Task.FromResult(new JsonObject
                {
                    ["ok"] = true,
                    ["enhanced"] = true,
                    ["user"] = "vmlab",
                    ["password"] = "Ab3k-Xm7p-Qr9w-Tz2n",
                    ["vmId"] = Guid.NewGuid().ToString("D"),
                }),
                configureVmConnect: _ => throw new IOException("disk full"),
                launchVmConnect: vm => launchedVm = vm);

            Assert.Equal(0, code);
            Assert.Equal("demo", launchedVm);
            Assert.Contains("could not pre-configure vmconnect audio settings", stderr.ToString());
        }

        // Missing Hyper-V access fails before calling the service.
        {
            bool called = false;
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Cli.RunOpen(
                    ["open", "demo", "--enhanced"],
                    isHyperVAuthorized: () => false,
                    call: (_, _) => { called = true; return Task.FromResult(new JsonObject { ["ok"] = true }); }));
            Assert.False(called);
            Assert.Contains("Hyper-V Administrators", ex.Message);
        }
    }

    [Fact]
    public void VmConnectAudioConfigCreatesMergesAndRecoversXml()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-vmc-cfg-").FullName;
        try
        {
            var vmId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
            var cfgPath = Cli.VmConnectConfigPath(vmId, dir);

            // 1. Creates new file with both playback and microphone redirection enabled.
            Cli.EnsureVmConnectEnhancedAudioConfig(vmId, dir);
            Assert.True(File.Exists(cfgPath));
            var doc1 = XDocument.Load(cfgPath);
            var group1 = doc1.Root!.Element("Microsoft.Virtualization.Client.RdpOptions")!;
            var playback1 = group1.Elements("setting").Single(e => (string?)e.Attribute("name") == "AudioPlaybackRedirectionMode");
            var capture1 = group1.Elements("setting").Single(e => (string?)e.Attribute("name") == "AudioCaptureRedirectionMode");
            Assert.Equal("Microsoft.Virtualization.Client.RdpOptions+AudioPlaybackRedirectionType", (string?)playback1.Attribute("type"));
            Assert.Equal("AUDIO_MODE_REDIRECT", playback1.Element("value")!.Value);
            Assert.Equal("System.Boolean", (string?)capture1.Attribute("type"));
            Assert.Equal("True", capture1.Element("value")!.Value);
            Assert.Null(group1.Elements("setting").FirstOrDefault(e => (string?)e.Attribute("name") == "SaveButtonChecked"));

            // 2. Preserves user's display, save, and consent settings while updating audio settings.
            File.WriteAllText(cfgPath, """
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <Microsoft.Virtualization.Client.RdpOptions>
                    <setting name="DesktopSize" type="System.Drawing.Size">
                      <value>1920, 1080</value>
                    </setting>
                    <setting name="SaveButtonChecked" type="System.Boolean">
                      <value>True</value>
                    </setting>
                    <setting name="RedirectionConsentVersion" type="System.Int32">
                      <value>1</value>
                    </setting>
                    <setting name="AudioPlaybackRedirectionMode" type="Microsoft.Virtualization.Client.RdpOptions+AudioPlaybackRedirectionType">
                      <value>AUDIO_MODE_NONE</value>
                    </setting>
                    <setting name="AudioCaptureRedirectionMode" type="System.Boolean">
                      <value>False</value>
                    </setting>
                  </Microsoft.Virtualization.Client.RdpOptions>
                </configuration>
                """);

            Cli.EnsureVmConnectEnhancedAudioConfig(vmId, dir);
            var doc2 = XDocument.Load(cfgPath);
            var group2 = doc2.Root!.Element("Microsoft.Virtualization.Client.RdpOptions")!;
            Assert.Equal("1920, 1080", group2.Elements("setting").Single(e => (string?)e.Attribute("name") == "DesktopSize").Element("value")!.Value);
            Assert.Equal("True", group2.Elements("setting").Single(e => (string?)e.Attribute("name") == "SaveButtonChecked").Element("value")!.Value);
            Assert.Equal("1", group2.Elements("setting").Single(e => (string?)e.Attribute("name") == "RedirectionConsentVersion").Element("value")!.Value);
            Assert.Equal("AUDIO_MODE_REDIRECT", group2.Elements("setting").Single(e => (string?)e.Attribute("name") == "AudioPlaybackRedirectionMode").Element("value")!.Value);
            Assert.Equal("True", group2.Elements("setting").Single(e => (string?)e.Attribute("name") == "AudioCaptureRedirectionMode").Element("value")!.Value);

            // 3. Recovers cleanly from malformed XML.
            File.WriteAllText(cfgPath, "<not-valid-xml");
            Cli.EnsureVmConnectEnhancedAudioConfig(vmId, dir);
            var doc3 = XDocument.Load(cfgPath);
            var group3 = doc3.Root!.Element("Microsoft.Virtualization.Client.RdpOptions")!;
            Assert.Equal("True", group3.Elements("setting").Single(e => (string?)e.Attribute("name") == "AudioCaptureRedirectionMode").Element("value")!.Value);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void RequestLogNeverIncludesSessionPassword()
    {
        const string secret = "Ab3k-Xm7p-Qr9w-Tz2n";
        var req = new JsonObject { ["verb"] = "console", ["name"] = "demo", ["enhanced"] = true };
        var res = new JsonObject
        {
            ["ok"] = true,
            ["enhanced"] = true,
            ["user"] = "vmlab",
            ["password"] = secret,
            ["vmId"] = Guid.NewGuid().ToString("D"),
        };

        var line = PipeServer.FormatRequestLog(@"PC\user", req, res, 1.25, callerLeft: false);
        Assert.Contains("console --enhanced", line);
        Assert.Contains("demo", line);
        Assert.Contains("ok=true", line);
        Assert.DoesNotContain(secret, line);
    }

    [Fact]
    public void HelpOpenDocumentsEnhancedFlag()
    {
        var help = Help.ForCommand("open");
        Assert.NotNull(help);
        Assert.Contains("--enhanced", help);
        Assert.Contains("Enhanced Session Mode", help);
        Assert.Contains("Basic Session", help);
    }

    [Fact]
    public void CoreSessionPasswordAndEnhancedConsoleDispatchBehaveCorrectly()
    {
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-esm-core-").FullName;
        try
        {
            var rModern = Path.Combine(dir, "modern.json");
            var rLegacy = Path.Combine(dir, "legacy.json");
            var rMissingTs = Path.Combine(dir, "missing-ts.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Assert-VmRunning','Test-UserVmlabVm','Test-Owner','Done','Progress','New-VmlabSessionPassword','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }

                # 1) Password format, complexity, unambiguous alphabet, and uniqueness
                $p1 = New-VmlabSessionPassword
                $p2 = New-VmlabSessionPassword
                if ($p1 -cnotmatch '^[A-HJ-NP-Za-hj-np-z2-9]{4}(-[A-HJ-NP-Za-hj-np-z2-9]{4}){3}$') { throw "bad password format: $p1" }
                if ($p1 -cnotmatch '[A-Z]' -or $p1 -cnotmatch '[a-z]' -or $p1 -cnotmatch '[2-9]') { throw "missing complexity class: $p1" }
                if ($p1 -ceq $p2) { throw "duplicate passwords generated" }

                # 2) Mocked Invoke-Request -Verb console -Enhanced true (modern vs legacy vs missing TermService)
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $vmGuid = [guid]'12345678-1234-1234-1234-123456789abc'
                $script:vmObj = [pscustomobject]@{ Id = $vmGuid; Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(2) }
                $script:hostEnhanced = $false
                $script:setHostCalls = 0
                $script:adminUserVal = 'vmlab-admin'
                $script:lastGuestArgs = $null

                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Progress([string]$m) { }
                function Admin-User($n) { $script:adminUserVal }
                function Get-VM { param([string]$Name, $ErrorAction) if (-not $Name -or $Name -eq 'vm1') { $script:vmObj } }
                function Get-VMHost { [CmdletBinding()] param() [pscustomobject]@{ EnableEnhancedSessionMode = $script:hostEnhanced } }
                function Set-VMHost { [CmdletBinding()] param([bool]$EnableEnhancedSessionMode) $script:setHostCalls++; $script:hostEnhanced = $EnableEnhancedSessionMode }
                function Invoke-Vm {
                  param([scriptblock]$ScriptBlock, [object[]]$ArgumentList, [switch]$AllowRetry)
                  $script:lastGuestArgs = $ArgumentList
                  if ($script:runGuestBlock) {
                    & $ScriptBlock @ArgumentList
                  }
                }
                function Get-Service {
                  [CmdletBinding()]
                  param([string]$Name)
                  if ($script:mockServices.ContainsKey($Name)) { return $script:mockServices[$Name] }
                  return $null
                }

                # Modern image: enables host ESM and returns vmId + per-VM password
                $script:runGuestBlock = $false
                $script:mockServices = @{}
                Invoke-Request -Verb 'console' -Name 'vm1' -Enhanced 'true' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rModern}}'
                $modernPwArg = $script:lastGuestArgs[0]
                $modernLegacyArg = $script:lastGuestArgs[1]

                # Legacy image: host ESM already true (no second Set-VMHost), no password rotated
                $script:adminUserVal = 'vmlab'
                Invoke-Request -Verb 'console' -Name 'vm1' -Enhanced 'true' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rLegacy}}'
                $legacyPwArg = $script:lastGuestArgs[0]
                $legacyFlagArg = $script:lastGuestArgs[1]

                # Missing TermService inside the real guest ScriptBlock fails cleanly
                $script:adminUserVal = 'vmlab-admin'
                $script:runGuestBlock = $true
                $script:mockServices = @{}
                Invoke-Request -Verb 'console' -Name 'vm1' -Enhanced 'true' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rMissingTs}}'

                "setHost=$($script:setHostCalls);hostOn=$($script:hostEnhanced);modernPwLen=$($modernPwArg.Length);modernLegacy=$modernLegacyArg;legacyPwNull=$($null -eq $legacyPwArg);legacyFlag=$legacyFlagArg"
                """;

            Assert.Equal("setHost=1;hostOn=True;modernPwLen=19;modernLegacy=False;legacyPwNull=True;legacyFlag=True", RunPs(code));

            var jModern = JsonNode.Parse(File.ReadAllText(rModern))!.AsObject();
            Assert.True(jModern["ok"]!.GetValue<bool>());
            Assert.True(jModern["enhanced"]!.GetValue<bool>());
            Assert.Equal("vmlab", jModern["user"]!.GetValue<string>());
            Assert.Equal("12345678-1234-1234-1234-123456789abc", jModern["vmId"]!.GetValue<string>());
            Assert.Equal(19, jModern["password"]!.GetValue<string>().Length);
            Assert.Null(jModern["legacyImage"]);

            var jLegacy = JsonNode.Parse(File.ReadAllText(rLegacy))!.AsObject();
            Assert.True(jLegacy["ok"]!.GetValue<bool>());
            Assert.True(jLegacy["legacyImage"]!.GetValue<bool>());
            Assert.Null(jLegacy["password"]);

            var jMissing = JsonNode.Parse(File.ReadAllText(rMissingTs))!.AsObject();
            Assert.False(jMissing["ok"]!.GetValue<bool>());
            Assert.Contains("TermService", jMissing["error"]!.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
