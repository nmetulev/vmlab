using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Vmlab;

// vmlab image add --eval: downloads Microsoft's free Windows 11 Enterprise evaluation ISO (x64, en-US, 90 days)
// straight from the Evaluation Center, and checks it against the SHA-256 Microsoft publishes for it. vmlab never hosts Windows.
static partial class Eval
{
    public const string Page = "https://www.microsoft.com/en-us/evalcenter/download-windows-11-enterprise";
    public const int Days = 90;
    public const string IsoFileName = "windows11-enterprise-eval.iso";
    // Keep the "setup-" prefix so Service.cs startup cleanup of Paths.Data\tmp never deletes the cached ISO.
    public static string CacheDir => Path.Combine(Paths.Data, "tmp", "setup-eval-cache");

    public static string Download(string dir, Action<string>? log = null, CancellationToken cancel = default)
    {
        using var http = Http();
        return Download(dir, http, h => Lookup(h, cancel), extraFreeBytes: null, log: log, cancel: cancel);
    }

    internal static string Download(
        string dir,
        HttpClient http,
        Func<HttpClient, (string Iso, string Sha256)> lookup,
        long? extraFreeBytes = null,
        Action<string>? log = null,
        CancellationToken cancel = default)
    {
        log ??= Console.WriteLine;
        if (Directory.Exists(dir) && File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"{dir} is a link (junction or symlink), which vmlab never makes. Delete it, then run 'vmlab image add --eval' again.");

        log($"Looking up the Windows 11 Enterprise evaluation on {Page}");
        var (iso, rawHash) = lookup(http);
        var hash = rawHash.ToLowerInvariant();

        var file = Path.Combine(dir, IsoFileName);
        var part = file + ".part";
        AssertNotLinkOrDirectory(file);
        AssertNotLinkOrDirectory(part);

        long extra = extraFreeBytes ?? (45L << 30);
        if (File.Exists(file))
        {
            log("Checking previously downloaded evaluation ISO...");
            if (string.Equals(HashFile(file), hash, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteRegularFile(part);
                if (extra > 0 && new DriveInfo(dir).AvailableFreeSpace < extra)
                    throw new IOException($"the image built from the ISO needs about {extra >> 30} GB free on {Path.GetPathRoot(dir)}");
                log("Reusing previously downloaded evaluation ISO (SHA-256 matches Microsoft)");
                return file;
            }
            log("Cached evaluation ISO does not match Microsoft's current SHA-256; downloading a fresh copy");
            DeleteRegularFile(file);
        }
        DeleteRegularFile(part);

        cancel.ThrowIfCancellationRequested();
        using var resp = http.GetAsync(iso, HttpCompletionOption.ResponseHeadersRead, cancel).GetAwaiter().GetResult().EnsureSuccessStatusCode();
        var from = resp.RequestMessage!.RequestUri!;
        ValidateMicrosoftHttpsUrl(from, "a Microsoft download");
        long total = resp.Content.Headers.ContentLength ?? 0;
        Directory.CreateDirectory(dir);
        if (new DriveInfo(dir).AvailableFreeSpace < total + extra)
            throw new IOException($"the ISO ({total >> 30} GB) and the image built from it need about {(total >> 30) + (extra >> 30)} GB free on {Path.GetPathRoot(dir)}");
        var size = total > 0 ? FormattableString.Invariant($" ({total / (double)(1L << 30):0.0} GiB)") : "";
        log($"Downloading {Path.GetFileName(from.LocalPath)}{size} from {from.Host}");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            using var cancelReg = cancel.Register(() => { try { resp.Dispose(); } catch { } });
            using (var src = resp.Content.ReadAsStream(cancel))
            using (var dst = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[1 << 20];
                long done = 0;
                int n;
                var sw = Stopwatch.StartNew();
                var nextReport = TimeSpan.FromSeconds(1);
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    dst.Write(buf, 0, n); sha.AppendData(buf, 0, n); done += n;
                    var elapsed = sw.Elapsed;
                    if (elapsed >= nextReport && (total <= 0 || done < total))
                    {
                        log(FormatDownload(done, total, elapsed));
                        nextReport = elapsed + TimeSpan.FromSeconds(2);
                    }
                }
                cancel.ThrowIfCancellationRequested();
                log(FormatDownload(done, total, sw.Elapsed));
            }
            cancel.ThrowIfCancellationRequested();
            if (Convert.ToHexStringLower(sha.GetHashAndReset()) != hash)
            {
                TryDeleteRegularFile(part);
                throw new InvalidOperationException($"the downloaded ISO doesn't match the SHA-256 Microsoft publishes ({hash}). Nothing was changed; try again.");
            }
            File.Move(part, file, overwrite: true);
        }
        catch (Exception) when (cancel.IsCancellationRequested)
        {
            TryDeleteRegularFile(part);
            cancel.ThrowIfCancellationRequested();
            throw;
        }
        catch
        {
            TryDeleteRegularFile(part);
            throw;
        }
        log("Checked: the ISO matches the SHA-256 Microsoft publishes");
        return file;
    }

    internal const string DownloadPrefix = "ISO download ";

    internal static string FormatDownload(long done, long total, TimeSpan elapsed)
    {
        const double mib = 1 << 20;
        double rate = done / Math.Max(0.001, elapsed.TotalSeconds);
        var speed = FormattableString.Invariant($"{rate / mib:0.0} MiB/s");
        if (total <= 0)
            return FormattableString.Invariant($"{DownloadPrefix}{done / mib:0.0} MiB  {speed}");

        int percent = (int)Math.Min(100, 100.0 * done / total);
        var line = FormattableString.Invariant($"{DownloadPrefix}{percent}%  {done / mib:0.0}/{total / mib:0.0} MiB  {speed}");
        if (rate <= 0 || done >= total) return line;
        double seconds = Math.Ceiling((total - done) / rate);
        if (seconds >= 3600)
        {
            double hours = Math.Floor(seconds / 3600);
            double minutes = Math.Floor(seconds % 3600 / 60);
            return FormattableString.Invariant($"{line}  ETA {hours:00}:{minutes:00}:{seconds % 60:00}");
        }
        return FormattableString.Invariant($"{line}  ETA {Math.Floor(seconds / 60):00}:{seconds % 60:00}");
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
            throw new InvalidOperationException($"{path} is a link (junction or symlink), which vmlab never makes. Delete it, then run 'vmlab image add --eval' again.");
        if (attr.HasFlag(FileAttributes.Directory))
            throw new InvalidOperationException($"{path} is a folder, not a file. Delete it, then run 'vmlab image add --eval' again.");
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
        try { DeleteRegularFile(path); } catch { }
    }

    internal static HttpClient Http()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"vmlab/{Program.Version}");
        return http;
    }

    // The ISO's download link (en-US, x64) on the Evaluation Center page, and its SHA-256 from the page it links to.
    internal static (string Iso, string Sha256) Lookup(HttpClient http, CancellationToken cancel = default)
    {
        var page = Get(http, Page, cancel);
        var iso = IsoLinkRx().Match(page) is { Success: true } link ? WebUtility.HtmlDecode(link.Groups[1].Value) : throw Changed("the ISO download link");
        var verify = VerifyLinkRx().Match(page) is { Success: true } v ? WebUtility.HtmlDecode(v.Groups[1].Value) : throw Changed("the link to the ISO's SHA-256");
        if (!Uri.TryCreate(iso, UriKind.Absolute, out var isoUri)) throw Changed("the ISO download link");
        ValidateMicrosoftHttpsUrl(isoUri, "a Microsoft download link");
        if (!Uri.TryCreate(verify, UriKind.Absolute, out var verifyUri)) throw Changed("the link to the ISO's SHA-256");
        ValidateMicrosoftHttpsUrl(verifyUri, "a Microsoft SHA-256 verification link");
        var hash = HashRx().Match(Regex.Replace(Get(http, verify, cancel), "<[^>]+>", " ")) is { Success: true } h ? h.Groups[1].Value.ToLowerInvariant() : throw Changed("the ISO's SHA-256");
        return (iso, hash);
    }

    internal static void ValidateMicrosoftHttpsUrl(Uri uri, string what)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw Changed($"{what} over HTTPS (the link uses {uri.Scheme})");
        if (!uri.Host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase) &&
            !uri.Host.Equals("microsoft.com", StringComparison.OrdinalIgnoreCase))
            throw Changed($"{what} (the link leads to {uri.Host})");
    }

    static string Get(HttpClient http, string url, CancellationToken cancel)
    {
        try
        {
            using var resp = http.GetAsync(url, cancel).GetAwaiter().GetResult().EnsureSuccessStatusCode();
            ValidateMicrosoftHttpsUrl(resp.RequestMessage!.RequestUri!, "a Microsoft page");
            return resp.Content.ReadAsStringAsync(cancel).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (InvalidOperationException) { throw; }
        catch (Exception e) { throw new InvalidOperationException($"couldn't open {url}: {e.GetBaseException().Message}"); }
    }

    static Exception Changed(string what) => new InvalidOperationException(
        $"Microsoft's Evaluation Center has changed, so vmlab can't find {what}. Nothing was changed. Download the Windows 11 " +
        $"Enterprise evaluation ISO yourself from {Page}, then run: vmlab image add --source <the .iso>");

    [GeneratedRegex(@"aria-label=""64-bit edition: Download Windows 11 Enterprise ISO 64-bit \(en-US\)""[^>]*?href=""([^""]+)""")] private static partial Regex IsoLinkRx();
    [GeneratedRegex(@"href=""([^""]+)""[^>]*>\s*How to verify the authenticity")] private static partial Regex VerifyLinkRx();
    [GeneratedRegex(@"Eval x64 Eval EN-US.{0,60}?\b([0-9A-Fa-f]{64})\b", RegexOptions.Singleline)] private static partial Regex HashRx();
}
