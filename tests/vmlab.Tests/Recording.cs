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
            foreach ($fn in 'Test-Owner', 'Done', 'Normalize-GuestExit') {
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

            var output = Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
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
            Assert.Equal("afterFail=True;stageCleaned=True;afterRetryKept=True", output);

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
        Assert.Contains("guest cleanup in vm1 did not finish", res["warning"]!.GetValue<string>());
    }

    [Fact]
    public void LockedResultJsonAbortsCleanupAndKeepsMp4ForRetry()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-rec-h1-").FullName;
        try
        {
            var guestRec = Path.Combine(dir, "guest-rec");
            var guestCancel = Path.Combine(dir, "guest-cancel");
            Directory.CreateDirectory(guestRec);
            Directory.CreateDirectory(guestCancel);

            var mp4Bytes = "keep-me-when-result-is-locked"u8.ToArray();
            var guestMp4 = Path.Combine(guestRec, "recording.mp4");
            var guestResult = Path.Combine(guestRec, "result.json");
            var guestStarted = Path.Combine(guestRec, "started");
            var guestStop = Path.Combine(guestCancel, "record.stop");
            File.WriteAllBytes(guestMp4, mp4Bytes);
            File.WriteAllText(guestStarted, "");
            File.WriteAllText(guestStop, "1");
            File.WriteAllText(guestResult, new JsonObject { ["ok"] = true, ["recordingId"] = "rec-locked-h1" }.ToJsonString());

            var ackLockedRes = Path.Combine(dir, "ack-locked.json");
            var ackUnlockedRes = Path.Combine(dir, "ack-unlocked.json");

            // Hold result.json open with FileShare.Read (no FileShare.Delete) to simulate an AV scanner or reader.
            using (new FileStream(guestResult, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                    Invoke-Request -Verb 'record-ack' -Name 'vm1' -RecordingId 'rec-locked-h1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{ackLockedRes.Replace("'", "''")}}'
                    """);
            }

            var lockedObj = JsonNode.Parse(File.ReadAllText(ackLockedRes).TrimStart('\uFEFF'))!.AsObject();
            Assert.True(lockedObj["ok"]!.GetValue<bool>());
            Assert.False(lockedObj["cleared"]!.GetValue<bool>());
            Assert.True(File.Exists(guestResult));
            Assert.True(File.Exists(guestMp4));
            Assert.Equal(mp4Bytes, File.ReadAllBytes(guestMp4));
            Assert.True(File.Exists(guestStop));

            // Once unlocked, record-ack clears all files cleanly.
            Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                Invoke-Request -Verb 'record-ack' -Name 'vm1' -RecordingId 'rec-locked-h1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{ackUnlockedRes.Replace("'", "''")}}'
                """);
            var unlockedObj = JsonNode.Parse(File.ReadAllText(ackUnlockedRes).TrimStart('\uFEFF'))!.AsObject();
            Assert.True(unlockedObj["ok"]!.GetValue<bool>());
            Assert.True(unlockedObj["cleared"]!.GetValue<bool>());
            Assert.False(File.Exists(guestResult));
            Assert.False(File.Exists(guestMp4));
            Assert.False(File.Exists(guestStarted));
            Assert.False(File.Exists(guestStop));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void PermanentPullFailuresClearBrokenResultJsonAndDoNotClaimKept()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-rec-m6-").FullName;
        try
        {
            var guestRec = Path.Combine(dir, "guest-rec");
            var guestCancel = Path.Combine(dir, "guest-cancel");
            Directory.CreateDirectory(guestRec);
            Directory.CreateDirectory(guestCancel);

            var guestResult = Path.Combine(guestRec, "result.json");
            var guestMp4 = Path.Combine(guestRec, "recording.mp4");
            var guestStop = Path.Combine(guestCancel, "record.stop");

            // 1) Missing recording.mp4: permanent guest error must clear result.json and omit "Recording kept in VM".
            File.WriteAllText(guestResult, new JsonObject { ["ok"] = true, ["recordingId"] = "rec-missing-mp4", ["frames"] = 1 }.ToJsonString());
            File.WriteAllText(guestStop, "1");
            var resMissing = Path.Combine(dir, "res-missing.json");
            var stageMissing = Path.Combine(dir, "stage-missing.mp4");
            Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                function Pull-File([string]$vmPath, [string]$hostFile, [switch]$TryCompress, [switch]$NoReparsePoint) {
                  $null = [VmlabAdminNet]::OpenFileNoReparse($vmPath, $false)
                }
                Invoke-Request -Verb 'record-stop' -Name 'vm1' -Dst '{{stageMissing.Replace("'", "''")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resMissing.Replace("'", "''")}}'
                """);
            var missingObj = JsonNode.Parse(File.ReadAllText(resMissing).TrimStart('\uFEFF'))!.AsObject();
            Assert.False(missingObj["ok"]!.GetValue<bool>());
            Assert.DoesNotContain("Recording kept in VM", missingObj["error"]!.GetValue<string>());
            Assert.False(File.Exists(guestResult));
            Assert.False(File.Exists(guestStop));

            // 2) Reparse-point pull rejection: clears non-reparse result.json and omits "Recording kept in VM".
            File.WriteAllText(guestResult, new JsonObject { ["ok"] = true, ["recordingId"] = "rec-reparse", ["frames"] = 1 }.ToJsonString());
            File.WriteAllText(guestMp4, "stub");
            var resReparse = Path.Combine(dir, "res-reparse.json");
            var stageReparse = Path.Combine(dir, "stage-reparse.mp4");
            Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                function Pull-File([string]$vmPath, [string]$hostFile, [switch]$TryCompress, [switch]$NoReparsePoint) {
                  throw "refusing to trust reparse point at $vmPath"
                }
                Invoke-Request -Verb 'record-stop' -Name 'vm1' -Dst '{{stageReparse.Replace("'", "''")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resReparse.Replace("'", "''")}}'
                """);
            var reparseObj = JsonNode.Parse(File.ReadAllText(resReparse).TrimStart('\uFEFF'))!.AsObject();
            Assert.False(reparseObj["ok"]!.GetValue<bool>());
            Assert.Contains("refusing to trust reparse point", reparseObj["error"]!.GetValue<string>());
            Assert.DoesNotContain("Recording kept in VM", reparseObj["error"]!.GetValue<string>());
            Assert.False(File.Exists(guestResult));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task FailedRecordingResultCleansUpGuestAndSkipsExportAndAck()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-rec-m5-").FullName;
        try
        {
            var guestRec = Path.Combine(dir, "guest-rec");
            var guestCancel = Path.Combine(dir, "guest-cancel");
            Directory.CreateDirectory(guestRec);
            Directory.CreateDirectory(guestCancel);

            var guestMp4 = Path.Combine(guestRec, "recording.mp4");
            var guestResult = Path.Combine(guestRec, "result.json");
            var guestStarted = Path.Combine(guestRec, "started");
            var guestStop = Path.Combine(guestCancel, "record.stop");
            File.WriteAllText(guestMp4, "partial");
            File.WriteAllText(guestStarted, "");
            File.WriteAllText(guestStop, "1");
            File.WriteAllText(guestResult, new JsonObject { ["ok"] = false, ["recordingId"] = "rec-failed-1", ["error"] = "encoder init failed" }.ToJsonString());

            var resFile = Path.Combine(dir, "res-err.json");
            Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                function Pull-File { throw 'Pull-File must not be called when rec.ok is false' }
                Invoke-Request -Verb 'record-stop' -Name 'vm1' -Dst '{{Path.Combine(dir, "stage.mp4").Replace("'", "''")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resFile.Replace("'", "''")}}'
                """);

            var stopRes = JsonNode.Parse(File.ReadAllText(resFile).TrimStart('\uFEFF'))!.AsObject();
            Assert.False(stopRes["ok"]!.GetValue<bool>());
            Assert.Equal("the recording failed: encoder init failed", stopRes["error"]!.GetValue<string>());
            Assert.False(File.Exists(guestResult));
            Assert.False(File.Exists(guestMp4));
            Assert.False(File.Exists(guestStarted));
            Assert.False(File.Exists(guestStop));

            bool exportCalled = false, ackCalled = false;
            var completed = await PipeServer.CompleteRecordStopAsync(
                "vm1",
                stopRes,
                exportAction: () => exportCalled = true,
                ackAction: _ => { ackCalled = true; return Task.CompletedTask; });
            Assert.Same(stopRes, completed);
            Assert.False(exportCalled);
            Assert.False(ackCalled);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void RecordAckIsInternalOnlyAndEnforcesRecordingIdAndOwner()
    {
        Assert.DoesNotContain("record-ack", PipeServer.Verbs);

        var dir = Directory.CreateTempSubdirectory("vmlab-rec-m7-").FullName;
        try
        {
            var guestRec = Path.Combine(dir, "guest-rec");
            var guestCancel = Path.Combine(dir, "guest-cancel");
            Directory.CreateDirectory(guestRec);
            Directory.CreateDirectory(guestCancel);

            var guestMp4 = Path.Combine(guestRec, "recording.mp4");
            var guestResult = Path.Combine(guestRec, "result.json");
            var guestStop = Path.Combine(guestCancel, "record.stop");
            File.WriteAllText(guestMp4, "owned-bytes");
            File.WriteAllText(guestResult, new JsonObject { ["ok"] = true, ["recordingId"] = "rec-owned-1" }.ToJsonString());

            var resEmpty = Path.Combine(dir, "ack-empty.json");
            var resWrongOwner = Path.Combine(dir, "ack-wrong-owner.json");

            Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                Invoke-Request -Verb 'record-ack' -Name 'vm1' -RecordingId '' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resEmpty.Replace("'", "''")}}'
                Invoke-Request -Verb 'record-ack' -Name 'vm1' -RecordingId 'rec-owned-1' -Owner 'S-1-5-21-999' -Admin 'false' -Result '{{resWrongOwner.Replace("'", "''")}}'
                """);

            var emptyObj = JsonNode.Parse(File.ReadAllText(resEmpty).TrimStart('\uFEFF'))!.AsObject();
            Assert.False(emptyObj["ok"]!.GetValue<bool>());
            Assert.Equal("missing RecordingId", emptyObj["error"]!.GetValue<string>());

            var ownerObj = JsonNode.Parse(File.ReadAllText(resWrongOwner).TrimStart('\uFEFF'))!.AsObject();
            Assert.False(ownerObj["ok"]!.GetValue<bool>());
            Assert.Contains("no VM named 'vm1'", ownerObj["error"]!.GetValue<string>());

            Assert.True(File.Exists(guestMp4));
            Assert.True(File.Exists(guestResult));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void GetRecordingTokenRejectsControlCharsAndFallsBackToSha256()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-rec-l2-").FullName;
        try
        {
            var output = Ps.RunCode(RecordCoreHarness(dir, Path.Combine(dir, "stop")) + """
                $tValid = Get-RecordingToken '{"ok":true,"recordingId":"a1b2._-Z9"}'
                $tNewline = Get-RecordingToken ('{"ok":true,"recordingId":"id1\r\n2026-01-01T00:00:00Z forged"}')
                $tSpace = Get-RecordingToken '{"ok":true,"recordingId":"has space"}'
                $tLong = Get-RecordingToken ('{"ok":true,"recordingId":"' + ('a' * 129) + '"}')
                $hasNl = $tNewline.IndexOfAny([char[]]@("`r", "`n")) -ge 0
                "valid=$tValid;nlSha=$($tNewline.StartsWith('sha256:'));hasNl=$hasNl;spaceSha=$($tSpace.StartsWith('sha256:'));longSha=$($tLong.StartsWith('sha256:'))"
                """);
            Assert.Equal("valid=a1b2._-Z9;nlSha=True;hasNl=False;spaceSha=True;longSha=True", output);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task AtomicExportPreservesDaclHandlesDirectoryReadOnlyInvalidPathsAndMidCopyError()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-rec-m3m4-").FullName;
        var outDir = Path.Combine(dir, "out");
        var subDir = Path.Combine(outDir, "folder-target");
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(subDir);
        var roFile = Path.Combine(outDir, "readonly.mp4");
        try
        {
            var srcFile = Path.Combine(dir, "staged.mp4");
            var newBytes = "new-atomic-export-payload"u8.ToArray();
            var oldBytes = "old-payload-must-remain"u8.ToArray();
            File.WriteAllBytes(srcFile, newBytes);

            // 1) Unlocked overwrite of an existing file with a protected explicit DACL preserves the DACL (M4).
            var aclFile = Path.Combine(outDir, "protected.mp4");
            File.WriteAllBytes(aclFile, oldBytes);
            var me = WindowsIdentity.GetCurrent().User!;
            var sec = new System.Security.AccessControl.FileSecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                me,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
            new FileInfo(aclFile).SetAccessControl(sec);
            Assert.True(new FileInfo(aclFile).GetAccessControl().AreAccessRulesProtected);

            // 2) Read-only destination file.
            File.WriteAllBytes(roFile, oldBytes);
            File.SetAttributes(roFile, FileAttributes.ReadOnly);

            // 3) Target for mid-copy failure (after temp file is created, opening src fails because src is locked exclusively).
            var midFailDst = Path.Combine(outDir, "midfail.mp4");
            File.WriteAllBytes(midFailDst, oldBytes);
            var lockedSrc = Path.Combine(dir, "locked-src.mp4");
            File.WriteAllBytes(lockedSrc, newBytes);

            await WithPipe(pipe =>
            {
                // Unlocked overwrite + DACL preservation
                UserFiles.Export(pipe, srcFile, aclFile, "recording.mp4");
                Assert.Equal(newBytes, File.ReadAllBytes(aclFile));
                Assert.True(new FileInfo(aclFile).GetAccessControl().AreAccessRulesProtected);
                Assert.Empty(Directory.GetFiles(outDir, "*.tmp"));

                // Directory target with leaf writes inside the directory
                UserFiles.Export(pipe, srcFile, subDir, "recording.mp4");
                Assert.Equal(newBytes, File.ReadAllBytes(Path.Combine(subDir, "recording.mp4")));
                Assert.Empty(Directory.GetFiles(subDir, "*.tmp"));

                // Invalid destination paths (drive root and trailing separator with null leaf)
                Assert.Throws<ArgumentException>(() => UserFiles.Export(pipe, srcFile, Path.GetPathRoot(outDir)!, leaf: null));
                Assert.Throws<ArgumentException>(() => UserFiles.Export(pipe, srcFile, subDir + Path.DirectorySeparatorChar, leaf: null));

                // Read-only destination fails without truncating and leaves no temp file
                Assert.Throws<UnauthorizedAccessException>(() => UserFiles.Export(pipe, srcFile, roFile, "recording.mp4"));
                Assert.Equal(oldBytes, File.ReadAllBytes(roFile));
                Assert.Empty(Directory.GetFiles(outDir, "*.tmp"));

                // Failure after sibling temp file creation cleans up the temp file and keeps existing destination intact
                using (new FileStream(lockedSrc, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.Throws<IOException>(() => UserFiles.Export(pipe, lockedSrc, midFailDst, "recording.mp4"));
                }
                Assert.Equal(oldBytes, File.ReadAllBytes(midFailDst));
                Assert.Empty(Directory.GetFiles(outDir, "*.tmp"));
            });
        }
        finally
        {
            if (File.Exists(roFile)) try { File.SetAttributes(roFile, FileAttributes.Normal); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ActiveRecorderStopWaitsForResultAndRecordStartRefusesUnacknowledgedResult()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-rec-l4-").FullName;
        try
        {
            var guestRec = Path.Combine(dir, "guest-rec");
            var guestCancel = Path.Combine(dir, "guest-cancel");
            Directory.CreateDirectory(guestRec);
            Directory.CreateDirectory(guestCancel);

            var guestMp4 = Path.Combine(guestRec, "recording.mp4");
            var guestResult = Path.Combine(guestRec, "result.json");
            var guestStop = Path.Combine(guestCancel, "record.stop");
            var mp4Bytes = "active-recorder-mp4-bytes"u8.ToArray();
            File.WriteAllBytes(guestMp4, mp4Bytes);

            var stageFile = Path.Combine(dir, "stage-active.mp4");
            var resStop = Path.Combine(dir, "res-active-stop.json");
            var resStart = Path.Combine(dir, "res-refused-start.json");

            var output = Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                $script:activeRecorder = $true
                function Get-CimInstance {
                  param($ClassName, $Filter)
                  if ($script:activeRecorder) { @([pscustomobject]@{ CommandLine = 'vmlab-ui.exe __record 15 0 0 0' }) } else { @() }
                }
                function Start-Sleep {
                  param($Milliseconds)
                  if ((Test-Path -LiteralPath '{{guestStop.Replace("'", "''")}}') -and -not (Test-Path -LiteralPath '{{guestResult.Replace("'", "''")}}')) {
                    $script:activeRecorder = $false
                    [IO.File]::WriteAllText('{{guestResult.Replace("'", "''")}}', '{"ok":true,"recordingId":"rec-active-1","frames":30,"width":1920,"height":1080,"fps":15,"seconds":2.0,"bytes":25,"stopReason":"cancelled"}')
                  }
                }
                function Pull-File([string]$vmPath, [string]$hostFile, [switch]$TryCompress, [switch]$NoReparsePoint) {
                  $src = [VmlabAdminNet]::OpenFileNoReparse($vmPath, $false)
                  try {
                    $dst = [IO.File]::Create($hostFile)
                    try { $src.CopyTo($dst) } finally { $dst.Dispose() }
                  } finally { $src.Dispose() }
                }
                Invoke-Request -Verb 'record-stop' -Name 'vm1' -Dst '{{stageFile.Replace("'", "''")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resStop.Replace("'", "''")}}'
                $stopFlagAfterStop = Test-Path -LiteralPath '{{guestStop.Replace("'", "''")}}'
                # Without record-ack, result.json remains and record-start must refuse to overwrite the unacknowledged recording.
                Invoke-Request -Verb 'record-start' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resStart.Replace("'", "''")}}'
                "stopFlag=$stopFlagAfterStop"
                """);
            Assert.Equal("stopFlag=True", output);

            var stopObj = JsonNode.Parse(File.ReadAllText(resStop).TrimStart('\uFEFF'))!.AsObject();
            Assert.True(stopObj["ok"]!.GetValue<bool>());
            Assert.Equal("rec-active-1", stopObj["recordingId"]!.GetValue<string>());
            Assert.Equal(mp4Bytes, File.ReadAllBytes(stageFile));
            Assert.True(File.Exists(guestResult));

            var startObj = JsonNode.Parse(File.ReadAllText(resStart).TrimStart('\uFEFF'))!.AsObject();
            Assert.False(startObj["ok"]!.GetValue<bool>());
            Assert.Contains("hasn't been saved yet", startObj["error"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void RecordStopCoercesHostileNumericFieldsAndNormalizeGuestExitRejectsInvalidValues()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-rec-coerce-").FullName;
        try
        {
            var guestRec = Path.Combine(dir, "guest-rec");
            var guestCancel = Path.Combine(dir, "guest-cancel");
            Directory.CreateDirectory(guestRec);
            Directory.CreateDirectory(guestCancel);

            var guestMp4 = Path.Combine(guestRec, "recording.mp4");
            var guestResult = Path.Combine(guestRec, "result.json");
            var guestStop = Path.Combine(guestCancel, "record.stop");
            File.WriteAllText(guestMp4, "stub-mp4");
            File.WriteAllText(guestStop, "1");

            // 1) Hostile string, negative, NaN, Infinity, and null fields in result.json coerce safely to 0.
            File.WriteAllText(guestResult, new JsonObject
            {
                ["ok"] = true,
                ["recordingId"] = "rec-hostile-1",
                ["frames"] = "\u001b[31m15\u001b[0m",
                ["fps"] = "Infinity",
                ["width"] = -1920,
                ["height"] = null,
                ["seconds"] = "NaN",
                ["bytes"] = "\u001b]52;c;QQ==\u00071024",
                ["stopReason"] = null,
            }.ToJsonString());

            var stageHostile = Path.Combine(dir, "stage-hostile.mp4");
            var resHostile = Path.Combine(dir, "res-hostile.json");
            var stageValid = Path.Combine(dir, "stage-valid.mp4");
            var resValid = Path.Combine(dir, "res-valid.json");
            var resExecHostile = Path.Combine(dir, "res-exec-hostile.json");
            var resExecEmpty = Path.Combine(dir, "res-exec-empty.json");
            var resStartHostile = Path.Combine(dir, "res-start-hostile.json");
            var dummyScript = Path.Combine(dir, "script.ps1");
            File.WriteAllText(dummyScript, "echo hi");

            var output = Ps.RunCode(RecordCoreHarness(guestRec, guestStop) + $$"""
                function Pull-File([string]$vmPath, [string]$hostFile, [switch]$TryCompress, [switch]$NoReparsePoint) {
                  [IO.File]::WriteAllText($hostFile, 'pulled')
                }
                Invoke-Request -Verb 'record-stop' -Name 'vm1' -Dst '{{stageHostile.Replace("'", "''")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resHostile.Replace("'", "''")}}'

                # Happy-path coercion preserves valid positive integers, fractional doubles, and non-null stopReason.
                [IO.File]::WriteAllText('{{guestResult.Replace("'", "''")}}', '{"ok":true,"recordingId":"rec-valid-1","frames":120,"fps":14.5,"width":1920,"height":1080,"seconds":8.5,"bytes":2048,"stopReason":"display_changed"}')
                Invoke-Request -Verb 'record-stop' -Name 'vm1' -Dst '{{stageValid.Replace("'", "''")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resValid.Replace("'", "''")}}'

                # 2) Direct Normalize-GuestExit edge cases (M1/L2).
                $nZero    = Normalize-GuestExit '0'
                $nNeg     = Normalize-GuestExit '-1'
                $nNegZero = Normalize-GuestExit '-0'
                $nTimeout = Normalize-GuestExit 'timeout'
                $nCancel  = Normalize-GuestExit 'cancelled'
                $nBusy    = Normalize-GuestExit 'no result (VM busy?)'
                $nTrailNl = Normalize-GuestExit "0`n"
                $nUpper   = Normalize-GuestExit 'TIMEOUT'
                $nArabic  = Normalize-GuestExit ([char]0x0660).ToString()
                $nOver    = Normalize-GuestExit '999999999999999999999'
                $nHostile = Normalize-GuestExit "$([char]27)]52;c;QQ==$([char]7)0`nINJECTED"
                $nNull    = Normalize-GuestExit $null
                $nEmpty   = Normalize-GuestExit ''

                # 3) Behavioral exec and record-start paths through Invoke-Request with hostile and empty exits.
                function Ensure-NoWinRE { }
                function Ensure-FastHelper { param($WaitSec) $true }
                function Ui-Exe { 'C:\vmlab\vmlab-ui.exe' }

                $script:fakeExit = "0`n"
                function Invoke-Vm {
                  param([switch]$AllowRetry, [object[]]$ArgumentList, [scriptblock]$ScriptBlock)
                  @{ exit = $script:fakeExit; stdout = 'out'; stderr = '' }
                }
                Invoke-Request -Verb 'exec' -Name 'vm1' -Script '{{dummyScript.Replace("'", "''")}}' -Timeout 60 -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resExecHostile.Replace("'", "''")}}'
                Invoke-Request -Verb 'record-start' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resStartHostile.Replace("'", "''")}}'

                $script:fakeExit = ''
                Invoke-Request -Verb 'exec' -Name 'vm1' -Script '{{dummyScript.Replace("'", "''")}}' -Timeout 60 -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resExecEmpty.Replace("'", "''")}}'

                "z=$nZero;neg=$nNeg;nz=$nNegZero;to=$nTimeout;c=$nCancel;b=$nBusy;nl=$nTrailNl;up=$nUpper;ar=$nArabic;ov=$nOver;h=$nHostile;nu=$nNull;em=$nEmpty"
                """);

            Assert.Equal("z=0;neg=-1;nz=0;to=timeout;c=cancelled;b=no result (VM busy?);nl=unknown;up=unknown;ar=unknown;ov=unknown;h=unknown;nu=unknown;em=unknown", output);

            var hostileObj = JsonNode.Parse(File.ReadAllText(resHostile).TrimStart('\uFEFF'))!.AsObject();
            Assert.True(hostileObj["ok"]!.GetValue<bool>());
            Assert.Equal(0L, hostileObj["frames"]!.GetValue<long>());
            Assert.Equal(0.0, hostileObj["fps"]!.GetValue<double>());
            Assert.Equal(0L, hostileObj["width"]!.GetValue<long>());
            Assert.Equal(0L, hostileObj["height"]!.GetValue<long>());
            Assert.Equal(0.0, hostileObj["seconds"]!.GetValue<double>());
            Assert.Equal(0L, hostileObj["bytes"]!.GetValue<long>());
            Assert.Null(hostileObj["stopReason"]);

            var validObj = JsonNode.Parse(File.ReadAllText(resValid).TrimStart('\uFEFF'))!.AsObject();
            Assert.True(validObj["ok"]!.GetValue<bool>());
            Assert.Equal(120L, validObj["frames"]!.GetValue<long>());
            Assert.Equal(14.5, validObj["fps"]!.GetValue<double>());
            Assert.Equal(1920L, validObj["width"]!.GetValue<long>());
            Assert.Equal(1080L, validObj["height"]!.GetValue<long>());
            Assert.Equal(8.5, validObj["seconds"]!.GetValue<double>());
            Assert.Equal(2048L, validObj["bytes"]!.GetValue<long>());
            Assert.Equal("display_changed", validObj["stopReason"]!.GetValue<string>());

            var execHostileObj = JsonNode.Parse(File.ReadAllText(resExecHostile).TrimStart('\uFEFF'))!.AsObject();
            Assert.Equal("unknown", execHostileObj["exit"]!.GetValue<string>());

            var execEmptyObj = JsonNode.Parse(File.ReadAllText(resExecEmpty).TrimStart('\uFEFF'))!.AsObject();
            Assert.Equal("no result (VM busy?)", execEmptyObj["exit"]!.GetValue<string>());

            var startHostileObj = JsonNode.Parse(File.ReadAllText(resStartHostile).TrimStart('\uFEFF'))!.AsObject();
            Assert.False(startHostileObj["ok"]!.GetValue<bool>());
            Assert.Contains("(unknown)", startHostileObj["error"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
