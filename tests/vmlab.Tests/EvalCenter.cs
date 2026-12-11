using System.Net;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Vmlab.Tests;

// Talks to Microsoft's Evaluation Center, so it only runs when VMLAB_NETWORK_TESTS=1 (not in CI).
public class EvalCenter
{
    sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var resp = respond(request);
            resp.RequestMessage ??= request;
            return Task.FromResult(resp);
        }
    }

    sealed class InspectingStream(byte[] data, Action onFirstRead) : MemoryStream(data)
    {
        bool seen;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!seen) { seen = true; onFirstRead(); }
            return base.Read(buffer, offset, count);
        }
    }

    static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Fact]
    public void FindsTheIsoAndItsPublishedHash()
    {
        if (Environment.GetEnvironmentVariable("VMLAB_NETWORK_TESTS") != "1") return;
        using var http = Eval.Http();
        var (iso, sha) = Eval.Lookup(http);
        Assert.StartsWith("https://go.microsoft.com/fwlink/", iso);
        Assert.Matches("^[0-9a-f]{64}$", sha);
        using var head = http.Send(new HttpRequestMessage(HttpMethod.Head, iso));
        Assert.EndsWith(".microsoft.com", head.RequestMessage!.RequestUri!.Host);
        Assert.EndsWith(".iso", head.RequestMessage.RequestUri.AbsolutePath);
    }

    // The whole ~8 GB download and hash check: only when VMLAB_EVAL_DOWNLOAD names a folder to download into.
    [Fact]
    public void DownloadsAndChecksTheIso()
    {
        if (Environment.GetEnvironmentVariable("VMLAB_EVAL_DOWNLOAD") is not { Length: > 0 } dir) return;
        var iso = Eval.Download(dir);
        Assert.True(new FileInfo(iso).Length > 4L << 30);
    }

    [Fact]
    public void ReusesVerifiedCachedIsoWithoutHttpDownload()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-eval-reuse-").FullName;
        try
        {
            var payload = Encoding.UTF8.GetBytes("verified-windows-eval-iso-bytes");
            var expectedHash = Sha256Hex(payload);
            var cachedPath = Path.Combine(dir, Eval.IsoFileName);
            var leftoverPart = cachedPath + ".part";
            File.WriteAllBytes(cachedPath, payload);
            File.WriteAllText(leftoverPart, "stale-part");

            var handler = new FakeHandler(_ => throw new InvalidOperationException("HTTP download should be skipped on cache hit"));
            using var http = new HttpClient(handler);
            var path = Eval.Download(dir, http, _ => ("https://software-static.download.prss.microsoft.com/test.iso", expectedHash.ToUpperInvariant()), extraFreeBytes: 0);

            Assert.Equal(cachedPath, path);
            Assert.Equal(0, handler.Calls);
            Assert.Equal(payload, File.ReadAllBytes(cachedPath));
            Assert.False(File.Exists(leftoverPart));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void DeletesStaleCachedIsoAndDownloadsAtomicallyViaPartFile()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-eval-refresh-").FullName;
        try
        {
            var stalePayload = Encoding.UTF8.GetBytes("old-corrupt-or-outdated-iso");
            var freshPayload = Encoding.UTF8.GetBytes("fresh-microsoft-eval-iso-content");
            var freshHash = Sha256Hex(freshPayload);
            var cachedPath = Path.Combine(dir, Eval.IsoFileName);
            var partPath = cachedPath + ".part";
            File.WriteAllBytes(cachedPath, stalePayload);

            bool sawPartDuringDownload = false;
            bool isoAbsentDuringDownload = false;
            var handler = new FakeHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StreamContent(new InspectingStream(freshPayload, () =>
                {
                    sawPartDuringDownload = File.Exists(partPath);
                    isoAbsentDuringDownload = !File.Exists(cachedPath);
                }))
                {
                    Headers = { ContentLength = freshPayload.Length }
                }
            });
            using var http = new HttpClient(handler);
            var path = Eval.Download(dir, http, _ => ("https://software-static.download.prss.microsoft.com/eval.iso", freshHash), extraFreeBytes: 0);

            Assert.Equal(cachedPath, path);
            Assert.Equal(1, handler.Calls);
            Assert.True(sawPartDuringDownload);
            Assert.True(isoAbsentDuringDownload);
            Assert.False(File.Exists(partPath));
            Assert.Equal(freshPayload, File.ReadAllBytes(cachedPath));

            Eval.ClearCache(dir);
            Assert.False(File.Exists(cachedPath));
            Assert.False(Directory.Exists(dir));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void DeletesPartFileWhenDownloadedIsoFailsHashVerification()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-eval-badhash-").FullName;
        try
        {
            var payload = Encoding.UTF8.GetBytes("tampered-bytes");
            var wrongHash = Sha256Hex(Encoding.UTF8.GetBytes("expected-bytes"));
            var cachedPath = Path.Combine(dir, Eval.IsoFileName);
            var partPath = cachedPath + ".part";

            var handler = new FakeHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(payload)
            });
            using var http = new HttpClient(handler);

            var ex = Assert.Throws<InvalidOperationException>(() =>
                Eval.Download(dir, http, _ => ("https://software-static.download.prss.microsoft.com/eval.iso", wrongHash), extraFreeBytes: 0));
            Assert.Contains("SHA-256", ex.Message);
            Assert.False(File.Exists(partPath));
            Assert.False(File.Exists(cachedPath));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
