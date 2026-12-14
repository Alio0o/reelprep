using System.Text.RegularExpressions;

namespace ReelPrep.Core.Media;

/// <summary>A track's language as ReelPrep judged it, and why.</summary>
public sealed record LanguageMatch(string Code, string Label, string Why)
{
    public bool Known => Code != "und";
}

/// <summary>
/// Decides a track's language. The file's language tag wins ("eng", "en", "en-US"). Only when the tag is missing or
/// "und" is the track name looked at, and then only for whole words ("English", "Eng"): the old scripts matched
/// letters anywhere, so "Bengali" counted as English and "Paramount" as Arabic.
/// </summary>
public static partial class Language
{
    private static readonly (string Code, string Label, string[] Codes, string[] Words)[] Known =
    [
        ("eng", "English", ["eng", "en"], ["english", "eng"]),
        ("jpn", "Japanese", ["jpn", "ja"], ["japanese", "jpn"]),
        ("fre", "French", ["fre", "fra", "fr"], ["french", "français", "francais", "fre", "fra"]),
        ("ger", "German", ["ger", "deu", "de"], ["german", "deutsch", "ger", "deu"]),
        ("spa", "Spanish", ["spa", "es"], ["spanish", "español", "espanol", "castellano", "spa"]),
        ("ita", "Italian", ["ita", "it"], ["italian", "italiano", "ita"]),
        ("por", "Portuguese", ["por", "pt"], ["portuguese", "português", "portugues", "por"]),
        ("rus", "Russian", ["rus", "ru"], ["russian", "rus"]),
        ("ara", "Arabic", ["ara", "ar"], ["arabic", "ara"]),
        ("chi", "Chinese", ["chi", "zho", "zh"], ["chinese", "mandarin", "cantonese", "chi", "zho"]),
        ("kor", "Korean", ["kor", "ko"], ["korean", "kor"]),
        ("hin", "Hindi", ["hin", "hi"], ["hindi", "hin"]),
        ("ben", "Bengali", ["ben", "bn"], ["bengali", "bangla", "ben"]),
        ("dut", "Dutch", ["dut", "nld", "nl"], ["dutch", "nederlands", "dut", "nld"]),
        ("swe", "Swedish", ["swe", "sv"], ["swedish", "svenska", "swe"]),
        ("nor", "Norwegian", ["nor", "nob", "nno", "no", "nb", "nn"], ["norwegian", "norsk", "nor"]),
        ("dan", "Danish", ["dan", "da"], ["danish", "dansk", "dan"]),
        ("fin", "Finnish", ["fin", "fi"], ["finnish", "suomi", "fin"]),
        ("pol", "Polish", ["pol", "pl"], ["polish", "polski", "pol"]),
        ("tur", "Turkish", ["tur", "tr"], ["turkish", "türkçe", "tur"]),
        ("heb", "Hebrew", ["heb", "he"], ["hebrew", "heb"]),
        ("tha", "Thai", ["tha", "th"], ["thai", "tha"]),
        ("vie", "Vietnamese", ["vie", "vi"], ["vietnamese", "vie"]),
        ("ind", "Indonesian", ["ind", "id"], ["indonesian", "ind"]),
        ("gre", "Greek", ["gre", "ell", "el"], ["greek", "gre", "ell"]),
        ("cze", "Czech", ["cze", "ces", "cs"], ["czech", "cze", "ces"]),
        ("hun", "Hungarian", ["hun", "hu"], ["hungarian", "hun"]),
        ("ukr", "Ukrainian", ["ukr", "uk"], ["ukrainian", "ukr"]),
        ("urd", "Urdu", ["urd", "ur"], ["urdu", "urd"]),
        ("per", "Persian", ["per", "fas", "fa"], ["persian", "farsi", "per", "fas"]),
        ("tam", "Tamil", ["tam", "ta"], ["tamil", "tam"]),
        ("tel", "Telugu", ["tel", "te"], ["telugu", "tel"]),
    ];

    public static LanguageMatch Identify(Track t)
    {
        foreach (var tag in new[] { t.LanguageIetf, t.Language })
        {
            if (string.IsNullOrWhiteSpace(tag)) continue;
            var primary = tag.Split('-', '_')[0].Trim().ToLowerInvariant();
            if (primary is "und" or "mul" or "zxx" or "mis" or "") continue;
            foreach (var k in Known)
                if (k.Codes.Contains(primary)) return new LanguageMatch(k.Code, k.Label, $"language tag “{tag}”");
            return new LanguageMatch(primary, primary, $"language tag “{tag}”");
        }
        if (!string.IsNullOrWhiteSpace(t.Name))
        {
            var words = Words().Matches(t.Name.ToLowerInvariant()).Select(m => m.Value).ToHashSet();
            foreach (var k in Known)
                if (k.Words.Any(words.Contains)) return new LanguageMatch(k.Code, k.Label, $"no language tag; the track name “{t.Name}” says {k.Label}");
        }
        return new LanguageMatch("und", "Unknown", "no language tag, and the name doesn't say");
    }

    public static bool Is(Track t, string code) => Identify(t).Code == code;

    /// <summary>The languages ReelPrep knows by name, English first and then A to Z: what can be picked to keep.</summary>
    public static IReadOnlyList<(string Code, string Label)> Choices { get; } =
        Known.Select(k => (k.Code, k.Label)).OrderBy(k => k.Code != "eng").ThenBy(k => k.Label, StringComparer.Ordinal).ToList();

    /// <summary>"English", "English or Hindi", "English, Hindi or Tamil".</summary>
    public static string Labels(IEnumerable<string> codes)
    {
        var l = codes.Select(Label).Distinct().ToList();
        return l.Count <= 1 ? l.FirstOrDefault() ?? "" : string.Join(", ", l.Take(l.Count - 1)) + " or " + l[^1];
    }

    public static string Label(string code) => Known.FirstOrDefault(k => k.Code == code || k.Codes.Contains(code)).Label ?? code;

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Words();
}
