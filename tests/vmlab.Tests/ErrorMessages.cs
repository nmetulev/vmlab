using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public class ErrorMessages
{
    [Fact]
    public void ServiceNotRunningDistinguishesNotInstalledStoppedStartPendingStopPendingAndExeName()
    {
        var notInstalledDefault = Errors.ServiceNotRunning(Client.ServiceState.NotInstalled, @"C:\Program Files\vmlab\vmlab.exe");
        Assert.Contains("the vmlab service is not installed on this PC", notInstalledDefault);
        Assert.Contains("  vmlab setup", notInstalledDefault);
        Assert.DoesNotContain("net start vmlab", notInstalledDefault);

        var notInstalledDownload = Errors.ServiceNotRunning(Client.ServiceState.NotInstalled, @"C:\Users\alice\Downloads\vmlab-x64.exe");
        Assert.Contains("the vmlab service is not installed on this PC", notInstalledDownload);
        Assert.Contains(@"  .\vmlab-x64.exe setup", notInstalledDownload);

        var notInstalledArm = Errors.ServiceNotRunning(Client.ServiceState.NotInstalled, @"C:\Users\alice\Downloads\vmlab-arm64.exe");
        Assert.Contains(@"  .\vmlab-arm64.exe setup", notInstalledArm);

        var stopped = Errors.ServiceNotRunning(Client.ServiceState.Stopped, @"C:\Program Files\vmlab\vmlab.exe");
        Assert.Contains("the vmlab service is stopped", stopped);
        Assert.Contains("  net start vmlab", stopped);
        Assert.Contains("  vmlab setup", stopped);
        Assert.DoesNotContain("sc start", stopped);

        var stoppedDownload = Errors.ServiceNotRunning(Client.ServiceState.Stopped, @"C:\Downloads\vmlab-x64.exe");
        Assert.Contains("  net start vmlab", stoppedDownload);
        Assert.Contains(@"  .\vmlab-x64.exe setup", stoppedDownload);

        var startPending = Errors.ServiceNotRunning(Client.ServiceState.StartPending);
        Assert.Contains("still starting", startPending);
        Assert.Contains("Wait a few seconds", startPending);

        var stopPending = Errors.ServiceNotRunning(Client.ServiceState.StopPending);
        Assert.Contains("is stopping", stopPending);
        Assert.Contains("Wait a few seconds", stopPending);
        Assert.Contains("  net start vmlab", stopPending);

        var runningTimeout = Errors.ServiceNotRunning(Client.ServiceState.Running);
        Assert.Contains("did not answer in time", runningTimeout);
        Assert.Contains("  net stop vmlab\n  net start vmlab", runningTimeout);
        Assert.DoesNotContain("&&", runningTimeout);
        Assert.DoesNotContain("sc ", runningTimeout);

        var unknown = Errors.ServiceNotRunning(Client.ServiceState.Unknown, @"C:\Downloads\vmlab-x64.exe");
        Assert.Contains(@"  .\vmlab-x64.exe setup", unknown);
        Assert.Contains("  net start vmlab", unknown);
        Assert.DoesNotContain("sc start", unknown);
    }

    [Fact]
    public void ServiceVersionMismatchHandlesUpgradeDowngradeUncomparableAndExeName()
    {
        var upgrade = Errors.ServiceVersionMismatch("0.7.0", "0.8.0", @"C:\Program Files\vmlab\vmlab.exe");
        Assert.Equal(
            "the vmlab service needs to be updated (service is v0.7.0, CLI is v0.8.0). Update it once (requires admin):\n  vmlab setup",
            upgrade);

        var prereleaseUpgrade = Errors.ServiceVersionMismatch("0.7.0-rc2", "0.7.0", @"C:\Users\alice\Downloads\vmlab-x64.exe");
        Assert.Equal(
            "the vmlab service needs to be updated (service is v0.7.0-rc2, CLI is v0.7.0). Update it once (requires admin):\n  .\\vmlab-x64.exe setup",
            prereleaseUpgrade);

        var olderCli = Errors.ServiceVersionMismatch("0.8.0", "0.7.0", @"C:\Program Files\vmlab\vmlab.exe");
        Assert.Equal(
            "this vmlab CLI (v0.7.0) is older than the running service (v0.8.0). Open a new terminal or run the newer vmlab installation.",
            olderCli);
        Assert.DoesNotContain("setup", olderCli);

        var olderPrereleaseCli = Errors.ServiceVersionMismatch("0.7.0", "0.7.0-rc2");
        Assert.Contains("is older than the running service", olderPrereleaseCli);
        Assert.DoesNotContain("setup", olderPrereleaseCli);

        var uncomparable = Errors.ServiceVersionMismatch("unknown", "0.7.0", @"C:\Program Files\vmlab\vmlab.exe");
        Assert.Equal(
            "the vmlab service version (unknown) does not match this CLI (v0.7.0). Update the service from the newer package (requires admin):\n  vmlab setup",
            uncomparable);

        var uncomparableDownload = Errors.ServiceVersionMismatch("dev", "0.7.0", @"C:\Downloads\vmlab-arm64.exe");
        Assert.Equal(
            "the vmlab service version (dev) does not match this CLI (v0.7.0). Update the service from the newer package (requires admin):\n  .\\vmlab-arm64.exe setup",
            uncomparableDownload);

        var buildMetadataMismatch = Errors.ServiceVersionMismatch("0.7.0+1", "0.7.0+2", @"C:\Program Files\vmlab\vmlab.exe");
        Assert.Equal(
            "the vmlab service version (v0.7.0+1) does not match this CLI (v0.7.0+2). Update the service from the newer package (requires admin):\n  vmlab setup",
            buildMetadataMismatch);

        var prefixedNonSemver = Errors.ServiceVersionMismatch("v0.7.0", "0.8.0", @"C:\Program Files\vmlab\vmlab.exe");
        Assert.Contains("(v0.7.0)", prefixedNonSemver);
        Assert.DoesNotContain("(vv", prefixedNonSemver);
    }

    [Fact]
    public void CompareVersionsOrdersSemVerAndPrereleases()
    {
        string[] ordered =
        [
            "0.7.0-alpha",
            "0.7.0-alpha.1",
            "0.7.0-alpha.2",
            "0.7.0-alpha.10",
            "0.7.0-alpha.beta",
            "0.7.0-rc",
            "0.7.0-rc1",
            "0.7.0-rc02",
            "0.7.0-rc2",
            "0.7.0-rc10",
            "0.7.0",
            "0.7.1",
            "0.8.0",
            "1.0.0",
        ];

        for (int i = 0; i < ordered.Length; i++)
        {
            Assert.Equal(0, Errors.CompareVersions(ordered[i], ordered[i]));
            for (int j = i + 1; j < ordered.Length; j++)
            {
                Assert.True(Errors.CompareVersions(ordered[i], ordered[j]) < 0, $"Expected {ordered[i]} < {ordered[j]}");
                Assert.True(Errors.CompareVersions(ordered[j], ordered[i]) > 0, $"Expected {ordered[j]} > {ordered[i]}");
            }
        }

        // Build metadata does not affect SemVer precedence.
        Assert.Equal(0, Errors.CompareVersions("0.7.0+build1", "0.7.0+build2"));
        Assert.True(Errors.CompareVersions("0.7.0-rc1+a", "0.7.0+b") < 0);

        // Huge numeric prerelease identifiers must not throw.
        Assert.NotNull(Errors.CompareVersions("0.7.0-99999999999999999999999999", "0.7.0-1"));

        Assert.Null(Errors.CompareVersions("unknown", "0.7.0"));
        Assert.Null(Errors.CompareVersions("0.7.0", "unknown"));
        Assert.Null(Errors.CompareVersions("0.7", "0.7.0"));
        Assert.Null(Errors.CompareVersions("0.7.0-", "0.7.0"));
        Assert.Null(Errors.CompareVersions("0.7.0+", "0.7.0"));
        Assert.Null(Errors.CompareVersions("9999999999999.0.0", "0.7.0"));
        Assert.Null(Errors.CompareVersions("0.9999999999999.0", "0.7.0"));
        Assert.Null(Errors.CompareVersions("0.7.9999999999999", "0.7.0"));
        Assert.Null(Errors.CompareVersions("", "0.7.0"));
    }

    [Fact]
    public void ClientScmStateMappingAndMissingServiceQueryWork()
    {
        Assert.Equal(Client.ServiceState.Stopped, Client.MapScmState(1));
        Assert.Equal(Client.ServiceState.StartPending, Client.MapScmState(2));
        Assert.Equal(Client.ServiceState.StopPending, Client.MapScmState(3));
        Assert.Equal(Client.ServiceState.Running, Client.MapScmState(4));
        Assert.Equal(Client.ServiceState.StartPending, Client.MapScmState(5));
        Assert.Equal(Client.ServiceState.Unknown, Client.MapScmState(6));
        Assert.Equal(Client.ServiceState.Unknown, Client.MapScmState(7));
        Assert.Equal(Client.ServiceState.Unknown, Client.MapScmState(99));

        Assert.Equal(Client.ServiceState.NotInstalled, Client.QueryServiceState("vmlab-no-such-service-" + Guid.NewGuid().ToString("N")[..8]));
    }

    [Fact]
    public void AccessDeniedIncludesCallerIdentityQuotesSpacesAndRejectsShellMetacharacters()
    {
        var simple = Errors.AccessDenied(@"CONTOSO\alice");
        Assert.Equal(
            "your account (CONTOSO\\alice) does not have non-admin access to the vmlab service yet.\n"
            + "Run setup once to grant access (asks for admin permission):\n"
            + "  vmlab setup\n"
            + "If a different administrator account sets up this PC, run:\n"
            + @"  vmlab setup --user CONTOSO\alice",
            simple);
        Assert.DoesNotContain("not allowed", simple);

        var spaced = Errors.AccessDenied(@"CONTOSO\Ada Lovelace");
        Assert.Contains("your account (\"CONTOSO\\Ada Lovelace\") does not have non-admin access to the vmlab service yet.", spaced);
        Assert.Contains("  vmlab setup", spaced);
        Assert.Contains("  vmlab setup --user \"CONTOSO\\Ada Lovelace\"", spaced);

        foreach (var missing in new string?[] { null, "", "   " })
        {
            var fallback = Errors.AccessDenied(missing);
            Assert.Equal(
                "your Windows account does not have non-admin access to the vmlab service yet.\n"
                + "Run setup once to grant access (asks for admin permission):\n"
                + "  vmlab setup\n"
                + "If a different administrator account sets up this PC, run:\n"
                + @"  vmlab setup --user <DOMAIN\name>",
                fallback);
        }

        foreach (var unsafeName in new[]
        {
            @"CONTOSO\a&calc",
            @"CONTOSO\$(whoami)",
            @"CONTOSO\a`nb",
            @"CONTOSO\%TEMP%",
            "CONTOSO\\a\"b",
            "CONTOSO\\alice\nwhoami",
        })
        {
            var msg = Errors.AccessDenied(unsafeName);
            Assert.Contains("your Windows account does not have non-admin access to the vmlab service yet.", msg);
            Assert.Contains(@"  vmlab setup --user <DOMAIN\name>", msg);
            Assert.DoesNotContain(unsafeName, msg);
        }
    }

    [Fact]
    public void NoBaseImagesIsArchitectureAwareAndEveryCommandLineIsCopyPasteable()
    {
        var x64 = Errors.NoBaseImages(isArm64: false);
        Assert.Contains("no base images yet.", x64);
        Assert.Contains("\n  vmlab image add --eval\n", x64);
        Assert.Contains("\n  vmlab image add --source <windows.iso>", x64);
        Assert.DoesNotContain("no admin", x64);
        foreach (var line in x64.Split('\n').Where(l => l.StartsWith("  ")))
        {
            Assert.DoesNotContain("(", line);
            Assert.DoesNotContain(")", line);
        }

        var arm64 = Errors.NoBaseImages(isArm64: true);
        Assert.Contains("no base images yet.", arm64);
        Assert.Contains("\n  vmlab image add --source <windows-arm64.iso>", arm64);
        Assert.DoesNotContain("--eval", arm64);
        foreach (var line in arm64.Split('\n').Where(l => l.StartsWith("  ")))
        {
            Assert.DoesNotContain("(", line);
            Assert.DoesNotContain(")", line);
        }

        // Config.Image with 0 images uses the same architecture-aware guidance.
        var empty = new Config();
        var exX64 = Assert.Throws<ArgumentException>(() => empty.Image("default", isArm64: false));
        Assert.Equal(x64, exX64.Message);
        var exArm = Assert.Throws<ArgumentException>(() => empty.Image("default", isArm64: true));
        Assert.Equal(arm64, exArm.Message);
    }

    [Fact]
    public void UnknownImageListsAvailableImagesAndSuggestsCommands()
    {
        var cfg = new Config();
        cfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p" };
        cfg.Images["win10"] = new ImageInfo { File = "win10.vhdx", Password = "p" };

        var exX64 = Assert.Throws<ArgumentException>(() => cfg.Image("dev", isArm64: false));
        Assert.Contains("no image named 'dev'. Available images: default, win10.", exX64.Message);
        Assert.Contains("vmlab image list", exX64.Message);
        Assert.Contains("vmlab image add --eval --name dev", exX64.Message);
        Assert.Contains("vmlab image add --source <windows.iso> --name dev", exX64.Message);

        var exArm = Assert.Throws<ArgumentException>(() => cfg.Image("dev", isArm64: true));
        Assert.Contains("no image named 'dev'. Available images: default, win10.", exArm.Message);
        Assert.Contains("vmlab image add --source <windows-arm64.iso> --name dev", exArm.Message);
        Assert.DoesNotContain("--eval", exArm.Message);

        // Default image name omits redundant --name default.
        var exDef = Errors.UnknownImage("default", ["win10"], isArm64: false);
        Assert.Contains("vmlab image add --eval\n", exDef);
        Assert.DoesNotContain("--name default", exDef);
    }

    [Fact]
    public void MissingImageFileOmitsForceAndHandlesDefaultAndSiblingCasesAcrossArchitectures()
    {
        const string defPath = @"C:\ProgramData\vmlab\images\default.vhdx";
        var x64Alone = Errors.MissingImageFile("default", defPath, [], isArm64: false, isDefault: true, hasOtherEntries: false);
        Assert.Contains($"base image 'default' is missing its disk file ({defPath}).", x64Alone);
        Assert.Contains("  vmlab image add --eval\n", x64Alone);
        Assert.Contains("  vmlab image add --source <windows.iso>\n", x64Alone);
        Assert.Contains("  vmlab image rm default", x64Alone);
        Assert.DoesNotContain("--force", x64Alone);
        Assert.DoesNotContain("--name default", x64Alone);
        Assert.DoesNotContain("Or use another image", x64Alone);

        // Broken default image with valid siblings puts 'image default' before 'image rm' so copy-paste works.
        var x64DefaultWithOthers = Errors.MissingImageFile("default", defPath, ["win10", "win11"], isArm64: false, isDefault: true, hasOtherEntries: true);
        Assert.DoesNotContain("--force", x64DefaultWithOthers);
        Assert.Contains("available: win10, win11", x64DefaultWithOthers);
        int idxSwitch = x64DefaultWithOthers.IndexOf("  vmlab image default win10", StringComparison.Ordinal);
        int idxRm = x64DefaultWithOthers.IndexOf("  vmlab image rm default", StringComparison.Ordinal);
        Assert.True(idxSwitch > 0 && idxRm > idxSwitch);

        // Broken default image where all sibling entries are also broken omits standalone 'image rm'.
        var x64DefaultAllBroken = Errors.MissingImageFile("default", defPath, [], isArm64: false, isDefault: true, hasOtherEntries: true);
        Assert.DoesNotContain("vmlab image rm default", x64DefaultAllBroken);

        // Non-default broken image with valid siblings shows standalone 'image rm'.
        var x64NonDefault = Errors.MissingImageFile("lab", @"C:\ProgramData\vmlab\images\lab.vhdx", ["win10", "win11"], isArm64: false, isDefault: false, hasOtherEntries: true);
        Assert.Contains("base image 'lab' is missing its disk file", x64NonDefault);
        Assert.Contains("  vmlab image add --eval --name lab\n", x64NonDefault);
        Assert.Contains("  vmlab image add --source <windows.iso> --name lab\n", x64NonDefault);
        Assert.DoesNotContain("--force", x64NonDefault);
        Assert.Contains("  vmlab new --image win10", x64NonDefault);
        Assert.Contains("  vmlab image default win10", x64NonDefault);
        Assert.Contains("Or remove the broken entry:\n  vmlab image rm lab", x64NonDefault);

        var arm64 = Errors.MissingImageFile("lab", @"C:\ProgramData\vmlab\images\lab.vhdx", ["win11-arm"], isArm64: true, isDefault: false, hasOtherEntries: true);
        Assert.Contains("  vmlab image add --source <windows-arm64.iso> --name lab\n", arm64);
        Assert.DoesNotContain("--eval", arm64);
        Assert.DoesNotContain("--force", arm64);
        Assert.Contains("  vmlab new --image win11-arm", arm64);
        Assert.Contains("  vmlab image default win11-arm", arm64);
    }

    [Fact]
    public void DefaultImageCannotBeRemovedEmitsValidCommandsForAllArchitecturesAndNames()
    {
        var withOthers = Errors.DefaultImageCannotBeRemoved("default", ["win10", "win11"], isArm64: false);
        Assert.Contains("  vmlab image default win10", withOthers);
        Assert.Contains("Available images: win10, win11.", withOthers);

        var soleDefaultX64 = Errors.DefaultImageCannotBeRemoved("default", [], isArm64: false);
        Assert.Contains("  vmlab image add --eval --force", soleDefaultX64);
        Assert.Contains("  vmlab image add --source <windows.iso> --force", soleDefaultX64);
        Assert.DoesNotContain("--name default", soleDefaultX64);
        // Every suggested command parses cleanly through Cli.ParseImageArgs.
        var parsedEval = Cli.ParseImageArgs(["image", "add", "--eval", "--force"]);
        Assert.True(parsedEval.Eval && parsedEval.Force && parsedEval.Target == "default");

        var soleCustomX64 = Errors.DefaultImageCannotBeRemoved("win11", [], isArm64: false);
        Assert.Contains("  vmlab image add --eval --name win11 --force", soleCustomX64);
        Assert.Contains("  vmlab image add --source <windows.iso> --name win11 --force", soleCustomX64);
        var parsedCustom = Cli.ParseImageArgs(["image", "add", "--eval", "--name", "win11", "--force"]);
        Assert.Equal("win11", parsedCustom.Target);

        var soleCustomArm = Errors.DefaultImageCannotBeRemoved("win11", [], isArm64: true);
        Assert.Contains("  vmlab image add --source <windows-arm64.iso> --name win11 --force", soleCustomArm);
        Assert.DoesNotContain("--eval", soleCustomArm);
    }

    [Fact]
    public void ValidateNewImageAndValidateImageRemoveCoverAllBranchesAndOwnershipChecks()
    {
        const string alice = "S-1-5-21-1-1001";
        const string bob = "S-1-5-21-1-1002";

        // ValidateNewImage: 0 images on x64 and Arm64.
        var emptyCfg = new Config { AllowedSids = [alice] };
        var emptyX64 = Assert.Throws<ArgumentException>(() => PipeServer.ValidateNewImage(emptyCfg, null, _ => false, isArm64: false));
        Assert.Contains("vmlab image add --eval", emptyX64.Message);
        var emptyArm = Assert.Throws<ArgumentException>(() => PipeServer.ValidateNewImage(emptyCfg, null, _ => false, isArm64: true));
        Assert.Contains("vmlab image add --source <windows-arm64.iso>", emptyArm.Message);
        Assert.DoesNotContain("--eval", emptyArm.Message);

        // ValidateNewImage: unknown image & stale DefaultImage pointing to a removed name.
        var staleDefCfg = new Config { AllowedSids = [alice], DefaultImage = "removed-default" };
        staleDefCfg.Images["good"] = new ImageInfo { File = "good.vhdx", Password = "p", Owner = alice };
        var staleDefEx = Assert.Throws<ArgumentException>(() => PipeServer.ValidateNewImage(staleDefCfg, null, _ => true, isArm64: false));
        Assert.Contains("no image named 'removed-default'. Available images: good.", staleDefEx.Message);
        var unknownEx = Assert.Throws<ArgumentException>(() => PipeServer.ValidateNewImage(staleDefCfg, "nope", _ => true, isArm64: false));
        Assert.Contains("no image named 'nope'. Available images: good.", unknownEx.Message);

        var cfg = new Config { AllowedSids = [alice], DefaultImage = "default" };
        cfg.Images["also-broken"] = new ImageInfo { File = "also-broken.vhdx", Password = "p", Owner = alice };
        cfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = alice };
        cfg.Images["good"] = new ImageInfo { File = "good.vhdx", Password = "p", Owner = alice };

        // ValidateNewImage filters out other broken images and orders 'image default' before 'image rm' for broken default.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            PipeServer.ValidateNewImage(cfg, requestedImage: null, fileExists: p => p.EndsWith("good.vhdx", StringComparison.OrdinalIgnoreCase), isArm64: false));
        Assert.Contains("base image 'default' is missing its disk file", ex.Message);
        Assert.Contains("available: good", ex.Message);
        Assert.DoesNotContain("also-broken", ex.Message);
        Assert.DoesNotContain("--force", ex.Message);
        Assert.Contains("vmlab new --image good", ex.Message);
        Assert.True(ex.Message.IndexOf("vmlab image default good", StringComparison.Ordinal) < ex.Message.IndexOf("vmlab image rm default", StringComparison.Ordinal));

        // ValidateNewImage when all siblings are also broken: no 'Or use another image' and no failing 'vmlab image rm default'.
        var allBrokenEx = Assert.Throws<InvalidOperationException>(() =>
            PipeServer.ValidateNewImage(cfg, requestedImage: null, fileExists: _ => false, isArm64: false));
        Assert.DoesNotContain("Or use another image", allBrokenEx.Message);
        Assert.DoesNotContain("vmlab image rm default", allBrokenEx.Message);

        // ValidateNewImage on Arm64 for a non-default broken image.
        var armMissingEx = Assert.Throws<InvalidOperationException>(() =>
            PipeServer.ValidateNewImage(cfg, requestedImage: "also-broken", fileExists: p => p.EndsWith("good.vhdx", StringComparison.OrdinalIgnoreCase), isArm64: true));
        Assert.Contains("vmlab image add --source <windows-arm64.iso> --name also-broken", armMissingEx.Message);
        Assert.DoesNotContain("--eval", armMissingEx.Message);
        Assert.Contains("vmlab image rm also-broken", armMissingEx.Message);

        // ValidateNewImage passes when the requested image file exists.
        PipeServer.ValidateNewImage(cfg, requestedImage: "good", fileExists: p => p.EndsWith("good.vhdx", StringComparison.OrdinalIgnoreCase), isArm64: false);

        // ValidateImageRemove: null and unknown image names throw ArgumentException.
        Assert.Throws<ArgumentException>(() => PipeServer.ValidateImageRemove(cfg, null, alice, admin: false, fileExists: _ => true));
        Assert.Contains("no image named 'nope'", Assert.Throws<ArgumentException>(() =>
            PipeServer.ValidateImageRemove(cfg, "nope", alice, admin: false, fileExists: _ => true)).Message);

        // ValidateImageRemove: rejects removing default when siblings exist, preferring valid sibling ('good') over 'also-broken'.
        var rmDef = Assert.Throws<ArgumentException>(() =>
            PipeServer.ValidateImageRemove(cfg, "default", alice, admin: false, fileExists: p => p.EndsWith("good.vhdx", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("is the default image", rmDef.Message);
        Assert.Contains("  vmlab image default good", rmDef.Message);
        Assert.DoesNotContain("also-broken", rmDef.Message);

        // ValidateImageRemove: when default is the ONLY image and its disk file is missing, single-user owner can remove it (returns expectMissing=true).
        var soleBroken = new Config { AllowedSids = [alice], DefaultImage = "default" };
        soleBroken.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = alice };
        Assert.True(PipeServer.ValidateImageRemove(soleBroken, "default", alice, admin: false, fileExists: _ => false));

        // If the sole default image's file DOES exist, removing it is refused with valid replacement commands (x64 & Arm64).
        var soleExistsX64 = Assert.Throws<ArgumentException>(() =>
            PipeServer.ValidateImageRemove(soleBroken, "default", alice, admin: false, fileExists: _ => true, isArm64: false));
        Assert.Contains("vmlab image add --eval --force", soleExistsX64.Message);
        Assert.Contains("vmlab image add --source <windows.iso> --force", soleExistsX64.Message);
        var soleExistsArm = Assert.Throws<ArgumentException>(() =>
            PipeServer.ValidateImageRemove(soleBroken, "default", alice, admin: false, fileExists: _ => true, isArm64: true));
        Assert.Contains("vmlab image add --source <windows-arm64.iso> --force", soleExistsArm.Message);
        Assert.DoesNotContain("--eval", soleExistsArm.Message);

        // ValidateImageRemove: non-default image ownership & legacy Owner==null checks (CanModifyImage path).
        var sharedImgs = new Config { AllowedSids = [alice, bob], DefaultImage = "default" };
        sharedImgs.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = alice };
        sharedImgs.Images["alice-img"] = new ImageInfo { File = "alice-img.vhdx", Password = "p", Owner = alice };
        sharedImgs.Images["legacy-img"] = new ImageInfo { File = "legacy-img.vhdx", Password = "p", Owner = null };

        // Non-owner Bob cannot delete Alice's non-default image or a legacy null-owner image on a shared PC.
        Assert.Throws<UnauthorizedAccessException>(() =>
            PipeServer.ValidateImageRemove(sharedImgs, "alice-img", bob, admin: false, fileExists: _ => true));
        Assert.Throws<UnauthorizedAccessException>(() =>
            PipeServer.ValidateImageRemove(sharedImgs, "legacy-img", bob, admin: false, fileExists: _ => true));
        // Owner Alice can delete her own non-default image (returns expectMissing=false); admin Bob can delete either.
        Assert.False(PipeServer.ValidateImageRemove(sharedImgs, "alice-img", alice, admin: false, fileExists: _ => true));
        Assert.False(PipeServer.ValidateImageRemove(sharedImgs, "alice-img", bob, admin: true, fileExists: _ => true));
        Assert.False(PipeServer.ValidateImageRemove(sharedImgs, "legacy-img", bob, admin: true, fileExists: _ => true));

        // Single-user PC: single allowed user can delete a legacy Owner==null non-default image.
        var singleLegacy = new Config { AllowedSids = [alice], DefaultImage = "default" };
        singleLegacy.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = alice };
        singleLegacy.Images["legacy-img"] = new ImageInfo { File = "legacy-img.vhdx", Password = "p", Owner = null };
        Assert.False(PipeServer.ValidateImageRemove(singleLegacy, "legacy-img", alice, admin: false, fileExists: _ => true));

        // On a shared PC, non-admin still cannot remove the sole broken default image; admin can.
        var sharedBroken = new Config { AllowedSids = [alice, bob], DefaultImage = "default" };
        sharedBroken.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = alice };
        Assert.Throws<UnauthorizedAccessException>(() =>
            PipeServer.ValidateImageRemove(sharedBroken, "default", alice, admin: false, fileExists: _ => false));
        Assert.True(PipeServer.ValidateImageRemove(sharedBroken, "default", bob, admin: true, fileExists: _ => false));
    }

    [Fact]
    public void VmlabCoreFallbackErrorsCoverNewResetImageRmUnknownVmAndArm64Branches()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-err-core-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(imgDir);
            // Only 'good.vhdx' exists; 'default.vhdx' and 'also-broken.vhdx' are missing on disk.
            File.WriteAllText(Path.Combine(imgDir, "good.vhdx"), "stub");
            File.WriteAllText(Path.Combine(dir, "config.json"), """
                {
                  "allowedSids": ["S-1-5-21-1-1001", "S-1-5-21-1-1002"],
                  "defaultImage": "default",
                  "images": {
                    "also-broken": { "file": "also-broken.vhdx", "password": "pw", "adminUser": "vmlab-admin" },
                    "default": { "file": "default.vhdx", "password": "pw", "adminUser": "vmlab-admin" },
                    "good": { "file": "good.vhdx", "password": "pw", "adminUser": "vmlab-admin" }
                  }
                }
                """);

            var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
            var qDir = dir.Replace("'", "''");
            var mutexName = "Local\\vmlab-err-test-" + Guid.NewGuid().ToString("N");
            var script = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fnName in 'Clear-VmCache', 'Read-Images', 'Test-IsArm64', 'Format-NoImagesError', 'Format-UnknownImageError', 'Format-MissingImageError', 'New-AdminMutexSecurity', 'New-StandbyMutex', 'Invoke-WithStandbyLock', 'Test-Owner', 'Test-UserVmlabVm', 'Get-VmMemoryConfig', 'Invoke-Request') {
                  $fn = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $fnName }, $true)
                  . ([scriptblock]::Create($fn.Extent.Text))
                }
                $data = '{{qDir}}'
                $images = Join-Path $data 'images'
                $clones = Join-Path $data 'clones'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:cleanCheckpoint = 'vmlab-clean'
                $script:standbyMutexName = '{{mutexName}}'
                function Done([hashtable]$o) { $o['ok'] = $true; $o | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $Result -Encoding UTF8 }
                function Progress($m) { }
                function Remove-StandbyVms { param([string]$imageFilter, [switch]$ThrowOnError) }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                $script:mockVms = @(
                  [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'myvm'; Notes = 'vmlab;S-1-5-21-1-1001'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(1) },
                  [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'myvm2'; Notes = 'vmlab;S-1-5-21-1-1001'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(1) },
                  [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'secret-bob-vm'; Notes = 'vmlab;S-1-5-21-1-1002'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(1) }
                )
                function Get-VM { param([string]$Name, $ErrorAction) if (-not $Name) { $script:mockVms } else { $script:mockVms | Where-Object { $_.Name -eq $Name } | Select-Object -First 1 } }
                function Get-VMSnapshot { param([string]$VMName, [string]$Name, $ErrorAction) $null }
                function Get-VMHardDiskDrive { param([string]$VMName) @([pscustomobject]@{ Path = "C:\clones\$VMName.vhdx" }) }
                $script:imgMap = @{ 'myvm' = 'default'; 'myvm2' = 'default'; 'secret-bob-vm' = 'good' }
                function Image-Of($n) { $script:imgMap[$n] }
                function Get-VMNetworkAdapter { param($VMName, $ErrorAction) @() }
                function Call-Verb([hashtable]$p) {
                  $rf = Join-Path '{{qDir}}' ("r-" + [guid]::NewGuid().ToString('N') + '.json')
                  $p['Result'] = $rf
                  Invoke-Request @p
                  Get-Content -LiteralPath $rf -Raw | ConvertFrom-Json
                }
                $rNewMissing = Call-Verb @{ Verb = 'new'; Name = 'vm2'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rNewUnknown = Call-Verb @{ Verb = 'new'; Name = 'vm2'; Image = 'nope'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rResetMissing = Call-Verb @{ Verb = 'reset'; Name = 'myvm'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rUnknownVm = Call-Verb @{ Verb = 'start'; Name = 'missing-vm'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rUnknownStandby = Call-Verb @{ Verb = 'start'; Name = 'vmlab-standby-abc123'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rImgRmUnknown = Call-Verb @{ Verb = 'image-rm'; Image = 'nope'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rImgRmOwnTwo = Call-Verb @{ Verb = 'image-rm'; Image = 'default'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rImgRmOtherUser = Call-Verb @{ Verb = 'image-rm'; Image = 'good'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }

                # ExpectMissing='true' refuses to unlink a file that reappeared on disk.
                $script:mockVms = @()
                $rUnknownZeroVms = Call-Verb @{ Verb = 'start'; Name = 'fresh-vm'; Owner = 'S-1-5-21-1-1001'; Admin = 'false' }
                $rExpectMissingRestored = Call-Verb @{ Verb = 'image-rm'; Image = 'good'; Owner = 'S-1-5-21-1-1001'; Admin = 'true'; ExpectMissing = 'true' }
                $goodStillOnDisk = Test-Path -LiteralPath (Join-Path $images 'good.vhdx')

                # Direct Arm64 formatter branches.
                Read-Images
                $armNoImgs = Format-NoImagesError $true
                $armUnknown = Format-UnknownImageError 'dev' $true
                $armMissing = Format-MissingImageError 'also-broken' (Join-Path $images 'also-broken.vhdx') $true

                @{
                  newMissing = "$($rNewMissing.error)"
                  newUnknown = "$($rNewUnknown.error)"
                  resetMissing = "$($rResetMissing.error)"
                  unknownVm = "$($rUnknownVm.error)"
                  unknownStandby = "$($rUnknownStandby.error)"
                  unknownZeroVms = "$($rUnknownZeroVms.error)"
                  imgRmUnknown = "$($rImgRmUnknown.error)"
                  imgRmOwnTwo = "$($rImgRmOwnTwo.error)"
                  imgRmOtherUser = "$($rImgRmOtherUser.error)"
                  expectMissingRestored = "$($rExpectMissingRestored.error)"
                  goodStillOnDisk = $goodStillOnDisk
                  armNoImgs = $armNoImgs
                  armUnknown = $armUnknown
                  armMissing = $armMissing
                } | ConvertTo-Json -Compress
                """;
            var res = JsonNode.Parse(Ps.RunCode(script))!.AsObject();

            var newMissing = res["newMissing"]!.GetValue<string>();
            Assert.Contains("base image 'default' is missing its disk file", newMissing);
            Assert.DoesNotContain("--force", newMissing);
            Assert.DoesNotContain("also-broken", newMissing);
            Assert.Contains("vmlab new --image good", newMissing);
            Assert.True(newMissing.IndexOf("vmlab image default good", StringComparison.Ordinal) < newMissing.IndexOf("vmlab image rm default", StringComparison.Ordinal));

            var newUnknown = res["newUnknown"]!.GetValue<string>();
            Assert.Contains("no image named 'nope'. Available images: also-broken, default, good.", newUnknown);
            Assert.Contains("vmlab image list", newUnknown);

            var resetMissing = res["resetMissing"]!.GetValue<string>();
            Assert.Contains("base image 'default' is missing its disk file", resetMissing);
            Assert.DoesNotContain("--force", resetMissing);
            Assert.Contains("vmlab image add", resetMissing);

            var unknownVm = res["unknownVm"]!.GetValue<string>();
            Assert.Contains("no VM named 'missing-vm'. Your VMs: myvm, myvm2.", unknownVm);
            Assert.Contains("Run 'vmlab list' to see your VMs, or 'vmlab new missing-vm' to create one.", unknownVm);

            var unknownStandby = res["unknownStandby"]!.GetValue<string>();
            Assert.Contains("no VM named 'vmlab-standby-abc123'", unknownStandby);
            Assert.Contains("vmlab new <vm>", unknownStandby);
            Assert.DoesNotContain("vmlab new vmlab-standby-abc123", unknownStandby);

            var unknownZero = res["unknownZeroVms"]!.GetValue<string>();
            Assert.Contains("no VM named 'fresh-vm'. You have no VMs yet.", unknownZero);
            Assert.Contains("Run 'vmlab list' to see your VMs, or 'vmlab new fresh-vm' to create one.", unknownZero);

            var imgRmUnknown = res["imgRmUnknown"]!.GetValue<string>();
            Assert.Contains("no image named 'nope'. Available images:", imgRmUnknown);

            var imgRmOwnTwo = res["imgRmOwnTwo"]!.GetValue<string>();
            Assert.Contains("image 'default' is used by 2 VM(s) (myvm, myvm2)", imgRmOwnTwo);
            Assert.Contains("  vmlab rm myvm myvm2", imgRmOwnTwo);

            var imgRmOther = res["imgRmOtherUser"]!.GetValue<string>();
            Assert.Contains("1 VM(s) belonging to another user", imgRmOther);
            Assert.DoesNotContain("secret-bob-vm", imgRmOther);

            Assert.Contains("restored on disk", res["expectMissingRestored"]!.GetValue<string>());
            Assert.True(res["goodStillOnDisk"]!.GetValue<bool>());

            var armNoImgs = res["armNoImgs"]!.GetValue<string>();
            Assert.Contains("vmlab image add --source <windows-arm64.iso>", armNoImgs);
            Assert.DoesNotContain("--eval", armNoImgs);

            var armUnknown = res["armUnknown"]!.GetValue<string>();
            Assert.Contains("vmlab image add --source <windows-arm64.iso> --name dev", armUnknown);
            Assert.DoesNotContain("--eval", armUnknown);

            var armMissing = res["armMissing"]!.GetValue<string>();
            Assert.Contains("vmlab image add --source <windows-arm64.iso> --name also-broken", armMissing);
            Assert.DoesNotContain("--eval", armMissing);
            Assert.DoesNotContain("--force", armMissing);
            Assert.Contains("vmlab new --image good", armMissing);
            Assert.Contains("vmlab image rm also-broken", armMissing);
        }
        finally { Directory.Delete(dir, true); }
    }
}
