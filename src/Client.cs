using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace Vmlab;

// Talks to the vmlab service over the local named pipe. The service runs file copies as the calling user (impersonation),
// so the client asks for impersonation-level access.
static class Client
{
    public const string PipeName = "vmlab";

    public static async Task<JsonObject> Call(JsonObject req, int timeoutSec = 900)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        try { await pipe.ConnectAsync(3000); }
        catch (TimeoutException) { throw new InvalidOperationException("the vmlab service isn't running. Run 'vmlab setup --image <file>' as admin first."); }
        catch (UnauthorizedAccessException) { throw new InvalidOperationException("you aren't allowed to use vmlab on this PC. An admin can run 'vmlab setup --user <you>'."); }

        await pipe.WriteAsync(Encoding.UTF8.GetBytes(req.ToJsonString() + "\n"));
        await pipe.FlushAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        using var reader = new StreamReader(pipe, Encoding.UTF8);
        var line = await reader.ReadLineAsync(cts.Token) ?? throw new InvalidOperationException("the vmlab service closed the connection");
        return JsonNode.Parse(line)!.AsObject();
    }

    public static JsonObject Check(JsonObject r)
    {
        if (r["ok"]?.GetValue<bool>() != true) throw new InvalidOperationException(r["error"]?.GetValue<string>() ?? "request failed");
        return r;
    }
}
