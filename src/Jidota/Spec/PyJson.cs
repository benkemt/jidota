using System.Text.Json;

namespace Jidota.Spec;

/// <summary>
/// A value of <c>gh</c> / <c>az</c> JSON read the way <c>fetch_source.py</c> reads its <c>json.loads</c> result (ticket 36):
/// <c>d.get(key, default)</c>, <c>d[key]</c>, <c>str(value)</c> in an f-string, the truth of <c>value or …</c>. Where
/// Python would raise (a key missing, <c>.get</c> on a list, <c>.strip()</c> on <c>None</c>), a
/// <see cref="SourceShapeException"/> is thrown: the script exits 1 there too.
/// </summary>
internal static class PyJson
{
    public static readonly JsonElement None = Parse("null");
    public static readonly JsonElement EmptyString = Parse("\"\"");
    public static readonly JsonElement EmptyObject = Parse("{}");
    public static readonly JsonElement EmptyArray = Parse("[]");

    public static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary><c>value.get(key, default)</c>; <c>value.get(key)</c> is <paramref name="fallback"/> = <see cref="None"/>.</summary>
    public static JsonElement Get(JsonElement value, string key, JsonElement fallback) =>
        value.ValueKind == JsonValueKind.Object
            ? value.TryGetProperty(key, out var found) ? found : fallback
            : throw new SourceShapeException($"'{TypeName(value)}' object has no attribute 'get'");

    /// <summary><c>str(value.get(key, fallback))</c>.</summary>
    public static string GetStr(JsonElement value, string key, string fallback) =>
        value.ValueKind == JsonValueKind.Object && !value.TryGetProperty(key, out _) ? fallback : Str(Get(value, key, None));

    /// <summary><c>value[key]</c>; a missing key is Python's <c>KeyError</c>, whose text is the key quoted.</summary>
    public static JsonElement Index(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object
            ? value.TryGetProperty(key, out var found) ? found : throw new SourceShapeException($"'{key}'")
            : throw new SourceShapeException($"'{TypeName(value)}' object is not subscriptable by '{key}'");

    /// <summary><c>bool(value)</c>: <c>None</c>, <c>False</c>, zero, an empty string, list or object are false.</summary>
    public static bool Truthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => false,
        JsonValueKind.True => true,
        JsonValueKind.String => value.GetString()!.Length > 0,
        JsonValueKind.Number => value.GetDouble() != 0,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        _ => value.EnumerateObject().Any(),
    };

    /// <summary><c>value or fallback</c>.</summary>
    public static JsonElement Or(JsonElement value, JsonElement fallback) => Truthy(value) ? value : fallback;

    /// <summary>
    /// <c>str(value)</c>, as an f-string writes it: a string as is, <c>None</c>, <c>True</c>, <c>False</c>, a number as
    /// written in the JSON. A list or an object keeps its JSON text (Python would write its repr; no tracker field the
    /// script prints holds one).
    /// </summary>
    public static string Str(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Null or JsonValueKind.Undefined => "None",
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        _ => value.GetRawText(),
    };

    /// <summary>A value a string method is called on (<c>.strip()</c>, <c>.split()</c>, a slice): anything else is Python's error.</summary>
    public static string String(JsonElement value, string use) =>
        value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new SourceShapeException($"'{TypeName(value)}' object has no attribute '{use}'");

    /// <summary>A value iterated with <c>for … in</c>: a list.</summary>
    public static JsonElement.ArrayEnumerator Items(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : throw new SourceShapeException($"'{TypeName(value)}' object is not a list");

    /// <summary><c>value == text</c>.</summary>
    public static bool Is(JsonElement value, string text) => value.ValueKind == JsonValueKind.String && value.GetString() == text;

    private static string TypeName(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "dict",
        JsonValueKind.Array => "list",
        JsonValueKind.String => "str",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "bool",
        _ => "NoneType",
    };
}

/// <summary>Tracker JSON not of the shape the script reads: the script exits 1 there too (<c>KeyError</c>, <c>TypeError</c>…).</summary>
internal sealed class SourceShapeException(string message) : Exception(message);
