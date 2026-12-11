// vmlab: throwaway Windows VMs from a base image, for agents, reviews and tests.
// One exe: the CLI (new/exec/cp/shot/rm/list), the MCP server (mcp), setup/uninstall, and the Windows service (service).
namespace Vmlab;

static class Program
{
    public const string Version = "0.5.0";

    static async Task<int> Main(string[] args)
    {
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
            Console.Error.WriteLine($"vmlab: {e.Message}");
            return 1;
        }
    }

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
