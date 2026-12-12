using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Vmlab;

// vmlab setup [--image <vhdx|iso> | --eval] [--name <image>] [--provision <file>] [--user DOMAIN\name] [--force]   (as admin; asks for elevation if needed)
// vmlab uninstall [--purge] [--force]
static partial class Setup
{
    internal sealed record SetupOptions(string? Image, string? User, string? UserSid, bool? Standby, bool Force, bool Eval, string ImageName, bool HasNameFlag, string? Provision = null);
    internal sealed record ValidatedProvision(string FullPath, string Extension);

    static readonly string[] ProvisionExtensions = [".dsc.yaml", ".ps1", ".winget", ".yaml"];

    internal static string ProvisionExtension(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("--provision needs a file path");
        var fileName = Path.GetFileName(path.TrimEnd('\\', '/'));
        if (fileName.Contains(':'))
            throw new ArgumentException($"invalid --provision file name '{fileName}'");
        foreach (var ext in ProvisionExtensions)
        {
            if (fileName.Length > ext.Length && fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return ext;
        }
        throw new ArgumentException($"unsupported --provision file type '{(fileName.Length > 0 ? fileName : path)}': use .ps1, .dsc.yaml, .winget, or .yaml");
    }

    internal static ValidatedProvision ValidateProvisionFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("--provision needs a file path");
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException($"--provision must be a local file path (UNC and device paths are not supported): {path}");
        var ext = ProvisionExtension(path);
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) { throw new ArgumentException($"invalid --provision path '{path}': {e.Message}", e); }
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\')
            throw new ArgumentException($"--provision must be a local file path: {path}");
        if (full.IndexOf(':', 2) >= 0)
            throw new ArgumentException($"invalid --provision path '{path}'");
        if (full.TrimEnd('\\', '/').Length != full.Length)
            throw new ArgumentException($"--provision must be a file, not a directory: {path}");
        FileAttributes attr;
        try { attr = File.GetAttributes(full); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new FileNotFoundException($"--provision file not found: {path}");
        }
        // Check LinkTarget rather than raw FileAttributes.ReparsePoint so OneDrive and CompactOS files work while
        // symlinks and directory junctions are rejected.
        FileSystemInfo leafInfo = attr.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(full) : new FileInfo(full);
        if (leafInfo.LinkTarget is not null)
            throw new ArgumentException($"--provision cannot use a link: {path}");
        if (attr.HasFlag(FileAttributes.Directory))
            throw new ArgumentException($"--provision must be a file, not a directory: {path}");
        var root = Path.GetPathRoot(full)?.TrimEnd('\\', '/') ?? "";
        for (var cur = Path.GetDirectoryName(full)?.TrimEnd('\\', '/');
             !string.IsNullOrEmpty(cur) && cur.Length > root.Length;
             cur = Path.GetDirectoryName(cur)?.TrimEnd('\\', '/'))
        {
            var di = new DirectoryInfo(cur);
            if (di.LinkTarget is not null)
                throw new ArgumentException($"--provision path cannot go through a link ({cur})");
        }
        return new ValidatedProvision(full, ext);
    }

    internal static string StageProvisionFile(string path, string workDir)
    {
        var validated = ValidateProvisionFile(path);
        Directory.CreateDirectory(workDir);
        var staged = Path.Combine(workDir, "provision" + validated.Extension);
        using var handle = CreateFileW(validated.FullPath, GENERIC_READ, FILE_SHARE_READ, 0, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, 0);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            if (err is 2 or 3) throw new FileNotFoundException($"--provision file not found: {path}");
            throw new IOException($"could not open --provision file '{path}' (error {err})");
        }
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException($"could not inspect --provision file '{path}' (error {Marshal.GetLastWin32Error()})");
        if ((info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
            throw new ArgumentException($"--provision must be a file, not a directory: {path}");
        // Verify the open handle's resolved final path matches the validated long path so swapped symlinks/junctions
        // cannot redirect reads (TOCTOU) while still allowing OneDrive/CompactOS files and 8.3 short paths.
        var finalPath = GetFinalPath(handle);
        var expectedLong = GetLongPath(validated.FullPath);
        if (!string.Equals(finalPath, expectedLong, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"--provision cannot use a link or redirected path: {path}");
        using var src = new FileStream(handle, FileAccess.Read);
        using var dst = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
        return staged;
    }

    internal static string[] WithResolvedPaths(string[] a, string? imagePath, string? provisionFullPath)
    {
        if (imagePath is null && provisionFullPath is null) return a;
        var imageFull = imagePath is not null ? Path.GetFullPath(imagePath) : null;
        var copy = (string[])a.Clone();
        for (int i = 0; i + 1 < copy.Length; i++)
        {
            if (copy[i] == "--provision" && provisionFullPath is not null)
                copy[++i] = provisionFullPath;
            else if (copy[i] == "--image" && imageFull is not null)
                copy[++i] = imageFull;
        }
        return copy;
    }

    internal static string ResolveBuildImageInput(
        string image,
        string workDir,
        Action<string> log,
        CancellationToken cancel = default,
        long reserveFreeBytes = 0)
    {
        if (!image.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            return image;
        try
        {
            return IsoReader.ExtractInstallImage(image, workDir, log, cancel, reserveFreeBytes);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException)
        {
            log($"Couldn't read the ISO directly ({e.Message}); falling back to Windows ISO mount");
            return image;
        }
    }

    internal static string BuildImageArgs(string scriptPath, string imagePath, string outPath, string passwordFile, string? provisionPath = null, string? provisionName = null, bool deleteExtractedSource = false)
    {
        List<string> args = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath,
            "-Image", Path.GetFullPath(imagePath), "-Out", outPath, "-PasswordFile", passwordFile];
        if (provisionPath is not null)
        {
            args.Add("-Provision");
            args.Add(provisionPath);
            if (!string.IsNullOrWhiteSpace(provisionName))
            {
                args.Add("-ProvisionName");
                args.Add(provisionName);
            }
        }
        if (deleteExtractedSource)
            args.Add("-DeleteExtractedSource");
        return string.Join(" ", args.Select(Quote));
    }

    internal static SetupOptions ParseArgs(string[] a)
    {
        const string usage = "usage: vmlab setup [--image <vhdx|iso> | --eval] [--name <image>] [--provision <file>] [--user DOMAIN\\name] [--standby on|off] [--force]";
        string? image = null, user = null, userSid = null, standbyOpt = null, name = null, provision = null;
        bool force = false, eval = false;
        for (int i = 0; i < a.Length; i++)
        {
            switch (a[i])
            {
                case "--force": force = true; break;
                case "--eval": eval = true; break;
                case "--image":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"--image needs a file path. {usage}");
                    image = a[++i]; break;
                case "--name":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"--name needs an image name. {usage}");
                    name = a[++i]; break;
                case "--provision":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"--provision needs a file path. {usage}");
                    provision = a[++i]; break;
                case "--user":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"--user needs a user name. {usage}");
                    user = a[++i]; break;
                case "--user-sid":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException("--user-sid needs a SID");
                    userSid = a[++i]; break;
                case "--log-pipe":
                case "--log-pid":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"{a[i]} needs a value");
                    i++; break;
                case "--standby":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException("--standby must be 'on' or 'off'");
                    standbyOpt = a[++i]; break;
                default:
                    throw new ArgumentException($"unknown option '{a[i]}'. {usage}");
            }
        }
        bool? standbySetting = standbyOpt?.ToLowerInvariant() switch
        {
            null => null,
            "on" or "true" => true,
            "off" or "false" => false,
            _ => throw new ArgumentException("--standby must be 'on' or 'off'"),
        };
        if (eval && image is not null) throw new ArgumentException("use either --image or --eval, not both");
        var imageName = name ?? Config.DefaultName;
        if (!Config.ValidName(imageName)) throw new ArgumentException("image names are 2-40 letters, digits, '.', '_' or '-'");
        if (name is not null && image is null && !eval) throw new ArgumentException("--name goes with --image <file> or --eval");
        if (provision is not null && image is null && !eval) throw new ArgumentException("--provision goes with --image <file> or --eval");
        return new SetupOptions(image, user, userSid, standbySetting, force, eval, imageName, name is not null, provision);
    }

    public static int Install(string[] a)
    {
        var opts = ParseArgs(a);
        string? image = opts.Image, user = opts.User, userSid = opts.UserSid;
        bool? standbySetting = opts.Standby;
        bool force = opts.Force, eval = opts.Eval;
        var imageName = opts.ImageName;
        if (image is not null && !File.Exists(image)) throw new FileNotFoundException($"not found: {image}");
        ValidatedProvision? provision = opts.Provision is not null ? ValidateProvisionFile(opts.Provision) : null;
        if (eval && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            throw new ArgumentException("Microsoft's evaluation of Windows 11 Enterprise is only for x64 PCs. On an Arm PC, use an Arm64 ISO with --image; see 'Where to get a Windows image' in docs/setup.md.");
        bool rebuild = image is not null || eval;
        if (!IsAdmin()) return Elevate(["setup", .. WithResolvedPaths(a, image, provision?.FullPath), "--user-sid", WindowsIdentity.GetCurrent().User!.Value]);
        using var one = OneAtATime();

        var sid = userSid ?? (user is not null ? new NTAccount(user).Translate(typeof(SecurityIdentifier)).Value : WindowsIdentity.GetCurrent().User!.Value);
        if (!rebuild && Config.Load().Images.Count == 0) throw new ArgumentException("first setup needs a Windows image: vmlab setup --image <windows.vhdx | windows.iso>, or vmlab setup --eval for Microsoft's free 90-day evaluation");
        if (((string?)Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID", null) ?? "").StartsWith("Core", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Windows Home doesn't include Hyper-V. vmlab needs Windows 10 or 11 Pro, Enterprise or Education.");

        if (!ServiceExists("vmms"))
        {
            Say("Hyper-V isn't enabled. Enabling it now...");
            var dismCode = Run("dism.exe", "/online /enable-feature /featurename:Microsoft-Hyper-V-All /all /norestart", check: false);
            if (!IsDismSuccessExitCode(dismCode))
                throw new InvalidOperationException($"dism.exe /online /enable-feature /featurename:Microsoft-Hyper-V-All /all /norestart failed ({dismCode})");
            Say("Restart your PC, then run this setup again.");
            return 0;
        }
        var host = RunOut("powershell.exe", "-NoProfile -Command \"'{0} {1}' -f (Get-CimInstance Win32_ComputerSystem).HypervisorPresent, [bool](Get-VMSwitch -Name 'Default Switch' -ErrorAction SilentlyContinue)\"").Trim();
        if (host.StartsWith("False")) throw new InvalidOperationException("Hyper-V is installed but not running. Restart the PC; if that doesn't help, turn on virtualization in the PC's BIOS/UEFI settings.");
        if (host.EndsWith("False")) throw new InvalidOperationException("Hyper-V's 'Default Switch' is missing. vmlab needs it for the VMs' internet; Windows 10/11 creates it (Windows Server doesn't).");

        // Validate C:\ProgramData\vmlab ownership and absence of links before reading config or replaying reset journals.
        AssertDataDirTrusted();
        // Recover any VM left with hidden standby Notes by an interrupted reset before inspecting VMs.
        RepairInterruptedResets();
        // Rebuilding an image deletes the VMs made from it, which may be someone's running work: only when asked to.
        var oldFile = Config.Load().Images.TryGetValue(imageName, out var existing) ? existing.File : null;
        bool hadImageBeforeBuild = oldFile is not null;
        if (rebuild && oldFile is null)
        {
            var targetPath = Path.Combine(Paths.Images, $"{imageName}.vhdx");
            if (File.Exists(targetPath))
                throw new InvalidOperationException($"unregistered file already exists at {targetPath}. Delete or move it first, then run setup again.");
        }
        var vms = rebuild && oldFile is not null ? VmlabVms(oldFile) : [];
        if (vms.Length > 0 && !force)
            throw new InvalidOperationException($"rebuilding image '{imageName}' deletes the {vms.Length} VMs made from it ({string.Join(", ", vms.Select(v => v.Name))}). Delete them first (vmlab rm), or run setup again with --force.");

        SecureData(sid);
        SweepOrphanSetupTemps(setupMutexName: "");

        // Build the new image first, so a bad image leaves the current install working.
        string? newImage = null, password = null, download = null, work = null, stagedProvision = null;
        string? provisionName = provision is not null ? Path.GetFileName(provision.FullPath) : null;
        try
        {
            // Stage the provision file into admin-only Paths.Data\tmp before Eval.Download starts so the user's file
            // cannot be modified or swapped during a multi-minute ISO download.
            if (provision is not null)
            {
                work = Path.Combine(Paths.Data, "tmp", "setup-" + Guid.NewGuid().ToString("N"));
                stagedProvision = StageProvisionFile(provision.FullPath, work);
            }
            if (eval)
            {
                download = Eval.CacheDir;
                image = Eval.Download(download);
            }
            if (image is not null)
            {
                Say("Building the base image from " + image + (provisionName is not null ? $" (provision: {provisionName})" : ""));
                work ??= Path.Combine(Paths.Data, "tmp", "setup-" + Guid.NewGuid().ToString("N"));
                ExtractScripts(work);
                string buildInput;
                using (var cts = new CancellationTokenSource())
                {
                    ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
                    Console.CancelKeyPress += onCancel;
                    try
                    {
                        buildInput = ResolveBuildImageInput(image, work, Say, cts.Token, reserveFreeBytes: 5L << 30);
                    }
                    catch (OperationCanceledException)
                    {
                        var hint = download is not null ? $" The verified ISO was kept in {download} for the next --eval retry (delete it to free space)." : "";
                        throw new InvalidOperationException($"cancelled while extracting the Windows ISO. Nothing was changed.{hint}");
                    }
                    catch (Exception e) when (e is FileNotFoundException or IOException or InvalidOperationException)
                    {
                        var hint = download is not null ? $" The verified ISO was kept in {download} for the next --eval retry (delete it to free space)." : "";
                        throw new InvalidOperationException($"couldn't extract the Windows install image from {image}: {e.Message} Nothing was changed.{hint}", e);
                    }
                    finally
                    {
                        Console.CancelKeyPress -= onCancel;
                    }
                }
                bool deleteExtractedSource = !string.Equals(buildInput, image, StringComparison.OrdinalIgnoreCase);
                // Leading '.' is disallowed by Config.ValidName, so this staging file can never collide with a registered image.
                newImage = Path.Combine(Paths.Images, $".{imageName}.{Guid.NewGuid():N}.tmp.vhdx");
                password = "Vm!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
                // The password goes in a file only SYSTEM and Administrators can read, not on a command line.
                var pwFile = Path.Combine(work, "password.txt");
                File.WriteAllText(pwFile, password);
                var code = Run("powershell.exe", BuildImageArgs(Path.Combine(work, "build-image.ps1"), buildInput, newImage, pwFile, stagedProvision, provisionName, deleteExtractedSource), check: false, echo: true);
                if (code != 0)
                {
                    TryDelete(newImage);
                    var hint = download is not null ? $" The verified ISO was kept in {download} for the next --eval retry (delete it to free space)." : "";
                    throw new InvalidOperationException($"building the base image failed (see above). Nothing was changed.{hint}");
                }
            }
        }
        finally
        {
            if (work is not null) try { Directory.Delete(work, true); } catch { }
        }
        if (newImage is not null)
        {
            // Re-check config after the build: a concurrent 'vmlab image save' may have created this image name
            // (or someone may have created VMs from it) while the image was being built.
            oldFile = Config.Load().Images.TryGetValue(imageName, out var existingAfterBuild) ? existingAfterBuild.File : null;
            if (!hadImageBeforeBuild && oldFile is not null)
            {
                TryDelete(newImage);
                throw new InvalidOperationException($"image '{imageName}' was created while setup was running. Nothing was changed; run setup again to replace it (with --force if it has VMs).");
            }
            if (!force && oldFile is not null)
            {
                try
                {
                    RepairInterruptedResets();
                    if (VmlabVms(oldFile) is { Length: > 0 } made)
                        throw new InvalidOperationException($"VMs were created while the image was being built ({string.Join(", ", made.Select(v => v.Name))}). Nothing was changed; delete them or use --force.");
                }
                catch { TryDelete(newImage); throw; }
            }
        }

        // The service only stops when its exe or an existing image changes (setup --user / --standby / new named image don't interrupt anyone).
        var self = Environment.ProcessPath!;
        bool newExe = !SameFile(self, Paths.Exe);
        bool serviceWasRunning = ServiceExists("vmlab") && RunOut("sc.exe", "query vmlab").Contains("RUNNING");
        bool stoppedService = false;
        if (ServiceExists("vmlab") && (newExe || (newImage is not null && oldFile is not null)))
        {
            Say("Stopping the vmlab service");
            Run("sc.exe", "stop vmlab", check: false);
            if (!WaitFor("STOPPED"))
            {
                if (newImage is not null) TryDelete(newImage);
                throw new InvalidOperationException("the vmlab service didn't stop, so nothing was changed. Try again in a minute.");
            }
            stoppedService = true;
            serviceWasRunning = false;
        }
        bool newUser = false;
        Config cfg;
        try
        {
            // Stopping the service may have interrupted an active 'vmlab reset' worker; recover inside try/finally
            // so any failure still restarts the service and cleans up newImage.
            if (stoppedService) RepairInterruptedResets();
            Directory.CreateDirectory(Paths.Program);
            if (newExe)
            {
                Say($"Installing to {Paths.Program}");
                // vmlab.exe may still be running (an agent's 'vmlab mcp', for example). A running exe can't be
                // overwritten but can be renamed, so move it aside and clean up old copies when they're free.
                foreach (var old in Directory.GetFiles(Paths.Program, "vmlab.exe.*.old")) TryDelete(old);
                if (File.Exists(Paths.Exe)) File.Move(Paths.Exe, $"{Paths.Exe}.{Guid.NewGuid():N}.old");
                File.Copy(self, Paths.Exe, true);
            }
            ExtractScripts(Paths.Scripts);
            if (newImage is not null)
            {
                SwapImage(imageName, newImage, new ImageInfo { File = $"{imageName}.vhdx", Password = password!, AdminUser = ImageInfo.CurrentAdminUser, EvalExpires = eval ? DateTime.Today.AddDays(Eval.Days).ToString("yyyy-MM-dd") : null, Owner = sid }, force, serviceWasRunning, allowReplace: hadImageBeforeBuild);
                if (download is not null) Eval.ClearCache(download);
            }
            // Reload and merge delta under cross-process config lock so concurrent live-service image changes are never clobbered.
            cfg = Config.Update(c =>
            {
                if (!c.AllowedSids.Contains(sid)) { c.AllowedSids.Add(sid); newUser = true; }
                if (standbySetting.HasValue) c.Standby = standbySetting.Value;
            });
            // Only remove standby VMs directly when the service is stopped/not running; otherwise reconcile via the live service.
            if (!serviceWasRunning && (newExe || newImage is not null || !cfg.EffectiveStandby))
                RemoveStandbyVms();
        }
        catch
        {
            if (newImage is not null) TryDelete(newImage);
            throw;
        }
        finally
        {
            // Whatever happened, leave the service running (the old version, if the update failed).
            if (!ServiceExists("vmlab") && File.Exists(Paths.Exe))
            {
                Run("sc.exe", $"create vmlab binPath= \"\\\"{Paths.Exe}\\\" service\" start= auto DisplayName= \"vmlab\"");
                Run("sc.exe", "description vmlab \"Creates and runs throwaway Windows VMs for allowed users.\"");
                Run("sc.exe", "failure vmlab reset= 86400 actions= restart/5000/restart/5000/restart/30000");
            }
            if (ServiceExists("vmlab") && !RunOut("sc.exe", "query vmlab").Contains("RUNNING")) { Say("Starting the vmlab service"); Run("sc.exe", "start vmlab", check: false); }
        }
        if (!WaitFor("RUNNING")) throw new InvalidOperationException("the vmlab service didn't start. See C:\\ProgramData\\vmlab\\logs\\service.log");
        // The service builds each pipe instance's access list when it creates it; one request makes it create a new one
        // that lets the new user in, without a restart.
        if (newUser) try { Client.Call(new System.Text.Json.Nodes.JsonObject { ["verb"] = "ping" }, 10).Wait(); } catch { }
        if (!stoppedService && serviceWasRunning && (standbySetting.HasValue || !cfg.EffectiveStandby || newImage is not null))
        {
            try { Client.Check(Client.Call(new System.Text.Json.Nodes.JsonObject { ["verb"] = "standby-reconcile" }, 15).GetAwaiter().GetResult()); }
            catch (Exception e) { Say($"Warning: couldn't notify the running service to reconcile standby ({e.Message})"); }
        }
        AddToPath();
        if (standbySetting.HasValue)
            Say($"Standby VM is now {(cfg.EffectiveStandby ? "on" : "off")}.");
        if (newImage is not null) Say($"Image '{imageName}' is ready{(string.Equals(cfg.DefaultImage, imageName, StringComparison.OrdinalIgnoreCase) ? " (the default)" : $". Use it with: vmlab new --image {imageName}")}");
        if (eval)
        {
            Say($"It is Microsoft's Windows 11 Enterprise evaluation, which expires on {cfg.Images[imageName].EvalExpires} ({Eval.Days} days from now).");
            Say($"After that, Windows in its VMs shuts down every hour. To start a new 90 days: vmlab setup --eval{(imageName == Config.DefaultName ? "" : $" --name {imageName}")} --force  (this deletes its VMs)");
        }
        if (standbySetting.HasValue && newImage is null && !newExe && !newUser)
            return 0;
        Say("Done. Open a new terminal and try:  vmlab new");
        return 0;
    }

    // Deletes the VMs made from the image being replaced (and their disks), then puts the new image in place. The old
    // image is kept until the new one and its password are both saved, and put back if anything fails.
    internal static void SwapImage(
        string name,
        string newImage,
        ImageInfo info,
        bool force,
        bool serviceRunning,
        bool allowReplace = true,
        string? imagesDir = null,
        Func<Config>? loadConfig = null,
        Func<Action<Config>, Config>? updateConfig = null,
        Func<string, (Guid Id, string Name)[]>? getVmlabVms = null,
        Func<string, (Guid Id, string Name)[]>? getStandbyVms = null,
        Action<Guid, bool>? removeVm = null)
    {
        loadConfig ??= Config.Load;
        updateConfig ??= Config.Update;
        getVmlabVms ??= VmlabVms;
        getStandbyVms ??= StandbyVms;
        removeVm ??= RemoveVmById;
        string PathOf(ImageInfo i) => imagesDir is not null ? Path.Combine(imagesDir, i.File) : i.Path;
        var target = PathOf(info);

        if (serviceRunning)
        {
            // Service stayed running because this image name did not exist before the swap. Re-check inside Config.Update
            // under the cross-process config lock before moving the file so a concurrent 'vmlab image save' cannot bypass
            // --force or service-stop checks.
            bool moved = false;
            try
            {
                updateConfig(c =>
                {
                    if (c.Images.ContainsKey(name))
                        throw new InvalidOperationException($"image '{name}' was created while setup was running. Nothing was changed; run setup again to replace it (with --force if it has VMs).");
                    if (File.Exists(target))
                        throw new InvalidOperationException($"unregistered file already exists at {target}. Delete or move it first, then run setup again.");
                    File.Move(newImage, target);
                    moved = true;
                    c.Images[name] = info;
                    if (!c.Images.ContainsKey(c.DefaultImage)) c.DefaultImage = name;
                });
            }
            catch
            {
                if (moved) TryDelete(target);
                TryDelete(newImage);
                throw;
            }
            return;
        }

        // Service is stopped (or not installed); re-check config and enforce --force / allowReplace before deleting any VMs.
        loadConfig().Images.TryGetValue(name, out var before);
        if (!allowReplace && before is not null)
        {
            TryDelete(newImage);
            throw new InvalidOperationException($"image '{name}' was created while setup was running. Nothing was changed; run setup again to replace it (with --force if it has VMs).");
        }
        if (!allowReplace && File.Exists(target))
        {
            TryDelete(newImage);
            throw new InvalidOperationException($"unregistered file already exists at {target}. Delete or move it first, then run setup again.");
        }
        if (before is not null)
        {
            var vms = getVmlabVms(before.File);
            if (vms.Length > 0 && !force)
            {
                TryDelete(newImage);
                throw new InvalidOperationException($"rebuilding image '{name}' deletes the {vms.Length} VMs made from it ({string.Join(", ", vms.Select(v => v.Name))}). Delete them first (vmlab rm), or run setup again with --force.");
            }
            foreach (var vm in vms) removeVm(vm.Id, false);
            foreach (var vm in getStandbyVms(before.File)) removeVm(vm.Id, true);
            var left = getVmlabVms(before.File).Concat(getStandbyVms(before.File)).Select(v => v.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (left.Length > 0)
            {
                TryDelete(newImage);
                throw new InvalidOperationException($"couldn't delete {string.Join(", ", left)}; the old image is still in place.");
            }
        }
        var oldPath = before is not null ? PathOf(before) : null;
        var backup = target + ".old";
        TryDelete(backup);
        if (oldPath is not null && File.Exists(oldPath)) { File.SetAttributes(oldPath, FileAttributes.Normal); File.Move(oldPath, backup); }
        string? defaultBefore = null;
        bool movedStopped = false;
        try
        {
            File.Move(newImage, target);
            movedStopped = true;
            updateConfig(c =>
            {
                c.Images.TryGetValue(name, out var nowBefore);
                if (!string.Equals(nowBefore?.File, before?.File, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"image '{name}' changed while setup was running. Nothing was changed; run setup again.");
                defaultBefore = c.DefaultImage;
                c.Images[name] = info;
                // The first image becomes the default.
                if (!c.Images.ContainsKey(c.DefaultImage)) c.DefaultImage = name;
            });
        }
        catch
        {
            if (movedStopped) TryDelete(target);
            if (File.Exists(backup)) File.Move(backup, oldPath!);
            if (defaultBefore is not null)
            {
                updateConfig(c =>
                {
                    if (before is not null) c.Images[name] = before; else c.Images.Remove(name);
                    c.DefaultImage = defaultBefore;
                });
            }
            TryDelete(newImage);
            throw;
        }
        TryDelete(backup);
    }

    public static int Uninstall(string[] a)
    {
        if (!IsAdmin()) return Elevate(["uninstall", .. a]);
        using var one = OneAtATime();
        bool force = a.Contains("--force");
        AssertDataDirTrusted();
        RepairInterruptedResets();
        var vms = VmlabVms();
        if (vms.Length > 0 && !force)
            throw new InvalidOperationException($"uninstalling deletes all {vms.Length} vmlab VMs on this PC ({string.Join(", ", vms.Select(v => v.Name))}). Delete them first (vmlab rm), or run again with --force.");
        bool hadService = ServiceExists("vmlab");
        if (hadService) { Run("sc.exe", "stop vmlab", check: false); WaitFor("STOPPED"); }
        // Stopping the service may have interrupted an active reset worker; recover any journaled Notes and re-check VMs
        // inside try/catch so any failure restarts the service rather than leaving it stopped.
        try
        {
            RepairInterruptedResets();
            vms = VmlabVms();
            if (vms.Length > 0 && !force)
                throw new InvalidOperationException($"uninstalling deletes all {vms.Length} vmlab VMs on this PC ({string.Join(", ", vms.Select(v => v.Name))}). Delete them first (vmlab rm), or run again with --force.");
        }
        catch
        {
            if (hadService) Run("sc.exe", "start vmlab", check: false);
            throw;
        }
        if (hadService) Run("sc.exe", "delete vmlab", check: false);
        foreach (var vm in vms) RemoveVmById(vm.Id, requireStandby: false);
        foreach (var vm in StandbyVms()) RemoveVmById(vm.Id, requireStandby: true);
        RemoveFromPath();
        var clonesDir = Path.Combine(Paths.Data, "clones");
        foreach (var f in Directory.Exists(clonesDir) ? Directory.GetFiles(clonesDir) : []) TryDelete(f);
        SweepOrphanImageTemps(setupMutexName: "");
        SweepOrphanSetupTemps(setupMutexName: "");
        Eval.ClearCache();
        if (a.Contains("--purge") && Directory.Exists(Paths.Data))
        {
            foreach (var f in Directory.GetFiles(Paths.Data, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(Paths.Data, true);
        }
        // The running exe may be the installed one; remove the folder after we exit.
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 >nul & rmdir /s /q \"{Paths.Program}\"") { CreateNoWindow = true, UseShellExecute = false });
        Say(a.Contains("--purge") ? "vmlab removed (including the base image)." : $"vmlab removed. The base image is kept in {Paths.Data} (use --purge to delete it).");
        return 0;
    }

    // Verifies C:\ProgramData\vmlab is owned by SYSTEM/Administrators/TrustedInstaller and contains no junctions/symlinks
    // before elevated setup/uninstall reads or deletes anything inside it.
    internal static void AssertDataDirTrusted(string? dataDir = null)
    {
        var dir = dataDir ?? Paths.Data;
        if (!Directory.Exists(dir)) return;
        var di = new DirectoryInfo(dir);
        if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"{dir} is a link (junction or symlink), which vmlab never makes. Delete it, then run setup again.");
        var owner = di.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))?.Value;
        if (owner is not ("S-1-5-18" or "S-1-5-32-544" or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"))
            throw new InvalidOperationException($"{dir} wasn't created by an administrator (its owner is {owner}), so vmlab can't trust it. Delete it, then run setup again.");
        if (FindLink(dir) is { } link)
            throw new InvalidOperationException($"{link} is a link (junction or symlink), which vmlab never makes. Delete it, then run setup again.");
    }

    // Removes orphaned .*.tmp.vhdx staging files left by a cancelled image-save or aborted setup.
    // Skips cleanly if setupMutexName is currently held by a live setup process.
    internal static void SweepOrphanImageTemps(string? imagesDir = null, string setupMutexName = @"Global\vmlab-setup")
    {
        var dir = imagesDir ?? Paths.Images;
        if (!Directory.Exists(dir)) return;
        Mutex? mtx = null;
        bool locked = false;
        try
        {
            if (setupMutexName.Length > 0)
            {
                mtx = new Mutex(false, setupMutexName);
                try { locked = mtx.WaitOne(0); } catch (AbandonedMutexException) { locked = true; }
                if (!locked) return;
            }
            foreach (var f in Directory.GetFiles(dir, ".*.tmp.vhdx")) TryDelete(f);
        }
        catch { }
        finally
        {
            if (locked && mtx is not null) { try { mtx.ReleaseMutex(); } catch { } }
            mtx?.Dispose();
        }
    }

    [GeneratedRegex(@"^setup-[0-9a-f]{32}$", RegexOptions.IgnoreCase)]
    private static partial Regex SetupTempDirRx();

    // Removes orphaned setup-<guid> temp directories left under Paths.Data\tmp by an interrupted setup
    // (which may hold a 5-6 GB extracted install.wim/esd). Preserves setup-eval-cache, skips reparse points,
    // and skips cleanly if setupMutexName is currently held by a live setup process.
    internal static void SweepOrphanSetupTemps(string? tmpDir = null, string setupMutexName = @"Global\vmlab-setup")
    {
        var dir = tmpDir ?? Path.Combine(Paths.Data, "tmp");
        if (!Directory.Exists(dir)) return;
        try
        {
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return;
        }
        catch { return; }

        Mutex? mtx = null;
        bool locked = false;
        try
        {
            if (setupMutexName.Length > 0)
            {
                mtx = new Mutex(false, setupMutexName);
                try { locked = mtx.WaitOne(0); } catch (AbandonedMutexException) { locked = true; }
                if (!locked) return;
            }
            foreach (var sub in Directory.GetDirectories(dir))
            {
                if (!SetupTempDirRx().IsMatch(Path.GetFileName(sub))) continue;
                try
                {
                    if (File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint)) continue;
                    Directory.Delete(sub, true);
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            if (locked && mtx is not null) { try { mtx.ReleaseMutex(); } catch { } }
            mtx?.Dispose();
        }
    }

    // C:\ProgramData\vmlab holds the config (allowed users, VM password) and the scripts' inputs, so only SYSTEM and
    // Administrators may change it. Any user can create folders in ProgramData, so a folder someone else made first, or
    // one with links in it, is refused rather than adopted.
    static void SecureData(string sid)
    {
        AssertDataDirTrusted();
        Directory.CreateDirectory(Paths.Data);
        // A new access list replaces whatever was there: SYSTEM and Administrators only, inherited by everything inside.
        var acl = new DirectorySecurity();
        acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        acl.SetAccessRuleProtection(true, false);
        foreach (var who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Paths.Data).SetAccessControl(acl);
        foreach (var d in new[] { "tmp", "clones", "images", "logs" }) Directory.CreateDirectory(Path.Combine(Paths.Data, d));
        Run("icacls.exe", $"\"{Path.Combine(Paths.Data, "logs")}\" /grant *{sid}:(OI)(CI)RX");
    }

    static string? FindLink(string dir)
    {
        foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (e.Attributes.HasFlag(FileAttributes.ReparsePoint)) return e.FullName;
            if (e is DirectoryInfo && FindLink(e.FullName) is { } l) return l;
        }
        return null;
    }

    static (Guid Id, string Name)[] ParseVmLines(IEnumerable<string> lines)
    {
        var list = new List<(Guid, string)>();
        foreach (var line in lines)
        {
            int sep = line.IndexOf('|');
            if (sep > 0 && Guid.TryParse(line[..sep], out var id))
                list.Add((id, line[(sep + 1)..]));
        }
        return list.ToArray();
    }

    // Clears inherited PSModulePath when launching PowerShell so powershell.exe does not inherit PowerShell 7's
    // Core-only module directory (or vice versa), letting each PowerShell host build its own clean default path.
    internal static ProcessStartInfo SanitizePowerShellEnv(ProcessStartInfo psi)
    {
        var name = Path.GetFileName(psi.FileName);
        if (name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("powershell", StringComparison.OrdinalIgnoreCase)
            || name.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("pwsh", StringComparison.OrdinalIgnoreCase))
            psi.Environment.Remove("PSModulePath");
        return psi;
    }

    internal static ProcessStartInfo CreateStartInfo(string exe, string args) =>
        SanitizePowerShellEnv(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });

    internal static ProcessStartInfo CreatePsWithEnvStartInfo(string script, Dictionary<string, string> env)
    {
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        return SanitizePowerShellEnv(psi);
    }

    internal static string RunPsWithEnv(string script, Dictionary<string, string> env)
    {
        using var p = Process.Start(CreatePsWithEnvStartInfo(script, env))!;
        var errTask = p.StandardError.ReadToEndAsync();
        var o = p.StandardOutput.ReadToEnd();
        var err = errTask.GetAwaiter().GetResult();
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"PowerShell failed (exit {p.ExitCode}): {(err.Trim() is { Length: > 0 } e ? e : o.Trim())}");
        return o;
    }

    internal const string StrandedClaimPred = "$_.Name -like 'vmlab-standby-*' -and $_.Notes -match '^vmlab(;|$)' -and $_.State -eq 'Saved' -and [bool](Get-VMSnapshot -VM $_ -Name 'vmlab-clean' -EA SilentlyContinue)";
    internal const string UserVmFilter = "$_.Notes -match '^vmlab(;|$)' -and -not (" + StrandedClaimPred + ")";
    internal const string StandbyVmFilter = "$_.Name -like 'vmlab-standby-*' -and ($_.Notes -like 'vmlab-standby*' -or (" + StrandedClaimPred + "))";

    internal const string RepairResetScript =
        "$data=$env:VMLAB_DATA; $mName=$env:VMLAB_MUTEX; $mtx=$null; $locked=$false; " +
        "function Test-Busy($vm) { if (-not $vm) { return $false }; if ($vm.State.ToString() -in 'Stopping','Saving','Pausing','Reset','Starting','Resuming','FastSaving','ForceShutdown','ForceReboot') { return $true }; foreach ($op in @($vm.OperationalStatus | ? { $_ } | % { $_.ToString() })) { if ($op -in 'ApplyingSnapshot','CreatingSnapshot','DeletingSnapshot','MergingDisks') { return $true } }; $false }; " +
        "try { " +
        "if ($mName -like 'Global\\*') { " +
        "$ms=New-Object System.Security.AccessControl.MutexSecurity; " +
        "$ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'),[System.Security.AccessControl.MutexRights]::FullControl,[System.Security.AccessControl.AccessControlType]::Allow))); " +
        "$ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'),[System.Security.AccessControl.MutexRights]::FullControl,[System.Security.AccessControl.AccessControlType]::Allow))); " +
        "$cn=$false; $mtx=New-Object System.Threading.Mutex($false,$mName,[ref]$cn,$ms) " +
        "} else { $mtx=New-Object System.Threading.Mutex($false,$mName) }; " +
        "try { $locked=$mtx.WaitOne(30000) } catch [System.Threading.AbandonedMutexException] { $locked=$true }; " +
        "if (-not $locked) { return }; " +
        "foreach ($f in @([IO.Directory]::GetFiles($data,'reset-*.notes'))) { try { " +
        "if (([IO.File]::GetAttributes($f) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }; " +
        "$leaf=[IO.Path]::GetFileName($f); if ($leaf -notmatch '^reset-([0-9a-fA-F-]{36})\\.notes$') { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue; continue }; " +
        "$id=[guid]$Matches[1]; $raw=Get-Content -LiteralPath $f -Raw -EA Stop; $notes=if($null -ne $raw){$raw.Trim()}else{''}; " +
        "if ($notes -notmatch '^vmlab(;|$)') { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue; continue }; " +
        "$v=$null; $ok=$false; try { $v=Get-VM -Id $id -EA Stop; $ok=$true } catch { if ($_.CategoryInfo.Category -eq 'ObjectNotFound' -or $_.FullyQualifiedErrorId -like 'ObjectNotFound,*' -or $_.Exception.Message -match 'unable to find|cannot find|no .*found|does not exist') { $ok=$true } }; " +
        "if (-not $ok) { continue }; " +
        "if (-not $v -or $v.Name -like 'vmlab-standby-*') { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue; continue }; " +
        "$tw=[Diagnostics.Stopwatch]::StartNew(); while ($tw.Elapsed.TotalSeconds -lt 15 -and $v -and (Test-Busy $v)) { Start-Sleep -Milliseconds 200; $v=Get-VM -Id $id -EA Stop }; " +
        "if (-not $v) { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue; continue }; " +
        "if (Test-Busy $v) { continue }; " +
        "if ($v.Notes -eq $notes) { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue } " +
        "elseif ($v.Notes -like 'vmlab-standby*') { Set-VM -VM $v -Notes $notes -EA Stop; $vn=Get-VM -Id $id -EA Stop; if ($vn -and $vn.Notes -eq $notes) { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue } } " +
        "else { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue } " +
        "} catch { } } " +
        "} finally { if ($locked -and $mtx) { try { $mtx.ReleaseMutex() } catch { } }; if ($mtx) { $mtx.Dispose() } }";

    // Replays any pending C:\ProgramData\vmlab\reset-*.notes journals left by a killed reset worker so VmlabVms sees
    // the VM's restored owner Notes before setup/uninstall enforces --force or deletes disks. Fails closed if any
    // journal remains unresolved so destructive actions never proceed while a VM may still be hidden under standby Notes.
    internal static void RepairInterruptedResets(
        string? dataDir = null,
        Func<string, Dictionary<string, string>, string>? runPs = null,
        string mutexName = @"Global\vmlab-standby-claim",
        bool failIfUnresolved = true)
    {
        var dir = dataDir ?? Paths.Data;
        if (!Directory.Exists(dir) || Directory.GetFiles(dir, "reset-*.notes").Length == 0) return;
        (runPs ?? RunPsWithEnv)(RepairResetScript, new() { ["VMLAB_DATA"] = dir, ["VMLAB_MUTEX"] = mutexName });
        if (failIfUnresolved)
        {
            var remaining = Directory.GetFiles(dir, "reset-*.notes");
            if (remaining.Length > 0)
                throw new InvalidOperationException($"could not finish recovering {remaining.Length} interrupted VM reset(s) ({string.Join(", ", remaining.Select(Path.GetFileName))}); wait a moment and try again.");
        }
    }

    // vmlab VMs (of every user); with imageFile, walks parent VHD/AVHDX chains comparing canonical full paths against
    // images\<imageFile>, failing closed if any VM's disk chain cannot be resolved to a base image.
    static (Guid Id, string Name)[] VmlabVms(string? imageFile = null)
    {
        if (imageFile is null)
            return ParseVmLines(RunPsWithEnv($"Get-VM | ? {{ {UserVmFilter} }} | % {{ \"$($_.Id)|$($_.Name)\" }}", [])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var lines = RunPsWithEnv(
            $"$t=$env:VMLAB_TARGET; $imgDir=$env:VMLAB_IMGDIR; Get-VM | ? {{ {UserVmFilter} }} | % {{ $c=(@(Get-VMHardDiskDrive -VM $_)[0]).Path; $m=$false; $r=$false; for ($i=0; $i -lt 64 -and $c; $i++) {{ $p=(Get-VHD -Path $c -EA SilentlyContinue).ParentPath; if (-not $p) {{ break }}; $pf=[IO.Path]::GetFullPath($p); if ($pf -ieq $t) {{ $m=$true; $r=$true; break }}; if ($pf.StartsWith($imgDir,'OrdinalIgnoreCase')) {{ $r=$true; break }}; $c=$p }}; if ($m) {{ \"M:$($_.Id)|$($_.Name)\" }} elseif (-not $r) {{ \"U:$($_.Name)\" }} }}",
            new() { ["VMLAB_TARGET"] = Path.GetFullPath(Path.Combine(Paths.Images, imageFile)), ["VMLAB_IMGDIR"] = Path.GetFullPath(Paths.Images).TrimEnd('\\') + "\\" })
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var unknown = lines.Where(l => l.StartsWith("U:")).Select(l => l[2..]).ToArray();
        if (unknown.Length > 0)
            throw new InvalidOperationException($"can't tell which image VM(s) use ({string.Join(", ", unknown)}); delete or fix them before replacing '{imageFile}'");
        return ParseVmLines(lines.Where(l => l.StartsWith("M:")).Select(l => l[2..]));
    }

    static (Guid Id, string Name)[] StandbyVms(string? imageFile = null)
    {
        if (imageFile is null)
            return ParseVmLines(RunPsWithEnv($"Get-VM | ? {{ {StandbyVmFilter} }} | % {{ \"$($_.Id)|$($_.Name)\" }}", [])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return ParseVmLines(RunPsWithEnv(
            $"$t=$env:VMLAB_TARGET; Get-VM | ? {{ {StandbyVmFilter} }} | ? {{ $c=(@(Get-VMHardDiskDrive -VM $_)[0]).Path; $ok=$false; for ($i=0; $i -lt 64 -and $c; $i++) {{ $p=(Get-VHD -Path $c -EA SilentlyContinue).ParentPath; if (-not $p) {{ break }}; if ([IO.Path]::GetFullPath($p) -ieq $t) {{ $ok=$true; break }}; $c=$p }}; $ok }} | % {{ \"$($_.Id)|$($_.Name)\" }}",
            new() { ["VMLAB_TARGET"] = Path.GetFullPath(Path.Combine(Paths.Images, imageFile)) })
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    static void RemoveStandbyVms()
    {
        foreach (var vm in StandbyVms()) RemoveVmById(vm.Id, requireStandby: true);
    }

    internal const string RemoveVmByIdScript =
        "$id=[guid]$env:VMLAB_VM_ID; $reqSb=$env:VMLAB_REQ_SB -eq '1'; $cl=[IO.Path]::GetFullPath($env:VMLAB_CLONES).TrimEnd('\\') + '\\'; " +
        "$mName=if($env:VMLAB_MUTEX){$env:VMLAB_MUTEX}else{'Global\\vmlab-standby-claim'}; $mtx=$null; $locked=$false; " +
        "try { " +
        "if ($reqSb) { if ($mName -like 'Global\\*') { $ms=New-Object System.Security.AccessControl.MutexSecurity; $ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'),[System.Security.AccessControl.MutexRights]::FullControl,[System.Security.AccessControl.AccessControlType]::Allow))); $ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'),[System.Security.AccessControl.MutexRights]::FullControl,[System.Security.AccessControl.AccessControlType]::Allow))); $cn=$false; $mtx=New-Object System.Threading.Mutex($false,$mName,[ref]$cn,$ms) } else { $mtx=New-Object System.Threading.Mutex($false,$mName) }; try { $locked=$mtx.WaitOne(30000) } catch [System.Threading.AbandonedMutexException] { $locked=$true }; if (-not $locked) { return } }; " +
        "$v=Get-VM -Id $id -EA SilentlyContinue; if (-not $v) { return }; " +
        "$isSb=$v.Name -like 'vmlab-standby-*' -and ($v.Notes -like 'vmlab-standby*' -or ($v.Notes -match '^vmlab(;|$)' -and $v.State -eq 'Saved' -and [bool](Get-VMSnapshot -VM $v -Name 'vmlab-clean' -EA SilentlyContinue))); " +
        "if ($reqSb -and -not $isSb) { return }; " +
        "$files=@(); $seeds=@(@(Get-VMHardDiskDrive -VM $v -EA SilentlyContinue | % Path) + @(Get-VMSnapshot -VM $v -EA SilentlyContinue | % { Get-VMHardDiskDrive -VMSnapshot $_ -EA SilentlyContinue | % Path })); " +
        "foreach ($c in $seeds) { for ($i=0; $i -lt 64 -and $c; $i++) { $cf=try{[IO.Path]::GetFullPath($c)}catch{$null}; if (-not $cf -or -not $cf.StartsWith($cl,'OrdinalIgnoreCase')) { break }; $files += $cf; $files += [IO.Path]::ChangeExtension($cf,'.mrt'); $files += [IO.Path]::ChangeExtension($cf,'.rct'); $c=(Get-VHD -Path $cf -EA SilentlyContinue).ParentPath } }; " +
        "$t=[Diagnostics.Stopwatch]::StartNew(); while ($t.Elapsed.TotalSeconds -lt 30 -and $v.State.ToString() -in 'Stopping','Saving','Pausing','Reset','Starting','Resuming','FastSaving','ForceShutdown','ForceReboot') { Start-Sleep -Milliseconds 200; $v=Get-VM -Id $id -EA SilentlyContinue; if (-not $v) { break } }; " +
        "if ($v -and $v.State -ne 'Off') { Stop-VM -VM $v -TurnOff -Force -EA Stop }; " +
        "if ($v) { Remove-VM -VM $v -Force -EA Stop }; " +
        "if (-not (Get-VM -Id $id -EA SilentlyContinue)) { foreach ($f in ($files | Select-Object -Unique)) { if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue } } } " +
        "} finally { if ($locked -and $mtx) { try { $mtx.ReleaseMutex() } catch { } }; if ($mtx) { $mtx.Dispose() } }";

    // Removes a VM strictly by Hyper-V VM Id (passed via environment, never interpolated into PowerShell),
    // confirming removal before deleting canonicalized clone disks.
    static void RemoveVmById(Guid vmId, bool requireStandby)
    {
        RunPsWithEnv(RemoveVmByIdScript, new()
        {
            ["VMLAB_VM_ID"] = vmId.ToString("D"),
            ["VMLAB_REQ_SB"] = requireStandby ? "1" : "0",
            ["VMLAB_CLONES"] = Path.Combine(Paths.Data, "clones"),
        });
    }

    static Mutex OneAtATime()
    {
        var m = new Mutex(false, @"Global\vmlab-setup");
        try { if (m.WaitOne(0)) return m; } catch (AbandonedMutexException) { return m; }
        throw new InvalidOperationException("another vmlab setup or uninstall is running");
    }

    static bool SameFile(string a, string b)
    {
        if (!File.Exists(b) || new FileInfo(a).Length != new FileInfo(b).Length) return false;
        using var fa = File.OpenRead(a); using var fb = File.OpenRead(b);
        return SHA256.HashData(fa).AsSpan().SequenceEqual(SHA256.HashData(fb));
    }

    static void ExtractScripts(string dir)
    {
        Directory.CreateDirectory(dir);
        var asm = typeof(Setup).Assembly;
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith("scripts.")))
        {
            using var s = asm.GetManifestResourceStream(res)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var bytes = ms.ToArray();
            var dst = Path.Combine(dir, res["scripts.".Length..]);
            if (File.Exists(dst) && new FileInfo(dst).Length == bytes.Length)
            {
                using var existing = File.OpenRead(dst);
                if (SHA256.HashData(existing).AsSpan().SequenceEqual(SHA256.HashData(bytes))) continue;
            }
            var tmp = $"{dst}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, dst, overwrite: true);
            }
            finally { TryDelete(tmp); }
        }
    }

    static string? Opt(string[] a, string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
    internal static bool IsDismSuccessExitCode(int exitCode) => exitCode is 0 or 3010;
    static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    static void Say(string m) => Console.WriteLine(m);
    static void TryDelete(string f) { try { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); } catch { } }
    static bool ServiceExists(string n) => RunOut("sc.exe", $"query {n}").Contains("SERVICE_NAME", StringComparison.OrdinalIgnoreCase);

    static bool WaitFor(string state)
    {
        for (int i = 0; i < 60; i++) { if (RunOut("sc.exe", "query vmlab").Contains(state)) return true; Thread.Sleep(500); }
        return false;
    }

    // One command-line argument, quoted so Windows programs read it back exactly (a path ending in '\' included).
    internal static string Quote(string s)
    {
        if (s.Length > 0 && s.IndexOfAny([' ', '\t', '"']) < 0) return s;
        var sb = new StringBuilder("\""); int slashes = 0;
        foreach (var ch in s)
        {
            if (ch == '\\') { slashes++; continue; }
            sb.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes).Append(ch); slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }

    // Re-run elevated (one UAC prompt) and show its output here. The output comes back over a pipe this process
    // creates (not a file in the user's TEMP folder, which other programs of this user could swap for a link).
    static int Elevate(string[] args)
    {
        var name = $"vmlab-setup-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
        var argLine = string.Join(" ", args.Select(Quote)) + $" --log-pipe {name} --log-pid {Environment.ProcessId}";
        Console.WriteLine("Asking for administrator permission...");
        Process p;
        try { p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, argLine) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!; }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("administrator permission is needed for setup"); }
        var connected = pipe.WaitForConnectionAsync();
        while (!connected.IsCompleted && !p.WaitForExit(200)) { }
        if (connected.IsCompletedSuccessfully)
        {
            using var r = new StreamReader(pipe, Encoding.UTF8); var buf = new char[4096]; int n;
            while ((n = r.Read(buf)) > 0) Console.Write(buf, 0, n);
        }
        p.WaitForExit();
        return p.ExitCode;
    }

    // In the elevated copy: send all output back to the process that asked for elevation.
    public static void RedirectIfLogging(string[] args)
    {
        string? name = Opt(args, "--log-pipe"), pid = Opt(args, "--log-pid");
        if (name is null || !uint.TryParse(pid, out var parent) || !System.Text.RegularExpressions.Regex.IsMatch(name, "^vmlab-setup-[0-9a-f]{32}$")) return;
        // Identification only: the other end can't act as this administrator.
        var c = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.None, TokenImpersonationLevel.Identification);
        try { c.Connect(5000); } catch { c.Dispose(); return; }
        if (Client.ServerPid(c) != parent) { c.Dispose(); return; }
        var w = new StreamWriter(c, new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(w); Console.SetError(w);
    }

    static int Run(string exe, string args, bool check = true, bool echo = false)
    {
        using var p = Process.Start(CreateStartInfo(exe, args))!;
        p.OutputDataReceived += (_, e) => { if (echo && e.Data is { Length: > 0 }) Console.WriteLine("  " + e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) Console.WriteLine("  " + e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine(); p.WaitForExit();
        if (check && p.ExitCode != 0) throw new InvalidOperationException($"{exe} {args} failed ({p.ExitCode})");
        return p.ExitCode;
    }

    static string RunOut(string exe, string args)
    {
        using var p = Process.Start(CreateStartInfo(exe, args))!;
        var o = p.StandardOutput.ReadToEnd(); p.WaitForExit(); return o;
    }

    // The system PATH is REG_EXPAND_SZ (it contains %SystemRoot% and the like). It's edited as stored, unexpanded, and
    // written back as REG_EXPAND_SZ; vmlab 0.2 and earlier wrote REG_SZ, which this also repairs.
    const string EnvKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
    static void AddToPath() => EditPath(p => WithDir(p, Paths.Program));
    static void RemoveFromPath() => EditPath(p => WithoutDir(p, Paths.Program));

    static void EditPath(Func<string, string> edit)
    {
        using var k = Registry.LocalMachine.OpenSubKey(EnvKey, true)!;
        var path = (string)k.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames)!;
        var updated = edit(path);
        if (updated == path && k.GetValueKind("Path") == RegistryValueKind.ExpandString) return;
        k.SetValue("Path", updated, RegistryValueKind.ExpandString);
        SendMessageTimeoutW(0xFFFF, 0x1A, 0, "Environment", 2, 5000, out _);  // WM_SETTINGCHANGE to all windows
    }

    internal static string WithDir(string path, string dir) =>
        path.Split(';').Any(x => x.TrimEnd('\\').Equals(dir, StringComparison.OrdinalIgnoreCase)) ? path : path.TrimEnd(';') + ";" + dir;

    internal static string WithoutDir(string path, string dir) =>
        string.Join(";", path.Split(';').Where(x => !x.TrimEnd('\\').Equals(dir, StringComparison.OrdinalIgnoreCase)));

    const uint GENERIC_READ = 0x80000000;
    const uint FILE_SHARE_READ = 0x00000001;
    const uint OPEN_EXISTING = 3;
    const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    const uint VOLUME_NAME_DOS = 0x0;

    [StructLayout(LayoutKind.Sequential)]
    struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public ulong CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    static string GetFinalPath(Microsoft.Win32.SafeHandles.SafeFileHandle h)
    {
        var buf = new char[512];
        uint n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, VOLUME_NAME_DOS);
        if (n >= buf.Length)
        {
            buf = new char[n + 1];
            n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, VOLUME_NAME_DOS);
        }
        if (n == 0 || n >= buf.Length)
            throw new IOException($"could not verify provision file path (error {Marshal.GetLastWin32Error()})");
        var s = new string(buf, 0, (int)n);
        return s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s[4..] : s;
    }

    static string GetLongPath(string path)
    {
        var buf = new char[512];
        uint n = GetLongPathNameW(path, buf, (uint)buf.Length);
        if (n >= buf.Length)
        {
            buf = new char[n + 1];
            n = GetLongPathNameW(path, buf, (uint)buf.Length);
        }
        return n > 0 && n < buf.Length ? new string(buf, 0, (int)n) : path;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetLongPathNameW(string lpszShortPath, [Out] char[] lpszLongPath, uint cchBuffer);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeoutW(nint hwnd, uint msg, nint wParam, string lParam, uint flags, uint timeout, out nint result);
}