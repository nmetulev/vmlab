using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Vmlab;

// Internal Windows Installer custom-action hooks (setup --msi-postinstall / --msi-uninstall) and shared host helpers.
static partial class Setup
{
    internal sealed record MsiOptions(
        string? User,
        string? UserSid,
        bool? Standby,
        bool MsiPostInstall = false,
        bool MsiUninstall = false,
        bool Purge = false,
        string? MsiInstallerSid = null,
        bool MsiIsUpgrade = false,
        int? MsiUiLevel = null,
        bool MsiIsReinstall = false);

    [GeneratedRegex(@"^S-1-5-21-[0-9]+-[0-9]+-[0-9]+-([0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex DomainUserSidRx();

    [GeneratedRegex(@"^S-1-12-1-[0-9]+-[0-9]+-[0-9]+-[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EntraUserSidRx();

    const uint WtsInvalidSessionId = 0xFFFFFFFF;
    const int WtsStateActive = 0;
    const int SidTypeUser = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct WtsSessionInfoW
    {
        public uint SessionId;
        public nint WinStationName;
        public int State;
    }

    // Verifies the SID resolves to an actual user account (SidTypeUser == 1), rejecting custom local/AD groups.
    internal static unsafe bool IsSidTypeUser(string sid)
    {
        try
        {
            var parsed = new SecurityIdentifier(sid);
            var bytes = new byte[parsed.BinaryLength];
            parsed.GetBinaryForm(bytes, 0);
            uint nameLen = 256, domLen = 256;
            ushort* nameBuf = stackalloc ushort[256];
            ushort* domBuf = stackalloc ushort[256];
            fixed (byte* pSid = bytes)
            {
                if (LookupAccountSidW(null, pSid, nameBuf, ref nameLen, domBuf, ref domLen, out int use))
                    return use == SidTypeUser;
                if (Marshal.GetLastWin32Error() == 122 && nameLen > 0 && domLen > 0 && nameLen <= 4096 && domLen <= 4096)
                {
                    var nArr = new ushort[nameLen];
                    var dArr = new ushort[domLen];
                    fixed (ushort* np = nArr)
                    fixed (ushort* dp = dArr)
                    {
                        if (LookupAccountSidW(null, pSid, np, ref nameLen, dp, ref domLen, out use))
                            return use == SidTypeUser;
                    }
                }
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    // Restricts allowed SIDs to individual local/AD user accounts (RID 500 or >= 1000, excluding domain
    // group RIDs 512-999) and 4-subauthority Entra ID user SIDs (S-1-12-1-a-b-c-d). When isSidTypeUser is
    // provided, also verifies LookupAccountSidW reports SidTypeUser (rejecting custom local/AD groups).
    internal static bool IsAllowedUserSid(string? sid, Func<string, bool>? isSidTypeUser = null)
    {
        if (!TryNormalizeSid(sid, out var normalized)) return false;
        bool shapeOk;
        var m = DomainUserSidRx().Match(normalized);
        if (m.Success)
            shapeOk = uint.TryParse(m.Groups[1].Value, out var rid) && (rid == 500 || rid >= 1000);
        else
            shapeOk = EntraUserSidRx().IsMatch(normalized);
        if (!shapeOk) return false;
        return isSidTypeUser is null || isSidTypeUser(normalized);
    }

    internal static string? ResolveMsiTargetSid(
        string? user,
        string? userSid,
        string? installerSid,
        bool isUpgrade,
        bool hasExistingAllowedSids,
        int? uiLevel,
        Func<string, string> translateAccount,
        Func<string?> getActiveConsoleUserSid,
        Func<string, bool>? isSidTypeUser = null)
    {
        var checkUserType = isSidTypeUser ?? IsSidTypeUser;
        if (!string.IsNullOrWhiteSpace(user))
        {
            var translated = translateAccount(user);
            if (!IsAllowedUserSid(translated, checkUserType))
                throw new ArgumentException($"account '{user}' resolved to '{translated}', which is not an individual user account SID");
            return translated;
        }
        if (!string.IsNullOrWhiteSpace(userSid))
        {
            if (!IsAllowedUserSid(userSid, checkUserType))
                throw new ArgumentException($"invalid SID '{userSid}' passed to --user-sid");
            TryNormalizeSid(userSid, out var normalized);
            return normalized;
        }
        if (isUpgrade || hasExistingAllowedSids)
            return null;
        if (IsAllowedUserSid(installerSid, checkUserType))
        {
            TryNormalizeSid(installerSid, out var normInstaller);
            return normInstaller;
        }
        // Fail closed on missing UILevel and Basic UI (/qb = 3): only fall back to the active console user
        // on fresh full/reduced interactive UI installs (UILevel >= 4).
        if (uiLevel is null or < 4)
            return null;
        var consoleSid = getActiveConsoleUserSid();
        return IsAllowedUserSid(consoleSid, checkUserType) && TryNormalizeSid(consoleSid, out var normConsole) ? normConsole : null;
    }

    static string? TryQuerySessionUserSid(uint sessionId)
    {
        if (sessionId == 0 || sessionId == WtsInvalidSessionId) return null;
        if (!WTSQueryUserToken(sessionId, out var token) || token == 0) return null;
        try
        {
            using var id = new WindowsIdentity(token);
            var sid = id.User?.Value;
            return IsAllowedUserSid(sid, IsSidTypeUser) ? sid : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    // Resolves the active (unlocked) console session user's SID from LocalSystem without NTAccount.Translate.
    internal static unsafe string? TryGetActiveInteractiveUserSid()
    {
        uint consoleSession = WTSGetActiveConsoleSessionId();
        if (consoleSession == 0 || consoleSession == WtsInvalidSessionId)
            return null;
        if (!WTSEnumerateSessionsW(0, 0, 1, out var pSessions, out uint count) || pSessions == 0)
            return null;
        try
        {
            var sessions = (WtsSessionInfoW*)pSessions;
            for (uint i = 0; i < count; i++)
            {
                if (sessions[i].SessionId == consoleSession && sessions[i].State == WtsStateActive)
                    return TryQuerySessionUserSid(consoleSession);
            }
            return null;
        }
        finally
        {
            WTSFreeMemory(pSessions);
        }
    }

    internal static string[] MergeAllowedSids(IEnumerable<string>? existingSids, string? targetSid)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existingSids is not null)
        {
            foreach (var s in existingSids)
            {
                if (!string.IsNullOrWhiteSpace(s) && seen.Add(s.Trim()))
                    merged.Add(s.Trim());
            }
        }
        if (!string.IsNullOrWhiteSpace(targetSid) && seen.Add(targetSid.Trim()))
            merged.Add(targetSid.Trim());
        return merged.ToArray();
    }

    internal static bool TryNormalizeSid(string? sid, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(sid)) return false;
        try
        {
            normalized = new SecurityIdentifier(sid.Trim()).Value;
            return true;
        }
        catch
        {
            return false;
        }
    }

    static string SysExe(string name) => Path.Combine(Environment.SystemDirectory, name);
    internal static readonly string PowerShellExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    static string? ParseMsiEqualsArg(string arg, string prefix, bool rejectUserDelimiters = false)
    {
        if (!arg.StartsWith(prefix, StringComparison.Ordinal))
            throw new ArgumentException($"expected '{prefix}...' in MSI setup invocation, got '{arg}'");
        var raw = arg[prefix.Length..];
        foreach (var ch in raw)
        {
            if (ch == '"' || ch < 0x20)
                throw new ArgumentException($"invalid character in '{prefix}' MSI property value");
        }
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return null;
        if (rejectUserDelimiters && (trimmed.StartsWith('-') || trimmed.EndsWith('\\')))
            throw new ArgumentException($"invalid user name '{trimmed}' in MSI property");
        return trimmed;
    }

    internal static MsiOptions ParseMsiArgs(string[] a)
    {
        if (a.Length == 0)
            throw new ArgumentException("missing MSI setup action");

        if (a[0] == "--msi-uninstall")
        {
            if (a.Length != 2)
                throw new ArgumentException($"--msi-uninstall requires 1 property argument, got {a.Length - 1}");
            var purgeOpt = ParseMsiEqualsArg(a[1], "--purge=");
            bool purge = purgeOpt?.ToLowerInvariant() switch
            {
                null or "0" or "false" => false,
                "1" or "true" => true,
                _ => throw new ArgumentException($"invalid --purge value '{purgeOpt}'"),
            };
            return new MsiOptions(null, null, null, MsiUninstall: true, Purge: purge);
        }

        if (a[0] != "--msi-postinstall")
            throw new ArgumentException($"unknown MSI setup action '{a[0]}'");

        // Exact 8-argument positional schema from packaging/msi/vmlab.wxs prevents quote breakout and flag injection.
        if (a.Length != 8)
            throw new ArgumentException($"--msi-postinstall requires 7 property arguments, got {a.Length - 1}");

        var userSid = ParseMsiEqualsArg(a[1], "--user-sid=");
        var user = ParseMsiEqualsArg(a[2], "--user=", rejectUserDelimiters: true);
        var standbyOpt = ParseMsiEqualsArg(a[3], "--standby=");
        var installerSid = ParseMsiEqualsArg(a[4], "--installer-sid=");
        var isUpgradeOpt = ParseMsiEqualsArg(a[5], "--is-upgrade=");
        var uiLevelOpt = ParseMsiEqualsArg(a[6], "--ui-level=");
        var isReinstallOpt = ParseMsiEqualsArg(a[7], "--is-reinstall=");

        bool? standbySetting = standbyOpt?.ToLowerInvariant() switch
        {
            null => null,
            "on" or "true" => true,
            "off" or "false" => false,
            _ => throw new ArgumentException("--standby must be 'on' or 'off'"),
        };
        bool isUpgrade = isUpgradeOpt?.ToLowerInvariant() switch
        {
            null or "0" or "false" => false,
            "1" or "true" => true,
            _ => throw new ArgumentException($"invalid --is-upgrade value '{isUpgradeOpt}'"),
        };
        bool isReinstall = isReinstallOpt?.ToLowerInvariant() switch
        {
            null or "0" or "false" => false,
            "1" or "true" => true,
            _ => throw new ArgumentException($"invalid --is-reinstall value '{isReinstallOpt}'"),
        };
        int? uiLevel = null;
        if (uiLevelOpt is not null)
        {
            if (!int.TryParse(uiLevelOpt, out var parsedUi) || parsedUi < 0)
                throw new ArgumentException($"invalid --ui-level value '{uiLevelOpt}'");
            uiLevel = parsedUi;
        }
        return new MsiOptions(
            user, userSid, standbySetting,
            MsiPostInstall: true,
            MsiInstallerSid: installerSid,
            MsiIsUpgrade: isUpgrade,
            MsiUiLevel: uiLevel,
            MsiIsReinstall: isReinstall);
    }

    public static int RunMsiAction(string[] a)
    {
        var opts = ParseMsiArgs(a);
        return opts.MsiUninstall ? MsiUninstallCleanup(opts.Purge) : MsiPostInstall(opts);
    }

    internal static string? WaitForServicePing(Func<string?> pingOnce, Func<bool> isServiceRunning, TimeSpan timeout, int pollMs = 250)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (pingOnce() is { Length: > 0 } ver) return ver;
            }
            catch { }
            if (sw.Elapsed >= timeout) return null;
            if (!isServiceRunning()) return null;
            Thread.Sleep(pollMs);
        }
    }

    internal static void SweepProgramTemps(string programDir, bool includeOldBackups = false)
    {
        if (!Directory.Exists(programDir)) return;
        var filePats = includeOldBackups
            ? new[] { "vmlab.exe.*.old", "vmlab.exe.*.stage", "vmlab.exe.*.failed" }
            : new[] { "vmlab.exe.*.stage", "vmlab.exe.*.failed" };
        foreach (var pat in filePats)
            foreach (var f in Directory.GetFiles(programDir, pat))
                TryDelete(f);
        var scriptsDir = Path.Combine(programDir, "scripts");
        if (includeOldBackups && Directory.Exists(scriptsDir) && !File.GetAttributes(scriptsDir).HasFlag(FileAttributes.ReparsePoint))
        {
            foreach (var f in Directory.GetFiles(scriptsDir, "vmlab-ui.exe.*.old"))
                TryDelete(f);
        }
        var dirPats = includeOldBackups
            ? new[] { "scripts.*.old", "scripts.*.stage", "scripts.*.failed" }
            : new[] { "scripts.*.stage", "scripts.*.failed" };
        foreach (var pat in dirPats)
            foreach (var d in Directory.GetDirectories(programDir, pat))
                TryDeleteDir(d);
    }

    static bool IsServiceRunning(string name) => Client.ServicePid(name) != 0;

    static string? PingServiceOnce()
    {
        var resp = Client.Check(Client.Call(new System.Text.Json.Nodes.JsonObject { ["verb"] = "ping" }, 5).GetAwaiter().GetResult());
        return resp["version"]?.GetValue<string>();
    }

    internal const string LegacyMsixCleanupScript =
        "Get-AppxPackage -AllUsers -Name 'nmetulev.vmlab' -ErrorAction SilentlyContinue | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue; " +
        "Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -eq 'nmetulev.vmlab' } | Remove-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue";

    static void TryRemoveLegacyMsix(Action<string>? log = null)
    {
        try
        {
            RunPsWithEnv(LegacyMsixCleanupScript, []);
        }
        catch (Exception ex)
        {
            log?.Invoke($"Legacy MSIX cleanup skipped: {ex.Message}");
        }
    }

    internal static bool IsWindowsHome(Func<string?>? readEditionId = null)
    {
        var edition = readEditionId is not null
            ? readEditionId()
            : (string?)Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID", null);
        return (edition ?? "").StartsWith("Core", StringComparison.OrdinalIgnoreCase);
    }

    internal static (bool HypervisorPresent, bool DefaultSwitchPresent) ProbeHyperVHost(Func<string>? runProbe = null)
    {
        var host = (runProbe ?? (() => RunOut(
            PowerShellExe,
            "-NoProfile -Command \"'{0} {1}' -f (Get-CimInstance Win32_ComputerSystem).HypervisorPresent, [bool](Get-VMSwitch -Name 'Default Switch' -ErrorAction SilentlyContinue)\"")))().Trim();
        var parts = host.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool hypervisor = parts.Length >= 1 && parts[0].Equals("True", StringComparison.OrdinalIgnoreCase);
        bool defaultSwitch = parts.Length >= 2 && parts[1].Equals("True", StringComparison.OrdinalIgnoreCase);
        return (hypervisor, defaultSwitch);
    }

    static void NotifyRunningService(string? expectedSid, bool reconcileStandby, Action<string> log)
    {
        if (!string.IsNullOrWhiteSpace(expectedSid))
        {
            try
            {
                Client.Check(Client.Call(new System.Text.Json.Nodes.JsonObject
                {
                    ["verb"] = "refresh-access", ["expectedSid"] = expectedSid,
                }, 10).GetAwaiter().GetResult());
            }
            catch (Exception ex)
            {
                log($"refresh-access warning: {ex.Message}");
            }
        }
        if (reconcileStandby)
        {
            try { Client.Check(Client.Call(new System.Text.Json.Nodes.JsonObject { ["verb"] = "standby-reconcile" }, 15).GetAwaiter().GetResult()); }
            catch (Exception ex) { log($"Warning: couldn't notify the running service to reconcile standby ({ex.Message})"); }
        }
    }

    internal static void AppendMsiLog(string message, string? dataDir = null)
    {
        try
        {
            var logsDir = Path.Combine(dataDir ?? Paths.Data, "logs");
            if (!Directory.Exists(logsDir) || File.GetAttributes(logsDir).HasFlag(FileAttributes.ReparsePoint))
                return;
            var logFile = Path.Combine(logsDir, "msi-setup.log");
            if (File.Exists(logFile) && File.GetAttributes(logFile).HasFlag(FileAttributes.ReparsePoint))
                return;
            File.AppendAllText(logFile, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { }
    }

    static string? SnapshotConfigFile(string configFile) =>
        File.Exists(configFile) ? File.ReadAllText(configFile) : null;

    static void RestoreConfigFile(string configFile, string? priorJson)
    {
        if (priorJson is null)
        {
            TryDelete(configFile);
            return;
        }
        var tmp = $"{configFile}.{Guid.NewGuid():N}.restore";
        try
        {
            File.WriteAllText(tmp, priorJson, new UTF8Encoding(false));
            File.Move(tmp, configFile, overwrite: true);
        }
        finally { TryDelete(tmp); }
    }

    internal sealed record MsiPostInstallOps(
        Func<bool> IsAdmin,
        Func<IDisposable> AcquireSetupMutex,
        Action AssertDataDirTrusted,
        Func<bool> IsWindowsHome,
        Func<string[]> LoadExistingAllowedSids,
        Func<string, string> TranslateAccount,
        Func<string, bool> IsSidTypeUser,
        Func<string?> GetActiveConsoleUserSid,
        Func<string, bool> ServiceExists,
        Action RepairInterruptedResets,
        Action<string[]> SecureData,
        Func<string?> SnapshotConfig,
        Action<string?> RestoreConfig,
        Action SweepTemps,
        Func<string?, bool?, bool> UpdateConfig,
        Action DeduplicateMachinePath,
        Action<Action<string>> RemoveLegacyMsix,
        Action ConfigureServiceFailureActions,
        Func<int> EnableHyperVFeature,
        Func<(bool HypervisorPresent, bool DefaultSwitchPresent)> ProbeHyperVHost,
        Action RemoveStandbyVms,
        Func<bool> IsServiceRunning,
        Action StartService,
        Action StopService,
        Func<bool> WaitForRunning,
        Func<string?> PingServiceVersion,
        Action<string?, bool, Action<string>> NotifyRunningService,
        Action<string> Log,
        string ExpectedVersion);

    internal static int MsiPostInstall(MsiOptions opts, MsiPostInstallOps? customOps = null)
    {
        var ops = customOps ?? new MsiPostInstallOps(
            IsAdmin: IsAdmin,
            AcquireSetupMutex: () => OneAtATime(),
            AssertDataDirTrusted: () => AssertDataDirTrusted(),
            IsWindowsHome: () => IsWindowsHome(),
            LoadExistingAllowedSids: () =>
            {
                try { return Config.Load().AllowedSids.ToArray(); }
                catch { return []; }
            },
            TranslateAccount: account => new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value,
            IsSidTypeUser: IsSidTypeUser,
            GetActiveConsoleUserSid: TryGetActiveInteractiveUserSid,
            ServiceExists: ServiceExists,
            RepairInterruptedResets: () => RepairInterruptedResets(failIfUnresolved: false),
            SecureData: sids => SecureData(sids),
            SnapshotConfig: () => SnapshotConfigFile(Paths.ConfigFile),
            RestoreConfig: prior => RestoreConfigFile(Paths.ConfigFile, prior),
            SweepTemps: () =>
            {
                SweepOrphanSetupTemps(setupMutexName: "");
                SweepOrphanImageTemps(setupMutexName: "");
                // Leave *.[ProductCode].old backups intact until MSI's Execute="commit" action runs
                // so a late rollback can still restore prior binaries.
                SweepProgramTemps(Paths.Program, includeOldBackups: false);
            },
            UpdateConfig: (sid, standby) =>
            {
                var cfg = Config.Update(c =>
                {
                    if (sid is not null && !c.AllowedSids.Contains(sid))
                        c.AllowedSids.Add(sid);
                    if (standby.HasValue)
                        c.Standby = standby.Value;
                });
                return cfg.EffectiveStandby;
            },
            DeduplicateMachinePath: () => EditPath(p => StripLegacyNonSlashProgramPath(p, Paths.Program)),
            RemoveLegacyMsix: TryRemoveLegacyMsix,
            ConfigureServiceFailureActions: () =>
            {
                if (ServiceExists("vmlab"))
                    Run(SysExe("sc.exe"), "failure vmlab reset= 86400 actions= restart/5000/restart/5000/restart/30000", check: false);
            },
            EnableHyperVFeature: () => Run(SysExe("dism.exe"), "/online /enable-feature /featurename:Microsoft-Hyper-V-All /all /norestart", check: false),
            ProbeHyperVHost: () => ProbeHyperVHost(),
            RemoveStandbyVms: RemoveStandbyVms,
            IsServiceRunning: () => IsServiceRunning("vmlab"),
            StartService: () => Run(SysExe("sc.exe"), "start vmlab", check: false),
            StopService: () =>
            {
                if (ServiceExists("vmlab"))
                {
                    Run(SysExe("sc.exe"), "stop vmlab", check: false);
                    WaitFor("STOPPED");
                }
            },
            WaitForRunning: () => WaitFor("RUNNING"),
            PingServiceVersion: () => WaitForServicePing(PingServiceOnce, () => IsServiceRunning("vmlab"), TimeSpan.FromSeconds(15)),
            NotifyRunningService: NotifyRunningService,
            Log: msg => { Say(msg); AppendMsiLog(msg); },
            ExpectedVersion: Program.Version);

        if (!ops.IsAdmin())
            throw new InvalidOperationException("administrator permission is needed for MSI setup");
        using var one = ops.AcquireSetupMutex();

        // Validate C:\ProgramData\vmlab ownership and absence of links before reading/writing config or logs.
        ops.AssertDataDirTrusted();

        bool canLog = false;
        bool configMutated = false;
        bool serviceStartAttempted = false;
        string? priorConfig = null;
        try
        {
            if (ops.IsWindowsHome())
                throw new InvalidOperationException("Windows Home doesn't include Hyper-V. vmlab needs Windows 10 or 11 Pro, Enterprise or Education.");

            var existingSids = ops.LoadExistingAllowedSids();
            // Ignore user and standby mutation properties during maintenance repair (REINSTALL) so msiexec /fa
            // cannot alter AllowedSids or standby on hosts without repair-UAC hardening.
            var effectiveUser = opts.MsiIsReinstall ? null : opts.User;
            var effectiveUserSid = opts.MsiIsReinstall ? null : opts.UserSid;
            var effectiveInstallerSid = opts.MsiIsReinstall ? null : opts.MsiInstallerSid;
            var effectiveStandbyOpt = opts.MsiIsReinstall ? null : opts.Standby;
            var targetSid = ResolveMsiTargetSid(
                effectiveUser,
                effectiveUserSid,
                effectiveInstallerSid,
                opts.MsiIsUpgrade || opts.MsiIsReinstall,
                hasExistingAllowedSids: existingSids.Length > 0,
                opts.MsiUiLevel,
                ops.TranslateAccount,
                ops.GetActiveConsoleUserSid,
                ops.IsSidTypeUser);

            bool hasVmms = ops.ServiceExists("vmms");

            // Probe Hyper-V host readiness BEFORE mutating config.json, removing legacy MSIX, or sweeping temps
            // so any failed install rolls back cleanly without damaging the prior installation.
            if (hasVmms)
            {
                var (hypervisorPresent, defaultSwitchPresent) = ops.ProbeHyperVHost();
                if (!hypervisorPresent)
                    throw new InvalidOperationException("Hyper-V is installed but not running. Restart the PC; if that doesn't help, turn on virtualization in the PC's BIOS/UEFI settings.");
                if (!defaultSwitchPresent)
                    throw new InvalidOperationException("Hyper-V's 'Default Switch' is missing. vmlab needs it for the VMs' internet; Windows 10/11 creates it (Windows Server doesn't).");
                try { ops.RepairInterruptedResets(); }
                catch { }
            }

            ops.SecureData(MergeAllowedSids(existingSids, targetSid));
            canLog = true;

            ops.Log($"MSI post-install starting (v{ops.ExpectedVersion}, targetSid={targetSid ?? "(none)"}, upgrade={opts.MsiIsUpgrade}, reinstall={opts.MsiIsReinstall})");

            priorConfig = ops.SnapshotConfig();
            bool effectiveStandby = ops.UpdateConfig(targetSid, effectiveStandbyOpt);
            configMutated = true;

            ops.ConfigureServiceFailureActions();

            if (!hasVmms)
            {
                ops.Log("Hyper-V (vmms) is not enabled. Enabling Microsoft-Hyper-V-All...");
                var dismCode = ops.EnableHyperVFeature();
                if (!IsDismSuccessExitCode(dismCode))
                    throw new InvalidOperationException($"dism.exe /online /enable-feature /featurename:Microsoft-Hyper-V-All /all /norestart failed ({dismCode})");
                try { ops.DeduplicateMachinePath(); }
                catch (Exception ex) { ops.Log($"PATH deduplication warning: {ex.Message}"); }
                ops.RemoveLegacyMsix(ops.Log);
                ops.SweepTemps();
                ops.Log($"dism.exe exited with code {dismCode}. Restart the PC to finish enabling Hyper-V.");
                return 0;
            }

            try { ops.RemoveStandbyVms(); }
            catch (Exception ex) { ops.Log($"Standby VM cleanup skipped: {ex.Message}"); }

            if (!ops.ServiceExists("vmlab"))
                throw new InvalidOperationException("the vmlab service was not registered by the installer.");

            if (!ops.IsServiceRunning())
            {
                serviceStartAttempted = true;
                ops.StartService();
                if (!ops.WaitForRunning())
                    throw new InvalidOperationException("the vmlab service didn't start. See C:\\ProgramData\\vmlab\\logs\\service.log");
            }
            var ver = ops.PingServiceVersion();
            if (string.IsNullOrEmpty(ver))
                throw new InvalidOperationException("the vmlab service did not respond to ping after starting. See C:\\ProgramData\\vmlab\\logs\\service.log");
            if (!string.Equals(ver, ops.ExpectedVersion, StringComparison.Ordinal))
                throw new InvalidOperationException($"the vmlab service responded with version '{ver}' instead of expected '{ops.ExpectedVersion}'.");

            // Commit point reached: service is running and verified. Now perform post-verification cleanup.
            ops.NotifyRunningService(targetSid, effectiveStandbyOpt.HasValue || !effectiveStandby, ops.Log);
            try { ops.DeduplicateMachinePath(); }
            catch (Exception ex) { ops.Log($"PATH deduplication warning: {ex.Message}"); }
            ops.RemoveLegacyMsix(ops.Log);
            ops.SweepTemps();
            ops.Log($"vmlab service v{ver} is running.");
            return 0;
        }
        catch (Exception ex)
        {
            if (serviceStartAttempted)
            {
                // Release the file lock on vmlab.exe before MSI rollback restores prior binaries.
                try { ops.StopService(); } catch { }
            }
            if (configMutated)
            {
                try { ops.RestoreConfig(priorConfig); } catch { }
            }
            if (canLog) ops.Log($"ERROR: {ex.Message}");
            throw;
        }
    }

    internal sealed record MsiUninstallOps(
        Func<bool> IsAdmin,
        Func<IDisposable?> TryAcquireSetupMutex,
        Func<bool> DataDirExists,
        Action AssertDataDirTrusted,
        Func<string, bool> ServiceExists,
        Action RepairInterruptedResetsFailClosed,
        Action RemoveUserVms,
        Action RemoveStandbyVms,
        Action RemoveCreatingVms,
        Action RemoveProvisioningVms,
        Action RunUninstallBuildCleanup,
        Func<(Guid Id, string Name)[]> ListUserVms,
        Func<(Guid Id, string Name)[]> ListProvisioningVms,
        Func<HashSet<string>> ListAttachedVhdxPaths,
        Action<HashSet<string>> DeleteUnattachedCloneFiles,
        Action<HashSet<string>> PurgeDataDirPreservingAttached,
        Action SweepOrphanTemps,
        Action ClearEvalCache,
        Action CleanTmpAndLogsContents,
        Action SweepProgramTemps);

    internal static void CleanDirectoryContentsNoFollow(string dir)
    {
        if (!Directory.Exists(dir) || File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            return;
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo sub) TryDeleteDir(sub.FullName);
            else TryDelete(entry.FullName);
        }
    }

    internal const string ListAttachedVhdxScript =
        "$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase); " +
        "foreach ($v in @(Get-VM -EA Stop)) { " +
        "  $seeds = @(); " +
        "  foreach ($d in @(Get-VMHardDiskDrive -VM $v -EA Stop)) { if ($d.Path) { $seeds += $d.Path } }; " +
        "  foreach ($s in @(Get-VMSnapshot -VM $v -EA Stop)) { " +
        "    foreach ($d in @(Get-VMHardDiskDrive -VMSnapshot $s -EA Stop)) { if ($d.Path) { $seeds += $d.Path } } " +
        "  }; " +
        "  foreach ($seed in $seeds) { " +
        "    $c = $seed; " +
        "    for ($i = 0; $i -lt 64 -and $c; $i++) { " +
        "      $cf = [IO.Path]::GetFullPath($c); " +
        "      if (-not $seen.Add($cf)) { $c = $null; break }; " +
        "      $c = (Get-VHD -Path $cf -EA Stop).ParentPath " +
        "    }; " +
        "    if ($c -and -not $seen.Contains([IO.Path]::GetFullPath($c))) { throw 'VHD parent chain exceeded 64 hops' } " +
        "  } " +
        "}; " +
        "$seen";

    internal static HashSet<string> ListAttachedHyperVVhdxPaths()
    {
        var raw = RunPsWithEnv(ListAttachedVhdxScript, []);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(Path.GetFullPath(line));
        }
        return set;
    }

    internal static void DeleteUnattachedFilesInDir(string dir, HashSet<string> attachedPaths)
    {
        if (!Directory.Exists(dir) || File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            return;
        foreach (var f in Directory.GetFiles(dir))
        {
            var full = Path.GetFullPath(f);
            if (attachedPaths.Contains(full)) continue;
            TryDelete(full);
        }
    }

    // Recursively removes a trusted data directory while skipping any .vhdx still attached to a Hyper-V VM.
    internal static bool PurgeDirectoryPreservingAttached(string dir, HashSet<string> attachedPaths)
    {
        if (!Directory.Exists(dir)) return true;
        if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return false;
        bool keptAny = false;
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            bool isReparse = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (entry is DirectoryInfo sub)
            {
                if (isReparse)
                {
                    keptAny = true;
                    continue;
                }
                if (!PurgeDirectoryPreservingAttached(sub.FullName, attachedPaths))
                    keptAny = true;
            }
            else
            {
                var full = Path.GetFullPath(entry.FullName);
                if (attachedPaths.Contains(full))
                {
                    keptAny = true;
                    continue;
                }
                try
                {
                    if (!isReparse) entry.Attributes = FileAttributes.Normal;
                    File.Delete(full);
                }
                catch { keptAny = true; }
            }
        }
        if (!keptAny)
        {
            try { Directory.Delete(dir, recursive: false); }
            catch { keptAny = true; }
        }
        return !keptAny;
    }

    internal static int MsiUninstallCleanup(bool purge = false, MsiUninstallOps? customOps = null)
    {
        var ops = customOps ?? new MsiUninstallOps(
            IsAdmin: IsAdmin,
            TryAcquireSetupMutex: () => TryAcquireOneAtATime(timeoutMs: 5000),
            DataDirExists: () => Directory.Exists(Paths.Data),
            AssertDataDirTrusted: () => AssertDataDirTrusted(),
            ServiceExists: ServiceExists,
            RepairInterruptedResetsFailClosed: () => RepairInterruptedResets(failIfUnresolved: true),
            RemoveUserVms: () =>
            {
                foreach (var vm in VmlabVms())
                {
                    try { RemoveVmById(vm.Id, requireStandby: false); }
                    catch { }
                }
            },
            RemoveStandbyVms: RemoveStandbyVms,
            RemoveCreatingVms: () => { foreach (var vm in CreatingVms()) RemoveVmById(vm.Id, requireStandby: false); },
            RemoveProvisioningVms: () => { foreach (var vm in ProvisioningVms()) RemoveVmById(vm.Id, requireStandby: false); },
            RunUninstallBuildCleanup: () => RunPsWithEnv(UninstallBuildCleanupScript, new() { ["VMLAB_DATA"] = Paths.Data }),
            ListUserVms: VmlabVms,
            ListProvisioningVms: () => ProvisioningVms(),
            ListAttachedVhdxPaths: ListAttachedHyperVVhdxPaths,
            DeleteUnattachedCloneFiles: attached => DeleteUnattachedFilesInDir(Path.Combine(Paths.Data, "clones"), attached),
            PurgeDataDirPreservingAttached: attached => PurgeDirectoryPreservingAttached(Paths.Data, attached),
            SweepOrphanTemps: () =>
            {
                SweepOrphanImageTemps(setupMutexName: "");
                SweepOrphanSetupTemps(setupMutexName: "");
            },
            ClearEvalCache: () => Eval.ClearCache(),
            CleanTmpAndLogsContents: () =>
            {
                CleanDirectoryContentsNoFollow(Path.Combine(Paths.Data, "tmp"));
                CleanDirectoryContentsNoFollow(Path.Combine(Paths.Data, "logs"));
            },
            SweepProgramTemps: () => SweepProgramTemps(Paths.Program, includeOldBackups: true));

        if (!ops.IsAdmin()) return 0;

        // Never run destructive cleanup concurrently with an active setup or image build.
        using var one = ops.TryAcquireSetupMutex();
        if (one is null) return 0;

        if (ops.DataDirExists())
        {
            try { ops.AssertDataDirTrusted(); }
            catch { return 0; }

            if (ops.ServiceExists("vmms"))
            {
                bool resetsRecovered = false;
                try
                {
                    ops.RepairInterruptedResetsFailClosed();
                    resetsRecovered = true;
                }
                catch { }

                if (resetsRecovered)
                {
                    if (purge)
                    {
                        try { ops.RemoveUserVms(); } catch { }
                        try { ops.RemoveStandbyVms(); } catch { }
                        try { ops.RemoveCreatingVms(); } catch { }
                        try { ops.RemoveProvisioningVms(); } catch { }
                        try { ops.RunUninstallBuildCleanup(); } catch { }
                        try { ops.ClearEvalCache(); } catch { }
                        // Fail closed: only purge C:\ProgramData\vmlab when zero user/provisioning VMs remain AND
                        // Hyper-V disk enumeration succeeds, skipping any .vhdx still attached to any non-vmlab Hyper-V VM.
                        HashSet<string>? attached = null;
                        bool allUserVmsGone = false;
                        try
                        {
                            if (ops.ListUserVms().Length == 0 && ops.ListProvisioningVms().Length == 0)
                            {
                                allUserVmsGone = true;
                                attached = ops.ListAttachedVhdxPaths();
                            }
                        }
                        catch
                        {
                            allUserVmsGone = false;
                            attached = null;
                        }
                        if (allUserVmsGone && attached is not null)
                        {
                            try { ops.PurgeDataDirPreservingAttached(attached); } catch { }
                        }
                        try { ops.SweepProgramTemps(); } catch { }
                        return 0;
                    }

                    try { ops.RemoveStandbyVms(); } catch { }
                    try { ops.RemoveCreatingVms(); } catch { }
                    try { ops.RemoveProvisioningVms(); } catch { }
                    try { ops.RunUninstallBuildCleanup(); } catch { }

                    bool hasUserVms = true;
                    HashSet<string>? attachedPaths = null;
                    try
                    {
                        hasUserVms = ops.ListUserVms().Length > 0 || ops.ListProvisioningVms().Length > 0;
                        if (!hasUserVms)
                            attachedPaths = ops.ListAttachedVhdxPaths();
                    }
                    catch
                    {
                        hasUserVms = true;
                        attachedPaths = null;
                    }

                    if (!hasUserVms && attachedPaths is not null)
                    {
                        try { ops.DeleteUnattachedCloneFiles(attachedPaths); } catch { }
                    }
                }
            }

            try { ops.SweepOrphanTemps(); } catch { }
            try { ops.ClearEvalCache(); } catch { }
            try { ops.CleanTmpAndLogsContents(); } catch { }
        }

        try { ops.SweepProgramTemps(); } catch { }
        return 0;
    }

    internal const string UninstallBuildCleanupScript =
        "$data=$env:VMLAB_DATA; " +
        "$imgPrefix=[IO.Path]::GetFullPath((Join-Path $data 'images')).TrimEnd('\\') + '\\'; " +
        "$tmpPrefix=[IO.Path]::GetFullPath((Join-Path $data 'tmp')).TrimEnd('\\') + '\\'; " +
        "if (-not (Test-Path Function:\\Invoke-VmlabRegUnload)) { function Invoke-VmlabRegUnload([string]$k) { & (Join-Path $env:SystemRoot 'System32\\reg.exe') unload $k 2>$null | Out-Null; $LASTEXITCODE } }; " +
        "if (-not (Test-Path Function:\\Get-VmlabMountedHives)) { " +
        "  function Get-VmlabMountedHives { " +
        "    $found=@(); " +
        "    foreach ($n in @([Microsoft.Win32.Registry]::LocalMachine.GetSubKeyNames())) { if ($n -match '^VMLAB_IMG_[0-9a-fA-F]{8}$') { $found += \"HKLM\\$n\" } }; " +
        "    foreach ($n in @([Microsoft.Win32.Registry]::Users.GetSubKeyNames())) { if ($n -match '^VMLAB_DEF_[0-9a-fA-F]{8}$') { $found += \"HKU\\$n\" } }; " +
        "    $found " +
        "  } " +
        "}; " +
        "Get-VM -Name 'vmlab-image-build-*' -EA SilentlyContinue | ? { [string]::IsNullOrEmpty($_.Notes) } | % { " +
        "  $v = $_; " +
        "  $disks = @(Get-VMHardDiskDrive -VM $v -EA SilentlyContinue | % Path | ? { $_ }); " +
        "  $diskOk = ($disks.Count -gt 0) -and (@($disks | ? { $p=[IO.Path]::GetFullPath($_); -not ($p.StartsWith($imgPrefix,'OrdinalIgnoreCase') -or $p.StartsWith($tmpPrefix,'OrdinalIgnoreCase')) }).Count -eq 0); " +
        "  if ($diskOk) { " +
        "    $t=[Diagnostics.Stopwatch]::StartNew(); " +
        "    while ($t.Elapsed.TotalSeconds -lt 15 -and $v -and $v.State.ToString() -in 'Stopping','Saving','Pausing','Reset','Starting','Resuming','FastSaving','ForceShutdown','ForceReboot') { Start-Sleep -Milliseconds 200; $v=Get-VM -Name $v.Name -EA SilentlyContinue | Select-Object -First 1 }; " +
        "    if ($v) { if ($v.State -ne 'Off') { Stop-VM -VM $v -TurnOff -Force -EA SilentlyContinue }; Remove-VM -VM $v -Force -EA SilentlyContinue } " +
        "  } " +
        "}; " +
        "foreach ($k in @(Get-VmlabMountedHives)) { " +
        "  for ($i=0; $i -lt 5; $i++) { if ((Invoke-VmlabRegUnload $k) -eq 0) { break }; [gc]::Collect(); [gc]::WaitForPendingFinalizers(); Start-Sleep -Milliseconds 300 } " +
        "}; " +
        "$tmp = Join-Path $data 'tmp'; if (Test-Path -LiteralPath $tmp) { " +
        "  $evalIso = Join-Path $tmp 'setup-eval-cache\\windows11-enterprise-eval.iso'; if (Test-Path -LiteralPath $evalIso) { try { Dismount-DiskImage -ImagePath $evalIso -EA SilentlyContinue | Out-Null } catch { } }; " +
        "  Get-ChildItem -LiteralPath $tmp -Filter 'imgbuild-*' -Directory -EA SilentlyContinue | % { " +
        "    Get-ChildItem -LiteralPath $_.FullName -Recurse -File -EA SilentlyContinue | % { " +
        "      if ($_.Extension -ieq '.iso') { try { Dismount-DiskImage -ImagePath $_.FullName -EA SilentlyContinue | Out-Null } catch { } } " +
        "      elseif ($_.Extension -ieq '.vhdx') { try { Dismount-VHD -Path $_.FullName -EA SilentlyContinue } catch { } } " +
        "    }; Remove-Item -LiteralPath $_.FullName -Recurse -Force -EA SilentlyContinue " +
        "  } " +
        "}; " +
        "$imgs = Join-Path $data 'images'; if (Test-Path -LiteralPath $imgs) { " +
        "  Get-ChildItem -LiteralPath $imgs -Filter '.*.tmp.vhdx' -File -EA SilentlyContinue | % { try { Dismount-VHD -Path $_.FullName -EA SilentlyContinue } catch { } } " +
        "}";

    // Verifies C:\ProgramData\vmlab is owned by SYSTEM/Administrators/TrustedInstaller and contains no junctions/symlinks
    // before elevated setup/uninstall reads or deletes anything inside it.
    internal static void AssertDataDirTrusted(string? dataDir = null)
    {
        var dir = dataDir ?? Paths.Data;
        if (!Directory.Exists(dir)) return;
        var di = new DirectoryInfo(dir);
        if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"{dir} is a link (junction or symlink), which vmlab never makes. Delete it, then run setup again.");
        var owner = di.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))?.Value;
        if (owner is not ("S-1-5-18" or "S-1-5-32-544" or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"))
            throw new InvalidOperationException($"{dir} wasn't created by an administrator (its owner is {owner}), so vmlab can't trust it. Delete it, then run setup again.");
        if (FindLink(dir) is { } link)
            throw new InvalidOperationException($"{link} is a link (junction or symlink), which vmlab never makes. Delete it, then run setup again.");
    }

    internal const string PendingCommitPattern = ".commit.*.pending";
    [GeneratedRegex(@"^\.commit\.[0-9a-f]{32}\.pending$", RegexOptions.IgnoreCase)]
    private static partial Regex PendingCommitFileRx();

    internal static bool IsSafePendingVhdxLeaf(string line) =>
        !string.IsNullOrWhiteSpace(line)
        && line is not ("." or "..")
        && line == Path.GetFileName(line)
        && line.IndexOfAny(['\\', '/', ':', '\0', '\r', '\n']) < 0
        && line.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSafeStagedVhdxLeaf(string line) =>
        IsSafePendingVhdxLeaf(line)
        && line.StartsWith('.')
        && line.EndsWith(".tmp.vhdx", StringComparison.OrdinalIgnoreCase);

    // Removes orphaned .*.tmp.vhdx staging files and unreferenced VHDX outputs recorded in .commit.<guid>.pending
    // markers left by an interrupted image-save, image-add, or setup. Never touches any file referenced in config.json
    // or any unknown user file, fails closed for pending markers when config.json is missing or unreadable, and skips
    // cleanly if setupMutexName is currently held by a live setup process.
    internal static void SweepOrphanImageTemps(string? imagesDir = null, string setupMutexName = @"Global\vmlab-setup", string? configFile = null)
    {
        var dir = imagesDir ?? Paths.Images;
        if (!Directory.Exists(dir)) return;
        try
        {
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return;
        }
        catch { return; }

        Mutex? mtx = null;
        bool locked = false;
        try
        {
            if (setupMutexName.Length > 0)
            {
                mtx = new Mutex(false, setupMutexName);
                try { locked = mtx.WaitOne(0); } catch (AbandonedMutexException) { locked = true; }
                if (!locked) return;
            }

            string? cfgPath = configFile;
            if (cfgPath is null)
            {
                if (imagesDir is null)
                {
                    cfgPath = Paths.ConfigFile;
                }
                else
                {
                    var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                    var parent = Path.GetDirectoryName(trimmed);
                    cfgPath = parent is not null ? Path.Combine(parent, "config.json") : null;
                }
            }

            HashSet<string>? referenced = null;
            bool configReadable = false;
            if (cfgPath is not null && File.Exists(cfgPath))
            {
                try
                {
                    var cfg = Config.Parse(File.ReadAllText(cfgPath));
                    referenced = new HashSet<string>(cfg.Images.Values.Select(i => i.File), StringComparer.OrdinalIgnoreCase);
                    configReadable = true;
                }
                catch
                {
                    // Fail closed: if config.json exists but cannot be parsed, do not delete any pending commit VHDX.
                    configReadable = false;
                }
            }

            foreach (var f in Directory.GetFiles(dir, ".*.tmp.vhdx"))
            {
                if (referenced is not null && referenced.Contains(Path.GetFileName(f))) continue;
                try { if (File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint)) continue; } catch { continue; }
                TryDelete(f);
            }

            // Fail closed when config.json is missing or unreadable so pending markers can never delete live VHDX files.
            if (!configReadable || referenced is null) return;

            foreach (var marker in Directory.GetFiles(dir, PendingCommitPattern))
            {
                if (!PendingCommitFileRx().IsMatch(Path.GetFileName(marker))) continue;
                try { if (File.GetAttributes(marker).HasFlag(FileAttributes.ReparsePoint)) continue; } catch { continue; }

                bool allCleaned = true;
                try
                {
                    foreach (var raw in File.ReadAllLines(marker))
                    {
                        var leaf = raw.Trim();
                        if (!IsSafePendingVhdxLeaf(leaf)) continue;
                        if (referenced.Contains(leaf)) continue;
                        var candidate = Path.Combine(dir, leaf);
                        if (!File.Exists(candidate)) continue;
                        try { if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint)) continue; } catch { continue; }
                        TryDelete(candidate);
                        if (File.Exists(candidate)) allCleaned = false;
                    }
                }
                catch { allCleaned = false; }

                if (allCleaned) TryDelete(marker);
            }
        }
        catch { }
        finally
        {
            if (locked && mtx is not null) { try { mtx.ReleaseMutex(); } catch { } }
            mtx?.Dispose();
        }
    }

    [GeneratedRegex(@"^setup-[0-9a-f]{32}$", RegexOptions.IgnoreCase)]
    private static partial Regex SetupTempDirRx();

    // Removes orphaned setup-<guid> temp directories left under Paths.Data\tmp by an interrupted setup
    // (which may hold a 5-6 GB extracted install.wim/esd). Preserves setup-eval-cache, skips reparse points,
    // and skips cleanly if setupMutexName is currently held by a live setup process.
    internal static void SweepOrphanSetupTemps(string? tmpDir = null, string setupMutexName = @"Global\vmlab-setup")
    {
        var dir = tmpDir ?? Path.Combine(Paths.Data, "tmp");
        if (!Directory.Exists(dir)) return;
        try
        {
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return;
        }
        catch { return; }

        Mutex? mtx = null;
        bool locked = false;
        try
        {
            if (setupMutexName.Length > 0)
            {
                mtx = new Mutex(false, setupMutexName);
                try { locked = mtx.WaitOne(0); } catch (AbandonedMutexException) { locked = true; }
                if (!locked) return;
            }
            foreach (var sub in Directory.GetDirectories(dir))
            {
                if (!SetupTempDirRx().IsMatch(Path.GetFileName(sub))) continue;
                try
                {
                    if (File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint)) continue;
                    Directory.Delete(sub, true);
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            if (locked && mtx is not null) { try { mtx.ReleaseMutex(); } catch { } }
            mtx?.Dispose();
        }
    }

    // C:\ProgramData\vmlab holds the config (allowed users, VM password) and the scripts' inputs, so only SYSTEM and
    // Administrators may change it. Any user can create folders in ProgramData, so a folder someone else made first, or
    // one with links in it, is refused rather than adopted.
    internal static DirectorySecurity BuildLogsDirectorySecurity(IEnumerable<string> allowedSids)
    {
        var acl = new DirectorySecurity();
        acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        acl.SetAccessRuleProtection(true, false);
        foreach (var who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(who, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        foreach (var s in allowedSids)
        {
            if (!TryNormalizeSid(s, out var normalized)) continue;
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(normalized),
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
        return acl;
    }

    static void SecureData(IEnumerable<string> allowedSids)
    {
        AssertDataDirTrusted();
        Directory.CreateDirectory(Paths.Data);
        // A new access list replaces whatever was there: SYSTEM and Administrators only, inherited by everything inside.
        var acl = new DirectorySecurity();
        acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        acl.SetAccessRuleProtection(true, false);
        foreach (var who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Paths.Data).SetAccessControl(acl);
        foreach (var d in new[] { "tmp", "clones", "images", "logs" }) Directory.CreateDirectory(Path.Combine(Paths.Data, d));
        new DirectoryInfo(Path.Combine(Paths.Data, "logs")).SetAccessControl(BuildLogsDirectorySecurity(allowedSids));
    }

    static string? FindLink(string dir)
    {
        foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (e.Attributes.HasFlag(FileAttributes.ReparsePoint)) return e.FullName;
            if (e is DirectoryInfo && FindLink(e.FullName) is { } l) return l;
        }
        return null;
    }

    static (Guid Id, string Name)[] ParseVmLines(IEnumerable<string> lines)
    {
        var list = new List<(Guid, string)>();
        foreach (var line in lines)
        {
            int sep = line.IndexOf('|');
            if (sep > 0 && Guid.TryParse(line[..sep], out var id))
                list.Add((id, line[(sep + 1)..]));
        }
        return list.ToArray();
    }

    // Clears inherited PSModulePath when launching PowerShell so powershell.exe does not inherit PowerShell 7's
    // Core-only module directory (or vice versa), letting each PowerShell host build its own clean default path.
    internal static ProcessStartInfo SanitizePowerShellEnv(ProcessStartInfo psi)
    {
        var name = Path.GetFileName(psi.FileName);
        if (name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("powershell", StringComparison.OrdinalIgnoreCase)
            || name.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("pwsh", StringComparison.OrdinalIgnoreCase))
            psi.Environment.Remove("PSModulePath");
        return psi;
    }

    internal static ProcessStartInfo CreateStartInfo(string exe, string args) =>
        SanitizePowerShellEnv(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });

    internal static ProcessStartInfo CreatePsWithEnvStartInfo(string script, Dictionary<string, string> env)
    {
        var psi = new ProcessStartInfo(PowerShellExe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        return SanitizePowerShellEnv(psi);
    }

    internal static string RunPsWithEnv(string script, Dictionary<string, string> env) =>
        RunPsWithEnv(script, env, CancellationToken.None);

    internal static string RunPsWithEnv(string script, Dictionary<string, string> env, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var p = Process.Start(CreatePsWithEnvStartInfo(script, env))!;
        var errTask = p.StandardError.ReadToEndAsync();
        var outTask = p.StandardOutput.ReadToEndAsync();
        while (!p.WaitForExit(cancel.CanBeCanceled ? 50 : Timeout.Infinite))
        {
            if (cancel.IsCancellationRequested)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                try { p.WaitForExit(2000); } catch { }
                _ = outTask.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
                _ = errTask.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
                cancel.ThrowIfCancellationRequested();
            }
        }
        if (cancel.IsCancellationRequested)
        {
            _ = outTask.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
            _ = errTask.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
            cancel.ThrowIfCancellationRequested();
        }
        var o = outTask.GetAwaiter().GetResult();
        var err = errTask.GetAwaiter().GetResult();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"PowerShell failed (exit {p.ExitCode}): {(err.Trim() is { Length: > 0 } e ? e : o.Trim())}");
        return o;
    }

    internal const string StrandedClaimPred = "$_.Name -like 'vmlab-standby-*' -and $_.Notes -match '^vmlab(-provisioning)?(;|$)' -and $_.State -eq 'Saved' -and [bool](Get-VMSnapshot -VM $_ -Name 'vmlab-clean' -EA SilentlyContinue)";
    internal const string UserVmFilter = "$_.Notes -match '^vmlab(;|$)' -and -not (" + StrandedClaimPred + ")";
    internal const string StandbyVmFilter = "$_.Name -like 'vmlab-standby-*' -and ($_.Notes -like 'vmlab-standby*' -or (" + StrandedClaimPred + "))";
    internal const string CreatingVmFilter = "$_.Notes -match '^vmlab-creating(;|$)'";
    internal const string ProvisioningVmFilter = "$_.Notes -match '^vmlab-provisioning(;|$)'";

    internal const string RepairResetScript =
        "$data=$env:VMLAB_DATA; $mName=$env:VMLAB_MUTEX; $skipMtx=$env:VMLAB_SKIP_MUTEX -eq '1'; $mtx=$null; $locked=$false; " +
        "function Test-Busy($vm) { if (-not $vm) { return $false }; if ($vm.State.ToString() -in 'Stopping','Saving','Pausing','Reset','Starting','Resuming','FastSaving','ForceShutdown','ForceReboot') { return $true }; foreach ($op in @($vm.OperationalStatus | ? { $_ } | % { $_.ToString() })) { if ($op -in 'ApplyingSnapshot','CreatingSnapshot','DeletingSnapshot','MergingDisks') { return $true } }; $false }; " +
        "try { " +
        "if (-not $skipMtx) { " +
        "if ($mName -like 'Global\\*') { " +
        "$ms=New-Object System.Security.AccessControl.MutexSecurity; " +
        "$ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'),[System.Security.AccessControl.MutexRights]::FullControl,[System.Security.AccessControl.AccessControlType]::Allow))); " +
        "$ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'),[System.Security.AccessControl.MutexRights]::FullControl,[System.Security.AccessControl.AccessControlType]::Allow))); " +
        "$cn=$false; $mtx=New-Object System.Threading.Mutex($false,$mName,[ref]$cn,$ms) " +
        "} else { $mtx=New-Object System.Threading.Mutex($false,$mName) }; " +
        "try { $locked=$mtx.WaitOne(30000) } catch [System.Threading.AbandonedMutexException] { $locked=$true }; " +
        "if (-not $locked) { return }; " +
        "}; " +
        "foreach ($f in @([IO.Directory]::GetFiles($data,'reset-*.notes'))) { try { " +
        "if (([IO.File]::GetAttributes($f) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }; " +
        "$leaf=[IO.Path]::GetFileName($f); if ($leaf -notmatch '^reset-([0-9a-fA-F-]{36})\\.notes$') { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue; continue }; " +
        "$id=[guid]$Matches[1]; $raw=Get-Content -LiteralPath $f -Raw -EA Stop; $notes=if($null -ne $raw){$raw.Trim()}else{''}; " +
        "if ($notes -notmatch '^vmlab(;|$)') { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue; continue }; " +
        "$v=$null; $ok=$false; try { $v=Get-VM -Id $id -EA Stop; $ok=$true } catch { if ($_.CategoryInfo.Category -eq 'ObjectNotFound' -or $_.FullyQualifiedErrorId -like 'ObjectNotFound,*' -or $_.Exception.Message -match 'unable to find|cannot find|no .*found|does not exist') { $ok=$true } }; " +
        "if (-not $ok) { continue }; " +
        "if (-not $v -or $v.Name -like 'vmlab-standby-*') { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue; continue }; " +
        "$tw=[Diagnostics.Stopwatch]::StartNew(); while ($tw.Elapsed.TotalSeconds -lt 15 -and $v -and (Test-Busy $v)) { Start-Sleep -Milliseconds 200; $v=Get-VM -Id $id -EA Stop }; " +
        "if (-not $v) { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue; continue }; " +
        "if (Test-Busy $v) { continue }; " +
        "if ($v.Notes -eq $notes) { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue } " +
        "elseif ($v.Notes -like 'vmlab-standby*') { Set-VM -VM $v -Notes $notes -EA Stop; $vn=Get-VM -Id $id -EA Stop; if ($vn -and $vn.Notes -eq $notes) { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue } } " +
        "else { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue } " +
        "} catch { } } " +
        "} finally { if ($locked -and $mtx) { try { $mtx.ReleaseMutex() } catch { } }; if ($mtx) { $mtx.Dispose() } }";

    // Replays any pending C:\ProgramData\vmlab\reset-*.notes journals left by a killed reset worker so VmlabVms sees
    // the VM's restored owner Notes before setup/uninstall enforces --force or deletes disks. Fails closed if any
    // journal remains unresolved so destructive actions never proceed while a VM may still be hidden under standby Notes.
    internal static void RepairInterruptedResets(
        string? dataDir = null,
        Func<string, Dictionary<string, string>, string>? runPs = null,
        string mutexName = @"Global\vmlab-standby-claim",
        bool failIfUnresolved = true,
        bool alreadyLocked = false)
    {
        var dir = dataDir ?? Paths.Data;
        if (!Directory.Exists(dir) || Directory.GetFiles(dir, "reset-*.notes").Length == 0) return;
        (runPs ?? RunPsWithEnv)(RepairResetScript, new()
        {
            ["VMLAB_DATA"] = dir,
            ["VMLAB_MUTEX"] = mutexName,
            ["VMLAB_SKIP_MUTEX"] = alreadyLocked ? "1" : "0",
        });
        if (failIfUnresolved)
        {
            var remaining = Directory.GetFiles(dir, "reset-*.notes");
            if (remaining.Length > 0)
                throw new InvalidOperationException($"could not finish recovering {remaining.Length} interrupted VM reset(s) ({string.Join(", ", remaining.Select(Path.GetFileName))}); wait a moment and try again.");
        }
    }

    // All vmlab user VMs (of every user).
    static (Guid Id, string Name)[] VmlabVms() =>
        ParseVmLines(RunPsWithEnv($"Get-VM | ? {{ {UserVmFilter} }} | % {{ \"$($_.Id)|$($_.Name)\" }}", [])
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    internal static (Guid Id, string Name)[] StandbyVms(string? imageFile = null)
    {
        if (imageFile is null)
            return ParseVmLines(RunPsWithEnv($"Get-VM | ? {{ {StandbyVmFilter} }} | % {{ \"$($_.Id)|$($_.Name)\" }}", [])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return ParseVmLines(RunPsWithEnv(
            $"$t=$env:VMLAB_TARGET; Get-VM | ? {{ {StandbyVmFilter} }} | ? {{ $c=(@(Get-VMHardDiskDrive -VM $_)[0]).Path; $ok=$false; for ($i=0; $i -lt 64 -and $c; $i++) {{ $p=(Get-VHD -Path $c -EA SilentlyContinue).ParentPath; if (-not $p) {{ break }}; if ([IO.Path]::GetFullPath($p) -ieq $t) {{ $ok=$true; break }}; $c=$p }}; $ok }} | % {{ \"$($_.Id)|$($_.Name)\" }}",
            new() { ["VMLAB_TARGET"] = Path.GetFullPath(Path.Combine(Paths.Images, imageFile)) })
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    static void RemoveStandbyVms()
    {
        foreach (var vm in StandbyVms()) RemoveVmById(vm.Id, requireStandby: true);
    }

    internal static (Guid Id, string Name)[] CreatingVms(string? imageFile = null) =>
        VmsByFilter(CreatingVmFilter, imageFile);

    internal static (Guid Id, string Name)[] ProvisioningVms(string? imageFile = null) =>
        VmsByFilter(ProvisioningVmFilter, imageFile);

    static (Guid Id, string Name)[] VmsByFilter(string filter, string? imageFile)
    {
        if (imageFile is null)
            return ParseVmLines(RunPsWithEnv($"Get-VM | ? {{ {filter} }} | % {{ \"$($_.Id)|$($_.Name)\" }}", [])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return ParseVmLines(RunPsWithEnv(
            $"$t=$env:VMLAB_TARGET; Get-VM | ? {{ {filter} }} | ? {{ $c=(@(Get-VMHardDiskDrive -VM $_)[0]).Path; $ok=$false; for ($i=0; $i -lt 64 -and $c; $i++) {{ $p=(Get-VHD -Path $c -EA SilentlyContinue).ParentPath; if (-not $p) {{ break }}; if ([IO.Path]::GetFullPath($p) -ieq $t) {{ $ok=$true; break }}; $c=$p }}; $ok }} | % {{ \"$($_.Id)|$($_.Name)\" }}",
            new() { ["VMLAB_TARGET"] = Path.GetFullPath(Path.Combine(Paths.Images, imageFile)) })
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    internal const string RemoveVmByIdScript =
        "$id=[guid]$env:VMLAB_VM_ID; $reqSb=$env:VMLAB_REQ_SB -eq '1'; $skipSbLock=$env:VMLAB_SKIP_SB_LOCK -eq '1'; $cl=[IO.Path]::GetFullPath($env:VMLAB_CLONES).TrimEnd('\\') + '\\'; " +
        "$mName=if($env:VMLAB_MUTEX){$env:VMLAB_MUTEX}else{'Global\\vmlab-standby-claim'}; $mtx=$null; $locked=$false; " +
        "try { " +
        "if ($reqSb -and -not $skipSbLock) { if ($mName -like 'Global\\*') { $ms=New-Object System.Security.AccessControl.MutexSecurity; $ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'),[System.Security.AccessControl.MutexRights]::FullControl,[System.Security.AccessControl.AccessControlType]::Allow))); $ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'),[System.Security.AccessControl.MutexRights]::FullControl,[System.Security.AccessControl.AccessControlType]::Allow))); $cn=$false; $mtx=New-Object System.Threading.Mutex($false,$mName,[ref]$cn,$ms) } else { $mtx=New-Object System.Threading.Mutex($false,$mName) }; try { $locked=$mtx.WaitOne(30000) } catch [System.Threading.AbandonedMutexException] { $locked=$true }; if (-not $locked) { return } }; " +
        "$v=Get-VM -Id $id -EA SilentlyContinue; if (-not $v) { return }; " +
        "$isSb=$v.Name -like 'vmlab-standby-*' -and ($v.Notes -like 'vmlab-standby*' -or ($v.Notes -match '^vmlab(-provisioning)?(;|$)' -and $v.State -eq 'Saved' -and [bool](Get-VMSnapshot -VM $v -Name 'vmlab-clean' -EA SilentlyContinue))); " +
        "if ($reqSb -and -not $isSb) { return }; " +
        "$files=@(); $seeds=@(@(Get-VMHardDiskDrive -VM $v -EA SilentlyContinue | % Path) + @(Get-VMSnapshot -VM $v -EA SilentlyContinue | % { Get-VMHardDiskDrive -VMSnapshot $_ -EA SilentlyContinue | % Path })); " +
        "foreach ($c in $seeds) { for ($i=0; $i -lt 64 -and $c; $i++) { $cf=try{[IO.Path]::GetFullPath($c)}catch{$null}; if (-not $cf -or -not $cf.StartsWith($cl,'OrdinalIgnoreCase')) { break }; $files += $cf; $files += [IO.Path]::ChangeExtension($cf,'.mrt'); $files += [IO.Path]::ChangeExtension($cf,'.rct'); $c=(Get-VHD -Path $cf -EA SilentlyContinue).ParentPath } }; " +
        "$t=[Diagnostics.Stopwatch]::StartNew(); while ($t.Elapsed.TotalSeconds -lt 30 -and $v.State.ToString() -in 'Stopping','Saving','Pausing','Reset','Starting','Resuming','FastSaving','ForceShutdown','ForceReboot') { Start-Sleep -Milliseconds 200; $v=Get-VM -Id $id -EA SilentlyContinue; if (-not $v) { break } }; " +
        "if ($v -and $v.State -ne 'Off') { Stop-VM -VM $v -TurnOff -Force -EA Stop }; " +
        "if ($v) { Remove-VM -VM $v -Force -EA Stop }; " +
        "if (-not (Get-VM -Id $id -EA SilentlyContinue)) { foreach ($f in ($files | Select-Object -Unique)) { if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force -EA SilentlyContinue } } } " +
        "} finally { if ($locked -and $mtx) { try { $mtx.ReleaseMutex() } catch { } }; if ($mtx) { $mtx.Dispose() } }";

    // Removes a VM strictly by Hyper-V VM Id (passed via environment, never interpolated into PowerShell),
    // confirming removal before deleting canonicalized clone disks.
    internal static void RemoveVmById(Guid vmId, bool requireStandby, bool alreadyHoldsStandbyLock = false)
    {
        RunPsWithEnv(RemoveVmByIdScript, new()
        {
            ["VMLAB_VM_ID"] = vmId.ToString("D"),
            ["VMLAB_REQ_SB"] = requireStandby ? "1" : "0",
            ["VMLAB_SKIP_SB_LOCK"] = alreadyHoldsStandbyLock ? "1" : "0",
            ["VMLAB_CLONES"] = Path.Combine(Paths.Data, "clones"),
        });
    }

    internal sealed class MutexLease(Mutex mutex) : IDisposable
    {
        Mutex? _mutex = mutex;
        public void Dispose()
        {
            var m = Interlocked.Exchange(ref _mutex, null);
            if (m is null) return;
            try { m.ReleaseMutex(); } catch { }
            m.Dispose();
        }
    }

    internal static IDisposable? TryAcquireOneAtATime(string mutexName = @"Global\vmlab-setup", int timeoutMs = 0)
    {
        var m = mutexName.StartsWith(@"Global\", StringComparison.OrdinalIgnoreCase)
            ? Config.CreateAdminMutex(mutexName)
            : new Mutex(false, mutexName);
        try
        {
            if (m.WaitOne(timeoutMs)) return new MutexLease(m);
        }
        catch (AbandonedMutexException)
        {
            return new MutexLease(m);
        }
        m.Dispose();
        return null;
    }

    internal static IDisposable OneAtATime(string mutexName = @"Global\vmlab-setup") =>
        TryAcquireOneAtATime(mutexName, timeoutMs: 0)
            ?? throw new InvalidOperationException("another vmlab setup, uninstall, or image build is running");

    internal static bool IsDismSuccessExitCode(int exitCode) => exitCode is 0 or 3010;
    internal static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    static void Say(string m) => Console.WriteLine(m);
    internal static void TryDelete(string f)
    {
        try
        {
            if (!File.Exists(f)) return;
            if (!File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint))
                File.SetAttributes(f, FileAttributes.Normal);
            File.Delete(f);
        }
        catch { }
    }

    static void DeleteDirContentsNoFollow(string dir)
    {
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            bool isReparse = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (entry is DirectoryInfo sub)
            {
                if (!isReparse) DeleteDirContentsNoFollow(sub.FullName);
                Directory.Delete(sub.FullName, recursive: false);
            }
            else
            {
                if (!isReparse) entry.Attributes = FileAttributes.Normal;
                File.Delete(entry.FullName);
            }
        }
    }

    internal static bool TryDeleteDir(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return true;
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return false;
            DeleteDirContentsNoFollow(dir);
            Directory.Delete(dir, recursive: false);
            return true;
        }
        catch { return false; }
    }
    static bool ServiceExists(string n) => RunOut(SysExe("sc.exe"), $"query {n}").Contains("SERVICE_NAME", StringComparison.OrdinalIgnoreCase);

    static bool WaitFor(string state)
    {
        for (int i = 0; i < 60; i++) { if (RunOut(SysExe("sc.exe"), "query vmlab").Contains(state)) return true; Thread.Sleep(500); }
        return false;
    }

    // One command-line argument, quoted so Windows programs read it back exactly (a path ending in '\' included).
    internal static string Quote(string s)
    {
        if (s.Length > 0 && s.IndexOfAny([' ', '\t', '"']) < 0) return s;
        var sb = new StringBuilder("\""); int slashes = 0;
        foreach (var ch in s)
        {
            if (ch == '\\') { slashes++; continue; }
            sb.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes).Append(ch); slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }

    static int Run(string exe, string args, bool check = true, bool echo = false)
    {
        using var p = Process.Start(CreateStartInfo(exe, args))!;
        p.OutputDataReceived += (_, e) => { if (echo && e.Data is { Length: > 0 }) Console.WriteLine("  " + e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) Console.WriteLine("  " + e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine(); p.WaitForExit();
        if (check && p.ExitCode != 0) throw new InvalidOperationException($"{exe} {args} failed ({p.ExitCode})");
        return p.ExitCode;
    }

    static string RunOut(string exe, string args)
    {
        using var p = Process.Start(CreateStartInfo(exe, args))!;
        var o = p.StandardOutput.ReadToEnd(); p.WaitForExit(); return o;
    }

    // The system PATH is REG_EXPAND_SZ (it contains %SystemRoot% and the like). It's edited as stored, unexpanded, and
    // written back as REG_EXPAND_SZ; vmlab 0.2 and earlier wrote REG_SZ, which this also repairs.
    const string EnvKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    static void EditPath(Func<string, string> edit)
    {
        using var k = Registry.LocalMachine.OpenSubKey(EnvKey, true)!;
        var path = (string)k.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames)!;
        var updated = edit(path);
        if (updated == path && k.GetValueKind("Path") == RegistryValueKind.ExpandString) return;
        k.SetValue("Path", updated, RegistryValueKind.ExpandString);
        SendMessageTimeoutW(0xFFFF, 0x1A, 0, "Environment", 2, 5000, out _);  // WM_SETTINGCHANGE to all windows
    }

    internal static string TrimTrailingSeparators(string path)
    {
        var result = path;
        while (result.Length > 0)
        {
            var trimmed = Path.TrimEndingDirectorySeparator(result);
            if (trimmed.Length == result.Length)
                break;
            result = trimmed;
        }
        return result;
    }

    internal static string NormalizePathDir(string path) =>
        TrimTrailingSeparators(Path.GetFullPath(path));

    static bool PathEntryMatchesDir(string rawEntry, string expectedNormalizedDir, bool expandEnv, bool requireFullyQualified)
    {
        var trimmed = rawEntry.Trim().Trim('"').Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return false;
        var candidate = expandEnv ? Environment.ExpandEnvironmentVariables(trimmed).Trim() : trimmed;
        if (requireFullyQualified)
        {
            if (!Path.IsPathFullyQualified(candidate)) return false;
            try
            {
                return NormalizePathDir(candidate).Equals(expectedNormalizedDir, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
        return TrimTrailingSeparators(candidate).Replace('/', '\\').Equals(expectedNormalizedDir, StringComparison.OrdinalIgnoreCase);
    }

    static string NormalizeExpectedDir(string dir, bool requireFullyQualified) =>
        requireFullyQualified
            ? NormalizePathDir(dir)
            : TrimTrailingSeparators(dir.Trim().Trim('"').Trim()).Replace('/', '\\');

    internal static bool PathContainsDir(string? path, string dir, bool expandEnv = false, bool requireFullyQualified = false)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(dir))
            return false;
        var expected = NormalizeExpectedDir(dir, requireFullyQualified);
        foreach (var raw in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (PathEntryMatchesDir(raw, expected, expandEnv, requireFullyQualified))
                return true;
        }
        return false;
    }

    // Removes a legacy pre-MSI entry without trailing backslash (e.g. "C:\Program Files\vmlab") when the MSI's
    // trailing-backslash entry ("C:\Program Files\vmlab\") is already present so MSI owns a single clean PATH entry.
    internal static string StripLegacyNonSlashProgramPath(string? path, string programDir)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(programDir))
            return path ?? "";
        var noSlash = TrimTrailingSeparators(programDir.Trim().Trim('"').Trim()).Replace('/', '\\');
        var withSlash = noSlash + "\\";
        var parts = path.Split(';');
        bool hasWithSlash = parts.Any(raw =>
            raw.Trim().Trim('"').Trim().Replace('/', '\\').Equals(withSlash, StringComparison.OrdinalIgnoreCase));
        if (!hasWithSlash) return path;
        return string.Join(";", parts.Where(raw =>
            !raw.Trim().Trim('"').Trim().Replace('/', '\\').Equals(noSlash, StringComparison.OrdinalIgnoreCase)));
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll")]
    private static partial uint WTSGetActiveConsoleSessionId();

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQueryUserToken(uint sessionId, out nint phToken);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateSessionsW(nint hServer, uint reserved, uint version, out nint ppSessionInfo, out uint pCount);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(nint pMemory);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool LookupAccountSidW(
        string? lpSystemName,
        byte* lpSid,
        ushort* lpName,
        ref uint cchName,
        ushort* lpReferencedDomainName,
        ref uint cchReferencedDomainName,
        out int peUse);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeoutW(nint hwnd, uint msg, nint wParam, string lParam, uint flags, uint timeout, out nint result);
}
