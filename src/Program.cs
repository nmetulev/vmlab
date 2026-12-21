// vmlab: throwaway Windows VMs from a base image, for agents, reviews and tests.
// One exe: the CLI (new/exec/cp/shot/rm/list), the MCP server (mcp), setup/uninstall, and the Windows service (service).
using System.Diagnostics;
using System.Runtime.InteropServices;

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
        CliOlderThanService,
    }

    internal sealed record InteractiveServiceStatus(
        Client.ServiceState ServiceState,
        Cli.PipeProbeResult Pipe);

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

        return status.ServiceState == Client.ServiceState.NotInstalled
            ? InteractiveLaunchAction.InstallService
            : InteractiveLaunchAction.RepairService;
    }

    internal static string InteractivePromptForAction(InteractiveLaunchAction action, bool packaged, string? serviceVersion, string cliVersion) =>
        action switch
        {
            InteractiveLaunchAction.InstallService => InteractiveInstallPrompt(packaged),
            InteractiveLaunchAction.UpdateService =>
                $"Update the vmlab background service ({FormatVersion(serviceVersion)} to {FormatVersion(cliVersion)})? [Y/n] ",
            InteractiveLaunchAction.EnableAccess =>
                "Enable non-admin access for your account on the vmlab service? [Y/n] ",
            _ =>
                "The vmlab service is not running. Run setup to start or repair it? [Y/n] ",
        };

    internal static string FormatInteractiveWelcome(string cliVersion, string? serviceVersion, int imageCount, bool isArm64)
    {
        var svcVer = FormatVersion(string.IsNullOrWhiteSpace(serviceVersion) ? cliVersion : serviceVersion);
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
            int connectTimeoutMs = state == Client.ServiceState.Running ? 1500 : 250;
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
        string? processPath = null)
    {
        var version = cliVersion ?? Version;
        bool isPackaged = packaged ?? Setup.IsPackaged();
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
            output.WriteLine(FormatInteractiveWelcome(version, status.Pipe.ServiceVersion, status.Pipe.ImageCount, arm64));
            output.WriteLine();
            output.Flush();
            return TryLaunchShellOrWait(input, output, error, launchShell, isPackaged, fallbackExitCode: 1);
        }

        output.WriteLine($"vmlab {version} - throwaway Windows VMs on Hyper-V");
        output.WriteLine();

        if (action == InteractiveLaunchAction.CliOlderThanService)
        {
            var svcVersion = string.IsNullOrWhiteSpace(status.Pipe.ServiceVersion) ? "unknown" : status.Pipe.ServiceVersion;
            OutputSanitizer.WriteLineSafe(error, $"vmlab: {Errors.ServiceVersionMismatch(svcVersion, version, processPath)}");
            WaitForClose(input, output);
            return 1;
        }

        output.Write(InteractivePromptForAction(action, isPackaged, status.Pipe.ServiceVersion, version));
        output.Flush();
        var reply = input.ReadLine();
        int exitCode = 0;
        if (IsAffirmativeReply(reply))
        {
            output.WriteLine();
            try
            {
                exitCode = runSetup([]);
            }
            catch (Exception e)
            {
                OutputSanitizer.WriteLineSafe(error, $"vmlab: {e.Message}");
                exitCode = 1;
            }

            if (exitCode == 0)
            {
                int imageCount = 0;
                try
                {
                    var after = await probeService(version);
                    if (after.Pipe.Status == Cli.PipeProbeStatus.Ok)
                        imageCount = after.Pipe.ImageCount;
                }
                catch { }

                output.WriteLine();
                output.WriteLine(FormatInteractiveQuickStart(imageCount, arm64));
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

    internal static string ResolveInteractiveShell(string? pathEnv = null, Func<string, bool>? fileExists = null) =>
        Cli.FindExecutableOnPath(pathEnv ?? Environment.GetEnvironmentVariable("PATH"), "pwsh.exe", fileExists)
        ?? Setup.PowerShellExe;

    internal static string ResolveInteractiveWorkingDirectory(
        string? currentDir,
        string? userProfile = null,
        string? systemDir = null,
        string? windowsDir = null,
        string? programFilesDir = null,
        string? localAppDataDir = null,
        string? programDir = null,
        Func<string, bool>? dirExists = null)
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

        bool needsProfileFallback =
            string.IsNullOrWhiteSpace(currentDir) ||
            IsPathUnder(currentDir, sys) ||
            IsPathUnder(currentDir, win) ||
            IsPathUnder(currentDir, windowsAppsProgramFiles) ||
            IsPathUnder(currentDir, windowsAppsLocal) ||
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
        var normalizedTarget = NormalizeDirectoryPath(programDir);
        if (string.IsNullOrWhiteSpace(pathEnv))
            return programDir;

        foreach (var raw in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = raw.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var expanded = Environment.ExpandEnvironmentVariables(dir);
                if (string.Equals(NormalizeDirectoryPath(expanded), normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    return pathEnv;
            }
            catch { }
        }

        return $"{programDir};{pathEnv}";
    }

    internal static ProcessStartInfo BuildInteractiveShellStartInfo(
        bool isPackaged,
        string? pathEnv = null,
        string? currentDir = null,
        string? userProfile = null,
        string? programDir = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? dirExists = null)
    {
        var effectivePath = pathEnv ?? Environment.GetEnvironmentVariable("PATH");
        var effectiveProgramDir = programDir ?? Paths.Program;
        var shell = ResolveInteractiveShell(effectivePath, fileExists);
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

        if (!isPackaged)
        {
            var updatedPath = EnsureProgramDirOnPath(effectivePath, effectiveProgramDir);
            if (!string.Equals(updatedPath, effectivePath, StringComparison.Ordinal))
                psi.Environment["PATH"] = updatedPath;
        }

        return psi;
    }

    static void RunInteractiveShell(bool isPackaged)
    {
        var psi = BuildInteractiveShellStartInfo(isPackaged);
        // Let Ctrl+C interrupt commands inside the child PowerShell instead of terminating vmlab.exe.
        ConsoleCancelEventHandler ignoreCancel = (_, e) => e.Cancel = true;
        Console.CancelKeyPress += ignoreCancel;
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start {psi.FileName}");
            p.WaitForExit();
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

    static string FormatVersion(string? version)
    {
        var clean = OutputSanitizer.Sanitize(string.IsNullOrWhiteSpace(version) ? "unknown" : version.Trim());
        return clean.Length > 0 && char.IsAsciiDigit(clean[0]) ? $"v{clean}" : clean;
    }

    static string NormalizeDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (root is not null && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd('\\', '/');
    }

    static bool IsPathUnder(string candidate, string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            var fullCandidate = NormalizeDirectoryPath(candidate);
            var fullRoot = NormalizeDirectoryPath(root);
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
