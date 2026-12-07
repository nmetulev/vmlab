using System.Text.Json.Nodes;
using Xunit;
using VmlabUi;

namespace Vmlab.Tests;

public class Recording
{
    [Fact]
    public void RecorderOptionsComeFromVmlab()
    {
        var o = Recorder.Options(["10", "1280", "1", "30"], @"C:\vmlab\rec\recording.mp4");
        Assert.Equal((10, 1280, true, 30), (o.Fps, o.MaxEdge, o.Cursor, o.DurationSec));
        Assert.False(o.ClickHighlight);  // click rings need SkiaSharp, which isn't shipped
        Assert.False(o.CaptureScreen);   // RecordDesktopAsync requires it off
    }

    [Theory]
    [InlineData("15", "0", "0")]
    [InlineData("x", "0", "0", "0")]
    [InlineData("15", "0", "yes", "0")]
    public void BadRecorderArgumentsAreRefused(params string[] argv) =>
        Assert.Throws<ArgumentException>(() => Recorder.Options(argv, "x.mp4"));

    [Fact]
    public void SummarySaysHowItEnded()
    {
        var r = new JsonObject { ["seconds"] = 34.6, ["frames"] = 519, ["fps"] = 15.0, ["width"] = 1920, ["height"] = 1080, ["bytes"] = 2622506L, ["stopReason"] = "cancelled" };
        Assert.Equal(@"Saved C:\a.mp4: 34.6 s, 519 frames (15 fps), 1920x1080, 2.5 MB", Cli.RecordSummary(r, @"C:\a.mp4"));
        r["stopReason"] = "display_changed";
        Assert.EndsWith("(ended early: display_changed)", Cli.RecordSummary(r, @"C:\a.mp4"));
    }
}
