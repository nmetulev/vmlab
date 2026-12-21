using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Vmlab;

// vmlab setup [--user DOMAIN\name] [--standby on|off]   (as admin; asks for elevation if needed)
// vmlab uninstall [--purge] [--force]
static partial class Setup
{
    internal const string MsiUpgradeCode = "{7E93899B-82A1-4E53-9F9E-464212C75C16}";

    internal sealed record SetupOptions(
        string? User,
        string? UserSid,
        bool? Standby,
        bool SuppressNextStep = false,
        bool MsiPostInstall = false,
        bool MsiUninstall = false,
        string? MsiInstallerSid = null,
        bool MsiIsUpgrade = false,
        int? MsiUiLevel = null);

    [GeneratedRegex(@"^S-1-5-21-[0-9]+-[0-9]+-[0-9]+-([0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex DomainUserSidRx();

    [GeneratedRegex(@"^S-1-12-1-[0-9]+-[0-9]+-[0-9]+-[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EntraUserSidRx();

    const int ErrorCancelled = 1223;
    const uint IoReparseTagWof = 0x80000017;
    const uint IoReparseTagCloudMask = 0xFFFF0FFF;
    const uint IoReparseTagCloudBase = 0x9000001A;
    const uint FileFlagOpenReparsePoint = 0x00200000;
    const uint GenericRead = 0x80000000;
    const uint FileShareRead = 0x00000001;
    const uint OpenExisting = 3;
    const int FileAttributeTagInfoClass = 9;
    const uint VolumeNameNt = 0x2;
    const uint WtsInvalidSessionId = 0xFFFFFFFF;
    const int WtsStateActive = 0;

    [StructLayout(LayoutKind.Sequential)]
    struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WtsSessionInfoW
    {
        public uint SessionId;
        public nint WinStationName;
        public int State;
    }

    // Only transparent file-backing reparse tags (CompactOS WOF and OneDrive cloud files) are allowed when copying
    // an executable into Program Files; fails closed on APPEXECLINK (0x8000001B), name surrogates, and unknown tags.
    internal static bool IsBenignFileReparseTag(uint tag) =>
        tag == IoReparseTagWof || (tag & IoReparseTagCloudMask) == IoReparseTagCloudBase;

    internal static InvalidOperationException FormatElevationError(System.ComponentModel.Win32Exception ex, string action = "setup")
    {
        if (ex.NativeErrorCode == ErrorCancelled)
            return new InvalidOperationException($"administrator permission is needed for {action}");
        return new InvalidOperationException($"could not start elevated {action} (Win32 error {ex.NativeErrorCode}): {ex.Message}");
    }

    internal static string[] BuildInstallElevateArgs(string[] args, string userSid) =>
        ["setup", .. args, "--user-sid", userSid];

    internal static string[] BuildUninstallElevateArgs(string[] args) =>
        ["uninstall", .. args];

    // Restricts allowed SIDs to individual local/AD user accounts (RID 500 or >= 1000, excluding domain
    // group RIDs 512-999) and 4-subauthority Entra ID user SIDs (S-1-12-1-a-b-c-d). Rejects Everyone (S-1-1-0),
    // Authenticated Users (S-1-5-11), Users (S-1-5-32-545), and LocalSystem/service SIDs (S-1-5-18/19/20).
    internal static bool IsAllowedUserSid(string? sid)
    {
        if (!TryNormalizeSid(sid, out var normalized)) return false;
        var m = DomainUserSidRx().Match(normalized);
        if (m.Success)
            return uint.TryParse(m.Groups[1].Value, out var rid) && (rid == 500 || rid >= 1000);
        return EntraUserSidRx().IsMatch(normalized);
    }

    // Explicit --user always overrides the implicit --user-sid added when UAC elevates setup.
    internal static string ResolveTargetSid(
        string? user,
        string? userSid,
        Func<string, string> translateAccount,
        Func<string> getCurrentSid)
    {
        if (user is not null)
        {
            var translated = translateAccount(user);
            if (!IsAllowedUserSid(translated))
                throw new ArgumentException($"account '{user}' resolved to '{translated}', which is not an individual user account SID");
            return translated;
        }
        if (userSid is not null)
        {
            if (!IsAllowedUserSid(userSid))
                throw new ArgumentException($"invalid SID '{userSid}' passed to --user-sid");
            TryNormalizeSid(userSid, out var normalized);
            return normalized;
        }
        return getCurrentSid();
    }

    internal static string? ResolveMsiTargetSid(
        string? user,
        string? userSid,
        string? installerSid,
        bool isUpgrade,
        bool hasExistingAllowedSids,
        int? uiLevel,
        Func<string, string> translateAccount,
        Func<string?> getActiveConsoleUserSid)
    {
        if (!string.IsNullOrWhiteSpace(user))
        {
            var translated = translateAccount(user);
            if (!IsAllowedUserSid(translated))
                throw new ArgumentException($"account '{user}' resolved to '{translated}', which is not an individual user account SID");
            return translated;
        }
        if (!string.IsNullOrWhiteSpace(userSid))
        {
            if (!IsAllowedUserSid(userSid))
                throw new ArgumentException($"invalid SID '{userSid}' passed to --user-sid");
            TryNormalizeSid(userSid, out var normalized);
            return normalized;
        }
        if (isUpgrade || hasExistingAllowedSids)
            return null;
        if (IsAllowedUserSid(installerSid))
        {
            TryNormalizeSid(installerSid, out var normInstaller);
            return normInstaller;
        }
        // Only fall back to the active console user on fresh interactive UI installs (UILevel >= 3),
        // never on silent unattended LocalSystem deployments (UILevel == 2).
        if (uiLevel.HasValue && uiLevel.Value < 3)
            return null;
        var consoleSid = getActiveConsoleUserSid();
        return IsAllowedUserSid(consoleSid) && TryNormalizeSid(consoleSid, out var normConsole) ? normConsole : null;
    }

    static string? TryQuerySessionUserSid(uint sessionId)
    {
        if (sessionId == 0 || sessionId == WtsInvalidSessionId) return null;
        if (!WTSQueryUserToken(sessionId, out var token) || token == 0) return null;
        try
        {
            using var id = new WindowsIdentity(token);
            var sid = id.User?.Value;
            return IsAllowedUserSid(sid) ? sid : null;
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

    internal static string AccessEnabledMessage(string sid, string? requestedUser, Func<string, string?>? resolveSidName = null)
    {
        string? resolved = null;
        try { resolved = (resolveSidName ?? TryResolveSidName)(sid); } catch { }
        var label = !string.IsNullOrWhiteSpace(resolved)
            ? resolved
            : !string.IsNullOrWhiteSpace(requestedUser)
                ? requestedUser
                : sid;
        return $"Non-admin access is enabled for {label}.";
    }

    static string? TryResolveSidName(string sid)
    {
        try { return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value; }
        catch { return null; }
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

    internal static string UninstallMessage(bool purge) =>
        purge
            ? "vmlab removed (including the base image)."
            : $"vmlab removed. The base image is kept in {Paths.Data} (use --purge to delete it).";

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

    static SetupOptions ParseMsiArgs(string[] a)
    {
        if (a[0] == "--msi-uninstall")
        {
            if (a.Length != 1)
                throw new ArgumentException("unexpected argument passed to --msi-uninstall");
            return new SetupOptions(null, null, null, MsiUninstall: true);
        }

        // Exact 7-argument positional schema from packaging/msi/vmlab.wxs prevents quote breakout and flag injection.
        if (a.Length != 7)
            throw new ArgumentException($"--msi-postinstall requires 6 property arguments, got {a.Length - 1}");

        var userSid = ParseMsiEqualsArg(a[1], "--user-sid=");
        var user = ParseMsiEqualsArg(a[2], "--user=", rejectUserDelimiters: true);
        var standbyOpt = ParseMsiEqualsArg(a[3], "--standby=");
        var installerSid = ParseMsiEqualsArg(a[4], "--installer-sid=");
        var isUpgradeOpt = ParseMsiEqualsArg(a[5], "--is-upgrade=");
        var uiLevelOpt = ParseMsiEqualsArg(a[6], "--ui-level=");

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
        int? uiLevel = null;
        if (uiLevelOpt is not null)
        {
            if (!int.TryParse(uiLevelOpt, out var parsedUi) || parsedUi < 0)
                throw new ArgumentException($"invalid --ui-level value '{uiLevelOpt}'");
            uiLevel = parsedUi;
        }
        return new SetupOptions(
            user, userSid, standbySetting,
            MsiPostInstall: true,
            MsiInstallerSid: installerSid,
            MsiIsUpgrade: isUpgrade,
            MsiUiLevel: uiLevel);
    }

    internal static SetupOptions ParseArgs(string[] a, bool? isArm64 = null)
    {
        if (a.Length > 0 && a[0] is "--msi-postinstall" or "--msi-uninstall")
            return ParseMsiArgs(a);

        const string usage = "usage: vmlab setup [--user DOMAIN\\name] [--standby on|off]";
        string? user = null, userSid = null, standbyOpt = null;
        bool suppressNextStep = false;
        for (int i = 0; i < a.Length; i++)
        {
            var arg = a[i];
            switch (arg)
            {
                case "--eval":
                case "--image":
                case "--name":
                case "--provision":
                case "--force":
                    var hint = (isArm64 ?? Help.IsArm64())
                        ? "vmlab image add --source <windows-arm64.iso> (in an Administrator terminal)"
                        : "vmlab image add --eval   or   vmlab image add --source <windows.iso>";
                    throw new ArgumentException($"'{arg}' is no longer part of 'vmlab setup'. First install with 'vmlab setup', then build images with: {hint}");
                case "--user":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"--user needs a user name. {usage}");
                    user = a[++i]; break;
                case "--user-sid":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException("--user-sid needs a SID");
                    userSid = a[++i]; break;
                case "--no-next-step":
                    suppressNextStep = true; break;
                case "--log-pipe":
                case "--log-pid":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"{arg} needs a value");
                    i++; break;
                case "--standby":
                    if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException("--standby must be 'on' or 'off'");
                    standbyOpt = a[++i]; break;
                default:
                    throw new ArgumentException($"unknown option '{arg}'. {usage}");
            }
        }
        bool? standbySetting = standbyOpt?.ToLowerInvariant() switch
        {
            null => null,
            "on" or "true" => true,
            "off" or "false" => false,
            _ => throw new ArgumentException("--standby must be 'on' or 'off'"),
        };
        return new SetupOptions(user, userSid, standbySetting, suppressNextStep);
    }

    internal static string NextStepMessage(int imageCount, bool isArm64, bool sharedPc = false)
    {
        if (imageCount > 0)
            return "Done. Open a new terminal and try:  vmlab new";
        if (isArm64)
            return """
              vmlab is installed and added to PATH. Open an Administrator terminal and create your first base image:
                vmlab image add --source <windows-arm64.iso>  (Windows 10/11 Arm64 ISO or VHDX)
              """;
        if (sharedPc)
            return """
              vmlab is installed and added to PATH. Open an Administrator terminal and create the first base image:
                vmlab image add --eval                  (free 90-day Windows 11 Eval, x64)
                vmlab image add --source <windows.iso>  (local Windows ISO or VHDX)
              """;
        return """
          vmlab is installed and added to PATH. Open a new terminal and create your first base image:
            vmlab image add --eval                  (free 90-day Windows 11 Eval, x64, no admin)
            vmlab image add --source <windows.iso>  (local Windows ISO or VHDX, run as admin)
          """;
    }

    internal const int ExitRebootRequired = 3010;

    internal sealed record ServiceUpgradeOps(
        string ProgramDir,
        string ExePath,
        string ScriptsDir,
        string ExpectedVersion,
        bool UpdateExe,
        bool UpdateScripts,
        Action<string> StageExe,
        Action<string> StageScripts,
        Func<bool> ServiceExists,
        Func<bool> IsServiceRunning,
        Func<bool> StopService,
        Action CreateService,
        Action StartService,
        Func<bool> WaitForRunning,
        Func<string?> PingServiceVersion,
        Action? DeleteService = null,
        Action? OnStoppedBeforeSwap = null,
        Action? OnSwappedBeforeStart = null,
        Action<string>? SweepBackups = null,
        Action<string>? Log = null,
        Action<string, string>? MoveFile = null,
        Action<string, string>? MoveDirectory = null);

    internal static int EnableHyperV(Func<int> runDism, Action<string> log)
    {
        log("Hyper-V isn't enabled. Enabling it now...");
        var dismCode = runDism();
        if (!IsDismSuccessExitCode(dismCode))
            throw new InvalidOperationException($"dism.exe /online /enable-feature /featurename:Microsoft-Hyper-V-All /all /norestart failed ({dismCode})");
        log("Restart your PC, then run this setup again.");
        return ExitRebootRequired;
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

    static void RemoveOrMoveAsideFile(string path, string fallbackPath, Action<string, string> moveFile)
    {
        if (!File.Exists(path)) return;
        TryDelete(path);
        if (!File.Exists(path)) return;
        moveFile(path, fallbackPath);
        TryDelete(fallbackPath);
    }

    static void RemoveOrMoveAsideDir(string path, string fallbackPath, Action<string, string> moveDir)
    {
        if (!Directory.Exists(path)) return;
        if (TryDeleteDir(path) && !Directory.Exists(path)) return;
        moveDir(path, fallbackPath);
        TryDeleteDir(fallbackPath);
    }

    // Stages the new executable and complete script set before stopping the running service, tracks both moved-aside
    // backups explicitly, verifies the restarted service answers a versioned ping, and rolls back both exe and scripts
    // + restarts the previous service if publishing, startup, or ping verification fails.
    internal static void UpgradeService(ServiceUpgradeOps ops)
    {
        Directory.CreateDirectory(ops.ProgramDir);
        // Preserve any *.old recovery backups until the new service passes versioned ping.
        SweepProgramTemps(ops.ProgramDir, includeOldBackups: false);

        bool serviceExists = ops.ServiceExists();
        bool serviceWasRunning = serviceExists && ops.IsServiceRunning();
        bool needsSwap = ops.UpdateExe || ops.UpdateScripts;
        var moveFile = ops.MoveFile ?? ((src, dst) => File.Move(src, dst));
        var moveDir = ops.MoveDirectory ?? ((src, dst) => Directory.Move(src, dst));
        var tag = Guid.NewGuid().ToString("N");

        string? stagedExe = null;
        string? stagedScripts = null;
        string? backupExe = null;
        string? backupScripts = null;
        bool stoppedService = false;
        bool hadBackup = false;
        bool placedNewExe = false;
        bool placedNewScripts = false;
        bool createdService = false;
        bool startedService = false;
        bool committed = false;

        try
        {
            // Stage full binary and script set into admin-only ProgramDir BEFORE touching the running service so
            // full-disk or I/O failures leave the existing service running uninterrupted.
            if (ops.UpdateExe)
            {
                stagedExe = $"{ops.ExePath}.{tag}.stage";
                ops.StageExe(stagedExe);
            }
            if (ops.UpdateScripts)
            {
                stagedScripts = $"{ops.ScriptsDir}.{tag}.stage";
                ops.StageScripts(stagedScripts);
            }

            if (needsSwap && serviceExists)
            {
                ops.Log?.Invoke("Stopping the vmlab service");
                if (!ops.StopService())
                    throw new InvalidOperationException("the vmlab service didn't stop, so nothing was changed. Try again in a minute.");
                stoppedService = true;
            }

            try
            {
                if (stoppedService) ops.OnStoppedBeforeSwap?.Invoke();

                if (needsSwap)
                {
                    if (ops.UpdateExe) ops.Log?.Invoke($"Installing to {ops.ProgramDir}");
                    if (stagedExe is not null)
                    {
                        // vmlab.exe may still be running (an agent's 'vmlab mcp', for example). A running exe can't be
                        // overwritten but can be renamed, so move it aside and delete it only after the new service passes ping.
                        if (File.Exists(ops.ExePath))
                        {
                            var bExe = $"{ops.ExePath}.{tag}.old";
                            moveFile(ops.ExePath, bExe);
                            backupExe = bExe;
                            hadBackup = true;
                        }
                        moveFile(stagedExe, ops.ExePath);
                        stagedExe = null;
                        placedNewExe = true;
                    }
                    if (stagedScripts is not null)
                    {
                        if (Directory.Exists(ops.ScriptsDir))
                        {
                            var bScripts = $"{ops.ScriptsDir}.{tag}.old";
                            moveDir(ops.ScriptsDir, bScripts);
                            backupScripts = bScripts;
                            hadBackup = true;
                        }
                        moveDir(stagedScripts, ops.ScriptsDir);
                        stagedScripts = null;
                        placedNewScripts = true;
                    }
                    ops.OnSwappedBeforeStart?.Invoke();
                }

                if (!ops.ServiceExists() && File.Exists(ops.ExePath))
                {
                    ops.CreateService();
                    serviceExists = true;
                    createdService = true;
                }

                bool mustStart = stoppedService || !ops.IsServiceRunning();
                if (serviceExists && mustStart)
                {
                    ops.Log?.Invoke("Starting the vmlab service");
                    ops.StartService();
                    startedService = true;
                    if (!ops.WaitForRunning())
                        throw new InvalidOperationException("the vmlab service didn't start. See C:\\ProgramData\\vmlab\\logs\\service.log");
                }

                // Always verify the running service answers a versioned ping (including no-swap retries).
                if (serviceExists)
                {
                    var ver = ops.PingServiceVersion();
                    if (string.IsNullOrEmpty(ver))
                        throw new InvalidOperationException("the vmlab service did not respond to ping after starting. See C:\\ProgramData\\vmlab\\logs\\service.log");
                    if (!string.Equals(ver, ops.ExpectedVersion, StringComparison.Ordinal))
                        throw new InvalidOperationException($"the vmlab service responded with version '{ver}' instead of expected '{ops.ExpectedVersion}'.");
                }

                // Versioned ping passed: commit point reached. Do not roll back on post-commit cleanup errors.
                committed = true;
            }
            catch (Exception ex) when (hadBackup || stoppedService || placedNewExe || placedNewScripts || createdService || startedService)
            {
                bool canRestorePrevious = hadBackup || (stoppedService && serviceWasRunning);
                bool restoredPreviousService = false;
                var rollbackErrors = new List<string>();
                try
                {
                    if (ops.ServiceExists() && (startedService || ops.IsServiceRunning()))
                    {
                        if (!ops.StopService())
                            rollbackErrors.Add("could not stop failed service before rollback");
                    }
                }
                catch (Exception re) { rollbackErrors.Add($"stopping failed service: {re.Message}"); }

                // Only restore or remove live files once the failed service is confirmed stopped (avoids mutating
                // exe/scripts underneath a still-running service and preserves *.old recovery backups).
                if (rollbackErrors.Count == 0)
                {
                    if (backupExe is not null)
                    {
                        try
                        {
                            RemoveOrMoveAsideFile(ops.ExePath, $"{ops.ExePath}.{tag}.failed", moveFile);
                            moveFile(backupExe, ops.ExePath);
                            backupExe = null;
                        }
                        catch (Exception re) { rollbackErrors.Add($"restoring vmlab.exe: {re.Message}"); }
                    }
                    else if (placedNewExe)
                    {
                        try { RemoveOrMoveAsideFile(ops.ExePath, $"{ops.ExePath}.{tag}.failed", moveFile); }
                        catch (Exception re) { rollbackErrors.Add($"cleaning failed vmlab.exe: {re.Message}"); }
                    }

                    if (backupScripts is not null)
                    {
                        try
                        {
                            RemoveOrMoveAsideDir(ops.ScriptsDir, $"{ops.ScriptsDir}.{tag}.failed", moveDir);
                            moveDir(backupScripts, ops.ScriptsDir);
                            backupScripts = null;
                        }
                        catch (Exception re) { rollbackErrors.Add($"restoring scripts: {re.Message}"); }
                    }
                    else if (placedNewScripts)
                    {
                        try { RemoveOrMoveAsideDir(ops.ScriptsDir, $"{ops.ScriptsDir}.{tag}.failed", moveDir); }
                        catch (Exception re) { rollbackErrors.Add($"cleaning failed scripts: {re.Message}"); }
                    }

                    if (createdService && !hadBackup)
                    {
                        try { ops.DeleteService?.Invoke(); }
                        catch (Exception re) { rollbackErrors.Add($"removing failed service: {re.Message}"); }
                    }

                    // Never start the service if stopping or restoring exe/scripts failed (avoids running mixed versions).
                    if (canRestorePrevious && rollbackErrors.Count == 0 && ops.ServiceExists() && File.Exists(ops.ExePath))
                    {
                        try
                        {
                            ops.Log?.Invoke("Restoring previous vmlab service");
                            ops.StartService();
                            if (!ops.WaitForRunning())
                                rollbackErrors.Add("previous vmlab service did not reach RUNNING");
                            else if (string.IsNullOrEmpty(ops.PingServiceVersion()))
                                rollbackErrors.Add("previous vmlab service did not respond to ping");
                            else
                                restoredPreviousService = true;
                        }
                        catch (Exception re) { rollbackErrors.Add($"restarting previous service: {re.Message}"); }
                    }
                }

                if (rollbackErrors.Count > 0)
                    throw new InvalidOperationException($"{ex.Message} ({(canRestorePrevious ? "rollback" : "cleanup")} also failed: {string.Join("; ", rollbackErrors)})", ex);
                if (restoredPreviousService)
                    throw new InvalidOperationException($"{ex.Message} Restored the previous vmlab service.", ex);
                throw;
            }

            if (committed)
            {
                try
                {
                    if (backupExe is not null) TryDelete(backupExe);
                    if (backupScripts is not null) TryDeleteDir(backupScripts);
                    if (ops.SweepBackups is not null) ops.SweepBackups(ops.ProgramDir);
                    else SweepProgramTemps(ops.ProgramDir, includeOldBackups: true);
                }
                catch (Exception ce)
                {
                    ops.Log?.Invoke($"Warning: post-upgrade backup cleanup failed ({ce.Message})");
                }
            }
        }
        finally
        {
            if (stagedExe is not null) TryDelete(stagedExe);
            if (stagedScripts is not null) TryDeleteDir(stagedScripts);
        }
    }

    static bool IsServiceRunning(string name) => Client.ServicePid(name) != 0;

    static string? PingServiceOnce()
    {
        var resp = Client.Check(Client.Call(new System.Text.Json.Nodes.JsonObject { ["verb"] = "ping" }, 5).GetAwaiter().GetResult());
        return resp["version"]?.GetValue<string>();
    }

    internal static unsafe string CurrentProcessImagePath()
    {
        uint len = 32768;
        var buf = new ushort[len];
        fixed (ushort* p = buf)
        {
            if (QueryFullProcessImageNameW(GetCurrentProcess(), 0, p, &len) && len > 0)
                return new string((char*)p, 0, (int)len);
        }
        throw new InvalidOperationException($"could not resolve current executable path (Win32 error {Marshal.GetLastWin32Error()})");
    }

    static unsafe string FinalNtPath(SafeFileHandle handle)
    {
        uint len = 32768;
        var buf = new ushort[len];
        fixed (ushort* p = buf)
        {
            uint ret = GetFinalPathNameByHandleW(handle, p, len, VolumeNameNt);
            if (ret == 0 || ret >= len)
                throw new InvalidOperationException($"could not verify pinned executable path (Win32 error {Marshal.GetLastWin32Error()})");
            return new string((char*)p, 0, (int)ret);
        }
    }

    static unsafe string CurrentMappedImageNtPath()
    {
        var mod = GetModuleHandleW(null);
        if (mod == 0)
            throw new InvalidOperationException($"could not resolve running module handle (Win32 error {Marshal.GetLastWin32Error()})");
        uint len = 32768;
        var buf = new ushort[len];
        fixed (ushort* p = buf)
        {
            uint ret = K32GetMappedFileNameW(GetCurrentProcess(), mod, p, len);
            if (ret == 0 || ret >= len)
                throw new InvalidOperationException($"could not resolve running image NT path (Win32 error {Marshal.GetLastWin32Error()})");
            return new string((char*)p, 0, (int)ret);
        }
    }

    // Opens the executable without following reparse points, checks attributes directly on the open handle (closing
    // check-then-open symlink races), holds FILE_SHARE_READ only (blocking write/delete/rename), and optionally
    // verifies the open handle's final NT path matches the running process's live mapped image.
    internal static unsafe FileStream OpenPinnedExecutable(string exePath, bool verifyMappedImage = false)
    {
        var rawHandle = CreateFileW(exePath, GenericRead, FileShareRead, 0, OpenExisting, FileFlagOpenReparsePoint, 0);
        if (rawHandle == new nint(-1))
            throw new IOException($"could not open executable '{exePath}' (Win32 error {Marshal.GetLastWin32Error()})");
        var handle = new SafeFileHandle(rawHandle, ownsHandle: true);
        FileStream? fs = null;
        try
        {
            FileAttributeTagInfo tagInfo;
            if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, &tagInfo, (uint)sizeof(FileAttributeTagInfo)))
                throw new IOException($"could not inspect attributes of '{exePath}' (Win32 error {Marshal.GetLastWin32Error()})");

            if ((tagInfo.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            {
                if (!IsBenignFileReparseTag(tagInfo.ReparseTag))
                    throw new InvalidOperationException($"refusing to copy reparse point '{exePath}' as the vmlab service binary");
                // Transparent backing reparse points (CompactOS WOF / OneDrive) must be opened without
                // FILE_FLAG_OPEN_REPARSE_POINT so reads transparently hydrate/decompress the file bytes.
                handle.Dispose();
                var backed = CreateFileW(exePath, GenericRead, FileShareRead, 0, OpenExisting, 0, 0);
                if (backed == new nint(-1))
                    throw new IOException($"could not open backed executable '{exePath}' (Win32 error {Marshal.GetLastWin32Error()})");
                handle = new SafeFileHandle(backed, ownsHandle: true);
            }

            if (verifyMappedImage)
            {
                var openedNtPath = FinalNtPath(handle);
                var mappedNtPath = CurrentMappedImageNtPath();
                if (!openedNtPath.Equals(mappedNtPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"refusing to copy '{exePath}': executable on disk no longer matches the running vmlab image");
            }

            fs = new FileStream(handle, FileAccess.Read);
            return fs;
        }
        catch
        {
            if (fs is not null) fs.Dispose();
            else handle.Dispose();
            throw;
        }
    }

    internal static void CopyStreamToFile(Stream src, string dst)
    {
        src.Position = 0;
        using var fs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(fs);
    }

    // Refuse to replace a newer machine-wide service when an older CLI runs setup (for example from a shared-PC
    // access-denied prompt, a stopped-service repair prompt, or an older binary still on disk).
    internal static void AssertNotDowngradingService(string? runningVersion, string cliVersion, string? processPath = null)
    {
        if (string.IsNullOrWhiteSpace(runningVersion))
            return;
        if (Errors.CompareVersions(cliVersion, runningVersion) < 0)
            throw new InvalidOperationException(
                $"refusing to downgrade the vmlab service: {Errors.ServiceVersionMismatch(runningVersion, cliVersion, processPath)} Run 'vmlab setup' from the newer installation.");
    }

    internal static string? ResolveInstalledServiceVersion(
        Func<bool> isServiceRunning,
        Func<string?> tryPingVersion,
        Func<bool> installedExeExists,
        Func<string?> readInstalledExeVersion)
    {
        if (isServiceRunning())
        {
            try
            {
                var liveVer = tryPingVersion();
                if (!string.IsNullOrWhiteSpace(liveVer))
                    return liveVer;
            }
            catch { }
        }
        if (installedExeExists())
        {
            try
            {
                var fileVer = readInstalledExeVersion();
                if (!string.IsNullOrWhiteSpace(fileVer))
                    return fileVer;
            }
            catch { }
        }
        return null;
    }

    static string? TryReadInstalledExeVersion(string exePath)
    {
        using var _ = OpenPinnedExecutable(exePath);
        return FileVersionInfo.GetVersionInfo(exePath).ProductVersion;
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

    static void NotifyRunningService(string? expectedSid, bool reconcileStandby, Action<string> log, bool throwOnRefreshFailure)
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
                if (throwOnRefreshFailure) throw;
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

    internal sealed record MsiPostInstallOps(
        Func<bool> IsAdmin,
        Func<IDisposable> AcquireSetupMutex,
        Action AssertDataDirTrusted,
        Func<bool> IsWindowsHome,
        Func<string[]> LoadExistingAllowedSids,
        Func<string, string> TranslateAccount,
        Func<string?> GetActiveConsoleUserSid,
        Func<string, bool> ServiceExists,
        Action RepairInterruptedResets,
        Action<string[]> SecureData,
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
        Func<bool> WaitForRunning,
        Func<string?> PingServiceVersion,
        Action<string?, bool, Action<string>> NotifyRunningService,
        Action<string> Log,
        string ExpectedVersion);

    internal static int MsiPostInstall(SetupOptions opts, MsiPostInstallOps? customOps = null)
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
            GetActiveConsoleUserSid: TryGetActiveInteractiveUserSid,
            ServiceExists: ServiceExists,
            RepairInterruptedResets: () => RepairInterruptedResets(failIfUnresolved: false),
            SecureData: sids => SecureData(sids),
            SweepTemps: () =>
            {
                SweepOrphanSetupTemps(setupMutexName: "");
                SweepOrphanImageTemps(setupMutexName: "");
                SweepProgramTemps(Paths.Program, includeOldBackups: true);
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
            WaitForRunning: () => WaitFor("RUNNING"),
            PingServiceVersion: () => WaitForServicePing(PingServiceOnce, () => IsServiceRunning("vmlab"), TimeSpan.FromSeconds(15)),
            NotifyRunningService: (sid, reconcile, log) => NotifyRunningService(sid, reconcile, log, throwOnRefreshFailure: false),
            Log: msg => { Say(msg); AppendMsiLog(msg); },
            ExpectedVersion: Program.Version);

        if (!ops.IsAdmin())
            throw new InvalidOperationException("administrator permission is needed for MSI setup");
        using var one = ops.AcquireSetupMutex();

        // Validate C:\ProgramData\vmlab ownership and absence of links before reading/writing config or logs.
        ops.AssertDataDirTrusted();

        bool canLog = false;
        try
        {
            if (ops.IsWindowsHome())
                throw new InvalidOperationException("Windows Home doesn't include Hyper-V. vmlab needs Windows 10 or 11 Pro, Enterprise or Education.");

            var existingSids = ops.LoadExistingAllowedSids();
            var targetSid = ResolveMsiTargetSid(
                opts.User,
                opts.UserSid,
                opts.MsiInstallerSid,
                opts.MsiIsUpgrade,
                hasExistingAllowedSids: existingSids.Length > 0,
                opts.MsiUiLevel,
                ops.TranslateAccount,
                ops.GetActiveConsoleUserSid);

            bool hasVmms = ops.ServiceExists("vmms");
            if (hasVmms)
            {
                try { ops.RepairInterruptedResets(); }
                catch { }
            }

            ops.SecureData(MergeAllowedSids(existingSids, targetSid));
            canLog = true;

            ops.Log($"MSI post-install starting (v{ops.ExpectedVersion}, targetSid={targetSid ?? "(none)"}, upgrade={opts.MsiIsUpgrade})");

            ops.SweepTemps();

            bool effectiveStandby = ops.UpdateConfig(targetSid, opts.Standby);
            try { ops.DeduplicateMachinePath(); }
            catch (Exception ex) { ops.Log($"PATH deduplication warning: {ex.Message}"); }

            // Remove any legacy MSIX package so WindowsApps\vmlab.exe never shadows C:\Program Files\vmlab\vmlab.exe.
            ops.RemoveLegacyMsix(ops.Log);
            ops.ConfigureServiceFailureActions();

            if (!hasVmms)
            {
                ops.Log("Hyper-V (vmms) is not enabled. Enabling Microsoft-Hyper-V-All...");
                var dismCode = ops.EnableHyperVFeature();
                if (!IsDismSuccessExitCode(dismCode))
                    throw new InvalidOperationException($"dism.exe /online /enable-feature /featurename:Microsoft-Hyper-V-All /all /norestart failed ({dismCode})");
                ops.Log($"dism.exe exited with code {dismCode}. Restart the PC to finish enabling Hyper-V.");
                return 0;
            }

            var (hypervisorPresent, defaultSwitchPresent) = ops.ProbeHyperVHost();
            if (!hypervisorPresent)
                throw new InvalidOperationException("Hyper-V is installed but not running. Restart the PC; if that doesn't help, turn on virtualization in the PC's BIOS/UEFI settings.");
            if (!defaultSwitchPresent)
                throw new InvalidOperationException("Hyper-V's 'Default Switch' is missing. vmlab needs it for the VMs' internet; Windows 10/11 creates it (Windows Server doesn't).");

            try { ops.RemoveStandbyVms(); }
            catch (Exception ex) { ops.Log($"Standby VM cleanup skipped: {ex.Message}"); }

            if (!ops.ServiceExists("vmlab"))
                throw new InvalidOperationException("the vmlab service was not registered by the installer.");

            if (!ops.IsServiceRunning())
            {
                ops.StartService();
                if (!ops.WaitForRunning())
                    throw new InvalidOperationException("the vmlab service didn't start. See C:\\ProgramData\\vmlab\\logs\\service.log");
            }
            var ver = ops.PingServiceVersion();
            if (string.IsNullOrEmpty(ver))
                throw new InvalidOperationException("the vmlab service did not respond to ping after starting. See C:\\ProgramData\\vmlab\\logs\\service.log");
            if (!string.Equals(ver, ops.ExpectedVersion, StringComparison.Ordinal))
                throw new InvalidOperationException($"the vmlab service responded with version '{ver}' instead of expected '{ops.ExpectedVersion}'.");

            ops.NotifyRunningService(targetSid, opts.Standby.HasValue || !effectiveStandby, ops.Log);
            ops.Log($"vmlab service v{ver} is running.");
            return 0;
        }
        catch (Exception ex)
        {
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
        Action RemoveStandbyVms,
        Action RemoveCreatingVms,
        Action RunUninstallBuildCleanup,
        Func<(Guid Id, string Name)[]> ListUserVms,
        Action DeleteCloneFiles,
        Action SweepOrphanTemps,
        Action ClearEvalCache,
        Action CleanTmpDirContents,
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

    internal static int MsiUninstallCleanup(MsiUninstallOps? customOps = null)
    {
        var ops = customOps ?? new MsiUninstallOps(
            IsAdmin: IsAdmin,
            TryAcquireSetupMutex: () => TryAcquireOneAtATime(timeoutMs: 5000),
            DataDirExists: () => Directory.Exists(Paths.Data),
            AssertDataDirTrusted: () => AssertDataDirTrusted(),
            ServiceExists: ServiceExists,
            RepairInterruptedResetsFailClosed: () => RepairInterruptedResets(failIfUnresolved: true),
            RemoveStandbyVms: RemoveStandbyVms,
            RemoveCreatingVms: () => { foreach (var vm in CreatingVms()) RemoveVmById(vm.Id, requireStandby: false); },
            RunUninstallBuildCleanup: () => RunPsWithEnv(UninstallBuildCleanupScript, new() { ["VMLAB_DATA"] = Paths.Data }),
            ListUserVms: VmlabVms,
            DeleteCloneFiles: () =>
            {
                var clonesDir = Path.Combine(Paths.Data, "clones");
                if (Directory.Exists(clonesDir) && !File.GetAttributes(clonesDir).HasFlag(FileAttributes.ReparsePoint))
                {
                    foreach (var f in Directory.GetFiles(clonesDir))
                        TryDelete(f);
                }
            },
            SweepOrphanTemps: () =>
            {
                SweepOrphanImageTemps(setupMutexName: "");
                SweepOrphanSetupTemps(setupMutexName: "");
            },
            ClearEvalCache: () => Eval.ClearCache(),
            CleanTmpDirContents: () => CleanDirectoryContentsNoFollow(Path.Combine(Paths.Data, "tmp")),
            SweepProgramTemps: () => SweepProgramTemps(Paths.Program, includeOldBackups: true));

        if (!ops.IsAdmin()) return 0;

        // Never run destructive cleanup concurrently with an active setup or image build.
        using var one = ops.TryAcquireSetupMutex();
        if (one is null) return 0;

        if (ops.DataDirExists())
        {
            try { ops.AssertDataDirTrusted(); }
            catch { return 0; }

            // Fail closed: default to assuming user VMs exist; never delete clones when vmms is absent,
            // reset journal recovery fails/remains unresolved, or VmlabVms enumeration fails.
            bool hasUserVms = true;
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
                    try { ops.RemoveStandbyVms(); } catch { }
                    try { ops.RemoveCreatingVms(); } catch { }
                    try { ops.RunUninstallBuildCleanup(); } catch { }
                    try { hasUserVms = ops.ListUserVms().Length > 0; } catch { hasUserVms = true; }
                }
            }

            if (!hasUserVms)
            {
                try { ops.DeleteCloneFiles(); } catch { }
            }

            try { ops.SweepOrphanTemps(); } catch { }
            try { ops.ClearEvalCache(); } catch { }
            try { ops.CleanTmpDirContents(); } catch { }
        }

        try { ops.SweepProgramTemps(); } catch { }
        return 0;
    }

    public static int Install(string[] a)
    {
        var opts = ParseArgs(a);
        if (opts.MsiPostInstall) return MsiPostInstall(opts);
        if (opts.MsiUninstall) return MsiUninstallCleanup();

        string? user = opts.User, userSid = opts.UserSid;
        bool? standbySetting = opts.Standby;
        if (!IsAdmin())
            return Elevate(BuildInstallElevateArgs(a, WindowsIdentity.GetCurrent().User!.Value));
        using var one = OneAtATime();

        // Resolve and pin our own executable immediately at elevated entry (read-only, no write/delete/rename share,
        // verified against the live mapped image) so standalone runs from user-writable folders cannot be swapped.
        var self = CurrentProcessImagePath();
        using var selfStream = OpenPinnedExecutable(self, verifyMappedImage: true);

        // Check both the live service ping and on-disk installed binary version so an older CLI can never downgrade a
        // newer machine-wide installation, even when the service is stopped or temporarily unresponsive.
        var existingVersion = ResolveInstalledServiceVersion(
            isServiceRunning: () => ServiceExists("vmlab") && IsServiceRunning("vmlab"),
            tryPingVersion: () =>
            {
                var (pingKind, pingRes, _) = Client.TryPingAsync(connectTimeoutMs: 2000, readTimeoutSec: 5).GetAwaiter().GetResult();
                return pingKind == Client.PipePingKind.Ok &&
                    pingRes?["version"] is System.Text.Json.Nodes.JsonValue verVal &&
                    verVal.TryGetValue<string>(out var v)
                    ? v
                    : null;
            },
            installedExeExists: () => File.Exists(Paths.Exe),
            readInstalledExeVersion: () => TryReadInstalledExeVersion(Paths.Exe));
        AssertNotDowngradingService(existingVersion, Program.Version, self);

        var sid = ResolveTargetSid(
            user,
            userSid,
            account => new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value,
            () => WindowsIdentity.GetCurrent().User!.Value);
        if (IsWindowsHome())
            throw new InvalidOperationException("Windows Home doesn't include Hyper-V. vmlab needs Windows 10 or 11 Pro, Enterprise or Education.");

        if (!ServiceExists("vmms"))
            return EnableHyperV(
                () => Run(SysExe("dism.exe"), "/online /enable-feature /featurename:Microsoft-Hyper-V-All /all /norestart", check: false),
                Say);

        var (hypervisorPresent, defaultSwitchPresent) = ProbeHyperVHost();
        if (!hypervisorPresent) throw new InvalidOperationException("Hyper-V is installed but not running. Restart the PC; if that doesn't help, turn on virtualization in the PC's BIOS/UEFI settings.");
        if (!defaultSwitchPresent) throw new InvalidOperationException("Hyper-V's 'Default Switch' is missing. vmlab needs it for the VMs' internet; Windows 10/11 creates it (Windows Server doesn't).");

        // Validate C:\ProgramData\vmlab ownership and absence of links before reading config or replaying reset journals.
        AssertDataDirTrusted();
        RepairInterruptedResets();
        IEnumerable<string>? existingSids = null;
        try { existingSids = Config.Load().AllowedSids; } catch { }
        SecureData(MergeAllowedSids(existingSids, sid));
        SweepOrphanSetupTemps(setupMutexName: "");

        // The service only stops when its exe or scripts change (setup --user / --standby don't interrupt running VMs).
        bool newExe = !SameFile(selfStream, Paths.Exe);
        bool updateScripts = newExe || !ScriptsUpToDate(Paths.Scripts);

        UpgradeService(new ServiceUpgradeOps(
            ProgramDir: Paths.Program,
            ExePath: Paths.Exe,
            ScriptsDir: Paths.Scripts,
            ExpectedVersion: Program.Version,
            UpdateExe: newExe,
            UpdateScripts: updateScripts,
            StageExe: dst => CopyStreamToFile(selfStream, dst),
            StageScripts: dir =>
            {
                ExtractScripts(dir);
                var uiDst = Path.Combine(dir, "vmlab-ui.exe");
                var uiSrc = Path.Combine(Paths.Scripts, "vmlab-ui.exe");
                if (!File.Exists(uiDst) && File.Exists(uiSrc))
                {
                    using var pinnedUi = OpenPinnedExecutable(uiSrc);
                    CopyStreamToFile(pinnedUi, uiDst);
                }
            },
            ServiceExists: () => ServiceExists("vmlab"),
            IsServiceRunning: () => IsServiceRunning("vmlab"),
            StopService: () =>
            {
                Run(SysExe("sc.exe"), "stop vmlab", check: false);
                return WaitFor("STOPPED");
            },
            CreateService: () =>
            {
                Run(SysExe("sc.exe"), $"create vmlab binPath= \"\\\"{Paths.Exe}\\\" service\" start= auto DisplayName= \"vmlab\"");
                Run(SysExe("sc.exe"), "description vmlab \"Creates and runs throwaway Windows VMs for allowed users.\"");
                Run(SysExe("sc.exe"), "failure vmlab reset= 86400 actions= restart/5000/restart/5000/restart/30000");
            },
            StartService: () => Run(SysExe("sc.exe"), "start vmlab", check: false),
            WaitForRunning: () => WaitFor("RUNNING"),
            PingServiceVersion: () => WaitForServicePing(PingServiceOnce, () => IsServiceRunning("vmlab"), TimeSpan.FromSeconds(15)),
            DeleteService: () => Run(SysExe("sc.exe"), "delete vmlab", check: false),
            OnStoppedBeforeSwap: () => { RepairInterruptedResets(); SweepOrphanImageTemps(setupMutexName: ""); },
            OnSwappedBeforeStart: () => { if (newExe) RemoveStandbyVms(); },
            Log: Say));

        // Reload and merge delta under cross-process config lock after the service upgrade is verified, so failed
        // upgrades never mutate config.json and concurrent live-service image changes are never clobbered.
        bool newUser = false;
        var cfg = Config.Update(c =>
        {
            if (!c.AllowedSids.Contains(sid)) { c.AllowedSids.Add(sid); newUser = true; }
            if (standbySetting.HasValue) c.Standby = standbySetting.Value;
        });
        // Retry even for an existing entry: a previous setup may have saved it without updating the live pipe.
        NotifyRunningService(sid, standbySetting.HasValue || !cfg.EffectiveStandby, Say, throwOnRefreshFailure: true);
        TryRemoveLegacyMsix();
        AddToPath();
        bool sharedPc = cfg.AllowedSids.Count > 1;
        if (standbySetting.HasValue)
            Say($"Standby VM is now {(cfg.EffectiveStandby ? "on" : "off")}.");
        if (standbySetting.HasValue && !newExe && !newUser)
            return 0;
        Say(AccessEnabledMessage(sid, user));
        if (!opts.SuppressNextStep)
            Say(NextStepMessage(cfg.Images.Count, Help.IsArm64(), sharedPc: sharedPc));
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

    internal static unsafe string[] FindInstalledMsiProductCodes(string upgradeCode = MsiUpgradeCode)
    {
        var results = new List<string>();
        ushort* buf = stackalloc ushort[39];
        for (uint idx = 0; idx < 32; idx++)
        {
            uint rc = MsiEnumRelatedProductsW(upgradeCode, 0, idx, buf);
            if (rc != 0) break;
            int len = 0;
            while (len < 39 && buf[len] != 0) len++;
            if (len > 0)
                results.Add(new string((char*)buf, 0, len));
        }
        return results.ToArray();
    }

    public static int Uninstall(string[] a)
    {
        if (!IsAdmin())
            return Elevate(BuildUninstallElevateArgs(a));
        bool purge = a.Contains("--purge");
        bool force = a.Contains("--force");
        var msiProductCodes = FindInstalledMsiProductCodes();

        var one = OneAtATime();
        try
        {
            AssertDataDirTrusted();
            RepairInterruptedResets();
            var vms = VmlabVms();
            if (vms.Length > 0 && !force)
                throw new InvalidOperationException($"uninstalling deletes all {vms.Length} vmlab VMs on this PC ({string.Join(", ", vms.Select(v => v.Name))}). Delete them first (vmlab rm), or run again with --force.");
            bool hadService = ServiceExists("vmlab");
            if (hadService) { Run(SysExe("sc.exe"), "stop vmlab", check: false); WaitFor("STOPPED"); }
            // Stopping the service may have interrupted an active reset worker; recover any journaled Notes and re-check VMs
            // inside try/catch so any failure restarts the service rather than leaving it stopped.
            try
            {
                RepairInterruptedResets();
                vms = VmlabVms();
                if (vms.Length > 0 && !force)
                    throw new InvalidOperationException($"uninstalling deletes all {vms.Length} vmlab VMs on this PC ({string.Join(", ", vms.Select(v => v.Name))}). Delete them first (vmlab rm), or run again with --force.");
            }
            catch
            {
                if (hadService) Run(SysExe("sc.exe"), "start vmlab", check: false);
                throw;
            }
            foreach (var vm in vms) RemoveVmById(vm.Id, requireStandby: false);
            foreach (var vm in StandbyVms()) RemoveVmById(vm.Id, requireStandby: true);
            foreach (var vm in CreatingVms()) RemoveVmById(vm.Id, requireStandby: false);
            try { RunPsWithEnv(UninstallBuildCleanupScript, new() { ["VMLAB_DATA"] = Paths.Data }); } catch { }
            var clonesDir = Path.Combine(Paths.Data, "clones");
            foreach (var f in Directory.Exists(clonesDir) ? Directory.GetFiles(clonesDir) : []) TryDelete(f);
            SweepOrphanImageTemps(setupMutexName: "");
            SweepOrphanSetupTemps(setupMutexName: "");
            Eval.ClearCache();
            if (purge && Directory.Exists(Paths.Data))
            {
                foreach (var f in Directory.GetFiles(Paths.Data, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(Paths.Data, true);
            }

            if (msiProductCodes.Length == 0)
            {
                if (hadService) Run(SysExe("sc.exe"), "delete vmlab", check: false);
                RemoveFromPath();
                // The running exe may be the installed one; remove the folder after we exit.
                Process.Start(new ProcessStartInfo(SysExe("cmd.exe"), $"/c timeout /t 2 >nul & rmdir /s /q \"{Paths.Program}\"") { CreateNoWindow = true, UseShellExecute = false });
                Say(UninstallMessage(purge));
                return 0;
            }
        }
        finally
        {
            one.Dispose();
        }

        // Release Global\vmlab-setup before delegating removal to Windows Installer so the MSI uninstall
        // removes the service, C:\Program Files\vmlab, Start Menu shortcut, PATH, and Installed Apps entry cleanly.
        foreach (var productCode in msiProductCodes)
        {
            var code = Run(SysExe("msiexec.exe"), $"/x {productCode} /qn /norestart", check: false);
            if (code is not (0 or 3010 or 1605))
                throw new InvalidOperationException($"msiexec /x {productCode} failed ({code})");
        }
        RemoveFromPath();
        Say(UninstallMessage(purge));
        return 0;
    }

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

    internal const string StrandedClaimPred = "$_.Name -like 'vmlab-standby-*' -and $_.Notes -match '^vmlab(;|$)' -and $_.State -eq 'Saved' -and [bool](Get-VMSnapshot -VM $_ -Name 'vmlab-clean' -EA SilentlyContinue)";
    internal const string UserVmFilter = "$_.Notes -match '^vmlab(;|$)' -and -not (" + StrandedClaimPred + ")";
    internal const string StandbyVmFilter = "$_.Name -like 'vmlab-standby-*' -and ($_.Notes -like 'vmlab-standby*' -or (" + StrandedClaimPred + "))";
    internal const string CreatingVmFilter = "$_.Notes -match '^vmlab-creating(;|$)'";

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

    internal static (Guid Id, string Name)[] CreatingVms(string? imageFile = null)
    {
        if (imageFile is null)
            return ParseVmLines(RunPsWithEnv($"Get-VM | ? {{ {CreatingVmFilter} }} | % {{ \"$($_.Id)|$($_.Name)\" }}", [])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return ParseVmLines(RunPsWithEnv(
            $"$t=$env:VMLAB_TARGET; Get-VM | ? {{ {CreatingVmFilter} }} | ? {{ $c=(@(Get-VMHardDiskDrive -VM $_)[0]).Path; $ok=$false; for ($i=0; $i -lt 64 -and $c; $i++) {{ $p=(Get-VHD -Path $c -EA SilentlyContinue).ParentPath; if (-not $p) {{ break }}; if ([IO.Path]::GetFullPath($p) -ieq $t) {{ $ok=$true; break }}; $c=$p }}; $ok }} | % {{ \"$($_.Id)|$($_.Name)\" }}",
            new() { ["VMLAB_TARGET"] = Path.GetFullPath(Path.Combine(Paths.Images, imageFile)) })
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    internal const string RemoveVmByIdScript =
        "$id=[guid]$env:VMLAB_VM_ID; $reqSb=$env:VMLAB_REQ_SB -eq '1'; $skipSbLock=$env:VMLAB_SKIP_SB_LOCK -eq '1'; $cl=[IO.Path]::GetFullPath($env:VMLAB_CLONES).TrimEnd('\\') + '\\'; " +
        "$mName=if($env:VMLAB_MUTEX){$env:VMLAB_MUTEX}else{'Global\\vmlab-standby-claim'}; $mtx=$null; $locked=$false; " +
        "try { " +
        "if ($reqSb -and -not $skipSbLock) { if ($mName -like 'Global\\*') { $ms=New-Object System.Security.AccessControl.MutexSecurity; $ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'),[System.Security.AccessControl.MutexRights]::FullControl,[System.Security.AccessControl.AccessControlType]::Allow))); $ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'),[System.Security.AccessControl.MutexRights]::FullControl,[System.Security.AccessControl.AccessControlType]::Allow))); $cn=$false; $mtx=New-Object System.Threading.Mutex($false,$mName,[ref]$cn,$ms) } else { $mtx=New-Object System.Threading.Mutex($false,$mName) }; try { $locked=$mtx.WaitOne(30000) } catch [System.Threading.AbandonedMutexException] { $locked=$true }; if (-not $locked) { return } }; " +
        "$v=Get-VM -Id $id -EA SilentlyContinue; if (-not $v) { return }; " +
        "$isSb=$v.Name -like 'vmlab-standby-*' -and ($v.Notes -like 'vmlab-standby*' -or ($v.Notes -match '^vmlab(;|$)' -and $v.State -eq 'Saved' -and [bool](Get-VMSnapshot -VM $v -Name 'vmlab-clean' -EA SilentlyContinue))); " +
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

    internal static bool SameFile(Stream a, string b)
    {
        if (!File.Exists(b) || a.Length != new FileInfo(b).Length) return false;
        a.Position = 0;
        var hashA = SHA256.HashData(a);
        using var fb = File.OpenRead(b);
        return hashA.AsSpan().SequenceEqual(SHA256.HashData(fb));
    }

    internal static bool ScriptsUpToDate(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        var asm = typeof(Setup).Assembly;
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith("scripts.")))
        {
            using var s = asm.GetManifestResourceStream(res)!;
            if (!SameFile(s, Path.Combine(dir, res["scripts.".Length..]))) return false;
        }
        return true;
    }

    internal static void ExtractScripts(string dir)
    {
        Directory.CreateDirectory(dir);
        var asm = typeof(Setup).Assembly;
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith("scripts.")))
        {
            using var s = asm.GetManifestResourceStream(res)!;
            var dst = Path.Combine(dir, res["scripts.".Length..]);
            if (SameFile(s, dst)) continue;
            s.Position = 0;
            var tmp = $"{dst}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = File.Create(tmp)) s.CopyTo(fs);
                File.Move(tmp, dst, overwrite: true);
            }
            finally { TryDelete(tmp); }
        }
    }

    static string? Opt(string[] a, string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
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

    // Re-run elevated (one UAC prompt) and show its output here. The output comes back over a pipe this process
    // creates (not a file in the user's TEMP folder, which other programs of this user could swap for a link).
    static int Elevate(string[] args)
    {
        var name = $"vmlab-setup-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
        var argLine = string.Join(" ", args.Select(Quote)) + $" --log-pipe {name} --log-pid {Environment.ProcessId}";
        var action = args.Length > 0 ? args[0] : "setup";
        var target = Environment.ProcessPath!;
        Console.WriteLine("Asking for administrator permission...");
        Process p;
        try { p = Process.Start(new ProcessStartInfo(target, argLine) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!; }
        catch (System.ComponentModel.Win32Exception ex) { throw FormatElevationError(ex, action); }
        var connected = pipe.WaitForConnectionAsync();
        while (!connected.IsCompleted && !p.WaitForExit(200)) { }
        if (connected.IsCompletedSuccessfully)
        {
            using var r = new StreamReader(pipe, Encoding.UTF8); var buf = new char[4096]; int n;
            while ((n = r.Read(buf)) > 0) Console.Write(buf, 0, n);
        }
        p.WaitForExit();
        return p.ExitCode;
    }

    // In the elevated copy: send all output back to the process that asked for elevation.
    public static void RedirectIfLogging(string[] args)
    {
        string? name = Opt(args, "--log-pipe"), pid = Opt(args, "--log-pid");
        if (name is null || !uint.TryParse(pid, out var parent) || !System.Text.RegularExpressions.Regex.IsMatch(name, "^vmlab-setup-[0-9a-f]{32}$")) return;
        // Identification only: the other end can't act as this administrator.
        var c = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.None, TokenImpersonationLevel.Identification);
        try { c.Connect(5000); } catch { c.Dispose(); return; }
        if (Client.ServerPid(c) != parent) { c.Dispose(); return; }
        var w = new StreamWriter(c, new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(w); Console.SetError(w);
        OutputSanitizer.DisableDirectConsole();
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
    static void AddToPath() => EditPath(p => WithDir(p, Paths.Program));
    static void RemoveFromPath() => EditPath(p => WithoutDir(p, Paths.Program));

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

    internal static string WithDir(string path, string dir) =>
        PathContainsDir(path, dir) ? path : path.TrimEnd(';') + ";" + dir;

    internal static string WithoutDir(string? path, string dir, bool expandEnv = false, bool requireFullyQualified = false)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(dir))
            return path ?? "";
        var expected = NormalizeExpectedDir(dir, requireFullyQualified);
        return string.Join(";", path.Split(';').Where(raw => !PathEntryMatchesDir(raw, expected, expandEnv, requireFullyQualified)));
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, ushort* lpExeName, uint* lpdwSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetFileInformationByHandleEx(SafeFileHandle hFile, int fileInformationClass, void* lpFileInformation, uint dwBufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle hFile, ushort* lpszFilePath, uint cchFilePath, uint dwFlags);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? lpModuleName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint K32GetMappedFileNameW(nint hProcess, nint lpv, ushort* lpFilename, uint nSize);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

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

    [LibraryImport("msi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint MsiEnumRelatedProductsW(string lpUpgradeCode, uint dwReserved, uint iProductIndex, ushort* lpProductBuf);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeoutW(nint hwnd, uint msg, nint wParam, string lParam, uint flags, uint timeout, out nint result);
}
