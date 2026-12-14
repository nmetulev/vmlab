using System.Text.RegularExpressions;

namespace Vmlab;

// Centralized, architecture-aware error messages written in Simplified Technical English.
// Every message explains what is wrong and gives exact copy-paste commands to fix it.
static partial class Errors
{
    [GeneratedRegex(@"^[A-Za-z0-9._\\@\- ]+$")]
    private static partial Regex SafeUserRx();

    public static string ServiceNotRunning(Client.ServiceState state, string? processPath = null)
    {
        var exe = Help.SetupExecutable(processPath);
        return state switch
        {
            Client.ServiceState.NotInstalled =>
                $"the vmlab service is not installed on this PC. Install it once (requires admin):\n  {exe} setup",
            Client.ServiceState.Stopped =>
                $"the vmlab service is stopped. Start it as administrator:\n  net start vmlab\nOr re-run setup:\n  {exe} setup",
            Client.ServiceState.StartPending =>
                "the vmlab service is still starting. Wait a few seconds and try again.",
            Client.ServiceState.StopPending =>
                "the vmlab service is stopping. Wait a few seconds, then start it as administrator:\n  net start vmlab",
            Client.ServiceState.Running =>
                "the vmlab service is running but did not answer in time. Wait a few seconds and try again, or restart it as administrator:\n  net stop vmlab\n  net start vmlab",
            _ =>
                $"could not connect to the vmlab service. If it is not installed yet, run (as administrator):\n  {exe} setup\nIf it is already installed, start it as administrator:\n  net start vmlab",
        };
    }

    public static string AccessDenied(string? currentUser)
    {
        var userArg = string.IsNullOrWhiteSpace(currentUser) || !SafeUserRx().IsMatch(currentUser)
            ? @"<DOMAIN\name>"
            : currentUser.Contains(' ') ? $"\"{currentUser}\"" : currentUser;
        return $"you are not allowed to use vmlab on this PC. Ask an administrator to run:\n  vmlab setup --user {userArg}";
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
