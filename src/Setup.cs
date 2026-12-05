using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Vmlab;

// vmlab setup --image <vhdx|iso> [--user DOMAIN\name]   (as admin; asks for elevation if needed)
// vmlab uninstall [--purge]
static class Setup
{
    public static int Install(string[] a)
    {
        string? image = Opt(a, "--image"), user = Opt(a, "--user"), userSid = Opt(a, "--user-sid");
        if (image is not null && !File.Exists(image)) throw new FileNotFoundException($"not found: {image}");
        if (!IsAdmin()) return Elevate(["setup", .. a, "--user-sid", WindowsIdentity.GetCurrent().User!.Value]);

        var sid = userSid ?? (user is not null ? new NTAccount(user).Translate(typeof(SecurityIdentifier)).Value : WindowsIdentity.GetCurrent().User!.Value);
        if (image is null && !File.Exists(Paths.Image)) throw new ArgumentException("first setup needs a Windows image: vmlab setup --image <windows.vhdx | windows.iso>");

        if (!ServiceExists("vmms"))
        {
            Say("Hyper-V isn't enabled. Enabling it now...");
            Run("dism.exe", "/online /enable-feature /featurename:Microsoft-Hyper-V-All /all /norestart");
            Say("Restart your PC, then run this setup again.");
            return 0;
        }

        Directory.CreateDirectory(Paths.Data);
        Run("icacls.exe", $"\"{Paths.Data}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F");
        foreach (var d in new[] { "tmp", "clones", "images", "logs" }) Directory.CreateDirectory(Path.Combine(Paths.Data, d));
        Run("icacls.exe", $"\"{Path.Combine(Paths.Data, "logs")}\" /grant *{sid}:(OI)(CI)RX");
        var cfg = Config.Load();
        if (!cfg.AllowedSids.Contains(sid)) cfg.AllowedSids.Add(sid);

        // Build the new image first, so a bad image leaves the current install working.
        string? newImage = null;
        if (image is not null)
        {
            Say("Building the base image from " + image);
            var work = Path.Combine(Paths.Data, "tmp", "setup-" + Guid.NewGuid().ToString("N"));
            ExtractScripts(work);
            newImage = Path.Combine(Paths.Data, "images", "master-new.vhdx");
            var password = "Vm!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            var code = Run("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(work, "build-image.ps1")}\" -Image \"{Path.GetFullPath(image)}\" -Out \"{newImage}\" -Password \"{password}\"", check: false, echo: true);
            try { Directory.Delete(work, true); } catch { }
            if (code != 0) { TryDelete(newImage); throw new InvalidOperationException("building the base image failed (see above). Nothing was changed."); }
            cfg.Password = password;
        }

        if (ServiceExists("vmlab")) { Say("Stopping the vmlab service"); Run("sc.exe", "stop vmlab", check: false); WaitStopped(); }
        Say($"Installing to {Paths.Program}");
        var self = Environment.ProcessPath!;
        Directory.CreateDirectory(Paths.Program);
        try
        {
            if (!string.Equals(Path.GetFullPath(self), Paths.Exe, StringComparison.OrdinalIgnoreCase))
            {
                // vmlab.exe may still be running (an agent's 'vmlab mcp', for example). A running exe can't be
                // overwritten but can be renamed, so move it aside and clean up old copies when they're free.
                foreach (var old in Directory.GetFiles(Paths.Program, "vmlab.exe.*.old")) TryDelete(old);
                if (File.Exists(Paths.Exe)) File.Move(Paths.Exe, $"{Paths.Exe}.{Guid.NewGuid():N}.old");
                File.Copy(self, Paths.Exe, true);
            }
            ExtractScripts(Paths.Scripts);
        }
        catch
        {
            // Don't leave vmlab stopped: start the version that's there again.
            if (ServiceExists("vmlab") && File.Exists(Paths.Exe)) Run("sc.exe", "start vmlab", check: false);
            throw;
        }
        if (newImage is not null)
        {
            foreach (var vm in RunOut("powershell.exe", "-NoProfile -Command \"Get-VM | ? Notes -match '^vmlab(;|$)' | % Name\"").Split('\n', StringSplitOptions.RemoveEmptyEntries))
                Run("powershell.exe", $"-NoProfile -Command \"Stop-VM '{vm.Trim()}' -TurnOff -Force; Remove-VM '{vm.Trim()}' -Force\"", check: false);
            foreach (var f in Directory.GetFiles(Path.Combine(Paths.Data, "clones"))) TryDelete(f);
            if (File.Exists(Paths.Image)) { File.SetAttributes(Paths.Image, FileAttributes.Normal); File.Delete(Paths.Image); }
            File.Move(newImage, Paths.Image);
        }
        cfg.Save();
        Say("Starting the vmlab service");
        if (!ServiceExists("vmlab"))
        {
            Run("sc.exe", $"create vmlab binPath= \"\\\"{Paths.Exe}\\\" service\" start= auto DisplayName= \"vmlab\"");
            Run("sc.exe", "description vmlab \"Creates and runs throwaway Windows VMs for allowed users.\"");
            Run("sc.exe", "failure vmlab reset= 86400 actions= restart/5000/restart/5000/restart/30000");
        }
        Run("sc.exe", "start vmlab");
        AddToPath();
        Say("Done. Open a new terminal and try:  vmlab new");
        return 0;
    }

    public static int Uninstall(string[] a)
    {
        if (!IsAdmin()) return Elevate(["uninstall", .. a]);
        Run("powershell.exe", "-NoProfile -Command \"Get-VM | ? Notes -match '^vmlab(;|$)' | % { Stop-VM $_ -TurnOff -Force; Remove-VM $_ -Force }\"", check: false);
        if (ServiceExists("vmlab")) { Run("sc.exe", "stop vmlab", check: false); WaitStopped(); Run("sc.exe", "delete vmlab", check: false); }
        RemoveFromPath();
        foreach (var f in Directory.Exists(Paths.Data) ? Directory.GetFiles(Path.Combine(Paths.Data, "clones")) : []) TryDelete(f);
        if (a.Contains("--purge") && Directory.Exists(Paths.Data))
        {
            foreach (var f in Directory.GetFiles(Paths.Data, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(Paths.Data, true);
        }
        // The running exe may be the installed one; remove the folder after we exit.
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 >nul & rmdir /s /q \"{Paths.Program}\"") { CreateNoWindow = true, UseShellExecute = false });
        Say(a.Contains("--purge") ? "vmlab removed (including the base image)." : $"vmlab removed. The base image is kept in {Paths.Data} (use --purge to delete it).");
        return 0;
    }

    static void ExtractScripts(string dir)
    {
        Directory.CreateDirectory(dir);
        var asm = typeof(Setup).Assembly;
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith("scripts.")))
        {
            using var s = asm.GetManifestResourceStream(res)!; using var f = File.Create(Path.Combine(dir, res["scripts.".Length..])); s.CopyTo(f);
        }
    }

    static string? Opt(string[] a, string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
    static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    static void Say(string m) => Console.WriteLine(m);
    static void TryDelete(string f) { try { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); } catch { } }
    static bool ServiceExists(string n) => RunOut("sc.exe", $"query {n}").Contains("SERVICE_NAME", StringComparison.OrdinalIgnoreCase);

    static void WaitStopped()
    {
        for (int i = 0; i < 30 && !RunOut("sc.exe", "query vmlab").Contains("STOPPED"); i++) Thread.Sleep(500);
    }

    // Re-run elevated (one UAC prompt) and stream its output here.
    static int Elevate(string[] args)
    {
        var log = Path.Combine(Path.GetTempPath(), $"vmlab-setup-{Guid.NewGuid():N}.log");
        var argLine = string.Join(" ", args.Select(x => $"\"{x}\"")) + $" --log \"{log}\"";
        Console.WriteLine("Asking for administrator permission...");
        Process p;
        try { p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, argLine) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!; }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("administrator permission is needed for setup"); }
        long pos = 0;
        while (true)
        {
            bool done = p.WaitForExit(500);
            if (File.Exists(log))
            {
                using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fs.Seek(pos, SeekOrigin.Begin); using var sr = new StreamReader(fs); var text = sr.ReadToEnd(); pos = fs.Position; Console.Write(text);
            }
            if (done) break;
        }
        TryDelete(log);
        return p.ExitCode;
    }

    public static void RedirectIfLogging(string[] args)
    {
        var log = Opt(args, "--log");
        if (log is null) return;
        var w = new StreamWriter(new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        Console.SetOut(w); Console.SetError(w);
    }

    static int Run(string exe, string args, bool check = true, bool echo = false)
    {
        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        p.OutputDataReceived += (_, e) => { if (echo && e.Data is { Length: > 0 }) Console.WriteLine("  " + e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) Console.WriteLine("  " + e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine(); p.WaitForExit();
        if (check && p.ExitCode != 0) throw new InvalidOperationException($"{exe} {args} failed ({p.ExitCode})");
        return p.ExitCode;
    }

    static string RunOut(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var o = p.StandardOutput.ReadToEnd(); p.WaitForExit(); return o;
    }

    static void AddToPath()
    {
        var path = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? "";
        if (!path.Split(';').Any(x => x.TrimEnd('\\').Equals(Paths.Program, StringComparison.OrdinalIgnoreCase)))
            Environment.SetEnvironmentVariable("Path", path.TrimEnd(';') + ";" + Paths.Program, EnvironmentVariableTarget.Machine);
    }

    static void RemoveFromPath()
    {
        var path = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? "";
        var kept = path.Split(';').Where(x => x.Length > 0 && !x.TrimEnd('\\').Equals(Paths.Program, StringComparison.OrdinalIgnoreCase));
        Environment.SetEnvironmentVariable("Path", string.Join(";", kept), EnvironmentVariableTarget.Machine);
    }
}
