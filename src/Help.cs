using System.Runtime.InteropServices;

namespace Vmlab;

static class Help
{
    sealed record CommandEntry(string Group, string Name, string Summary, Func<string, bool, string> Details);

    static readonly string[] Groups = ["Work in a VM", "Manage VMs", "Images & setup"];

    static readonly CommandEntry[] Entries =
    [
        // Work in a VM
        new("Work in a VM", "exec", "Run a PowerShell command or script on the VM desktop (or --admin)", (_, _) => """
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
            """),

        new("Work in a VM", "cp", "Copy files or folders between this PC and a VM (<vm>:<path>)", (_, _) => """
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
            """),

        new("Work in a VM", "ui", "Drive app UI in a VM (inspect, click, set-value, wait-for, ...)", (_, _) => """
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
              vmlab ui myvm send-keys win+r
              vmlab ui myvm --help
            """),

        new("Work in a VM", "screenshot", "Save a PNG screenshot of the VM screen (works during exec)", (_, _) => """
            Save a PNG screenshot of the VM desktop (works even while exec is running).

            Usage:
              vmlab screenshot <vm> <file.png>

            Options:
              <vm>         Name of the running VM
              <file.png>   Destination PNG path on this PC

            Examples:
              vmlab screenshot myvm screen.png
              vmlab screenshot myvm .\artifacts\after-login.png
            """),

        new("Work in a VM", "record", "Record the VM screen to an MP4 video (--start / --stop)", (_, _) => """
            Record the VM screen to an MP4 in the background (call --start before exec/ui).

            Usage:
              vmlab record <vm> --start [options]
              vmlab record <vm> --stop <file.mp4>

            Options:
              --start              Start recording in the background
              --stop <file.mp4>    Stop recording and save the MP4 to this PC
              --fps <n>            Frames per second (default: 15)
              --max-edge <px>      Scale longest edge to at most <px> pixels
              --cursor             Draw the mouse pointer in the video
              --duration-sec <n>   Stop automatically after <n> seconds

            Examples:
              vmlab record myvm --start --fps 15 --cursor
              vmlab record myvm --stop demo.mp4
              vmlab record myvm --start --max-edge 1280 --duration-sec 60
            """),

        new("Work in a VM", "open", "Open the VM desktop window in Hyper-V (or --enhanced for audio/mic)", (_, _) => """
            Open the VM desktop window in Hyper-V (needs Hyper-V Administrators).

            Usage:
              vmlab open <vm> [--enhanced]

            Options:
              <vm>         Name of the VM to open (closing the window leaves it running)
              --enhanced   Use Hyper-V Enhanced Session Mode for audio and microphone

            Default Basic Session opens directly into the auto-signed-in 'vmlab'
            desktop. --enhanced enables VMBus Enhanced Session Mode (keeping TCP
            3389 closed), configures speaker and microphone redirection, and prints
            a per-VM sign-in password for 'vmlab'. Run 'vmlab open <vm>' without
            --enhanced later to return to Basic Session for headless UI automation.

            Examples:
              vmlab open myvm
              vmlab open myvm --enhanced
            """),

        // Manage VMs
        new("Manage VMs", "new", "Create a fresh VM from a base image (prints only the VM name)", (_, _) => """
            Create a fresh Windows VM from a base image and print its name to stdout.

            Usage:
              vmlab new [name] [options]

            Options:
              --image <image>      Base image name (default: the default image)
              --cpu <n>            Virtual CPUs, 1-16 (default: 4)
              --memory <GB>        Max RAM in GB, 2-32 (default: 4, dynamic memory)
              --static-memory      Pin full RAM up front instead of dynamic memory
              --offline            Disable all network access (default: internet only)
              --no-secure-boot     Disable UEFI Secure Boot (for test-signed drivers)
              --provision <file>   Run .ps1 or WinGet YAML elevated after boot

            Secure Boot stays off across stop, start, sleep, and reset.
            Provisioning runs elevated as vmlab-admin. vmlab reset returns to the
            base image; use vmlab image save to keep provisioned changes across
            VMs and resets.

            Examples:
              vmlab new
              vmlab new demo --memory 8 --cpu 6
              vmlab new bench --image win10 --static-memory --offline
              vmlab new driver-test --no-secure-boot
              vmlab new --provision .\dev-box.dsc.yaml
              vmlab new dev --provision .\setup.ps1
            """),

        new("Manage VMs", "up", "Create or start a project VM from vmlab.json (with WinGet)", (_, _) => """
            Create or start a project VM from vmlab.json (checks .vmlab\vmlab.json).

            Usage:
              vmlab up [options]

            Options:
              -f, --file <path>   Path to a vmlab.json file
              --recreate          Delete the existing VM and create a fresh one
              --json              Print one JSON result object to stdout

            Reads .vmlab\vmlab.json or vmlab.json in the current folder when --file is
            omitted. Reuses an existing VM without re-running postCreateCommand; edits
            to vmlab.json apply on --recreate. If postCreateCommand fails, the new VM
            is deleted so retrying starts clean.

            'winget' installs run elevated as vmlab-admin (for machine-scoped tools
            and SDKs); install user-scoped apps in postCreateCommand (desktop user
            vmlab).

            Supported vmlab.json fields:
              name, image, cpu (1-16), memoryGB (2-32), staticMemory, offline,
              noSecureBoot, winget, provision, postCreateCommand

            Examples:
              vmlab up
              vmlab up --file .\configs\vmlab.json
              vmlab up --recreate
              vmlab up --json
            """),

        new("Manage VMs", "list", "List your VMs with state, resources, and image", (_, _) => """
            List your VMs with state, uptime, CPUs, memory, and image.

            Usage:
              vmlab list [--json]

            Options:
              --json   Print a JSON array of VM objects to stdout

            Examples:
              vmlab list
              vmlab list --json
            """),

        new("Manage VMs", "sleep", "Save VM memory to disk (0 MB RAM); wake fast with 'start'", (_, _) => """
            Save VM memory to disk (0 MB RAM, 0% CPU) and keep its desktop state.

            Usage:
              vmlab sleep <vm>

            Options:
              <vm>   Name of the VM to put to sleep (wake with 'vmlab start')

            Examples:
              vmlab sleep myvm
              vmlab start myvm
            """),

        new("Manage VMs", "start", "Start a stopped VM or wake a sleeping VM", (_, _) => """
            Start a stopped VM or wake a sleeping VM and wait until its desktop is ready.

            Usage:
              vmlab start <vm>

            Options:
              <vm>   Name of the stopped or sleeping VM

            Examples:
              vmlab start myvm
              vmlab start demo
            """),

        new("Manage VMs", "stop", "Shut down a VM cleanly and keep its disk", (_, _) => """
            Shut down a running VM cleanly and keep its disk.

            Usage:
              vmlab stop <vm>

            Options:
              <vm>   Name of the VM to shut down (start again with 'vmlab start')

            Examples:
              vmlab stop myvm
              vmlab image save myvm --name my-base
            """),

        new("Manage VMs", "reset", "Reset a VM back to a clean post-boot desktop state", (_, _) => """
            Reset a VM back to its clean post-boot desktop state.

            Usage:
              vmlab reset <vm>

            Options:
              <vm>   Name of the VM to reset (wipes changes; keeps network state)

            Examples:
              vmlab reset myvm
              vmlab reset demo
            """),

        new("Manage VMs", "net", "Turn VM internet access on or off, or check its state", (_, _) => """
            Turn VM internet access on or off, or check its current state.

            Usage:
              vmlab net <vm> [on|off]

            Options:
              <vm>   Name of the VM
              on     Connect internet-only network (blocks LAN and host)
              off    Disconnect the VM network adapter

            Omit on/off to show the current state. VMs created with --offline
            have no network adapter and cannot enable networking later.
            vmlab reset keeps the VM's current network state.

            Examples:
              vmlab net myvm
              vmlab net myvm off
              vmlab net myvm on
            """),

        new("Manage VMs", "rm", "Delete one or more VMs (or --all)", (_, _) => """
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
            """),

        // Images & setup
        new("Images & setup", "images", "List installed base images (* = default)", (_, _) => """
            List installed base images (* marks the default image).

            Usage:
              vmlab images [--json]

            Options:
              --json   Print a JSON array of image objects to stdout

            Examples:
              vmlab images
              vmlab images --json
              vmlab image default win10
            """),

        new("Images & setup", "image", "Add, list, save, set default, or remove base images", (_, isArm64) => isArm64
            ? """
              Build, list, save, set default, or delete base images.

              Usage:
                vmlab image add (--source <iso|vhdx> | --eval) [options]
                vmlab image list [--json]
                vmlab image save <vm> --name <image>
                vmlab image default <image>
                vmlab image rm <image>

              Options:
                --source <iso|vhdx>    Build from local Arm64 ISO/VHDX (admin terminal)
                --eval                 Download Windows 11 Eval (x64 PCs only)
                --name <image>         Name for the image (default: default)
                --provision <file>     Run .ps1 or WinGet YAML as vmlab-admin
                --force                Replace an existing image (deletes its VMs)
                --json                 Print JSON output (with 'image list')

              'image add' writes progress to stderr, with ETA when download size is known.

              Examples:
                vmlab image add --source .\win11-arm64.iso
                vmlab image add --source .\win11-arm64.iso --provision .\tools.ps1
                vmlab image list --json
                vmlab image save myvm --name dev-base
                vmlab image default dev-base
                vmlab image rm old-base
              """
            : """
              Build, list, save, set default, or delete base images.

              Usage:
                vmlab image add (--eval | --source <iso|vhdx>) [options]
                vmlab image list [--json]
                vmlab image save <vm> --name <image>
                vmlab image default <image>
                vmlab image rm <image>

              Options:
                --eval                 Download free 90-day Windows 11 (x64, no admin)
                --source <iso|vhdx>    Build from local ISO/VHDX (admin terminal)
                --name <image>         Name for the image (default: default)
                --provision <file>     Run .ps1 or WinGet YAML as vmlab-admin
                --force                Replace an existing image (deletes its VMs)
                --json                 Print JSON output (with 'image list')

              'image add' writes progress to stderr, with ETA when download size is known.

              Examples:
                vmlab image add --eval
                vmlab image add --source .\win11.iso --name win11 --provision .\tools.ps1
                vmlab image list --json
                vmlab image save myvm --name dev-base
                vmlab image default dev-base
                vmlab image rm old-base
              """),

        new("Images & setup", "status", "Show service health, active VMs, standby pool, and image count", (_, _) => """
            Show service health, running and sleeping VMs, standby pool, and image count.

            Usage:
              vmlab status

            Options:
              (none)   Takes no options

            Examples:
              vmlab status
              vmlab list
            """),

        new("Images & setup", "doctor", "Check CLI, account, Hyper-V, service, pipe, and recent logs", (_, _) => """
            Check CLI, account, Hyper-V, service, pipe access, and recent logs.

            Usage:
              vmlab doctor

            Options:
              (none)   Takes no options (read-only, no admin required)

            Examples:
              vmlab doctor
              vmlab status
            """),

        new("Images & setup", "standby", "Show or toggle the warm standby VM pool (on|off)", (_, _) => """
            Show or toggle the warm standby VM pool for the default base image.

            Usage:
              vmlab standby [on|off] [--json]

            Options:
              on       Enable the standby pool and start preparing a warm VM
              off      Disable the standby pool and remove any warm standby VM
              --json   Print one JSON status object to stdout

            Omit on/off to show the current state. On single-user PCs, no admin
            rights are required. On shared PCs, changing standby needs an
            Administrator terminal.

            Examples:
              vmlab standby
              vmlab standby off
              vmlab standby on
              vmlab standby --json
            """),

        new("Images & setup", "mcp", "Run vmlab as a stdio MCP server for AI agents", (_, _) => """
            Run vmlab as a stdio MCP server for AI agents.

            Usage:
              vmlab mcp [--root <folder>]

            Options:
              --root <folder>   Restrict host file access to <folder> (default: cwd)

            Examples:
              vmlab mcp
              vmlab mcp --root C:\work\project
            """),
    ];

    static readonly Dictionary<string, CommandEntry> ByName =
        Entries.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);

    static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ls"] = "list",
        ["ps"] = "list",
        ["vm"] = "list",
        ["vms"] = "list",
        ["shot"] = "screenshot",
        ["snap"] = "screenshot",
        ["screen"] = "screenshot",
        ["delete"] = "rm",
        ["del"] = "rm",
        ["remove"] = "rm",
        ["run"] = "exec",
        ["shell"] = "exec",
        ["cmd"] = "exec",
        ["copy"] = "cp",
        ["create"] = "new",
        ["wake"] = "start",
        ["resume"] = "start",
        ["pause"] = "sleep",
        ["suspend"] = "sleep",
        ["shutdown"] = "stop",
        ["halt"] = "stop",
        ["clean"] = "reset",
        ["wipe"] = "reset",
        ["console"] = "open",
        ["rec"] = "record",
        ["info"] = "status",
        ["img"] = "image",
        ["imgs"] = "images",
        ["network"] = "net",
    };

    public static IReadOnlyList<string> Commands { get; } = Entries.Select(e => e.Name).ToArray();

    internal static string InstallerName(string? processPath = null, Architecture? osArch = null) =>
        IsArm64(processPath, osArch) ? "vmlab-arm64.msi" : "vmlab-x64.msi";

    internal static bool IsArm64(string? processPath = null, Architecture? osArch = null)
    {
        var name = Path.GetFileName(processPath ?? Environment.ProcessPath) ?? "";
        if (name.Contains("arm64", StringComparison.OrdinalIgnoreCase)) return true;
        return (osArch ?? RuntimeInformation.OSArchitecture) != Architecture.X64;
    }

    internal static string Root(string? processPath = null, Architecture? osArch = null)
    {
        var isArm64 = IsArm64(processPath, osArch);
        var addCmd = isArm64 ? "vmlab image add --source <iso>" : "vmlab image add --eval";
        var addDesc = isArm64
            ? "Create a base image from a Windows Arm64 ISO"
            : "Create a free 90-day Windows 11 base image";
        var stepCol = Math.Max(30, addCmd.Length + 2);
        var cmdCol = Entries.Max(e => e.Name.Length) + 3;
        static string Row(string left, int width, string desc) => $"  {left.PadRight(width)}{desc}";

        var lines = new List<string>
        {
            $"vmlab {Program.Version} - throwaway Windows VMs on Hyper-V",
            "",
            "Get started:",
            Row(addCmd, stepCol, addDesc),
            Row("vmlab new myvm", stepCol, "Create a ready Windows VM (prints its name)"),
            Row("vmlab exec myvm -- \"whoami\"", stepCol, "Run a PowerShell command on the VM desktop"),
            Row("vmlab rm myvm", stepCol, "Delete the VM when done"),
        };

        foreach (var group in Groups)
        {
            lines.Add("");
            lines.Add($"{group}:");
            foreach (var e in Entries)
                if (e.Group == group)
                    lines.Add(Row(e.Name, cmdCol, e.Summary));
        }

        lines.Add("");
        lines.Add("Run 'vmlab <command> --help' for options and examples.");
        return string.Join(Environment.NewLine, lines);
    }

    internal static string ForArgs(string[] args, string? processPath = null, Architecture? osArch = null)
    {
        if (args.Length == 0 || Program.IsHelpFlag(args[0])) return Root(processPath, osArch);
        var first = args[0].ToLowerInvariant();
        if (first is "version" or "--version") return Root(processPath, osArch);
        if (first == "--doctor") return ForCommand("doctor", processPath, osArch)!;
        if (first == "help")
        {
            if (args.Length < 2 || Program.IsHelpFlag(args[1]) || args[1].ToLowerInvariant() is "help" or "version" or "--version")
                return Root(processPath, osArch);
            var target = args[1].Equals("--doctor", StringComparison.OrdinalIgnoreCase) ? "doctor" : args[1];
            return ForCommand(target, processPath, osArch)
                ?? throw new ArgumentException(UnknownCommandMessage(args[1]));
        }
        return ForCommand(first, processPath, osArch)
            ?? throw new ArgumentException(UnknownCommandMessage(args[0]));
    }

    internal static string? ForCommand(string command, string? processPath = null, Architecture? osArch = null) =>
        ByName.TryGetValue(command, out var entry)
            ? entry.Details(InstallerName(processPath, osArch), IsArm64(processPath, osArch))
            : null;

    internal static string? SuggestCommand(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.StartsWith('-')) return null;
        if (Aliases.TryGetValue(input, out var alias)) return alias;
        var low = input.ToLowerInvariant();
        if (low.Length < 2) return null;
        foreach (var entry in Entries)
        {
            var cmd = entry.Name;
            // Short 2-letter commands (rm, cp, ui) only match adjacent transpositions to avoid steering typos to 'rm'.
            if (cmd.Length <= 2)
            {
                if (low.Length == 2 && low[0] == cmd[1] && low[1] == cmd[0]) return cmd;
                continue;
            }
            if (IsEditDistanceOne(low, cmd))
                return cmd;
        }
        return null;
    }

    internal static string UnknownCommandMessage(string input)
    {
        if (input.Equals("restart", StringComparison.OrdinalIgnoreCase) || input.Equals("reboot", StringComparison.OrdinalIgnoreCase))
            return $"unknown command '{input}'. Run 'vmlab stop <vm>' then 'vmlab start <vm>' to keep the disk, or 'vmlab reset <vm>' to wipe changes. (Run 'vmlab --help' to see all commands.)";
        return SuggestCommand(input) is { } suggestion
            ? $"unknown command '{input}'. Did you mean 'vmlab {suggestion}'? (Run 'vmlab --help' to see all commands.)"
            : $"unknown command '{input}'. Run 'vmlab --help' to see all commands.";
    }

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
