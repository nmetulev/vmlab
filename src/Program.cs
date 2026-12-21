// vmlab: throwaway Windows VMs from a base image, for agents, reviews and tests.
// One exe: the CLI (new/exec/cp/shot/rm/list), the MCP server (mcp), setup/uninstall, and the Windows service (service).
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Vmlab;

static partial class Program
{
    public const string Version = "0.8.0";

    internal enum InteractiveLaunchAction
    {
        Ready,
        InstallService,
        UpdateService,
        EnableAccess,
        RepairService,
        ServicePending,
        ServiceUnreachable,
        CliOlderThanService,
    }

    internal sealed record InteractiveServiceStatus(
        Client.ServiceState ServiceState,
        Cli.PipeProbeResult Pipe);

    internal sealed record InteractiveShellConfig(
        ProcessStartInfo StartInfo,
        bool ModifiedEnvironment,
        string EffectivePath);

    static async Task<int> Main(string[] args)
    {
        OutputSanitizer.InitConsoleWriters(Console.Out, Console.Error);
        if (ShouldPromptInteractiveInstall(args, Console.IsInputRedirected, Console.IsOutputRedirected, ConsoleProcessCount))
            return await RunInteractiveInstallAsync(Console.In, Console.Out, Console.Error, Setup.Install);

        var cmd = ShouldShowHelp(args) ? "help" : args[0].ToLowerInvariant();
        if (cmd is "setup" or "uninstall") Setup.RedirectIfLogging(args);
        try
        {
            return cmd switch
            {
                "service" => ServiceHost.Run([]),
                "setup" => Setup.Install(args[1..]),
                "uninstall" => Setup.Uninstall(args[1..]),
                "mcp" => await Mcp.Run(args[1..]),
                "help" or "-h" or "--help" or "/?" => Print(Help.ForArgs(args)),
                "--version" or "version" => Print($"vmlab {Version}"),
                _ => await Cli.Run(args),
            };
        }
        catch (Exception e)
        {
            OutputSanitizer.WriteLineSafe(Console.Error, $"vmlab: {e.Message}");
            return 1;
        }
    }

    // True only when launched with no arguments in a brand-new standalone console (for example Start Menu or
    // double-clicked in File Explorer), never when run inside an existing terminal or with redirected stdin/stdout.
    internal static bool ShouldPromptInteractiveInstall(string[] args, bool isInputRedirected, bool isOutputRedirected, Func<uint> getConsoleProcessCount) =>
        args.Length == 0 && !isInputRedirected && !isOutputRedirected && getConsoleProcessCount() == 1;

    internal static string InteractiveInstallPrompt(bool packaged) =>
        packaged
            ? $"Set up the vmlab background service (installs service to {Paths.Program})? [Y/n] "
            : $"Install vmlab to {Paths.Program} and add 'vmlab' to PATH? [Y/n] ";

    internal static InteractiveLaunchAction ClassifyInteractiveLaunch(InteractiveServiceStatus status, string cliVersion)
    {
        if (status.Pipe.Status is Cli.PipeProbeStatus.Ok or Cli.PipeProbeStatus.VersionMismatch)
        {
            var svcVersion = string.IsNullOrWhiteSpace(status.Pipe.ServiceVersion) ? "unknown" : status.Pipe.ServiceVersion;
            if (string.Equals(svcVersion, cliVersion, StringComparison.Ordinal))
                return InteractiveLaunchAction.Ready;

            var cmp = Errors.CompareVersions(cliVersion, svcVersion);
            if (cmp < 0)
                return InteractiveLaunchAction.CliOlderThanService;
            return InteractiveLaunchAction.UpdateService;
        }

        if (status.Pipe.Status == Cli.PipeProbeStatus.AccessDenied)
            return InteractiveLaunchAction.EnableAccess;

        return status.ServiceState switch
        {
            Client.ServiceState.NotInstalled => InteractiveLaunchAction.InstallService,
            Client.ServiceState.StartPending or Client.ServiceState.StopPending => InteractiveLaunchAction.ServicePending,
            Client.ServiceState.Running => InteractiveLaunchAction.ServiceUnreachable,
            _ => InteractiveLaunchAction.RepairService,
        };
    }

    internal static string InteractivePromptForAction(
        InteractiveLaunchAction action,
        bool packaged,
        string? serviceVersion,
        string cliVersion,
        Client.ServiceState serviceState = Client.ServiceState.Stopped) =>
        action switch
        {
            InteractiveLaunchAction.InstallService => InteractiveInstallPrompt(packaged),
            InteractiveLaunchAction.UpdateService =>
                $"Update the vmlab background service ({Errors.FormatVersion(serviceVersion)} to {Errors.FormatVersion(cliVersion)})? [Y/n] ",
            InteractiveLaunchAction.EnableAccess =>
                "Enable non-admin access for your account on the vmlab service? [Y/n] ",
            InteractiveLaunchAction.RepairService when serviceState == Client.ServiceState.Unknown =>
                "Could not check the vmlab service status. Run setup to install or repair it? [Y/n] ",
            _ =>
                "The vmlab service is stopped. Run setup to start or repair it? [Y/n] ",
        };

    internal static string FormatInteractiveServiceIssue(InteractiveServiceStatus status)
    {
        var lines = new List<string>();
        switch (status.ServiceState)
        {
            case Client.ServiceState.StartPending:
                lines.Add("The vmlab service is still starting. Wait a few seconds and run 'vmlab status' or 'vmlab doctor'.");
                break;
            case Client.ServiceState.StopPending:
                lines.Add("The vmlab service is stopping. Wait a few seconds, then start it as administrator ('net start vmlab') or run 'vmlab setup'.");
                break;
            default:
                lines.Add("The vmlab service is running, but did not answer the pipe check.");
                lines.Add("Run 'vmlab doctor' to inspect the service log, or restart it as administrator ('net stop vmlab' then 'net start vmlab').");
                break;
        }
        if (!string.IsNullOrWhiteSpace(status.Pipe.Detail))
            lines.Add($"Details: {OutputSanitizer.SanitizeSingleLine(status.Pipe.Detail)}");
        return string.Join(Environment.NewLine, lines);
    }

    internal static string FormatInteractiveWelcome(string cliVersion, string? serviceVersion, int imageCount, bool isArm64)
    {
        var svcVer = Errors.FormatVersion(string.IsNullOrWhiteSpace(serviceVersion) ? cliVersion : serviceVersion);
        var imagesText = imageCount <= 0
            ? "0 base images (create one first)"
            : imageCount == 1 ? "1 base image" : $"{imageCount} base images";

        return string.Join(Environment.NewLine,
            $"vmlab {cliVersion} - throwaway Windows VMs on Hyper-V",
            $"Service: running ({svcVer}), {imagesText}",
            "",
            FormatInteractiveQuickStart(imageCount, isArm64));
    }

    internal static string FormatInteractiveQuickStart(int imageCount, bool isArm64)
    {
        var lines = new List<string> { "Try these commands:" };
        if (imageCount <= 0)
        {
            if (isArm64)
            {
                lines.Add("  vmlab image add --source <windows-arm64.iso>  Build from an Arm64 ISO or VHDX (Administrator terminal)");
                lines.Add("  vmlab status                                  Show service and image status");
                lines.Add("  vmlab doctor                                  Check setup and access");
                lines.Add("  vmlab --help                                  Show all commands");
            }
            else
            {
                lines.Add("  vmlab image add --eval                  Free 90-day Windows 11 Eval");
                lines.Add("  vmlab image add --source <windows.iso>  Build from a Windows ISO or VHDX (admin)");
                lines.Add("  vmlab status                            Show service and image status");
                lines.Add("  vmlab doctor                            Check setup and access");
                lines.Add("  vmlab --help                            Show all commands");
            }
        }
        else
        {
            lines.Add("  vmlab new                   Create a fresh VM");
            lines.Add("  vmlab list                  List your VMs");
            lines.Add("  vmlab open <vm>             Open a VM window");
            lines.Add("  vmlab exec <vm> -- <cmd>    Run a command in a VM");
            lines.Add("  vmlab status                Show service and image status");
            lines.Add("  vmlab doctor                Check setup and access");
            lines.Add("  vmlab --help                Show all commands");
        }

        lines.Add("");
        lines.Add("Type 'exit' or close this window when done.");
        return string.Join(Environment.NewLine, lines);
    }

    internal static string? InteractivePackagedPathNote(
        bool isPackaged,
        string? childPath,
        Func<string, bool>? fileExists = null)
    {
        if (!isPackaged) return null;
        if (Cli.FindExecutableOnPath(childPath, "vmlab.exe", fileExists) is not null)
            return null;
        return $"Note: 'vmlab' is not on PATH (the WindowsApps execution alias may be disabled or not on User PATH). Re-enable the alias in Windows Settings, add %LOCALAPPDATA%\\Microsoft\\WindowsApps to User PATH, or run {Paths.Exe}.";
    }

    internal static async Task<InteractiveServiceStatus> ProbeInteractiveServiceAsync(string cliVersion)
    {
        var state = Client.ServiceState.Unknown;
        try { state = Client.QueryServiceState("vmlab"); } catch { }
        if (state == Client.ServiceState.NotInstalled)
            return new InteractiveServiceStatus(state, new Cli.PipeProbeResult(Cli.PipeProbeStatus.NotReachable));

        try
        {
            int connectTimeoutMs = state is Client.ServiceState.Running or Client.ServiceState.StartPending ? 1500 : 250;
            var pipe = await Cli.ProbePipeAsync(cliVersion, connectTimeoutMs);
            return new InteractiveServiceStatus(state, pipe);
        }
        catch (Exception e)
        {
            return new InteractiveServiceStatus(state, new Cli.PipeProbeResult(Cli.PipeProbeStatus.Error, Detail: e.Message));
        }
    }

    internal static async Task<int> RunInteractiveInstallAsync(
        TextReader input,
        TextWriter output,
        TextWriter error,
        Func<string[], int> runSetup,
        bool? packaged = null,
        Func<string, Task<InteractiveServiceStatus>>? probe = null,
        Action<bool>? runShell = null,
        bool? isArm64 = null,
        string? cliVersion = null,
        string? processPath = null,
        Func<bool, string?>? getPackagedPathNote = null)
    {
        var version = cliVersion ?? Version;
        bool isPackaged = packaged ?? Setup.IsPackaged();
        bool arm64 = isArm64 ?? Help.IsArm64(processPath);
        var probeService = probe ?? ProbeInteractiveServiceAsync;
        var launchShell = runShell ?? RunInteractiveShell;
        var pathNoteCheck = getPackagedPathNote ?? (pkg => InteractivePackagedPathNote(pkg, BuildInteractiveShellConfig(pkg, processPath: processPath).EffectivePath));

        InteractiveServiceStatus status;
        try
        {
            status = await probeService(version);
        }
        catch (Exception e)
        {
            status = new InteractiveServiceStatus(
                Client.ServiceState.Unknown,
                new Cli.PipeProbeResult(Cli.PipeProbeStatus.Error, Detail: e.Message));
        }

        var action = ClassifyInteractiveLaunch(status, version);
        if (action == InteractiveLaunchAction.Ready)
        {
            OutputSanitizer.WriteLineSafe(output, FormatInteractiveWelcome(version, status.Pipe.ServiceVersion, status.Pipe.ImageCount, arm64));
            if (pathNoteCheck(isPackaged) is { } readyPathNote)
            {
                output.WriteLine();
                OutputSanitizer.WriteLineSafe(output, readyPathNote);
            }
            output.WriteLine();
            output.Flush();
            return TryLaunchShellOrWait(input, output, error, launchShell, isPackaged, fallbackExitCode: 1);
        }

        OutputSanitizer.WriteLineSafe(output, $"vmlab {version} - throwaway Windows VMs on Hyper-V");
        output.WriteLine();

        if (action == InteractiveLaunchAction.CliOlderThanService)
        {
            var svcVersion = string.IsNullOrWhiteSpace(status.Pipe.ServiceVersion) ? "unknown" : status.Pipe.ServiceVersion;
            OutputSanitizer.WriteLineSafe(error, $"vmlab: {Errors.ServiceVersionMismatch(svcVersion, version, processPath)}");
            WaitForClose(input, output);
            return 1;
        }

        if (action is InteractiveLaunchAction.ServicePending or InteractiveLaunchAction.ServiceUnreachable)
        {
            OutputSanitizer.WriteLineSafe(output, FormatInteractiveServiceIssue(status));
            WaitForClose(input, output);
            return 1;
        }

        if (action == InteractiveLaunchAction.RepairService && !string.IsNullOrWhiteSpace(status.Pipe.Detail))
            OutputSanitizer.WriteLineSafe(output, $"Details: {OutputSanitizer.SanitizeSingleLine(status.Pipe.Detail)}");

        OutputSanitizer.WriteSafe(output, InteractivePromptForAction(action, isPackaged, status.Pipe.ServiceVersion, version, status.ServiceState));
        output.Flush();
        var reply = input.ReadLine();
        int exitCode = 0;
        if (IsAffirmativeReply(reply))
        {
            output.WriteLine();
            try
            {
                exitCode = runSetup(["--no-next-step"]);
            }
            catch (Exception e)
            {
                OutputSanitizer.WriteLineSafe(error, $"vmlab: {e.Message}");
                exitCode = 1;
            }

            if (exitCode == 0)
            {
                int imageCount = status.Pipe.Status == Cli.PipeProbeStatus.VersionMismatch ? status.Pipe.ImageCount : 0;
                string? reprobeNote = null;
                try
                {
                    var after = await probeService(version);
                    if (after.Pipe.Status == Cli.PipeProbeStatus.Ok)
                        imageCount = after.Pipe.ImageCount;
                    else
                        reprobeNote = $"Note: could not verify the vmlab service after setup ({after.Pipe.Status}). Run 'vmlab doctor' to check setup and access.";
                }
                catch (Exception e)
                {
                    reprobeNote = $"Note: could not verify the vmlab service after setup ({OutputSanitizer.SanitizeSingleLine(e.Message)}). Run 'vmlab doctor' to check setup and access.";
                }

                output.WriteLine();
                if (reprobeNote is not null)
                {
                    OutputSanitizer.WriteLineSafe(output, reprobeNote);
                    output.WriteLine();
                }
                OutputSanitizer.WriteLineSafe(output, FormatInteractiveQuickStart(imageCount, arm64));
                if (pathNoteCheck(isPackaged) is { } postSetupPathNote)
                {
                    output.WriteLine();
                    OutputSanitizer.WriteLineSafe(output, postSetupPathNote);
                }
                output.WriteLine();
                output.Flush();
                return TryLaunchShellOrWait(input, output, error, launchShell, isPackaged, fallbackExitCode: 0);
            }
        }
        else
        {
            output.WriteLine("Canceled. Nothing was changed.");
        }

        WaitForClose(input, output);
        return exitCode;
    }

    // Execution-safe PATH splitting: respects outer quotes, rejects entries containing ';' inside quotes or unbalanced
    // quotes so quoted fragments cannot degrade into relative directories such as '.'.
    internal static IEnumerable<string> SplitSafePathEntries(string? pathEnv)
    {
        if (string.IsNullOrEmpty(pathEnv)) yield break;
        var sb = new StringBuilder();
        bool inQuotes = false;
        bool invalid = false;
        bool sawQuote = false;
        bool quoteClosed = false;

        for (int i = 0; i <= pathEnv.Length; i++)
        {
            bool atEnd = i == pathEnv.Length;
            char c = atEnd ? ';' : pathEnv[i];

            if (!atEnd && c == '"')
            {
                if (!inQuotes)
                {
                    if (sawQuote || sb.ToString().Trim().Length > 0)
                        invalid = true;
                    inQuotes = true;
                    sawQuote = true;
                }
                else
                {
                    inQuotes = false;
                    quoteClosed = true;
                }
                continue;
            }

            if (c == ';')
            {
                if (!atEnd && inQuotes)
                {
                    invalid = true;
                    continue;
                }

                if (!invalid && !inQuotes)
                {
                    var entry = sb.ToString().Trim();
                    if (entry.Length > 0)
                        yield return entry;
                }
                sb.Clear();
                invalid = false;
                sawQuote = false;
                quoteClosed = false;
                continue;
            }

            if (quoteClosed && !char.IsWhiteSpace(c))
                invalid = true;
            sb.Append(c);
        }
    }

    // Execution-safe shell lookup: prefer standard PowerShell 7 in ProgramFiles, then scan PATH strictly (no relative,
    // UNC/device, or malformed quoted entries; admin-protected roots only when elevated), falling back to Windows PowerShell.
    internal static string ResolveInteractiveShell(
        string? pathEnv = null,
        Func<string, bool>? fileExists = null,
        bool? isElevated = null,
        string? programFilesDir = null,
        string? programFilesX86Dir = null,
        string? systemRootDir = null)
    {
        var exists = fileExists ?? File.Exists;
        var elevated = isElevated ?? IsCurrentProcessElevated();
        var pf = programFilesDir ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = programFilesX86Dir ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var sysRoot = systemRootDir ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        if (!string.IsNullOrWhiteSpace(pf))
        {
            try
            {
                var standardPwsh = Path.Combine(pf, "PowerShell", "7", "pwsh.exe");
                if (exists(standardPwsh))
                    return Path.GetFullPath(standardPwsh);
            }
            catch { }
        }

        var effectivePath = pathEnv ?? Environment.GetEnvironmentVariable("PATH");
        foreach (var raw in SplitSafePathEntries(effectivePath))
        {
            try
            {
                var expanded = Environment.ExpandEnvironmentVariables(raw).Trim();
                if (string.IsNullOrWhiteSpace(expanded)) continue;
                if (expanded.StartsWith(@"\\", StringComparison.Ordinal) || expanded.StartsWith("//", StringComparison.Ordinal))
                    continue;
                if (!Path.IsPathFullyQualified(expanded))
                    continue;
                if (elevated &&
                    !IsPathUnder(expanded, pf) &&
                    !IsPathUnder(expanded, pf86) &&
                    !IsPathUnder(expanded, sysRoot))
                    continue;

                var candidate = Path.Combine(expanded, "pwsh.exe");
                if (exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch { }
        }

        return Setup.PowerShellExe;
    }

    internal static string ResolveInteractiveWorkingDirectory(
        string? currentDir,
        string? userProfile = null,
        string? systemDir = null,
        string? windowsDir = null,
        string? programFilesDir = null,
        string? localAppDataDir = null,
        string? programDir = null,
        Func<string, bool>? dirExists = null,
        bool isPackaged = false,
        string? processPath = null)
    {
        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var sys = systemDir ?? Environment.SystemDirectory;
        var win = windowsDir ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var pf = programFilesDir ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var localApp = localAppDataDir ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var prog = programDir ?? Paths.Program;
        var exists = dirExists ?? Directory.Exists;

        var windowsAppsProgramFiles = string.IsNullOrWhiteSpace(pf) ? null : Path.Combine(pf, "WindowsApps");
        var windowsAppsLocal = string.IsNullOrWhiteSpace(localApp) ? null : Path.Combine(localApp, "Microsoft", "WindowsApps");
        var effectiveProcessPath = isPackaged ? (processPath ?? Environment.ProcessPath) : null;
        string? packageDir = null;
        if (!string.IsNullOrWhiteSpace(effectiveProcessPath))
        {
            try { packageDir = Path.GetDirectoryName(effectiveProcessPath); } catch { }
        }

        bool needsProfileFallback =
            string.IsNullOrWhiteSpace(currentDir) ||
            IsPathUnder(currentDir, sys) ||
            IsPathUnder(currentDir, win) ||
            IsPathUnder(currentDir, windowsAppsProgramFiles) ||
            IsPathUnder(currentDir, windowsAppsLocal) ||
            IsPathUnder(currentDir, packageDir) ||
            IsPathUnder(currentDir, prog);

        if (needsProfileFallback)
        {
            if (!string.IsNullOrWhiteSpace(profile) && exists(profile))
                return profile;
            return currentDir ?? "";
        }

        return currentDir!;
    }

    internal static string EnsureProgramDirOnPath(string? pathEnv, string programDir)
    {
        if (string.IsNullOrWhiteSpace(programDir))
            return pathEnv ?? "";
        if (string.IsNullOrWhiteSpace(pathEnv))
            return programDir;
        if (Setup.PathContainsDir(pathEnv, programDir, expandEnv: true, requireFullyQualified: true))
            return pathEnv;
        return $"{programDir};{pathEnv}";
    }

    internal static string RemoveProgramDirFromPath(string? pathEnv, string programDir)
    {
        if (string.IsNullOrWhiteSpace(pathEnv) || string.IsNullOrWhiteSpace(programDir))
            return pathEnv ?? "";
        var expected = Setup.NormalizePathDir(programDir);
        var kept = new List<string>();
        foreach (var raw in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = raw.Trim().Trim('"').Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            bool match = false;
            try
            {
                var expanded = Environment.ExpandEnvironmentVariables(trimmed).Trim();
                if (Path.IsPathFullyQualified(expanded) &&
                    Setup.NormalizePathDir(expanded).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    match = true;
            }
            catch { }
            if (!match)
                kept.Add(raw);
        }
        return string.Join(";", kept);
    }

    internal static InteractiveShellConfig BuildInteractiveShellConfig(
        bool isPackaged,
        string? pathEnv = null,
        string? currentDir = null,
        string? userProfile = null,
        string? programDir = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? dirExists = null,
        bool? isElevated = null,
        bool? userAliasReady = null,
        bool? machinePathHasProgramDir = null,
        string? processPath = null)
    {
        var effectivePath = pathEnv ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        var effectiveProgramDir = programDir ?? Paths.Program;
        var shell = ResolveInteractiveShell(effectivePath, fileExists, isElevated: isElevated);
        var psi = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        psi.ArgumentList.Add("-NoLogo");

        var workDir = ResolveInteractiveWorkingDirectory(
            currentDir ?? Environment.CurrentDirectory,
            userProfile: userProfile,
            programDir: effectiveProgramDir,
            dirExists: dirExists,
            isPackaged: isPackaged,
            processPath: processPath);
        if (!string.IsNullOrWhiteSpace(workDir))
            psi.WorkingDirectory = workDir;

        bool modifiedEnv = false;
        var childPath = effectivePath;
        if (!isPackaged)
        {
            var updatedPath = EnsureProgramDirOnPath(effectivePath, effectiveProgramDir);
            if (!string.Equals(updatedPath, effectivePath, StringComparison.Ordinal))
            {
                psi.Environment["PATH"] = updatedPath;
                childPath = updatedPath;
                modifiedEnv = true;
            }
        }
        else
        {
            bool aliasReady = userAliasReady ?? TryCheckUserAliasReady(processPath);
            bool machineHasProg = machinePathHasProgramDir ?? TryCheckMachinePathContains(effectiveProgramDir);
            if (aliasReady && !machineHasProg)
            {
                var cleanedPath = RemoveProgramDirFromPath(effectivePath, effectiveProgramDir);
                if (!string.Equals(cleanedPath, effectivePath, StringComparison.Ordinal))
                {
                    psi.Environment["PATH"] = cleanedPath;
                    childPath = cleanedPath;
                    modifiedEnv = true;
                }
            }
        }

        return new InteractiveShellConfig(psi, modifiedEnv, childPath);
    }

    internal static ProcessStartInfo BuildInteractiveShellStartInfo(
        bool isPackaged,
        string? pathEnv = null,
        string? currentDir = null,
        string? userProfile = null,
        string? programDir = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? dirExists = null,
        bool? isElevated = null,
        bool? userAliasReady = null,
        bool? machinePathHasProgramDir = null,
        string? processPath = null) =>
        BuildInteractiveShellConfig(
            isPackaged,
            pathEnv,
            currentDir,
            userProfile,
            programDir,
            fileExists,
            dirExists,
            isElevated,
            userAliasReady,
            machinePathHasProgramDir,
            processPath).StartInfo;

    internal static void LaunchShellWithFallback(ProcessStartInfo psi, Action<ProcessStartInfo> startAndWait)
    {
        try
        {
            startAndWait(psi);
        }
        catch (Exception e) when (
            (e is Win32Exception or IOException) &&
            !string.Equals(psi.FileName, Setup.PowerShellExe, StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = Setup.PowerShellExe;
            startAndWait(psi);
        }
    }

    static void RunInteractiveShell(bool isPackaged)
    {
        var cfg = BuildInteractiveShellConfig(isPackaged);
        // Let Ctrl+C interrupt commands inside the child PowerShell instead of terminating vmlab.exe.
        ConsoleCancelEventHandler ignoreCancel = (_, e) => e.Cancel = true;
        Console.CancelKeyPress += ignoreCancel;
        try
        {
            LaunchShellWithFallback(cfg.StartInfo, psi =>
            {
                using var p = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start {psi.FileName}");
                p.WaitForExit();
            });
        }
        finally
        {
            Console.CancelKeyPress -= ignoreCancel;
        }
    }

    static bool IsCurrentProcessElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    static bool TryCheckUserAliasReady(string? processPath)
    {
        try
        {
            var path = processPath ?? Environment.ProcessPath;
            return !string.IsNullOrWhiteSpace(path) && Setup.IsUserAliasReady(path);
        }
        catch
        {
            return false;
        }
    }

    static bool TryCheckMachinePathContains(string programDir)
    {
        try { return Setup.MachinePathContains(programDir); }
        catch { return false; }
    }

    static int TryLaunchShellOrWait(
        TextReader input,
        TextWriter output,
        TextWriter error,
        Action<bool> launchShell,
        bool isPackaged,
        int fallbackExitCode)
    {
        try
        {
            launchShell(isPackaged);
            return 0;
        }
        catch (Exception e)
        {
            OutputSanitizer.WriteLineSafe(error, $"vmlab: could not start PowerShell: {e.Message}");
            WaitForClose(input, output);
            return fallbackExitCode;
        }
    }

    static void WaitForClose(TextReader input, TextWriter output)
    {
        output.WriteLine();
        output.Write("Press Enter to close...");
        output.Flush();
        input.ReadLine();
    }

    static bool IsAffirmativeReply(string? reply) =>
        reply is not null &&
        (reply.Trim().Length == 0 ||
         reply.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ||
         reply.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase));

    static bool IsPathUnder(string candidate, string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            var fullCandidate = Setup.NormalizePathDir(candidate);
            var fullRoot = Setup.NormalizePathDir(root);
            if (string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase))
                return true;
            var prefix = fullRoot.EndsWith('\\') ? fullRoot : fullRoot + '\\';
            return fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    static unsafe uint ConsoleProcessCount()
    {
        uint* list = stackalloc uint[2];
        return GetConsoleProcessList(list, 2);
    }

    [LibraryImport("kernel32.dll")]
    private static unsafe partial uint GetConsoleProcessList(uint* lpdwProcessList, uint dwProcessCount);

    // '--help' anywhere before '--' shows help and runs nothing (after '--' it belongs to the command run in the VM).
    // exec and ui check for help inside their own parsers so help flags after <vm> or '--' still pass through.
    internal static bool ShouldShowHelp(string[] args)
    {
        if (args.Length == 0) return true;
        var cmd = args[0].ToLowerInvariant();
        if (cmd == "help" || IsHelpFlag(cmd)) return true;
        return cmd is not ("exec" or "ui") && args.TakeWhile(x => x != "--").Any(IsHelpFlag);
    }

    internal static bool IsHelpFlag(string s) => s is "-h" or "--help" or "/?";

    internal static int Print(string s) { Console.WriteLine(s); return 0; }
}
