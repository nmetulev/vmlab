using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vmlab;

static class Paths
{
    public static readonly string Program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "vmlab");
    public static readonly string Scripts = Path.Combine(Program, "scripts");
    public static readonly string Exe = Path.Combine(Program, "vmlab.exe");
    public static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "vmlab");
    public static readonly string Images = Path.Combine(Data, "images");
    public static readonly string ConfigFile = Path.Combine(Data, "config.json");
}

// One base image: its file in Paths.Images, the password of its admin account (adminUser: 'vmlab-admin' on newly built
// images, defaulting to 'vmlab' for older single-account images), when it expires if it is Microsoft's Windows
// evaluation (yyyy-MM-dd), which Windows it is (filled in when the first VM starts), and who made it.
sealed record ImageInfo
{
    public const string LegacyAdminUser = "vmlab";
    public const string CurrentAdminUser = "vmlab-admin";

    public string File { get; set; } = "";
    public string Password { get; set; } = "";
    public string AdminUser { get; set; } = LegacyAdminUser;
    public string? EvalExpires { get; set; }
    public string? Windows { get; set; }
    public string? Owner { get; set; }
    public string? Id { get; set; }
    public string? Created { get; set; }
    public string Path => System.IO.Path.Combine(Paths.Images, File);

    public static string NewId() => Guid.NewGuid().ToString("D");
    public static string UtcNowIso() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    internal static (string Id, string? Created) ResolveMetadata(ImageInfo info, string? imagesDir = null)
    {
        var id = string.IsNullOrWhiteSpace(info.Id) ? null : info.Id.Trim();
        var created = string.IsNullOrWhiteSpace(info.Created) ? null : info.Created.Trim();
        if (id is not null && created is not null)
            return (id, created);

        var fi = new FileInfo(System.IO.Path.Combine(imagesDir ?? Paths.Images, info.File));
        if (fi.Exists)
        {
            created ??= fi.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            id ??= HashFallback($"{info.File}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}");
        }
        else
        {
            id ??= HashFallback($"{info.File}|missing");
        }
        return (id, created);
    }

    static string HashFallback(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..32];
}

// C:\ProgramData\vmlab\config.json (SYSTEM and Administrators only): who may use vmlab, and the base images.
sealed partial class Config
{
    public const string DefaultName = "default";
    public List<string> AllowedSids { get; set; } = [];
    public SortedDictionary<string, ImageInfo> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string DefaultImage { get; set; } = DefaultName;
    // null = auto (on for single-user PCs, off by default on multi-user / shared hosts).
    public bool? Standby { get; set; }
    public bool EffectiveStandby => Standby ?? AllowedSids.Count <= 1;

    static readonly object Lock = new();

    internal static MutexSecurity AdminMutexSecurity()
    {
        var sec = new MutexSecurity();
        sec.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), MutexRights.FullControl, AccessControlType.Allow));
        return sec;
    }

    internal static Mutex CreateAdminMutex(string name)
    {
        var sec = AdminMutexSecurity();
        var m = MutexAcl.Create(false, name, out bool createdNew, sec);
        if (!createdNew)
        {
            try { m.SetAccessControl(sec); } catch { }
        }
        return m;
    }

    static T WithConfigLock<T>(Func<T> action, string? mutexName)
    {
        lock (Lock)
        {
            Mutex? m = null;
            bool locked = false;
            if (!string.IsNullOrEmpty(mutexName))
            {
                try
                {
                    m = CreateAdminMutex(mutexName);
                    try { locked = m.WaitOne(15_000); }
                    catch (AbandonedMutexException) { locked = true; }
                    if (!locked) throw new TimeoutException("timed out waiting for config lock");
                }
                catch (UnauthorizedAccessException)
                {
                    // Unprivileged read-only caller or test: fall back to process-local lock.
                    m?.Dispose();
                    m = null;
                }
            }
            try { return action(); }
            finally
            {
                if (locked && m is not null) { try { m.ReleaseMutex(); } catch { } }
                m?.Dispose();
            }
        }
    }

    public static Config Load() => Load(Paths.ConfigFile);

    internal static Config Load(string configFile)
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (!System.IO.File.Exists(configFile)) return new Config();
                // Open with FileShare.Delete so concurrent readers never block atomic File.Move in Config.Save on Windows.
                using var fs = new FileStream(configFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs);
                return Parse(sr.ReadToEnd());
            }
            catch (IOException) when (i < 2) { Thread.Sleep(50); }
        }
        return new Config();
    }

    internal static Config Parse(string json)
    {
        var j = JsonNode.Parse(json)!;
        var c = new Config
        {
            AllowedSids = j["allowedSids"]?.AsArray().Select(x => x!.GetValue<string>()).ToList() ?? [],
            DefaultImage = j["defaultImage"]?.GetValue<string>() ?? DefaultName,
            Standby = j["standby"]?.GetValue<bool>(),
        };
        foreach (var (name, v) in j["images"]?.AsObject() ?? [])
            c.Images[name] = new ImageInfo
            {
                File = v!["file"]!.GetValue<string>(),
                Password = v["password"]!.GetValue<string>(),
                AdminUser = v["adminUser"]?.GetValue<string>() is { } au && !string.IsNullOrWhiteSpace(au) ? au.Trim() : ImageInfo.LegacyAdminUser,
                EvalExpires = v["evalExpires"]?.GetValue<string>(),
                Windows = v["windows"]?.GetValue<string>(),
                Owner = v["owner"]?.GetValue<string>(),
                Id = v["id"]?.GetValue<string>() is { } id && !string.IsNullOrWhiteSpace(id) ? id.Trim() : null,
                Created = v["created"]?.GetValue<string>() is { } cr && !string.IsNullOrWhiteSpace(cr) ? cr.Trim() : null,
            };
        // vmlab 0.4 and earlier had one image, master.vhdx: it becomes 'default', keeping its file so its VMs keep working.
        if (c.Images.Count == 0 && j["password"]?.GetValue<string>() is { Length: > 0 } pw)
            c.Images[DefaultName] = new ImageInfo { File = "master.vhdx", Password = pw, EvalExpires = j["evalExpires"]?.GetValue<string>() };
        return c;
    }

    internal string ToJson()
    {
        var images = new JsonObject();
        foreach (var (name, i) in Images)
        {
            var img = new JsonObject
            {
                ["file"] = i.File,
                ["password"] = i.Password,
                ["adminUser"] = string.IsNullOrWhiteSpace(i.AdminUser) ? ImageInfo.LegacyAdminUser : i.AdminUser.Trim(),
                ["evalExpires"] = i.EvalExpires,
                ["windows"] = i.Windows,
                ["owner"] = i.Owner,
            };
            if (!string.IsNullOrWhiteSpace(i.Id)) img["id"] = i.Id.Trim();
            if (!string.IsNullOrWhiteSpace(i.Created)) img["created"] = i.Created.Trim();
            images[name] = img;
        }
        var root = new JsonObject
        {
            ["allowedSids"] = new JsonArray(AllowedSids.Select(s => (JsonNode)s).ToArray()),
            ["defaultImage"] = DefaultImage,
            ["images"] = images,
        };
        if (Standby.HasValue) root["standby"] = Standby.Value;
        return root.ToJsonString(new() { WriteIndented = true });
    }

    public void Save() => Save(Paths.ConfigFile);

    internal void Save(string configFile)
    {
        var tmp = $"{configFile}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(Encoding.UTF8.GetBytes(ToJson()));
                fs.Flush(flushToDisk: true);
            }
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    System.IO.File.Move(tmp, configFile, overwrite: true);
                    break;
                }
                catch (Exception e) when (i < 4 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(20); }
            }
        }
        finally { try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { } }
    }

    // Load, change and save in one step across service and setup, so concurrent updates don't overwrite each other.
    public static Config Update(Action<Config> change) => Update(Paths.ConfigFile, change, @"Global\vmlab-config");

    internal static Config Update(string configFile, Action<Config> change, string? mutexName = null) =>
        WithConfigLock(() => { var c = Load(configFile); change(c); c.Save(configFile); return c; }, mutexName);

    public ImageInfo Image(string name, bool? isArm64 = null) =>
        Images.TryGetValue(name, out var i) ? i : throw new ArgumentException(
            Images.Count == 0
                ? Errors.NoBaseImages(isArm64 ?? Help.IsArm64())
                : Errors.UnknownImage(name, Images.Keys, isArm64 ?? Help.IsArm64()));

    public static bool ValidName(string n) => NameRx().IsMatch(n);
    public static bool IsReservedVmName(string n) => n.StartsWith("vmlab-standby", StringComparison.OrdinalIgnoreCase);

    public static void ValidateVmName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !ValidName(name))
            throw new ArgumentException("VM names are 2-40 letters, digits, '.', '_' or '-'");
        if (IsReservedVmName(name))
            throw new ArgumentException("VM names starting with 'vmlab-standby' are reserved for internal standby VMs");
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{1,39}\z")] private static partial Regex NameRx();
}


