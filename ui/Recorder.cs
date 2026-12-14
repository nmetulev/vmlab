using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Windows.SDK.BuildTools.WinApp.UIAutomation;
using Microsoft.Windows.SDK.BuildTools.WinApp.UIAutomation.Recording;

namespace VmlabUi;

// 'vmlab-ui __record <fps> <max-edge> <cursor 0|1> <duration-sec>', started in the background on the VM's desktop by
// 'vmlab record --start'. Records the whole desktop to C:\vmlab\rec\recording.mp4 until C:\vmlab\cancel\record.stop
// (or legacy C:\vmlab\rec\stop) appears (or the duration ends), then writes result.json. 'started' appears once the
// first frame is captured.
static class Recorder
{
    public const string Dir = @"C:\vmlab\rec";
    public const string StopFile = @"C:\vmlab\cancel\record.stop";

    internal static bool ShouldStop(string stopFile, string dir) =>
        File.Exists(stopFile) || File.Exists(Path.Combine(dir, "stop"));

    public static async Task<int> RunAsync(string[] argv)
    {
        var result = Path.Combine(Dir, "result.json");
        var recordingId = Guid.NewGuid().ToString("N");
        JsonObject r;
        try
        {
            var o = Options(argv, Path.Combine(Dir, "recording.mp4"));
            using var services = new ServiceCollection().AddLogging().AddWinAppUiAutomation().AddWinAppUiRecording().BuildServiceProvider();
            using var stop = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested && !ShouldStop(StopFile, Dir)) await Task.Delay(200);
                stop.Cancel();
            });
            var rec = await services.GetRequiredService<IUiRecordingService>().RecordDesktopAsync(o, stop.Token, _ => File.WriteAllText(Path.Combine(Dir, "started"), ""));
            stop.Cancel();
            r = new JsonObject
            {
                ["ok"] = true, ["recordingId"] = recordingId, ["frames"] = rec.Frames, ["width"] = rec.Width, ["height"] = rec.Height, ["fps"] = Math.Round(rec.AchievedFps, 1),
                ["seconds"] = Math.Round(rec.ElapsedMs / 1000.0, 1), ["bytes"] = rec.FileSize, ["stopReason"] = rec.StopReason,
            };
        }
        catch (Exception e) { r = new JsonObject { ["ok"] = false, ["recordingId"] = recordingId, ["error"] = e.Message }; }
        File.WriteAllText(result + ".tmp", r.ToJsonString());
        File.Move(result + ".tmp", result, true);
        return r["ok"]!.GetValue<bool>() ? 0 : 1;
    }

    internal static RecordOptions Options(string[] argv, string output)
    {
        if (argv.Length != 4 || !int.TryParse(argv[0], out var fps) || !int.TryParse(argv[1], out var maxEdge) || argv[2] is not ("0" or "1") || !int.TryParse(argv[3], out var duration))
            throw new ArgumentException("usage: vmlab-ui __record <fps> <max-edge> <cursor 0|1> <duration-sec>");
        return new RecordOptions { OutputPath = output, Overwrite = true, Fps = fps, MaxEdge = maxEdge, Cursor = argv[2] == "1", ClickHighlight = false, DurationSec = duration };
    }
}
