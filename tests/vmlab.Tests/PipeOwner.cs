using System.IO.Pipes;
using Xunit;

namespace Vmlab.Tests;

public class PipeOwner
{
    // A pipe served by this test process stands in for a program squatting on \\.\pipe\vmlab.
    [Theory]
    [InlineData("vmlab")]
    [InlineData("vmlab-no-such-service")]
    public async Task AnImpostorIsRefused(string service)
    {
        var name = "vmlab-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        await client.ConnectAsync(5000); await accept;
        var e = Assert.Throws<InvalidOperationException>(() => Client.CheckServer(client, service));
        Assert.Contains("something other than the vmlab service", e.Message);
    }
}
