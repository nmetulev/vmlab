using System.Buffers.Binary;
using System.ComponentModel;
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
    static readonly string ScriptPath = Path.Combine(MsixDir, "Build-Msix.ps1");
    static readonly string TemplatePath = Path.Combine(MsixDir, "AppxManifest.xml");
    static readonly string AssetsDir = Path.Combine(MsixDir, "Assets");

    static string RunMsixFunctions(string[] functions, string call) =>
        Ps.RunFile(ScriptPath, functions, call, strict: true);

    static string? TryFindMakeAppxViaScript()
    {
        var result = RunMsixFunctions(
            ["Find-MakeAppx"],
            "try { 'OK:' + (Find-MakeAppx) } catch { 'MISS:' + $_.Exception.Message }");
        return result.StartsWith("OK:", StringComparison.Ordinal) ? result[3..] : null;
    }

    [Fact]
    public void BuildScriptParsesCleanlyAndVisualAssetsHaveRequiredDimensions()
    {
        var escaped = ScriptPath.Replace("'", "''");
        var parseErrors = Ps.RunCode($"$e = $null; [void][Management.Automation.Language.Parser]::ParseFile('{escaped}', [ref]$null, [ref]$e); $e.Count");
        Assert.Equal("0", parseErrors);

        var expectedAssets = new (string File, uint Width, uint Height)[]
        {
            ("Square44x44Logo.png", 44, 44),
            ("Square150x150Logo.png", 150, 150),
            ("StoreLogo.png", 50, 50),
        };
        foreach (var (png, expectedW, expectedH) in expectedAssets)
        {
            var path = Path.Combine(AssetsDir, png);
            Assert.True(File.Exists(path), $"Missing MSIX asset: {path}");
            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.Length >= 24);
            // Valid PNG signature + IHDR chunk type + exact pixel dimensions.
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);
            Assert.Equal("IHDR"u8.ToArray(), bytes[12..16]);
            Assert.Equal(expectedW, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)));
            Assert.Equal(expectedH, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4)));
        }

        // Get-RepoVersion matches Program.Version.
        var repoEscaped = RepoRoot.Replace("'", "''");
        var repoVer = RunMsixFunctions(["Get-RepoVersion"], $"Get-RepoVersion -RepoRoot '{repoEscaped}'");
        Assert.Equal(Program.Version, repoVer);
    }

    [Theory]
    [InlineData("0.6.0", "0.6.0.10000")]
    [InlineData("v0.6.0", "0.6.0.10000")]
    [InlineData("0.7.0-preview", "0.7.0.1")]
    [InlineData("0.7.0-preview.1", "0.7.0.2")]
    [InlineData("0.7.0-preview.2", "0.7.0.3")]
    [InlineData("0.7.0-alpha1", "0.7.0.1001")]
    [InlineData("0.7.0-beta.2", "0.7.0.2002")]
    [InlineData("0.7.0-rc1", "0.7.0.3001")]
    [InlineData("0.7.0-rc2", "0.7.0.3002")]
    [InlineData("0.7.0", "0.7.0.10000")]
    [InlineData("1.2.3+build.42", "1.2.3.10000")]
    [InlineData("2.1", "2.1.0.10000")]
    [InlineData("1.2.3.4", "1.2.3.4")]
    public void ConvertToMsixVersionNormalizesAndOrdersPrereleasesBelowGa(string raw, string expected)
    {
        var actual = RunMsixFunctions(
            ["ConvertTo-MsixVersion"],
            $"ConvertTo-MsixVersion -RawVersion '{raw}'");
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void PrereleaseToGaUpgradeSequenceIsStrictlyAscending()
    {
        var sequence = new[]
        {
            "v0.6.0",
            "v0.7.0-preview.1",
            "v0.7.0-alpha1",
            "v0.7.0-beta1",
            "v0.7.0-rc1",
            "v0.7.0-rc2",
            "v0.7.0",
            "v0.7.1-rc1",
            "v0.7.1",
        };
        Version? prev = null;
        foreach (var tag in sequence)
        {
            var ver = Version.Parse(RunMsixFunctions(["ConvertTo-MsixVersion"], $"ConvertTo-MsixVersion -RawVersion '{tag}'"));
            if (prev is not null)
                Assert.True(ver > prev, $"Expected {tag} ({ver}) > previous ({prev}) for in-place MSIX upgrade.");
            prev = ver;
        }
    }

    [Theory]
    [InlineData("0.6.70000")]
    [InlineData("1")]
    [InlineData("1.2.3.4.5")]
    [InlineData("1.2.3.4-rc1")]
    [InlineData("0.7.0-rc1000")]
    [InlineData("0.7.0-preview999")]
    [InlineData("0.7.0-preview.2.1")]
    [InlineData("0.7.0-preview.")]
    [InlineData("0.7.0-dev.1")]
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
    public void FormatAppxManifestRendersValidXmlEscapesPublisherAndDeclaresCapabilitiesAndAlias()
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
        Assert.Equal("0.7.0.3001", (string?)identity.Attribute("Version"));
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

        var caps = doc.Root.Element(f + "Capabilities")!
            .Elements(rescap + "Capability")
            .Select(c => (string?)c.Attribute("Name"))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("runFullTrust", caps);
        Assert.Contains("allowElevation", caps);

        // Quoted X.500 Publisher and explicit -PublisherDisplayName escape and round-trip cleanly.
        const string quotedPublisher = "CN=\"Example, Inc.\", O=Example";
        var quotedXml = RunMsixFunctions(
            ["ConvertTo-MsixVersion", "Get-PublisherDisplayName", "Format-AppxManifest"],
            $"Format-AppxManifest -TemplatePath '{tpl}' -Version '0.7.0' -Arch 'x64' -Publisher '{quotedPublisher}' -PublisherDisplayName 'Custom & Co'");
        Assert.Contains("&quot;", quotedXml);
        var quotedDoc = XDocument.Parse(quotedXml);
        Assert.Equal(quotedPublisher, (string?)quotedDoc.Root!.Element(f + "Identity")!.Attribute("Publisher"));
        Assert.Equal("0.7.0.10000", (string?)quotedDoc.Root!.Element(f + "Identity")!.Attribute("Version"));
        Assert.Equal("Custom & Co", (string?)quotedDoc.Root!.Element(f + "Properties")!.Element(f + "PublisherDisplayName"));

        // Whitespace-only Publisher is rejected.
        var emptyErr = RunMsixFunctions(
            ["ConvertTo-MsixVersion", "Get-PublisherDisplayName", "Format-AppxManifest"],
            $"try {{ Format-AppxManifest -TemplatePath '{tpl}' -Version '0.7.0' -Arch 'x64' -Publisher '   '; 'OK' }} catch {{ 'ERR:' + $_.Exception.Message }}");
        Assert.StartsWith("ERR:", emptyErr);
    }

    [Fact]
    public void Win32FindDataLayoutAndAppExecLinkVerificationWorkCorrectly()
    {
        // C1 & H1: Deterministic Win32 struct layout check (prevents 4-byte FILETIME alignment drift).
        Assert.Equal(592, Marshal.SizeOf<Setup.Win32FindDataW>());
        Assert.Equal(36, (int)Marshal.OffsetOf<Setup.Win32FindDataW>(nameof(Setup.Win32FindDataW.dwReserved0)));

        // Synthetic APPEXECLINK reparse buffer parsing (valid + negative cases).
        static byte[] BuildAppExecLinkBuffer(uint tag, uint version, string pfn, string aumid, string target)
        {
            var payloadChars = $"{pfn}\0{aumid}\0{target}\0";
            var payloadBytes = System.Text.Encoding.Unicode.GetBytes(payloadChars);
            int dataLen = 4 + payloadBytes.Length;
            var buf = new byte[8 + dataLen];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), tag);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)dataLen);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), version);
            payloadBytes.CopyTo(buf, 12);
            return buf;
        }

        const string pfn = "nmetulev.vmlab_abc123def456";
        const string winAppsExe = @"C:\Program Files\WindowsApps\nmetulev.vmlab_0.6.0.10000_x64__abc123def456\vmlab.exe";
        var validBuf = BuildAppExecLinkBuffer(0x8000001B, 3, pfn, $"{pfn}!vmlab", winAppsExe);
        var parsed = Setup.ParseAppExecLinkReparseBuffer(validBuf);
        Assert.NotNull(parsed);
        Assert.Equal(pfn, parsed!.PackageFamilyName);
        Assert.Equal($"{pfn}!vmlab", parsed.AppUserModelId);
        Assert.Equal(winAppsExe, parsed.TargetPath);
        Assert.Null(Setup.ParseAppExecLinkReparseBuffer(BuildAppExecLinkBuffer(0xA0000003, 3, pfn, $"{pfn}!vmlab", winAppsExe)));
        Assert.Null(Setup.ParseAppExecLinkReparseBuffer(BuildAppExecLinkBuffer(0x8000001B, 2, pfn, $"{pfn}!vmlab", winAppsExe)));
        Assert.Null(Setup.ParseAppExecLinkReparseBuffer(validBuf.AsSpan(0, 10)));

        // L2: Boundary & malformed payload guards in ParseAppExecLinkReparseBuffer.
        var badDataLenBuf = (byte[])validBuf.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badDataLenBuf.AsSpan(4, 2), (ushort)(validBuf.Length + 10));
        Assert.Null(Setup.ParseAppExecLinkReparseBuffer(badDataLenBuf));

        var tinyDataLenBuf = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(tinyDataLenBuf.AsSpan(0, 4), 0x8000001B);
        BinaryPrimitives.WriteUInt16LittleEndian(tinyDataLenBuf.AsSpan(4, 2), 2);
        Assert.Null(Setup.ParseAppExecLinkReparseBuffer(tinyDataLenBuf));

        var oddPayloadBuf = new byte[15];
        BinaryPrimitives.WriteUInt32LittleEndian(oddPayloadBuf.AsSpan(0, 4), 0x8000001B);
        BinaryPrimitives.WriteUInt16LittleEndian(oddPayloadBuf.AsSpan(4, 2), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(oddPayloadBuf.AsSpan(8, 4), 3);
        Assert.Null(Setup.ParseAppExecLinkReparseBuffer(oddPayloadBuf));

        Assert.Null(Setup.ParseAppExecLinkReparseBuffer(BuildAppExecLinkBuffer(0x8000001B, 3, "", $"{pfn}!vmlab", winAppsExe)));
        Assert.Null(Setup.ParseAppExecLinkReparseBuffer(BuildAppExecLinkBuffer(0x8000001B, 3, pfn, "", winAppsExe)));
        Assert.Null(Setup.ParseAppExecLinkReparseBuffer(BuildAppExecLinkBuffer(0x8000001B, 3, pfn, $"{pfn}!vmlab", "")));

        var missingNulPayload = System.Text.Encoding.Unicode.GetBytes($"{pfn}\0{pfn}!vmlab\0{winAppsExe}");
        var missingNulBuf = new byte[12 + missingNulPayload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(missingNulBuf.AsSpan(0, 4), 0x8000001B);
        BinaryPrimitives.WriteUInt16LittleEndian(missingNulBuf.AsSpan(4, 2), (ushort)(4 + missingNulPayload.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(missingNulBuf.AsSpan(8, 4), 3);
        missingNulPayload.CopyTo(missingNulBuf, 12);
        Assert.Null(Setup.ParseAppExecLinkReparseBuffer(missingNulBuf));

        // H1: Benign file-backing reparse tags (WOF + OneDrive cloud files) are allowed; links/APPEXECLINK/unknown tags fail closed.
        Assert.True(Setup.IsBenignFileReparseTag(0x80000017));  // IO_REPARSE_TAG_WOF
        Assert.True(Setup.IsBenignFileReparseTag(0x9000001A));  // IO_REPARSE_TAG_CLOUD
        Assert.True(Setup.IsBenignFileReparseTag(0x9000601A));  // IO_REPARSE_TAG_CLOUD_6 (OneDrive)
        Assert.True(Setup.IsBenignFileReparseTag(0x9000F01A));  // IO_REPARSE_TAG_CLOUD_F
        Assert.False(Setup.IsBenignFileReparseTag(0x8000001B)); // IO_REPARSE_TAG_APPEXECLINK
        Assert.False(Setup.IsBenignFileReparseTag(0xA0000003)); // IO_REPARSE_TAG_MOUNT_POINT
        Assert.False(Setup.IsBenignFileReparseTag(0xA000000C)); // IO_REPARSE_TAG_SYMLINK
        Assert.False(Setup.IsBenignFileReparseTag(0x80000001));
        Assert.False(Setup.IsBenignFileReparseTag(0));

        // H1: Unconditional NTFS directory junction test (non-APPEXECLINK reparse point, no admin required).
        var tmp = Path.Combine(Path.GetTempPath(), "vmlab-junction-" + Guid.NewGuid().ToString("N"));
        try
        {
            var targetDir = Path.Combine(tmp, "target");
            var junctionDir = Path.Combine(tmp, "link");
            Directory.CreateDirectory(targetDir);
            RunTool(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "mklink", "/J", junctionDir, targetDir]);
            Assert.True(File.GetAttributes(junctionDir).HasFlag(FileAttributes.ReparsePoint));
            Assert.True(Setup.TryGetReparseTag(junctionDir, out var junctionTag));
            Assert.Equal(0xA0000003u, junctionTag);
            Assert.False(Setup.IsBenignFileReparseTag(junctionTag));
            Assert.Null(Setup.ReadAppExecLink(junctionDir));
            Assert.Contains("reparse point", Assert.Throws<InvalidOperationException>(() => Setup.AssertRealExecutable(junctionDir)).Message);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }

        // H1: Non-circular discovery of live WindowsApps APPEXECLINK reparse points via FileAttributes.ReparsePoint.
        Setup.AssertRealExecutable(Environment.ProcessPath!);
        Assert.False(Setup.TryGetReparseTag(Environment.ProcessPath!, out _));
        Assert.Null(Setup.ReadAppExecLink(Environment.ProcessPath!));
        Assert.False(Setup.TryGetReparseTag(@"C:\nonexistent\vmlab.exe", out _));

        var winAppsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");
        if (Directory.Exists(winAppsDir))
        {
            var liveAliases = Directory.GetFiles(winAppsDir, "*.exe")
                .Where(f => File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint))
                .Take(5)
                .ToArray();
            foreach (var alias in liveAliases)
            {
                Assert.True(Setup.TryGetReparseTag(alias, out var aliasTag), $"Expected TryGetReparseTag=true for real WindowsApps alias: {alias}");
                Assert.Equal(0x8000001Bu, aliasTag);
                var info = Setup.ReadAppExecLink(alias);
                Assert.NotNull(info);
                Assert.False(string.IsNullOrWhiteSpace(info!.PackageFamilyName));
                Assert.False(string.IsNullOrWhiteSpace(info.AppUserModelId));
                Assert.EndsWith(".exe", info.TargetPath, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("reparse point", Assert.Throws<InvalidOperationException>(() => Setup.AssertRealExecutable(alias)).Message);
            }
        }
    }

    [Fact]
    public async Task PackagedModeHandlesElevationPathMigrationSharedPcAndUninstallCleanly()
    {
        // Unpackaged test runner returns false cleanly via GetCurrentPackageFullName.
        Assert.False(Setup.IsPackaged());
        Assert.Null(Setup.CurrentPackageFamilyName());

        // C1 & H2: Elevation target prefers package-family-scoped verified APPEXECLINK, rejects spoofed aliases, and never redirects unpackaged binaries.
        const string pfn = "nmetulev.vmlab_abc123def456";
        const string winAppsExe = @"C:\Program Files\WindowsApps\nmetulev.vmlab_0.6.0.10000_x64__abc123def456\vmlab.exe";
        const string localAppData = @"C:\Users\alice\AppData\Local";
        const string scopedAlias = @"C:\Users\alice\AppData\Local\Microsoft\WindowsApps\nmetulev.vmlab_abc123def456\vmlab.exe";
        const string sharedAlias = @"C:\Users\alice\AppData\Local\Microsoft\WindowsApps\vmlab.exe";
        var validInfo = new Setup.AppExecLinkInfo(pfn, $"{pfn}!vmlab", winAppsExe);
        var spoofedPfn = new Setup.AppExecLinkInfo("other.pkg_999999999999", "other.pkg_999999999999!evil", winAppsExe);
        var spoofedTarget = new Setup.AppExecLinkInfo(pfn, $"{pfn}!vmlab", @"C:\Evil\vmlab.exe");

        Assert.Equal(scopedAlias, Setup.ElevationTarget(livePackaged: true, winAppsExe, pfn, localAppData, p => p == scopedAlias ? validInfo : null));
        Assert.Equal(sharedAlias, Setup.ElevationTarget(livePackaged: true, winAppsExe, pfn, localAppData, p => p == sharedAlias ? validInfo : null));
        Assert.Equal(winAppsExe, Setup.ElevationTarget(livePackaged: true, winAppsExe, pfn, localAppData, _ => spoofedPfn));
        Assert.Equal(winAppsExe, Setup.ElevationTarget(livePackaged: true, winAppsExe, pfn, localAppData, _ => spoofedTarget));
        Assert.Equal(winAppsExe, Setup.ElevationTarget(livePackaged: true, winAppsExe, pfn, localAppData, _ => null));
        Assert.Equal(@"C:\Downloads\vmlab-x64.exe", Setup.ElevationTarget(livePackaged: false, @"C:\Downloads\vmlab-x64.exe", pfn, localAppData, _ => validInfo));

        // C1 & L1: FormatElevationError distinguishes UAC cancel (1223), OTS per-user MSIX failures (5 / 1920) for setup vs uninstall, and generic Win32 errors.
        var cancelErr = Setup.FormatElevationError(new Win32Exception(1223), packaged: true);
        Assert.Equal("administrator permission is needed for setup", cancelErr.Message);
        var cancelUninstall = Setup.FormatElevationError(new Win32Exception(1223), packaged: true, action: "uninstall");
        Assert.Equal("administrator permission is needed for uninstall", cancelUninstall.Message);
        var otsDenied = Setup.FormatElevationError(new Win32Exception(5), packaged: true);
        Assert.Contains("Win32 error 5", otsDenied.Message);
        Assert.Contains("Add-AppxProvisionedPackage", otsDenied.Message);
        Assert.Contains("install.ps1", otsDenied.Message);
        var otsCantAccess = Setup.FormatElevationError(new Win32Exception(1920), packaged: true);
        Assert.Contains("Win32 error 1920", otsCantAccess.Message);
        Assert.Contains("Add-AppxProvisionedPackage", otsCantAccess.Message);
        var otsUninstall = Setup.FormatElevationError(new Win32Exception(5), packaged: true, action: "uninstall");
        Assert.Contains("elevated uninstall", otsUninstall.Message);
        Assert.Contains(Paths.Exe, otsUninstall.Message);
        Assert.Contains("Windows Installed Apps", otsUninstall.Message);
        Assert.DoesNotContain("install.ps1", otsUninstall.Message);
        var unpackagedDenied = Setup.FormatElevationError(new Win32Exception(5), packaged: false);
        Assert.Contains("Win32 error 5", unpackagedDenied.Message);
        Assert.DoesNotContain("Add-AppxProvisionedPackage", unpackagedDenied.Message);

        // H1 & M2: Machine PATH decisions across standalone, fresh MSIX, single-user migration (alias ready vs disabled), and shared-PC MSIX.
        Assert.Equal(Setup.MachinePathAction.Add, Setup.ResolveMachinePathAction(packaged: false, pathHasProgramDir: false, sharedPc: false));
        Assert.Equal(Setup.MachinePathAction.Add, Setup.ResolveMachinePathAction(packaged: false, pathHasProgramDir: true, sharedPc: true));
        Assert.Equal(Setup.MachinePathAction.None, Setup.ResolveMachinePathAction(packaged: true, pathHasProgramDir: false, sharedPc: false));
        Assert.Equal(Setup.MachinePathAction.Remove, Setup.ResolveMachinePathAction(packaged: true, pathHasProgramDir: true, sharedPc: false, aliasReady: true));
        Assert.Equal(Setup.MachinePathAction.KeepWarnShadowed, Setup.ResolveMachinePathAction(packaged: true, pathHasProgramDir: true, sharedPc: false, aliasReady: false));
        Assert.Equal(Setup.MachinePathAction.KeepWarnShadowed, Setup.ResolveMachinePathAction(packaged: true, pathHasProgramDir: true, sharedPc: true, aliasReady: true));
        Assert.True(Setup.PathContainsDir(@"%SystemRoot%\system32;C:\Program Files\vmlab\", @"C:\Program Files\vmlab"));
        Assert.False(Setup.PathContainsDir(@"%SystemRoot%\system32", @"C:\Program Files\vmlab"));

        // M2 & L2: User alias readiness checks both expanded and unexpanded REG_EXPAND_SZ WindowsApps entries on User PATH.
        var userPathWithApps = $@"{localAppData}\Microsoft\WindowsApps;C:\tools";
        Assert.True(Setup.IsWindowsAppsInUserPath(userPathWithApps, localAppData));
        Assert.True(Setup.IsWindowsAppsInUserPath($@"{localAppData}\Microsoft\WindowsApps\", localAppData));
        var currentLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.True(Setup.IsWindowsAppsInUserPath(@"%LOCALAPPDATA%\Microsoft\WindowsApps;C:\tools", currentLocalAppData));
        Assert.False(Setup.IsWindowsAppsInUserPath(@"C:\tools", localAppData));
        Assert.True(Setup.IsUserAliasReady(winAppsExe, pfn, localAppData, userPathWithApps, p => p == sharedAlias ? validInfo : null));
        Assert.False(Setup.IsUserAliasReady(winAppsExe, pfn, localAppData, @"C:\tools", p => p == sharedAlias ? validInfo : null));
        Assert.False(Setup.IsUserAliasReady(winAppsExe, pfn, localAppData, userPathWithApps, _ => spoofedPfn));
        Assert.False(Setup.IsUserAliasReady(winAppsExe, pfn, localAppData, userPathWithApps, _ => null));

        // M2: NextStepMessage omits "already on PATH" when aliasReady is false on fresh packaged setup.
        var pkgNoAliasZero = Setup.NextStepMessage(imageCount: 0, isArm64: false, sharedPc: false, packaged: true, aliasReady: false);
        Assert.DoesNotContain("already on PATH", pkgNoAliasZero);
        Assert.Contains("vmlab image add --eval", pkgNoAliasZero);
        var pkgNoAliasImages = Setup.NextStepMessage(imageCount: 1, isArm64: false, sharedPc: false, packaged: true, aliasReady: false);
        Assert.DoesNotContain("ready in your terminal", pkgNoAliasImages);
        Assert.Contains("vmlab new", pkgNoAliasImages);

        // M1: Shadowed Machine PATH warnings never advise running unqualified 'vmlab setup'.
        var sharedWarn = Setup.ShadowedMachinePathWarning(sharedPc: true, aliasReady: true);
        Assert.Contains("Start Menu", sharedWarn);
        Assert.Contains(@"Microsoft\WindowsApps\vmlab.exe", sharedWarn);
        Assert.DoesNotContain("'vmlab setup'", sharedWarn);
        var disabledAliasWarn = Setup.ShadowedMachinePathWarning(sharedPc: false, aliasReady: false);
        Assert.Contains("Start Menu", disabledAliasWarn);
        Assert.Contains("execution alias", disabledAliasWarn);

        // H4: Shared-PC per-user MSIX note appears when packaged on shared PC or with --user.
        Assert.Null(Setup.PackagedSharedUserNote(packaged: false, addingUser: true, sharedPc: true));
        Assert.Null(Setup.PackagedSharedUserNote(packaged: true, addingUser: false, sharedPc: false));
        var addUserNote = Setup.PackagedSharedUserNote(packaged: true, addingUser: true, sharedPc: false);
        Assert.NotNull(addUserNote);
        Assert.Contains("per user", addUserNote);
        Assert.Contains("Add-AppxProvisionedPackage", addUserNote);
        Assert.Contains(Paths.Exe, addUserNote);
        Assert.NotNull(Setup.PackagedSharedUserNote(packaged: true, addingUser: false, sharedPc: true));

        // M4: Elevation arg forwarding appends --packaged once without duplicates, for both install and uninstall.
        Assert.True(Setup.ParseArgs(["--packaged"]).Packaged);
        Assert.False(Setup.ParseArgs([]).Packaged);
        Assert.Equal(["setup", "--standby", "off", "--user-sid", "S-1-5-21-1", "--packaged"],
            Setup.BuildInstallElevateArgs(["--standby", "off"], "S-1-5-21-1", packaged: true));
        Assert.Equal(["setup", "--packaged", "--user-sid", "S-1-5-21-1"],
            Setup.BuildInstallElevateArgs(["--packaged"], "S-1-5-21-1", packaged: true));
        Assert.Equal(["setup", "--user-sid", "S-1-5-21-1"],
            Setup.BuildInstallElevateArgs([], "S-1-5-21-1", packaged: false));
        Assert.Equal(["uninstall", "--force", "--packaged"],
            Setup.BuildUninstallElevateArgs(["--force"], packaged: true));
        Assert.Equal(["uninstall", "--packaged"],
            Setup.BuildUninstallElevateArgs(["--packaged"], packaged: true));
        Assert.Equal(["uninstall", "--purge"],
            Setup.BuildUninstallElevateArgs(["--purge"], packaged: false));

        // M4 & L1: Uninstall completion message and --help note Installed Apps for MSIX installs.
        Assert.Contains("Windows Installed Apps", Setup.UninstallMessage(purge: false, packaged: true));
        Assert.Contains("Windows Installed Apps", Setup.UninstallMessage(purge: true, packaged: true));
        Assert.DoesNotContain("Windows Installed Apps", Setup.UninstallMessage(purge: false, packaged: false));
        Assert.Contains("Installed Apps", Help.ForCommand("uninstall")!);

        // NextStepMessage: fresh MSIX omits "Open a new terminal", migrated MSIX (removedOldPath) advises opening a new terminal.
        var pkgWithImages = Setup.NextStepMessage(imageCount: 1, isArm64: false, sharedPc: false, packaged: true);
        Assert.Contains("vmlab new", pkgWithImages);
        Assert.DoesNotContain("Open a new terminal", pkgWithImages);

        var pkgMigratedWithImages = Setup.NextStepMessage(imageCount: 1, isArm64: false, sharedPc: false, packaged: true, removedOldPath: true);
        Assert.Contains("Open a new terminal", pkgMigratedWithImages);
        Assert.Contains("replaces the old PATH entry", pkgMigratedWithImages);

        var pkgZeroX64 = Setup.NextStepMessage(imageCount: 0, isArm64: false, sharedPc: false, packaged: true);
        Assert.Contains("already on PATH", pkgZeroX64);
        Assert.Contains("vmlab image add --eval", pkgZeroX64);
        Assert.DoesNotContain("Open a new terminal", pkgZeroX64);
        Assert.DoesNotContain("added to PATH", pkgZeroX64);

        var pkgMigratedZeroX64 = Setup.NextStepMessage(imageCount: 0, isArm64: false, sharedPc: false, packaged: true, removedOldPath: true);
        Assert.Contains("Open a new terminal", pkgMigratedZeroX64);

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
        int setupCalls = 0, shellCalls = 0;
        int rc = await Program.RunInteractiveInstallAsync(
            new StringReader("y\n"),
            stdout,
            new StringWriter(),
            a => { setupCalls++; Assert.Equal(["--no-next-step"], a); return 0; },
            packaged: true,
            probe: _ => Task.FromResult(new Program.InteractiveServiceStatus(
                Client.ServiceState.NotInstalled,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.NotReachable))),
            runShell: p => { Assert.True(p); shellCalls++; },
            getPackagedPathNote: _ => null);
        Assert.Equal(0, rc);
        Assert.Equal(1, setupCalls);
        Assert.Equal(1, shellCalls);
        Assert.Contains("background service", stdout.ToString());
        Assert.DoesNotContain("add 'vmlab' to PATH", stdout.ToString());

        // Packaged WindowsApps path resolves to 'vmlab' in Help.SetupExecutable and Cli.FormatStatus prints a neutral mismatch note.
        Assert.Equal("vmlab", Help.SetupExecutable(winAppsExe));

        var ping = new JsonObject
        {
            ["version"] = "0.6.0",
            ["defaultImage"] = "default",
            ["images"] = new JsonArray(new JsonObject { ["name"] = "default" }),
        };
        var list = new JsonObject { ["standby"] = "off", ["vms"] = new JsonArray() };
        var status = Cli.FormatStatus(ping, list, cliVersion: "0.7.0", today: new DateTime(2026, 12, 11), processPath: winAppsExe, osArch: Architecture.X64);
        Assert.Contains("Note: CLI and service versions differ (this CLI is 0.7.0, service is 0.6.0). Run 'setup' from the newer package.", status);
        Assert.DoesNotContain("vmlab setup", status);
    }

    [Fact]
    public void BuildScriptRejectsMissingExeAndInvalidMakeAppx()
    {
        // M2: Invalid -ExplicitPath in Find-MakeAppx fails cleanly.
        var badMakeAppx = RunMsixFunctions(
            ["Find-MakeAppx"],
            @"try { Find-MakeAppx -ExplicitPath 'C:\nonexistent\makeappx.exe'; 'OK' } catch { 'ERR:' + $_.Exception.Message }");
        Assert.StartsWith("ERR:", badMakeAppx);
        Assert.Contains("not found", badMakeAppx, StringComparison.OrdinalIgnoreCase);

        // M3: Missing -X64Exe path fails cleanly.
        var missingX64 = RunScriptAllowFailure(ScriptPath, ["-X64Exe", @"C:\nonexistent\vmlab-x64.exe"]);
        Assert.NotEqual(0, missingX64.ExitCode);
        Assert.Contains("x64 executable not found", missingX64.Output, StringComparison.OrdinalIgnoreCase);

        // Missing -Arm64Exe path fails cleanly.
        var missingArm64 = RunScriptAllowFailure(ScriptPath, ["-Arm64Exe", @"C:\nonexistent\vmlab-arm64.exe"]);
        Assert.NotEqual(0, missingArm64.ExitCode);
        Assert.Contains("arm64 executable not found", missingArm64.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MakeAppxPacksSeparateX64AndArm64MsixAndUnpacksCleanly()
    {
        // M2: Reuse Find-MakeAppx from Build-Msix.ps1; fail in CI if makeappx.exe is missing.
        var makeAppx = TryFindMakeAppxViaScript();
        bool inCi = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        if (makeAppx is null)
        {
            Assert.False(inCi, "Windows SDK makeappx.exe must be available on CI runners.");
            return;
        }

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
            var dualOut = Path.Combine(tmp, "dual-out");
            var workSingle = Path.Combine(tmp, "work-single");
            var workDual = Path.Combine(tmp, "work-dual");
            XNamespace f = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";

            // 1. Single-arch x64 .msix build with explicit -MakeAppxPath
            RunScript(ScriptPath, [
                "-Version", "0.7.0-rc1",
                "-Publisher", "CN=vmlab-test",
                "-X64Exe", x64Exe,
                "-OutDir", singleOut,
                "-WorkDir", workSingle,
                "-MakeAppxPath", makeAppx,
            ]);
            var singleMsix = Path.Combine(singleOut, "vmlab-x64.msix");
            Assert.True(File.Exists(singleMsix));
            Assert.False(File.Exists(Path.Combine(singleOut, "vmlab-arm64.msix")));
            Assert.Empty(Directory.GetFiles(singleOut, "*.msixbundle"));

            var unpackedSingle = Path.Combine(tmp, "unpacked-single");
            RunTool(makeAppx, ["unpack", "/p", singleMsix, "/d", unpackedSingle, "/o"]);
            Assert.True(File.Exists(Path.Combine(unpackedSingle, "vmlab.exe")));
            Assert.True(File.Exists(Path.Combine(unpackedSingle, "AppxManifest.xml")));
            Assert.True(File.Exists(Path.Combine(unpackedSingle, "Assets", "Square44x44Logo.png")));
            Assert.True(File.Exists(Path.Combine(unpackedSingle, "Assets", "Square150x150Logo.png")));
            Assert.True(File.Exists(Path.Combine(unpackedSingle, "Assets", "StoreLogo.png")));
            var singleManifest = XDocument.Load(Path.Combine(unpackedSingle, "AppxManifest.xml"));
            Assert.Equal("x64", (string?)singleManifest.Root!.Element(f + "Identity")!.Attribute("ProcessorArchitecture"));
            Assert.Equal("0.7.0.3001", (string?)singleManifest.Root!.Element(f + "Identity")!.Attribute("Version"));

            // 2. Separate x64 + arm64 .msix build omitting -MakeAppxPath so Find-MakeAppx auto-discovery is tested end-to-end.
            RunScript(ScriptPath, [
                "-Version", "0.7.0",
                "-Publisher", "CN=vmlab-test",
                "-X64Exe", x64Exe,
                "-Arm64Exe", arm64Exe,
                "-OutDir", dualOut,
                "-WorkDir", workDual,
            ]);
            Assert.Empty(Directory.GetFiles(dualOut, "*.msixbundle"));

            foreach (var arch in new[] { "x64", "arm64" })
            {
                var msixPath = Path.Combine(dualOut, $"vmlab-{arch}.msix");
                Assert.True(File.Exists(msixPath), $"Expected {msixPath} to exist.");

                var unpacked = Path.Combine(tmp, $"unpacked-{arch}");
                RunTool(makeAppx, ["unpack", "/p", msixPath, "/d", unpacked, "/o"]);
                Assert.True(File.Exists(Path.Combine(unpacked, "vmlab.exe")));
                Assert.True(File.Exists(Path.Combine(unpacked, "AppxManifest.xml")));
                Assert.True(File.Exists(Path.Combine(unpacked, "Assets", "Square44x44Logo.png")));
                Assert.True(File.Exists(Path.Combine(unpacked, "Assets", "Square150x150Logo.png")));
                Assert.True(File.Exists(Path.Combine(unpacked, "Assets", "StoreLogo.png")));

                var manifest = XDocument.Load(Path.Combine(unpacked, "AppxManifest.xml"));
                var identity = manifest.Root!.Element(f + "Identity")!;
                Assert.Equal(arch, (string?)identity.Attribute("ProcessorArchitecture"));
                Assert.Equal("0.7.0.10000", (string?)identity.Attribute("Version"));
                Assert.Equal("CN=vmlab-test", (string?)identity.Attribute("Publisher"));
            }

            // M3: Relative -WorkDir and -OutDir work even when PowerShell $PWD differs from [Environment]::CurrentDirectory.
            var relSubdir = Path.Combine(tmp, "rel-cwd");
            Directory.CreateDirectory(relSubdir);
            var scriptEsc = ScriptPath.Replace("'", "''");
            var x64Esc = x64Exe.Replace("'", "''");
            var relCwdEsc = relSubdir.Replace("'", "''");
            Ps.RunCode($"Set-Location -LiteralPath '{relCwdEsc}'; & '{scriptEsc}' -Version '0.7.0' -Publisher 'CN=vmlab-test' -X64Exe '{x64Esc}' -OutDir 'rel-out' -WorkDir 'rel-work' | Out-Null");
            Assert.True(File.Exists(Path.Combine(relSubdir, "rel-out", "vmlab-x64.msix")));
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    static (int ExitCode, string Output) RunScriptAllowFailure(string script, string[] args)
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
        return (p.ExitCode, stdout + "\n" + stderr);
    }

    static void RunScript(string script, string[] args)
    {
        var (exitCode, output) = RunScriptAllowFailure(script, args);
        Assert.True(exitCode == 0, $"Script failed (exit {exitCode}):\n{output}");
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
