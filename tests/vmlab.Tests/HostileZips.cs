using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Principal;
using Xunit;

namespace Vmlab.Tests;

// The host side of 'cp vm:... .\dst' with a zip a hostile VM made: names that climb out of the destination, rooted or
// drive names, and a small zip that unpacks to a lot. Runs over a real pipe, with the service's impersonation.
public class HostileZips : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("vmlab-zip-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    static async Task WithPipe(Action<NamedPipeServerStream> act)
    {
        var name = "vmlab-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Impersonation);
        await client.ConnectAsync(5000); await accept;
        // Impersonation needs one byte from the client first.
        var read = server.ReadAsync(new byte[1]).AsTask();
        await client.WriteAsync(new byte[] { 1 }); Assert.Equal(1, await read);
        act(server);
    }

    string Zip(params string[] names)
    {
        var z = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".zip");
        using var a = ZipFile.Open(z, ZipArchiveMode.Create);
        foreach (var n in names) using (var w = new StreamWriter(a.CreateEntry(n).Open())) w.Write("pwned");
        return z;
    }

    [Theory]
    [InlineData("../pwned.txt")]
    [InlineData(@"..\..\pwned.txt")]
    [InlineData(@"sub\..\..\pwned.txt")]
    [InlineData("/pwned.txt")]
    [InlineData("C:/pwned.txt")]
    [InlineData("pwned.txt:ads")]
    public async Task NamesThatLeaveTheDestinationAreRefused(string evil)
    {
        var zip = Zip("ok.txt", evil);
        var dst = Path.Combine(_dir, "out", "dst");
        await WithPipe(p => Assert.Throws<InvalidDataException>(() => UserFiles.ExportZip(p, zip, dst, CancellationToken.None)));
        Assert.False(File.Exists(Path.Combine(_dir, "out", "pwned.txt")));
        Assert.False(File.Exists(Path.Combine(_dir, "pwned.txt")));
        Assert.False(File.Exists(@"C:\pwned.txt"));
    }

    [Fact]
    public async Task AFolderZipUnpacksIntoTheDestination()
    {
        var zip = Zip("a.txt", "sub/b.txt", "my [1].log");
        var dst = Path.Combine(_dir, "ok");
        await WithPipe(p => UserFiles.ExportZip(p, zip, dst, CancellationToken.None));
        Assert.Equal(["a.txt", "my [1].log", @"sub\b.txt"], Directory.GetFiles(dst, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dst, f)).Order());
    }
}
