using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Sockseek.Core.Services;

public enum NameFormatValueKind
{
    Component,
    Path,
    Raw,
}

public readonly record struct NameFormatVariableValue(string Value, NameFormatValueKind Kind);

public enum NameFormatVariableApplicability
{
    Shared,
    Music,
}

public enum NameFormatEvaluationPhase
{
    Placement,
    Completion,
    MusicFinalization,
    OnComplete,
}

public sealed record NameFormatVariableDescriptor(
    string Name,
    NameFormatVariableApplicability Applicability,
    NameFormatEvaluationPhase Phase);

public interface INameFormatVariableProvider
{
    IReadOnlyCollection<string> SupportedVariables { get; }
    IReadOnlyCollection<NameFormatVariableDescriptor> VariableDescriptors { get; }
    bool TryResolve(string name, out NameFormatVariableValue value);
}

public sealed class UnsupportedNameFormatVariableException(string variable)
    : ArgumentException($"Name-format variable '{{{variable}}}' is not supported for this download type.")
{
    public string Variable { get; } = variable;
}

/// <summary>Shared conditional/fallback name-format grammar.</summary>
public static partial class NameFormatRenderer
{
    // A token is a variable name, or literal text written in parentheses.
    private sealed record Token(string Text, bool IsLiteral);

    // Names are what must all be non-empty for the option to be chosen.
    private sealed record Option(string[] Names, Token[] Tokens);

    // Literal format text, or a {..} group whose first usable option is rendered.
    private sealed record Part(string? Literal, Option[]? Options);

    private sealed record ParsedFormat(Part[] Parts, string[] VariableNames);

    // Every placed file renders its format, so each format is parsed once.
    private static readonly ConcurrentDictionary<string, ParsedFormat> parsed = new(StringComparer.Ordinal);

    private static ParsedFormat Parse(string format)
    {
        // Formats typed while editing settings are validated too; keep only a recent few.
        if (parsed.Count >= 256 && !parsed.ContainsKey(format))
            parsed.Clear();
        return parsed.GetOrAdd(format, static format =>
        {
            var parts = new List<Part>();
            int position = 0;
            foreach (Match match in VariableRegex().Matches(format))
            {
                string group = match.Groups[1].Value;
                // "{{name}" keeps its first brace as text.
                string literal = format[position..match.Index] + (group.StartsWith("{{", StringComparison.Ordinal) ? "{" : "");
                if (literal.Length > 0) parts.Add(new(literal, null));
                parts.Add(new(null, group[1..^1].Split('|').Select(option => new Option(
                    ParenRegex().Split(option).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray(),
                    ConditionalChoiceRegex().Matches(option)
                        .Select(token => token.Value.StartsWith('(') && token.Value.EndsWith(')')
                            ? new Token(token.Value[1..^1], IsLiteral: true)
                            : new Token(token.Value, IsLiteral: false))
                        .ToArray())).ToArray()));
                position = match.Index + match.Length;
            }
            if (position < format.Length) parts.Add(new(format[position..], null));
            return new(parts.ToArray(),
                parts.Where(part => part.Options != null).SelectMany(part => part.Options!).SelectMany(option => option.Names).ToArray());
        });
    }

    public static void ValidateVariables(
        string format,
        IReadOnlyCollection<string> supportedVariables)
    {
        ArgumentNullException.ThrowIfNull(supportedVariables);
        var supported = supportedVariables.ToHashSet(StringComparer.Ordinal);
        if (VariableNames(format).FirstOrDefault(name => !supported.Contains(name)) is { } unsupported)
            throw new UnsupportedNameFormatVariableException(unsupported);
    }

    /// <summary>Every variable the format names, in any of its fallback options.</summary>
    public static IReadOnlyList<string> VariableNames(string format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return Parse(format).VariableNames;
    }

    public static string Render(
        string format,
        string invalidReplacement,
        INameFormatVariableProvider provider,
        bool rejectUnsupportedVariables)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(invalidReplacement);
        ArgumentNullException.ThrowIfNull(provider);

        var parts = Parse(format).Parts;
        if (parts.All(part => part.Options == null))
            return format;

        var rendered = new StringBuilder(format.Length * 2);
        foreach (var part in parts)
        {
            if (part.Options is not { } options)
            {
                rendered.Append(part.Literal);
                continue;
            }

            // A lone option is used whatever its values are.
            var chosen = options.Length == 1 ? options[0] : options.FirstOrDefault(option => option.Names.All(name =>
                TryClean(name, invalidReplacement, provider, rejectUnsupportedVariables: false, out string value)
                && value.Length > 0)) ?? options[^1];
            foreach (var token in chosen.Tokens)
            {
                if (token.IsLiteral)
                {
                    rendered.Append(token.Text.ReplaceInvalidChars(invalidReplacement, removeSlash: false));
                    continue;
                }
                TryClean(token.Text, invalidReplacement, provider, rejectUnsupportedVariables, out string value);
                rendered.Append(value);
            }
        }

        char separator = Path.DirectorySeparatorChar;
        var components = rendered.Replace('/', separator).Replace('\\', separator).ToString()
            .Split(separator, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(separator, components.Select(component =>
            component.ReplaceInvalidChars(invalidReplacement).Trim(' ', '.')));
    }

    private static bool TryClean(
        string name,
        string replacement,
        INameFormatVariableProvider provider,
        bool rejectUnsupportedVariables,
        out string result)
    {
        if (!provider.TryResolve(name, out var value))
        {
            if (rejectUnsupportedVariables)
                throw new UnsupportedNameFormatVariableException(name);
            result = name.ReplaceInvalidChars(replacement);
            return false;
        }

        result = value.Kind switch
        {
            NameFormatValueKind.Raw => value.Value,
            NameFormatValueKind.Path => value.Value.CleanPath(replacement),
            _ => value.Value.ReplaceInvalidChars(replacement),
        };
        return true;
    }

    [GeneratedRegex(@"(\{(?:\{??[^\{]*?\}))")]
    private static partial Regex VariableRegex();

    [GeneratedRegex(@"\([^\)]*\)")]
    private static partial Regex ParenRegex();

    [GeneratedRegex(@"\([^()]*\)|[^()]+")]
    private static partial Regex ConditionalChoiceRegex();
}
