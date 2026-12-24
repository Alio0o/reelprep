using System.Text.RegularExpressions;

namespace ReelPrep.Core.Media;

/// <summary>A track's language as ReelPrep judged it, and why.</summary>
public sealed record LanguageMatch(string Code, string Label, string Why)
{
    public bool Known => Code != "und";

    /// <summary>The code can be written to a track. False for a tag ReelPrep doesn't recognise: that one is left as it is.</summary>
    public bool Writable { get; init; } = true;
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
        // Below, only whole names count as words: "may", "mal", "fil" or "est" in a track name is rarely a language.
        ("mal", "Malayalam", ["mal", "ml"], ["malayalam"]),
        ("kan", "Kannada", ["kan", "kn"], ["kannada"]),
        ("mar", "Marathi", ["mar", "mr"], ["marathi"]),
        ("guj", "Gujarati", ["guj", "gu"], ["gujarati"]),
        ("pan", "Punjabi", ["pan", "pa"], ["punjabi", "panjabi"]),
        ("may", "Malay", ["may", "msa", "ms"], ["malay", "melayu"]),
        ("fil", "Filipino", ["fil"], ["filipino"]),
        ("rum", "Romanian", ["rum", "ron", "ro"], ["romanian"]),
        ("bul", "Bulgarian", ["bul", "bg"], ["bulgarian"]),
        ("hrv", "Croatian", ["hrv", "hr"], ["croatian"]),
        ("srp", "Serbian", ["srp", "sr"], ["serbian"]),
        ("slo", "Slovak", ["slo", "slk", "sk"], ["slovak"]),
        ("slv", "Slovenian", ["slv", "sl"], ["slovenian"]),
        ("cat", "Catalan", ["cat", "ca"], ["catalan"]),
        ("ice", "Icelandic", ["ice", "isl", "is"], ["icelandic"]),
        ("est", "Estonian", ["est", "et"], ["estonian"]),
        ("lav", "Latvian", ["lav", "lv"], ["latvian"]),
        ("lit", "Lithuanian", ["lit", "lt"], ["lithuanian"]),
    ];

    /// <summary>Every other language with a Matroska code, by any of its codes ("eu", "eus", "baq"). So "ms" is never
    /// written as it is and read back as "may".</summary>
    private static readonly Dictionary<string, (string Code, string Label)> Others = LoadOthers();

    private static Dictionary<string, (string, string)> LoadOthers()
    {
        using var stream = typeof(Language).Assembly.GetManifestResourceStream("languages.txt")!;
        using var reader = new StreamReader(stream);
        var all = new Dictionary<string, (string, string)>();
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('#') || line.Split('|') is not [var code, var code3, var code2, var name]) continue;
            foreach (var c in new[] { code, code3, code2 })
                if (c.Length > 0) all.TryAdd(c, (code, name));
        }
        return all;
    }

    public static LanguageMatch Identify(Track t)
    {
        LanguageMatch? unlisted = null;
        foreach (var tag in new[] { t.LanguageIetf, t.Language })
        {
            if (string.IsNullOrWhiteSpace(tag)) continue;
            var primary = tag.Split('-', '_')[0].Trim().ToLowerInvariant();
            if (primary is "und" or "mul" or "zxx" or "mis" or "") continue;
            foreach (var k in Known)
                if (k.Codes.Contains(primary)) return new LanguageMatch(k.Code, k.Label, $"language tag “{tag}”");
            if (Others.TryGetValue(primary, out var other)) return new LanguageMatch(other.Code, other.Label, $"language tag “{tag}”");
            // Such as "cmn" (Mandarin): the track's other tag may say "chi".
            unlisted ??= new LanguageMatch(primary, primary, $"language tag “{tag}”") { Writable = false };
        }
        if (unlisted != null) return unlisted;
        if (!string.IsNullOrWhiteSpace(t.Name))
        {
            var words = Words().Matches(t.Name.ToLowerInvariant()).Select(m => m.Value).ToHashSet();
            foreach (var k in Known)
                if (k.Words.Any(words.Contains)) return new LanguageMatch(k.Code, k.Label, $"no language tag; the track name “{t.Name}” says {k.Label}");
        }
        return new LanguageMatch("und", "Unknown", "no language tag, and the name doesn't say");
    }

    /// <summary>The language a word in a file name stands for ("en", "eng", "English"), or null.</summary>
    public static string? FromToken(string word)
    {
        foreach (var k in Known)
            if (k.Codes.Contains(word) || k.Words.Contains(word)) return k.Code;
        return null;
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

    public static string Label(string code) => Known.FirstOrDefault(k => k.Code == code || k.Codes.Contains(code)).Label
        ?? (Others.TryGetValue(code, out var other) ? other.Label : code);

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Words();
}
