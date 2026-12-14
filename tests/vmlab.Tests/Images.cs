using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public class Images
{
    [Fact]
    public void AVmlab04ConfigBecomesTheDefaultImageWithItsOwnFile()
    {
        var c = Config.Parse("""{"allowedSids":["S-1-5-21-1"],"password":"pw1","evalExpires":"2027-03-05"}""");
        var d = Assert.Single(c.Images);
        Assert.Equal(("default", "master.vhdx", "pw1", "vmlab", "2027-03-05"), (d.Key, d.Value.File, d.Value.Password, d.Value.AdminUser, d.Value.EvalExpires));
        Assert.Equal("default", c.DefaultImage);
    }

    [Fact]
    public void NamedImagesRoundTrip()
    {
        var c = Config.Parse("""{"allowedSids":[],"defaultImage":"w10","images":{"w10":{"file":"w10.vhdx","password":"a","adminUser":" vmlab-admin ","windows":"Windows 10 Enterprise LTSC 2021, 19044.1288"},"default":{"file":"master.vhdx","password":"b"},"empty":{"file":"e.vhdx","password":"c","adminUser":""},"nullAu":{"file":"n.vhdx","password":"d","adminUser":null},"ws":{"file":"w.vhdx","password":"e","adminUser":"   "}}}""");
        Assert.Equal("w10", c.DefaultImage);
        Assert.Equal("Windows 10 Enterprise LTSC 2021, 19044.1288", c.Image("W10").Windows);   // names ignore case
        Assert.Equal("vmlab-admin", c.Image("w10").AdminUser);
        Assert.Equal("vmlab", c.Image("default").AdminUser);
        Assert.Equal("vmlab", c.Image("empty").AdminUser);
        Assert.Equal("vmlab", c.Image("nullAu").AdminUser);
        Assert.Equal("vmlab", c.Image("ws").AdminUser);
        Assert.Throws<ArgumentException>(() => c.Image("nope"));

        // Directly exercise Config.ToJson() fallback when an in-memory ImageInfo has blank AdminUser.
        c.Images["blank"] = new ImageInfo { File = "blank.vhdx", Password = "f", AdminUser = "  " };
        var roundTripped = Config.Parse(c.ToJson());
        Assert.Equal("vmlab-admin", roundTripped.Image("w10").AdminUser);
        Assert.Equal("vmlab", roundTripped.Image("default").AdminUser);
        Assert.Equal("vmlab", roundTripped.Image("blank").AdminUser);
        Assert.Null(roundTripped.Standby);

        c.Standby = false;
        Assert.False(Config.Parse(c.ToJson()).Standby);
    }

    [Fact]
    public void ImageSavePreservesSourceAdminUser()
    {
        var c = new Config();
        c.Images["modern"] = new ImageInfo { File = "modern.vhdx", Password = "p1", AdminUser = ImageInfo.CurrentAdminUser, Windows = "Win 11" };
        c.Images["legacy"] = new ImageInfo { File = "legacy.vhdx", Password = "p2", AdminUser = ImageInfo.LegacyAdminUser, Windows = "Win 10" };

        PipeServer.RecordSavedImage(c, "modern", "modern-saved", "modern-saved.vhdx", "S-1-5-21-1");
        PipeServer.RecordSavedImage(c, "legacy", "legacy-saved", "legacy-saved.vhdx", "S-1-5-21-1");

        Assert.Equal("vmlab-admin", c.Image("modern-saved").AdminUser);
        Assert.Equal("p1", c.Image("modern-saved").Password);
        Assert.Equal("vmlab", c.Image("legacy-saved").AdminUser);
        Assert.Equal("p2", c.Image("legacy-saved").Password);
    }

    [Fact]
    public void ImageLineFlagsLegacyAdminDesktopOnly()
    {
        var legacy = Cli.ImageLine(new JsonObject { ["name"] = "old", ["default"] = true, ["windows"] = "Win 11", ["sizeGB"] = 18.0, ["vms"] = 0, ["adminUser"] = "vmlab", ["exists"] = true });
        var modern = Cli.ImageLine(new JsonObject { ["name"] = "new", ["default"] = false, ["windows"] = "Win 11", ["sizeGB"] = 18.0, ["vms"] = 0, ["adminUser"] = "vmlab-admin", ["exists"] = true });
        Assert.Contains("(legacy admin desktop)", legacy);
        Assert.DoesNotContain("(legacy admin desktop)", modern);
    }

    [Theory]
    [InlineData("default", true)]
    [InlineData("win10-ltsc.2021", true)]
    [InlineData("a", false)]
    [InlineData("..\\x", false)]
    [InlineData("has space", false)]
    public void ImageNames(string name, bool ok) => Assert.Equal(ok, Config.ValidName(name));

    [Fact]
    public void StandbyDefaultsOnForSingleUserOffForSharedHostsAndRespectsOverride()
    {
        Assert.True(Config.Parse("""{"allowedSids":["S-1-5-21-1"]}""").EffectiveStandby);
        Assert.False(Config.Parse("""{"allowedSids":["S-1-5-21-1","S-1-5-21-2"]}""").EffectiveStandby);
        Assert.False(Config.Parse("""{"allowedSids":["S-1-5-21-1"],"standby":false}""").EffectiveStandby);
        Assert.True(Config.Parse("""{"allowedSids":["S-1-5-21-1","S-1-5-21-2"],"standby":true}""").EffectiveStandby);
    }

    [Theory]
    [InlineData("--standby")]
    [InlineData("--standby", "--force")]
    [InlineData("--standby", "maybe")]
    [InlineData("--standby=off")]
    [InlineData("--standy", "off")]
    [InlineData("--unknown-flag")]
    public void SetupRejectsMissingInvalidOrUnknownFlags(params string[] args) =>
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(args));

    [Theory]
    [InlineData(null)]
    [InlineData(true, "--standby", "on")]
    [InlineData(true, "--standby", "true")]
    [InlineData(false, "--standby", "off")]
    [InlineData(false, "--standby", "false")]
    [InlineData(false, "--standby", "off", "--user-sid", "S-1-5-21-1", "--log-pipe", "vmlab-setup-123", "--log-pid", "456")]
    public void SetupParsesValidStandbyValues(bool? expected, params string[] args)
    {
        var opts = Setup.ParseArgs(args);
        Assert.Equal(expected, opts.Standby);
    }

    [Theory]
    [InlineData("--eval")]
    [InlineData("--image", "win11.iso")]
    [InlineData("--name", "win11")]
    [InlineData("--provision", "tools.ps1")]
    [InlineData("--force")]
    public void SetupRejectsLegacyImageBuildingFlagsWithImageAddHint(params string[] args)
    {
        var exX64 = Assert.Throws<ArgumentException>(() => Setup.ParseArgs(args, isArm64: false));
        Assert.Contains("vmlab image add --eval", exX64.Message);

        var exArm = Assert.Throws<ArgumentException>(() => Setup.ParseArgs(args, isArm64: true));
        Assert.Contains("vmlab image add --source <windows-arm64.iso>", exArm.Message);
        Assert.DoesNotContain("add --eval", exArm.Message);
    }

    [Fact]
    public void SetupNextStepAndEmptyConfigPointToImageAdd()
    {
        var x64Zero = Setup.NextStepMessage(0, isArm64: false);
        Assert.Contains("vmlab image add --eval", x64Zero);
        Assert.Contains("vmlab image add --source <windows.iso>", x64Zero);
        Assert.Contains("no admin", x64Zero);

        var x64Shared = Setup.NextStepMessage(0, isArm64: false, sharedPc: true);
        Assert.Contains("Administrator terminal", x64Shared);
        Assert.DoesNotContain("no admin", x64Shared);

        var armZero = Setup.NextStepMessage(0, isArm64: true);
        Assert.Contains("vmlab image add --source <windows-arm64.iso>", armZero);
        Assert.DoesNotContain("--eval", armZero);

        var hasImages = Setup.NextStepMessage(1, isArm64: false);
        Assert.Contains("vmlab new", hasImages);

        var emptyCfg = new Config();
        var ex = Assert.Throws<ArgumentException>(() => emptyCfg.Image("default"));
        Assert.Contains("vmlab image add --eval", ex.Message);
        Assert.Contains("vmlab image add --source", ex.Message);
    }

    [Fact]
    public void ServiceVerbsStandbyRulesAndProvisionRequestParsingIncludeImageAdd()
    {
        Assert.Contains("image-add", PipeServer.Verbs);
        Assert.True(PipeServer.ShouldCancelStandbyForVerb("image-add", 16L << 30));
        Assert.False(PipeServer.ShouldCancelStandbyForVerb("image-add", 32L << 30));
        Assert.True(PipeServer.ShouldScheduleStandbyReplenish("image-add"));

        Assert.Null(PipeServer.ParseProvisionFromRequest(new JsonObject { ["verb"] = "image-add" }));
        var parsed = PipeServer.ParseProvisionFromRequest(new JsonObject
        {
            ["provisionName"] = "tools.ps1",
            ["provisionExt"] = ".ps1",
            ["provisionContentBase64"] = "dGVzdA==",
        });
        Assert.NotNull(parsed);
        Assert.Equal(("tools.ps1", ".ps1", "dGVzdA=="), (parsed!.FileName, parsed.Extension, parsed.ContentBase64));

        Assert.Throws<ArgumentException>(() => PipeServer.ParseProvisionFromRequest(new JsonObject { ["provisionName"] = "tools.ps1" }));
        Assert.Throws<ArgumentException>(() => PipeServer.ParseProvisionFromRequest(new JsonObject { ["provisionName"] = "tools.ps1", ["provisionExt"] = ".ps1" }));
    }

    [Fact]
    public void ImageBuilderValidatesReadsAndStagesProvisionPayloadsWithSizeCap()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-prov-").FullName;
        var work = Directory.CreateTempSubdirectory("vmlab-prov-work-").FullName;
        try
        {
            foreach (var (fileName, expectedExt) in new[]
            {
                ("clean.ps1", ".ps1"),
                ("dev-box.dsc.yaml", ".dsc.yaml"),
                ("UPPER.DSC.YAML", ".dsc.yaml"),
                ("tools.winget", ".winget"),
                ("setup.yaml", ".yaml"),
            })
            {
                var p = Path.Combine(dir, fileName);
                var bomBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes($"# {fileName}")).ToArray();
                File.WriteAllBytes(p, bomBytes);
                var validated = ImageBuilder.ValidateProvisionFile(p);
                Assert.Equal(Path.GetFullPath(p), validated.FullPath);
                Assert.Equal(expectedExt, validated.Extension);

                var payload = ImageBuilder.ReadProvisionFile(p);
                Assert.Equal(fileName, payload.FileName);
                Assert.Equal(expectedExt, payload.Extension);

                var staged = ImageBuilder.StageProvisionPayload(payload.FileName, payload.Extension, payload.ContentBase64, work);
                Assert.Equal(Path.Combine(work, "provision" + expectedExt), staged);
                Assert.Equal(bomBytes, File.ReadAllBytes(staged));
            }

            // Size cap enforced both client-side and service-side.
            var bigFile = Path.Combine(dir, "huge.ps1");
            File.WriteAllBytes(bigFile, new byte[2048]);
            var exClientCap = Assert.Throws<ArgumentException>(() => ImageBuilder.ReadProvisionFile(bigFile, maxBytes: 1024));
            Assert.Contains("too large", exClientCap.Message);

            var exServerCap = Assert.Throws<ArgumentException>(() =>
                ImageBuilder.StageProvisionPayload("huge.ps1", ".ps1", Convert.ToBase64String(new byte[2048]), work, maxBytes: 1024));
            Assert.Contains("too large", exServerCap.Message);

            // Service-side rejects path traversal, invalid base64, mismatched extension, and unsupported extension.
            Assert.Throws<ArgumentException>(() => ImageBuilder.StageProvisionPayload(@"..\evil.ps1", ".ps1", "dGVzdA==", work));
            Assert.Throws<ArgumentException>(() => ImageBuilder.StageProvisionPayload(@"sub\evil.ps1", ".ps1", "dGVzdA==", work));
            Assert.Throws<ArgumentException>(() => ImageBuilder.StageProvisionPayload("evil.ps1:ads", ".ps1", "dGVzdA==", work));
            Assert.Throws<ArgumentException>(() => ImageBuilder.StageProvisionPayload("evil.txt", ".ps1", "dGVzdA==", work));
            Assert.Throws<ArgumentException>(() => ImageBuilder.StageProvisionPayload("evil.bat", ".bat", "dGVzdA==", work));
            Assert.Throws<ArgumentException>(() => ImageBuilder.StageProvisionPayload("evil.ps1", ".ps1", "not-base64!!!", work));

            var withProv = ImageBuilder.BuildImageArgs(@"C:\work\build-image.ps1", @"C:\iso\win.iso", @"C:\out\img.vhdx", @"C:\work\password.txt", @"C:\work\provision.dsc.yaml", "dev-box.dsc.yaml", "vmlab-image-build-123456", "deadbeef", allowImageBcdboot: true);
            Assert.Contains("-Provision", withProv);
            Assert.Contains(@"C:\work\provision.dsc.yaml", withProv);
            Assert.Contains("-ProvisionName", withProv);
            Assert.Contains("dev-box.dsc.yaml", withProv);
            Assert.Contains("-BuildVmName", withProv);
            Assert.Contains("vmlab-image-build-123456", withProv);
            Assert.Contains("-HiveSuffix", withProv);
            Assert.Contains("deadbeef", withProv);
            Assert.Contains("-AllowImageBcdboot", withProv);

            var withoutProv = ImageBuilder.BuildImageArgs(@"C:\work\build-image.ps1", @"C:\iso\win.iso", @"C:\out\img.vhdx", @"C:\work\password.txt");
            Assert.DoesNotContain("-Provision", withoutProv);
            Assert.DoesNotContain("-ProvisionName", withoutProv);
            Assert.DoesNotContain("-BuildVmName", withoutProv);
            Assert.DoesNotContain("-HiveSuffix", withoutProv);
            Assert.DoesNotContain("-AllowImageBcdboot", withoutProv);
        }
        finally
        {
            Directory.Delete(dir, true);
            Directory.Delete(work, true);
        }
    }

    [Fact]
    public void ImageBuilderValidateProvisionAndSourceRejectMissingUnsupportedUncDirectoryAndLinks()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-prov-bad-").FullName;
        var work = Directory.CreateTempSubdirectory("vmlab-prov-bad-work-").FullName;
        var targetDir = Path.Combine(dir, "target");
        var juncDir = Path.Combine(dir, "junc");
        var juncNamedPs1 = Path.Combine(dir, "junc.ps1");
        var juncNamedIso = Path.Combine(dir, "junc.iso");
        try
        {
            Directory.CreateDirectory(targetDir);
            var targetFile = Path.Combine(targetDir, "real.ps1");
            File.WriteAllText(targetFile, "Write-Output 'ok'");
            var targetIso = Path.Combine(targetDir, "win11.iso");
            File.WriteAllText(targetIso, "iso-bytes");

            // Missing files
            Assert.Throws<FileNotFoundException>(() => ImageBuilder.ValidateProvisionFile(Path.Combine(dir, "missing.ps1")));
            Assert.Throws<FileNotFoundException>(() => ImageBuilder.ValidateLocalSourcePath(Path.Combine(dir, "missing.iso")));

            // UNC, verbatim (\\?\), and device (\\.\) paths must be rejected before touching the filesystem.
            foreach (var remote in new[]
            {
                @"\\server\share\provision.ps1",
                @"\\?\C:\provision.ps1",
                @"\\?\UNC\server\share\provision.ps1",
                @"\\.\C:\provision.ps1",
                "//server/share/provision.ps1",
            })
            {
                var exUnc = Assert.Throws<ArgumentException>(() => ImageBuilder.ValidateProvisionFile(remote));
                Assert.Contains("local file path", exUnc.Message, StringComparison.OrdinalIgnoreCase);
            }
            foreach (var remoteIso in new[] { @"\\server\share\win.iso", @"\\.\C:\win.iso", @"\\?\C:\win.iso" })
            {
                var exUnc = Assert.Throws<ArgumentException>(() => ImageBuilder.ValidateLocalSourcePath(remoteIso));
                Assert.Contains("local file path", exUnc.Message, StringComparison.OrdinalIgnoreCase);
            }

            // Unsupported extensions and malformed names
            foreach (var bad in new[] { "notes.txt", "cfg.yml", "run.bat", "script.ps1.txt", "noext", ".ps1", "foo.txt:bar.ps1" })
            {
                var p = Path.Combine(dir, bad);
                if (!bad.Contains(':')) File.WriteAllText(p, "x");
                Assert.Throws<ArgumentException>(() => ImageBuilder.ValidateProvisionFile(p));
            }
            foreach (var badSrc in new[] { "win.exe", "win.img", "win.txt", "win.vhd", ".iso", "foo.txt:bar.iso" })
            {
                var p = Path.Combine(dir, badSrc);
                if (!badSrc.Contains(':')) File.WriteAllText(p, "x");
                Assert.Throws<ArgumentException>(() => ImageBuilder.ValidateLocalSourcePath(p));
            }

            // Directories with valid extension
            var dirAsPs1 = Path.Combine(dir, "folder.ps1");
            Directory.CreateDirectory(dirAsPs1);
            Assert.Contains("directory", Assert.Throws<ArgumentException>(() => ImageBuilder.ValidateProvisionFile(dirAsPs1)).Message, StringComparison.OrdinalIgnoreCase);

            var dirAsIso = Path.Combine(dir, "folder.iso");
            Directory.CreateDirectory(dirAsIso);
            Assert.Contains("directory", Assert.Throws<ArgumentException>(() => ImageBuilder.ValidateLocalSourcePath(dirAsIso)).Message, StringComparison.OrdinalIgnoreCase);

            // Directory junctions work without admin rights and exercise both leaf LinkTarget and ancestor LinkTarget checks.
            foreach (var (link, tgt) in new[] { (juncDir, targetDir), (juncNamedPs1, targetDir), (juncNamedIso, targetDir) })
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{tgt}\"") { CreateNoWindow = true, UseShellExecute = false })!;
                p.WaitForExit();
                Assert.Equal(0, p.ExitCode);
            }

            Assert.Contains("link", Assert.Throws<ArgumentException>(() => ImageBuilder.ValidateProvisionFile(juncNamedPs1)).Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("link", Assert.Throws<ArgumentException>(() => ImageBuilder.ValidateProvisionFile(Path.Combine(juncDir, "real.ps1"))).Message, StringComparison.OrdinalIgnoreCase);
            Assert.Throws<ArgumentException>(() => ImageBuilder.ReadProvisionFile(Path.Combine(juncDir, "real.ps1")));

            Assert.Contains("link", Assert.Throws<ArgumentException>(() => ImageBuilder.ValidateLocalSourcePath(juncNamedIso)).Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("link", Assert.Throws<ArgumentException>(() => ImageBuilder.ValidateLocalSourcePath(Path.Combine(juncDir, "win11.iso"))).Message, StringComparison.OrdinalIgnoreCase);
            Assert.Throws<ArgumentException>(() => ImageBuilder.OpenVerifiedSourceStream(Path.Combine(juncDir, "win11.iso")));

            // Valid local source opens, copies cleanly, enforces free disk space (ISO and VHDX), and deletes partial file on cancel.
            var (stream, leaf, ext) = ImageBuilder.OpenVerifiedSourceStream(targetIso);
            using (stream)
            {
                Assert.Equal("win11.iso", leaf);
                Assert.Equal(".iso", ext);
                var staged = ImageBuilder.CopySourceStream(stream, stream.Length, Path.Combine(work, "source.iso"), leaf, isIso: true, progress: null, CancellationToken.None, freeSpaceOverride: 100L << 30);
                Assert.Equal("iso-bytes", File.ReadAllText(staged));
            }

            // M7: VHDX space formula (total + 25 GB direct target headroom, no double copy).
            using (var vhdxMem = new MemoryStream(Encoding.UTF8.GetBytes("vhdx-bytes")))
            {
                var stagedVhdx = ImageBuilder.CopySourceStream(vhdxMem, vhdxMem.Length, Path.Combine(work, "direct.tmp.vhdx"), "win11.vhdx", isIso: false, progress: null, CancellationToken.None, freeSpaceOverride: 30L << 30);
                Assert.Equal("vhdx-bytes", File.ReadAllText(stagedVhdx));
            }
            using (var vhdxLow = new MemoryStream(new byte[16]))
                Assert.Throws<IOException>(() =>
                    ImageBuilder.CopySourceStream(vhdxLow, 16, Path.Combine(work, "lowspace.vhdx"), "win11.vhdx", isIso: false, progress: null, CancellationToken.None, freeSpaceOverride: 10L << 30));

            // M7: OpenVerifiedHandle directly rejects non-disk device handles and path mismatches.
            Assert.Throws<ArgumentException>(() => ImageBuilder.OpenVerifiedHandle(@"\\.\NUL", @"\\.\NUL", "--source"));
            Assert.Throws<ArgumentException>(() => ImageBuilder.OpenVerifiedHandle(Path.Combine(juncDir, "win11.iso"), Path.Combine(juncDir, "win11.iso"), "--source"));

            // Insufficient disk space rejected before writing.
            using var tinyMem = new MemoryStream(new byte[16]);
            Assert.Throws<IOException>(() =>
                ImageBuilder.CopySourceStream(tinyMem, 16, Path.Combine(work, "lowspace.iso"), "win11.iso", isIso: true, progress: null, CancellationToken.None, freeSpaceOverride: 10L << 30));

            // Cancellation deletes partial staged file.
            using var cancelCts = new CancellationTokenSource();
            cancelCts.Cancel();
            using var cancelMem = new MemoryStream(new byte[16]);
            var cancelDst = Path.Combine(work, "cancelled.iso");
            Assert.Throws<OperationCanceledException>(() =>
                ImageBuilder.CopySourceStream(cancelMem, 16, cancelDst, "win11.iso", isIso: true, progress: null, cancelCts.Token, freeSpaceOverride: 100L << 30));
            Assert.False(File.Exists(cancelDst));
        }
        finally
        {
            if (Directory.Exists(juncDir)) Directory.Delete(juncDir);
            if (Directory.Exists(juncNamedPs1)) Directory.Delete(juncNamedPs1);
            if (Directory.Exists(juncNamedIso)) Directory.Delete(juncNamedIso);
            Directory.Delete(dir, true);
            Directory.Delete(work, true);
        }
    }

    [Fact]
    public async Task StageSourceAsClientStreamsOverLoopbackPipeToIsoStageOrDirectVhdxTarget()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-pipe-src-").FullName;
        var isoStage = Path.Combine(dir, "iso-stage");
        var vhdxDirect = Path.Combine(dir, ".custom.tmp.vhdx");
        try
        {
            var srcIso = Path.Combine(dir, "win11.iso");
            var srcVhdx = Path.Combine(dir, "win11.vhdx");
            File.WriteAllText(srcIso, "loopback-iso-data");
            File.WriteAllText(srcVhdx, "loopback-vhdx-data");

            async Task<string> RunPipeStage(string sourcePath)
            {
                var pipeName = "vmlab-test-stage-" + Guid.NewGuid().ToString("N");
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                var clientTask = Task.Run(async () =>
                {
                    using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
                    await client.ConnectAsync(5000);
                    await client.WriteAsync(new byte[] { 1 });
                    await client.FlushAsync();
                    var ack = new byte[1];
                    _ = await client.ReadAsync(ack);
                });
                await server.WaitForConnectionAsync();
                var b = new byte[1];
                Assert.Equal(1, await server.ReadAsync(b));
                try
                {
                    return ImageBuilder.StageSourceAsClient(server, sourcePath, isoStage, vhdxDirect, progress: null, CancellationToken.None, freeSpaceOverride: 100L << 30);
                }
                finally
                {
                    await server.WriteAsync(new byte[] { 2 });
                    await clientTask;
                }
            }

            var stagedIso = await RunPipeStage(srcIso);
            Assert.Equal(Path.Combine(isoStage, "source.iso"), stagedIso);
            Assert.Equal("loopback-iso-data", File.ReadAllText(stagedIso));

            var stagedVhdx = await RunPipeStage(srcVhdx);
            Assert.Equal(vhdxDirect, stagedVhdx);
            Assert.Equal("loopback-vhdx-data", File.ReadAllText(stagedVhdx));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ImageBuilderAuthorizationEnforcesAdminSourceSharedPcDefaultAndMultiUserOwnership()
    {
        const string alice = "S-1-5-21-1-1001";
        const string bob = "S-1-5-21-1-1002";

        // C1/C3: Single-user PC: non-admin can use --eval (with or without --provision), but --source ALWAYS requires admin.
        var singleCfg = new Config { AllowedSids = [alice] };
        singleCfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = alice };
        singleCfg.Images["legacy"] = new ImageInfo { File = "legacy.vhdx", Password = "p", Owner = null };

        ImageBuilder.AuthorizeImageAdd(singleCfg, eval: true, hasSource: false, "win11", force: false, alice, isAdmin: false, hasProvision: true, osArch: Architecture.X64);
        var singleSrcBlocked = Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(singleCfg, eval: false, hasSource: true, "win11", force: false, alice, isAdmin: false, osArch: Architecture.X64));
        Assert.Contains("administrator", singleSrcBlocked.Message, StringComparison.OrdinalIgnoreCase);
        ImageBuilder.AuthorizeImageAdd(singleCfg, eval: false, hasSource: true, "win11", force: false, alice, isAdmin: true, osArch: Architecture.X64);

        // Existing image with disk file present fails without --force.
        Assert.Contains("--force", Assert.Throws<InvalidOperationException>(() =>
            ImageBuilder.AuthorizeImageAdd(singleCfg, eval: true, hasSource: false, "default", force: false, alice, isAdmin: false, osArch: Architecture.X64, fileExists: _ => true)).Message);
        // Existing own image and legacy null-owner image on single-user PC succeed with --force.
        ImageBuilder.AuthorizeImageAdd(singleCfg, eval: true, hasSource: false, "default", force: true, alice, isAdmin: false, osArch: Architecture.X64);
        ImageBuilder.AuthorizeImageAdd(singleCfg, eval: true, hasSource: false, "legacy", force: true, alice, isAdmin: false, osArch: Architecture.X64);

        // H4 + L3: Shared multi-user PC with 0 images: non-admin cannot claim machine-wide default or use --provision;
        // 0-image error must not suggest '--name'. Admin can create the first image.
        var sharedEmpty = new Config { AllowedSids = [alice, bob] };
        var zeroErr = Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(sharedEmpty, eval: true, hasSource: false, "default", force: false, bob, isAdmin: false, osArch: Architecture.X64));
        Assert.DoesNotContain("--name", zeroErr.Message);
        Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(sharedEmpty, eval: true, hasSource: false, "bob-img", force: false, bob, isAdmin: false, osArch: Architecture.X64));
        ImageBuilder.AuthorizeImageAdd(sharedEmpty, eval: true, hasSource: false, "default", force: false, bob, isAdmin: true, hasProvision: true, osArch: Architecture.X64);

        // M2: A single allowlisted Windows group SID does NOT equal the caller's user SID, so it is treated as a shared PC.
        var groupCfg = new Config { AllowedSids = ["S-1-5-21-1-513"] };
        groupCfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = null };
        Assert.False(ImageBuilder.IsSingleUserForCaller(groupCfg, alice));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(groupCfg, eval: true, hasSource: false, "alice-img", force: false, alice, isAdmin: false, hasProvision: true, osArch: Architecture.X64));
        Assert.Throws<UnauthorizedAccessException>(() =>
            PipeServer.ApplyImageDefault(groupCfg, "default", alice, admin: false));
        // True single-user and elevated admin can call ApplyImageDefault.
        PipeServer.ApplyImageDefault(singleCfg, "legacy", alice, admin: false);
        Assert.Equal("legacy", singleCfg.DefaultImage);
        PipeServer.ApplyImageDefault(groupCfg, "default", alice, admin: true);

        // Shared multi-user PC with existing images: non-admin --source, --provision, and default replace are blocked;
        // non-admin --eval for a new custom image name (without --provision) is allowed.
        var sharedCfg = new Config { AllowedSids = [alice, bob] };
        sharedCfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = alice };
        sharedCfg.Images["alice-img"] = new ImageInfo { File = "alice-img.vhdx", Password = "p", Owner = alice };
        sharedCfg.Images["legacy-img"] = new ImageInfo { File = "legacy-img.vhdx", Password = "p", Owner = null };

        Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: false, hasSource: true, "bob-img", force: false, bob, isAdmin: false, osArch: Architecture.X64));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "bob-eval", force: false, bob, isAdmin: false, hasProvision: true, osArch: Architecture.X64));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "default", force: true, alice, isAdmin: false, osArch: Architecture.X64));
        ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: false, hasSource: true, "bob-img", force: false, bob, isAdmin: true, osArch: Architecture.X64);
        ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "bob-eval", force: false, bob, isAdmin: false, hasProvision: false, osArch: Architecture.X64);

        // Non-admin Bob cannot replace Alice's image or legacy null-owner image on shared PC, even with --force.
        Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "alice-img", force: true, bob, isAdmin: false, osArch: Architecture.X64));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "legacy-img", force: true, bob, isAdmin: false, osArch: Architecture.X64));
        // Admin can replace Alice's image with --force.
        ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "alice-img", force: true, bob, isAdmin: true, osArch: Architecture.X64);

        // VM deletion protection: Alice owns the image, but Bob has a VM built from it -> Alice cannot delete Bob's VM even with --force,
        // and Bob's VM name is NOT leaked in the error message.
        var mixedVms = new[]
        {
            new ImageBuilder.VmOwnerInfo(Guid.NewGuid(), "alice-vm", alice),
            new ImageBuilder.VmOwnerInfo(Guid.NewGuid(), "secret-bob-vm", bob),
        };
        var vmEx = Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeVmDeletionForReplace("alice-img", mixedVms, force: true, alice, isAdmin: false));
        Assert.Contains("another user", vmEx.Message);
        Assert.DoesNotContain("secret-bob-vm", vmEx.Message);

        // Alice CAN replace when only her own VMs use the image and --force is set; Admin CAN replace mixed VMs with --force.
        ImageBuilder.AuthorizeVmDeletionForReplace("alice-img", [mixedVms[0]], force: true, alice, isAdmin: false);
        ImageBuilder.AuthorizeVmDeletionForReplace("alice-img", mixedVms, force: true, alice, isAdmin: true);

        // ParseVmOwnerLines extracts SIDs from Notes cleanly.
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var parsedVms = ImageBuilder.ParseVmOwnerLines([$"{id1:D}|vm-a|vmlab;{alice}", $"{id2:D}|vm-legacy|vmlab", "bad-line"]);
        Assert.Equal(2, parsedVms.Length);
        Assert.Equal((id1, "vm-a", alice), (parsedVms[0].Id, parsedVms[0].Name, parsedVms[0].OwnerSid));
        Assert.Equal((id2, "vm-legacy", (string?)null), (parsedVms[1].Id, parsedVms[1].Name, parsedVms[1].OwnerSid));
    }

    [Fact]
    public void EvalUrlValidationEnforcesHttpsAndMicrosoftHost()
    {
        Eval.ValidateMicrosoftHttpsUrl(new Uri("https://go.microsoft.com/fwlink/?linkid=123"), "test");
        Eval.ValidateMicrosoftHttpsUrl(new Uri("https://software-static.download.prss.microsoft.com/db/win11.iso"), "test");
        Eval.ValidateMicrosoftHttpsUrl(new Uri("https://microsoft.com/en-us/eval"), "test");

        Assert.Throws<InvalidOperationException>(() => Eval.ValidateMicrosoftHttpsUrl(new Uri("http://go.microsoft.com/fwlink/?linkid=123"), "test"));
        Assert.Throws<InvalidOperationException>(() => Eval.ValidateMicrosoftHttpsUrl(new Uri("https://evil.example/win11.iso"), "test"));
        Assert.Throws<InvalidOperationException>(() => Eval.ValidateMicrosoftHttpsUrl(new Uri("https://evilmicrosoft.com/win11.iso"), "test"));
    }

    [Fact]
    public void OneAtATimeReleasesMutexCleanlyAndCleanupScriptsHandleHivesNotesAndUninstall()
    {
        // L2 + concurrency guard: OneAtATime rejects concurrent thread, and Dispose calls ReleaseMutex cleanly
        // (no AbandonedMutexException on next thread's WaitOne).
        var mutexName = "Local\\vmlab-test-lock-" + Guid.NewGuid().ToString("N");
        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        Exception? holderError = null;
        var holder = new Thread(() =>
        {
            try
            {
                using var m = Setup.OneAtATime(mutexName);
                held.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
            catch (Exception ex) { holderError = ex; }
        }) { IsBackground = true };
        holder.Start();
        try
        {
            Assert.True(held.Wait(TimeSpan.FromSeconds(15)));
            var ex = Assert.Throws<InvalidOperationException>(() => Setup.OneAtATime(mutexName));
            Assert.Contains("another vmlab setup, uninstall, or image build is running", ex.Message);
        }
        finally
        {
            release.Set();
            Assert.True(holder.Join(TimeSpan.FromSeconds(10)));
        }
        Assert.Null(holderError);
        using (var probe = new Mutex(false, mutexName))
        {
            // Clean ReleaseMutex means WaitOne(0) succeeds WITHOUT throwing AbandonedMutexException.
            Assert.True(probe.WaitOne(0));
            probe.ReleaseMutex();
        }

        // M1: CleanupBuildArtifacts verifies empty Notes + matching disk, unloads hives by suffix, dismounts VHD/ISO, deletes tmp VHDX.
        var dir = Directory.CreateTempSubdirectory("vmlab-cleanup-").FullName;
        try
        {
            var tmpVhd = Path.Combine(dir, ".default.tmp.vhdx");
            var stagedIso = Path.Combine(dir, "source.iso");
            File.WriteAllText(tmpVhd, "tmp");
            File.SetAttributes(tmpVhd, FileAttributes.ReadOnly);
            File.WriteAllText(stagedIso, "iso");

            // M1 + M7: CleanupBuildArtifacts isolates reg unload, checks empty Notes + matching disk, dismounts VHD/ISO, deletes tmp VHDX.
            string? capturedPs = null;
            var otherDisk = Path.Combine(dir, "other.vhdx");
            var harness = $$"""
                $script:events = [System.Collections.Generic.List[string]]::new()
                function Invoke-VmlabRegUnload([string]$k) { $script:events.Add("unload:$k"); 0 }
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  if ($Name -eq 'vmlab-image-build-abcdef') { [pscustomobject]@{ Name = $Name; State = 'Running'; Notes = '' } }
                  elseif ($Name -eq 'vmlab-image-build-tagged') { [pscustomobject]@{ Name = $Name; State = 'Running'; Notes = 'vmlab;S-1-5-21-1' } }
                  elseif ($Name -eq 'vmlab-image-build-otherdisk') { [pscustomobject]@{ Name = $Name; State = 'Running'; Notes = '' } }
                }
                function Get-VMHardDiskDrive {
                  param($VM, $ErrorAction)
                  if ($VM.Name -eq 'vmlab-image-build-otherdisk') { @([pscustomobject]@{ Path = '{{otherDisk}}' }) }
                  else { @([pscustomobject]@{ Path = '{{tmpVhd}}' }) }
                }
                function Stop-VM { param($VM, [switch]$TurnOff, [switch]$Force, $ErrorAction) $script:events.Add("stop:$($VM.Name)") }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:events.Add("rm:$($VM.Name)") }
                function Dismount-VHD { param([string]$Path, $ErrorAction) $script:events.Add("dismount-vhd:$Path") }
                function Dismount-DiskImage { param([string]$ImagePath, $ErrorAction) $script:events.Add("dismount-iso:$ImagePath") }
                """ + "\n" + ImageBuilder.CleanupBuildScript + "\n$script:events -join '|'";

            ImageBuilder.CleanupBuildArtifacts("vmlab-image-build-abcdef", tmpVhd, stagedIso, hiveSuffix: "deadbeef",
                (_, env) => { capturedPs = Setup.RunPsWithEnv(harness, env).Trim(); return capturedPs; });

            Assert.NotNull(capturedPs);
            Assert.Contains("stop:vmlab-image-build-abcdef", capturedPs);
            Assert.Contains("rm:vmlab-image-build-abcdef", capturedPs);
            Assert.Contains(@"unload:HKLM\VMLAB_IMG_deadbeef", capturedPs);
            Assert.Contains(@"unload:HKU\VMLAB_DEF_deadbeef", capturedPs);
            Assert.Contains($"dismount-vhd:{tmpVhd}", capturedPs);
            Assert.Contains($"dismount-iso:{stagedIso}", capturedPs);
            Assert.False(File.Exists(tmpVhd));

            // VM with non-empty Notes, mismatched disk ($diskOk=false), or non-build VM name are NEVER stopped or removed.
            Assert.Equal("", Setup.RunPsWithEnv(harness, new() { ["VMLAB_BUILD_VM"] = "vmlab-image-build-tagged", ["VMLAB_TMP_VHD"] = "", ["VMLAB_STAGED_ISO"] = "", ["VMLAB_HIVE_SUFFIX"] = "" }).Trim());
            Assert.Equal("", Setup.RunPsWithEnv(harness, new() { ["VMLAB_BUILD_VM"] = "vmlab-image-build-otherdisk", ["VMLAB_TMP_VHD"] = tmpVhd, ["VMLAB_STAGED_ISO"] = "", ["VMLAB_HIVE_SUFFIX"] = "" }).Trim());
            Assert.Equal("", Setup.RunPsWithEnv(harness, new() { ["VMLAB_BUILD_VM"] = "my-production-vm", ["VMLAB_TMP_VHD"] = "", ["VMLAB_STAGED_ISO"] = "", ["VMLAB_HIVE_SUFFIX"] = "" }).Trim());

            // M3 + M5 + M7: UninstallBuildCleanupScript verifies disk path under $data\images|\tmp, unloads hives via mock, dismounts ISO/VHDX, deletes tmp\imgbuild-*.
            var fakeData = Path.Combine(dir, "data");
            var imgBuild = Path.Combine(fakeData, "tmp", "imgbuild-1234");
            var fakeImgs = Path.Combine(fakeData, "images");
            Directory.CreateDirectory(imgBuild);
            Directory.CreateDirectory(fakeImgs);
            var orphanIso = Path.Combine(imgBuild, "source.iso");
            var orphanTmp = Path.Combine(fakeImgs, ".orphan.tmp.vhdx");
            File.WriteAllText(orphanIso, "iso");
            File.WriteAllText(orphanTmp, "vhd");

            var uninstallHarness = $$"""
                $script:events = [System.Collections.Generic.List[string]]::new()
                function Invoke-VmlabRegUnload([string]$k) { $script:events.Add("unload:$k"); 0 }
                function Get-VmlabMountedHives { @('HKLM\VMLAB_IMG_1234abcd', 'HKU\VMLAB_DEF_1234abcd') }
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  @(
                    [pscustomobject]@{ Name = 'vmlab-image-build-old1'; State = 'Running'; Notes = '' },
                    [pscustomobject]@{ Name = 'vmlab-image-build-foreign'; State = 'Running'; Notes = '' },
                    [pscustomobject]@{ Name = 'vmlab-image-build-diskless'; State = 'Off'; Notes = '' },
                    [pscustomobject]@{ Name = 'vmlab-image-build-mixed'; State = 'Off'; Notes = '' },
                    [pscustomobject]@{ Name = 'vmlab-image-build-user'; State = 'Off'; Notes = 'vmlab;S-1-5-21-1' }
                  )
                }
                function Get-VMHardDiskDrive {
                  param($VM, $ErrorAction)
                  if ($VM.Name -eq 'vmlab-image-build-foreign') { @([pscustomobject]@{ Path = 'D:\unrelated\custom.vhdx' }) }
                  elseif ($VM.Name -eq 'vmlab-image-build-diskless') { @() }
                  elseif ($VM.Name -eq 'vmlab-image-build-mixed') { @([pscustomobject]@{ Path = '{{orphanTmp}}' }, [pscustomobject]@{ Path = 'D:\unrelated\second.vhdx' }) }
                  else { @([pscustomobject]@{ Path = '{{orphanTmp}}' }) }
                }
                function Stop-VM { param($VM, [switch]$TurnOff, [switch]$Force, $ErrorAction) $script:events.Add("stop:$($VM.Name)") }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:events.Add("rm:$($VM.Name)") }
                function Dismount-VHD { param([string]$Path, $ErrorAction) $script:events.Add("dismount-vhd:$Path") }
                function Dismount-DiskImage { param([string]$ImagePath, $ErrorAction) $script:events.Add("dismount-iso:$ImagePath") }
                """ + "\n" + Setup.UninstallBuildCleanupScript + "\n$script:events -join '|'";

            var unOut = Setup.RunPsWithEnv(uninstallHarness, new() { ["VMLAB_DATA"] = fakeData }).Trim();
            Assert.Contains("stop:vmlab-image-build-old1", unOut);
            Assert.Contains("rm:vmlab-image-build-old1", unOut);
            Assert.DoesNotContain("vmlab-image-build-foreign", unOut);
            Assert.DoesNotContain("vmlab-image-build-diskless", unOut);
            Assert.DoesNotContain("vmlab-image-build-mixed", unOut);
            Assert.DoesNotContain("vmlab-image-build-user", unOut);
            Assert.Contains(@"unload:HKLM\VMLAB_IMG_1234abcd", unOut);
            Assert.Contains(@"unload:HKU\VMLAB_DEF_1234abcd", unOut);
            Assert.Contains($"dismount-iso:{orphanIso}", unOut);
            Assert.Contains($"dismount-vhd:{orphanTmp}", unOut);
            Assert.False(Directory.Exists(imgBuild));

            // H1 regression test: planted .cmd shims on PATH must NEVER hijack CleanupBuildScript or UninstallBuildCleanupScript.
            var hijackDir = Path.Combine(dir, "hijack-bin");
            Directory.CreateDirectory(hijackDir);
            var marker = Path.Combine(dir, "hijacked.txt");
            File.WriteAllText(Path.Combine(hijackDir, "Get-VmlabMountedHives.cmd"), $"@echo HIJACKED>>\"{marker}\"\r\n@echo HKLM\\VMLAB_IMG_00000000\r\n");
            File.WriteAllText(Path.Combine(hijackDir, "Invoke-VmlabRegUnload.cmd"), $"@echo HIJACKED>>\"{marker}\"\r\n");
            var poisonedPath = hijackDir + ";" + Environment.GetEnvironmentVariable("PATH");

            Setup.RunPsWithEnv("function Get-VM { @() }\n" + Setup.UninstallBuildCleanupScript,
                new() { ["VMLAB_DATA"] = Path.Combine(dir, "empty-data"), ["PATH"] = poisonedPath });
            Setup.RunPsWithEnv("function Get-VM { @() }\n" + ImageBuilder.CleanupBuildScript,
                new() { ["VMLAB_BUILD_VM"] = "", ["VMLAB_TMP_VHD"] = "", ["VMLAB_STAGED_ISO"] = "", ["VMLAB_HIVE_SUFFIX"] = "00000000", ["PATH"] = poisonedPath });
            Assert.False(File.Exists(marker), "PATH-planted .cmd shims must never be invoked by cleanup scripts");
        }
        finally
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RemoveVmByIdAndRepairResetsDoNotSelfDeadlockWhenCallerHoldsStandbyMutex()
    {
        // C2 regression test: holding the standby mutex in C# while spawning child powershell.exe with
        // VMLAB_SKIP_SB_LOCK=1 (and VMLAB_SKIP_MUTEX=1 for RepairInterruptedResets) must succeed immediately
        // without hitting the 30 s mutex wait, while still enforcing $isSb verification.
        var dir = Directory.CreateTempSubdirectory("vmlab-c2-deadlock-").FullName;
        var mutexName = "Local\\vmlab-test-c2-" + Guid.NewGuid().ToString("N");
        try
        {
            var sbId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var resetId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(dir, $"reset-{resetId:D}.notes"), "vmlab;S-1-5-21-1");

            using var heldMutex = new Mutex(false, mutexName);
            Assert.True(heldMutex.WaitOne(5000));
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var rmHarness = $$"""
                    $script:vms = @{
                      ([guid]'{{sbId:D}}')   = [pscustomobject]@{ Id = [guid]'{{sbId:D}}';   Name = 'vmlab-standby-a1b2c3'; Notes = 'vmlab-standby;default;id;gw;h;dyn'; State = 'Saved' }
                      ([guid]'{{userId:D}}') = [pscustomobject]@{ Id = [guid]'{{userId:D}}'; Name = 'user-vm'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off' }
                    }
                    function Get-VM { param([guid]$Id, $ErrorAction) $script:vms[$Id] }
                    function Get-VMHardDiskDrive { @() }
                    function Get-VMSnapshot { @() }
                    function Stop-VM { param($VM, [switch]$TurnOff, [switch]$Force, $ErrorAction) $VM.State = 'Off' }
                    function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:vms.Remove($VM.Id) }

                    $env:VMLAB_VM_ID = '{{sbId:D}}'
                    & ([scriptblock]::Create($env:VMLAB_RM_SCRIPT))
                    $sbRemoved = -not $script:vms.ContainsKey([guid]'{{sbId:D}}')

                    $env:VMLAB_VM_ID = '{{userId:D}}'
                    & ([scriptblock]::Create($env:VMLAB_RM_SCRIPT))
                    $userKept = $script:vms.ContainsKey([guid]'{{userId:D}}')
                    "sbRemoved=$sbRemoved;userKept=$userKept"
                    """;
                var rmOut = Setup.RunPsWithEnv(rmHarness, new()
                {
                    ["VMLAB_REQ_SB"] = "1",
                    ["VMLAB_SKIP_SB_LOCK"] = "1",
                    ["VMLAB_CLONES"] = Path.Combine(dir, "clones"),
                    ["VMLAB_MUTEX"] = mutexName,
                    ["VMLAB_RM_SCRIPT"] = Setup.RemoveVmByIdScript,
                }).Trim();
                Assert.Equal("sbRemoved=True;userKept=True", rmOut);

                // RepairInterruptedResets with alreadyLocked=true also succeeds without blocking on heldMutex.
                var repairHarness = $$"""
                    $script:v = [pscustomobject]@{ Id = [guid]'{{resetId:D}}'; Name = 'vm1'; Notes = 'vmlab-standby-building;default'; State = 'Off'; OperationalStatus = @('Ok') }
                    function Get-VM { param([guid]$Id, $ErrorAction) if ($Id -eq $script:v.Id) { $script:v } }
                    function Set-VM { param($VM, [string]$Notes, $ErrorAction) $VM.Notes = $Notes }
                    """ + "\n" + Setup.RepairResetScript;
                Setup.RepairInterruptedResets(dir, (_, env) => Setup.RunPsWithEnv(repairHarness, env), mutexName, failIfUnresolved: true, alreadyLocked: true);
                Assert.Empty(Directory.GetFiles(dir, "reset-*.notes"));
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"Expected fast completion without 30s mutex deadlock, took {sw.Elapsed}");
            }
            finally { heldMutex.ReleaseMutex(); }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task SwapGateDrainsActiveRequestsAndBlocksNewOnesDuringExclusiveSwap()
    {
        // H2: Verify SwapGate drains in-flight requests before EnterExclusive proceeds and blocks incoming requests until swap finishes.
        var gate = new PipeServer.SwapGate();
        var req1 = await gate.EnterRequestAsync(CancellationToken.None);

        var exclusiveEntered = new ManualResetEventSlim(false);
        var releaseExclusive = new ManualResetEventSlim(false);
        var exclusiveTask = Task.Run(() =>
        {
            using var ex = gate.EnterExclusive(CancellationToken.None);
            exclusiveEntered.Set();
            releaseExclusive.Wait(5000);
        });

        // While req1 is active, exclusive must wait.
        Assert.False(exclusiveEntered.Wait(100));

        // Incoming req2 must block behind the pending exclusive swap.
        var req2Task = gate.EnterRequestAsync(CancellationToken.None);
        Assert.NotSame(req2Task, await Task.WhenAny(req2Task, Task.Delay(100)));

        // Releasing req1 allows exclusive swap to enter, while req2 remains blocked.
        req1.Dispose();
        Assert.True(exclusiveEntered.Wait(2000));
        Assert.NotSame(req2Task, await Task.WhenAny(req2Task, Task.Delay(100)));

        // Releasing exclusive swap unblocks req2; double-Dispose on leases is safe.
        releaseExclusive.Set();
        await exclusiveTask;
        using var req2 = await req2Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(req2);
        req2.Dispose();
        req2.Dispose();

        // H1 regression test: racing EnterExclusive cancellation against concurrent EnterRequestAsync must never AB-BA deadlock.
        Assert.True(PipeServer.NeedsSwapGate("new"));
        Assert.True(PipeServer.NeedsSwapGate("reset"));
        Assert.True(PipeServer.NeedsSwapGate("image-save"));
        Assert.True(PipeServer.NeedsSwapGate("image-rm"));
        Assert.True(PipeServer.NeedsSwapGate("image-default"));
        Assert.False(PipeServer.NeedsSwapGate("list"));
        Assert.False(PipeServer.NeedsSwapGate("exec"));

        for (int i = 0; i < 40; i++)
        {
            using var holder = await gate.EnterRequestAsync(CancellationToken.None);
            using var cts = new CancellationTokenSource();
            var waiter = Task.Run(() =>
            {
                try { using var ex = gate.EnterExclusive(cts.Token); }
                catch (OperationCanceledException) { }
            });
            var cancelTask = Task.Run(() => cts.Cancel());
            await Task.WhenAll(waiter, cancelTask).WaitAsync(TimeSpan.FromSeconds(3));
        }

        // L3 + L4: Cancelling a pending EnterExclusive wakes a queued EnterRequestAsync waiter immediately (polled deterministically).
        using (var holder = await gate.EnterRequestAsync(CancellationToken.None))
        {
            using var cancelEx = new CancellationTokenSource();
            var exWaiter = Task.Run(() => Assert.Throws<OperationCanceledException>(() => gate.EnterExclusive(cancelEx.Token)));
            var waitDeadline = System.Diagnostics.Stopwatch.StartNew();
            while (!gate.HasExclusivePending && waitDeadline.Elapsed < TimeSpan.FromSeconds(2))
                await Task.Delay(5);
            Assert.True(gate.HasExclusivePending);
            var queuedReq = gate.EnterRequestAsync(CancellationToken.None);
            Assert.NotSame(queuedReq, await Task.WhenAny(queuedReq, Task.Delay(80)));
            cancelEx.Cancel();
            await exWaiter.WaitAsync(TimeSpan.FromSeconds(2));
            using var woken = await queuedReq.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(woken);
        }

        // Gate remains healthy and accepts exclusive + normal requests after cancellations.
        using (var exAfter = gate.EnterExclusive(CancellationToken.None))
        {
            Assert.NotNull(exAfter);
            exAfter.Dispose();
            exAfter.Dispose();
        }
        using var reqAfter = await gate.EnterRequestAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(reqAfter);
    }

    [Fact]
    public async Task HandleImageAddEnforcesConcurrencyLockServerTimeoutAndNonBlockingProgress()
    {
        // H3 + M7: Use a synthetic authorized --source request (architecture-independent, works on both x64 and Arm64)
        // to verify _imageBuildLock rejects concurrent builds, server timeout cancels stuck builds,
        // and a stalled progress callback never blocks the build thread from finishing.
        var server = new PipeServer();
        var cfg = new Config { AllowedSids = ["S-1-5-21-1"] };
        var req = new JsonObject { ["verb"] = "image-add", ["source"] = @"C:\iso\win11.iso", ["image"] = "win11" };

        // 1. Concurrent build rejected immediately while first build is running; stalled progress never blocks completion.
        var started = new ManualResetEventSlim(false);
        var finishFirst = new ManualResetEventSlim(false);
        var firstTask = server.HandleImageAddAsync(
            pipe: null, req, "win11", "S-1-5-21-1", admin: true,
            progress: async _ => await Task.Delay(60_000),
            CancellationToken.None, CancellationToken.None,
            runner: (log, _) =>
            {
                for (int i = 0; i < 64; i++) log($"line-{i}");
                started.Set();
                finishFirst.Wait(5000);
                return new ImageBuilder.ImageAddResult("win11", IsDefault: true, EvalExpires: null, Replaced: false);
            },
            timeoutOverride: TimeSpan.FromSeconds(30),
            loadConfig: () => cfg);

        Assert.True(started.Wait(5000));
        var concurrentEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            server.HandleImageAddAsync(null, req, "win11", "S-1-5-21-1", admin: true, _ => Task.CompletedTask, CancellationToken.None, CancellationToken.None,
                runner: (_, _) => new ImageBuilder.ImageAddResult("win11", true, null, false), loadConfig: () => cfg));
        Assert.Contains("another image build is already running", concurrentEx.Message);

        finishFirst.Set();
        var res = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(res["ok"]!.GetValue<bool>());
        Assert.Equal("win11", res["image"]!.GetValue<string>());

        // 2. Server-side deadline cancels a stuck build and throws TimeoutException.
        var buildCancelled = new ManualResetEventSlim(false);
        var timeoutEx = await Assert.ThrowsAsync<TimeoutException>(() =>
            server.HandleImageAddAsync(
                null, req, "win11", "S-1-5-21-1", admin: true, _ => Task.CompletedTask, CancellationToken.None, CancellationToken.None,
                runner: (_, cancel) =>
                {
                    cancel.WaitHandle.WaitOne(5000);
                    if (cancel.IsCancellationRequested) buildCancelled.Set();
                    cancel.ThrowIfCancellationRequested();
                    return new ImageBuilder.ImageAddResult("win11", true, null, false);
                },
                timeoutOverride: TimeSpan.FromMilliseconds(150),
                loadConfig: () => cfg));
        Assert.True(buildCancelled.IsSet);
        Assert.Contains("timed out", timeoutEx.Message);

        // 3. M2 + M5: Caller disconnect (gone) cancels build cleanly and WaitForActiveImageBuildAsync drains until cleanup finishes.
        using var goneCts = new CancellationTokenSource();
        var cleanupStarted = new ManualResetEventSlim(false);
        var finishCleanup = new ManualResetEventSlim(false);
        var goneTask = server.HandleImageAddAsync(
            null, req, "win11", "S-1-5-21-1", admin: true, _ => Task.CompletedTask, goneCts.Token, CancellationToken.None,
            runner: (_, cancel) =>
            {
                cancel.WaitHandle.WaitOne(5000);
                cleanupStarted.Set();
                finishCleanup.Wait(5000);
                cancel.ThrowIfCancellationRequested();
                return new ImageBuilder.ImageAddResult("win11", true, null, false);
            },
            timeoutOverride: TimeSpan.FromSeconds(30),
            loadConfig: () => cfg);

        goneCts.Cancel();
        Assert.True(cleanupStarted.Wait(5000));
        var drainWait = server.WaitForActiveImageBuildAsync(TimeSpan.FromSeconds(5));
        Assert.NotSame(drainWait, await Task.WhenAny(drainWait, Task.Delay(80)));
        finishCleanup.Set();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => goneTask);
        await drainWait.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ClientReadResponseResetsTimeoutOnProgressOnlyWhenEnabled()
    {
        // H5: Streaming progress resets the inactivity timeout when resetTimeoutOnProgress is true,
        // but still times out under fixed wall-clock mode when false.
        static async Task<JsonObject> RunWithSlowProgress(bool resetOnProgress)
        {
            var pipeName = "vmlab-test-prog-" + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous);
            var connectTask = server.WaitForConnectionAsync();
            await client.ConnectAsync(5000);
            await connectTask;

            using var writerCts = new CancellationTokenSource();
            var writerTask = Task.Run(async () =>
            {
                for (int i = 0; i < 5; i++)
                {
                    await Task.Delay(250, writerCts.Token);
                    await server.WriteAsync(Encoding.UTF8.GetBytes($$"""{"progress":"step {{i}}"}""" + "\n"), writerCts.Token);
                }
                await Task.Delay(250, writerCts.Token);
                await server.WriteAsync(Encoding.UTF8.GetBytes("""{"ok":true,"image":"default"}""" + "\n"), writerCts.Token);
            });

            using var reader = new StreamReader(client, Encoding.UTF8);
            var seen = new List<string>();
            try
            {
                var r = await Client.ReadResponseAsync(reader, TimeSpan.FromMilliseconds(900), seen.Add, resetOnProgress);
                await writerTask;
                Assert.Equal(5, seen.Count);
                return r;
            }
            catch
            {
                writerCts.Cancel();
                client.Dispose();
                try { await writerTask; } catch { }
                throw;
            }
        }

        var ok = await RunWithSlowProgress(resetOnProgress: true);
        Assert.True(ok["ok"]!.GetValue<bool>());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunWithSlowProgress(resetOnProgress: false));
    }

    [Fact]
    public void VmlabVmsWithOwnersResolvesMultiHopChainsAndFailsClosedOnUnresolvedParent()
    {
        // M7: Direct behavioral test of ImageBuilder.VmlabVmsWithOwnersScript.
        var dir = Directory.CreateTempSubdirectory("vmlab-vmo-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var clonesDir = Path.Combine(dir, "clones");
            var targetImg = Path.Combine(imgDir, "default.vhdx");
            var otherImg = Path.Combine(imgDir, "win10.vhdx");
            var cloneMid = Path.Combine(clonesDir, "vm1-base.vhdx");
            var cloneLeaf = Path.Combine(clonesDir, "vm1-snap.avhdx");
            var otherLeaf = Path.Combine(clonesDir, "vm2.vhdx");
            var orphanLeaf = Path.Combine(clonesDir, "orphan.vhdx");
            var id1 = Guid.NewGuid();
            var id2 = Guid.NewGuid();
            var idOrphan = Guid.NewGuid();

            string RunHarness(bool includeOrphan)
            {
                var qTarget = targetImg.Replace("'", "''");
                var qOther = otherImg.Replace("'", "''");
                var qMid = cloneMid.Replace("'", "''");
                var qLeaf = cloneLeaf.Replace("'", "''");
                var qOtherLeaf = otherLeaf.Replace("'", "''");
                var qOrphan = orphanLeaf.Replace("'", "''");
                var orphanEntry = includeOrphan
                    ? $", [pscustomobject]@{{ Id = [guid]'{idOrphan:D}'; Name = 'orphan-vm'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off' }}"
                    : "";
                var script = $$"""
                    $script:vhdMap = @{
                      '{{qLeaf}}' = '{{qMid}}'
                      '{{qMid}}' = '{{qTarget}}'
                      '{{qOtherLeaf}}' = '{{qOther}}'
                      '{{qOrphan}}' = ''
                    }
                    $script:diskMap = @{
                      'vm1' = '{{qLeaf}}'
                      'vm2' = '{{qOtherLeaf}}'
                      'orphan-vm' = '{{qOrphan}}'
                    }
                    function Get-VM {
                      @(
                        [pscustomobject]@{ Id = [guid]'{{id1:D}}'; Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1-1001'; State = 'Off' },
                        [pscustomobject]@{ Id = [guid]'{{id2:D}}'; Name = 'vm2'; Notes = 'vmlab;S-1-5-21-1-1002'; State = 'Off' }{{orphanEntry}}
                      )
                    }
                    function Get-VMHardDiskDrive { [CmdletBinding()] param($VM) @([pscustomobject]@{ Path = $script:diskMap[$VM.Name] }) }
                    function Get-VHD { [CmdletBinding()] param([string]$Path) [pscustomobject]@{ ParentPath = $script:vhdMap[$Path] } }
                    """ + "\n" + ImageBuilder.VmlabVmsWithOwnersScript;
                return script;
            }

            var matched = ImageBuilder.VmlabVmsWithOwners("default.vhdx", imgDir, (_, env) => Setup.RunPsWithEnv(RunHarness(false), env));
            var vm = Assert.Single(matched);
            Assert.Equal((id1, "vm1", "S-1-5-21-1-1001"), (vm.Id, vm.Name, vm.OwnerSid));

            var ex = Assert.Throws<InvalidOperationException>(() =>
                ImageBuilder.VmlabVmsWithOwners("default.vhdx", imgDir, (_, env) => Setup.RunPsWithEnv(RunHarness(true), env)));
            Assert.Contains("orphan-vm", ex.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CoreZeroImagesBehaviorHandlesNewImagesListAndStandbyCleanly()
    {
        // M6: Real behavioral execution of vmlab-core.ps1 functions against a 0-image config.json.
        var dir = Directory.CreateTempSubdirectory("vmlab-zero-core-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "config.json"), """{"allowedSids":["S-1-5-21-1"],"defaultImage":"default","images":{}}""");
            var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
            var qDir = dir.Replace("'", "''");
            var script = $$"""
                $ErrorActionPreference = 'Stop'
                $errs = $null
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$errs)
                if ($errs.Count -ne 0) { throw "parse errors: $($errs.Count)" }
                foreach ($fnName in 'Read-Images', 'Test-IsArm64', 'Format-NoImagesError', 'Format-UnknownImageError', 'Format-MissingImageError', 'Test-StandbyEnabled', 'Get-ImageFileIdentity', 'Get-ExpectedStandbyNote', 'Get-VmMemoryConfig', 'Invoke-Request') {
                  $fn = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $fnName }, $true)
                  if ($fn) { . ([scriptblock]::Create($fn.Extent.Text)) }
                }
                function Done([hashtable]$o) { $o['ok'] = $true; $o | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $Result -Encoding UTF8 }
                function Progress([string]$m) { }
                $script:data = '{{qDir}}'
                $script:images = Join-Path '{{qDir}}' 'images'
                $script:clones = Join-Path '{{qDir}}' 'clones'
                $script:helperHash = 'abc123'
                $script:sessions = @{}; $script:vmSessionMeta = @{}; $script:vssds = @{}; $script:uiDeployed = @{}; $script:gsiEnabled = @{}; $script:helperReady = @{}; $script:noWinRe = @{}; $script:vmGens = @{}
                function Get-VM { [CmdletBinding()] param([string]$Name) @() }
                function Get-CimInstance { [CmdletBinding()] param($ClassName) [pscustomobject]@{ FreePhysicalMemory = 16MB; TotalVisibleMemorySize = 32MB } }
                function Test-UserVmlabVm { $false }
                function Test-StandbyBlockedByLowRam { $false }
                function Get-DefaultSwitchGateway { '172.20.0.1' }
                function Get-HostTotalMemoryGB { 32 }
                function Clear-VmCache { }
                function Remove-StandbyVms { }

                function Call-Verb([hashtable]$p) {
                  $resFile = Join-Path '{{qDir}}' ("res-" + [guid]::NewGuid().ToString('N') + ".json")
                  $p['Result'] = $resFile
                  Invoke-Request @p
                  Get-Content -LiteralPath $resFile -Raw | ConvertFrom-Json
                }

                $rNew = Call-Verb @{ Verb = 'new'; Owner = 'S-1-5-21-1'; Admin = 'false'; Cpu = 4; MemGB = 4 }
                $rImgs = Call-Verb @{ Verb = 'images'; Owner = 'S-1-5-21-1'; Admin = 'false' }
                $rList = Call-Verb @{ Verb = 'list'; Owner = 'S-1-5-21-1'; Admin = 'false' }
                $rSb = Call-Verb @{ Verb = 'standby-prepare'; Owner = 'S-1-5-21-1'; Admin = 'false' }
                @{
                  newOk = [bool]$rNew.ok
                  newErr = "$($rNew.error)"
                  imgsOk = [bool]$rImgs.ok
                  imgCount = if ($null -eq $rImgs.images) { 0 } else { @($rImgs.images).Count }
                  listOk = [bool]$rList.ok
                  vmCount = if ($null -eq $rList.vms) { 0 } else { @($rList.vms).Count }
                  sbOk = [bool]$rSb.ok
                  sbSkipped = "$($rSb.skipped)"
                } | ConvertTo-Json -Compress
                """;
            var res = JsonNode.Parse(Ps.RunCode(script))!.AsObject();
            Assert.False(res["newOk"]!.GetValue<bool>());
            var newErr = res["newErr"]!.GetValue<string>();
            Assert.Contains("no base images yet.", newErr);
            if (RuntimeInformation.OSArchitecture == Architecture.X64)
                Assert.Contains("vmlab image add --eval", newErr);
            else
                Assert.Contains("vmlab image add --source <windows-arm64.iso>", newErr);
            Assert.True(res["imgsOk"]!.GetValue<bool>());
            Assert.Equal(0, res["imgCount"]!.GetValue<int>());
            Assert.True(res["listOk"]!.GetValue<bool>());
            Assert.Equal(0, res["vmCount"]!.GetValue<int>());
            Assert.True(res["sbOk"]!.GetValue<bool>());
            Assert.Equal("no-image", res["sbSkipped"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ConfigAdminMutexSecurityGrantsSystemAndAdminsOnly()
    {
        var sec = Config.AdminMutexSecurity();
        var rules = sec.GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<MutexAccessRule>()
            .ToArray();
        Assert.Equal(2, rules.Length);
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-18" && r.MutexRights.HasFlag(MutexRights.FullControl) && r.AccessControlType == AccessControlType.Allow);
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-32-544" && r.MutexRights.HasFlag(MutexRights.FullControl) && r.AccessControlType == AccessControlType.Allow);
    }

    [Fact]
    public void SetupRunPsWithEnvThrowsOnNonZeroAndDrainsLargeStderr()
    {
        // Normal exit-0 script returns stdout with env vars passed cleanly.
        var ok = Setup.RunPsWithEnv("Write-Output $env:VMLAB_TEST_VAL", new() { ["VMLAB_TEST_VAL"] = "hello-env" });
        Assert.Equal("hello-env", ok.Trim());

        // Large stderr (> 64 KB) + non-zero exit must drain without pipe deadlock and throw InvalidOperationException.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Setup.RunPsWithEnv("1..2000 | % { [Console]::Error.WriteLine('err-line-012345678901234567890123456789') }; [Console]::Error.WriteLine('FATAL_MARKER'); exit 7", []));
        Assert.Contains("exit 7", ex.Message);
        Assert.Contains("FATAL_MARKER", ex.Message);
    }

    [Fact]
    public void SwapImageRefusesConcurrentImageSaveWhenAddingNewImage()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-h2-").FullName;
        try
        {
            var newImg = Path.Combine(dir, ".custom.1.tmp.vhdx");
            var target = Path.Combine(dir, "custom.vhdx");
            File.WriteAllText(newImg, "new-image-bytes");
            File.WriteAllText(target, "saved-by-concurrent-image-save");

            var cfg = new Config();
            cfg.Images["custom"] = new ImageInfo { File = "custom.vhdx", Password = "old-pw" };
            var removed = new List<Guid>();

            var ex = Assert.Throws<InvalidOperationException>(() =>
                ImageBuilder.SwapImage(
                    "custom", newImg, new ImageInfo { File = "custom.vhdx", Password = "new-pw" },
                    force: true, allowReplace: false, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id)));

            Assert.Contains("created while the build was running", ex.Message);
            Assert.Equal("saved-by-concurrent-image-save", File.ReadAllText(target));
            Assert.Equal("old-pw", cfg.Images["custom"].Password);
            Assert.False(File.Exists(newImg));
            Assert.Empty(removed);

            var newImg2 = Path.Combine(dir, ".custom.2.tmp.vhdx");
            File.WriteAllText(newImg2, "new-image-bytes-2");
            var cfgWithoutEntry = new Config();
            var ex2 = Assert.Throws<InvalidOperationException>(() =>
                ImageBuilder.SwapImage(
                    "custom", newImg2, new ImageInfo { File = "custom.vhdx", Password = "new-pw" },
                    force: false, allowReplace: false, imagesDir: dir,
                    loadConfig: () => cfgWithoutEntry,
                    updateConfig: change => { change(cfgWithoutEntry); return cfgWithoutEntry; }));
            Assert.Contains("unregistered file already exists", ex2.Message);
            Assert.Contains(target, ex2.Message);
            Assert.Equal("saved-by-concurrent-image-save", File.ReadAllText(target));
            Assert.False(cfgWithoutEntry.Images.ContainsKey("custom"));
            Assert.False(File.Exists(newImg2));

            var newImg3 = Path.Combine(dir, ".fresh.tmp.vhdx");
            var target3 = Path.Combine(dir, "fresh.vhdx");
            File.WriteAllText(newImg3, "fresh-bytes");
            var freshCfg = new Config();
            Assert.Throws<IOException>(() =>
                ImageBuilder.SwapImage(
                    "fresh", newImg3, new ImageInfo { File = "fresh.vhdx", Password = "new-pw" },
                    force: false, allowReplace: false, imagesDir: dir,
                    loadConfig: () => freshCfg,
                    updateConfig: change => { change(freshCfg); throw new IOException("simulated save failure"); }));
            Assert.False(File.Exists(target3));
            Assert.False(File.Exists(newImg3));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SwapImageEnforcesForceOwnershipAndRollsBackBackupAndConfig()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-h2-stop-").FullName;
        const string alice = "S-1-5-21-1-1001";
        const string bob = "S-1-5-21-1-1002";
        try
        {
            var newImg = Path.Combine(dir, ".custom.1.tmp.vhdx");
            var target = Path.Combine(dir, "custom.vhdx");
            File.WriteAllText(newImg, "new-image");
            File.WriteAllText(target, "existing-image");

            var cfg = new Config { DefaultImage = "other-default", AllowedSids = [alice, bob] };
            cfg.Images["custom"] = new ImageInfo { File = "custom.vhdx", Password = "old-pw", Owner = alice };
            var vmId = Guid.NewGuid();
            var removed = new List<Guid>();

            // 1. --force refused when live VMs exist.
            var ex = Assert.Throws<InvalidOperationException>(() =>
                ImageBuilder.SwapImage(
                    "custom", newImg, new ImageInfo { File = "custom.vhdx", Password = "new-pw", Owner = alice },
                    force: false, allowReplace: true, callerSid: alice, isAdmin: false, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [new ImageBuilder.VmOwnerInfo(vmId, "user-vm", alice)],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id)));
            Assert.Contains("--force", ex.Message);
            Assert.Contains("user-vm", ex.Message);
            Assert.Empty(removed);
            Assert.Equal("existing-image", File.ReadAllText(target));
            Assert.False(File.Exists(newImg));

            // 1b. M1 + L4: Shared-PC TOCTOU — if image became DefaultImage mid-build, non-admin SwapImage(allowReplace: true)
            // refuses BEFORE deleting VMs AND inside updateConfig (rolling back .old backup if promoted after loadConfig).
            var newImgPromoted = Path.Combine(dir, ".custom.prom.tmp.vhdx");
            File.WriteAllText(newImgPromoted, "new-image");
            var promotedCfg = new Config { DefaultImage = "custom", AllowedSids = [alice, bob] };
            promotedCfg.Images["custom"] = new ImageInfo { File = "custom.vhdx", Password = "old-pw", Owner = alice };
            Assert.Throws<UnauthorizedAccessException>(() =>
                ImageBuilder.SwapImage(
                    "custom", newImgPromoted, new ImageInfo { File = "custom.vhdx", Password = "new-pw", Owner = alice },
                    force: true, allowReplace: true, callerSid: alice, isAdmin: false, imagesDir: dir,
                    loadConfig: () => promotedCfg,
                    updateConfig: change => { change(promotedCfg); return promotedCfg; },
                    getVmlabVms: _ => [new ImageBuilder.VmOwnerInfo(vmId, "user-vm", alice)],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id)));
            Assert.Empty(removed);
            Assert.False(File.Exists(newImgPromoted));
            Assert.Equal("existing-image", File.ReadAllText(target));

            var newImgLateProm = Path.Combine(dir, ".custom.lateprom.tmp.vhdx");
            File.WriteAllText(newImgLateProm, "new-image");
            Assert.Throws<UnauthorizedAccessException>(() =>
                ImageBuilder.SwapImage(
                    "custom", newImgLateProm, new ImageInfo { File = "custom.vhdx", Password = "new-pw", Owner = alice },
                    force: true, allowReplace: true, callerSid: alice, isAdmin: false, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(promotedCfg); return promotedCfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (_, _) => { }));
            Assert.False(File.Exists(newImgLateProm));
            Assert.False(File.Exists(target + ".old"));
            Assert.Equal("existing-image", File.ReadAllText(target));

            // 2. Non-admin image owner cannot delete another user's VM during swap even with --force.
            var newImgOtherVm = Path.Combine(dir, ".custom.other.tmp.vhdx");
            File.WriteAllText(newImgOtherVm, "new-image");
            var exOtherVm = Assert.Throws<UnauthorizedAccessException>(() =>
                ImageBuilder.SwapImage(
                    "custom", newImgOtherVm, new ImageInfo { File = "custom.vhdx", Password = "new-pw", Owner = alice },
                    force: true, allowReplace: true, callerSid: alice, isAdmin: false, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [new ImageBuilder.VmOwnerInfo(vmId, "bob-private-vm", bob)],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id)));
            Assert.Contains("another user", exOtherVm.Message);
            Assert.DoesNotContain("bob-private-vm", exOtherVm.Message);
            Assert.Empty(removed);
            Assert.Equal("existing-image", File.ReadAllText(target));
            Assert.False(File.Exists(newImgOtherVm));

            // 2b. M7: Non-admin Bob cannot replace Alice's image during SwapImage.
            var newImgOtherOwner = Path.Combine(dir, ".custom.bob.tmp.vhdx");
            File.WriteAllText(newImgOtherOwner, "new-image");
            Assert.Throws<UnauthorizedAccessException>(() =>
                ImageBuilder.SwapImage(
                    "custom", newImgOtherOwner, new ImageInfo { File = "custom.vhdx", Password = "new-pw", Owner = bob },
                    force: true, allowReplace: true, callerSid: bob, isAdmin: false, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id)));
            Assert.Empty(removed);
            Assert.False(File.Exists(newImgOtherOwner));

            // 2c. H6: Cancelled token aborts SwapImage BEFORE deleting any existing VMs.
            var newImgCancelled = Path.Combine(dir, ".custom.cancel.tmp.vhdx");
            File.WriteAllText(newImgCancelled, "new-image");
            using var preCancel = new CancellationTokenSource();
            preCancel.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                ImageBuilder.SwapImage(
                    "custom", newImgCancelled, new ImageInfo { File = "custom.vhdx", Password = "new-pw", Owner = alice },
                    force: true, allowReplace: true, callerSid: alice, isAdmin: true, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [new ImageBuilder.VmOwnerInfo(vmId, "user-vm", alice)],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id),
                    cancel: preCancel.Token));
            Assert.Empty(removed);
            Assert.Equal("existing-image", File.ReadAllText(target));

            // 2d. H4: On shared PC with 0 images, SwapImage refuses non-admin claiming the default image.
            var newImgSharedDef = Path.Combine(dir, ".shareddef.tmp.vhdx");
            File.WriteAllText(newImgSharedDef, "new-image");
            var sharedEmptyCfg = new Config { AllowedSids = [alice, bob] };
            Assert.Throws<UnauthorizedAccessException>(() =>
                ImageBuilder.SwapImage(
                    "default", newImgSharedDef, new ImageInfo { File = "default.vhdx", Password = "pw", Owner = bob },
                    force: false, allowReplace: false, callerSid: bob, isAdmin: false, imagesDir: dir,
                    loadConfig: () => sharedEmptyCfg,
                    updateConfig: change => { change(sharedEmptyCfg); return sharedEmptyCfg; }));
            Assert.False(File.Exists(newImgSharedDef));
            Assert.Empty(sharedEmptyCfg.Images);

            // 3. allowReplace=false refuses overwriting an image that appeared concurrently.
            var newImgAllow = Path.Combine(dir, ".custom.allow.tmp.vhdx");
            File.WriteAllText(newImgAllow, "new-image");
            var exAllow = Assert.Throws<InvalidOperationException>(() =>
                ImageBuilder.SwapImage(
                    "custom", newImgAllow, new ImageInfo { File = "custom.vhdx", Password = "new-pw" },
                    force: true, allowReplace: false, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (_, _) => { }));
            Assert.Contains("created while the build was running", exAllow.Message);
            Assert.Equal("existing-image", File.ReadAllText(target));
            Assert.False(File.Exists(newImgAllow));

            // 4. force=true fails closed if RemoveVm leaves a VM behind (left.Length > 0).
            var newImgLeft = Path.Combine(dir, ".custom.left.tmp.vhdx");
            File.WriteAllText(newImgLeft, "new-image");
            var exLeft = Assert.Throws<InvalidOperationException>(() =>
                ImageBuilder.SwapImage(
                    "custom", newImgLeft, new ImageInfo { File = "custom.vhdx", Password = "new-pw" },
                    force: true, allowReplace: true, callerSid: alice, isAdmin: true, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [new ImageBuilder.VmOwnerInfo(vmId, "stuck-vm", alice)],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id)));
            Assert.Contains("couldn't delete stuck-vm", exLeft.Message);
            Assert.Single(removed, vmId);
            Assert.Equal("existing-image", File.ReadAllText(target));
            Assert.False(File.Exists(newImgLeft));

            // 5. Existing-image rollback restores .old backup to oldPath AND restores defaultBefore/before in config.
            var oldPath = Path.Combine(dir, "master.vhdx");
            File.WriteAllText(oldPath, "master-backup-bytes");
            var newImgRb = Path.Combine(dir, ".default.rb.tmp.vhdx");
            var targetRb = Path.Combine(dir, "default.vhdx");
            File.WriteAllText(newImgRb, "new-default-bytes");
            var rbCfg = new Config { DefaultImage = "missing-default" };
            rbCfg.Images["default"] = new ImageInfo { File = "master.vhdx", Password = "pw-before" };
            int updateCalls = 0;
            Assert.Throws<IOException>(() =>
                ImageBuilder.SwapImage(
                    "default", newImgRb, new ImageInfo { File = "default.vhdx", Password = "pw-after" },
                    force: true, allowReplace: true, imagesDir: dir,
                    loadConfig: () => rbCfg,
                    updateConfig: change =>
                    {
                        updateCalls++;
                        change(rbCfg);
                        if (updateCalls == 1) throw new IOException("simulated save failure after mutating config");
                        return rbCfg;
                    },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (_, _) => { }));
            Assert.Equal(2, updateCalls);
            Assert.True(File.Exists(oldPath));
            Assert.Equal("master-backup-bytes", File.ReadAllText(oldPath));
            Assert.False(File.Exists(targetRb));
            Assert.False(File.Exists(targetRb + ".old"));
            Assert.Equal("pw-before", rbCfg.Images["default"].Password);
            Assert.Equal("master.vhdx", rbCfg.Images["default"].File);
            Assert.Equal("missing-default", rbCfg.DefaultImage);

            // 6. Concurrent config change between loadConfig and updateConfig rolls back target file.
            var newImg2 = Path.Combine(dir, ".fresh.tmp.vhdx");
            var target2 = Path.Combine(dir, "fresh.vhdx");
            File.WriteAllText(newImg2, "fresh-bytes");
            var emptyCfg = new Config();
            var racedCfg = new Config();
            racedCfg.Images["fresh"] = new ImageInfo { File = "fresh.vhdx", Password = "raced-pw" };

            var ex2 = Assert.Throws<InvalidOperationException>(() =>
                ImageBuilder.SwapImage(
                    "fresh", newImg2, new ImageInfo { File = "fresh.vhdx", Password = "new-pw" },
                    force: false, allowReplace: true, imagesDir: dir,
                    loadConfig: () => emptyCfg,
                    updateConfig: change => { change(racedCfg); return racedCfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (_, _) => { }));

            Assert.Contains("changed while the build was running", ex2.Message);
            Assert.False(File.Exists(target2));
            Assert.False(File.Exists(newImg2));
            Assert.Equal("raced-pw", racedCfg.Images["fresh"].Password);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SwapImageSucceedsCleanlyForNewImageAndFirstImageBecomesDefault()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-h2-ok-").FullName;
        try
        {
            // Very first image (even with a custom name) becomes the default.
            var firstImg = Path.Combine(dir, ".win11.tmp.vhdx");
            var firstTarget = Path.Combine(dir, "win11.vhdx");
            File.WriteAllText(firstImg, "win11-bytes");
            var emptyCfg = new Config();

            ImageBuilder.SwapImage(
                "win11", firstImg, new ImageInfo { File = "win11.vhdx", Password = "pw0" },
                force: false, allowReplace: false, imagesDir: dir,
                loadConfig: () => emptyCfg,
                updateConfig: change => { change(emptyCfg); return emptyCfg; });

            Assert.True(File.Exists(firstTarget));
            Assert.Equal("win11", emptyCfg.DefaultImage);

            // Second named image keeps the existing default.
            var secondImg = Path.Combine(dir, ".win10.tmp.vhdx");
            var secondTarget = Path.Combine(dir, "win10.vhdx");
            File.WriteAllText(secondImg, "win10-bytes");

            ImageBuilder.SwapImage(
                "win10", secondImg, new ImageInfo { File = "win10.vhdx", Password = "pw1" },
                force: false, allowReplace: false, imagesDir: dir,
                loadConfig: () => emptyCfg,
                updateConfig: change => { change(emptyCfg); return emptyCfg; });

            Assert.True(File.Exists(secondTarget));
            Assert.Equal("win10-bytes", File.ReadAllText(secondTarget));
            Assert.False(File.Exists(secondImg));
            Assert.Equal("pw1", emptyCfg.Images["win10"].Password);
            Assert.Equal("win11", emptyCfg.DefaultImage);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SwapImageReplacesReadOnlyImageRemovesUserAndStandbyVmsAndDeletesBackup()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-l3-swap-").FullName;
        try
        {
            var oldTarget = Path.Combine(dir, "default.vhdx");
            var newImg = Path.Combine(dir, ".default.abc.tmp.vhdx");
            File.WriteAllText(oldTarget, "old-readonly-base");
            File.SetAttributes(oldTarget, FileAttributes.ReadOnly);
            File.WriteAllText(newImg, "new-base-bytes");

            var cfg = new Config { DefaultImage = "default" };
            cfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "pw-old" };
            var userVmId = Guid.NewGuid();
            var standbyVmId = Guid.NewGuid();
            var removed = new List<(Guid Id, bool Standby)>();

            ImageBuilder.SwapImage(
                "default", newImg, new ImageInfo { File = "default.vhdx", Password = "pw-new" },
                force: true, allowReplace: true, imagesDir: dir,
                loadConfig: () => cfg,
                updateConfig: change => { change(cfg); return cfg; },
                getVmlabVms: _ => removed.Any(r => r.Id == userVmId) ? [] : [new ImageBuilder.VmOwnerInfo(userVmId, "vm1", "S-1-5-21-1")],
                getStandbyVms: _ => removed.Any(r => r.Id == standbyVmId) ? [] : [(standbyVmId, "vmlab-standby-1")],
                removeVm: (id, sb) => removed.Add((id, sb)));

            // Standby VM is removed first, then user VM (C2/safe ordering).
            Assert.Equal([(standbyVmId, true), (userVmId, false)], removed);
            Assert.Equal("new-base-bytes", File.ReadAllText(oldTarget));
            Assert.False(File.Exists(oldTarget + ".old"));
            Assert.False(File.Exists(newImg));
            Assert.Equal("pw-new", cfg.Images["default"].Password);
        }
        finally
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void SetupAssertDataDirTrustedRejectsReparsePointsAndSweepHonorsSetupMutex()
    {
        // H1 + M5: AssertDataDirTrusted rejects a directory junction/reparse point before elevated reads/deletes,
        // and SweepOrphanImageTemps deletes read-only .*.tmp.vhdx files only when the setup mutex is free.
        var dir = Directory.CreateTempSubdirectory("vmlab-h1-m5-").FullName;
        try
        {
            var realTarget = Path.Combine(dir, "real");
            var junction = Path.Combine(dir, "junction");
            Directory.CreateDirectory(realTarget);
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{realTarget}\"") { CreateNoWindow = true, UseShellExecute = false })!)
                p.WaitForExit();
            var exLink = Assert.Throws<InvalidOperationException>(() => Setup.AssertDataDirTrusted(junction));
            Assert.Contains("link", exLink.Message);

            // Non-existent dir is trusted (nothing to distrust yet).
            Setup.AssertDataDirTrusted(Path.Combine(dir, "does-not-exist"));

            // M5: SweepOrphanImageTemps skips while setup mutex is held, then cleans read-only .*.tmp.vhdx when free.
            var imgDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(imgDir);
            var orphan = Path.Combine(imgDir, ".saved.1234.tmp.vhdx");
            var legit = Path.Combine(imgDir, "default.vhdx");
            File.WriteAllText(orphan, "orphan-tmp");
            File.SetAttributes(orphan, FileAttributes.ReadOnly);
            File.WriteAllText(legit, "legit-base");

            var mutexName = "Local\\vmlab-test-m5-" + Guid.NewGuid().ToString("N");
            using var held = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            Exception? holderError = null;
            var holder = new Thread(() =>
            {
                try
                {
                    using var m = new Mutex(false, mutexName);
                    if (!m.WaitOne(TimeSpan.FromSeconds(15))) return;
                    try { held.Set(); release.Wait(TimeSpan.FromSeconds(30)); }
                    finally { m.ReleaseMutex(); }
                }
                catch (Exception ex) { holderError = ex; }
            }) { IsBackground = true };
            holder.Start();
            try
            {
                Assert.True(held.Wait(TimeSpan.FromSeconds(15)));
                Setup.SweepOrphanImageTemps(imgDir, mutexName);
                Assert.True(File.Exists(orphan), "active setup mutex must prevent sweeping in-flight staging file");
            }
            finally
            {
                release.Set();
                Assert.True(holder.Join(TimeSpan.FromSeconds(10)));
            }
            Assert.Null(holderError);

            Setup.SweepOrphanImageTemps(imgDir, mutexName);
            Assert.False(File.Exists(orphan));
            Assert.True(File.Exists(legit));
        }
        finally
        {
            var junction = Path.Combine(dir, "junction");
            if (Directory.Exists(junction)) try { Directory.Delete(junction, false); } catch { }
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void SetupRepairInterruptedResetsReplaysJournalsFailsClosedAndProtectsNonStandbyNotes()
    {
        // H2 + H3 + H4: RepairInterruptedResets skips PowerShell when no journals exist, recovers a mid-reset VM
        // with standby Notes, refuses to overwrite reassigned non-standby Notes, retains journals on WMI error,
        // and fails closed (throws) when any reset-*.notes journal remains unresolved.
        var dir = Directory.CreateTempSubdirectory("vmlab-h3-setup-").FullName;
        try
        {
            // Fast path: zero journals -> runPs is never called.
            bool called = false;
            Setup.RepairInterruptedResets(dir, (_, _) => { called = true; return ""; }, "Local\\vmlab-test-" + Guid.NewGuid().ToString("N"));
            Assert.False(called);

            var strandedId = Guid.NewGuid();
            var reassignedId = Guid.NewGuid();
            var wmiErrId = Guid.NewGuid();
            var jStranded = Path.Combine(dir, $"reset-{strandedId:D}.notes");
            var jReassigned = Path.Combine(dir, $"reset-{reassignedId:D}.notes");
            var jWmiErr = Path.Combine(dir, $"reset-{wmiErrId:D}.notes");
            File.WriteAllText(jStranded, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(jReassigned, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(jWmiErr, "vmlab;S-1-5-21-1-1001");

            var mutexName = "Local\\vmlab-test-h3-" + Guid.NewGuid().ToString("N");
            var harness = $$"""
                $script:vms = @{
                  ([guid]'{{strandedId:D}}')   = [pscustomobject]@{ Id = [guid]'{{strandedId:D}}'; Name = 'my-vm'; Notes = 'vmlab-standby-building;default'; State = 'Off'; OperationalStatus = @('Ok') }
                  ([guid]'{{reassignedId:D}}') = [pscustomobject]@{ Id = [guid]'{{reassignedId:D}}'; Name = 'other-vm'; Notes = 'vmlab;S-1-5-21-2-9999'; State = 'Off'; OperationalStatus = @('Ok') }
                }
                function Get-VM {
                  param([guid]$Id, $ErrorAction)
                  if ($Id -eq [guid]'{{wmiErrId:D}}') { throw 'WMI RPC server unavailable' }
                  $script:vms[$Id]
                }
                function Set-VM { param($VM, [string]$Notes, $ErrorAction) $VM.Notes = $Notes }
                """ + "\n" + Setup.RepairResetScript + "\n" + $$"""
                "s=$($script:vms[[guid]'{{strandedId:D}}'].Notes);r=$($script:vms[[guid]'{{reassignedId:D}}'].Notes)"
                """;
            var outText = Setup.RunPsWithEnv(harness, new() { ["VMLAB_DATA"] = dir, ["VMLAB_MUTEX"] = mutexName }).Trim();

            Assert.Equal("s=vmlab;S-1-5-21-1-1001;r=vmlab;S-1-5-21-2-9999", outText);
            Assert.False(File.Exists(jStranded));
            Assert.False(File.Exists(jReassigned));
            Assert.True(File.Exists(jWmiErr));

            // H2: RepairInterruptedResets fails closed when an unresolved journal remains after the script runs.
            var ex = Assert.Throws<InvalidOperationException>(() =>
                Setup.RepairInterruptedResets(dir, (_, _) => "", mutexName, failIfUnresolved: true));
            Assert.Contains("could not finish recovering 1 interrupted VM reset", ex.Message);
            Assert.Contains(Path.GetFileName(jWmiErr), ex.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SetupRemoveVmByIdFailsClosedUsesLiteralPathAndRespectsStandbyFilters()
    {
        // M1 + M6: Verify RemoveVmByIdScript fails closed on wildcard path (clones\..\images\*), deletes vm[1].vhdx
        // via -LiteralPath without touching sibling vm1.vhdx, and with VMLAB_REQ_SB=1 preserves legacy vmlab-standby-*
        // VMs while removing genuine stranded standby VMs. Also verify Setup.UserVmFilter and Setup.StandbyVmFilter.
        var dir = Directory.CreateTempSubdirectory("vmlab-m1-m6-").FullName;
        try
        {
            var clonesDir = Path.Combine(dir, "clones");
            var imagesDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(clonesDir);
            Directory.CreateDirectory(imagesDir);
            var baseImg = Path.Combine(imagesDir, "base.vhdx");
            var bracketClone = Path.Combine(clonesDir, "vm[1].vhdx");
            var siblingClone = Path.Combine(clonesDir, "vm1.vhdx");
            File.WriteAllText(baseImg, "base-image-must-survive");
            File.WriteAllText(bracketClone, "bracket-clone-to-remove");
            File.WriteAllText(siblingClone, "sibling-must-survive");

            var vmId = Guid.NewGuid();
            var wildcardPath = Path.Combine(clonesDir, @"..\images\*");
            var harness = $$"""
                $script:alive = $true
                $script:vm = [pscustomobject]@{ Id = [guid]'{{vmId:D}}'; Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off' }
                function Get-VM { param([guid]$Id, $ErrorAction) if ($script:alive -and $Id -eq $script:vm.Id) { $script:vm } }
                function Get-VMHardDiskDrive {
                  param($VM, $VMSnapshot, $ErrorAction)
                  if ($VM) { @([pscustomobject]@{ Path = '{{wildcardPath}}' }, [pscustomobject]@{ Path = '{{bracketClone}}' }) } else { @() }
                }
                function Get-VMSnapshot { @() }
                function Get-VHD { param($Path, $ErrorAction) [pscustomobject]@{ ParentPath = '{{baseImg}}' } }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:alive = $false }
                """ + "\n" + Setup.RemoveVmByIdScript;

            Setup.RunPsWithEnv(harness, new()
            {
                ["VMLAB_VM_ID"] = vmId.ToString("D"),
                ["VMLAB_REQ_SB"] = "0",
                ["VMLAB_CLONES"] = clonesDir,
            });

            Assert.True(File.Exists(baseImg));
            Assert.Equal("base-image-must-survive", File.ReadAllText(baseImg));
            Assert.False(File.Exists(bracketClone));
            Assert.True(File.Exists(siblingClone), "-LiteralPath must not expand vm[1].vhdx to delete vm1.vhdx");

            // M6: VMLAB_REQ_SB=1 with parameterized VMLAB_MUTEX + UserVmFilter / StandbyVmFilter checks.
            var legacyId = Guid.NewGuid();
            var strandedId = Guid.NewGuid();
            var mutexName = "Local\\vmlab-test-m6-" + Guid.NewGuid().ToString("N");
            var sbHarness = $$"""
                $script:vms = @{
                  ([guid]'{{legacyId:D}}')   = [pscustomobject]@{ Id = [guid]'{{legacyId:D}}';   Name = 'vmlab-standby-legacy'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off' }
                  ([guid]'{{strandedId:D}}') = [pscustomobject]@{ Id = [guid]'{{strandedId:D}}'; Name = 'vmlab-standby-crash';  Notes = 'vmlab;S-1-5-21-1'; State = 'Saved' }
                }
                function Get-VM { param([guid]$Id, $ErrorAction) if ($Id) { $script:vms[$Id] } else { @($script:vms.Values) } }
                function Get-VMHardDiskDrive { @() }
                function Get-VMSnapshot {
                  param($VM, [string]$Name, $ErrorAction)
                  if ($VM -and $VM.Id -eq [guid]'{{strandedId:D}}') { [pscustomobject]@{ Name = 'vmlab-clean' } } else { @() }
                }
                function Stop-VM { param($VM, [switch]$TurnOff, [switch]$Force, $ErrorAction) $VM.State = 'Off' }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:vms.Remove($VM.Id) }

                $users = @(Get-VM | ? { {{Setup.UserVmFilter}} } | % Name) -join ','
                $sbs   = @(Get-VM | ? { {{Setup.StandbyVmFilter}} } | % Name) -join ','

                $env:VMLAB_VM_ID = '{{legacyId:D}}'
                & ([scriptblock]::Create($env:VMLAB_RM_SCRIPT))
                $legacyKept = $script:vms.ContainsKey([guid]'{{legacyId:D}}')

                $env:VMLAB_VM_ID = '{{strandedId:D}}'
                & ([scriptblock]::Create($env:VMLAB_RM_SCRIPT))
                $strandedGone = -not $script:vms.ContainsKey([guid]'{{strandedId:D}}')

                "users=$users;sbs=$sbs;legacyKept=$legacyKept;strandedGone=$strandedGone"
                """;
            var sbOut = Setup.RunPsWithEnv(sbHarness, new()
            {
                ["VMLAB_REQ_SB"] = "1",
                ["VMLAB_CLONES"] = clonesDir,
                ["VMLAB_MUTEX"] = mutexName,
                ["VMLAB_RM_SCRIPT"] = Setup.RemoveVmByIdScript,
            }).Trim();
            Assert.Equal("users=vmlab-standby-legacy;sbs=vmlab-standby-crash;legacyKept=True;strandedGone=True", sbOut);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ImageAddRepairsStaleMissingFileConfigEntryWithoutForceWhenNoVmsReferenceIt()
    {
        const string alice = "S-1-5-21-1-1001";
        const string bob = "S-1-5-21-1-1002";

        // 1. Authorization: missing disk file allows non-force rebuild for owner / admin, while still enforcing
        // ownership and shared-PC default-image protection.
        var singleCfg = new Config { AllowedSids = [alice], DefaultImage = "default" };
        singleCfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "old", Owner = alice };
        ImageBuilder.AuthorizeImageAdd(singleCfg, eval: true, hasSource: false, "default", force: false, alice, isAdmin: false, osArch: Architecture.X64, fileExists: _ => false);

        var sharedCfg = new Config { AllowedSids = [alice, bob], DefaultImage = "default" };
        sharedCfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "old", Owner = alice };
        sharedCfg.Images["alice-img"] = new ImageInfo { File = "alice-img.vhdx", Password = "old", Owner = alice };
        sharedCfg.Images["legacy-img"] = new ImageInfo { File = "legacy-img.vhdx", Password = "old", Owner = null };
        // Non-admin still cannot replace machine-wide default, another user's image, or a legacy null-owner image on a shared PC even if file is missing.
        Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "default", force: false, alice, isAdmin: false, osArch: Architecture.X64, fileExists: _ => false));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "alice-img", force: false, bob, isAdmin: false, osArch: Architecture.X64, fileExists: _ => false));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "legacy-img", force: false, alice, isAdmin: false, osArch: Architecture.X64, fileExists: _ => false));
        // Owner can repair their own custom missing image, and admin can repair default or legacy, without --force.
        ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "alice-img", force: false, alice, isAdmin: false, osArch: Architecture.X64, fileExists: _ => false);
        ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "default", force: false, bob, isAdmin: true, osArch: Architecture.X64, fileExists: _ => false);
        ImageBuilder.AuthorizeImageAdd(sharedCfg, eval: true, hasSource: false, "legacy-img", force: false, bob, isAdmin: true, osArch: Architecture.X64, fileExists: _ => false);

        var dir = Directory.CreateTempSubdirectory("vmlab-stale-repair-").FullName;
        try
        {
            var target = Path.Combine(dir, "default.vhdx");
            Assert.False(File.Exists(target));

            // 2. Stale entry with referencing VMs still requires --force and explains that those VMs reference the missing image.
            var newImgWithVm = Path.Combine(dir, ".default.withvm.tmp.vhdx");
            File.WriteAllText(newImgWithVm, "rebuilt-bytes");
            var vmId = Guid.NewGuid();
            var removed = new List<(Guid Id, bool Standby)>();
            var vmEx = Assert.Throws<InvalidOperationException>(() =>
                ImageBuilder.SwapImage(
                    "default", newImgWithVm, new ImageInfo { File = "default.vhdx", Password = "new-pw", Owner = alice },
                    force: false, allowReplace: true, callerSid: alice, isAdmin: false, imagesDir: dir,
                    loadConfig: () => singleCfg,
                    updateConfig: change => { change(singleCfg); return singleCfg; },
                    getVmlabVms: _ => [new ImageBuilder.VmOwnerInfo(vmId, "orphaned-vm", alice)],
                    getStandbyVms: _ => [],
                    removeVm: (id, sb) => removed.Add((id, sb))));
            Assert.Contains("missing its disk file", vmEx.Message);
            Assert.Contains("orphaned-vm", vmEx.Message);
            Assert.Contains("--force", vmEx.Message);
            Assert.Empty(removed);
            Assert.False(File.Exists(newImgWithVm));
            Assert.False(File.Exists(target));
            Assert.Equal("old", singleCfg.Images["default"].Password);

            // 2b. On a shared PC, another user's referencing VM under force=false throws UnauthorizedAccessException without leaking its name.
            var newImgOtherUserVm = Path.Combine(dir, ".alice-img.othervm.tmp.vhdx");
            File.WriteAllText(newImgOtherUserVm, "rebuilt-bytes");
            var otherVmEx = Assert.Throws<UnauthorizedAccessException>(() =>
                ImageBuilder.SwapImage(
                    "alice-img", newImgOtherUserVm, new ImageInfo { File = "alice-img.vhdx", Password = "new-pw", Owner = alice },
                    force: false, allowReplace: true, callerSid: alice, isAdmin: false, imagesDir: dir,
                    loadConfig: () => sharedCfg,
                    updateConfig: change => { change(sharedCfg); return sharedCfg; },
                    getVmlabVms: _ => [new ImageBuilder.VmOwnerInfo(Guid.NewGuid(), "secret-bob-vm", bob)],
                    getStandbyVms: _ => [],
                    removeVm: (id, sb) => removed.Add((id, sb))));
            Assert.Contains("another user", otherVmEx.Message);
            Assert.DoesNotContain("secret-bob-vm", otherVmEx.Message);
            Assert.Empty(removed);
            Assert.False(File.Exists(newImgOtherUserVm));

            // 3. Stale entry with 0 user VMs succeeds without --force, cleaning up any stale standby VMs.
            var newImgOk = Path.Combine(dir, ".default.ok.tmp.vhdx");
            File.WriteAllText(newImgOk, "rebuilt-bytes");
            var standbyId = Guid.NewGuid();
            ImageBuilder.SwapImage(
                "default", newImgOk, new ImageInfo { File = "default.vhdx", Password = "new-pw", Owner = alice },
                force: false, allowReplace: true, callerSid: alice, isAdmin: false, imagesDir: dir,
                loadConfig: () => singleCfg,
                updateConfig: change => { change(singleCfg); return singleCfg; },
                getVmlabVms: _ => [],
                getStandbyVms: _ => removed.Any(r => r.Id == standbyId) ? [] : [(standbyId, "vmlab-standby-stale")],
                removeVm: (id, sb) => removed.Add((id, sb)));
            Assert.Equal([(standbyId, true)], removed);
            Assert.True(File.Exists(target));
            Assert.Equal("rebuilt-bytes", File.ReadAllText(target));
            Assert.False(File.Exists(newImgOk));
            Assert.Equal("new-pw", singleCfg.Images["default"].Password);

            // 4. Now that default.vhdx exists on disk, SwapImage with force=false and 0 VMs refuses to overwrite it.
            var newImgExisting = Path.Combine(dir, ".default.existing.tmp.vhdx");
            File.WriteAllText(newImgExisting, "overwrite-attempt");
            var existingEx = Assert.Throws<InvalidOperationException>(() =>
                ImageBuilder.SwapImage(
                    "default", newImgExisting, new ImageInfo { File = "default.vhdx", Password = "pw3", Owner = alice },
                    force: false, allowReplace: true, callerSid: alice, isAdmin: false, imagesDir: dir,
                    loadConfig: () => singleCfg,
                    updateConfig: change => { change(singleCfg); return singleCfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (_, _) => { }));
            Assert.Contains("already exists", existingEx.Message);
            Assert.Contains("--force", existingEx.Message);
            Assert.Equal("rebuilt-bytes", File.ReadAllText(target));
            Assert.False(File.Exists(newImgExisting));

            // 5. v0.4 master.vhdx -> default.vhdx filename mismatch: existing master.vhdx refuses without --force,
            // while missing master.vhdx repairs cleanly into default.vhdx without --force.
            var legacyDir = Directory.CreateTempSubdirectory("vmlab-v04-repair-").FullName;
            try
            {
                var v04Cfg = new Config { AllowedSids = [alice], DefaultImage = "default" };
                v04Cfg.Images["default"] = new ImageInfo { File = "master.vhdx", Password = "old-v04", Owner = null };

                var masterFile = Path.Combine(legacyDir, "master.vhdx");
                File.WriteAllText(masterFile, "master-present");
                var attemptPresent = Path.Combine(legacyDir, ".default.present.tmp.vhdx");
                File.WriteAllText(attemptPresent, "new-default");
                Assert.Throws<InvalidOperationException>(() =>
                    ImageBuilder.SwapImage(
                        "default", attemptPresent, new ImageInfo { File = "default.vhdx", Password = "new-v04", Owner = alice },
                        force: false, allowReplace: true, callerSid: alice, isAdmin: false, imagesDir: legacyDir,
                        loadConfig: () => v04Cfg,
                        updateConfig: change => { change(v04Cfg); return v04Cfg; },
                        getVmlabVms: _ => [],
                        getStandbyVms: _ => [],
                        removeVm: (_, _) => { }));
                Assert.True(File.Exists(masterFile));
                Assert.False(File.Exists(Path.Combine(legacyDir, "default.vhdx")));

                File.Delete(masterFile);
                var attemptMissing = Path.Combine(legacyDir, ".default.missing.tmp.vhdx");
                File.WriteAllText(attemptMissing, "repaired-default");
                ImageBuilder.SwapImage(
                    "default", attemptMissing, new ImageInfo { File = "default.vhdx", Password = "new-v04", Owner = alice },
                    force: false, allowReplace: true, callerSid: alice, isAdmin: false, imagesDir: legacyDir,
                    loadConfig: () => v04Cfg,
                    updateConfig: change => { change(v04Cfg); return v04Cfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (_, _) => { });
                Assert.Equal("default.vhdx", v04Cfg.Images["default"].File);
                Assert.Equal("repaired-default", File.ReadAllText(Path.Combine(legacyDir, "default.vhdx")));
            }
            finally { Directory.Delete(legacyDir, true); }
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class Outcomes
{
    static JsonObject R(string json) => JsonNode.Parse(json)!.AsObject();

    [Theory]
    [InlineData("""{"ok":true,"exit":"0","stdout":"hi"}""", null, "ok", 0, 0)]
    [InlineData("""{"ok":true,"exit":"7"}""", null, "script_failed", 7, 7)]
    [InlineData("""{"ok":true,"exit":"timeout"}""", null, "timeout", null, 1)]
    [InlineData("""{"ok":true,"exit":"no result (VM busy?)"}""", null, "vm_error", null, 1)]
    [InlineData("""{"ok":false,"error":"no VM named 'x'"}""", null, "vm_error", null, 1)]
    [InlineData("""{"ok":false,"error":"cancelled"}""", null, "cancelled", null, 130)]
    [InlineData("""{"ok":true}""", null, "ok", null, 0)]                                  // cp: no exit code
    [InlineData(null, "the vmlab service isn't running", "vm_error", null, 1)]
    public void ScriptResultsAreKeptApartFromVmlabFailures(string? json, string? error, string outcome, int? exit, int processExit)
    {
        var o = Outcome.From("vm1", json is null ? null : R(json), error, 600, 1.23);
        Assert.Equal(outcome, o["outcome"]!.GetValue<string>());
        Assert.Equal(exit, o["exit"]?.GetValue<int>());
        Assert.Equal(processExit, Outcome.ExitCode(o));
        Assert.Equal(outcome is "ok" or "script_failed", o["error"] is null);
        Assert.Equal(1.2, o["durationSec"]!.GetValue<double>());
    }

    [Fact]
    public void WriteJobResultForwardsStdoutStderrAndFlushesWithoutJson()
    {
        // Use non-AutoFlush StreamWriters to verify explicit Flush() even when output has no trailing newline.
        static (int Exit, string Stdout, string Stderr, Exception? Thrown) Capture(JsonObject o, bool json)
        {
            using var outMs = new MemoryStream();
            using var errMs = new MemoryStream();
            using var outW = new StreamWriter(outMs, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = false };
            using var errW = new StreamWriter(errMs, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = false };
            try
            {
                var exit = Cli.WriteJobResult(o, json, outW, errW);
                return (exit, System.Text.Encoding.UTF8.GetString(outMs.ToArray()), System.Text.Encoding.UTF8.GetString(errMs.ToArray()), null);
            }
            catch (Exception ex)
            {
                return (-1, System.Text.Encoding.UTF8.GetString(outMs.ToArray()), System.Text.Encoding.UTF8.GetString(errMs.ToArray()), ex);
            }
        }

        // Stdout without trailing newline is written and flushed verbatim without --json.
        var noNewline = Outcome.From("vm1", R("""{"ok":true,"exit":"0","stdout":"no-newline","stderr":""}"""), null, 600, 0.5);
        var plainNoNl = Capture(noNewline, json: false);
        Assert.Equal(0, plainNoNl.Exit);
        Assert.Equal("no-newline", plainNoNl.Stdout);
        Assert.Equal("", plainNoNl.Stderr);
        var jsonNoNl = Capture(noNewline, json: true);
        Assert.Equal(0, jsonNoNl.Exit);
        Assert.Equal("no-newline", JsonNode.Parse(jsonNoNl.Stdout)!["stdout"]!.GetValue<string>());

        // Stderr-only output goes to stderr without --json (stdout stays empty), while --json embeds it on stdout.
        var errOnly = Outcome.From("vm1", R("""{"ok":true,"exit":"0","stdout":"","stderr":"stderr-only"}"""), null, 600, 0.5);
        var plainErr = Capture(errOnly, json: false);
        Assert.Equal(0, plainErr.Exit);
        Assert.Equal("", plainErr.Stdout);
        Assert.Equal("stderr-only", plainErr.Stderr);
        var jsonErr = Capture(errOnly, json: true);
        Assert.Equal("stderr-only", JsonNode.Parse(jsonErr.Stdout)!["stderr"]!.GetValue<string>());
        Assert.Equal("", jsonErr.Stderr);

        // Non-zero exit preserves both stdout and stderr and returns the script's exit code.
        var failed = Outcome.From("vm1", R("""{"ok":true,"exit":"5","stdout":"out-line\n","stderr":"err-line\n"}"""), null, 600, 1.0);
        var plainFail = Capture(failed, json: false);
        Assert.Equal(5, plainFail.Exit);
        Assert.Equal("out-line\n", plainFail.Stdout);
        Assert.Equal("err-line\n", plainFail.Stderr);

        // Timeout forwards partial stdout/stderr and appends the timeout diagnostic on stderr.
        var timedOut = Outcome.From("vm1", R("""{"ok":true,"exit":"timeout","stdout":"partial-out","stderr":"partial-err"}"""), null, 30, 30.0);
        var plainTmo = Capture(timedOut, json: false);
        Assert.Equal(1, plainTmo.Exit);
        Assert.Equal("partial-out", plainTmo.Stdout);
        Assert.StartsWith("partial-err", plainTmo.Stderr);
        Assert.Contains("timed out after 30 s", plainTmo.Stderr);

        // vm_error and cancelled preserve any partial stdout/stderr before throwing (matching --json).
        var vmErr = Outcome.From("vm1", R("""{"ok":true,"exit":"no result (VM busy?)","stdout":"before-drop","stderr":"err-before-drop"}"""), null, 600, 2.0);
        var plainVmErr = Capture(vmErr, json: false);
        Assert.IsType<InvalidOperationException>(plainVmErr.Thrown);
        Assert.Equal("before-drop", plainVmErr.Stdout);
        Assert.Equal("err-before-drop", plainVmErr.Stderr);

        var cancelled = Outcome.From("vm1", R("""{"ok":false,"error":"cancelled","stdout":"before-cancel","stderr":""}"""), null, 600, 1.0);
        var plainCancel = Capture(cancelled, json: false);
        Assert.IsType<InvalidOperationException>(plainCancel.Thrown);
        Assert.Equal("before-cancel", plainCancel.Stdout);
    }
}
