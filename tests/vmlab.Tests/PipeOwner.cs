using System.IO.Pipes;
using System.Text;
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

    [Fact]
    public async Task TryPingAsyncRefusesUnverifiedServerWithoutWritingBytes()
    {
        var name = "vmlab-ping-impostor-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            var buf = new byte[64];
            return await server.ReadAsync(buf);
        });

        var (kind, res, err) = await Client.TryPingAsync(
            name,
            pipe => Client.CheckServer(pipe, "vmlab-no-such-service"),
            connectTimeoutMs: 2000,
            readTimeoutSec: 3);

        int bytesRead = await serverTask;
        Assert.Equal(Client.PipePingKind.Error, kind);
        Assert.Null(res);
        Assert.Contains("something other than the vmlab service", err);
        Assert.Equal(0, bytesRead);
    }

    [Fact]
    public async Task TryPingAsyncHandlesOkErrorMalformedJsonAndTimeout()
    {
        // 1. Ok response
        {
            var name = "vmlab-ping-ok-" + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            string? received = null;
            var serverTask = Task.Run(async () =>
            {
                await server.WaitForConnectionAsync();
                using var sr = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                received = await sr.ReadLineAsync();
                var payload = Encoding.UTF8.GetBytes("{\"ok\":true,\"version\":\"0.8.0\",\"defaultImage\":\"default\",\"standbyEnabled\":true,\"images\":[{\"name\":\"default\"}]}\n");
                await server.WriteAsync(payload);
                await server.FlushAsync();
            });

            var (kind, res, err) = await Client.TryPingAsync(name, _ => { }, connectTimeoutMs: 2000, readTimeoutSec: 3);
            await serverTask;
            Assert.Equal("{\"verb\":\"ping\"}", received);
            Assert.Equal(Client.PipePingKind.Ok, kind);
            Assert.NotNull(res);
            Assert.Equal("0.8.0", res!["version"]!.GetValue<string>());
            Assert.Null(err);
        }

        // 2. ok: false response
        {
            var name = "vmlab-ping-fail-" + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var serverTask = Task.Run(async () =>
            {
                await server.WaitForConnectionAsync();
                using var sr = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                _ = await sr.ReadLineAsync();
                await server.WriteAsync(Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"service busy\"}\n"));
                await server.FlushAsync();
            });

            var (kind, res, err) = await Client.TryPingAsync(name, _ => { }, connectTimeoutMs: 2000, readTimeoutSec: 3);
            await serverTask;
            Assert.Equal(Client.PipePingKind.Error, kind);
            Assert.NotNull(res);
            Assert.Equal("service busy", err);
        }

        // 3. Malformed JSON response
        {
            var name = "vmlab-ping-badjson-" + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var serverTask = Task.Run(async () =>
            {
                await server.WaitForConnectionAsync();
                using var sr = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                _ = await sr.ReadLineAsync();
                await server.WriteAsync(Encoding.UTF8.GetBytes("{not-valid-json\n"));
                await server.FlushAsync();
            });

            var (kind, res, err) = await Client.TryPingAsync(name, _ => { }, connectTimeoutMs: 2000, readTimeoutSec: 3);
            await serverTask;
            Assert.Equal(Client.PipePingKind.Error, kind);
            Assert.Null(res);
            Assert.False(string.IsNullOrWhiteSpace(err));
        }

        // 4. Read timeout returns NotReachable
        {
            var name = "vmlab-ping-timeout-" + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var hold = new ManualResetEventSlim(false);
            var serverTask = Task.Run(async () =>
            {
                await server.WaitForConnectionAsync();
                using var sr = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                _ = await sr.ReadLineAsync();
                hold.Wait(TimeSpan.FromSeconds(5));
            });

            var (kind, res, err) = await Client.TryPingAsync(name, _ => { }, connectTimeoutMs: 2000, readTimeoutSec: 1);
            hold.Set();
            await serverTask;
            Assert.Equal(Client.PipePingKind.NotReachable, kind);
            Assert.Null(res);
            Assert.Contains("timed out", err);
        }

        // 5. Missing pipe connect timeout returns NotReachable
        {
            var missing = "vmlab-ping-missing-" + Guid.NewGuid().ToString("N");
            var (kind, res, _) = await Client.TryPingAsync(missing, _ => { }, connectTimeoutMs: 150, readTimeoutSec: 1);
            Assert.Equal(Client.PipePingKind.NotReachable, kind);
            Assert.Null(res);
        }
    }
}
