using Microsoft.Extensions.DependencyInjection;
using Microsoft.Windows.SDK.BuildTools.WinApp.UIAutomation;
using Xunit;
using UiProgram = VmlabUi.Program;
using UiRunner = VmlabUi.Ui;

namespace Vmlab.Tests;

public class UiArgs
{
    [Fact]
    public void WinappStyleCommandLinesParse()
    {
        var a = UiProgram.Parse(["set-value", "NameBox", "Ada \"the\" 'great'", "-a", "MyApp", "--type", "Edit"]);
        Assert.Equal("set-value", a.Verb);
        Assert.Equal(["NameBox", "Ada \"the\" 'great'"], a.Positional);
        Assert.Equal("MyApp", a.Opt("app"));
        Assert.Equal("Edit", a.Opt("type"));

        var w = UiProgram.Parse(["wait", "Result", "--value", "Hello, Ada!", "--contains", "-t", "8000", "-w", "0x1B0A8E"]);
        Assert.Equal("wait-for", w.Verb);
        Assert.True(w.Has("contains"));
        Assert.Equal(8000, w.Int("timeout", 5000));
        Assert.Equal("0x1B0A8E", w.Opt("window"));

        Assert.Equal("search", UiProgram.Parse(["find", "Save", "-a", "notepad"]).Verb);
        Assert.Equal("send-keys", UiProgram.Parse(["type", "ctrl+s", "-a", "notepad"]).Verb);
        Assert.Equal(["-5"], UiProgram.Parse(["set-value", "Slider", "-5", "-a", "x"]).Positional.Skip(1));

        var click = UiProgram.Parse(["click", "--at", "120,340", "-a", "MyApp", "--no-activate"]);
        Assert.Equal("click", click.Verb);
        Assert.Equal("120,340", click.Opt("at"));
        Assert.True(click.Has("no-activate"));

        var keys = UiProgram.Parse(["send-keys", "down", "--via", "send-input", "--no-activate"]);
        Assert.Equal("send-keys", keys.Verb);
        Assert.True(keys.Has("no-activate"));
    }

    [Theory]
    [InlineData("dance")]
    [InlineData("invoke", "Save", "--bogus")]
    [InlineData("invoke", "Save", "-a")]
    [InlineData("invoke", "Save", "Cancel")]
    [InlineData("list-windows", "extra")]
    public void MistakesAreReported(params string[] argv) => Assert.ThrowsAny<Exception>(() => UiProgram.Parse(argv));

    [Fact]
    public void WaitForTimeLengthensTheJob()
    {
        Assert.Equal(60, Cli.UiTimeout(["invoke", "Save"]));
        Assert.Equal(180, Cli.UiTimeout(["wait-for", "Done", "-t", "120000"]));
    }
}

public class UiPopupActivation
{
    const long MainHwnd = 0x1000;
    const long PopupHwnd = 0x2000;
    const long SubmenuHwnd = 0x2001;
    const long OverlayHwnd = 0x3000;
    const long OtherAppHwnd = 0x9000;
    const int AppPid = 4242;
    const int OtherPid = 9999;

    [Fact]
    public void ForegroundCheckAllowsOwnedPopupsAndMenus()
    {
        var q = new FakeSystemUiQuery
        {
            Owners = { [PopupHwnd] = MainHwnd, [SubmenuHwnd] = PopupHwnd },
            Pids = { [MainHwnd] = AppPid, [PopupHwnd] = AppPid, [SubmenuHwnd] = AppPid, [OverlayHwnd] = AppPid, [OtherAppHwnd] = OtherPid },
        };

        // Locked desktop always reports NoInteractiveDesktop.
        q.Foreground = 0;
        Assert.Equal(ForegroundCheck.NoInteractiveDesktop, UiRunner.CheckForeground(q, MainHwnd, AppPid, allowSameProcess: true));

        // Direct target, owned popup, and nested submenu all pass even when allowSameProcess is false.
        foreach (var fg in new[] { MainHwnd, PopupHwnd, SubmenuHwnd })
        {
            q.Foreground = fg;
            Assert.Equal(ForegroundCheck.Proceed, UiRunner.CheckForeground(q, MainHwnd, AppPid, allowSameProcess: false));
        }

        // Unowned same-process window (e.g. floating overlay toolbar) passes for app-level targeting, not explicit -w.
        q.Foreground = OverlayHwnd;
        Assert.Equal(ForegroundCheck.Proceed, UiRunner.CheckForeground(q, MainHwnd, AppPid, allowSameProcess: true));
        Assert.Equal(ForegroundCheck.ForegroundNotTarget, UiRunner.CheckForeground(q, MainHwnd, AppPid, allowSameProcess: false));

        // Unrelated app window never passes.
        q.Foreground = OtherAppHwnd;
        Assert.Equal(ForegroundCheck.ForegroundNotTarget, UiRunner.CheckForeground(q, MainHwnd, AppPid, allowSameProcess: true));
    }

    [Fact]
    public void OwnerCycleTerminatesSafely()
    {
        var q = new FakeSystemUiQuery
        {
            Foreground = 0x5000,
            Owners = { [0x5000] = 0x5001, [0x5001] = 0x5000 },
        };
        Assert.False(UiRunner.BelongsToWindow(q, 0x5000, MainHwnd));
        Assert.Equal(ForegroundCheck.ForegroundNotTarget, UiRunner.CheckForeground(q, MainHwnd, AppPid, allowSameProcess: false));
    }

    [Fact]
    public async Task ClickAtSkipsActivationWhenOwnedPopupOrOverlayIsForeground()
    {
        var q = new FakeSystemUiQuery
        {
            Foreground = PopupHwnd,
            Owners = { [PopupHwnd] = MainHwnd },
            Pids = { [MainHwnd] = AppPid, [PopupHwnd] = AppPid, [OverlayHwnd] = AppPid },
        };
        var mouse = new FakeMouseInput();
        var keys = new FakeKeyboardInput();
        using var sp = BuildServices(q, mouse, keys, new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = MainHwnd });

        // Owned popup already foreground: no Alt+F15 unlock, click lands directly.
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "250,180", "-a", "MyApp"])).RunAsync());
        Assert.Empty(keys.Sent);
        Assert.Equal([(250, 180)], mouse.Clicks);

        // Unowned same-process overlay toolbar foreground: also skips activation for -a MyApp click --at.
        q.Foreground = OverlayHwnd;
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "260,220", "-a", "MyApp"])).RunAsync());
        Assert.Empty(keys.Sent);
        Assert.Equal([(250, 180), (260, 220)], mouse.Clicks);
    }

    [Fact]
    public async Task NoActivateSkipsActivationEvenForOtherProcessForeground()
    {
        var q = new FakeSystemUiQuery { Foreground = OtherAppHwnd, Pids = { [MainHwnd] = AppPid, [OtherAppHwnd] = OtherPid } };
        var mouse = new FakeMouseInput();
        var keys = new FakeKeyboardInput();
        using var sp = BuildServices(q, mouse, keys, new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = MainHwnd });

        // Works with -a <app> and without -a <app>.
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "100,200", "-a", "MyApp", "--no-activate"])).RunAsync());
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "110,210", "--no-activate"])).RunAsync());
        Assert.Empty(keys.Sent);
        Assert.Equal([(100, 200), (110, 210)], mouse.Clicks);

        // Still fails cleanly when the desktop is locked (no foreground window).
        q.Foreground = 0;
        var err = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UiRunner(sp, UiProgram.Parse(["click", "--at", "100,200", "--no-activate"])).RunAsync());
        Assert.Contains("locked", err.Message);
    }

    [Fact]
    public async Task SendKeysPreservesOpenPopupAndSupportsNoActivate()
    {
        var q = new FakeSystemUiQuery
        {
            Foreground = PopupHwnd,
            Owners = { [PopupHwnd] = MainHwnd },
            Pids = { [MainHwnd] = AppPid, [PopupHwnd] = AppPid, [OtherAppHwnd] = OtherPid },
            Focused = { [MainHwnd] = PopupHwnd },
        };
        var mouse = new FakeMouseInput();
        var keys = new FakeKeyboardInput();
        using var sp = BuildServices(q, mouse, keys, new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = MainHwnd });

        // send-input with owned popup foreground skips Alt+F15 and sends keys.
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "down", "-a", "MyApp", "--via", "send-input"])).RunAsync());
        Assert.Single(keys.Sent);
        Assert.Equal(KeyTransport.SendInput, keys.Sent[0].Transport);

        // post-message routes to the focused owned popup without activating main window.
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "enter", "-a", "MyApp"])).RunAsync());
        Assert.Equal(2, keys.Sent.Count);
        Assert.Equal(PopupHwnd, keys.Sent[1].Hwnd);
        Assert.Equal(KeyTransport.PostMessage, keys.Sent[1].Transport);

        // --no-activate allows send-input even when another process holds foreground and without -a.
        q.Foreground = OtherAppHwnd;
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "esc", "--via", "send-input", "--no-activate"])).RunAsync());
        Assert.Equal(3, keys.Sent.Count);
        Assert.Equal(0, keys.Sent[2].Hwnd);
    }

    static ServiceProvider BuildServices(FakeSystemUiQuery q, FakeMouseInput mouse, FakeKeyboardInput keys, UiTarget target)
    {
        var sc = new ServiceCollection().AddLogging().AddWinAppUiAutomation();
        sc.AddSingleton<ISystemUiQuery>(q);
        sc.AddSingleton<IMouseInput>(mouse);
        sc.AddSingleton<IKeyboardInput>(keys);
        sc.AddSingleton<IUiTargetResolver>(new FakeTargetResolver(target));
        return sc.BuildServiceProvider();
    }

    sealed class FakeTargetResolver(UiTarget target) : IUiTargetResolver
    {
        public Task<UiTarget> ResolveAsync(string? app, long? windowHandle, CancellationToken ct) =>
            Task.FromResult(windowHandle is { } h ? new UiTarget { ProcessId = target.ProcessId, ProcessName = target.ProcessName, WindowHandle = h, IsExplicitWindow = true } : target);
        public Task<UiTarget> ResolveProcessAsync(string app, CancellationToken ct) => Task.FromResult(target);
    }

    sealed class FakeMouseInput : IMouseInput
    {
        public List<(int X, int Y)> Clicks { get; } = [];
        public void Hover(int x, int y) { }
        public void MoveCursor(int x, int y) { }
        public void Click(int x, int y, bool doubleClick, bool rightClick, int settleMs) => Clicks.Add((x, y));
        public void Drag(int x1, int y1, int x2, int y2, bool rightButton, int steps, int durationMs, int settleMs) { }
        public void ScrollWheel(int x, int y, int delta, int settleMs) { }
        public void ScrollWheelHorizontal(int x, int y, int delta, int settleMs) { }
    }

    sealed class FakeKeyboardInput : IKeyboardInput
    {
        public List<(long Hwnd, KeyTransport Transport, int Count)> Sent { get; } = [];
        public void Send(long hwnd, IReadOnlyList<KeyAction> actions, KeyTransport transport) => Sent.Add((hwnd, transport, actions.Count));
    }

    sealed class FakeSystemUiQuery : ISystemUiQuery
    {
        public long Foreground { get; set; }
        public Dictionary<long, long> Roots { get; } = [];
        public Dictionary<long, long> Owners { get; } = [];
        public Dictionary<long, uint> Pids { get; } = [];
        public Dictionary<long, long> Focused { get; } = [];

        public UiProcessInfo? GetProcessById(int pid) => null;
        public IReadOnlyList<UiProcessInfo> GetProcessesByName(string name) => [];
        public IReadOnlyList<UiProcessInfo> GetProcessesMatching(string substring) => [];
        public nint GetForegroundWindow() => (nint)Foreground;
        public uint GetProcessIdForWindow(long hwnd) => Pids.GetValueOrDefault(hwnd);
        public string? GetWindowText(long hwnd) => null;
        public string? GetWindowClassName(long hwnd) => null;
        public long GetFocusedWindow(long hwnd) => Focused.GetValueOrDefault(hwnd);
        public (int Width, int Height) GetWindowSize(long hwnd) => (800, 600);
        public nint GetWindowOwner(long hwnd) => (nint)Owners.GetValueOrDefault(hwnd);
        public long GetRootWindow(long hwnd) => Roots.GetValueOrDefault(hwnd, hwnd);
        public IReadOnlyList<long> FindHostedAppFrames(int pid) => [];
    }
}
