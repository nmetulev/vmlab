using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Windows.SDK.BuildTools.WinApp.UIAutomation;

namespace VmlabUi;

// vmlab-ui: drives app UI inside a vmlab VM, for 'vmlab ui <vm> <verb> ...'. vmlab copies it into the VM and runs it on
// the signed-in desktop. It uses the engine behind 'winapp ui' and takes the same verbs, selectors and options (a
// subset), so what works with 'winapp ui' works here. Output is short plain text; exit code 0 means success.
static partial class Program
{
    internal const string Usage = """
        vmlab ui <vm> <command> [selector] [options]       (inside the VM: vmlab-ui <command> ...)

          list-windows [-a <app>]                    windows on the VM's desktop, with their -w handles
          inspect [selector] -a <app> [-d <depth>] [-i]   element tree (default depth 4; -i: only what you can act on)
          search <selector> -a <app> [--max <n>]      elements matching a label, AutomationId or slug   (alias: find)
          invoke <selector> -a <app>                 press a button, menu item, tab or toggle          (alias: press)
          set-value <selector> <value> -a <app>       replace the text of a text box (or a slider's value)
          get-value <selector> -a <app>               print an element's text or value                  (alias: read)
          click <selector> -a <app> | --at <x,y>      mouse click on an element or a screen point [--double] [--right] [--no-activate]
          send-keys <keys> [-a <app>] [--target <selector>] [--via post-message|send-input] [--verbatim] [--no-activate]   (alias: type)
                                                     keys: text, enter, tab, esc, win, ctrl+a, alt+f4, ... (omit -a/-w to send to foreground via send-input)
          wait-for <selector> -a <app> [--value <text>] [--contains] [--gone] [-t <ms>]   wait until it appears (default 5000 ms)

          -a, --app <app>        process name, window title or PID          -w, --window <hwnd>  a window from list-windows
          <selector>             a visible label ("Save as"), an AutomationId (stable), or a slug from inspect/search
          --type <type>, --class-name <name>, --root <selector>   narrow a selector that matches several elements
          --no-activate          don't activate the app before click or send-keys (-a/-w optional with click --at --no-activate; implicit for targetless send-keys)
        """;

    static readonly HashSet<string> Flags = ["-i", "--interactive", "--hide-disabled", "--hide-offscreen", "--contains", "--gone", "--double", "--right", "--verbatim", "--no-activate"];
    static readonly HashSet<string> Valued = ["-a", "--app", "-w", "--window", "--type", "--class-name", "--root", "-d", "--depth", "--max", "-t", "--timeout", "--value", "--at", "--target", "--via"];
    static readonly Dictionary<string, string> Aliases = new() { ["find"] = "search", ["press"] = "invoke", ["read"] = "get-value", ["type"] = "send-keys", ["keys"] = "send-keys", ["wait"] = "wait-for", ["windows"] = "list-windows" };

    // The command line as verb, positional arguments and options (aliases folded: -a and --app are both "app").
    internal sealed record Args(string Verb, List<string> Positional, Dictionary<string, string> Options)
    {
        public string? Opt(string name) => Options.GetValueOrDefault(name);
        public bool Has(string name) => Options.ContainsKey(name);
        public int Int(string name, int fallback) =>
            Opt(name) is not { } v ? fallback : int.TryParse(v, out var n) && n >= 0 ? n : throw new UsageException($"--{name} needs a number, not '{v}'");
    }

    internal static Args Parse(string[] argv)
    {
        if (argv.Length == 0 || argv[0] is "help" or "-h" or "--help" or "/?") throw new UsageException(null);
        var verb = Aliases.GetValueOrDefault(argv[0], argv[0]);
        if (verb is not ("list-windows" or "inspect" or "search" or "invoke" or "set-value" or "get-value" or "click" or "send-keys" or "wait-for"))
            throw new UsageException($"unknown command '{argv[0]}'");
        var pos = new List<string>(); var opts = new Dictionary<string, string>();
        for (int i = 1; i < argv.Length; i++)
        {
            var a = argv[i];
            if (a is "-h" or "--help") throw new UsageException(null);
            if (Flags.Contains(a)) opts[Name(a)] = "true";
            else if (Valued.Contains(a)) opts[Name(a)] = i + 1 < argv.Length ? argv[++i] : throw new UsageException($"{a} needs a value");
            else if (a.StartsWith("--") || (a.StartsWith('-') && a.Length == 2 && !char.IsDigit(a[1]))) throw new UsageException($"unknown option '{a}'");
            else pos.Add(a);
        }
        int most = verb is "set-value" ? 2 : verb is "list-windows" ? 0 : 1;
        if (pos.Count > most) throw new UsageException($"unexpected '{pos[most]}'");
        return new Args(verb, pos, opts);

        static string Name(string a) => a switch { "-a" => "app", "-w" => "window", "-i" => "interactive", "-d" => "depth", "-t" => "timeout", _ => a[2..] };
    }

    static async Task<int> Main(string[] argv)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        // Started by 'vmlab record' itself (never through 'vmlab ui', whose arguments come from VMLAB_UI_ARGS below).
        if (argv.Length > 0 && argv[0] == "__record") return await Recorder.RunAsync(argv[1..]);
        // vmlab passes the arguments as a JSON array in VMLAB_UI_ARGS, so no shell can change them on the way.
        if (argv.Length == 0 && Environment.GetEnvironmentVariable("VMLAB_UI_ARGS") is { Length: > 0 } json)
            argv = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
        try
        {
            var a = Parse(argv);
            using var services = new ServiceCollection()
                .AddLogging()
                .AddWinAppUiAutomation()
                .AddSingleton<IInputDesktopQuery>(Win32InputDesktopQuery.Instance)
                .BuildServiceProvider();
            return await new Ui(services, a).RunAsync();
        }
        catch (UsageException e) when (e.Message.Length == 0) { Console.WriteLine(Usage); return 0; }
        catch (UiAmbiguousSelectorException e) { return Fail($"{e.Message} Narrow it with --type, --root, or a slug from 'search'."); }
        catch (COMException) { return Fail("the element went away (the UI changed). Run inspect or search again."); }
        catch (Exception e) when (e is UsageException or ArgumentException or InvalidOperationException or TimeoutException) { return Fail(e.Message); }
    }

    internal static int Fail(string message) { Console.Error.WriteLine($"error: {message}"); return 1; }
}

sealed class UsageException(string? message) : Exception(message ?? "");

internal interface IInputDesktopQuery
{
    bool IsInputDesktopUnlocked();
}

sealed partial class Win32InputDesktopQuery : IInputDesktopQuery
{
    public static readonly Win32InputDesktopQuery Instance = new();

    public bool IsInputDesktopUnlocked() => IsUnlockedDesktopName(GetInputDesktopName());

    internal static bool IsUnlockedDesktopName(string? name) =>
        string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);

    static unsafe string? GetInputDesktopName()
    {
        nint desk = OpenInputDesktop(0, false, 0x0001 /* DESKTOP_READOBJECTS */);
        if (desk == 0) return null;
        try
        {
            char* buf = stackalloc char[256];
            if (!GetUserObjectInformationW(desk, 2 /* UOI_NAME */, buf, 256 * sizeof(char), out uint needed) || needed < sizeof(char))
                return null;
            var span = new ReadOnlySpan<char>(buf, Math.Min((int)(needed / sizeof(char)), 256));
            int nul = span.IndexOf('\0');
            if (nul >= 0) span = span[..nul];
            return span.ToString();
        }
        finally
        {
            CloseDesktop(desk);
        }
    }

    [LibraryImport("user32.dll")] private static partial nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint desiredAccess);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseDesktop(nint desktop);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static unsafe partial bool GetUserObjectInformationW(nint obj, int index, void* info, uint length, out uint lengthNeeded);
}

sealed partial class Ui(IServiceProvider services, Program.Args a)
{
    readonly IUiAutomation _ui = services.GetRequiredService<IUiAutomation>();
    readonly IUiSelectorParser _parser = services.GetRequiredService<IUiSelectorParser>();
    readonly IInputDesktopQuery _desktop = services.GetService<IInputDesktopQuery>() ?? Win32InputDesktopQuery.Instance;
    readonly CancellationToken _ct = CancellationToken.None;
    UiTarget _target = null!;
    string Sel => a.Positional.Count > 0 ? a.Positional[0] : $"--type {a.Opt("type")}";
    bool Targetless => a.Opt("app") is null && a.Opt("window") is null;

    internal Action<long> Activate { get; init; } = ActivateWin32;

    public async Task<int> RunAsync()
    {
        if (a.Verb == "list-windows") return ListWindows();
        if (Targetless)
        {
            if (a.Verb == "send-keys")
            {
                if (a.Opt("target") is not null)
                    throw new UsageException("send-keys --target requires -a <app> or -w <hwnd>");
                if (a.Opt("via") == "post-message")
                    throw new UsageException("send-keys --via post-message requires -a <app> or -w <hwnd>");
            }
            else if (!(a.Verb == "click" && a.Has("no-activate") && a.Opt("at") is not null))
                throw new UsageException("say which app: -a <process name, window title or PID>, or -w <hwnd> from list-windows");
            _target = new UiTarget();
        }
        else
        {
            long? hwnd = a.Opt("window") is { } w ? ParseHandle(w) : null;
            _target = await services.GetRequiredService<IUiTargetResolver>().ResolveAsync(a.Opt("app"), hwnd, _ct);
        }
        switch (a.Verb)
        {
            case "inspect": return await Inspect();
            case "search":
                {
                    int max = a.Int("max", 50);
                    var found = await _ui.SearchAsync(_target, Selector(), max + 1, _ct);
                    if (found.Length == 0) return Program.Fail($"no element matches '{Sel}'");
                    foreach (var e in found.Take(max)) Console.WriteLine(Line(e));
                    Console.WriteLine(found.Length > max ? $"(more than {max} matches; use --max)" : $"({found.Length} match{(found.Length == 1 ? "" : "es")})");
                    return 0;
                }
            case "invoke":
                {
                    var e = await FindOne();
                    var how = await _ui.InvokeAsync(_target, e, _ct);
                    Console.WriteLine($"Invoked {Label(e)} ({how})");
                    return 0;
                }
            case "set-value":
                {
                    if (a.Positional.Count < 2) throw new UsageException("usage: set-value <selector> <value> -a <app>");
                    var e = await FindOne();
                    await _ui.SetValueAsync(_target, e, a.Positional[1], _ct);
                    Console.WriteLine($"Set value on {Label(e)}");
                    return 0;
                }
            case "get-value":
                Console.WriteLine((await _ui.GetTextAsync(_target, await FindOne(), _ct) ?? "").Replace("\r", "").TrimEnd('\n'));
                return 0;
            case "click": return await Click();
            case "send-keys": return await SendKeys();
            default: return await WaitFor();
        }
    }

    UiSelector Selector(bool required = true)
    {
        var s = a.Positional.Count > 0 && a.Positional[0].Trim().Length > 0 ? _parser.Parse(a.Positional[0]) : new UiSelector();
        if (a.Opt("root") is { } root) s = s with { Root = _parser.Parse(root) };
        if (a.Opt("type") is { } type) s = s with { ControlType = type };
        if (a.Opt("class-name") is { } cls) s = s with { ClassName = cls };
        if (required && !s.IsSlug && !s.IsQuery && s.ControlType is null && s.ClassName is null)
            throw new UsageException($"{a.Verb} needs a selector: a label, an AutomationId, or a slug from inspect");
        return s;
    }

    bool Filtered => a.Has("type") || a.Has("class-name") || a.Has("root");

    async Task<UiElement> FindOne() =>
        await _ui.FindSingleElementAsync(_target, Selector(), Filtered, _ct) ?? throw new InvalidOperationException($"no element matches '{Sel}' in {_target.ProcessName}");

    async Task<int> Inspect()
    {
        string? start = a.Positional.Count > 0 || Filtered ? Label(await FindOne()) : null;
        bool interactive = a.Has("interactive");
        var all = await _ui.InspectAsync(_target, start, a.Int("depth", interactive ? 8 : 4), _ct);
        foreach (var e in all)
        {
            if (interactive && !e.IsInvokable && e.IsEditable != true) continue;
            if ((a.Has("hide-disabled") && !e.IsEnabled) || (a.Has("hide-offscreen") && e.IsOffscreen)) continue;
            Console.WriteLine(new string(' ', interactive ? 0 : 2 * (e.Depth ?? 0)) + Line(e) + (e.HasMoreChildren == true ? " ..." : ""));
        }
        Console.WriteLine($"({all.Length} elements in {_target.ProcessName}, window 0x{_target.WindowHandle:X})");
        return 0;
    }

    async Task<int> WaitFor()
    {
        var timeout = TimeSpan.FromMilliseconds(a.Int("timeout", 5000));
        var want = a.Opt("value"); bool gone = a.Has("gone"), contains = a.Has("contains");
        var sel = Selector(); var sw = Stopwatch.StartNew(); string? last = null; bool seen = false;
        while (true)
        {
            var e = await _ui.FindSingleElementAsync(_target, sel, Filtered, _ct);
            seen |= e is not null;
            if (gone ? e is null : e is not null && (want is null || Matches(last = await _ui.GetTextAsync(_target, e, _ct))))
            {
                Console.WriteLine($"{(gone ? "Gone" : $"Found {Label(e!)}")} after {sw.Elapsed.TotalSeconds:F1} s");
                return 0;
            }
            if (sw.Elapsed >= timeout)
                return Program.Fail($"timed out after {timeout.TotalSeconds:0.#} s: " + (gone ? $"'{Sel}' is still there"
                    : !seen ? $"no element matches '{Sel}'" : $"'{Sel}' has value '{last}', not {(contains ? "containing " : "")}'{want}'"));
            await Task.Delay(100, _ct);
        }

        bool Matches(string? v) => v is not null && (contains ? v.Contains(want!, StringComparison.OrdinalIgnoreCase) : string.Equals(v.Trim(), want!.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    async Task<int> Click()
    {
        var mouse = services.GetRequiredService<IMouseInput>();
        int x, y; long hwnd; string what;
        if (a.Opt("at") is { } at)
        {
            if (a.Positional.Count > 0 || Filtered) throw new UsageException("use either a selector or --at x,y");
            if (!CoordinateParser.TryParsePoint(at, out x, out y)) throw new UsageException($"--at needs screen pixels like 640,360, not '{at}'");
            hwnd = _target.WindowHandle; what = $"{x},{y}";
        }
        else
        {
            var e = await FindOne();
            if (e.Width <= 0 || e.Height <= 0) throw new InvalidOperationException($"{Label(e)} has no size on screen, so it can't be clicked; try invoke");
            (x, y) = ((int)(e.X + e.Width / 2), (int)(e.Y + e.Height / 2));
            hwnd = e.WindowHandle ?? _target.WindowHandle; what = $"{Label(e)} at {x},{y}";
        }
        bool noActivate = a.Has("no-activate");
        if (hwnd == 0 && !noActivate)
            throw new InvalidOperationException($"{_target.ProcessName} has no window to click");
        // A click goes wherever the mouse is, so bring the app in front unless it (or a popup it owns) already is, or --no-activate was asked for.
        if (!noActivate) BringToFront(hwnd);
        mouse.MoveCursor(x, y);
        await Task.Delay(50, _ct);
        EnsureFront(hwnd, noActivate);
        mouse.Click(x, y, a.Has("double"), a.Has("right"), settleMs: 0);
        Console.WriteLine($"{(a.Has("double") ? "Double-clicked" : a.Has("right") ? "Right-clicked" : "Clicked")} {what}");
        return 0;
    }

    // WinApp.UIAutomation 0.8.0 treats win/lwin/rwin only as chord modifiers, not standalone keys.
    internal static IReadOnlyList<KeyAction> ParseKeys(string keys, bool verbatim)
    {
        if (verbatim) return KeyStringParser.ParseVerbatim(keys);
        var trimmed = keys.Trim();
        if (trimmed.Equals("win", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("lwin", StringComparison.OrdinalIgnoreCase))
            return [new KeyChord([], 0x5B /* VK_LWIN */, true)];
        if (trimmed.Equals("rwin", StringComparison.OrdinalIgnoreCase))
            return [new KeyChord([], 0x5C /* VK_RWIN */, true)];
        return KeyStringParser.Parse(keys);
    }

    async Task<int> SendKeys()
    {
        var keys = a.Positional.Count > 0 && a.Positional[0].Length > 0 ? a.Positional[0] : throw new UsageException("send-keys needs keys, e.g. send-keys \"hello\" or send-keys ctrl+s");
        var actions = ParseKeys(keys, a.Has("verbatim"));
        var transport = a.Opt("via") switch
        {
            null => Targetless ? KeyTransport.SendInput : KeyTransport.PostMessage,
            "post-message" => KeyTransport.PostMessage,
            "send-input" => KeyTransport.SendInput,
            var v => throw new UsageException($"--via is post-message or send-input, not '{v}'"),
        };
        bool noActivate = a.Has("no-activate") || Targetless;
        if (noActivate && a.Opt("target") is not null)
            throw new UsageException("--no-activate can't be combined with --target");
        var query = services.GetRequiredService<ISystemUiQuery>();
        long hwnd = _target.WindowHandle;
        UiElement? target = null;
        if (a.Opt("target") is { } t)
        {
            target = await _ui.FindSingleElementAsync(_target, _parser.Parse(t), false, _ct) ?? throw new InvalidOperationException($"no element matches '{t}'");
            hwnd = target.WindowHandle ?? hwnd;
        }
        if (hwnd == 0 && !(noActivate && transport == KeyTransport.SendInput))
            throw new InvalidOperationException($"{_target.ProcessName} has no window to send keys to");
        if (!noActivate) BringToFront(hwnd);
        if (target is not null) await _ui.FocusAsync(_target, target, _ct);
        var to = hwnd;
        if (transport == KeyTransport.SendInput)
        {
            EnsureFront(hwnd, noActivate);
            // KeyboardInput re-checks ForegroundBelongsTo(to) every 16 chars; pass the active window so typing into an
            // owned popup isn't aborted mid-string, or 0 when --no-activate explicitly opts out of that guard.
            to = noActivate ? 0 : (long)query.GetForegroundWindow();
        }
        // Posted keys go to one window; a control inside it (or an owned popup) that has focus must get them itself.
        else if (query.GetFocusedWindow(hwnd) is var focused and not 0 && BelongsToWindow(query, focused, hwnd)) to = focused;
        services.GetRequiredService<IKeyboardInput>().Send(to, actions, transport);
        Console.WriteLine($"Sent {actions.Count} key action{(actions.Count == 1 ? "" : "s")} via {(transport == KeyTransport.SendInput ? "send-input" : "post-message")}");
        if (transport == KeyTransport.PostMessage && (IsXaml(query.GetWindowClassName(hwnd)) || IsXaml(query.GetWindowClassName(to))))
            Console.Error.WriteLine("note: XAML apps (WinUI, UWP) can ignore posted keys. If nothing happened, use --via send-input.");
        return 0;
    }

    // WinUI 3 ("WinUIDesktopWin32WindowClass"), UWP ("Windows.UI.Core.CoreWindow") and XAML islands, as winapp detects them.
    internal static bool IsXaml(string? cls) => cls is not null && (cls.Contains("WinUI", StringComparison.OrdinalIgnoreCase) || cls.Contains("Xaml", StringComparison.OrdinalIgnoreCase)
        || cls.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) || cls.StartsWith("Microsoft.UI.Content", StringComparison.OrdinalIgnoreCase));

    int ListWindows()
    {
        var query = services.GetRequiredService<ISystemUiQuery>();
        var app = a.Opt("app");
        var list = new List<(nint Hwnd, int Pid, string Title)>();
        if (app is null) list.AddRange(_ui.FindWindowsByTitle(""));
        else
        {
            if (int.TryParse(app, out var pid)) list.AddRange(_ui.FindWindowsByPid(pid));
            foreach (var p in Process.GetProcessesByName(app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? app[..^4] : app)) list.AddRange(_ui.FindWindowsByPid(p.Id));
            list.AddRange(_ui.FindWindowsByTitle(app));
        }
        var fg = query.GetForegroundWindow();
        int shown = 0;
        foreach (var (h, pid, title) in list.DistinctBy(w => w.Hwnd))
        {
            var (width, height) = query.GetWindowSize(h);
            if (title.Length == 0 && (width == 0 || height == 0)) continue;
            string proc; try { proc = Process.GetProcessById(pid).ProcessName; } catch { proc = "?"; }
            Console.WriteLine($"-w 0x{h:X}  {proc} (pid {pid})  \"{title}\"  {width}x{height}{(h == fg ? "  [foreground]" : "")}");
            shown++;
        }
        if (shown == 0) return Program.Fail(app is null ? "no windows on the desktop" : $"no window matches '{app}'");
        return 0;
    }

    // "Button "Greet" btn-greet-1a2b id=GreetButton value="..." @812,540 120x32 [disabled]"
    static string Line(UiElement e)
    {
        var sb = new StringBuilder(e.Type);
        if (e.Name is { Length: > 0 } n) sb.Append(" \"").Append(Short(n)).Append('"');
        sb.Append(' ').Append(Label(e));
        if (e.AutomationId is { Length: > 0 } id && id != e.Name) sb.Append(" id=").Append(id);
        if (e.Value is { Length: > 0 } v) sb.Append(" value=\"").Append(Short(v)).Append('"');
        if (e.ToggleState is { } t) sb.Append(' ').Append(t);
        if (e.ExpandState is { } x) sb.Append(' ').Append(x);
        if (e.Width > 0) sb.Append($" @{(int)e.X},{(int)e.Y} {(int)e.Width}x{(int)e.Height}");
        if (!e.IsEnabled) sb.Append(" [disabled]");
        if (e.IsOffscreen) sb.Append(" [offscreen]");
        return sb.ToString();

        static string Short(string s) { s = s.ReplaceLineEndings(" "); return s.Length > 80 ? s[..77] + "..." : s; }
    }

    static string Label(UiElement e) => e.Selector ?? e.AutomationId ?? e.Id ?? e.Name ?? e.Type;

    static long ParseHandle(string s) =>
        s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(s[2..], 16)
        : long.TryParse(s, out var h) ? h : throw new UsageException($"-w needs a window handle from list-windows, not '{s}'");

    internal static long Root(ISystemUiQuery query, long hwnd) =>
        query.GetRootWindow(hwnd) is var r and not 0 ? r : hwnd;

    // True when candidate is target itself, shares its top-level root, or is owned by it (e.g. a popup menu or flyout).
    internal static bool BelongsToWindow(ISystemUiQuery query, long candidateHwnd, long targetHwnd)
    {
        if (candidateHwnd == 0 || targetHwnd == 0) return false;
        long targetRoot = Root(query, targetHwnd);
        long candRoot = Root(query, candidateHwnd);
        if (candidateHwnd == targetHwnd || candRoot == targetRoot) return true;
        long cur = candRoot;
        for (int hop = 0; hop < 8; hop++)
        {
            long owner = query.GetWindowOwner(cur);
            if (owner == 0 || owner == cur) break;
            long ownerRoot = Root(query, owner);
            if (owner == targetHwnd || owner == targetRoot || ownerRoot == targetRoot) return true;
            cur = ownerRoot;
        }
        return false;
    }

    // Checks whether the current foreground window already belongs to the target (including owned popups/menus).
    internal static ForegroundCheck CheckForeground(ISystemUiQuery query, long targetHwnd, IInputDesktopQuery desktop)
    {
        long fg = query.GetForegroundWindow();
        if (fg == 0)
        {
            if (!desktop.IsInputDesktopUnlocked()) return ForegroundCheck.NoInteractiveDesktop;
            return targetHwnd == 0 ? ForegroundCheck.Proceed : ForegroundCheck.ForegroundNotTarget;
        }
        if (targetHwnd == 0) return ForegroundCheck.Proceed;
        return BelongsToWindow(query, fg, targetHwnd) ? ForegroundCheck.Proceed : ForegroundCheck.ForegroundNotTarget;
    }

    // Jobs in a vmlab VM run from a background process, which Windows doesn't let take the foreground until a key has
    // been pressed. Alt+F15 counts as one without opening menus.
    void BringToFront(long hwnd)
    {
        if (hwnd == 0) return;
        var query = services.GetRequiredService<ISystemUiQuery>();
        var root = Root(query, hwnd);
        if (CheckForeground(query, root, _desktop) == ForegroundCheck.Proceed) return;
        services.GetRequiredService<IKeyboardInput>().Send(0, KeyStringParser.Parse("alt+f15"), KeyTransport.SendInput);
        Activate(root);
        for (int i = 0; i < 20 && CheckForeground(query, root, _desktop) != ForegroundCheck.Proceed; i++) Thread.Sleep(25);
    }

    static void ActivateWin32(long root)
    {
        if (IsIconic((nint)root)) ShowWindow((nint)root, 9 /* SW_RESTORE */);
        SetForegroundWindow((nint)root);
    }

    void EnsureFront(long hwnd, bool noActivate)
    {
        var query = services.GetRequiredService<ISystemUiQuery>();
        var c = noActivate
            ? (_desktop.IsInputDesktopUnlocked() ? ForegroundCheck.Proceed : ForegroundCheck.NoInteractiveDesktop)
            : CheckForeground(query, hwnd, _desktop);
        if (c != ForegroundCheck.Proceed)
            throw new InvalidOperationException(c == ForegroundCheck.NoInteractiveDesktop
                ? "the desktop is locked or not signed in, so no input can be sent"
                : query.GetForegroundWindow() == 0
                    ? "couldn't bring the app to the foreground, so no input was sent"
                    : "another window is in front of the app, so the input could go to the wrong place");
    }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(nint hwnd, int cmd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsIconic(nint hwnd);
}
