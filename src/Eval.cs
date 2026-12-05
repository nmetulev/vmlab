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

    public static string Download(string dir)
    {
        using var http = Http();
        Console.WriteLine($"Looking up the Windows 11 Enterprise evaluation on {Page}");
        var (iso, hash) = Lookup(http);

        using var resp = http.GetAsync(iso, HttpCompletionOption.ResponseHeadersRead).Result.EnsureSuccessStatusCode();
        var from = resp.RequestMessage!.RequestUri!;
        if (!from.Host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase)) throw Changed($"a Microsoft download (the link leads to {from.Host})");
        long total = resp.Content.Headers.ContentLength ?? 0;
        Directory.CreateDirectory(dir);
        if (new DriveInfo(dir).AvailableFreeSpace < total + (40L << 30))
            throw new IOException($"the ISO ({total >> 30} GB) and the image built from it need about {(total >> 30) + 40} GB free on {Path.GetPathRoot(dir)}");
        var file = Path.Combine(dir, "windows11-enterprise-eval.iso");
        Console.WriteLine($"Downloading {Path.GetFileName(from.LocalPath)} ({total / (double)(1L << 30):N1} GB) from {from.Host}");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var src = resp.Content.ReadAsStream())
        using (var dst = File.Create(file))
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
            File.Delete(file);
            throw new InvalidOperationException($"the downloaded ISO doesn't match the SHA-256 Microsoft publishes ({hash}). Nothing was changed; try again.");
        }
        Console.WriteLine("Checked: the ISO matches the SHA-256 Microsoft publishes");
        return file;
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
