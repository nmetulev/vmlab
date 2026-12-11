namespace Vmlab;

static class Help
{
    static readonly string[] KnownCommands =
    [
        "new", "exec", "cp", "ui", "screenshot", "record", "open",
        "sleep", "start", "stop", "reset", "rm", "list",
        "images", "image", "status", "setup", "uninstall", "mcp",
    ];

    static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ls"] = "list",
        ["ps"] = "list",
        ["vms"] = "list",
        ["shot"] = "screenshot",
        ["snap"] = "screenshot",
        ["screen"] = "screenshot",
        ["capture"] = "screenshot",
        ["delete"] = "rm",
        ["del"] = "rm",
        ["remove"] = "rm",
        ["destroy"] = "rm",
        ["run"] = "exec",
        ["shell"] = "exec",
        ["cmd"] = "exec",
        ["sh"] = "exec",
        ["ssh"] = "exec",
        ["copy"] = "cp",
        ["push"] = "cp",
        ["pull"] = "cp",
        ["create"] = "new",
        ["add"] = "new",
        ["spawn"] = "new",
        ["launch"] = "new",
        ["wake"] = "start",
        ["resume"] = "start",
        ["boot"] = "start",
        ["up"] = "start",
        ["pause"] = "sleep",
        ["suspend"] = "sleep",
        ["hibernate"] = "sleep",
        ["save"] = "sleep",
        ["shutdown"] = "stop",
        ["halt"] = "stop",
        ["down"] = "stop",
        ["off"] = "stop",
        ["restart"] = "reset",
        ["reboot"] = "reset",
        ["clean"] = "reset",
        ["wipe"] = "reset",
        ["install"] = "setup",
        ["init"] = "setup",
        ["update"] = "setup",
        ["upgrade"] = "setup",
        ["purge"] = "uninstall",
        ["console"] = "open",
        ["connect"] = "open",
        ["rdp"] = "open",
        ["view"] = "open",
        ["gui"] = "open",
        ["video"] = "record",
        ["rec"] = "record",
        ["info"] = "status",
        ["health"] = "status",
        ["ping"] = "status",
        ["img"] = "image",
        ["imgs"] = "images",
    };

    public static IReadOnlyList<string> Commands => KnownCommands;

    // Show '.\vmlab-x64.exe' (or the actual exe name) before install so the setup hint works as printed.
    internal static string SetupExecutable(string? processPath = null)
    {
        var name = Path.GetFileName(processPath ?? Environment.ProcessPath);
        if (string.IsNullOrEmpty(name)
            || name.Equals("vmlab.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("vmlab", StringComparison.OrdinalIgnoreCase)
            || !name.StartsWith("vmlab", StringComparison.OrdinalIgnoreCase))
            return "vmlab";
        return @".\" + name;
    }

    internal static string Root(string? processPath = null)
    {
        var setupCmd = $"{SetupExecutable(processPath)} setup --eval";
        var col = Math.Max(30, setupCmd.Length + 2);
        static string Step(string cmd, int width, string desc) => $"  {cmd.PadRight(width)}{desc}";

        return string.Join(Environment.NewLine,
        [
            $"vmlab {Program.Version} - throwaway Windows VMs on Hyper-V",
            "",
            "Get started:",
            Step(setupCmd, col, "Install vmlab and a free 90-day Windows 11 image"),
            Step("vmlab new myvm", col, "Create a ready Windows VM (prints its name)"),
            Step("vmlab exec myvm -- \"whoami\"", col, "Run a PowerShell command on the VM desktop"),
            Step("vmlab rm myvm", col, "Delete the VM when done"),
            "",
            "Work in a VM:",
            "  exec         Run a PowerShell command or script on the VM desktop (or --admin)",
            "  cp           Copy files or folders between this PC and a VM (<vm>:<path>)",
            "  ui           Drive app UI in a VM (inspect, click, set-value, wait-for, ...)",
            "  screenshot   Save a PNG screenshot of the VM screen",
            "  record       Record the VM screen to an MP4 video (--start / --stop)",
            "  open         Open the VM desktop window in Hyper-V",
            "",
            "Manage VMs:",
            "  new          Create a fresh VM from a base image (prints only the VM name)",
            "  list         List your VMs with state, resources, and image",
            "  sleep        Save VM memory to disk (0 MB RAM); wake fast with 'start'",
            "  start        Start a stopped VM or wake a sleeping VM",
            "  stop         Shut down a VM cleanly and keep its disk",
            "  reset        Reset a VM back to a clean post-boot desktop state",
            "  rm           Delete one or more VMs (or --all)",
            "",
            "Images & setup:",
            "  images       List installed base images (* = default)",
            "  image        Save a stopped VM as an image, set the default, or remove one",
            "  status       Show service health, active VMs, standby pool, and image count",
            "  setup        Install or update vmlab, add images, configure standby or users",
            "  uninstall    Remove the vmlab service and VMs (--purge deletes base images)",
            "  mcp          Run vmlab as a stdio MCP server for AI agents",
            "",
            "Run 'vmlab <command> --help' for options and examples.",
        ]);
    }

    internal static string ForArgs(string[] args, string? processPath = null)
    {
        if (args.Length == 0 || Program.IsHelpFlag(args[0])) return Root(processPath);
        var first = args[0].ToLowerInvariant();
        if (first is "version" or "--version") return Root(processPath);
        if (first == "help")
        {
            if (args.Length < 2 || Program.IsHelpFlag(args[1])) return Root(processPath);
            return ForCommand(args[1], processPath)
                ?? throw new ArgumentException(UnknownCommandMessage(args[1]));
        }
        return ForCommand(first, processPath)
            ?? throw new ArgumentException(UnknownCommandMessage(args[0]));
    }

    internal static string? ForCommand(string command, string? processPath = null)
    {
        var setupExe = SetupExecutable(processPath);
        return command.ToLowerInvariant() switch
        {
            "new" => """
                Create a fresh Windows VM from a base image and print its name to stdout.

                Usage:
                  vmlab new [name] [options]

                Options:
                  --image <image>   Base image name (default: the default image)
                  --cpu <n>         Virtual CPUs, 1-16 (default: 4)
                  --memory <GB>     Max RAM in GB, 2-32 (default: 4, dynamic memory)
                  --static-memory   Pin full RAM up front instead of dynamic memory
                  --offline         Disable all network access (default: internet only)

                Examples:
                  vmlab new
                  vmlab new demo --memory 8 --cpu 6
                  vmlab new bench --image win10 --static-memory --offline
                """,

            "exec" => """
                Run a PowerShell command or script in a VM (Standard User desktop by default).

                Usage:
                  vmlab exec <vm> [options] -- <command>
                  vmlab exec <vm> [options] --file <script.ps1>

                Options:
                  --admin           Run elevated as vmlab-admin (no desktop or UI access)
                  --file <path>     Run a local .ps1 script file in the VM
                  --timeout <sec>   Max run time in seconds, 10-3600 (default: 600)
                  --json            Print one JSON outcome object to stdout

                Options can go before or after <vm>. Use '--' before guest flags.

                Examples:
                  vmlab exec myvm -- "whoami"
                  vmlab exec myvm --admin -- "Get-Service vmlab*"
                  vmlab exec myvm --file .\test.ps1 --timeout 900 --json
                """,

            "cp" => """
                Copy files or folders between this PC and a VM.

                Usage:
                  vmlab cp <src> <dst> [--json]

                Options:
                  <vm>:<path>   Prefix the VM side with the VM name (exactly one side)
                  --json        Print one JSON outcome object to stdout
                  --            End options (use when a path starts with '-')

                Examples:
                  vmlab cp .\app myvm:C:\app
                  vmlab cp myvm:C:\logs\out.txt .\out.txt
                  vmlab cp --json .\build myvm:C:\build
                """,

            "ui" => """
                Drive app UI on the VM desktop using winapp-style UI Automation commands.

                Usage:
                  vmlab ui <vm> <command> [args...] [--json]

                Commands (inside the VM):
                  list-windows, inspect, search, invoke, set-value, get-value,
                  click, send-keys, wait-for

                Options:
                  --json                 Print one JSON outcome object to stdout
                  --                     Forward all following flags to vmlab-ui
                  vmlab ui <vm> --help   Show the full vmlab-ui command reference

                Examples:
                  vmlab ui myvm list-windows
                  vmlab ui myvm set-value NameBox "Ada" -a MyApp
                  vmlab ui myvm --help
                """,

            "screenshot" => """
                Save a PNG screenshot of the VM desktop to this PC.

                Usage:
                  vmlab screenshot <vm> <file.png>

                Options:
                  <vm>         Name of the running VM
                  <file.png>   Destination PNG path on this PC

                Examples:
                  vmlab screenshot myvm screen.png
                  vmlab screenshot myvm .\artifacts\after-login.png
                """,

            "record" => """
                Record the VM screen to an MP4 video while you run other commands.

                Usage:
                  vmlab record <vm> --start [options]
                  vmlab record <vm> --stop <file.mp4>

                Options:
                  --start              Start recording in the background
                  --stop <file.mp4>    Stop recording and save the MP4 to this PC
                  --fps <n>            Frames per second (default: 15)
                  --max-edge <px>      Scale longest edge to at most <px> pixels
                  --cursor             Draw the mouse pointer and click highlights
                  --duration-sec <n>   Stop automatically after <n> seconds

                Examples:
                  vmlab record myvm --start --fps 15 --cursor
                  vmlab record myvm --stop demo.mp4
                  vmlab record myvm --start --max-edge 1280 --duration-sec 60
                """,

            "open" => """
                Open the VM desktop window in Hyper-V (needs Hyper-V Administrators).

                Usage:
                  vmlab open <vm>

                Options:
                  <vm>   Name of the VM to open (closing the window leaves it running)

                Examples:
                  vmlab open myvm
                  vmlab open demo
                """,

            "sleep" => """
                Save VM memory to disk (0 MB RAM, 0% CPU) and keep its desktop state.

                Usage:
                  vmlab sleep <vm>

                Options:
                  <vm>   Name of the VM to put to sleep (wake with 'vmlab start')

                Examples:
                  vmlab sleep myvm
                  vmlab start myvm
                """,

            "start" => """
                Start a stopped VM or wake a sleeping VM and wait until its desktop is ready.

                Usage:
                  vmlab start <vm>

                Options:
                  <vm>   Name of the stopped or sleeping VM

                Examples:
                  vmlab start myvm
                  vmlab start demo
                """,

            "stop" => """
                Shut down a running VM cleanly and keep its disk.

                Usage:
                  vmlab stop <vm>

                Options:
                  <vm>   Name of the VM to shut down (start again with 'vmlab start')

                Examples:
                  vmlab stop myvm
                  vmlab image save myvm --name my-base
                """,

            "reset" => """
                Reset a VM back to its clean post-boot desktop state.

                Usage:
                  vmlab reset <vm>

                Options:
                  <vm>   Name of the VM to reset (wipes changes made since creation)

                Examples:
                  vmlab reset myvm
                  vmlab reset demo
                """,

            "rm" => """
                Delete one or more VMs and their disks.

                Usage:
                  vmlab rm <vm> [<vm>...]
                  vmlab rm --all

                Options:
                  <vm>...   One or more VM names to delete
                  --all     Delete all of your VMs

                Examples:
                  vmlab rm myvm
                  vmlab rm vm1 vm2
                  vmlab rm --all
                """,

            "list" => """
                List your VMs with state, uptime, CPUs, memory, and image.

                Usage:
                  vmlab list [--json]

                Options:
                  --json   Print a JSON array of VM objects to stdout

                Examples:
                  vmlab list
                  vmlab list --json
                """,

            "images" => """
                List installed base images (* marks the default image).

                Usage:
                  vmlab images

                Options:
                  (none)   Takes no options

                Examples:
                  vmlab images
                  vmlab image default win10
                """,

            "image" => """
                Save a stopped VM as a base image, set the default, or delete an image.

                Usage:
                  vmlab image save <vm> --name <image>
                  vmlab image default <image>
                  vmlab image rm <image>

                Options:
                  save <vm> --name <image>   Turn a stopped VM into a new base image
                  default <image>            Set the default image for 'vmlab new'
                  rm <image>                 Remove an unused base image

                Examples:
                  vmlab image save myvm --name dev-base
                  vmlab image default dev-base
                  vmlab image rm old-base
                """,

            "status" => """
                Show service health, running and sleeping VMs, standby pool, and image count.

                Usage:
                  vmlab status

                Options:
                  (none)   Takes no options

                Examples:
                  vmlab status
                  vmlab list
                """,

            "setup" => $"""
                Install or update vmlab, build images, or configure standby/users (as admin).

                Usage:
                  {setupExe} setup [options]

                Options:
                  --eval                 Download Microsoft's free 90-day Windows 11 (x64)
                  --image <vhdx|iso>     Build a base image from a local VHDX or ISO
                  --name <image>         Name for the image (default: default)
                  --standby on|off       Turn the warm standby VM pool on or off
                  --user <DOMAIN\name>   Allow another user to create and run VMs
                  --force                Rebuild an image even if VMs use it (deletes VMs)

                Examples:
                  {setupExe} setup --eval
                  {setupExe} setup --image .\win11.iso --name win11
                  vmlab setup --standby off
                """,

            "uninstall" => """
                Remove the vmlab service, binaries, and VMs (requires Administrator).

                Usage:
                  vmlab uninstall [options]

                Options:
                  --force   Delete existing vmlab VMs without asking you to run 'rm'
                  --purge   Also delete base images and C:\ProgramData\vmlab

                Examples:
                  vmlab uninstall
                  vmlab uninstall --force
                  vmlab uninstall --force --purge
                """,

            "mcp" => """
                Run vmlab as a stdio MCP server for AI agents.

                Usage:
                  vmlab mcp [--root <folder>]

                Options:
                  --root <folder>   Restrict host file access to <folder> (default: cwd)

                Examples:
                  vmlab mcp
                  vmlab mcp --root C:\work\project
                """,

            _ => null,
        };
    }

    internal static string? SuggestCommand(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.StartsWith('-')) return null;
        if (Aliases.TryGetValue(input, out var alias)) return alias;
        var low = input.ToLowerInvariant();
        foreach (var cmd in KnownCommands)
            if (IsEditDistanceOne(low, cmd))
                return cmd;
        return null;
    }

    internal static string UnknownCommandMessage(string input) =>
        SuggestCommand(input) is { } suggestion
            ? $"unknown command '{input}'. Did you mean 'vmlab {suggestion}'? (Run 'vmlab --help' to see all commands.)"
            : $"unknown command '{input}'. Run 'vmlab --help' to see all commands.";

    // True when a and b differ by one insert, delete, substitution, or adjacent swap.
    static bool IsEditDistanceOne(string a, string b)
    {
        int diff = a.Length - b.Length;
        if (diff is < -1 or > 1) return false;
        if (diff == 0)
        {
            int first = -1;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] == b[i]) continue;
                if (first < 0) { first = i; continue; }
                // Adjacent transposition (e.g. lsit -> list): must be the only difference.
                if (i == first + 1 && a[first] == b[i] && a[i] == b[first])
                {
                    for (int j = i + 1; j < a.Length; j++)
                        if (a[j] != b[j]) return false;
                    return true;
                }
                return false;
            }
            return first >= 0;
        }
        var (shorter, longer) = diff < 0 ? (a, b) : (b, a);
        int s = 0, l = 0;
        bool skipped = false;
        while (s < shorter.Length && l < longer.Length)
        {
            if (shorter[s] == longer[l]) { s++; l++; continue; }
            if (skipped) return false;
            skipped = true;
            l++;
        }
        return true;
    }
}
