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
        Assert.Equal("ISO download 0%  10.0/5620.0 MiB  1.0 MiB/s  ETA 01:33:30",
            Eval.FormatDownload(10L << 20, 5620L << 20, TimeSpan.FromSeconds(10)));
        Assert.Equal("ISO download 0%  10.0/3610.0 MiB  1.0 MiB/s  ETA 01:00:00",
            Eval.FormatDownload(10L << 20, 3610L << 20, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task InteractiveUpdatesStayOnOneLineAndFinishBeforeTheNextStep()
    {
        using var output = new StringWriter();
        using var stream = new StringReader("""
            {"progress":"ISO download 25%  60.0/240.0 MiB  2.0 MiB/s  ETA 01:30"}
            {"progress":"ISO download 100%  240.0/240.0 MiB  2.0 MiB/s"}
            {"progress":"Checking the ISO"}
            {"ok":true}
            """);
        using (var progress = new ImageAddProgress(output, () => 80, startTimer: false))
        {
            var result = await Client.ReadResponseAsync(stream, TimeSpan.FromSeconds(5), progress.Report, true);
            Assert.True(result["ok"]!.GetValue<bool>());
        }
        var lines = output.ToString().Split(Environment.NewLine);
        Assert.Contains("\r[", lines[0]);
        Assert.Contains("25%", lines[0]);
        Assert.EndsWith("ISO download 100%  240.0/240.0 MiB  2.0 MiB/s", lines[0]);
        Assert.Equal("Checking the ISO", lines[1]);
    }

    [Fact]
    public void QuietBuildShowsElapsedTimeAndClearsTheLineOnExit()
    {
        using var output = new StringWriter();
        var now = TimeSpan.FromSeconds(1);
        using (var progress = new ImageAddProgress(output, () => 80, startTimer: false, elapsed: () => now))
        {
            progress.Report("Preparing the image");
            progress.Tick();
        }
        Assert.StartsWith("Preparing the image" + output.NewLine + "\r[00:00:01] ", output.ToString());
        Assert.Contains("Image add in progress...", output.ToString());
        Assert.EndsWith("\r", output.ToString());
    }

    [Fact]
    public void ConsoleWidthIoExceptionDisablesInteractiveModeAndFallsBackToThrottledOutput()
    {
        using (var output = new StringWriter())
        {
            var now = TimeSpan.Zero;
            int widthCalls = 0;
            using (var progress = new ImageAddProgress(
                output,
                () => { widthCalls++; throw new IOException("The handle is invalid."); },
                startTimer: false,
                elapsed: () => now))
            {
                progress.Report("ISO download 10%");
                now = TimeSpan.FromSeconds(5);
                progress.Report("ISO download 20%");
                progress.Tick();
                now = TimeSpan.FromSeconds(30);
                progress.Report("ISO download 30%");
                now = TimeSpan.FromSeconds(35);
                progress.Report("ISO download 40%");
            }
            Assert.Equal(1, widthCalls);
            Assert.Equal(
                $"ISO download 10%{output.NewLine}ISO download 30%{output.NewLine}ISO download 40%{output.NewLine}",
                output.ToString());
        }

        using (var output = new StringWriter())
        {
            var now = TimeSpan.Zero;
            int widthCalls = 0;
            using (var progress = new ImageAddProgress(
                output,
                () => { widthCalls++; throw new IOException("The handle is invalid."); },
                startTimer: false,
                elapsed: () => now))
            {
                progress.Report("Preparing the image");
                progress.Tick();
                progress.Report("ISO download 10%");
                now = TimeSpan.FromSeconds(10);
                progress.Report("ISO download 20%");
                progress.Tick();
                now = TimeSpan.FromSeconds(30);
                progress.Report("ISO download 30%");
            }
            Assert.Equal(1, widthCalls);
            Assert.Equal(
                $"Preparing the image{output.NewLine}ISO download 10%{output.NewLine}ISO download 30%{output.NewLine}",
                output.ToString());
        }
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
