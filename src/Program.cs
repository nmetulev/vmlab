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
                "help" or "-h" or "--help" or "/?" => Usage(),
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
    // For exec, the command can also start without '--' after <vm>, and for ui everything after <vm> belongs to vmlab-ui.
    internal static bool ShouldShowHelp(string[] args)
    {
        if (args.Length == 0) return true;
        var cmd = args[0].ToLowerInvariant();
        if (cmd == "help" || IsHelpFlag(cmd)) return true;
        if (cmd == "exec")
        {
            bool sawVm = false;
            for (int i = 1; i < args.Length; i++)
            {
                var a = args[i];
                if (a == "--") return false;
                if (IsHelpFlag(a)) return true;
                if (a is "--admin" or "--json") continue;
                if (a is "--timeout" or "--file") { i++; continue; }
                if (!sawVm && !a.StartsWith('-')) { sawVm = true; continue; }
                return false;
            }
            return false;
        }
        if (cmd == "ui")
        {
            for (int i = 1; i < args.Length; i++)
            {
                var a = args[i];
                if (a == "--") return false;
                if (IsHelpFlag(a)) return true;
                if (a.StartsWith('-')) continue;
                return false;
            }
            return false;
        }
        return args.TakeWhile(x => x != "--").Any(IsHelpFlag);
    }

    static bool IsHelpFlag(string s) => s is "-h" or "--help" or "/?";

    static int Print(string s) { Console.WriteLine(s); return 0; }

    public static int Usage() => Print($"""
        vmlab {Version} - throwaway Windows VMs

          vmlab new [name] [--image <image>] [--cpu <n>] [--memory <GB>] [--static-memory] [--offline]
                                              create a fresh VM (signed in, desktop ready); prints its name
                                              defaults: the default image, 4 cores, 4 GB (dynamic memory)
                                              --static-memory: pin full RAM   --offline: no network
          vmlab exec <vm> [--admin] -- 'cmd'  run PowerShell on the VM's Standard User desktop; quote the command
                                              --admin: elevated (separate admin account, no UI)   --timeout <sec>: 10-3600, default 600
                                              --json: the result as one JSON object (also for ui and cp)
          vmlab exec <vm> --file <script.ps1> run a script file
          vmlab cp <src> <dst>                copy files or folders; prefix the VM side with <vm>:   vmlab cp .\app vm1:C:\app
          vmlab ui <vm> <command> ...         drive app UI in the VM, like 'winapp ui': list-windows, inspect,
                                              search, invoke, set-value, get-value, click, send-keys, wait-for
                                              vmlab ui vm1 set-value Name Ada -a MyApp   (vmlab ui vm1 --help: more)
          vmlab screenshot <vm> <file.png>    screenshot of the VM's screen
          vmlab record <vm> --start           record the VM's screen to MP4 while you keep running commands
                                              [--fps <n>] [--max-edge <px>] [--cursor] [--duration-sec <n>]
          vmlab record <vm> --stop <file.mp4> stop and save the recording
          vmlab open <vm>                     open the VM's window (needs Hyper-V Administrators)
          vmlab sleep <vm>                    save memory to disk (0 MB RAM, 0% CPU); wake fast with start
          vmlab stop <vm> / vmlab start <vm>  shut down cleanly, keeping the disk / start or wake again
          vmlab reset <vm>                    reset a VM back to a clean post-boot desktop state
          vmlab rm <vm>... | --all            delete VMs
          vmlab list [--json]                 list your VMs, with their image and Windows build
          vmlab images                        list base images (* = default)
          vmlab image save <vm> --name <image>   turn a stopped VM into a new image
          vmlab image default <image> | vmlab image rm <image>
          vmlab status                        check the service
          vmlab mcp [--root <folder>]         run as an MCP server (for agents); files on this PC can only be
                                              copied from or to <folder> (default: the current folder)

        Setup (as admin):  vmlab setup --image <windows.vhdx | windows.iso> [--name <image>]   (default name: default)
                    or:    vmlab setup --eval [--name <image>]   (Microsoft's free 90-day Windows 11 Enterprise evaluation, x64)
                           Rebuilding an image deletes its VMs: add --force.
        Standby pool:            vmlab setup --standby on|off   (default: on for single-user PCs, off on shared hosts)
        Let another user in:     vmlab setup --user <DOMAIN\name>
        Remove:                  vmlab uninstall [--purge] [--force]
        """);
}
