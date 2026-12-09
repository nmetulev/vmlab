using System.Xml.Linq;
using Xunit;

namespace Vmlab.Tests;

public class GuestAccounts
{
    static readonly string Scripts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "scripts"));
    static readonly XNamespace UnattendNs = "urn:schemas-microsoft-com:unattend";

    [Fact]
    public void UnattendCreatesStandardUserDesktopAndSeparateAdminAccount()
    {
        var templatePath = Path.Combine(Scripts, "unattend.xml").Replace("'", "''");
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

    [Theory]
    [InlineData("build-image.ps1")]
    [InlineData("vmlab-core.ps1")]
    [InlineData("guest-helper.ps1")]
    [InlineData("job-worker.ps1")]
    public void ShippedPowerShellScriptsParseCleanly(string script)
    {
        var path = Path.Combine(Scripts, script).Replace("'", "''");
        var errors = Ps.Run("vmlab-core.ps1", "Admin-User",
            $"$e = $null; $null = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$e); $e.Count");
        Assert.Equal("0", errors);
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
    public void ReparsePointGuardsBlockJunctionsInPathsAndPullFile()
    {
        var corePath = Path.Combine(Scripts, "vmlab-core.ps1");
        var coreText = File.ReadAllText(corePath);
        var initMatch = System.Text.RegularExpressions.Regex.Match(coreText, @"\$script:GuestClientInit\s*=\s*@'\r?\n([\s\S]*?)\r?\n'@");
        Assert.True(initMatch.Success);

        var dir = Directory.CreateTempSubdirectory("vmlab-reparse-").FullName;
        var target = Directory.CreateTempSubdirectory("vmlab-reparse-target-").FullName;
        var link = Path.Combine(dir, "rec-link");
        try
        {
            File.WriteAllText(Path.Combine(target, "secret.txt"), "top-secret");
            File.WriteAllText(Path.Combine(dir, "plain.txt"), "ok");
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
            Assert.True(Directory.Exists(link));

            var initFile = Path.Combine(dir, "init.ps1");
            File.WriteAllText(initFile, initMatch.Groups[1].Value);
            var dst = Path.Combine(dir, "pulled.txt");

            var check = Ps.Run("vmlab-core.ps1", "Pull-File", $$"""
                . '{{initFile.Replace("'", "''")}}'
                $Name = 'vm1'; $sessions = @{ vm1 = 's1' }; $vmSessionMeta = @{ vm1 = @{} }
                function Session { 's1' }
                function Remove-PSSession($s) { }
                function Get-HostFileBudget($f) { 64MB }
                function Invoke-Command { param($Session, $ArgumentList, $ErrorAction, $ScriptBlock) & $ScriptBlock @ArgumentList }
                $plainOk = $true; try { Assert-NoReparsePointInPath '{{Path.Combine(dir, "plain.txt").Replace("'", "''")}}' } catch { $plainOk = $false }
                $linkBlocked = $false; try { Assert-NoReparsePointInPath '{{Path.Combine(link, "secret.txt").Replace("'", "''")}}' } catch { $linkBlocked = $_.Exception.Message -like '*reparse point*' }
                $pullBlocked = $false; try { Pull-File '{{Path.Combine(link, "secret.txt").Replace("'", "''")}}' '{{dst.Replace("'", "''")}}' -NoReparsePoint } catch { $pullBlocked = $_.Exception.Message -like '*reparse point*' }
                "plain=$plainOk;link=$linkBlocked;pull=$pullBlocked;dstLen=$((Get-Item -LiteralPath '{{dst.Replace("'", "''")}}').Length)"
                """);
            Assert.Equal("plain=True;link=True;pull=True;dstLen=0", check);
        }
        finally
        {
            if (Directory.Exists(link)) try { Directory.Delete(link, false); } catch { }
            try { Directory.Delete(dir, true); } catch { }
            try { Directory.Delete(target, true); } catch { }
        }
    }

    [Fact]
    public void RecorderWatchesReadOnlyCancelStopFile() =>
        Assert.Equal(@"C:\vmlab\cancel\record.stop", VmlabUi.Recorder.StopFile);
}
