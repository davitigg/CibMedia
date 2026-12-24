using System.Globalization;
using System.Text.RegularExpressions;

namespace CibMedia.Playback.Providers.BingeApi;

// The key exists only as a sum of string-table lookups: f(m.D)+f(0x159)+...+'29'. Each index is off
// by the decoder's offset and by the rotation the bundle applies at load, which together are one
// shift shared by every lookup. So each shift is tried, and the one that spells a key is it.
internal static partial class BingeApiKey
{
    public static string? Read(string bundle)
    {
        var table = ObfuscatedBundle.ReadTable(bundle);
        if (table.Count is 0) return null;

        var maps = IndexMapRegex().Matches(bundle);

        foreach (Match sum in SumRegex().Matches(bundle))
        {
            var terms = ReadTerms(sum, maps);
            if (terms is null) continue;

            for (var shift = 0; shift < table.Count; shift++)
            {
                var value = string.Concat(terms.Select(term =>
                    term.Literal ?? table[(term.Index + shift) % table.Count]));

                if (KeyRegex().IsMatch(value)) return value;
            }
        }

        return null;
    }

    // Null when a term cannot be read, or when none is a lookup and there is nothing to shift.
    private static List<(string? Literal, int Index)>? ReadTerms(Match sum, MatchCollection maps)
    {
        var terms = new List<(string? Literal, int Index)>();

        foreach (Match term in TermRegex().Matches(sum.Value))
        {
            if (term.Groups["literal"].Success)
            {
                terms.Add((ObfuscatedBundle.Unescape(term.Groups["literal"].Value), 0));
                continue;
            }

            var index = term.Groups["number"].Success
                ? ReadNumber(term.Groups["number"].Value)
                : ReadIndex(term.Groups["map"].Value, term.Groups["name"].Value, sum.Index, maps);
            if (index is null) return null;

            terms.Add((null, index.Value));
        }

        return terms.Any(term => term.Literal is null) ? terms : null;
    }

    // Minified names repeat across scopes, so the nearest map above the sum is the one it means.
    private static int? ReadIndex(string map, string name, int before, MatchCollection maps)
    {
        for (var position = maps.Count - 1; position >= 0; position--)
        {
            var candidate = maps[position];
            if (candidate.Index > before || candidate.Groups["map"].Value != map) continue;

            var names = candidate.Groups["name"].Captures;
            for (var entry = 0; entry < names.Count; entry++)
                if (names[entry].Value == name)
                    return ReadNumber(candidate.Groups["number"].Captures[entry].Value);
        }

        return null;
    }

    private static int? ReadNumber(string text)
    {
        var parsed = text.StartsWith("0x", StringComparison.Ordinal)
            ? int.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number)
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);

        return parsed && number is >= 0 and <= ushort.MaxValue ? number : null;
    }

    private const string Term =
        @"(?:[\w$]+\((?:(?<number>0x[0-9a-f]+|\d+)|(?<map>[\w$]+)\.(?<name>[\w$]+))\)|'(?<literal>(?:\\.|[^'\\])*)')";

    [GeneratedRegex(Term)]
    private static partial Regex TermRegex();

    [GeneratedRegex(Term + @"(?:\+" + Term + ")*")]
    private static partial Regex SumRegex();

    [GeneratedRegex(@"(?<map>[\w$]+)=\{(?:(?<name>[\w$]+):(?<number>0x[0-9a-f]+|\d+),?)+\}")]
    private static partial Regex IndexMapRegex();

    [GeneratedRegex(@"\A[0-9a-f]{32}\z")]
    private static partial Regex KeyRegex();
}
