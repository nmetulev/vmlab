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
    const long MainChildHwnd = 0x1001;
    const long PopupHwnd = 0x2000;
    const long PopupChildHwnd = 0x2001;
    const long SubmenuHwnd = 0x2002;
    const long SiblingHwnd = 0x3000;
    const long OtherAppHwnd = 0x9000;
    const int AppPid = 4242;
    const int OtherPid = 9999;

    [Fact]
    public void ForegroundCheckAllowsOwnedPopupsAndRejectsUnownedSiblings()
    {
        var q = new FakeSystemUiQuery
        {
            Roots = { [MainChildHwnd] = MainHwnd, [PopupChildHwnd] = PopupHwnd },
            Owners = { [PopupHwnd] = MainHwnd, [SubmenuHwnd] = PopupHwnd },
            Pids = { [MainHwnd] = AppPid, [PopupHwnd] = AppPid, [SubmenuHwnd] = AppPid, [SiblingHwnd] = AppPid, [OtherAppHwnd] = OtherPid },
        };

        // Locked desktop (Winlogon or inaccessible input desktop) always reports NoInteractiveDesktop.
        q.Foreground = 0;
        q.InputDesktopName = "Winlogon";
        Assert.Equal(ForegroundCheck.NoInteractiveDesktop, UiRunner.CheckForeground(q, MainHwnd, q));
        Assert.Equal(ForegroundCheck.NoInteractiveDesktop, UiRunner.CheckForeground(q, 0, q));
        q.InputDesktopName = null;
        Assert.Equal(ForegroundCheck.NoInteractiveDesktop, UiRunner.CheckForeground(q, MainHwnd, q));

        // Unlocked desktop with no foreground window yet: Proceed when targetless, ForegroundNotTarget when targeted.
        q.InputDesktopName = "Default";
        Assert.Equal(ForegroundCheck.Proceed, UiRunner.CheckForeground(q, 0, q));
        Assert.Equal(ForegroundCheck.ForegroundNotTarget, UiRunner.CheckForeground(q, MainHwnd, q));

        // Direct target, child control, owned popup, popup child, and nested submenu all pass.
        foreach (var fg in new[] { MainHwnd, MainChildHwnd, PopupHwnd, PopupChildHwnd, SubmenuHwnd })
        {
            q.Foreground = fg;
            Assert.Equal(ForegroundCheck.Proceed, UiRunner.CheckForeground(q, MainHwnd, q));
        }

        // Unowned sibling window of the same process (e.g. a second Notepad window) is NOT accepted.
        q.Foreground = SiblingHwnd;
        Assert.Equal(ForegroundCheck.ForegroundNotTarget, UiRunner.CheckForeground(q, MainHwnd, q));

        // Unrelated app window never passes.
        q.Foreground = OtherAppHwnd;
        Assert.Equal(ForegroundCheck.ForegroundNotTarget, UiRunner.CheckForeground(q, MainHwnd, q));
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
        Assert.Equal(ForegroundCheck.ForegroundNotTarget, UiRunner.CheckForeground(q, MainHwnd, q));
    }

    [Theory]
    [InlineData("Default", true)]
    [InlineData("default", true)]
    [InlineData("DEFAULT", true)]
    [InlineData("Winlogon", false)]
    [InlineData("Screen-saver", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void DesktopNameClassificationIdentifiesUnlockedDefaultDesktop(string? desktopName, bool expectedUnlocked) =>
        Assert.Equal(expectedUnlocked, VmlabUi.Win32InputDesktopQuery.IsUnlockedDesktopName(desktopName));

    [Fact]
    public async Task ClickAtSkipsActivationWhenOwnedPopupIsForeground()
    {
        var q = new FakeSystemUiQuery
        {
            Foreground = PopupHwnd,
            Owners = { [PopupHwnd] = MainHwnd },
            Pids = { [MainHwnd] = AppPid, [PopupHwnd] = AppPid },
        };
        var mouse = new FakeMouseInput();
        var keys = new FakeKeyboardInput();
        var activated = new List<long>();
        using var sp = BuildServices(q, mouse, keys, new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = MainHwnd });

        // Owned popup already foreground: no Alt+F15 unlock or window activation, click lands directly.
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "250,180", "-a", "MyApp"])) { Activate = activated.Add }.RunAsync());
        Assert.Empty(activated);
        Assert.Empty(keys.Sent);
        Assert.Equal([(250, 180)], mouse.Clicks);
    }

    [Fact]
    public async Task UnownedSameProcessSiblingTriggersActivationAndFailsIfBlocked()
    {
        // Regression test (H2): two unowned windows in the same process (MainHwnd targeted, SiblingHwnd foreground).
        var q = new FakeSystemUiQuery
        {
            Foreground = SiblingHwnd,
            Pids = { [MainHwnd] = AppPid, [SiblingHwnd] = AppPid },
        };
        var mouse = new FakeMouseInput();
        var keys = new FakeKeyboardInput();
        var activated = new List<long>();
        void ActivateAndFocus(long h) { activated.Add(h); q.Foreground = h; }
        using var sp = BuildServices(q, mouse, keys, new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = MainHwnd });

        // send-keys --via send-input activates MainHwnd instead of typing into SiblingHwnd.
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "text=hello", "-a", "DocA", "--via", "send-input"])) { Activate = ActivateAndFocus }.RunAsync());
        Assert.Equal([MainHwnd], activated);
        Assert.Equal(MainHwnd, keys.Sent[^1].Hwnd);

        // send-keys (post-message) also activates MainHwnd when SiblingHwnd is foreground.
        q.Foreground = SiblingHwnd;
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "text=world", "-a", "DocA"])) { Activate = ActivateAndFocus }.RunAsync());
        Assert.Equal([MainHwnd, MainHwnd], activated);

        // click --at with -a also activates MainHwnd when SiblingHwnd is foreground.
        q.Foreground = SiblingHwnd;
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "120,140", "-a", "DocA"])) { Activate = ActivateAndFocus }.RunAsync());
        Assert.Equal([MainHwnd, MainHwnd, MainHwnd], activated);

        // If activation fails (e.g. explicit -w target cannot take foreground), EnsureFront refuses to inject.
        q.Foreground = SiblingHwnd;
        var err = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UiRunner(sp, UiProgram.Parse(["click", "--at", "120,140", "-w", $"0x{MainHwnd:X}"])) { Activate = _ => { } }.RunAsync());
        Assert.Contains("another window is in front", err.Message);
    }

    [Fact]
    public async Task NoActivateSkipsActivationEvenForOtherProcessForeground()
    {
        var q = new FakeSystemUiQuery { Foreground = OtherAppHwnd, Pids = { [MainHwnd] = AppPid, [OtherAppHwnd] = OtherPid } };
        var mouse = new FakeMouseInput();
        var keys = new FakeKeyboardInput();
        var activated = new List<long>();
        using var sp = BuildServices(q, mouse, keys, new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = MainHwnd });

        // Works with -a <app> and without -a <app>.
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "100,200", "-a", "MyApp", "--no-activate"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "110,210", "--no-activate"])) { Activate = activated.Add }.RunAsync());
        Assert.Empty(activated);
        Assert.Empty(keys.Sent);
        Assert.Equal([(100, 200), (110, 210)], mouse.Clicks);

        // Works when the desktop is unlocked even if no window currently has foreground focus (issue #73).
        q.Foreground = 0;
        q.InputDesktopName = "Default";
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "120,220", "--no-activate"])) { Activate = activated.Add }.RunAsync());
        Assert.Empty(activated);
        Assert.Equal([(100, 200), (110, 210), (120, 220)], mouse.Clicks);

        // Fails cleanly when the desktop is locked (Winlogon, Screen-saver, or inaccessible input desktop),
        // even if GetForegroundWindow returns a non-zero handle.
        foreach (var fg in new long[] { 0, OtherAppHwnd })
        {
            q.Foreground = fg;
            foreach (var lockedDesktop in new string?[] { "Winlogon", "Screen-saver", null })
            {
                q.InputDesktopName = lockedDesktop;
                var err = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    new UiRunner(sp, UiProgram.Parse(["click", "--at", "100,200", "--no-activate"])) { Activate = activated.Add }.RunAsync());
                Assert.Contains("locked", err.Message);
            }
        }
    }

    [Fact]
    public async Task SendKeysPassesPopupOrZeroHwndForSendInputAndHandlesPostMessageFocus()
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
        var activated = new List<long>();
        using var sp = BuildServices(q, mouse, keys, new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = MainHwnd });

        // Regression test (H1): >16-char send-input into an owned popup passes PopupHwnd (the active foreground
        // window), not MainHwnd, so KeyboardInput's 16-char chunk foreground re-check does not abort mid-string.
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "text=12345678901234567890", "-a", "MyApp", "--via", "send-input"])) { Activate = activated.Add }.RunAsync());
        Assert.Empty(activated);
        Assert.Single(keys.Sent);
        Assert.Equal(PopupHwnd, keys.Sent[0].Hwnd);
        Assert.Equal(KeyTransport.SendInput, keys.Sent[0].Transport);

        // Regression test (H1): -a MyApp --via send-input --no-activate passes hwnd=0 so >16-char typing into an
        // external popup is not aborted by KeyboardInput's per-chunk ForegroundBelongsTo(mainHwnd) check.
        q.Foreground = OtherAppHwnd;
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "text=12345678901234567890", "-a", "MyApp", "--via", "send-input", "--no-activate"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(2, keys.Sent.Count);
        Assert.Equal(0, keys.Sent[1].Hwnd);
        Assert.Equal(KeyTransport.SendInput, keys.Sent[1].Transport);

        // Targetless send-input with --no-activate also passes hwnd=0.
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "esc", "--via", "send-input", "--no-activate"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(3, keys.Sent.Count);
        Assert.Equal(0, keys.Sent[2].Hwnd);

        // post-message routes to the focused owned popup without activating main window.
        q.Foreground = PopupHwnd;
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "enter", "-a", "MyApp"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(4, keys.Sent.Count);
        Assert.Equal(PopupHwnd, keys.Sent[3].Hwnd);
        Assert.Equal(KeyTransport.PostMessage, keys.Sent[3].Transport);

        // post-message ignores a focused window that doesn't belong to target, falling back to MainHwnd.
        q.Foreground = MainHwnd;
        q.Focused[MainHwnd] = OtherAppHwnd;
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "enter", "-a", "MyApp"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(5, keys.Sent.Count);
        Assert.Equal(MainHwnd, keys.Sent[4].Hwnd);
        Assert.Empty(activated);
    }

    [Fact]
    public async Task TargetlessSendKeysDefaultsToSendInputNoActivate()
    {
        var q = new FakeSystemUiQuery { Foreground = OtherAppHwnd, Pids = { [MainHwnd] = AppPid, [OtherAppHwnd] = OtherPid } };
        var mouse = new FakeMouseInput();
        var keys = new FakeKeyboardInput();
        var activated = new List<long>();
        using var sp = BuildServices(q, mouse, keys, new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = MainHwnd });

        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "win"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "lwin"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "rwin"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "win", "--verbatim"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "text=win"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "win+r", "--no-activate"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "alt+tab", "--via", "send-input"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["type", "esc"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["keys", "tab"])) { Activate = activated.Add }.RunAsync());
        Assert.Empty(activated);
        Assert.Equal(9, keys.Sent.Count);
        Assert.All(keys.Sent, s =>
        {
            Assert.Equal(0, s.Hwnd);
            Assert.Equal(KeyTransport.SendInput, s.Transport);
        });
        // Regression test (H1): bare win/lwin/rwin emit Windows virtual keys, while --verbatim and text=win emit literal text.
        var winChord = Assert.IsType<KeyChord>(Assert.Single(keys.Sent[0].Actions));
        Assert.Empty(winChord.Modifiers);
        Assert.Equal((ushort)0x5B, winChord.Vk);
        Assert.True(winChord.Extended);
        var lwinChord = Assert.IsType<KeyChord>(Assert.Single(keys.Sent[1].Actions));
        Assert.Equal((ushort)0x5B, lwinChord.Vk);
        Assert.True(lwinChord.Extended);
        var rwinChord = Assert.IsType<KeyChord>(Assert.Single(keys.Sent[2].Actions));
        Assert.Equal((ushort)0x5C, rwinChord.Vk);
        Assert.True(rwinChord.Extended);
        Assert.Equal("win", Assert.IsType<TextInput>(Assert.Single(keys.Sent[3].Actions)).Text);
        Assert.Equal("win", Assert.IsType<TextInput>(Assert.Single(keys.Sent[4].Actions)).Text);
        var winR = Assert.IsType<KeyChord>(Assert.Single(keys.Sent[5].Actions));
        Assert.Equal([(ushort)0x5B], winR.Modifiers);
        Assert.Equal((ushort)0x52, winR.Vk);

        // Explicit -w <hwnd> (without -a) is targeted: activates the window and defaults to PostMessage.
        void ActivateAndFocus(long h) { activated.Add(h); q.Foreground = h; }
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "enter", "-w", $"0x{MainHwnd:X}"])) { Activate = ActivateAndFocus }.RunAsync());
        Assert.Equal([MainHwnd], activated);
        Assert.Equal(MainHwnd, keys.Sent[^1].Hwnd);
        Assert.Equal(KeyTransport.PostMessage, keys.Sent[^1].Transport);

        // Works on an unlocked desktop when no window has foreground focus yet (issue #73).
        q.Foreground = 0;
        q.InputDesktopName = "Default";
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "win"])) { Activate = activated.Add }.RunAsync());
        Assert.Equal([MainHwnd], activated);
        Assert.Equal(0, keys.Sent[^1].Hwnd);
        Assert.Equal(KeyTransport.SendInput, keys.Sent[^1].Transport);

        // Targeted send-input with fg == 0 on an unlocked desktop activates the target (and does not report "locked" if activation fails).
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "text=hi", "-a", "MyApp", "--via", "send-input"])) { Activate = ActivateAndFocus }.RunAsync());
        Assert.Equal([MainHwnd, MainHwnd], activated);
        Assert.Equal(MainHwnd, keys.Sent[^1].Hwnd);

        q.Foreground = 0;
        var blockedErr = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UiRunner(sp, UiProgram.Parse(["send-keys", "text=hi", "-a", "MyApp", "--via", "send-input"])) { Activate = _ => { } }.RunAsync());
        Assert.Contains("couldn't bring the app to the foreground", blockedErr.Message);

        // Still fails cleanly when the desktop is locked (Winlogon or inaccessible input desktop),
        // regardless of whether GetForegroundWindow reports 0 or a non-zero handle.
        foreach (var fg in new long[] { 0, OtherAppHwnd })
        {
            foreach (var lockedDesktop in new string?[] { "Winlogon", null })
            {
                q.Foreground = fg;
                q.InputDesktopName = lockedDesktop;
                var err = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    new UiRunner(sp, UiProgram.Parse(["send-keys", "win"])) { Activate = activated.Add }.RunAsync());
                Assert.Contains("locked", err.Message);
            }
        }
    }

    [Fact]
    public async Task TargetedClickAndSendInputHandleZeroForegroundOnUnlockedAndLockedDesktops()
    {
        var q = new FakeSystemUiQuery { Foreground = 0, InputDesktopName = "Default", Pids = { [MainHwnd] = AppPid } };
        var mouse = new FakeMouseInput();
        var keys = new FakeKeyboardInput();
        var activated = new List<long>();
        void ActivateAndFocus(long h) { activated.Add(h); q.Foreground = h; }
        using var sp = BuildServices(q, mouse, keys, new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = MainHwnd });

        // Unlocked desktop with fg == 0: targeted click activates the target and clicks.
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "150,250", "-a", "MyApp"])) { Activate = ActivateAndFocus }.RunAsync());
        Assert.Equal([MainHwnd], activated);
        Assert.Equal([(150, 250)], mouse.Clicks);

        // Unlocked desktop with fg == 0 when activation fails: targeted click reports activation failure, not locked.
        q.Foreground = 0;
        var clickFail = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UiRunner(sp, UiProgram.Parse(["click", "--at", "150,250", "-a", "MyApp"])) { Activate = _ => { } }.RunAsync());
        Assert.Contains("couldn't bring the app to the foreground", clickFail.Message);
        Assert.Single(mouse.Clicks);

        // Unlocked desktop with fg == 0: targeted send-input activates the target and sends keys.
        q.Foreground = 0;
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["send-keys", "text=hi", "-a", "MyApp", "--via", "send-input"])) { Activate = ActivateAndFocus }.RunAsync());
        Assert.Equal([MainHwnd, MainHwnd], activated);
        Assert.Equal(MainHwnd, keys.Sent[^1].Hwnd);
        Assert.Equal(KeyTransport.SendInput, keys.Sent[^1].Transport);

        // Locked desktop with fg == 0: both targeted click and targeted send-input fail with "locked".
        foreach (var lockedDesktop in new string?[] { "Winlogon", null })
        {
            q.Foreground = 0;
            q.InputDesktopName = lockedDesktop;
            var clickLocked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new UiRunner(sp, UiProgram.Parse(["click", "--at", "150,250", "-a", "MyApp"])) { Activate = _ => { } }.RunAsync());
            Assert.Contains("locked", clickLocked.Message);

            var keysLocked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new UiRunner(sp, UiProgram.Parse(["send-keys", "text=hi", "-a", "MyApp", "--via", "send-input"])) { Activate = _ => { } }.RunAsync());
            Assert.Contains("locked", keysLocked.Message);
        }
        Assert.Single(mouse.Clicks);
    }

    [Theory]
    [InlineData("click", "--at", "100,200")]
    [InlineData("click", "Save", "--no-activate")]
    [InlineData("send-keys")]
    [InlineData("send-keys", "win", "--via", "bogus")]
    [InlineData("send-keys", "win", "--via", "post-message")]
    [InlineData("send-keys", "win", "--via", "post-message", "--no-activate")]
    [InlineData("send-keys", "hi", "--target", "Box")]
    [InlineData("send-keys", "down", "--via", "send-input", "--target", "Edit", "--no-activate")]
    [InlineData("send-keys", "down", "-a", "MyApp", "--target", "Edit", "--no-activate")]
    [InlineData("invoke", "Ok")]
    [InlineData("invoke", "Save", "--no-activate")]
    public async Task DisallowedNoActivateAndTargetlessCombinationsFail(params string[] argv)
    {
        var q = new FakeSystemUiQuery { Foreground = MainHwnd };
        using var sp = BuildServices(q, new FakeMouseInput(), new FakeKeyboardInput(), new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = MainHwnd });
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => new UiRunner(sp, UiProgram.Parse(argv)).RunAsync());
        Assert.Equal("UsageException", ex.GetType().Name);
        if (argv.Contains("post-message"))
            Assert.Contains("post-message", ex.Message);
        if (argv.Contains("bogus"))
            Assert.Contains("--via", ex.Message);
        if (argv.Contains("--target") && !argv.Contains("-a"))
            Assert.Contains("--target", ex.Message);
    }

    [Fact]
    public async Task SendKeysWithoutWindowHandleFailsUnlessNoActivateSendInput()
    {
        var q = new FakeSystemUiQuery { Foreground = OtherAppHwnd };
        using var sp = BuildServices(q, new FakeMouseInput(), new FakeKeyboardInput(), new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = 0 });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UiRunner(sp, UiProgram.Parse(["send-keys", "enter", "-a", "MyApp"])).RunAsync());
        Assert.Contains("no window", ex.Message);
    }

    [Fact]
    public async Task ClickWithoutWindowHandleFailsUnlessNoActivate()
    {
        var q = new FakeSystemUiQuery { InputDesktopName = "Default" };
        var mouse = new FakeMouseInput();
        using var sp = BuildServices(q, mouse, new FakeKeyboardInput(), new UiTarget { ProcessId = AppPid, ProcessName = "MyApp", WindowHandle = 0 });

        foreach (var fg in new long[] { 0, OtherAppHwnd })
        {
            q.Foreground = fg;
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new UiRunner(sp, UiProgram.Parse(["click", "--at", "100,200", "-a", "MyApp"])).RunAsync());
            Assert.Contains("no window", ex.Message);
        }
        Assert.Empty(mouse.Moves);
        Assert.Empty(mouse.Clicks);

        // With --no-activate, click --at still works even when the target process has no window handle.
        q.Foreground = 0;
        Assert.Equal(0, await new UiRunner(sp, UiProgram.Parse(["click", "--at", "100,200", "-a", "MyApp", "--no-activate"])).RunAsync());
        Assert.Equal([(100, 200)], mouse.Moves);
        Assert.Equal([(100, 200)], mouse.Clicks);
    }

    static ServiceProvider BuildServices(FakeSystemUiQuery q, FakeMouseInput mouse, FakeKeyboardInput keys, UiTarget target)
    {
        var sc = new ServiceCollection().AddLogging().AddWinAppUiAutomation();
        sc.AddSingleton<ISystemUiQuery>(q);
        sc.AddSingleton<VmlabUi.IInputDesktopQuery>(q);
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
        public List<(int X, int Y)> Moves { get; } = [];
        public List<(int X, int Y)> Clicks { get; } = [];
        public void Hover(int x, int y) { }
        public void MoveCursor(int x, int y) => Moves.Add((x, y));
        public void Click(int x, int y, bool doubleClick, bool rightClick, int settleMs) => Clicks.Add((x, y));
        public void Drag(int x1, int y1, int x2, int y2, bool rightButton, int steps, int durationMs, int settleMs) { }
        public void ScrollWheel(int x, int y, int delta, int settleMs) { }
        public void ScrollWheelHorizontal(int x, int y, int delta, int settleMs) { }
    }

    sealed class FakeKeyboardInput : IKeyboardInput
    {
        public List<(long Hwnd, KeyTransport Transport, int Count, IReadOnlyList<KeyAction> Actions)> Sent { get; } = [];
        public void Send(long hwnd, IReadOnlyList<KeyAction> actions, KeyTransport transport) => Sent.Add((hwnd, transport, actions.Count, actions));
    }

    sealed class FakeSystemUiQuery : ISystemUiQuery, VmlabUi.IInputDesktopQuery
    {
        public long Foreground { get; set; }
        public string? InputDesktopName { get; set; } = "Default";
        public Dictionary<long, long> Roots { get; } = [];
        public Dictionary<long, long> Owners { get; } = [];
        public Dictionary<long, uint> Pids { get; } = [];
        public Dictionary<long, long> Focused { get; } = [];

        public bool IsInputDesktopUnlocked() => VmlabUi.Win32InputDesktopQuery.IsUnlockedDesktopName(InputDesktopName);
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
