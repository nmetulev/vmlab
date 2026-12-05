using System.Text.Json.Nodes;

namespace Vmlab;

static class Paths
{
    public static readonly string Program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "vmlab");
    public static readonly string Scripts = Path.Combine(Program, "scripts");
    public static readonly string Exe = Path.Combine(Program, "vmlab.exe");
    public static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "vmlab");
    public static readonly string Image = Path.Combine(Data, "images", "master.vhdx");
    public static readonly string ConfigFile = Path.Combine(Data, "config.json");
}

// C:\ProgramData\vmlab\config.json (SYSTEM and Administrators only): who may use vmlab, the VM account password, and
// when the base image expires if it is Microsoft's Windows evaluation (yyyy-MM-dd).
sealed class Config
{
    public List<string> AllowedSids { get; set; } = [];
    public string Password { get; set; } = "";
    public string? EvalExpires { get; set; }

    public static Config Load()
    {
        if (!File.Exists(Paths.ConfigFile)) return new Config();
        var j = JsonNode.Parse(File.ReadAllText(Paths.ConfigFile))!;
        return new Config
        {
            AllowedSids = j["allowedSids"]?.AsArray().Select(x => x!.GetValue<string>()).ToList() ?? [],
            Password = j["password"]?.GetValue<string>() ?? "",
            EvalExpires = j["evalExpires"]?.GetValue<string>(),
        };
    }

    public void Save() => File.WriteAllText(Paths.ConfigFile, new JsonObject
    {
        ["allowedSids"] = new JsonArray(AllowedSids.Select(s => (JsonNode)s).ToArray()),
        ["password"] = Password,
        ["evalExpires"] = EvalExpires,
    }.ToJsonString(new() { WriteIndented = true }));
}
