// vmlab: throwaway Windows VMs from a base image, for agents, reviews and tests.
// One exe: the CLI (new/exec/cp/shot/rm/list), the MCP server (mcp), setup/uninstall, and the Windows service (service).
using System.Runtime.InteropServices;

namespace Vmlab;

static partial class Program
{
    public const string Version = "0.8.0";

    static async Task<int> Main(string[] args)
    {
        OutputSanitizer.InitConsoleWriters(Console.Out, Console.Error);
        if (ShouldPromptInteractiveInstall(args, Console.IsInputRedirected, Console.IsOutputRedirected, ConsoleProcessCount))
            return RunInteractiveInstall(Console.In, Console.Out, Console.Error, Setup.Install);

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
                "--doctor" => await Cli.RunDoctor(args),
                _ => await Cli.Run(args),
            };
        }
        catch (Exception e)
        {
            OutputSanitizer.WriteLineSafe(Console.Error, $"vmlab: {e.Message}");
            return 1;
        }
    }

    // True only when launched with no arguments in a brand-new standalone console (for example double-clicked in
    // File Explorer), never when run inside an existing terminal or with redirected stdin/stdout.
    internal static bool ShouldPromptInteractiveInstall(string[] args, bool isInputRedirected, bool isOutputRedirected, Func<uint> getConsoleProcessCount) =>
        args.Length == 0 && !isInputRedirected && !isOutputRedirected && getConsoleProcessCount() == 1;

    internal static string InteractiveInstallPrompt(bool packaged) =>
        packaged
            ? $"Set up the vmlab background service (installs service to {Paths.Program})? [Y/n] "
            : $"Install vmlab to {Paths.Program} and add 'vmlab' to PATH? [Y/n] ";

    internal static int RunInteractiveInstall(TextReader input, TextWriter output, TextWriter error, Func<string[], int> runSetup, bool? packaged = null)
    {
        bool isPackaged = packaged ?? Setup.IsPackaged();
        output.WriteLine($"vmlab {Version} - throwaway Windows VMs on Hyper-V");
        output.WriteLine();
        output.Write(InteractiveInstallPrompt(isPackaged));
        output.Flush();
        var reply = input.ReadLine();
        int exitCode = 0;
        if (reply is not null && (reply.Trim().Length == 0 || reply.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) || reply.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase)))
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
        }
        else
        {
            output.WriteLine("Canceled. Nothing was changed.");
        }
        output.WriteLine();
        output.Write("Press Enter to close...");
        output.Flush();
        input.ReadLine();
        return exitCode;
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
