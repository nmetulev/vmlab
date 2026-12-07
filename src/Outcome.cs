using System.Text.Json.Nodes;

namespace Vmlab;

// One result for exec, exec --admin, ui and cp, for scripts and CI ('--json') and for MCP's structuredContent. It keeps
// what the script did (exit) apart from what happened to vmlab or the VM (outcome):
//   ok             the command ran; exit is 0 (or there is no exit code, for cp)
//   script_failed  the command ran and returned a non-zero exit code
//   timeout        vmlab stopped the command after timeoutSec
//   vm_error       the command couldn't run or finish: no such VM, VM off, service not running, copy failed, ...
//   cancelled      the caller stopped it (Ctrl+C)
static class Outcome
{
    public static JsonObject From(string vm, JsonObject? r, string? error, int? timeoutSec, double seconds)
    {
        error ??= r?["ok"]?.GetValue<bool>() == true ? null : r?["error"]?.GetValue<string>() ?? "request failed";
        var exitText = r?["exit"]?.GetValue<string>();
        int? exit = int.TryParse(exitText, out var e) ? e : null;
        string outcome =
            error is "cancelled" ? "cancelled"
            : error is not null ? "vm_error"
            : exitText == "timeout" ? "timeout"
            : exitText is not null && exit is null ? "vm_error"   // the job never reported an exit code
            : exit is null or 0 ? "ok" : "script_failed";
        if (outcome == "vm_error" && error is null) error = $"the command didn't finish in the VM ({exitText})";
        if (outcome == "timeout") error = $"timed out after {timeoutSec} s";
        return new JsonObject
        {
            ["vm"] = vm, ["outcome"] = outcome, ["exit"] = exit, ["timeoutSec"] = timeoutSec, ["durationSec"] = Math.Round(seconds, 1),
            ["stdout"] = r?["stdout"]?.GetValue<string>() ?? "", ["stderr"] = r?["stderr"]?.GetValue<string>() ?? "", ["error"] = error,
        };
    }

    // The process exit code for an outcome: the script's own code, 1 for vmlab failures and timeouts, 130 when cancelled.
    public static int ExitCode(JsonObject o) => o["outcome"]!.GetValue<string>() switch
    {
        "ok" => 0,
        "script_failed" => o["exit"]!.GetValue<int>(),
        "cancelled" => 130,
        _ => 1,
    };
}
