using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Vmlab;

// Centralized, architecture-aware error messages written in Simplified Technical English.
// Every message explains what is wrong and gives exact copy-paste commands to fix it.
static partial class Errors
{
    [GeneratedRegex(@"^[A-Za-z0-9._\\@\- ]+$")]
    private static partial Regex SafeUserRx();

    [GeneratedRegex(@"^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$")]
    private static partial Regex SemVerRx();

    public static string ServiceNotRunning(Client.ServiceState state, string? processPath = null, Architecture? osArch = null)
    {
        var msi = Help.InstallerName(processPath, osArch);
        return state switch
        {
            Client.ServiceState.NotInstalled =>
                $"the vmlab service is not installed on this PC. Install it with {msi} or run:\n  irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex",
            Client.ServiceState.Stopped =>
                $"the vmlab service is stopped. Start it as administrator:\n  net start vmlab\nOr reinstall with {msi}.",
            Client.ServiceState.StartPending =>
                "the vmlab service is still starting. Wait a few seconds and try again.",
            Client.ServiceState.StopPending =>
                "the vmlab service is stopping. Wait a few seconds, then start it as administrator:\n  net start vmlab",
            Client.ServiceState.Running =>
                "the vmlab service is running but did not answer in time. Wait a few seconds and try again, or restart it as administrator:\n  net stop vmlab\n  net start vmlab",
            _ =>
                $"could not connect to the vmlab service. Start it as administrator:\n  net start vmlab\nOr install/reinstall with {msi}.",
        };
    }

    internal static string FormatVersion(string? version)
    {
        var clean = OutputSanitizer.SanitizeSingleLine(version ?? "").Trim();
        if (clean.Length == 0) return "unknown";
        return char.IsAsciiDigit(clean[0]) ? $"v{clean}" : clean;
    }

    public static string ServiceVersionMismatch(string serviceVersion, string cliVersion, string? processPath = null, Architecture? osArch = null)
    {
        var msi = Help.InstallerName(processPath, osArch);
        var svc = FormatVersion(serviceVersion);
        var cli = FormatVersion(cliVersion);
        var cmp = CompareVersions(cliVersion, serviceVersion);
        if (cmp > 0)
            return $"the vmlab service needs to be updated (service is {svc}, CLI is {cli}). Upgrade by running {msi} or install.ps1.";
        if (cmp < 0)
            return $"this vmlab CLI ({cli}) is older than the running service ({svc}). Open a new terminal or run the newer vmlab installation.";
        return $"the vmlab service version ({svc}) does not match this CLI ({cli}). Reinstall vmlab using {msi} or install.ps1.";
    }

    internal static int? CompareVersions(string? left, string? right)
    {
        if (!TryParseSemVer(left, out var a) || !TryParseSemVer(right, out var b))
            return null;
        int c = a.Major.CompareTo(b.Major);
        if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor);
        if (c != 0) return c;
        c = a.Patch.CompareTo(b.Patch);
        if (c != 0) return c;
        if (a.PreRelease is null && b.PreRelease is null) return 0;
        if (a.PreRelease is null) return 1;
        if (b.PreRelease is null) return -1;
        return ComparePreRelease(a.PreRelease, b.PreRelease);
    }

    static bool TryParseSemVer(string? s, out (int Major, int Minor, int Patch, string? PreRelease) version)
    {
        version = default;
        if (string.IsNullOrEmpty(s)) return false;
        var m = SemVerRx().Match(s);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
            return false;
        var pre = m.Groups[4].Success ? m.Groups[4].Value : null;
        version = (major, minor, patch, pre);
        return true;
    }

    static int ComparePreRelease(string left, string right)
    {
        var a = left.Split('.');
        var b = right.Split('.');
        int count = Math.Min(a.Length, b.Length);
        for (int i = 0; i < count; i++)
        {
            if (string.Equals(a[i], b[i], StringComparison.Ordinal)) continue;
            bool aNum = ulong.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out var av);
            bool bNum = ulong.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out var bv);
            if (aNum && bNum)
            {
                int numCmp = av.CompareTo(bv);
                if (numCmp != 0) return numCmp;
                continue;
            }
            if (aNum) return -1;
            if (bNum) return 1;
            if (TrySplitTrailingNumber(a[i], out var ap, out var an) &&
                TrySplitTrailingNumber(b[i], out var bp, out var bn) &&
                string.Equals(ap, bp, StringComparison.Ordinal))
            {
                int numCmp = an.CompareTo(bn);
                if (numCmp != 0) return numCmp;
            }
            return string.CompareOrdinal(a[i], b[i]);
        }
        return a.Length.CompareTo(b.Length);
    }

    static bool TrySplitTrailingNumber(string part, out string prefix, out ulong number)
    {
        int i = part.Length;
        while (i > 0 && char.IsAsciiDigit(part[i - 1])) i--;
        if (i == 0 || i == part.Length)
        {
            prefix = "";
            number = 0;
            return false;
        }
        prefix = part[..i];
        return ulong.TryParse(part[i..], NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    internal static string? FormatSafeUser(string? currentUser)
    {
        if (string.IsNullOrWhiteSpace(currentUser) || !SafeUserRx().IsMatch(currentUser))
            return null;
        return currentUser.Contains(' ') ? $"\"{currentUser}\"" : currentUser;
    }

    public static string AccessDenied(string? currentUser, string? processPath = null, Architecture? osArch = null)
    {
        var msi = Help.InstallerName(processPath, osArch);
        var userArg = FormatSafeUser(currentUser);
        if (userArg is not null)
        {
            return $"your account ({userArg}) does not have non-admin access to the vmlab service yet.\n"
                + $"Grant access by running the MSI installer ({msi}) or install.ps1, or from another administrator account:\n"
                + $"  msiexec /i {msi} VMLAB_USER={userArg}";
        }
        return "your Windows account does not have non-admin access to the vmlab service yet.\n"
            + $"Grant access by running the MSI installer ({msi}) or install.ps1, or from another administrator account:\n"
            + $"  msiexec /i {msi} VMLAB_USER=<DOMAIN\\name>";
    }

    public static string NoBaseImages(bool isArm64) =>
        isArm64
            ? "no base images yet. Open an Administrator terminal and create one from a Windows Arm64 ISO or VHDX:\n  vmlab image add --source <windows-arm64.iso>"
            : "no base images yet. Create a free 90-day Windows 11 evaluation image:\n  vmlab image add --eval\nOr build from a local Windows ISO or VHDX (run as admin):\n  vmlab image add --source <windows.iso>";

    public static string UnknownImage(string name, IEnumerable<string> availableImages, bool isArm64)
    {
        var available = availableImages.ToArray();
        if (available.Length == 0) return NoBaseImages(isArm64);
        var nameFlag = string.Equals(name, Config.DefaultName, StringComparison.OrdinalIgnoreCase) ? "" : $" --name {name}";
        var lines = new List<string>
        {
            $"no image named '{name}'. Available images: {string.Join(", ", available)}.",
        };
        if (isArm64)
        {
            lines.Add("Run 'vmlab image list' to see details, or create one (as admin):");
            lines.Add($"  vmlab image add --source <windows-arm64.iso>{nameFlag}");
        }
        else
        {
            lines.Add("Run 'vmlab image list' to see details, or create one:");
            lines.Add($"  vmlab image add --eval{nameFlag}");
            lines.Add($"  vmlab image add --source <windows.iso>{nameFlag}");
        }
        return string.Join("\n", lines);
    }

    public static string MissingImageFile(
        string imageName,
        string path,
        IReadOnlyList<string> otherValidImages,
        bool isArm64,
        bool isDefault = false,
        bool hasOtherEntries = false)
    {
        var nameFlag = string.Equals(imageName, Config.DefaultName, StringComparison.OrdinalIgnoreCase) ? "" : $" --name {imageName}";
        var lines = new List<string>
        {
            $"base image '{imageName}' is missing its disk file ({path}).",
        };
        if (isArm64)
        {
            lines.Add("Rebuild it (as admin):");
            lines.Add($"  vmlab image add --source <windows-arm64.iso>{nameFlag}");
        }
        else
        {
            lines.Add("Rebuild it:");
            lines.Add($"  vmlab image add --eval{nameFlag}");
            lines.Add($"  vmlab image add --source <windows.iso>{nameFlag}");
        }
        if (otherValidImages.Count > 0)
        {
            var first = otherValidImages[0];
            if (isDefault)
            {
                lines.Add($"Or switch to another image (available: {string.Join(", ", otherValidImages)}):");
                lines.Add($"  vmlab new --image {first}");
                lines.Add($"  vmlab image default {first}");
                lines.Add($"  vmlab image rm {imageName}");
            }
            else
            {
                lines.Add($"Or use another image (available: {string.Join(", ", otherValidImages)}):");
                lines.Add($"  vmlab new --image {first}");
                lines.Add($"  vmlab image default {first}");
                lines.Add("Or remove the broken entry:");
                lines.Add($"  vmlab image rm {imageName}");
            }
        }
        else if (!isDefault || !hasOtherEntries)
        {
            lines.Add("Or remove the broken entry:");
            lines.Add($"  vmlab image rm {imageName}");
        }
        return string.Join("\n", lines);
    }

    public static string DefaultImageCannotBeRemoved(string imageName, IReadOnlyList<string> otherImages, bool isArm64)
    {
        if (otherImages.Count > 0)
            return $"'{imageName}' is the default image. Make another one the default first:\n  vmlab image default {otherImages[0]}\nAvailable images: {string.Join(", ", otherImages)}.";
        var nameFlag = string.Equals(imageName, Config.DefaultName, StringComparison.OrdinalIgnoreCase) ? "" : $" --name {imageName}";
        return isArm64
            ? $"'{imageName}' is the default image. To replace it (as admin):\n  vmlab image add --source <windows-arm64.iso>{nameFlag} --force\nOr add another image and make it the default with 'vmlab image default <name>' first."
            : $"'{imageName}' is the default image. To replace it:\n  vmlab image add --eval{nameFlag} --force\n  vmlab image add --source <windows.iso>{nameFlag} --force\nOr add another image and make it the default with 'vmlab image default <name>' first.";
    }
}
