using System.Text.Encodings.Web;
using System.Text.Json;
using Sockseek.Cli;
using Sockseek.Core.Settings;

var jsonOptions = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
foreach (var option in ConfigManager.ConfigurationOptions)
{
    string name = option.Names[^1];
    if (!name.StartsWith("--")) continue; // Short-only CLI compatibility forms.
    string description = OptionDocumentation.For(option).Description;
    var entry = new Dictionary<string, object> { ["type"] = ConfigManager.OptionType(option), ["description"] = description };
    // Download profiles are replaced on reload. Only engine and daemon startup
    // settings need a new process, including compound setters such as --login.
    if ((option.RootType == typeof(EngineSettings) || option.RootType == typeof(DaemonSettings)) && !option.Reloadable)
        entry["restartRequired"] = true;
    if (option.DefaultProfileOnly) entry["defaultOnly"] = true;
    entries.Add(name.TrimStart('-'), JsonSerializer.Serialize(entry, jsonOptions));
}

string json = "{\n" + string.Join(",\n", entries.Select(pair => $"  {JsonSerializer.Serialize(pair.Key)}: {pair.Value}")) + "\n}\n";
const string output = "nix/settings.json";
if (args.Contains("--check"))
{
    if (File.Exists(output) && File.ReadAllText(output).ReplaceLineEndings("\n") == json) return 0;
    Console.Error.WriteLine($"Regenerate {output} with dotnet build");
    return 1;
}
if (!File.Exists(output) || File.ReadAllText(output).ReplaceLineEndings("\n") != json)
    File.WriteAllText(output, json);
return 0;
