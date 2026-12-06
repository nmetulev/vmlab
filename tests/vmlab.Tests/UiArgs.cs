using Xunit;
using UiProgram = VmlabUi.Program;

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
