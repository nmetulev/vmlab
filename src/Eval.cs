using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Vmlab;

// vmlab setup --eval: downloads Microsoft's free Windows 11 Enterprise evaluation ISO (x64, en-US, 90 days) straight
// from the Evaluation Center, and checks it against the SHA-256 Microsoft publishes for it. vmlab never hosts Windows.
static partial class Eval
{
    public const string Page = "https://www.microsoft.com/en-us/evalcenter/download-windows-11-enterprise";
    public const int Days = 90;
    public const string IsoFileName = "windows11-enterprise-eval.iso";
    public static string CacheDir => Path.Combine(Paths.Data, "tmp", "eval-cache");

    public static string Download(string dir)
    {
        using var http = Http();
        return Download(dir, http, Lookup);
    }

    internal static string Download(
        string dir,
        HttpClient http,
        Func<HttpClient, (string Iso, string Sha256)> lookup,
        long? extraFreeBytes = null)
    {
        if (Directory.Exists(dir) && File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"{dir} is a link (junction or symlink), which vmlab never makes. Delete it, then run setup again.");

        Console.WriteLine($"Looking up the Windows 11 Enterprise evaluation on {Page}");
        var (iso, rawHash) = lookup(http);
        var hash = rawHash.ToLowerInvariant();

        var file = Path.Combine(dir, IsoFileName);
        var part = file + ".part";
        AssertNotLinkOrDirectory(file);
        AssertNotLinkOrDirectory(part);

        if (File.Exists(file))
        {
            Console.WriteLine("Checking previously downloaded evaluation ISO...");
            if (string.Equals(HashFile(file), hash, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Reusing previously downloaded evaluation ISO (SHA-256 matches Microsoft)");
                TryDeleteRegularFile(part);
                return file;
            }
            Console.WriteLine("Cached evaluation ISO does not match Microsoft's current SHA-256; downloading a fresh copy");
            DeleteRegularFile(file);
        }
        DeleteRegularFile(part);

        using var resp = http.GetAsync(iso, HttpCompletionOption.ResponseHeadersRead).Result.EnsureSuccessStatusCode();
        var from = resp.RequestMessage!.RequestUri!;
        if (!from.Host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase)) throw Changed($"a Microsoft download (the link leads to {from.Host})");
        long total = resp.Content.Headers.ContentLength ?? 0;
        Directory.CreateDirectory(dir);
        long extra = extraFreeBytes ?? (40L << 30);
        if (new DriveInfo(dir).AvailableFreeSpace < total + extra)
            throw new IOException($"the ISO ({total >> 30} GB) and the image built from it need about {(total >> 30) + (extra >> 30)} GB free on {Path.GetPathRoot(dir)}");
        Console.WriteLine($"Downloading {Path.GetFileName(from.LocalPath)} ({total / (double)(1L << 30):N1} GB) from {from.Host}");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            using (var src = resp.Content.ReadAsStream())
            using (var dst = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[1 << 20]; long done = 0; int n, shown = 0; var sw = Stopwatch.StartNew();
                while ((n = src.Read(buf)) > 0)
                {
                    dst.Write(buf, 0, n); sha.AppendData(buf, 0, n); done += n;
                    if (total > 0 && done * 10 / total > shown)
                        Console.WriteLine($"  {++shown * 10}% ({done / Math.Max(1, sw.Elapsed.TotalSeconds) / (1 << 20):N0} MB/s)");
                }
            }
            if (Convert.ToHexStringLower(sha.GetHashAndReset()) != hash)
            {
                TryDeleteRegularFile(part);
                throw new InvalidOperationException($"the downloaded ISO doesn't match the SHA-256 Microsoft publishes ({hash}). Nothing was changed; try again.");
            }
            File.Move(part, file, overwrite: true);
        }
        catch
        {
            TryDeleteRegularFile(part);
            throw;
        }
        Console.WriteLine("Checked: the ISO matches the SHA-256 Microsoft publishes");
        return file;
    }

    public static void ClearCache(string? dir = null)
    {
        var target = dir ?? CacheDir;
        try
        {
            if (!Directory.Exists(target)) return;
            if (File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint)) return;
            TryDeleteRegularFile(Path.Combine(target, IsoFileName));
            TryDeleteRegularFile(Path.Combine(target, IsoFileName + ".part"));
            if (!Directory.EnumerateFileSystemEntries(target).Any())
                Directory.Delete(target);
        }
        catch { }
    }

    internal static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    static void AssertNotLinkOrDirectory(string path)
    {
        FileAttributes attr;
        try { attr = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if (attr.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"{path} is a link (junction or symlink), which vmlab never makes. Delete it, then run setup again.");
        if (attr.HasFlag(FileAttributes.Directory))
            throw new InvalidOperationException($"{path} is a folder, not a file. Delete it, then run setup again.");
    }

    static void DeleteRegularFile(string path)
    {
        if (!File.Exists(path)) return;
        AssertNotLinkOrDirectory(path);
        var attr = File.GetAttributes(path);
        if (attr.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, FileAttributes.Normal);
        File.Delete(path);
    }

    static void TryDeleteRegularFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var attr = File.GetAttributes(path);
            if (attr.HasFlag(FileAttributes.ReparsePoint) || attr.HasFlag(FileAttributes.Directory)) return;
            if (attr.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch { }
    }

    internal static HttpClient Http()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"vmlab/{Program.Version}");
        return http;
    }

    // The ISO's download link (en-US, x64) on the Evaluation Center page, and its SHA-256 from the page it links to.
    internal static (string Iso, string Sha256) Lookup(HttpClient http)
    {
        var page = Get(http, Page);
        var iso = IsoLinkRx().Match(page) is { Success: true } link ? WebUtility.HtmlDecode(link.Groups[1].Value) : throw Changed("the ISO download link");
        var verify = VerifyLinkRx().Match(page) is { Success: true } v ? WebUtility.HtmlDecode(v.Groups[1].Value) : throw Changed("the link to the ISO's SHA-256");
        var hash = HashRx().Match(Regex.Replace(Get(http, verify), "<[^>]+>", " ")) is { Success: true } h ? h.Groups[1].Value.ToLowerInvariant() : throw Changed("the ISO's SHA-256");
        return (iso, hash);
    }

    static string Get(HttpClient http, string url)
    {
        try { return http.GetStringAsync(url).Result; }
        catch (Exception e) { throw new InvalidOperationException($"couldn't open {url}: {e.GetBaseException().Message}"); }
    }

    static Exception Changed(string what) => new InvalidOperationException(
        $"Microsoft's Evaluation Center has changed, so vmlab can't find {what}. Nothing was changed. Download the Windows 11 " +
        $"Enterprise evaluation ISO yourself from {Page}, then run: vmlab setup --image <the .iso>");

    [GeneratedRegex(@"aria-label=""64-bit edition: Download Windows 11 Enterprise ISO 64-bit \(en-US\)""[^>]*?href=""([^""]+)""")] private static partial Regex IsoLinkRx();
    [GeneratedRegex(@"href=""([^""]+)""[^>]*>\s*How to verify the authenticity")] private static partial Regex VerifyLinkRx();
    [GeneratedRegex(@"Eval x64 Eval EN-US.{0,60}?\b([0-9A-Fa-f]{64})\b", RegexOptions.Singleline)] private static partial Regex HashRx();
}
