using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Vmlab.Tests;

// Unit tests for Eval cache/download behavior run everywhere; live Evaluation Center checks require VMLAB_NETWORK_TESTS=1.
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

    sealed class FailingStream(byte[] initialChunk) : Stream
    {
        bool sentChunk;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => initialChunk.Length * 2;
        public override long Position { get => sentChunk ? initialChunk.Length : 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!sentChunk)
            {
                sentChunk = true;
                int n = Math.Min(count, initialChunk.Length);
                Array.Copy(initialChunk, 0, buffer, offset, n);
                return n;
            }
            throw new IOException("simulated mid-transfer reset");
        }
    }

    static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Fact]
    public void CacheDirUsesSetupPrefixSoServiceStartupDoesNotDeleteIt()
    {
        Assert.StartsWith("setup-", Path.GetFileName(Eval.CacheDir), StringComparison.Ordinal);
    }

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
    public void CacheHitStillChecksRequiredFreeSpaceAndKeepsIso()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-eval-lowspace-").FullName;
        try
        {
            var payload = Encoding.UTF8.GetBytes("verified-iso-with-low-disk");
            var expectedHash = Sha256Hex(payload);
            var cachedPath = Path.Combine(dir, Eval.IsoFileName);
            var leftoverPart = cachedPath + ".part";
            File.WriteAllBytes(cachedPath, payload);
            File.WriteAllText(leftoverPart, "stale-part");

            var handler = new FakeHandler(_ => throw new InvalidOperationException("HTTP download should not run on cache hit"));
            using var http = new HttpClient(handler);

            var ex = Assert.Throws<IOException>(() =>
                Eval.Download(dir, http, _ => ("https://software-static.download.prss.microsoft.com/test.iso", expectedHash), extraFreeBytes: long.MaxValue));
            Assert.Contains("GB free", ex.Message);
            Assert.Equal(0, handler.Calls);
            Assert.True(File.Exists(cachedPath));
            Assert.Equal(payload, File.ReadAllBytes(cachedPath));
            Assert.False(File.Exists(leftoverPart));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void DeletesStaleReadOnlyCachedIsoAndDownloadsAtomicallyViaPartFile()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-eval-refresh-").FullName;
        try
        {
            var stalePayload = Encoding.UTF8.GetBytes("old-corrupt-or-outdated-iso");
            var freshPayload = Encoding.UTF8.GetBytes("fresh-microsoft-eval-iso-content");
            var freshHash = Sha256Hex(freshPayload);
            var cachedPath = Path.Combine(dir, Eval.IsoFileName);
            var partPath = cachedPath + ".part";
            var unrelatedFile = Path.Combine(dir, "keep-me.txt");
            File.WriteAllBytes(cachedPath, stalePayload);
            File.SetAttributes(cachedPath, FileAttributes.ReadOnly);
            File.WriteAllText(partPath, "stale-readonly-part");
            File.SetAttributes(partPath, FileAttributes.ReadOnly);
            File.WriteAllText(unrelatedFile, "unrelated");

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

            // ClearCache removes ISO/.part but keeps non-empty directory when unrelated files exist.
            Eval.ClearCache(dir);
            Assert.False(File.Exists(cachedPath));
            Assert.True(Directory.Exists(dir));
            Assert.True(File.Exists(unrelatedFile));

            // Once empty, ClearCache removes the directory itself.
            File.Delete(unrelatedFile);
            Eval.ClearCache(dir);
            Assert.False(Directory.Exists(dir));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                foreach (var f in Directory.GetFiles(dir)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public void CreatesMissingCacheDirectoryOnFirstDownload()
    {
        var root = Directory.CreateTempSubdirectory("vmlab-eval-first-").FullName;
        var cacheDir = Path.Combine(root, "setup-eval-cache");
        try
        {
            var payload = Encoding.UTF8.GetBytes("first-run-iso-payload");
            var hash = Sha256Hex(payload);
            var handler = new FakeHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(payload)
            });
            using var http = new HttpClient(handler);

            var path = Eval.Download(cacheDir, http, _ => ("https://software-static.download.prss.microsoft.com/eval.iso", hash), extraFreeBytes: 0);
            Assert.Equal(Path.Combine(cacheDir, Eval.IsoFileName), path);
            Assert.Equal(payload, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DownloadProgressReportsTransferredMiBWithOrWithoutKnownLength(bool hasContentLength)
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-eval-progress-").FullName;
        try
        {
            var payload = new byte[1 << 20];
            var messages = new List<string>();
            using var http = new HttpClient(new FakeHandler(_ =>
            {
                var content = new ByteArrayContent(payload);
                if (!hasContentLength) content.Headers.ContentLength = null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));

            Eval.Download(dir, http, _ => ("https://software-static.download.prss.microsoft.com/eval.iso", Sha256Hex(payload)), extraFreeBytes: 0, log: messages.Add);

            var final = messages.Last(message => message.StartsWith("ISO download ", StringComparison.Ordinal));
            Assert.Contains("MiB/s", final, StringComparison.Ordinal);
            if (hasContentLength)
            {
                Assert.Contains("100%", final, StringComparison.Ordinal);
                Assert.Contains("1.0/1.0 MiB", final, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("Downloading eval.iso from software-static.download.prss.microsoft.com", messages);
                Assert.Contains("1.0 MiB", final, StringComparison.Ordinal);
                Assert.DoesNotContain("%", final, StringComparison.Ordinal);
                Assert.DoesNotContain("ETA", final, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void DeletesPartFileWhenDownloadedIsoFailsHashVerificationOrStreamThrows()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-eval-failures-").FullName;
        try
        {
            var payload = Encoding.UTF8.GetBytes("tampered-bytes");
            var wrongHash = Sha256Hex(Encoding.UTF8.GetBytes("expected-bytes"));
            var cachedPath = Path.Combine(dir, Eval.IsoFileName);
            var partPath = cachedPath + ".part";

            var hashHandler = new FakeHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(payload)
            });
            using (var http = new HttpClient(hashHandler))
            {
                var ex = Assert.Throws<InvalidOperationException>(() =>
                    Eval.Download(dir, http, _ => ("https://software-static.download.prss.microsoft.com/eval.iso", wrongHash), extraFreeBytes: 0));
                Assert.Contains("SHA-256", ex.Message);
                Assert.False(File.Exists(partPath));
                Assert.False(File.Exists(cachedPath));
            }

            var streamHandler = new FakeHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StreamContent(new FailingStream(Encoding.UTF8.GetBytes("partial-chunk")))
            });
            using (var http = new HttpClient(streamHandler))
            {
                var ex = Assert.Throws<IOException>(() =>
                    Eval.Download(dir, http, _ => ("https://software-static.download.prss.microsoft.com/eval.iso", wrongHash), extraFreeBytes: 0));
                Assert.Contains("mid-transfer", ex.Message);
                Assert.False(File.Exists(partPath));
                Assert.False(File.Exists(cachedPath));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void RejectsJunctionCacheDirAndDirectoryCollisionsWithoutMutatingTarget()
    {
        var root = Directory.CreateTempSubdirectory("vmlab-eval-safety-").FullName;
        var target = Path.Combine(root, "target");
        var junction = Path.Combine(root, "junction");
        Directory.CreateDirectory(target);
        var sentinel = Path.Combine(target, Eval.IsoFileName);
        File.WriteAllText(sentinel, "do-not-delete");
        try
        {
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
            {
                p.WaitForExit();
                Assert.Equal(0, p.ExitCode);
            }

            var handler = new FakeHandler(_ => throw new InvalidOperationException("HTTP should not be called for invalid cache paths"));
            using var http = new HttpClient(handler);
            var ex = Assert.Throws<InvalidOperationException>(() =>
                Eval.Download(junction, http, _ => ("https://software-static.download.prss.microsoft.com/eval.iso", new string('a', 64)), extraFreeBytes: 0));
            Assert.Contains("link", ex.Message);
            Assert.Equal(0, handler.Calls);

            // ClearCache must refuse to follow a junction and leave target contents untouched.
            Eval.ClearCache(junction);
            Assert.True(File.Exists(sentinel));

            // A directory occupying the .iso or .part path must be rejected cleanly.
            var collisionDir = Path.Combine(root, "collision");
            var isoAsDir = Path.Combine(collisionDir, Eval.IsoFileName);
            Directory.CreateDirectory(isoAsDir);
            var isoDirEx = Assert.Throws<InvalidOperationException>(() =>
                Eval.Download(collisionDir, http, _ => ("https://software-static.download.prss.microsoft.com/eval.iso", new string('a', 64)), extraFreeBytes: 0));
            Assert.Contains("folder", isoDirEx.Message);
            Directory.Delete(isoAsDir);

            var partAsDir = Path.Combine(collisionDir, Eval.IsoFileName + ".part");
            Directory.CreateDirectory(partAsDir);
            var partDirEx = Assert.Throws<InvalidOperationException>(() =>
                Eval.Download(collisionDir, http, _ => ("https://software-static.download.prss.microsoft.com/eval.iso", new string('a', 64)), extraFreeBytes: 0));
            Assert.Contains("folder", partDirEx.Message);
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void LookupAndDownloadEnforceHttpsMicrosoftLinksAndCleanUpPartOnMidStreamCancel()
    {
        // M5 + M8: Eval.Lookup rejects HTTP and non-Microsoft ISO/verify links BEFORE fetching the verify page (handler.Calls == 1).
        static string FakePage(string isoUrl, string verifyUrl) =>
            $"<a aria-label=\"64-bit edition: Download Windows 11 Enterprise ISO 64-bit (en-US)\" href=\"{isoUrl}\">ISO</a>" +
            $"<a href=\"{verifyUrl}\">How to verify the authenticity</a>";

        foreach (var (isoUrl, verifyUrl, expectedFragment) in new[]
        {
            ("http://go.microsoft.com/fwlink/?linkid=1", "https://www.microsoft.com/verify", "over HTTPS"),
            ("https://evil.example/win11.iso", "https://www.microsoft.com/verify", "evil.example"),
            ("https://go.microsoft.com/fwlink/?linkid=1", "http://www.microsoft.com/verify", "over HTTPS"),
            ("https://go.microsoft.com/fwlink/?linkid=1", "https://evil.example/verify", "evil.example"),
        })
        {
            var h = new FakeHandler(req => req.RequestUri!.AbsoluteUri == Eval.Page
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(FakePage(isoUrl, verifyUrl)) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Eval x64 Eval EN-US " + new string('a', 64)) });
            using var http = new HttpClient(h);
            var ex = Assert.Throws<InvalidOperationException>(() => Eval.Lookup(http));
            Assert.Equal(1, h.Calls);
            Assert.Contains(expectedFragment, ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Redirected verify page pointing off microsoft.com is rejected with host diagnostic.
        using (var http = new HttpClient(new FakeHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri == Eval.Page)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(FakePage("https://go.microsoft.com/fwlink/?linkid=1", "https://www.microsoft.com/verify")) };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://evil.example/hash"),
                Content = new StringContent("Eval x64 Eval EN-US " + new string('a', 64)),
            };
        })))
        {
            var ex = Assert.Throws<InvalidOperationException>(() => Eval.Lookup(http));
            Assert.Contains("evil.example", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Download rejects HTTP redirect (even when SHA-256 matches) and cleans up .part on mid-stream cancellation.
        var dir = Directory.CreateTempSubdirectory("vmlab-eval-m8-").FullName;
        try
        {
            var isoBytes = Encoding.UTF8.GetBytes("iso");
            using (var http = new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "http://download.microsoft.com/win11.iso"),
                Content = new ByteArrayContent(isoBytes),
            })))
            {
                var ex = Assert.Throws<InvalidOperationException>(() =>
                    Eval.Download(dir, http, _ => ("https://go.microsoft.com/fwlink/?linkid=1", Sha256Hex(isoBytes)), extraFreeBytes: 0));
                Assert.Contains("over HTTPS", ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            using var cts = new CancellationTokenSource();
            var payload = Encoding.UTF8.GetBytes("chunk-before-cancel");
            using (var http = new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://software-static.download.prss.microsoft.com/win11.iso"),
                Content = new StreamContent(new InspectingStream(payload, () => cts.Cancel())),
            })))
            {
                Assert.Throws<OperationCanceledException>(() =>
                    Eval.Download(dir, http, _ => ("https://go.microsoft.com/fwlink/?linkid=1", Sha256Hex(payload)), extraFreeBytes: 0, log: _ => { }, cancel: cts.Token));
            }
            Assert.False(File.Exists(Path.Combine(dir, Eval.IsoFileName)));
            Assert.False(File.Exists(Path.Combine(dir, Eval.IsoFileName + ".part")));
        }
        finally { Directory.Delete(dir, true); }
    }
}
