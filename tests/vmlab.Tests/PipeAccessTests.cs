using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace Vmlab.Tests;

public sealed class PipeAccessTests : IDisposable
{
    readonly string _name = "vmlab-test-" + Guid.NewGuid().ToString("N");
    readonly string _config = Path.Combine(Path.GetTempPath(), $"vmlab-test-{Guid.NewGuid():N}.json");
    readonly SecurityIdentifier _user = CurrentUser();
    readonly SecurityIdentifier _other = new("S-1-5-21-1420011243-230009421-57002340-45202");

    static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!;
    }

    public void Dispose() => File.Delete(_config);

    // The test account is the server as well as the client. No service or machine ACLs are touched.
    NamedPipeServerStream Listen(bool first, bool includeOther = false)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(_user, PipeAccessRights.FullControl, AccessControlType.Allow));
        if (includeOther)
            security.AddAccessRule(new PipeAccessRule(_other, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return PipeServer.CreateListener(_name, first ? PipeOptions.FirstPipeInstance : 0, security);
    }

    static PipeAccessRule[] Rules(NamedPipeServerStream pipe) =>
        pipe.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToArray();

    static async Task RoundTrip(NamedPipeServerStream server, NamedPipeClientStream client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] data = new byte[1];
        var request = server.ReadExactlyAsync(data, timeout.Token);
        await client.WriteAsync(new byte[] { 42 }, timeout.Token);
        await request;
        Assert.Equal(42, data[0]);
        var response = client.ReadExactlyAsync(data, timeout.Token);
        await server.WriteAsync(new byte[] { 43 }, timeout.Token);
        await response;
        Assert.Equal(43, data[0]);
    }

    [Fact]
    public async Task RefreshUpdatesOverlappingListenerAndPreservesConnections()
    {
        using var active = Listen(first: true);
        using var connected = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = active.WaitForConnectionAsync();
        await connected.ConnectAsync(5000);
        await accept.WaitAsync(TimeSpan.FromSeconds(5));

        new Config { AllowedSids = [_user.Value, _other.Value] }.Save(_config);
        using var next = Listen(first: false, includeOther: true);
        // Passing a new descriptor to Create is insufficient when the original pipe is still open.
        Assert.DoesNotContain(Rules(next), r => r.IdentityReference.Equals(_other));

        for (int attempt = 0; attempt < 2; attempt++)
        {
            PipeServer.RefreshAccess(active, true, _other.Value, _config);
            var rules = Rules(next);
            Assert.Equal(4, rules.Length);
            foreach (var sid in new[] { _other, _user })
            {
                var rule = Assert.Single(rules, r => r.IdentityReference.Equals(sid));
                Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
                Assert.Equal(new PipeAccessRule(sid, PipeAccessRights.ReadWrite, AccessControlType.Allow).PipeAccessRights,
                    rule.PipeAccessRights);
            }
            foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                Assert.Contains(rules, r => ((SecurityIdentifier)r.IdentityReference).IsWellKnown(sid)
                    && r.AccessControlType == AccessControlType.Allow && r.PipeAccessRights == PipeAccessRights.FullControl);
            await RoundTrip(active, connected);
        }

        using var subsequent = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Impersonation);
        var second = next.WaitForConnectionAsync();
        await subsequent.ConnectAsync(5000);
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        await RoundTrip(next, subsequent);
    }

    [Fact]
    public async Task PreviouslyDeniedClientCanConnectImmediatelyAfterRefresh()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(_other, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        using var listener = PipeServer.CreateListener(_name, PipeOptions.FirstPipeInstance, security);
        var accept = listener.WaitForConnectionAsync();
        using (var denied = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Impersonation))
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => denied.ConnectAsync(3000));

        new Config { AllowedSids = [_user.Value] }.Save(_config);
        PipeServer.RefreshAccess(listener, true, _user.Value, _config);

        using var allowed = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Impersonation);
        await allowed.ConnectAsync(5000);
        await accept.WaitAsync(TimeSpan.FromSeconds(5));
        await RoundTrip(listener, allowed);
    }

    [Fact]
    public void NonAdminCannotApplyEvenASavedUser()
    {
        using var server = Listen(first: true);
        new Config { AllowedSids = [_other.Value] }.Save(_config);
        Assert.Throws<UnauthorizedAccessException>(() => PipeServer.RefreshAccess(server, false, _other.Value, _config));
        Assert.DoesNotContain(Rules(server), r => r.IdentityReference.Equals(_other));
    }

    [Fact]
    public void ARequestCannotGrantAnUnsavedUser()
    {
        using var server = Listen(first: true);
        new Config { AllowedSids = [_user.Value] }.Save(_config);
        Assert.Throws<InvalidOperationException>(() => PipeServer.RefreshAccess(server, true, _other.Value, _config));
        Assert.DoesNotContain(Rules(server), r => r.IdentityReference.Equals(_other));
    }
}
