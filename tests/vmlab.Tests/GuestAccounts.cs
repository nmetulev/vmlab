using System.Xml.Linq;
using Xunit;

namespace Vmlab.Tests;

public class GuestAccounts
{
    static readonly XNamespace UnattendNs = "urn:schemas-microsoft-com:unattend";

    static string GuestInitText()
    {
        var coreText = File.ReadAllText(Path.Combine(Ps.Scripts, "vmlab-core.ps1"));
        var initMatch = System.Text.RegularExpressions.Regex.Match(coreText, @"\$script:GuestClientInit\s*=\s*@'\r?\n([\s\S]*?)\r?\n'@");
        Assert.True(initMatch.Success);
        return initMatch.Groups[1].Value;
    }

    [Fact]
    public void UnattendCreatesStandardUserDesktopAndSeparateAdminAccount()
    {
        var templatePath = Path.Combine(Ps.Scripts, "unattend.xml").Replace("'", "''");
        var xml = Ps.Run("build-image.ps1", "New-Unattend",
            $"New-Unattend (Get-Content -LiteralPath '{templatePath}' -Raw) 'Adm&<1>' 'Usr&<2>' 'amd64' 'Pacific Standard Time' 'en-US'");

        Assert.DoesNotContain("__ADMIN_PASSWORD__", xml);
        Assert.DoesNotContain("__USER_PASSWORD__", xml);
        Assert.DoesNotContain("__PASSWORD__", xml);
        Assert.DoesNotContain("__ARCH__", xml);
        Assert.DoesNotContain("__TIMEZONE__", xml);
        Assert.DoesNotContain("__LANG__", xml);

        var doc = XDocument.Parse(xml);
        var accounts = doc.Descendants(UnattendNs + "LocalAccount")
            .ToDictionary(
                a => a.Element(UnattendNs + "Name")!.Value,
                a => (Group: a.Element(UnattendNs + "Group")!.Value, Password: a.Element(UnattendNs + "Password")!.Element(UnattendNs + "Value")!.Value));

        Assert.Equal(2, accounts.Count);
        Assert.Equal(("Users", "Usr&<2>"), accounts["vmlab"]);
        Assert.Equal(("Administrators", "Adm&<1>"), accounts["vmlab-admin"]);

        var autoLogon = doc.Descendants(UnattendNs + "AutoLogon").Single();
        Assert.Equal("true", autoLogon.Element(UnattendNs + "Enabled")!.Value);
        Assert.Equal("vmlab", autoLogon.Element(UnattendNs + "Username")!.Value);
        Assert.Equal("Usr&<2>", autoLogon.Element(UnattendNs + "Password")!.Element(UnattendNs + "Value")!.Value);

        // FirstLogonCommands must be absent: on Standard User AutoLogon it prompts for UAC before the desktop loads.
        Assert.Empty(doc.Descendants(UnattendNs + "FirstLogonCommands"));
    }

    [Fact]
    public void BuildImageGeneratesDistinctRandomPasswords()
    {
        var p1 = Ps.Run("build-image.ps1", "New-RandomPassword", "New-RandomPassword");
        var p2 = Ps.Run("build-image.ps1", "New-RandomPassword", "New-RandomPassword");
        Assert.StartsWith("Vm!", p1);
        Assert.StartsWith("Vm!", p2);
        Assert.Equal(27, p1.Length);
        Assert.NotEqual(p1, p2);
    }

    [Fact]
    public void RemoveUnattendFilesDeletesAllPathsAndThrowsWhenLocked()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-unattend-").FullName;
        try
        {
            var a = Path.Combine(dir, "unattend1.xml");
            var b = Path.Combine(dir, "unattend2.xml");
            var missing = Path.Combine(dir, "missing.xml");
            File.WriteAllText(a, "<unattend/>");
            File.WriteAllText(b, "<unattend/>");

            Ps.Run("build-image.ps1", "Remove-UnattendFiles",
                $"Remove-UnattendFiles @('{a.Replace("'", "''")}','{b.Replace("'", "''")}','{missing.Replace("'", "''")}')");
            Assert.False(File.Exists(a));
            Assert.False(File.Exists(b));

            // Locked file must fail loudly instead of being silently ignored.
            var locked = Path.Combine(dir, "locked.xml");
            File.WriteAllText(locked, "<unattend/>");
            using (var fs = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var res = Ps.Run("build-image.ps1", "Remove-UnattendFiles",
                    $"try {{ Remove-UnattendFiles @('{locked.Replace("'", "''")}'); 'no-throw' }} catch {{ $_.Exception.Message }}");
                Assert.Contains("Failed to remove answer file", res);
            }
            Assert.True(File.Exists(locked));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData("([pscustomobject]@{ file = 'a.vhdx'; password = 'p'; adminUser = 'vmlab-admin' })", "vmlab-admin")]
    [InlineData("([pscustomobject]@{ file = 'a.vhdx'; password = 'p'; adminUser = ' vmlab-admin ' })", "vmlab-admin")]
    [InlineData("([pscustomobject]@{ file = 'a.vhdx'; password = 'p'; adminUser = 'vmlab' })", "vmlab")]
    [InlineData("([pscustomobject]@{ file = 'a.vhdx'; password = 'p' })", "vmlab")]
    [InlineData("([pscustomobject]@{ file = 'a.vhdx'; password = 'p'; adminUser = $null })", "vmlab")]
    [InlineData("([pscustomobject]@{ file = 'a.vhdx'; password = 'p'; adminUser = '' })", "vmlab")]
    [InlineData("([pscustomobject]@{ file = 'a.vhdx'; password = 'p'; adminUser = '   ' })", "vmlab")]
    public void CoreResolvesAdminUserWithBackwardsCompatibleDefault(string infoExpr, string expected) =>
        Assert.Equal(expected, Ps.Run("vmlab-core.ps1", "Admin-User", $"Admin-User {infoExpr}"));

    [Fact]
    public void BuildImageNativeHelpersSurviveStderrUnderStopAndRetryHiveUnload()
    {
        var buildPath = Path.Combine(Ps.Scripts, "build-image.ps1").Replace("'", "''");
        var code = $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [Management.Automation.Language.Parser]::ParseFile('{{buildPath}}', [ref]$null, [ref]$null)
            foreach ($fn in 'Invoke-NativeChecked', 'Invoke-RegUnload', 'Remove-OfflineDefaultOneDrive') {
              . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
            }
            # 1) Exit 0 with stderr must NOT throw under ErrorActionPreference=Stop
            Invoke-NativeChecked 'cmd.exe' @('/c', 'echo nonfatal-warn 1>&2 & exit 0')
            $okWarn = $true
            # 2) Non-zero exit throws with exit code and stderr
            $failMsg = ''
            try { Invoke-NativeChecked 'cmd.exe' @('/c', 'echo fatal-err 1>&2 & exit 5') } catch { $failMsg = $_.Exception.Message }
            # 3) Invoke-RegUnload retries past transient native stderr errors under ErrorActionPreference=Stop
            $script:calls = 0; $script:sleeps = 0
            function Start-Sleep { param($Seconds) $script:sleeps++ }
            function reg {
              param([Parameter(ValueFromRemainingArguments)]$a)
              $script:calls++
              if ($script:calls -lt 3) { & cmd.exe /c 'echo Access is denied. 1>&2 & exit 1' }
              else { & cmd.exe /c 'exit 0' }
            }
            $okUnload = Invoke-RegUnload 'HKU\TEST_HIVE' 5 -ThrowOnFailure -RegExe 'reg'
            $retried = $script:calls; $retrySleeps = $script:sleeps
            # 4) Invoke-RegUnload -ThrowOnFailure throws when all attempts fail
            function reg { param([Parameter(ValueFromRemainingArguments)]$a) & cmd.exe /c 'echo busy 1>&2 & exit 1' }
            $exhausted = ''
            try { $null = Invoke-RegUnload 'HKU\TEST_HIVE' 2 -ThrowOnFailure -RegExe 'reg' } catch { $exhausted = $_.Exception.Message }
            # 5) Remove-OfflineDefaultOneDrive with LoadedKey skips load/unload (single hive mount)
            $script:odCalls = [System.Collections.Generic.List[string]]::new()
            function reg { param([Parameter(ValueFromRemainingArguments)]$a) $script:odCalls.Add(($a -join ' ')); $global:LASTEXITCODE = 0 }
            Remove-OfflineDefaultOneDrive 'X:\' 'HKU\VMLAB_DEF_TEST' -RegExe 'reg'
            $odNoLoad = ($script:odCalls.Count -eq 2) -and ($script:odCalls[0] -like 'delete HKU\VMLAB_DEF_TEST*') -and ($script:odCalls[1] -like 'delete HKU\VMLAB_DEF_TEST*')
            "okWarn=$okWarn;failCode=$($failMsg -like '*failed (5)*fatal-err*');okUnload=$okUnload;retried=$retried;sleeps=$retrySleeps;exhausted=$($exhausted -like '*failed after 2 attempts*');odNoLoad=$odNoLoad"
            """;
        Assert.Equal("okWarn=True;failCode=True;okUnload=True;retried=3;sleeps=2;exhausted=True;odNoLoad=True", Ps.RunCode(code));
    }

    [Fact]
    public void GuestPipeSecurityGrantsSystemAndAdminsFullControlAndCurrentUserReadWriteOnly()
    {
        var script = @"
          $sec = New-GuestPipeSecurity
          $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
          $rules = @($sec.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]))
          $sysFull   = @($rules | Where-Object { $_.IdentityReference.Value -eq 'S-1-5-18' -and $_.PipeAccessRights -eq [System.IO.Pipes.PipeAccessRights]::FullControl -and $_.AccessControlType -eq 'Allow' }).Count
          $admFull   = @($rules | Where-Object { $_.IdentityReference.Value -eq 'S-1-5-32-544' -and $_.PipeAccessRights -eq [System.IO.Pipes.PipeAccessRights]::FullControl -and $_.AccessControlType -eq 'Allow' }).Count
          $rwSync    = [System.IO.Pipes.PipeAccessRights]::ReadWrite -bor [System.IO.Pipes.PipeAccessRights]::Synchronize
          $meRwOnly  = @($rules | Where-Object { $_.IdentityReference.Value -eq $me -and $_.PipeAccessRights -eq $rwSync -and ($_.PipeAccessRights -band [System.IO.Pipes.PipeAccessRights]::CreateNewInstance) -eq 0 -and $_.AccessControlType -eq 'Allow' }).Count
          ""count=$($rules.Count);sys=$sysFull;adm=$admFull;me=$meRwOnly"""
        ;
        Assert.Equal("count=3;sys=1;adm=1;me=1", Ps.Run("guest-helper.ps1", "New-GuestPipeSecurity", script));
    }

    [Fact]
    public void ReparsePointGuardsAndHandleVerifiedIoBlockJunctionsAndOversize()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-reparse-").FullName;
        var target = Directory.CreateTempSubdirectory("vmlab-reparse-target-").FullName;
        var link = Path.Combine(dir, "rec-link");
        try
        {
            var secretPath = Path.Combine(target, "secret.txt");
            var plainPath = Path.Combine(dir, "plain.txt");
            var writePlainPath = Path.Combine(dir, "written.txt");
            var bigPath = Path.Combine(dir, "big.txt");
            File.WriteAllText(secretPath, "top-secret");
            File.WriteAllText(plainPath, "ok-plain");
            File.WriteAllText(bigPath, new string('x', 128));
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
            Assert.True(Directory.Exists(link));

            var initFile = Path.Combine(dir, "init.ps1");
            File.WriteAllText(initFile, GuestInitText());
            var dstOk = Path.Combine(dir, "pulled-ok.txt");
            var dstBlocked = Path.Combine(dir, "pulled-blocked.txt");

            var check = Ps.Run("vmlab-core.ps1", "Pull-File", $$"""
                $script:GuestClientInit = Get-Content -LiteralPath '{{initFile.Replace("'", "''")}}' -Raw
                . ([scriptblock]::Create($script:GuestClientInit))
                $Name = 'vm1'; $sessions = @{ vm1 = 's1' }; $vmSessionMeta = @{ vm1 = @{} }
                $script:invokes = 0; $script:removals = 0
                function Session { 's1' }
                function Remove-PSSession($s) { $script:removals++ }
                function Get-HostFileBudget($f) { 64MB }
                function Invoke-Command { param($Session, $ArgumentList, $ErrorAction, $ScriptBlock) $script:invokes++; & $ScriptBlock @ArgumentList }

                # Path-based reparse checks: plain allowed; direct junction, child file, and non-existent leaf rejected
                $plainOk = $true; try { Assert-NoReparsePointInPath '{{plainPath.Replace("'", "''")}}' } catch { $plainOk = $false }
                $directBlocked = $false; try { Assert-NoReparsePointInPath '{{link.Replace("'", "''")}}' } catch { $directBlocked = $_.Exception.Message -like '*reparse point*' }
                $childBlocked = $false; try { Assert-NoReparsePointInPath '{{Path.Combine(link, "secret.txt").Replace("'", "''")}}' } catch { $childBlocked = $_.Exception.Message -like '*reparse point*' }
                $missingLeafBlocked = $false; try { Assert-NoReparsePointInPath '{{Path.Combine(link, "nested", "new.txt").Replace("'", "''")}}' } catch { $missingLeafBlocked = $_.Exception.Message -like '*reparse point*' }

                # Drive-root and nested directory creation (H1: Ensure-GuestDir must succeed on drive roots like 'C:\' in PS 5.1)
                $driveRoot = [IO.Path]::GetPathRoot('{{plainPath.Replace("'", "''")}}')
                $driveRootOk = $true; try { Ensure-GuestDir $driveRoot } catch { $driveRootOk = $false }
                $nestedNewDir = '{{Path.Combine(dir, "a", "b").Replace("'", "''")}}'
                Ensure-GuestDir $nestedNewDir
                $nestedCreated = Test-Path -LiteralPath $nestedNewDir -PathType Container
                $dirJuncBlocked = $false; try { Ensure-GuestDir '{{Path.Combine(link, "sub").Replace("'", "''")}}' } catch { $dirJuncBlocked = $_.Exception.Message -like '*reparse point*' }

                # Handle-verified OpenFileNoReparse (create, shorter overwrite truncation, BOM strip, junction rejection, BY_HANDLE_FILE_INFORMATION size)
                $fsW = [VmlabAdminNet]::OpenFileNoReparse('{{writePlainPath.Replace("'", "''")}}', $true)
                try { $b = [Text.Encoding]::UTF8.GetBytes('hello-safe-longer-text'); $fsW.Write($b, 0, $b.Length) } finally { $fsW.Dispose() }
                $fsW2 = [VmlabAdminNet]::OpenFileNoReparse('{{writePlainPath.Replace("'", "''")}}', $true)
                try { $b = [byte[]]@(0xEF, 0xBB, 0xBF) + [Text.Encoding]::UTF8.GetBytes('short'); $fsW2.Write($b, 0, $b.Length) } finally { $fsW2.Dispose() }
                $readBack = [VmlabAdminNet]::ReadTextBoundedNoReparse('{{writePlainPath.Replace("'", "''")}}', 64)
                $readJuncBlocked = $false; try { $null = [VmlabAdminNet]::ReadTextBoundedNoReparse('{{Path.Combine(link, "secret.txt").Replace("'", "''")}}', 64) } catch { $readJuncBlocked = $_.Exception.Message -like '*reparse point*' }
                $bhfiType = [VmlabAdminNet].GetNestedType('BY_HANDLE_FILE_INFORMATION', [Reflection.BindingFlags]'NonPublic')
                $bhfiSize = [Runtime.InteropServices.Marshal]::SizeOf([Activator]::CreateInstance($bhfiType))
                $fdiType = [VmlabAdminNet].GetNestedType('FILE_DISPOSITION_INFO', [Reflection.BindingFlags]'NonPublic')
                $fdiSize = [Runtime.InteropServices.Marshal]::SizeOf([Activator]::CreateInstance($fdiType))
                $nulBlocked = $false; try { $null = [VmlabAdminNet]::OpenFileNoReparse('\\.\NUL', $false) } catch { $nulBlocked = $_.Exception.Message -like '*non-disk*' }
                $delJunc = [VmlabAdminNet]::DeleteFileNoReparse('{{Path.Combine(link, "secret.txt").Replace("'", "''")}}')
                $delDir = [VmlabAdminNet]::DeleteFileNoReparse('{{dir.Replace("'", "''")}}')
                $bigBlocked = $false; try { $null = [VmlabAdminNet]::ReadTextBoundedNoReparse('{{bigPath.Replace("'", "''")}}', 64) } catch { $bigBlocked = $_.Exception.Message -like '*size limit*' }
                $writeExistingBlocked = $false; try { $null = [VmlabAdminNet]::OpenFileNoReparse('{{Path.Combine(link, "secret.txt").Replace("'", "''")}}', $true) } catch { $writeExistingBlocked = $_.Exception.Message -like '*reparse point*' }
                $writeNewBlocked = $false; try { $null = [VmlabAdminNet]::OpenFileNoReparse('{{Path.Combine(link, "brandnew.txt").Replace("'", "''")}}', $true) } catch { $writeNewBlocked = $_.Exception.Message -like '*reparse point*' }
                $secretIntact = (Get-Content -LiteralPath '{{secretPath.Replace("'", "''")}}' -Raw) -eq 'top-secret'
                $noStrayNew = -not (Test-Path -LiteralPath '{{Path.Combine(target, "brandnew.txt").Replace("'", "''")}}')

                # Pull-File -NoReparsePoint happy path + fast-fail on junction (1 invoke, 0 Remove-PSSession)
                Pull-File '{{plainPath.Replace("'", "''")}}' '{{dstOk.Replace("'", "''")}}' -NoReparsePoint
                $pulledText = Get-Content -LiteralPath '{{dstOk.Replace("'", "''")}}' -Raw
                $script:invokes = 0; $script:removals = 0
                $pullBlocked = $false; try { Pull-File '{{Path.Combine(link, "secret.txt").Replace("'", "''")}}' '{{dstBlocked.Replace("'", "''")}}' -NoReparsePoint } catch { $pullBlocked = $_.Exception.Message -like '*reparse point*' }
                "plain=$plainOk;direct=$directBlocked;child=$childBlocked;missingLeaf=$missingLeafBlocked;driveRoot=$driveRootOk;nested=$nestedCreated;dirJunc=$dirJuncBlocked;readBack=$readBack;readJunc=$readJuncBlocked;bhfi=$bhfiSize;fdi=$fdiSize;nul=$nulBlocked;delJunc=$delJunc;delDir=$delDir;big=$bigBlocked;wExist=$writeExistingBlocked;wNew=$writeNewBlocked;secret=$secretIntact;noStray=$noStrayNew;pulled=$pulledText;pullBlk=$pullBlocked;inv=$script:invokes;rem=$script:removals;dstLen=$((Get-Item -LiteralPath '{{dstBlocked.Replace("'", "''")}}').Length)"
                """);
            Assert.Equal("plain=True;direct=True;child=True;missingLeaf=True;driveRoot=True;nested=True;dirJunc=True;readBack=short;readJunc=True;bhfi=52;fdi=1;nul=True;delJunc=False;delDir=False;big=True;wExist=True;wNew=True;secret=True;noStray=True;pulled=ok-plain;pullBlk=True;inv=1;rem=0;dstLen=0", check);
        }
        finally
        {
            if (Directory.Exists(link)) try { Directory.Delete(link, false); } catch { }
            try { Directory.Delete(dir, true); } catch { }
            try { Directory.Delete(target, true); } catch { }
        }
    }

    [Fact]
    public void ClearRecordingFilesRemovesKnownFlatFilesAndPreservesJunctionsAndSubdirs()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-clearrec-").FullName;
        var outside = Directory.CreateTempSubdirectory("vmlab-clearrec-out-").FullName;
        var rec = Path.Combine(dir, "rec");
        var recAllowlisted = Path.Combine(dir, "rec-allowlisted");
        var juncInRec = Path.Combine(rec, "junc");
        var juncStop = Path.Combine(recAllowlisted, "stop");
        var juncRec = Path.Combine(dir, "rec-junc");
        try
        {
            Directory.CreateDirectory(rec);
            Directory.CreateDirectory(Path.Combine(rec, "sub"));
            foreach (var f in new[] { "started", "recording.mp4", "result.json", "result.json.tmp", "stop", "other.txt" })
                File.WriteAllText(Path.Combine(rec, f), "x");
            File.WriteAllText(Path.Combine(rec, "sub", "keep.txt"), "keep");
            File.WriteAllText(Path.Combine(outside, "started"), "canary");

            // Allowlisted filenames that are a junction ('stop') or directory ('result.json') must not be deleted.
            Directory.CreateDirectory(recAllowlisted);
            Directory.CreateDirectory(Path.Combine(recAllowlisted, "result.json"));
            File.WriteAllText(Path.Combine(recAllowlisted, "result.json", "inside.txt"), "stay");
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncInRec}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncStop}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncRec}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();

            var initFile = Path.Combine(dir, "init.ps1");
            File.WriteAllText(initFile, GuestInitText());

            Ps.RunCode($$"""
                . '{{initFile.Replace("'", "''")}}'
                Clear-RecordingFiles '{{rec.Replace("'", "''")}}'
                Clear-RecordingFiles '{{recAllowlisted.Replace("'", "''")}}'
                Clear-RecordingFiles '{{juncRec.Replace("'", "''")}}'
                """);

            foreach (var f in new[] { "started", "recording.mp4", "result.json", "result.json.tmp", "stop" })
                Assert.False(File.Exists(Path.Combine(rec, f)));
            Assert.True(File.Exists(Path.Combine(rec, "other.txt")));
            Assert.True(File.Exists(Path.Combine(rec, "sub", "keep.txt")));
            Assert.True(Directory.Exists(juncStop));
            Assert.True(File.Exists(Path.Combine(recAllowlisted, "result.json", "inside.txt")));
            Assert.Equal("canary", File.ReadAllText(Path.Combine(outside, "started")));
        }
        finally
        {
            if (Directory.Exists(juncInRec)) try { Directory.Delete(juncInRec, false); } catch { }
            if (Directory.Exists(juncStop)) try { Directory.Delete(juncStop, false); } catch { }
            if (Directory.Exists(juncRec)) try { Directory.Delete(juncRec, false); } catch { }
            try { Directory.Delete(dir, true); } catch { }
            try { Directory.Delete(outside, true); } catch { }
        }
    }

    [Fact]
    public void ModifyChildrenAclDeniesWriteAttributesAndDeleteOnFolderItself()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-acl-").FullName;
        try
        {
            var initFile = Path.Combine(dir, "init.ps1");
            File.WriteAllText(initFile, GuestInitText());
            var target = Path.Combine(dir, "rec");
            Directory.CreateDirectory(target);

            // Capture the DirectorySecurity built by Set-ProtectedDirAcl for 'ModifyChildren' without requiring admin SetOwner.
            var check = Ps.RunCode($$"""
                . '{{initFile.Replace("'", "''")}}'
                $script:captured = $null
                function Set-Acl { param($LiteralPath, $AclObject) $script:captured = $AclObject }
                Set-ProtectedDirAcl '{{target.Replace("'", "''")}}' 'ModifyChildren'
                $rules = @($script:captured.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]))
                $usrRules = @($rules | Where-Object { $_.IdentityReference.Value -eq 'S-1-5-32-545' })
                $folderRule = $usrRules | Where-Object { $_.InheritanceFlags -eq 'None' -and $_.PropagationFlags -eq 'None' } | Select-Object -First 1
                $childRule  = $usrRules | Where-Object { $_.PropagationFlags -eq 'InheritOnly' } | Select-Object -First 1
                $hasCreate  = $null -ne $folderRule -and (($folderRule.FileSystemRights -band ([System.Security.AccessControl.FileSystemRights]::WriteData -bor [System.Security.AccessControl.FileSystemRights]::AppendData -bor [System.Security.AccessControl.FileSystemRights]::ReadAndExecute)) -eq ([System.Security.AccessControl.FileSystemRights]::WriteData -bor [System.Security.AccessControl.FileSystemRights]::AppendData -bor [System.Security.AccessControl.FileSystemRights]::ReadAndExecute))
                $noWriteAttr = $null -ne $folderRule -and (($folderRule.FileSystemRights -band [System.Security.AccessControl.FileSystemRights]::WriteAttributes) -eq 0)
                $noDelete    = $null -ne $folderRule -and (($folderRule.FileSystemRights -band [System.Security.AccessControl.FileSystemRights]::Delete) -eq 0)
                $childMod    = $null -ne $childRule -and (($childRule.FileSystemRights -band [System.Security.AccessControl.FileSystemRights]::Modify) -eq [System.Security.AccessControl.FileSystemRights]::Modify)
                "protected=$($script:captured.AreAccessRulesProtected);usrCount=$($usrRules.Count);create=$hasCreate;noWa=$noWriteAttr;noDel=$noDelete;childMod=$childMod"
                """);
            Assert.Equal("protected=True;usrCount=2;create=True;noWa=True;noDel=True;childMod=True", check);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void RecorderShouldStopDetectsPrimaryAndLegacyStopFiles()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-recstop-").FullName;
        try
        {
            var primary = Path.Combine(dir, "cancel", "record.stop");
            var recDir = Path.Combine(dir, "rec");
            Directory.CreateDirectory(Path.GetDirectoryName(primary)!);
            Directory.CreateDirectory(recDir);

            Assert.Equal(@"C:\vmlab\cancel\record.stop", VmlabUi.Recorder.StopFile);
            Assert.False(VmlabUi.Recorder.ShouldStop(primary, recDir));

            File.WriteAllText(primary, "1");
            Assert.True(VmlabUi.Recorder.ShouldStop(primary, recDir));
            File.Delete(primary);
            Assert.False(VmlabUi.Recorder.ShouldStop(primary, recDir));

            File.WriteAllText(Path.Combine(recDir, "stop"), "1");
            Assert.True(VmlabUi.Recorder.ShouldStop(primary, recDir));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
