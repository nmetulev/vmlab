using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Xunit;
using VmlabUi;

namespace Vmlab.Tests;

public class Recording
{
    static async Task WithPipe(Action<NamedPipeServerStream> act)
    {
        var name = "vmlab-rec-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Impersonation);
        await client.ConnectAsync(5000);
        await accept;
        var read = server.ReadAsync(new byte[1]).AsTask();
        await client.WriteAsync(new byte[] { 1 });
        Assert.Equal(1, await read);
        act(server);
    }

    // Loads real Invoke-Request, Done, Test-Owner, and $script:GuestClientInit from vmlab-core.ps1 with guest recording
    // paths redirected into a temp folder so record-stop and record-ack run without Hyper-V or touching C:\vmlab.
    static string RecordCoreHarness(string guestRecDir, string guestStopFile)
    {
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var recEsc = guestRecDir.Replace("'", "''");
        var stopEsc = guestStopFile.Replace("'", "''");
        return $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
            $assign = $ast.Find({ param($a) $a -is [Management.Automation.Language.AssignmentStatementAst] -and $a.Left.Extent.Text -eq '$script:GuestClientInit' }, $true)
            $script:GuestClientInit = $assign.Right.Expression.Value + "`nfunction Protect-VmlabTree { }"
            . ([scriptblock]::Create($script:GuestClientInit))
            foreach ($fn in 'Test-Owner', 'Done') {
              . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
            }
            $reqText = $ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Invoke-Request' }, $true).Extent.Text
            $reqText = $reqText.Replace('C:\vmlab\rec', '{{recEsc}}').Replace('C:\vmlab\cancel\record.stop', '{{stopEsc}}')
            . ([scriptblock]::Create($reqText))
            $sessions = @{}; $vmSessionMeta = @{}; $vmGens = @{}
            function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
            function Get-VM { param([string]$Name, $ErrorAction) [pscustomobject]@{ Name = $Name; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Id = [guid]::Empty; Uptime = [TimeSpan]::FromMinutes(1) } }
            function Get-CimInstance { param($ClassName, $Filter) @() }
            function Invoke-Vm { param([switch]$AllowRetry, [object[]]$ArgumentList, [scriptblock]$ScriptBlock) & $ScriptBlock @ArgumentList }
            """;
    }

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

    [Fact]
    public void RecordStopPullFailureKeepsGuestRecordingAndRetryRecoversExactBytes()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-rec-pull-").FullName;
        try
        {
            var guestRec = Path.Combine(dir, "guest-rec");
            var guestCancel = Path.Combine(dir, "guest-cancel");
            Directory.CreateDirectory(guestRec);
            Directory.CreateDirectory(guestCancel);

            var originalMp4 = new byte[4096];
            new Random(42).NextBytes(originalMp4);
            originalMp4[0] = 0x00; originalMp4[1] = 0x00; originalMp4[2] = 0x00; originalMp4[3] = 0x18; // ftyp-like header
            var guestMp4 = Path.Combine(guestRec, "recording.mp4");
            var guestResult = Path.Combine(guestRec, "result.json");
            var guestStarted = Path.Combine(guestRec, "started");
            var guestStop = Path.Combine(guestCancel, "record.stop");
            File.WriteAllBytes(guestMp4, originalMp4);
            File.WriteAllText(guestStarted, "");
            File.WriteAllText(guestStop, "1");
            const string recId = "a1b2c3d4e5f60718293a4b5c6d7e8f90";
            File.WriteAllText(guestResult, new JsonObject
            {
                ["ok"] = true, ["recordingId"] = recId, ["frames"] = 120, ["width"] = 1920, ["height"] = 1080,
                ["fps"] = 15.0, ["seconds"] = 8.0, ["bytes"] = originalMp4.LongLength, ["stopReason"] = "cancelled",
            }.ToJsonString());

            var stageFail = Path.Combine(dir, "stage-fail.mp4");
            var stageRetry = Path.Combine(dir, "stage-retry.mp4");
            var resFail = Path.Combine(dir, "res-fail.json");
            var resRetry = Path.Combine(dir, "res-retry.json");
            var resAck = Path.Combine(dir, "res-ack.json");

            Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                $script:pullCalls = 0
                function Pull-File([string]$vmPath, [string]$hostFile, [switch]$TryCompress, [switch]$NoReparsePoint) {
                  $script:pullCalls++
                  if ($script:pullCalls -eq 1) {
                    [IO.File]::WriteAllBytes($hostFile, [byte[]]@(1, 2, 3))
                    throw 'PSRP transport dropped mid-pull'
                  }
                  $src = [VmlabAdminNet]::OpenFileNoReparse($vmPath, $false)
                  try {
                    $dst = [IO.File]::Create($hostFile)
                    try { $src.CopyTo($dst) } finally { $dst.Dispose() }
                  } finally { $src.Dispose() }
                }
                Invoke-Request -Verb 'record-stop' -Name 'vm1' -Dst '{{stageFail.Replace("'", "''")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resFail.Replace("'", "''")}}'
                $afterFailExists = (Test-Path -LiteralPath '{{guestMp4.Replace("'", "''")}}') -and (Test-Path -LiteralPath '{{guestResult.Replace("'", "''")}}')
                $stageFailCleaned = -not (Test-Path -LiteralPath '{{stageFail.Replace("'", "''")}}')
                Invoke-Request -Verb 'record-stop' -Name 'vm1' -Dst '{{stageRetry.Replace("'", "''")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resRetry.Replace("'", "''")}}'
                $afterRetryStillKept = (Test-Path -LiteralPath '{{guestMp4.Replace("'", "''")}}') -and (Test-Path -LiteralPath '{{guestResult.Replace("'", "''")}}')
                Invoke-Request -Verb 'record-ack' -Name 'vm1' -RecordingId '{{recId}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resAck.Replace("'", "''")}}'
                "afterFail=$afterFailExists;stageCleaned=$stageFailCleaned;afterRetryKept=$afterRetryStillKept"
                """);

            var failObj = JsonNode.Parse(File.ReadAllText(resFail).TrimStart('\uFEFF'))!.AsObject();
            Assert.False(failObj["ok"]!.GetValue<bool>());
            Assert.EndsWith("Recording kept in VM. Retry 'vmlab record vm1 --stop <other-path>'.", failObj["error"]!.GetValue<string>());
            Assert.False(File.Exists(stageFail));

            var retryObj = JsonNode.Parse(File.ReadAllText(resRetry).TrimStart('\uFEFF'))!.AsObject();
            Assert.True(retryObj["ok"]!.GetValue<bool>());
            Assert.Equal(recId, retryObj["recordingId"]!.GetValue<string>());
            Assert.Equal(originalMp4, File.ReadAllBytes(stageRetry));

            var ackObj = JsonNode.Parse(File.ReadAllText(resAck).TrimStart('\uFEFF'))!.AsObject();
            Assert.True(ackObj["ok"]!.GetValue<bool>());
            Assert.True(ackObj["cleared"]!.GetValue<bool>());
            Assert.False(File.Exists(guestMp4));
            Assert.False(File.Exists(guestResult));
            Assert.False(File.Exists(guestStarted));
            Assert.False(File.Exists(guestStop));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task FailedDestinationExportPreservesExistingFileAndGuestRecordingUntilRetrySucceeds()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-rec-export-").FullName;
        try
        {
            var guestRec = Path.Combine(dir, "guest-rec");
            var guestCancel = Path.Combine(dir, "guest-cancel");
            var outDir = Path.Combine(dir, "out");
            Directory.CreateDirectory(guestRec);
            Directory.CreateDirectory(guestCancel);
            Directory.CreateDirectory(outDir);

            var originalMp4 = new byte[8192];
            new Random(99).NextBytes(originalMp4);
            var existingContent = "precious-existing-video-do-not-truncate"u8.ToArray();
            var lockedDst = Path.Combine(outDir, "existing.mp4");
            File.WriteAllBytes(lockedDst, existingContent);

            var guestMp4 = Path.Combine(guestRec, "recording.mp4");
            var guestResult = Path.Combine(guestRec, "result.json");
            var guestStarted = Path.Combine(guestRec, "started");
            var guestStop = Path.Combine(guestCancel, "record.stop");
            File.WriteAllBytes(guestMp4, originalMp4);
            File.WriteAllText(guestStarted, "");
            File.WriteAllText(guestStop, "1");
            const string recId = "11223344556677889900aabbccddeeff";
            File.WriteAllText(guestResult, new JsonObject
            {
                ["ok"] = true, ["recordingId"] = recId, ["frames"] = 90, ["width"] = 1280, ["height"] = 720,
                ["fps"] = 15.0, ["seconds"] = 6.0, ["bytes"] = originalMp4.LongLength, ["stopReason"] = "cancelled",
            }.ToJsonString());

            JsonObject RunStop(string stageFile)
            {
                var resFile = Path.Combine(dir, $"stop-{Guid.NewGuid():N}.json");
                Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                    function Pull-File([string]$vmPath, [string]$hostFile, [switch]$TryCompress, [switch]$NoReparsePoint) {
                      $src = [VmlabAdminNet]::OpenFileNoReparse($vmPath, $false)
                      try {
                        $dst = [IO.File]::Create($hostFile)
                        try { $src.CopyTo($dst) } finally { $dst.Dispose() }
                      } finally { $src.Dispose() }
                    }
                    Invoke-Request -Verb 'record-stop' -Name 'vm1' -Dst '{{stageFile.Replace("'", "''")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resFile.Replace("'", "''")}}'
                    """);
                return JsonNode.Parse(File.ReadAllText(resFile).TrimStart('\uFEFF'))!.AsObject();
            }

            JsonObject RunAck(string id)
            {
                var resFile = Path.Combine(dir, $"ack-{Guid.NewGuid():N}.json");
                Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                    Invoke-Request -Verb 'record-ack' -Name 'vm1' -RecordingId '{{id.Replace("'", "''")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resFile.Replace("'", "''")}}'
                    """);
                return JsonNode.Parse(File.ReadAllText(resFile).TrimStart('\uFEFF'))!.AsObject();
            }

            await WithPipe(pipe =>
            {
                // 1) Locked destination: export must fail, NOT truncate existing.mp4, NOT leave temp files, and NOT ack/clear guest.
                var stage1 = Path.Combine(dir, "stage1.mp4");
                var stopRes1 = RunStop(stage1);
                Assert.True(stopRes1["ok"]!.GetValue<bool>());

                bool ackCalled = false;
                JsonObject failedRes;
                using (new FileStream(lockedDst, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    failedRes = PipeServer.CompleteRecordStopAsync(
                        "vm1",
                        stopRes1,
                        () => UserFiles.Export(pipe, stage1, lockedDst, "recording.mp4"),
                        _ => { ackCalled = true; return Task.CompletedTask; }).GetAwaiter().GetResult();
                }

                Assert.False(failedRes["ok"]!.GetValue<bool>());
                Assert.EndsWith("Recording kept in VM. Retry 'vmlab record vm1 --stop <other-path>'.", failedRes["error"]!.GetValue<string>());
                Assert.False(ackCalled);
                Assert.Equal(existingContent, File.ReadAllBytes(lockedDst));
                Assert.Empty(Directory.GetFiles(outDir, "*.tmp"));
                Assert.True(File.Exists(guestMp4));
                Assert.True(File.Exists(guestResult));
                Assert.Equal(originalMp4, File.ReadAllBytes(guestMp4));

                // 2) Simulated full drive: must fail before touching existing destination file or leaving temp files.
                var fullRes = PipeServer.CompleteRecordStopAsync(
                    "vm1",
                    stopRes1,
                    () => UserFiles.Export(pipe, stage1, lockedDst, "recording.mp4", getBudget: _ => 1),
                    _ => { ackCalled = true; return Task.CompletedTask; }).GetAwaiter().GetResult();
                Assert.False(fullRes["ok"]!.GetValue<bool>());
                Assert.Contains("not enough free disk space", fullRes["error"]!.GetValue<string>());
                Assert.EndsWith("Recording kept in VM. Retry 'vmlab record vm1 --stop <other-path>'.", fullRes["error"]!.GetValue<string>());
                Assert.False(ackCalled);
                Assert.Equal(existingContent, File.ReadAllBytes(lockedDst));
                Assert.Empty(Directory.GetFiles(outDir, "*.tmp"));
                File.Delete(stage1);

                // 3) Retry to a new path succeeds with exact original bytes and clears the guest recording via record-ack.
                var stage2 = Path.Combine(dir, "stage2.mp4");
                var retryDst = Path.Combine(outDir, "recovered.mp4");
                var stopRes2 = RunStop(stage2);
                Assert.True(stopRes2["ok"]!.GetValue<bool>());

                string? ackedId = null;
                var okRes = PipeServer.CompleteRecordStopAsync(
                    "vm1",
                    stopRes2,
                    () => UserFiles.Export(pipe, stage2, retryDst, "recording.mp4"),
                    id =>
                    {
                        ackedId = id;
                        var ack = RunAck(id);
                        Assert.True(ack["ok"]!.GetValue<bool>());
                        Assert.True(ack["cleared"]!.GetValue<bool>());
                        return Task.CompletedTask;
                    }).GetAwaiter().GetResult();

                Assert.True(okRes["ok"]!.GetValue<bool>());
                Assert.Equal(recId, ackedId);
                Assert.Equal(originalMp4, File.ReadAllBytes(retryDst));
                Assert.Empty(Directory.GetFiles(outDir, "*.tmp"));
                Assert.False(File.Exists(guestMp4));
                Assert.False(File.Exists(guestResult));
                Assert.False(File.Exists(guestStarted));
                Assert.False(File.Exists(guestStop));

                // 4) After ack cleanup, a subsequent record-stop reports no recording.
                var afterAck = RunStop(Path.Combine(dir, "stage3.mp4"));
                Assert.False(afterAck["ok"]!.GetValue<bool>());
                Assert.Contains("isn't being recorded", afterAck["error"]!.GetValue<string>());
            });
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void LateOrMismatchedRecordingAckNeverDeletesNewerRecording()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-rec-ack-").FullName;
        var outside = Directory.CreateTempSubdirectory("vmlab-rec-ack-out-").FullName;
        var juncDir = Path.Combine(dir, "rec-junc");
        try
        {
            var guestRec = Path.Combine(dir, "guest-rec");
            var guestCancel = Path.Combine(dir, "guest-cancel");
            Directory.CreateDirectory(guestRec);
            Directory.CreateDirectory(guestCancel);

            var newerMp4 = "brand-new-recording-bytes"u8.ToArray();
            var guestMp4 = Path.Combine(guestRec, "recording.mp4");
            var guestResult = Path.Combine(guestRec, "result.json");
            var guestStarted = Path.Combine(guestRec, "started");
            var guestStop = Path.Combine(guestCancel, "record.stop");
            File.WriteAllBytes(guestMp4, newerMp4);
            File.WriteAllText(guestStarted, "");
            File.WriteAllText(guestStop, "1");
            File.WriteAllText(guestResult, new JsonObject { ["ok"] = true, ["recordingId"] = "rec-newer-222" }.ToJsonString());

            // Also set up a junction pointing outside to verify Clear-RecordingIfMatch refuses reparse points.
            File.WriteAllText(Path.Combine(outside, "result.json"), new JsonObject { ["ok"] = true, ["recordingId"] = "rec-old-111" }.ToJsonString());
            File.WriteAllText(Path.Combine(outside, "recording.mp4"), "outside-canary");
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncDir}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false })!)
                p.WaitForExit();

            var ackMismatchRes = Path.Combine(dir, "ack-mismatch.json");
            var ackInProgressRes = Path.Combine(dir, "ack-inprogress.json");
            var ackMatchRes = Path.Combine(dir, "ack-match.json");

            var output = Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                # 1) Late ack with older ID must NOT delete newer completed recording.
                Invoke-Request -Verb 'record-ack' -Name 'vm1' -RecordingId 'rec-old-111' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{ackMismatchRes.Replace("'", "''")}}'
                $keptAfterMismatch = (Test-Path -LiteralPath '{{guestMp4.Replace("'", "''")}}') -and (Test-Path -LiteralPath '{{guestResult.Replace("'", "''")}}') -and (Test-Path -LiteralPath '{{guestStop.Replace("'", "''")}}')

                # 2) Junction rec dir must NEVER be cleared even when expected ID matches outside result.json.
                $juncCleared = Clear-RecordingIfMatch 'rec-old-111' '{{juncDir.Replace("'", "''")}}' ''

                # 3) Active in-progress recording (no result.json yet) must NOT be deleted by a late ack.
                $savedResult = [IO.File]::ReadAllText('{{guestResult.Replace("'", "''")}}')
                Remove-Item -LiteralPath '{{guestResult.Replace("'", "''")}}' -Force
                Invoke-Request -Verb 'record-ack' -Name 'vm1' -RecordingId 'rec-old-111' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{ackInProgressRes.Replace("'", "''")}}'
                $keptInProgress = (Test-Path -LiteralPath '{{guestMp4.Replace("'", "''")}}') -and (Test-Path -LiteralPath '{{guestStarted.Replace("'", "''")}}')

                # 4) Matching ID deletes the completed recording cleanly.
                [IO.File]::WriteAllText('{{guestResult.Replace("'", "''")}}', $savedResult)
                Invoke-Request -Verb 'record-ack' -Name 'vm1' -RecordingId 'rec-newer-222' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{ackMatchRes.Replace("'", "''")}}'
                $goneAfterMatch = -not (Test-Path -LiteralPath '{{guestMp4.Replace("'", "''")}}') -and -not (Test-Path -LiteralPath '{{guestResult.Replace("'", "''")}}')

                # 5) Legacy result.json without recordingId uses deterministic SHA-256 token.
                $legacyJson = '{"ok":true,"frames":10,"bytes":500}'
                [IO.File]::WriteAllText('{{guestResult.Replace("'", "''")}}', $legacyJson)
                [IO.File]::WriteAllText('{{guestMp4.Replace("'", "''")}}', 'legacy-mp4')
                $legacyTok = Get-RecordingToken $legacyJson
                $legacyWrong = Clear-RecordingIfMatch 'sha256:0000' '{{guestRec.Replace("'", "''")}}' ''
                $legacyStillThere = Test-Path -LiteralPath '{{guestMp4.Replace("'", "''")}}'
                $legacyRight = Clear-RecordingIfMatch $legacyTok '{{guestRec.Replace("'", "''")}}' ''
                $legacyGone = -not (Test-Path -LiteralPath '{{guestMp4.Replace("'", "''")}}')

                "keptMismatch=$keptAfterMismatch;juncCleared=$juncCleared;keptInProg=$keptInProgress;goneMatch=$goneAfterMatch;legacyPrefix=$($legacyTok.StartsWith('sha256:'));legacyWrong=$legacyWrong;legacyThere=$legacyStillThere;legacyRight=$legacyRight;legacyGone=$legacyGone"
                """);

            Assert.Equal("keptMismatch=True;juncCleared=False;keptInProg=True;goneMatch=True;legacyPrefix=True;legacyWrong=False;legacyThere=True;legacyRight=True;legacyGone=True", output);

            Assert.False(JsonNode.Parse(File.ReadAllText(ackMismatchRes).TrimStart('\uFEFF'))!["cleared"]!.GetValue<bool>());
            Assert.False(JsonNode.Parse(File.ReadAllText(ackInProgressRes).TrimStart('\uFEFF'))!["cleared"]!.GetValue<bool>());
            Assert.True(JsonNode.Parse(File.ReadAllText(ackMatchRes).TrimStart('\uFEFF'))!["cleared"]!.GetValue<bool>());
            Assert.Equal("outside-canary", File.ReadAllText(Path.Combine(outside, "recording.mp4")));
        }
        finally
        {
            if (Directory.Exists(juncDir)) try { Directory.Delete(juncDir, false); } catch { }
            try { Directory.Delete(dir, true); } catch { }
            try { Directory.Delete(outside, true); } catch { }
        }
    }

    [Fact]
    public async Task CompleteRecordStopTreatsBestEffortAckFailureAsSuccess()
    {
        var logs = new List<string>();
        var stopResult = new JsonObject { ["ok"] = true, ["recordingId"] = "rec-ack-fail-1", ["frames"] = 10 };
        var res = await PipeServer.CompleteRecordStopAsync(
            "vm1",
            stopResult,
            exportAction: () => { },
            ackAction: _ => throw new IOException("transient PSRP drop"),
            log: logs.Add);

        Assert.True(res["ok"]!.GetValue<bool>());
        Assert.Single(logs);
        Assert.Contains("rec-ack-fail-1", logs[0]);
    }
}
