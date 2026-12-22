using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sockseek.Server.SearchCompletions;

/// <summary>
/// How search text splits into words. The index build (fold.py in sockseek-search-index) splits names
/// the same way and indexes each word's other spellings beside it: change both together.
/// </summary>
internal static partial class SearchCompletionText
{
    // Abbreviations match their long forms and the reverse, in the query only; ranking compares them by the first.
    private static readonly Dictionary<string, string[]> Abbreviations = new[]
    {
        new[] { "vol", "volume" }, ["pt", "part"], ["st", "saint"], ["feat", "ft", "featuring"], ["vs", "versus"], ["ost", "soundtrack"],
    }.SelectMany(group => group.Select(word => (word, group))).ToDictionary(entry => entry.word, entry => entry.group);

    /// <summary>
    /// One space-separated word, folded: the words the index splits it into, the other spellings it is
    /// indexed by, and the spelling ranking compares it by.
    /// </summary>
    internal sealed record Term(string Text, List<string> Words, List<string> Spellings, string Canonical)
    {
        public static Term Of(string token)
        {
            // Most words are plain letters or digits: nothing to spell otherwise but a number.
            if (token.All(char.IsLetterOrDigit))
                return Number(token) is { } number ? new(token, [token], [number], number) : new(token, [token], [], Abbreviated(token));
            List<string> words = Split(token);
            List<string> spelled = Split(BangRegex().Replace(DollarRegex().Replace(token, "s"), "i"));
            var found = new List<string>();
            string joined = string.Concat(spelled);
            if (joined.Length > 0 && (words.Count > 1 || joined != string.Concat(words)))
                found.Add(joined);
            found.AddRange(words.Select(Number).OfType<string>());
            // Ranking compares a name of symbols alone by the symbols; the index spells them as a word.
            string? symbols = words.Count == 0 ? Symbols(token) : null;
            if (symbols is not null)
                found.Add("sym" + string.Concat(symbols.EnumerateRunes().Select(rune => rune.Value.ToString("x", CultureInfo.InvariantCulture))));
            return new(token, words, found.Distinct().Where(spelling => !words.Contains(spelling)).ToList(),
                symbols ?? string.Concat(spelled.Select(word => Number(word) ?? Abbreviated(word))));
        }

        /// <summary>Whether the index knows the term by some word: a term of only brackets or dashes it does not.</summary>
        public bool Searchable => Words.Count > 0 || Spellings.Count > 0;
    }

    /// <summary>The words typed, as terms the index can look up.</summary>
    public static List<Term> Terms(string text)
        => SpaceSeparatedRegex().Matches(Fold(text)).Select(match => Term.Of(match.Value)).Where(term => term.Searchable).ToList();

    /// <summary>The terms that name something: beside words, a name of symbols alone (÷, !!!) is a stray symbol.</summary>
    public static List<Term> Significant(List<Term> terms)
        => terms.Any(term => term.Words.Count > 0) ? terms.Where(term => term.Words.Count > 0).ToList() : terms;

    /// <summary>The words ranking compares: each term's canonical spelling, a name of symbols alone by its symbols.</summary>
    public static List<string> Words(List<Term> terms) => terms.Select(term => term.Canonical).ToList();

    /// <summary>Whether a canonical word is a name of symbols alone.</summary>
    public static bool IsSymbols(string word) => !char.IsLetterOrDigit(word, 0);

    /// <summary>The words with spellings and spacing aside, and stray symbols beside words, for comparing whole titles.</summary>
    public static string Key(List<string> words)
        => string.Concat(words.Any(word => !IsSymbols(word)) ? words.Where(word => !IsSymbols(word)) : words);

    public static string Key(List<Term> terms) => Key(Words(terms));

    public static string Key(string text) => Key(Terms(text));

    /// <summary>Every word a name can be typed as: its words, their other spellings and canonical forms.</summary>
    public static HashSet<string> Forms(List<Term> terms)
        => [.. terms.SelectMany(term => term.Words.Concat(term.Spellings).Append(term.Canonical))];

    public static HashSet<string> Forms(string text) => Forms(Terms(text));

    /// <summary>The text the index build writes for a name: its folded words and their other spellings.</summary>
    public static string IndexText(string text)
    {
        string folded = Fold(text);
        return string.Join(' ', SpaceSeparatedRegex().Matches(folded).SelectMany(match => Term.Of(match.Value).Spellings).Prepend(folded));
    }

    /// <summary>
    /// An FTS5 query for the fields' terms: each term as typed or by another spelling, and the last
    /// of each field as a prefix once it has two letters. Two adjacent terms may also be one word:
    /// "never mind" finds Nevermind.
    /// </summary>
    public static string MatchExpression(List<List<Term>> fields) => string.Join(" AND ", fields.Select(terms =>
    {
        var choices = new List<List<Term>> { terms };
        for (int index = 0; index + 1 < terms.Count && terms.Count <= 6; index++)
        {
            if (terms[index].Words.Count > 0 && terms[index + 1].Words.Count > 0)
                choices.Add([.. terms[..index], Term.Of(terms[index].Text + terms[index + 1].Text), .. terms[(index + 2)..]]);
        }
        return Any(choices.Select(choice => All(choice.Select((term, index) => Expression(term, index == choice.Count - 1)))));
    }));

    private static string Expression(Term term, bool last)
    {
        var choices = new List<string>();
        // An abbreviation's other forms match whole: as prefixes, a last word's would match far more ("part" particle).
        // A number spells only its own word: beatbox-002 is beatbox and 2, not 2 alone.
        if (term.Words.Count > 0)
            choices.Add(All(term.Words.Select((word, index) => Any(
                (Abbreviations.TryGetValue(word, out string[]? group) ? group : [word]).Select(spelling => Quote(spelling, last && index == term.Words.Count - 1 && spelling == word))
                .Concat(Number(word) is { } number ? [Quote(number, last && index == term.Words.Count - 1)] : [])))));
        HashSet<string> numbers = [.. term.Words.Select(Number).OfType<string>()];
        choices.AddRange(term.Spellings.Where(spelling => !numbers.Contains(spelling)).Select(spelling => Quote(spelling, last)));
        return Any(choices);
    }

    private static string Quote(string word, bool prefix) => prefix && word.Length >= 2 ? $"\"{word}\"*" : $"\"{word}\"";

    private static string All(IEnumerable<string> parts) => Join(parts, " AND ");

    private static string Any(IEnumerable<string> parts) => Join(parts, " OR ");

    private static string Join(IEnumerable<string> parts, string separator)
        => parts.ToList() is var list && list is [string only] ? only : $"({string.Join(separator, list)})";

    private static string Abbreviated(string word) => Abbreviations.TryGetValue(word, out string[]? group) ? group[0] : word;

    /// <summary>A number's plain spelling, when the word spells one otherwise: 04 as 4, a roman numeral from II to XXXIX as digits.</summary>
    private static string? Number(string word)
    {
        if (word is ['0', _, ..] && word.All(char.IsAsciiDigit))
            return word.TrimStart('0') is { Length: > 0 } digits ? digits : "0";
        if (word.Length < 2 || !word.All(letter => letter is 'i' or 'v' or 'x') || !RomanRegex().IsMatch(word))
            return null;
        static int Value(char letter) => letter switch { 'i' => 1, 'v' => 5, _ => 10 };
        return word.Select((letter, index) => index + 1 < word.Length && Value(letter) < Value(word[index + 1]) ? -Value(letter) : Value(letter))
            .Sum().ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>A name of symbols alone, such as !!! or +/-; brackets and quotes around it are not part of it.</summary>
    private static string? Symbols(string token)
    {
        static bool Names(Rune rune) => rune.IsBmp && "!?#%*@".Contains((char)rune.Value) || Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol;
        static bool Encloses(Rune rune) => rune.Value is '\'' or '"' || Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation;
        return token.EnumerateRunes().Any(Names) ? string.Concat(token.EnumerateRunes().Where(rune => !Encloses(rune))) : null;
    }

    /// <summary>The index build's normalization: lower case, no marks, ligatures spelled out, final sigma as sigma, '&amp;' as 'and'.</summary>
    public static string Fold(string text)
    {
        var folded = new StringBuilder(text.Length);
        // Lower case after decomposing, so İ folds to i.
        foreach (char ch in text.Normalize(NormalizationForm.FormKD).ToLowerInvariant())
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            folded.Append(ch switch
            {
                'æ' => "ae", 'œ' => "oe", 'ø' => "o", 'ß' => "ss", 'đ' or 'ð' => "d", 'þ' => "th", 'ł' => "l", 'ı' => "i", 'ς' => "σ",
                '&' => " and ",
                _ => ch.ToString(),
            });
        }
        return folded.ToString();
    }

    private static List<string> Split(string text) => WordRegex().Matches(text).Select(match => match.Value).ToList();

    // The index splits names at underscores too, and refuses a word it would split.
    [GeneratedRegex(@"[\w-[\p{Pc}]]+")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"\S+")]
    private static partial Regex SpaceSeparatedRegex();

    // Symbols standing in for letters, as in Ke$ha, P!nk or $uicideboy$: $ beside a letter, ! between letters.
    [GeneratedRegex(@"(?<=\p{L})\$|\$(?=\p{L})")]
    private static partial Regex DollarRegex();

    [GeneratedRegex(@"(?<=\p{L})!(?=\p{L})")]
    private static partial Regex BangRegex();

    [GeneratedRegex("^x{0,3}(?:ix|iv|v?i{0,3})$")]
    private static partial Regex RomanRegex();
}
