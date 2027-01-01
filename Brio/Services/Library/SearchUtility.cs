using System;
using System.Collections.Generic;
using System.Text;

namespace Brio.Library;


public static class SearchUtility
{
    public static string[] ToQuery(string input)
    {
        return input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    public static bool Matches(object input, string[]? query) => Matches(input.ToString(), query);

    public static bool Matches(string? input, string[]? query)
    {
        if(input == null)
            return false;

        if(query == null || query.Length == 0)
            return true;

        var name = Plain(input);
        foreach(string str in query)
        {
            // ignore 'the'
            if(str.Equals("the", StringComparison.OrdinalIgnoreCase))
                continue;

            // Numbers as numbers: 05 finds 5 too. (Only real ones: a minus in front isn't in the name anymore, so -5 never found anything.)
            bool found = str.Length > 0 && char.IsAsciiDigit(str[0]) && int.TryParse(str, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int v)
                ? name.Contains(v.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
                : name.Contains(Plain(str), StringComparison.Ordinal);
            if(!found)
                return false;
        }

        return true;
    }

    // Small letters and no symbols. Every name in a big library was worked out again for every letter you type.
    [ThreadStatic] private static Dictionary<string, string>? t_plain;
    private const int Most = 50_000;

    private static string Plain(string text)
    {
        var known = t_plain ??= new(StringComparer.Ordinal);
        if(known.TryGetValue(text, out var plain))
            return plain;
        if(known.Count >= Most)
            known.Clear();
        var made = new StringBuilder(text.Length);
        foreach(char c in text)
            if(char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) || c == '_' || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.ConnectorPunctuation)
                made.Append(char.ToLowerInvariant(c)); // (not the small letters of your own language: in Turkish I isn't i)
        return known[text] = made.ToString();
    }
}
