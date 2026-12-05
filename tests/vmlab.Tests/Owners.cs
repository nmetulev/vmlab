using System.Diagnostics;
using Xunit;

namespace Vmlab.Tests;

// Runs functions straight out of the shipped PowerShell scripts, in Windows PowerShell like the service does.
static class Ps
{
    static readonly string Scripts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "scripts"));

    public static string Run(string script, string function, string call)
    {
        var code = $"$ErrorActionPreference = 'Stop'; $ast = [Management.Automation.Language.Parser]::ParseFile('{Path.Combine(Scripts, script)}', [ref]$null, [ref]$null); " +
                   $". ([scriptblock]::Create($ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq '{function}' }}, $true).Extent.Text)); {call}";
        var psi = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var x in new[] { "-NoProfile", "-NonInteractive", "-Command", code }) psi.ArgumentList.Add(x);
        psi.Environment.Remove("PSModulePath");
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd(); p.WaitForExit();
        Assert.True(p.ExitCode == 0 && e.Length == 0, e);
        return o.Trim();
    }
}

public class Owners
{
    const string Alice = "S-1-5-21-1-2-3-1001", Bob = "S-1-5-21-1-2-3-1002";

    [Theory]
    [InlineData($"vmlab;{Alice}", Alice, "false", false, "True")]   // own VM
    [InlineData($"vmlab;{Bob}", Alice, "false", false, "False")]    // someone else's
    [InlineData($"vmlab;{Bob}", Alice, "false", true, "False")]     // not an admin
    [InlineData($"vmlab;{Bob}", Alice, "true", true, "True")]       // elevated admin, by name
    [InlineData($"vmlab;{Bob}", Alice, "true", false, "False")]     // admins' list/rm --all still only show their own
    [InlineData("vmlab", Alice, "false", false, "True")]            // made by vmlab 0.2: shared
    [InlineData("", Alice, "true", true, "False")]                  // not a vmlab VM
    [InlineData("my vm", Alice, "true", true, "False")]
    [InlineData($"vmlab;{Alice}", "", "false", false, "False")]     // no caller
    public void OnlyTheCreatorUsesAVm(string notes, string caller, string admin, bool allowAdmin, string expected) =>
        Assert.Equal(expected, Ps.Run("vmlab-core.ps1", "Test-Owner", $"Test-Owner '{notes}' '{caller}' '{admin}'{(allowAdmin ? " -AllowAdmin" : "")}"));
}
