namespace ReelPrep.Core;

/// <summary>Sorts names the way people read them: "Season 2" before "Season 10", and a folder's own files together.</summary>
public sealed class NaturalOrder : IComparer<string>
{
    public static readonly NaturalOrder Cmp = new();

    public int Compare(string? a, string? b)
    {
        a ??= "";
        b ??= "";
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                var x = Number(a, ref i);
                var y = Number(b, ref j);
                int n = x.Length != y.Length ? x.Length.CompareTo(y.Length) : x.SequenceCompareTo(y);
                if (n != 0) return n;
                continue;
            }
            char c = Fold(a[i++]), d = Fold(b[j++]);
            if (c != d) return c.CompareTo(d);
        }
        int rest = (a.Length - i).CompareTo(b.Length - j);
        return rest != 0 ? rest : string.CompareOrdinal(a, b); // "01" and "1": any fixed order will do
    }

    // A path's separator comes before everything else, so "Season 1\…" isn't split up by "Season 1 Extras\…".
    private static char Fold(char c) => c is '\\' or '/' ? '\0' : char.ToUpperInvariant(c);

    /// <summary>The digits from <paramref name="i"/> on, without leading zeros.</summary>
    private static ReadOnlySpan<char> Number(string s, ref int i)
    {
        while (i < s.Length && s[i] == '0') i++;
        int start = i;
        while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
        return s.AsSpan(start, i - start);
    }
}
