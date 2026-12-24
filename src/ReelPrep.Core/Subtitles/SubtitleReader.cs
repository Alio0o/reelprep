using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReelPrep.Core.Scan;

namespace ReelPrep.Core.Subtitles;

/// <summary>What is inside a subtitle file.</summary>
/// <param name="Lines">Lines of dialogue (cues). 0: not a text subtitle, or empty.</param>
/// <param name="Languages">What the text itself looks like ("eng"; more than one when they can't be told apart). Empty: no clear answer.</param>
/// <param name="Unicode">UTF-8, or UTF-16 with a mark; otherwise an older encoding.</param>
public sealed record SubtitleFacts(int Lines, double First, double Last, IReadOnlyList<string> Languages, double SdhShare, bool Unicode);

/// <summary>Reads loose subtitles: times, language and kind. Remembered on this PC, so a library is only read once.</summary>
public static partial class SubtitleReader
{
    private sealed record Saved(long Size, DateTime ModifiedUtc, SubtitleFacts Facts);

    private static readonly Lazy<ConcurrentDictionary<string, Saved>> Cache = new(Load);
    private static bool _changed;

    private static string CacheFile => Path.Join(Paths.DataDir, "cache", "loose-subtitles.json");

    private static ConcurrentDictionary<string, Saved> Load()
    {
        try
        {
            if (File.Exists(CacheFile) && JsonSerializer.Deserialize<Dictionary<string, Saved>>(File.ReadAllText(CacheFile)) is { } d)
                return new(d, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException) { }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    public static void Save()
    {
        if (!_changed) return;
        _changed = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
            File.WriteAllText(CacheFile, JsonSerializer.Serialize(new Dictionary<string, Saved>(Cache.Value)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void ForgetAll() => Cache.Value.Clear();

    /// <summary>Null when the file can't be read.</summary>
    public static SubtitleFacts? Read(ScannedFile f)
    {
        if (Cache.Value.TryGetValue(f.Path, out var s) && s.Size == f.Size && s.ModifiedUtc == f.ModifiedUtc) return s.Facts;
        if (f.Size > 20 << 20) return null; // no text subtitle is that big
        try
        {
            var facts = Parse(File.ReadAllBytes(f.Path));
            Cache.Value[f.Path] = new Saved(f.Size, f.ModifiedUtc, facts);
            _changed = true;
            return facts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static SubtitleFacts Parse(byte[] bytes)
    {
        var (text, unicode) = Decode(bytes);
        double first = double.MaxValue, last = 0;
        int lines = 0, sdh = 0;
        var words = new StringBuilder();

        void Cue(string start, string end, string said)
        {
            lines++;
            first = Math.Min(first, Seconds(start));
            last = Math.Max(last, Seconds(end));
            said = Markup().Replace(said, " ");
            if (Sound().IsMatch(said)) sdh++;
            if (words.Length < 200_000) words.Append(said).Append('\n');
        }

        var ass = AssLine().Matches(text);
        if (ass.Count > 0)
            foreach (Match m in ass) Cue(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value.Replace("\\N", "\n"));
        else
        {
            var times = Times().Matches(text);
            for (int i = 0; i < times.Count; i++)
            {
                int from = times[i].Index + times[i].Length, to = i + 1 < times.Count ? times[i + 1].Index : text.Length;
                Cue(times[i].Groups[1].Value, times[i].Groups[2].Value, CueNumber().Replace(text[from..to], ""));
            }
        }
        return new SubtitleFacts(lines, lines == 0 ? 0 : first, last, LanguageGuess.Of(words.ToString()), lines == 0 ? 0 : (double)sdh / lines, unicode);
    }

    private static (string Text, bool Unicode) Decode(byte[] b)
    {
        if (b is [0xFF, 0xFE, ..]) return (Encoding.Unicode.GetString(b, 2, b.Length - 2), true);
        if (b is [0xFE, 0xFF, ..]) return (Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2), true);
        try { return (new UTF8Encoding(false, true).GetString(b).TrimStart('\uFEFF'), true); }
        catch (DecoderFallbackException) { return (Encoding.Latin1.GetString(b), false); }
    }

    /// <summary>"01:02:03,456", "02:03.456" or "1:02:03.45".</summary>
    private static double Seconds(string t)
    {
        double total = 0;
        foreach (var part in t.Replace(',', '.').Split(':'))
            total = total * 60 + (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0);
        return total;
    }

    [GeneratedRegex(@"((?:\d{1,2}:)?\d{1,2}:\d{1,2}[,.]\d{1,3})[ \t]*-->[ \t]*((?:\d{1,2}:)?\d{1,2}:\d{1,2}[,.]\d{1,3})[^\r\n]*")]
    private static partial Regex Times();

    [GeneratedRegex(@"^Dialogue:[^,\r\n]*,([\d:.]+),([\d:.]+),(?:[^,\r\n]*,){6}([^\r\n]*)", RegexOptions.Multiline)]
    private static partial Regex AssLine();

    /// <summary>The next cue's number, which ends up at the end of this one's text.</summary>
    [GeneratedRegex(@"\r?\n\d+\s*$")]
    private static partial Regex CueNumber();

    [GeneratedRegex(@"<[^>]*>|\{[^}]*\}")]
    private static partial Regex Markup();

    /// <summary>[door slams], (SIGHS), JOHN: … : written for people who can't hear the sound.</summary>
    [GeneratedRegex(@"\[[^\]]+\]|\([^)]+\)|^\W*[\p{Lu}][\p{Lu} .'0-9]{2,}:", RegexOptions.Multiline)]
    private static partial Regex Sound();
}

/// <summary>Tells the language of a text by its alphabet, or by its most common small words. Says nothing when it isn't clear.</summary>
internal static partial class LanguageGuess
{
    private static readonly (string[] Codes, int From, int To)[] Scripts =
    [
        (["ara", "per", "urd"], 0x0600, 0x06FF), (["heb"], 0x0590, 0x05FF), (["tha"], 0x0E00, 0x0E7F), (["gre"], 0x0370, 0x03FF),
        (["rus", "ukr", "bul", "srp"], 0x0400, 0x04FF), (["hin", "mar"], 0x0900, 0x097F), (["ben"], 0x0980, 0x09FF), (["pan"], 0x0A00, 0x0A7F),
        (["guj"], 0x0A80, 0x0AFF), (["tam"], 0x0B80, 0x0BFF), (["tel"], 0x0C00, 0x0C7F), (["kan"], 0x0C80, 0x0CFF), (["mal"], 0x0D00, 0x0D7F),
        (["kor"], 0xAC00, 0xD7AF), (["jpn"], 0x3040, 0x30FF), (["chi", "jpn"], 0x4E00, 0x9FFF),
    ];

    private static readonly (string[] Codes, HashSet<string> Words)[] Small =
    [
        (["eng"], [.. "the you and that is it to of what this for are have don't i'm not was with know your we're can't".Split(' ')]),
        (["spa"], [.. "que de no la el es y en lo un por qué una te los se con para está pero".Split(' ')]),
        (["por"], [.. "que não de o é você um uma eu isso para com está ele mas em do da os não".Split(' ').Distinct()]),
        (["fre"], [.. "je de est pas le vous la tu que un il et à les c'est ne des ce une on".Split(' ')]),
        (["ita"], [.. "che non di è la il un per sono mi ho ma lo una ti cosa con si hai del".Split(' ')]),
        (["ger"], [.. "ich sie das ist du nicht die und es der wir was zu ein er mir mit ja wie den".Split(' ')]),
        (["dut"], [.. "ik je het de dat is een niet en van we wat ze hij maar zijn voor heb met er".Split(' ')]),
        (["swe"], [.. "jag det är du inte att en och har vi på med för som han var den om vad ett".Split(' ')]),
        (["nor", "dan"], [.. "jeg det er du ikke at en og har vi på med for som han var den hva hvad et".Split(' ')]),
        (["fin"], [.. "on ei ja se en että hän olen mitä sinä minä oli mutta niin ole hyvä nyt voi kun ovat".Split(' ')]),
        (["pol"], [.. "nie to się w na i że co jest z do tak jak mnie o ale ty za mam był".Split(' ')]),
        (["tur"], [.. "bir bu ne ve için ben sen mi da de var çok değil o evet ama onu gibi daha kadar".Split(' ')]),
        (["rum"], [.. "nu să e o a de ce și în la că mai un am te pe cu este ai dar".Split(' ')]),
        (["hun"], [.. "a nem az hogy és egy ez is meg van de csak mi ha én jól kell vagy itt volt".Split(' ')]),
        (["cze", "slo"], [.. "to je se na že a jsem v co ne si tak ale jak jsi jako mi s bude když".Split(' ')]),
        (["hrv", "srp", "bos", "slv"], [.. "je ne se da što sam nije i u to na si li za ti ja što bi kako samo smo su sve".Split(' ').Distinct()]),
        (["cat"], [.. "que no de la el és i un una per amb em et què però això els ho si més".Split(' ')]),
        (["ind", "may"], [.. "aku kau yang tidak ini itu dan di kita ada apa akan dia saya untuk kami bisa dengan ke dari".Split(' ')]),
        (["vie"], [.. "không là có tôi anh cô và một của đã cho được người chúng ta này đó gì em với".Split(' ')]),
    ];

    public static IReadOnlyList<string> Of(string text)
    {
        var counts = new int[Scripts.Length];
        int latin = 0, letters = 0;
        foreach (var c in text)
        {
            if (!char.IsLetter(c)) continue;
            letters++;
            if (c < 0x0250 || c is >= '\u1E00' and < '\u1F00') { latin++; continue; }
            for (int i = 0; i < Scripts.Length; i++)
                if (c >= Scripts[i].From && c <= Scripts[i].To) { counts[i]++; break; }
        }
        if (letters < 100) return [];
        // Japanese is written with Chinese characters too; the kana give it away.
        int kana = Array.FindIndex(Scripts, s => s.From == 0x3040), han = Array.FindIndex(Scripts, s => s.From == 0x4E00);
        if (counts[kana] + counts[han] > letters * 0.6) return counts[kana] > letters * 0.1 ? ["jpn"] : ["chi"];
        for (int i = 0; i < Scripts.Length; i++)
            if (counts[i] > letters * 0.6) return Scripts[i].Codes;
        if (latin < letters * 0.8) return [];

        var words = Word().Matches(text.ToLowerInvariant()).Select(m => m.Value.Replace('’', '\'')).ToList();
        if (words.Count < 60) return [];
        var ranked = Small.Select(l => (l.Codes, Share: words.Count(l.Words.Contains) / (double)words.Count)).OrderByDescending(x => x.Share).ToList();
        return ranked[0].Share >= 0.12 && ranked[0].Share >= ranked[1].Share * 1.35 ? ranked[0].Codes : [];
    }

    [GeneratedRegex(@"\p{L}+(?:['’]\p{L}+)?")]
    private static partial Regex Word();
}
