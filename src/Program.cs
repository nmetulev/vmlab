// vmlab: throwaway Windows VMs from a base image, for agents, reviews and tests.
// One exe: the CLI (new/exec/cp/shot/rm/list), the MCP server (mcp), setup/uninstall, and the Windows service (service).
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Vmlab;

static partial class Program
{
    public const string Version = "0.9.0-rc1";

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
            return await RunInteractiveInstallAsync(Console.In, Console.Out, Console.Error);

        return await DispatchArgsAsync(args, Console.Out, Console.Error);
    }

    internal static async Task<int> DispatchArgsAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        Func<string[], int>? runMsiAction = null,
        Func<string[], Task<int>>? runCli = null,
        Func<string[], int>? runService = null,
        Func<string[], Task<int>>? runMcp = null)
    {
        if (IsMsiSetupAction(args))
        {
            try { return (runMsiAction ?? Setup.RunMsiAction)(args[1..]); }
            catch (Exception e)
            {
                OutputSanitizer.WriteLineSafe(stderr, $"vmlab: {e.Message}");
                return 1;
            }
        }

        if (args.Length > 0 && args[0].Equals("setup", StringComparison.OrdinalIgnoreCase))
            return WriteRemovedCommandHint(stderr, RemovedSetupHint);
        if (args.Length > 0 && args[0].Equals("uninstall", StringComparison.OrdinalIgnoreCase))
            return WriteRemovedCommandHint(stderr, RemovedUninstallHint);

        var cmd = ShouldShowHelp(args) ? "help" : args[0].ToLowerInvariant();
        try
        {
            return cmd switch
            {
                "service" => (runService ?? ServiceHost.Run)([]),
                "mcp" => await (runMcp ?? Mcp.Run)(args[1..]),
                "help" or "-h" or "--help" or "/?" => PrintTo(stdout, Help.ForArgs(args)),
                "--version" or "version" => PrintTo(stdout, $"vmlab {Version}"),
                _ => await (runCli ?? Cli.Run)(args),
            };
        }
        catch (Exception e)
        {
            OutputSanitizer.WriteLineSafe(stderr, $"vmlab: {e.Message}");
            return 1;
        }
    }

    static int PrintTo(TextWriter stdout, string s) { stdout.WriteLine(s); return 0; }

    internal const string RemovedSetupHint =
        "'vmlab setup' was removed. Install or configure vmlab with the MSI installer (vmlab-<arch>.msi or install.ps1), or toggle standby with 'vmlab standby on|off'.";

    internal const string RemovedUninstallHint =
        "'vmlab uninstall' was removed. Uninstall vmlab from Windows Settings > Installed apps, or run: winget uninstall nmetulev.vmlab";

    internal static int WriteRemovedCommandHint(TextWriter error, string hint)
    {
        OutputSanitizer.WriteLineSafe(error, $"vmlab: {hint}");
        return 1;
    }

    // True only when launched with no arguments in a brand-new standalone console (for example Start Menu or
    // double-clicked in File Explorer), never when run inside an existing terminal or with redirected stdin/stdout.
    internal static bool ShouldPromptInteractiveInstall(string[] args, bool isInputRedirected, bool isOutputRedirected, Func<uint> getConsoleProcessCount) =>
        args.Length == 0 && !isInputRedirected && !isOutputRedirected && getConsoleProcessCount() == 1;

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

    internal static string FormatInteractiveRemediation(
        InteractiveLaunchAction action,
        InteractiveServiceStatus status,
        string cliVersion,
        bool isArm64,
        string? processPath = null)
    {
        var msi = isArm64 ? "vmlab-arm64.msi" : "vmlab-x64.msi";
        var lines = new List<string>();
        switch (action)
        {
            case InteractiveLaunchAction.InstallService:
                lines.Add($"The vmlab service is not installed. Run {msi} or install.ps1 to install vmlab.");
                break;
            case InteractiveLaunchAction.UpdateService:
                lines.Add($"The vmlab service ({Errors.FormatVersion(status.Pipe.ServiceVersion)}) does not match this CLI ({Errors.FormatVersion(cliVersion)}).");
                lines.Add($"Upgrade vmlab using {msi} or install.ps1.");
                break;
            case InteractiveLaunchAction.EnableAccess:
                lines.Add("Your account does not have non-admin access to the vmlab service yet.");
                lines.Add($"Run {msi} (or: msiexec /i {msi} VMLAB_USER=<DOMAIN\\name>) as administrator.");
                break;
            case InteractiveLaunchAction.RepairService when status.ServiceState == Client.ServiceState.Unknown:
                lines.Add("Could not check the vmlab service status. Run 'vmlab doctor' or reinstall with " + msi + ".");
                break;
            case InteractiveLaunchAction.RepairService:
                lines.Add("The vmlab service is stopped. Start it as administrator ('net start vmlab') or reinstall with " + msi + ".");
                break;
            case InteractiveLaunchAction.CliOlderThanService:
                var svcVersion = string.IsNullOrWhiteSpace(status.Pipe.ServiceVersion) ? "unknown" : status.Pipe.ServiceVersion;
                lines.Add(Errors.ServiceVersionMismatch(svcVersion, cliVersion, processPath));
                break;
            default:
                return FormatInteractiveServiceIssue(status);
        }
        if (action == InteractiveLaunchAction.RepairService && !string.IsNullOrWhiteSpace(status.Pipe.Detail))
            lines.Add($"Details: {OutputSanitizer.SanitizeSingleLine(status.Pipe.Detail)}");
        return string.Join(Environment.NewLine, lines);
    }

    internal static string FormatInteractiveServiceIssue(InteractiveServiceStatus status)
    {
        var lines = new List<string>();
        switch (status.ServiceState)
        {
            case Client.ServiceState.StartPending:
                lines.Add("The vmlab service is still starting. Wait a few seconds and run 'vmlab status' or 'vmlab doctor'.");
                break;
            case Client.ServiceState.StopPending:
                lines.Add("The vmlab service is stopping. Wait a few seconds, then start it as administrator ('net start vmlab').");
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
        Func<string, Task<InteractiveServiceStatus>>? probe = null,
        Action? runShell = null,
        bool? isArm64 = null,
        string? cliVersion = null,
        string? processPath = null)
    {
        var version = cliVersion ?? Version;
        bool arm64 = isArm64 ?? Help.IsArm64(processPath);
        var probeService = probe ?? ProbeInteractiveServiceAsync;
        var launchShell = runShell ?? RunInteractiveShell;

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
            output.WriteLine();
            output.Flush();
            return TryLaunchShellOrWait(input, output, error, launchShell, fallbackExitCode: 1);
        }

        OutputSanitizer.WriteLineSafe(output, $"vmlab {version} - throwaway Windows VMs on Hyper-V");
        output.WriteLine();

        var remediation = FormatInteractiveRemediation(action, status, version, arm64, processPath);
        if (action == InteractiveLaunchAction.CliOlderThanService)
            OutputSanitizer.WriteLineSafe(error, $"vmlab: {remediation}");
        else
            OutputSanitizer.WriteLineSafe(output, remediation);

        WaitForClose(input, output);
        return 1;
    }

    // Prefer standard PowerShell 7 in ProgramFiles, falling back to Windows PowerShell (avoids arbitrary PATH lookup).
    internal static string ResolveInteractiveShell(
        Func<string, bool>? fileExists = null,
        string? programFilesDir = null)
    {
        var exists = fileExists ?? File.Exists;
        var pf = programFilesDir ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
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
        return Setup.PowerShellExe;
    }

    internal static string ResolveInteractiveWorkingDirectory(
        string? currentDir,
        string? userProfile = null,
        string? systemDir = null,
        string? windowsDir = null,
        string? programDir = null,
        Func<string, bool>? dirExists = null)
    {
        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var sys = systemDir ?? Environment.SystemDirectory;
        var win = windowsDir ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var prog = programDir ?? Paths.Program;
        var exists = dirExists ?? Directory.Exists;

        bool needsProfileFallback =
            string.IsNullOrWhiteSpace(currentDir) ||
            IsPathUnder(currentDir, sys) ||
            IsPathUnder(currentDir, win) ||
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

    internal static InteractiveShellConfig BuildInteractiveShellConfig(
        string? pathEnv = null,
        string? currentDir = null,
        string? userProfile = null,
        string? programDir = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? dirExists = null)
    {
        var effectivePath = pathEnv ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        var effectiveProgramDir = programDir ?? Paths.Program;
        var shell = ResolveInteractiveShell(fileExists);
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
            dirExists: dirExists);
        if (!string.IsNullOrWhiteSpace(workDir))
            psi.WorkingDirectory = workDir;

        bool modifiedEnv = false;
        var childPath = effectivePath;
        var updatedPath = EnsureProgramDirOnPath(effectivePath, effectiveProgramDir);
        if (!string.Equals(updatedPath, effectivePath, StringComparison.Ordinal))
        {
            psi.Environment["PATH"] = updatedPath;
            childPath = updatedPath;
            modifiedEnv = true;
        }

        return new InteractiveShellConfig(psi, modifiedEnv, childPath);
    }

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

    static void RunInteractiveShell()
    {
        var cfg = BuildInteractiveShellConfig();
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

    static int TryLaunchShellOrWait(
        TextReader input,
        TextWriter output,
        TextWriter error,
        Action launchShell,
        int fallbackExitCode)
    {
        try
        {
            launchShell();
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

    internal static bool IsMsiSetupAction(string[] args) =>
        args.Length >= 2 &&
        args[0].Equals("setup", StringComparison.OrdinalIgnoreCase) &&
        (args[1].Equals("--msi-postinstall", StringComparison.Ordinal) ||
         args[1].Equals("--msi-uninstall", StringComparison.Ordinal));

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
