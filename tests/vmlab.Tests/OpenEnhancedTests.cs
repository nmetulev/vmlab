using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace Vmlab.Tests;

public class OpenEnhancedTests
{
    static string Esc(string path) => path.Replace("'", "''");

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
    public async Task RunOpenDispatchesBasicEnhancedAndEdgeCasesCorrectly()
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
            Assert.Contains("Enhanced Session Mode (audio and microphone enabled).", text);
            Assert.Contains("User:     vmlab", text);
            Assert.Contains("Password: Ab3k-Xm7p-Qr9w-Tz2n", text);
            Assert.Contains("vmlab open demo", text);
            Assert.Equal("", stderr.ToString());
        }

        // Legacy single-account image prints Administrator terminal guidance instead of a blank password.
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
            var text = stdout.ToString();
            Assert.Contains("legacy single-account image", text);
            Assert.Contains("(from an Administrator terminal)", text);
            Assert.DoesNotContain("Password:", text);
        }

        // Config write failure warns with exact Remote audio menu path, omits "(audio and microphone enabled)", and still launches vmconnect.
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
            Assert.Contains("Show Options > Local Resources > Remote audio > Settings...", stderr.ToString());
            Assert.Contains("Opened demo in Enhanced Session Mode.", stdout.ToString());
            Assert.DoesNotContain("(audio and microphone enabled)", stdout.ToString());
        }

        // Missing, invalid, or Guid.Empty vmId skips configureVmConnect and omits "(audio and microphone enabled)".
        foreach (var badVmId in new string?[] { null, "", "not-a-guid", Guid.Empty.ToString("D") })
        {
            bool configured = false;
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var payload = new JsonObject
            {
                ["ok"] = true,
                ["enhanced"] = true,
                ["user"] = "vmlab",
                ["password"] = "Ab3k-Xm7p-Qr9w-Tz2n",
            };
            if (badVmId is not null) payload["vmId"] = badVmId;

            int code = await Cli.RunOpen(
                ["open", "demo", "--enhanced"],
                stdout, stderr,
                isHyperVAuthorized: () => true,
                call: (_, _) => Task.FromResult(payload),
                configureVmConnect: _ => configured = true,
                launchVmConnect: _ => { });

            Assert.Equal(0, code);
            Assert.False(configured);
            Assert.DoesNotContain("(audio and microphone enabled)", stdout.ToString());
            Assert.Equal("", stderr.ToString());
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

        // Missing vmconnect.exe fails before calling the service with actionable DISM guidance.
        {
            bool called = false;
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Cli.RunOpen(
                    ["open", "demo", "--enhanced"],
                    isHyperVAuthorized: () => true,
                    call: (_, _) => { called = true; return Task.FromResult(new JsonObject { ["ok"] = true }); },
                    vmConnectExists: _ => false));
            Assert.False(called);
            Assert.Contains("vmconnect.exe", ex.Message);
            Assert.Contains("Microsoft-Hyper-V-Management-Clients", ex.Message);
        }

        // Failed service response propagates without configuring or launching vmconnect.
        {
            bool configured = false, launched = false;
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Cli.RunOpen(
                    ["open", "demo", "--enhanced"],
                    isHyperVAuthorized: () => true,
                    call: (_, _) => Task.FromResult(new JsonObject { ["ok"] = false, ["error"] = "no VM named demo" }),
                    configureVmConnect: _ => configured = true,
                    launchVmConnect: _ => launched = true));
            Assert.Contains("no VM named demo", ex.Message);
            Assert.False(configured);
            Assert.False(launched);
        }

        // Throwing launchVmConnect propagates cleanly without printing success output.
        {
            using var stdout = new StringWriter();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Cli.RunOpen(
                    ["open", "demo", "--enhanced"],
                    stdout: stdout,
                    isHyperVAuthorized: () => true,
                    call: (_, _) => Task.FromResult(new JsonObject
                    {
                        ["ok"] = true,
                        ["enhanced"] = true,
                        ["user"] = "vmlab",
                        ["password"] = "Ab3k-Xm7p-Qr9w-Tz2n",
                        ["vmId"] = Guid.NewGuid().ToString("D"),
                    }),
                    configureVmConnect: _ => { },
                    launchVmConnect: _ => throw new InvalidOperationException("spawn failed")));
            Assert.Equal("", stdout.ToString());
        }
    }

    [Fact]
    public void FormatOpenOutputSanitizesControlAnsiAndBidiSequences()
    {
        var dirty = new JsonObject
        {
            ["user"] = "vmlab\x1b[31m\r\n\u202Eevil",
            ["password"] = "Ab3k\x1b[2J-Xm7p\r\n-Qr9w\u202E-Tz2n",
        };
        var formatted = Cli.FormatOpenOutput("demo", enhanced: true, dirty, audioConfigured: true);
        Assert.DoesNotContain("\x1b", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", formatted, StringComparison.Ordinal);
        Assert.Contains("User:     vmlab evil", formatted, StringComparison.Ordinal);
        Assert.Contains("Password: Ab3k-Xm7p -Qr9w-Tz2n", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void VmConnectAudioConfigCreatesMergesHandlesEdgeCasesAndRejectsJunctions()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-vmc-cfg-").FullName;
        var outside = Directory.CreateTempSubdirectory("vmlab-vmc-outside-").FullName;
        try
        {
            var vmId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
            var cfgPath = Cli.VmConnectConfigPath(vmId, dir);
            var cfgDir = Path.GetDirectoryName(cfgPath)!;

            // 1. Blank appDataDir throws InvalidOperationException.
            Assert.Throws<InvalidOperationException>(() => Cli.EnsureVmConnectEnhancedAudioConfig(vmId, "   "));

            // 2. Creates new file with both playback and microphone redirection enabled and leaves zero .tmp files.
            Cli.EnsureVmConnectEnhancedAudioConfig(vmId, dir);
            Assert.True(File.Exists(cfgPath));
            Assert.Empty(Directory.GetFiles(cfgDir, "*.tmp"));
            var doc1 = XDocument.Load(cfgPath);
            var group1 = doc1.Root!.Element("Microsoft.Virtualization.Client.RdpOptions")!;
            var playback1 = group1.Elements("setting").Single(e => (string?)e.Attribute("name") == "AudioPlaybackRedirectionMode");
            var capture1 = group1.Elements("setting").Single(e => (string?)e.Attribute("name") == "AudioCaptureRedirectionMode");
            Assert.Equal("Microsoft.Virtualization.Client.RdpOptions+AudioPlaybackRedirectionType", (string?)playback1.Attribute("type"));
            Assert.Equal("AUDIO_MODE_REDIRECT", playback1.Element("value")!.Value);
            Assert.Equal("System.Boolean", (string?)capture1.Attribute("type"));
            Assert.Equal("True", capture1.Element("value")!.Value);
            Assert.Null(group1.Elements("setting").FirstOrDefault(e => (string?)e.Attribute("name") == "SaveButtonChecked"));

            // 3. Preserves user's display, save, and consent settings while updating audio settings, fixing missing <value>, and collapsing duplicate <setting>.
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
                    <setting name="AudioPlaybackRedirectionMode" type="System.String" />
                    <setting name="AudioCaptureRedirectionMode" type="System.Boolean">
                      <value>False</value>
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

            // 4. Non-<configuration> root is replaced cleanly.
            var replacedXml = Cli.UpdateVmConnectAudioConfigXml("<other><child/></other>");
            var replacedDoc = XDocument.Parse(replacedXml);
            Assert.Equal("configuration", replacedDoc.Root!.Name.LocalName);
            Assert.Equal("True", replacedDoc.Root.Element("Microsoft.Virtualization.Client.RdpOptions")!.Elements("setting").Single(e => (string?)e.Attribute("name") == "AudioCaptureRedirectionMode").Element("value")!.Value);

            // 5. DTD / XXE is prohibited by UpdateVmConnectAudioConfigXml and cleanly recovered by EnsureVmConnectEnhancedAudioConfig.
            const string dtdXml = "<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///c:/windows/win.ini\">]><configuration/>";
            Assert.Throws<XmlException>(() => Cli.UpdateVmConnectAudioConfigXml(dtdXml));
            File.WriteAllText(cfgPath, dtdXml);
            Cli.EnsureVmConnectEnhancedAudioConfig(vmId, dir);
            var docDtd = XDocument.Load(cfgPath);
            Assert.Equal("True", docDtd.Root!.Element("Microsoft.Virtualization.Client.RdpOptions")!.Elements("setting").Single(e => (string?)e.Attribute("name") == "AudioCaptureRedirectionMode").Element("value")!.Value);

            // 6. Malformed XML recovers cleanly.
            File.WriteAllText(cfgPath, "<not-valid-xml");
            Cli.EnsureVmConnectEnhancedAudioConfig(vmId, dir);
            var doc3 = XDocument.Load(cfgPath);
            Assert.Equal("True", doc3.Root!.Element("Microsoft.Virtualization.Client.RdpOptions")!.Elements("setting").Single(e => (string?)e.Attribute("name") == "AudioCaptureRedirectionMode").Element("value")!.Value);

            // 7. Read/lock error propagates instead of overwriting existing user settings (L3).
            var originalContent = File.ReadAllText(cfgPath);
            using (var lockStream = new FileStream(cfgPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => Cli.EnsureVmConnectEnhancedAudioConfig(vmId, dir));
            }
            Assert.Equal(originalContent, File.ReadAllText(cfgPath));
            Assert.Empty(Directory.GetFiles(cfgDir, "*.tmp"));

            // 8. NTFS directory junction (mklink /J) under AppData is rejected without writing through the junction (H6).
            var jRoot = Directory.CreateTempSubdirectory("vmlab-vmc-junc-").FullName;
            try
            {
                var clientDir = Path.Combine(jRoot, "Microsoft", "Windows", "Hyper-V", "Client");
                Directory.CreateDirectory(clientDir);
                var juncPath = Path.Combine(clientDir, "1.0");
                var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncPath}\" \"{outside}\"")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi)!;
                Assert.True(p.WaitForExit(10_000) && p.ExitCode == 0, "mklink /J failed");

                var ex = Assert.Throws<IOException>(() => Cli.EnsureVmConnectEnhancedAudioConfig(vmId, jRoot));
                Assert.Contains("refusing to follow link", ex.Message);
                Assert.Empty(Directory.GetFiles(outside));
            }
            finally
            {
                try
                {
                    var jp = Path.Combine(jRoot, "Microsoft", "Windows", "Hyper-V", "Client", "1.0");
                    if (Directory.Exists(jp)) Directory.Delete(jp, false);
                }
                catch { }
                try { Directory.Delete(jRoot, true); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
            try { Directory.Delete(outside, true); } catch { }
        }
    }

    [Fact]
    public void ServiceValidatesForwardsAndRedactsConsoleEnhancedRequests()
    {
        // ValidateConsoleEnhanced + AppendConsoleArgs cover omitted, false, true, and invalid non-boolean values.
        var omittedArgs = new List<string>();
        PipeServer.AppendConsoleArgs(new JsonObject { ["verb"] = "console", ["name"] = "demo" }, omittedArgs);
        Assert.Empty(omittedArgs);

        var falseArgs = new List<string>();
        PipeServer.AppendConsoleArgs(new JsonObject { ["verb"] = "console", ["name"] = "demo", ["enhanced"] = false }, falseArgs);
        Assert.Empty(falseArgs);

        var trueArgs = new List<string>();
        PipeServer.AppendConsoleArgs(new JsonObject { ["verb"] = "console", ["name"] = "demo", ["enhanced"] = true }, trueArgs);
        Assert.Equal(["-Enhanced", "true"], trueArgs);

        foreach (var bad in new JsonNode[] { JsonValue.Create("true")!, JsonValue.Create(1)!, new JsonObject(), new JsonArray() })
        {
            var badReq = new JsonObject { ["verb"] = "console", ["name"] = "demo", ["enhanced"] = bad };
            Assert.Throws<ArgumentException>(() => PipeServer.ValidateConsoleEnhanced(badReq));
            // FormatRequestLog must never throw even if req["enhanced"] has an invalid type.
            var safeLine = PipeServer.FormatRequestLog(@"PC\user", badReq, new JsonObject { ["ok"] = false, ["error"] = "enhanced must be a boolean" }, 0.1, callerLeft: false);
            Assert.Contains("console demo", safeLine);
            Assert.DoesNotContain("--enhanced", safeLine);
        }

        // FormatRequestLog never leaks session passwords.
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
    public void CoreEnhancedConsoleUsesRealAdminUserEnforcesHostEsmAndAppliesRegistryBeforeStart()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-esm-core-").FullName;
        try
        {
            var rHostOff = Path.Combine(dir, "host-off.json");
            var rModern = Path.Combine(dir, "modern.json");
            var rLegacy = Path.Combine(dir, "legacy.json");
            var rUnknownImg = Path.Combine(dir, "unknown-img.json");
            var rMissingTs = Path.Combine(dir, "missing-ts.json");

            var call = $$"""
                # 1) Password format, complexity, unambiguous alphabet, and uniqueness
                $p1 = New-VmlabSessionPassword
                $p2 = New-VmlabSessionPassword
                if ($p1 -cnotmatch '^[A-HJ-NP-Za-hj-np-z2-9]{4}(-[A-HJ-NP-Za-hj-np-z2-9]{4}){3}$') { throw "bad password format: $p1" }
                if ($p1 -cnotmatch '[A-Z]' -or $p1 -cnotmatch '[a-z]' -or $p1 -cnotmatch '[2-9]') { throw "missing complexity class: $p1" }
                if ($p1 -ceq $p2) { throw "duplicate passwords generated" }

                # 2) Use REAL Admin-User and execute the REAL guest ScriptBlock on modern, legacy, and error runs (C1, H2, H3, H4, M4, M6)
                Add-Type -TypeDefinition 'public static class VmlabLsa { public static int Calls = 0; public static string LastPw = ""; public static void SetDefaultPassword(string p) { Calls++; LastPw = p; } }'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $vmGuid = [guid]'12345678-1234-1234-1234-123456789abc'
                $script:vmObj = [pscustomobject]@{ Id = $vmGuid; Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(2) }
                $script:hostEnhanced = $false
                $script:setHostCalled = $false
                $script:vmImageName = 'modern-img'
                $script:lastGuestArgs = $null
                $script:events = @()
                $script:mockServices = @{}

                function Read-Images {
                  $script:cfg = [pscustomobject]@{}
                  $script:defaultImage = 'modern-img'
                  $script:imageInfo = @{
                    'modern-img' = [pscustomobject]@{ file = 'm.vhdx'; password = 'secret'; adminUser = 'vmlab-admin' }
                    'legacy-img' = [pscustomobject]@{ file = 'l.vhdx'; password = 'secret' }
                  }
                }
                function Image-Of($n) { $script:vmImageName }
                function Get-VM { param([string]$Name, $ErrorAction) if (-not $Name -or $Name -eq 'vm1') { $script:vmObj } }
                function Get-VMHost { [CmdletBinding()] param() [pscustomobject]@{ EnableEnhancedSessionMode = $script:hostEnhanced } }
                function Set-VMHost { [CmdletBinding()] param([bool]$EnableEnhancedSessionMode) $script:setHostCalled = $true; throw 'Set-VMHost must never be called' }
                function Invoke-Vm {
                  param([scriptblock]$ScriptBlock, [object[]]$ArgumentList, [switch]$AllowRetry)
                  $script:lastGuestArgs = $ArgumentList
                  & $ScriptBlock @ArgumentList
                }
                function Test-Path { param([string]$LiteralPath) return $true }
                function Get-ItemProperty {
                  [CmdletBinding()]
                  param([string]$LiteralPath)
                  if ($LiteralPath -like '*Policies*') { return [pscustomobject]@{ fDisableCam = 1; fDisableAudioCapture = 1 } }
                  return [pscustomobject]@{}
                }
                function Set-ItemProperty {
                  param([string]$LiteralPath, [string]$Name, [string]$Type, $Value)
                  $tag = if ($LiteralPath -like '*Policies*') { 'pol' } else { 'reg' }
                  $script:events += "${tag}:${Name}=${Value}"
                }
                function Remove-ItemProperty {
                  [CmdletBinding()]
                  param([string]$LiteralPath, [string]$Name)
                  $script:events += "rmReg:${Name}"
                }
                function Get-Service {
                  [CmdletBinding()]
                  param([string]$Name)
                  if ($script:mockServices.ContainsKey($Name)) { return $script:mockServices[$Name] }
                  return $null
                }
                function Set-Service { [CmdletBinding()] param([string]$Name, [string]$StartupType) $script:events += "setSvc:${Name}:${StartupType}" }
                function Start-Service { [CmdletBinding()] param([string]$Name) $script:events += "startSvc:${Name}" }
                function Get-LocalUser { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = $Name; SID = [pscustomobject]@{ Value = 'S-1-5-21-1-1000' } } }
                function Add-LocalGroupMember {
                  [CmdletBinding()]
                  param([System.Security.Principal.SecurityIdentifier]$SID, [string]$Member)
                  $script:events += "addRdu:$($SID.Value):$Member"
                }
                function Set-LocalUser { [CmdletBinding()] param([string]$Name, [securestring]$Password) $script:events += "setUser:${Name}" }

                # Host ESM disabled fails fast without calling Set-VMHost (H2)
                Invoke-Request -Verb 'console' -Name 'vm1' -Enhanced 'true' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Esc(rHostOff)}}'

                # Enable host ESM; modern two-account image runs full guest ScriptBlock: registry BEFORE Start-Service, RDU, Set-LocalUser, VmlabLsa (C1, H3, H4, M2)
                $script:hostEnhanced = $true
                $script:vmImageName = 'modern-img'
                $script:events = @()
                $script:mockServices = @{
                  TermService          = [pscustomobject]@{ Name = 'TermService'; StartType = 'Disabled'; Status = 'Stopped' }
                  vmicrdv              = [pscustomobject]@{ Name = 'vmicrdv'; StartType = 'Disabled'; Status = 'Stopped' }
                  AudioEndpointBuilder = [pscustomobject]@{ Name = 'AudioEndpointBuilder'; StartType = 'Automatic'; Status = 'Running' }
                  Audiosrv             = [pscustomobject]@{ Name = 'Audiosrv'; StartType = 'Automatic'; Status = 'Running' }
                }
                Invoke-Request -Verb 'console' -Name 'vm1' -Enhanced 'true' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Esc(rModern)}}'
                $modernPwLen = if ($script:lastGuestArgs[0]) { $script:lastGuestArgs[0].Length } else { 0 }
                $modernLegacy = $script:lastGuestArgs[1]
                $modernEv = $script:events -join ','
                $lsaCallsAfterModern = [VmlabLsa]::Calls

                # Legacy single-account image runs full guest ScriptBlock: applies registry & RDU, skips Set-LocalUser and VmlabLsa (C1)
                $script:vmImageName = 'legacy-img'
                $script:events = @()
                Invoke-Request -Verb 'console' -Name 'vm1' -Enhanced 'true' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Esc(rLegacy)}}'
                $legacyPwNull = ($null -eq $script:lastGuestArgs[0])
                $legacyFlag = $script:lastGuestArgs[1]
                $legacyEv = $script:events -join ','
                $lsaCallsAfterLegacy = [VmlabLsa]::Calls

                # Unknown VM image fails cleanly (C1)
                $script:vmImageName = $null
                Invoke-Request -Verb 'console' -Name 'vm1' -Enhanced 'true' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Esc(rUnknownImg)}}'

                # Missing TermService inside the real guest ScriptBlock fails cleanly
                $script:vmImageName = 'modern-img'
                $script:mockServices = @{}
                Invoke-Request -Verb 'console' -Name 'vm1' -Enhanced 'true' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Esc(rMissingTs)}}'

                "setHost=$($script:setHostCalled)|modernPwLen=$modernPwLen|modernLegacy=$modernLegacy|lsa1=$lsaCallsAfterModern|legacyPwNull=$legacyPwNull|legacyFlag=$legacyFlag|lsa2=$lsaCallsAfterLegacy|modernEv=$modernEv|legacyEv=$legacyEv"
                """;

            var output = Ps.Run(
                "vmlab-core.ps1",
                ["Clear-VmCache", "Assert-VmRunning", "Test-UserVmlabVm", "Test-Owner", "Admin-User", "Done", "Progress", "New-VmlabSessionPassword", "Invoke-Request"],
                call);
            Assert.Contains("setHost=False|modernPwLen=19|modernLegacy=False|lsa1=1|legacyPwNull=True|legacyFlag=True|lsa2=1|", output);
            Assert.Contains(
                "|modernEv=reg:fDenyTSConnections=1,reg:fDisableCam=0,reg:fDisableAudioCapture=0,pol:fDisableCam=0,pol:fDisableAudioCapture=0,setSvc:TermService:Manual,startSvc:TermService,setSvc:vmicrdv:Manual,startSvc:vmicrdv,addRdu:S-1-5-32-555:S-1-5-21-1-1000,setUser:vmlab,rmReg:DefaultPassword|",
                output);
            Assert.EndsWith(
                "|legacyEv=reg:fDenyTSConnections=1,reg:fDisableCam=0,reg:fDisableAudioCapture=0,pol:fDisableCam=0,pol:fDisableAudioCapture=0,setSvc:TermService:Manual,startSvc:TermService,setSvc:vmicrdv:Manual,startSvc:vmicrdv,addRdu:S-1-5-32-555:S-1-5-21-1-1000",
                output);

            var jHostOff = JsonNode.Parse(File.ReadAllText(rHostOff))!.AsObject();
            Assert.False(jHostOff["ok"]!.GetValue<bool>());
            Assert.Contains("Set-VMHost -EnableEnhancedSessionMode $true", jHostOff["error"]!.GetValue<string>());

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

            var jUnknown = JsonNode.Parse(File.ReadAllText(rUnknownImg))!.AsObject();
            Assert.False(jUnknown["ok"]!.GetValue<bool>());
            Assert.Contains("can't tell which image", jUnknown["error"]!.GetValue<string>());

            var jMissing = JsonNode.Parse(File.ReadAllText(rMissingTs))!.AsObject();
            Assert.False(jMissing["ok"]!.GetValue<bool>());
            Assert.Contains("TermService", jMissing["error"]!.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void CoreBasicConsoleRecoversDetachedSessionRemovesRduAndCleansUpTaskInFinally()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-basic-core-").FullName;
        try
        {
            var rBasicFalse = Path.Combine(dir, "basic-false.json");
            var rBasicOmitted = Path.Combine(dir, "basic-omitted.json");
            var rRecoverFail = Path.Combine(dir, "recover-fail.json");
            var rRecoverTimeout = Path.Combine(dir, "recover-timeout.json");

            var call = $$"""
                # Pre-define controlled VmlabWts stub so the real Basic Session guest ScriptBlock runs end-to-end.
                Add-Type -TypeDefinition 'public static class VmlabWts { public static int FakeUserSid = 1; public static uint FakeConsoleSid = 2; public static int FindCalls = 0; public static int FindUserSession(string targetUser) { FindCalls++; return FakeUserSid; } public static uint WTSGetActiveConsoleSessionId() { return FakeConsoleSid; } }'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $vmGuid = [guid]'12345678-1234-1234-1234-123456789abc'
                $script:vmObj = [pscustomobject]@{ Id = $vmGuid; Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(2) }
                $script:hostTouched = $false
                $script:events = @()
                $script:taskUserId = ''
                $script:simulateStartResult = 'succeed'

                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Get-VM { param([string]$Name, $ErrorAction) if (-not $Name -or $Name -eq 'vm1') { $script:vmObj } }
                function Get-VMHost { $script:hostTouched = $true; throw 'Get-VMHost must not be called in Basic mode' }
                function Set-VMHost { $script:hostTouched = $true; throw 'Set-VMHost must not be called in Basic mode' }
                function Invoke-Vm { param([scriptblock]$ScriptBlock, [object[]]$ArgumentList, [switch]$AllowRetry) & $ScriptBlock @ArgumentList }

                function Test-Path { param([string]$LiteralPath) return ($LiteralPath -eq 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server') }
                function Set-ItemProperty {
                  param([string]$LiteralPath, [string]$Name, [string]$Type, $Value)
                  $script:events += "reg:${Name}=${Value}"
                }
                function Get-Service {
                  [CmdletBinding()]
                  param([string]$Name)
                  if ($script:services.ContainsKey($Name)) { return $script:services[$Name] }
                  return $null
                }
                function Set-Service {
                  [CmdletBinding()]
                  param([string]$Name, [string]$StartupType)
                  $script:events += "set:${Name}:${StartupType}"
                }
                function Stop-Service {
                  [CmdletBinding()]
                  param([string]$Name, [switch]$Force)
                  $script:events += "stop:${Name}"
                }
                function Start-Service {
                  [CmdletBinding()]
                  param([string]$Name)
                  $script:events += "start:${Name}"
                }
                function New-ScheduledTaskAction { param([string]$Execute, [string]$Argument) [pscustomobject]@{ Execute = $Execute; Argument = $Argument } }
                function New-ScheduledTaskPrincipal { param([string]$UserId, [string]$LogonType, [string]$RunLevel) $script:taskUserId = $UserId; [pscustomobject]@{ UserId = $UserId } }
                function Register-ScheduledTask { param([string]$TaskName, $Action, $Principal, [switch]$Force) $script:events += "regTask:${TaskName}:$($Action.Argument)" }
                function Start-ScheduledTask {
                  param([string]$TaskName)
                  $script:events += "startTask:${TaskName}"
                  if ($script:simulateStartResult -eq 'succeed') { [VmlabWts]::FakeConsoleSid = 1 }
                  elseif ($script:simulateStartResult -eq 'throw') { throw 'task launch failed' }
                }
                function Unregister-ScheduledTask { [CmdletBinding()] param([string]$TaskName, [bool]$Confirm) $script:events += "unregTask:${TaskName}" }
                function Get-LocalUser { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = $Name; SID = [pscustomobject]@{ Value = 'S-1-5-21-1-1000' } } }
                function Remove-LocalGroupMember {
                  [CmdletBinding()]
                  param([System.Security.Principal.SecurityIdentifier]$SID, [string]$Member)
                  $script:events += "rmRdu:$($SID.Value):$Member"
                }

                # 1) Explicit -Enhanced 'false' on detached session: enforces fDenyTSConnections=1, uses S-1-5-18, unregisters task, removes RDU, disables services.
                $script:services = @{
                  TermService = [pscustomobject]@{ Name = 'TermService'; StartType = 'Manual'; Status = 'Running' }
                  vmicrdv     = [pscustomobject]@{ Name = 'vmicrdv'; StartType = 'Manual'; Status = 'Running' }
                }
                [VmlabWts]::FakeUserSid = 1; [VmlabWts]::FakeConsoleSid = 2; [VmlabWts]::FindCalls = 0
                $script:events = @(); $script:simulateStartResult = 'succeed'
                Invoke-Request -Verb 'console' -Name 'vm1' -Enhanced 'false' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Esc(rBasicFalse)}}'
                $ev1 = $script:events -join ','
                $uid1 = $script:taskUserId

                # 2) Omitted -Enhanced when TermService & vmicrdv are already Disabled and Stopped: skips VmlabWts completely (M7), still cleans RDU.
                $script:services = @{
                  TermService = [pscustomobject]@{ Name = 'TermService'; StartType = 'Disabled'; Status = 'Stopped' }
                  vmicrdv     = [pscustomobject]@{ Name = 'vmicrdv'; StartType = 'Disabled'; Status = 'Stopped' }
                }
                [VmlabWts]::FindCalls = 0
                $script:events = @()
                Invoke-Request -Verb 'console' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Esc(rBasicOmitted)}}'
                $ev2 = $script:events -join ','
                $findCalls2 = [VmlabWts]::FindCalls

                # 3) Recovery failure throws error, still unregisters vmlab-tscon-recover in finally, and does NOT disable TermService (H5).
                $script:services = @{
                  TermService = [pscustomobject]@{ Name = 'TermService'; StartType = 'Manual'; Status = 'Running' }
                  vmicrdv     = [pscustomobject]@{ Name = 'vmicrdv'; StartType = 'Manual'; Status = 'Running' }
                }
                [VmlabWts]::FakeUserSid = 1; [VmlabWts]::FakeConsoleSid = 2
                $script:events = @(); $script:simulateStartResult = 'throw'
                Invoke-Request -Verb 'console' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Esc(rRecoverFail)}}'
                $ev3 = $script:events -join ','

                # 4) Recovery timeout interpolates the real VM name (L4), unregisters task, and does NOT disable TermService (H5).
                [VmlabWts]::FakeUserSid = 1; [VmlabWts]::FakeConsoleSid = 2
                $script:events = @(); $script:simulateStartResult = 'noop'
                Invoke-Request -Verb 'console' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{Esc(rRecoverTimeout)}}'
                $ev4 = $script:events -join ','

                "hostTouched=$($script:hostTouched)|uid1=$uid1|ev1=$ev1|find2=$findCalls2|ev2=$ev2|ev3=$ev3|ev4=$ev4"
                """;

            var output = Ps.Run(
                "vmlab-core.ps1",
                ["Clear-VmCache", "Assert-VmRunning", "Test-UserVmlabVm", "Test-Owner", "Done", "Invoke-Request"],
                call);

            Assert.Contains("hostTouched=False|", output);
            Assert.Contains("|uid1=S-1-5-18|", output);
            Assert.Contains("|ev1=reg:fDenyTSConnections=1,regTask:vmlab-tscon-recover:1 /dest:console,startTask:vmlab-tscon-recover,unregTask:vmlab-tscon-recover,rmRdu:S-1-5-32-555:S-1-5-21-1-1000,set:TermService:Disabled,stop:TermService,set:vmicrdv:Disabled,stop:vmicrdv|", output);
            Assert.Contains("|find2=0|", output);
            Assert.Contains("|ev2=rmRdu:S-1-5-32-555:S-1-5-21-1-1000|", output);
            Assert.Contains("|ev3=reg:fDenyTSConnections=1,regTask:vmlab-tscon-recover:1 /dest:console,startTask:vmlab-tscon-recover,unregTask:vmlab-tscon-recover|", output);
            Assert.EndsWith("|ev4=reg:fDenyTSConnections=1,regTask:vmlab-tscon-recover:1 /dest:console,startTask:vmlab-tscon-recover,unregTask:vmlab-tscon-recover", output);

            var j1 = JsonNode.Parse(File.ReadAllText(rBasicFalse))!.AsObject();
            Assert.True(j1["ok"]!.GetValue<bool>());
            Assert.Null(j1["password"]);

            var j2 = JsonNode.Parse(File.ReadAllText(rBasicOmitted))!.AsObject();
            Assert.True(j2["ok"]!.GetValue<bool>());
            Assert.Null(j2["password"]);

            var j3 = JsonNode.Parse(File.ReadAllText(rRecoverFail))!.AsObject();
            Assert.False(j3["ok"]!.GetValue<bool>());
            Assert.Contains("task launch failed", j3["error"]!.GetValue<string>());

            var j4 = JsonNode.Parse(File.ReadAllText(rRecoverTimeout))!.AsObject();
            Assert.False(j4["ok"]!.GetValue<bool>());
            Assert.Contains("vmlab open vm1", j4["error"]!.GetValue<string>());
            Assert.Contains("vmlab reset vm1", j4["error"]!.GetValue<string>());
            Assert.DoesNotContain("<vm>", j4["error"]!.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
