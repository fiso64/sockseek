using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Sockseek.Api;
using Sockseek.Core.Settings;

namespace Sockseek.Server;

/// The wire DTOs stay independent of Core. Runtime application, validation and
/// differences use the same settings metadata as CLI/config/profile binding.
public static class DownloadSettingsPatchDtoMapper
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        IncludeFields = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static IReadOnlySet<string> ExplicitFields(DownloadSettingsPatchDto? patch)
        => ToCore(patch).ExplicitFields;

    public static SettingsPatch ToCore(DownloadSettingsPatchDto? patch)
        => Read(patch, typeof(DownloadSettings));

    public static void ApplyTo(DownloadSettings settings, DownloadSettingsPatchDto? patch)
        => ToCore(patch).ApplyTo(settings);

    public static void ApplyTo(SearchSettings settings, SearchSettingsPatchDto? patch)
        => Read(patch, typeof(SearchSettings)).ApplyTo(settings);

    public static DownloadSettingsPatchDto? FromDifference(DownloadSettings before, DownloadSettings after)
        => FromCore(SettingsPatch.Difference(before, after));

    public static DownloadSettingsPatchDto? Combine(DownloadSettingsPatchDto? first, DownloadSettingsPatchDto? second)
    {
        SettingsPatch a = ToCore(first), b = ToCore(second);
        return first == null ? second : second == null ? first
            : FromCore(new SettingsPatch([.. a.Operations, .. b.Operations]));
    }

    /// <summary>The changes of a patch that match. Stored ones are not checked again, so that they can always be read.</summary>
    public static DownloadSettingsPatchDto? Where(DownloadSettingsPatchDto? patch, Func<SettingChange, bool> matches)
    {
        var changes = ToCore(patch).Operations;
        SettingChange[] matching = [.. changes.Where(matches)];
        return matching.Length == changes.Count ? patch : ToDto(new SettingsPatch(matching));
    }

    private static SettingsPatch Read(object? patch, Type root)
    {
        if (patch == null) return SettingsPatch.Empty;
        var operations = new List<SettingChange>();
        var leaves = SettingsSchema.For(root).Leaves;
        void Visit(JsonElement group, string prefix)
        {
            foreach (var property in group.EnumerateObject()) // An omitted DTO field inherits.
            {
                var value = property.Value;
                string member = char.ToUpperInvariant(property.Name[0]) + property.Name[1..];
                if (member.StartsWith("Clear", StringComparison.Ordinal))
                {
                    if (!value.GetBoolean()) continue;
                    string cleared = member[5..];
                    if (group.TryGetProperty(char.ToLowerInvariant(cleared[0]) + cleared[1..], out _))
                        throw new ArgumentException($"Cannot set and clear {prefix}{cleared} in one settings patch.");
                    operations.Add(new(prefix + cleared, null));
                    continue;
                }
                string path = prefix + member;
                if (root == typeof(DownloadSettings) && path == "RunMode")
                    operations.Add(new("PrintOption", Element(value.Deserialize<JobRunMode>(Json).ToCore())));
                else if (root == typeof(DownloadSettings) && path == "Extraction.InputType")
                    operations.Add(new(path, Element(value.Deserialize<ServerInputType>(Json).ToCore())));
                else if (leaves.TryGetValue(path, out var leaf))
                {
                    if (value.ValueKind == JsonValueKind.Object && typeof(IEnumerable).IsAssignableFrom(leaf.ValueType)
                        && leaf.ValueType != typeof(string))
                    {
                        if (value.TryGetProperty("replace", out var replace))
                            operations.Add(new(path, replace));
                        if (value.TryGetProperty("append", out var append))
                            operations.Add(new(path, append, path.EndsWith(".RequiredTrackTitles", StringComparison.Ordinal)
                                ? SettingOperation.AppendDistinct : SettingOperation.Append));
                    }
                    else operations.Add(new(path, value));
                }
                else if (value.ValueKind == JsonValueKind.Object) Visit(value, path + ".");
                else throw new ArgumentException($"Unknown setting '{path}'.");
            }
        }
        Visit(JsonSerializer.SerializeToElement(patch, patch.GetType(), Json), "");
        return new(operations);
    }

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);

    public static DownloadSettingsPatchDto? FromCore(SettingsPatch? patch)
    {
        patch?.Validate<DownloadSettings>();
        return ToDto(patch);
    }

    private static DownloadSettingsPatchDto? ToDto(SettingsPatch? patch)
    {
        if (patch?.HasOperations != true) return null;
        var document = new JsonObject();
        var leaves = SettingsSchema.For(typeof(DownloadSettings)).Leaves;
        IEnumerable<SettingChange> ExpandGroups()
        {
            foreach (var change in patch.Operations)
            {
                if (leaves.ContainsKey(change.Path))
                {
                    yield return change;
                    continue;
                }
                // Core permits replacing a whole settings group. The wire patch
                // must express every leaf, including explicit null resets.
                var settings = new DownloadSettings();
                new SettingsPatch([change]).ApplyTo(settings);
                foreach (var leaf in leaves.Values.Where(leaf => leaf.Path.StartsWith(change.Path + ".", StringComparison.Ordinal)))
                    yield return new(leaf.Path, leaf.Get(settings));
            }
        }
        foreach (var change in ExpandGroups())
        {
            string[] parts = change.Path.Split('.');
            var parent = document;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                string key = char.ToLowerInvariant(parts[i][0]) + parts[i][1..];
                if (parent[key] is not JsonObject child) parent[key] = child = new();
                parent = child;
            }
            string member = parts[^1];
            string name = char.ToLowerInvariant(member[0]) + member[1..];
            JsonNode? node = JsonSerializer.SerializeToNode(change.Value, Json);
            bool collection = leaves.TryGetValue(change.Path, out var leaf)
                && typeof(IEnumerable).IsAssignableFrom(leaf.ValueType) && leaf.ValueType != typeof(string);
            if (change.Value == null)
            {
                parent.Remove(name);
                parent["clear" + member] = true;
            }
            else if (collection)
            {
                if (change.Operation == SettingOperation.Set) parent[name] = new JsonObject { ["replace"] = node };
                else
                {
                    if (parent[name] is not JsonObject edits) parent[name] = edits = new();
                    string key = edits["replace"] != null ? "replace" : "append";
                    if (edits[key] is not JsonArray target) edits[key] = target = new();
                    foreach (var item in (JsonArray)node!)
                        if (change.Operation != SettingOperation.AppendDistinct
                            || !target.Any(existing => JsonNode.DeepEquals(existing, item)))
                            target.Add(item?.DeepClone());
                }
            }
            else
            {
                parent.Remove("clear" + member);
                parent[name] = node;
            }
        }
        Translate(document, "printOption", "runMode", node => node.Deserialize<Sockseek.Core.PrintOption>(Json).ToRunMode());
        Translate(document["extraction"], "inputType", "inputType", node => node.Deserialize<Sockseek.Core.InputType?>(Json).ToServer());
        return document.Deserialize<DownloadSettingsPatchDto>(Json);
    }

    // The wire carries the run mode; Core keeps the CLI's print format, which implies it.
    // Input types are spelled differently: "SoulseekLink" on the wire, "soulseek-link" in Core.
    private static void Translate<T>(JsonNode? group, string from, string to, Func<JsonNode, T> convert)
    {
        if (group is JsonObject settings && settings.Remove(from, out JsonNode? value) && value != null)
            settings[to] = JsonSerializer.SerializeToNode(convert(value), Json);
    }
}
