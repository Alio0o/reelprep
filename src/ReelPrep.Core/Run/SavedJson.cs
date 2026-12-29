using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReelPrep.Core.Run;

/// <summary>
/// Reads and writes ReelPrep's big saved lists piece by piece, never as one text: a library of 20,000 videos is over
/// 100 MB, and .NET holds on to texts that size long after they are used. Words that come back in every video
/// (codec, language, tag names) are kept in memory once.
/// </summary>
internal static class SavedJson
{
    public static T? Read<T>(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return JsonSerializer.Deserialize<T>(s, Options());
    }

    /// <summary>Written beside the old file first, so a crash can't leave half a list.</summary>
    public static void Write<T>(string file, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".new";
        using (var s = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            JsonSerializer.Serialize(s, value, Options());
        File.Move(temp, file, true);
    }

    /// <summary>The first characters of a file.</summary>
    public static string Start(string file, int length = 64)
    {
        using var r = new StreamReader(file);
        var b = new char[length];
        return new string(b, 0, r.ReadBlock(b, 0, length));
    }

    // The words are shared within one read; new options each time, so they are let go of afterwards.
    private static JsonSerializerOptions Options()
    {
        var words = new Words();
        return new()
        {
            IgnoreReadOnlyProperties = true, // worked out from the others
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            DefaultBufferSize = 1 << 15,
            Converters = { words, new Names(words) },
        };
    }

    private sealed class Words : JsonConverter<string>
    {
        private readonly HashSet<string> _known = new(StringComparer.Ordinal);
        public string Once(string s) => _known.TryGetValue(s, out var k) ? k : Add(s);
        private string Add(string s) { _known.Add(s); return s; }
        public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.GetString() is { } s ? Once(s) : null;
        public override void Write(Utf8JsonWriter w, string value, JsonSerializerOptions o) => w.WriteStringValue(value);
        public override string ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => Once(r.GetString()!);
        public override void WriteAsPropertyName(Utf8JsonWriter w, string value, JsonSerializerOptions o) => w.WritePropertyName(value);
    }

    private sealed class Names(Words words) : JsonConverter<IReadOnlyList<string>>
    {
        public override IReadOnlyList<string> Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
        {
            if (r.TokenType != JsonTokenType.StartArray) throw new JsonException();
            var list = new List<string>();
            while (r.Read() && r.TokenType != JsonTokenType.EndArray) if (r.GetString() is { } s) list.Add(words.Once(s));
            return SharedNames.Of(list);
        }

        public override void Write(Utf8JsonWriter w, IReadOnlyList<string> value, JsonSerializerOptions o)
        {
            w.WriteStartArray();
            foreach (var s in value) w.WriteStringValue(s);
            w.WriteEndArray();
        }
    }
}

/// <summary>Lists of names (a track's tags, usually) that many videos have in common, kept once.</summary>
public static class SharedNames
{
    private const int Most = 20_000;
    private static readonly ConcurrentDictionary<string, string[]> Known = new(StringComparer.Ordinal);

    public static IReadOnlyList<string> Of(IReadOnlyCollection<string> names)
    {
        if (names.Count == 0) return [];
        var key = string.Join('\n', names);
        if (Known.TryGetValue(key, out var same)) return same;
        return Known.Count >= Most ? [.. names] : Known.GetOrAdd(key, _ => [.. names]);
    }
}
