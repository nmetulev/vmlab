// vmlab: throwaway Windows VMs from a base image, for agents, reviews and tests.
// One exe: the CLI (new/exec/cp/shot/rm/list), the MCP server (mcp), setup/uninstall, and the Windows service (service).
namespace Vmlab;

static class Program
{
    public const string Version = "0.4.0";

    static async Task<int> Main(string[] args)
    {
        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        // '--help' anywhere before '--' shows help and runs nothing (after '--' it belongs to the command run in the VM).
        // For exec, the command can start without '--', so exec looks for '--help' among its own options itself.
        if ((cmd is "exec" or "ui" ? args.Take(2) : args.TakeWhile(x => x != "--")).Any(x => x is "-h" or "--help" or "/?")) cmd = "help";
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

    static int Print(string s) { Console.WriteLine(s); return 0; }

    public static int Usage() => Print($"""
        vmlab {Version} - throwaway Windows VMs

          vmlab new [name] [--offline]        create a fresh VM (signed in, desktop ready); prints its name
                                              --offline: no network at all (default: internet only)
          vmlab exec <vm> [--admin] -- 'cmd'  run PowerShell in the VM's desktop session; quote the command
                                              --admin: as administrator, no UI   --timeout <sec>: 10-3600, default 600
          vmlab exec <vm> --file <script.ps1> run a script file
          vmlab cp <src> <dst>                copy files or folders; prefix the VM side with <vm>:   vmlab cp .\app vm1:C:\app
          vmlab ui <vm> <command> ...         drive app UI in the VM, like 'winapp ui': list-windows, inspect,
                                              search, invoke, set-value, get-value, click, send-keys, wait-for
                                              vmlab ui vm1 set-value Name Ada -a MyApp   (vmlab ui vm1 --help: more)
          vmlab screenshot <vm> <file.png>    screenshot of the VM's screen
          vmlab record <vm> --start           record the VM's screen to MP4 while you keep running commands
                                              [--fps <n>] [--max-edge <px>] [--cursor] [--duration-sec <n>]
          vmlab record <vm> --stop <file.mp4> stop and save the recording
          vmlab rm <vm>... | --all            delete VMs
          vmlab list                          list your VMs
          vmlab start <vm>                    start a VM that is off (VMs turn off when this PC restarts)
          vmlab status                        check the service
          vmlab mcp [--root <folder>]         run as an MCP server (for agents); files on this PC can only be
                                              copied from or to <folder> (default: the current folder)

        Setup (once, as admin):  vmlab setup --image <windows.vhdx | windows.iso>   (a new image deletes all VMs: add --force)
                         or:     vmlab setup --eval   (downloads Microsoft's free 90-day Windows 11 Enterprise evaluation, x64)
        Let another user in:     vmlab setup --user <DOMAIN\name>
        Remove:                  vmlab uninstall [--purge] [--force]
        """);
}
