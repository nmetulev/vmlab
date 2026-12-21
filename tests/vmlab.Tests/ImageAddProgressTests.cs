using Xunit;

namespace Vmlab.Tests;

public class ImageAddProgressTests
{
    [Fact]
    public void PercentageAndEtaDescribeOnlyTheDownload()
    {
        var elapsed = TimeSpan.FromSeconds(30);
        Assert.Equal("ISO download 25%  60.0/240.0 MiB  2.0 MiB/s  ETA 01:30",
            Eval.FormatDownload(60L << 20, 240L << 20, elapsed));
        Assert.Equal("ISO download 60.0 MiB  2.0 MiB/s", Eval.FormatDownload(60L << 20, 0, elapsed));
        Assert.Equal("ISO download 100%  60.0/60.0 MiB  2.0 MiB/s",
            Eval.FormatDownload(60L << 20, 60L << 20, elapsed));
    }

    [Fact]
    public async Task InteractiveUpdatesStayOnOneLineAndFinishBeforeTheNextStep()
    {
        using var output = new StringWriter();
        using var progress = new ImageAddProgress(output, () => 80);
        using var stream = new StringReader("""
            {"progress":"ISO download 25%  60.0/240.0 MiB  2.0 MiB/s  ETA 01:30"}
            {"progress":"ISO download 100%  240.0/240.0 MiB  2.0 MiB/s"}
            {"progress":"Checking the ISO"}
            {"ok":true}
            """);
        var result = await Client.ReadResponseAsync(stream, TimeSpan.FromSeconds(5), progress.Report, true);
        Assert.True(result["ok"]!.GetValue<bool>());
        var lines = output.ToString().Split(Environment.NewLine);
        Assert.Contains("\r[", lines[0]);
        Assert.Contains("25%", lines[0]);
        Assert.EndsWith("ISO download 100%  240.0/240.0 MiB  2.0 MiB/s", lines[0]);
        Assert.Equal("Checking the ISO", lines[1]);
    }

    [Fact]
    public async Task QuietBuildShowsElapsedTimeAndClearsTheLineOnExit()
    {
        using var output = new StringWriter();
        var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var progress = new ImageAddProgress(output, () => { tick.TrySetResult(); return 80; }))
        {
            progress.Report("Preparing the image");
            await tick.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.StartsWith("Preparing the image" + output.NewLine + "\r[00:", output.ToString());
        Assert.Contains("Image add in progress...", output.ToString());
        Assert.EndsWith("\r", output.ToString());
    }

    [Fact]
    public void RedirectedOutputKeepsTheFirstAndLastSamplesWithoutTerminalRedraws()
    {
        using var output = new StringWriter();
        using (var progress = new ImageAddProgress(output, null))
        {
            progress.Report("Downloading Windows");
            progress.Report("ISO download 1%");
            progress.Report("ISO download 2%");
            progress.Report("ISO download 3%");
            // Connection closed before the next stage.
        }
        Assert.Equal($"Downloading Windows{output.NewLine}ISO download 1%{output.NewLine}ISO download 3%{output.NewLine}", output.ToString());
    }
}
