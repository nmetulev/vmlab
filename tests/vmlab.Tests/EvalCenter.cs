using Xunit;

namespace Vmlab.Tests;

// Talks to Microsoft's Evaluation Center, so it only runs when VMLAB_NETWORK_TESTS=1 (not in CI).
public class EvalCenter
{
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
}
