using System.Globalization;
using System.Numerics;
using System.Text;

namespace Jidota.WorkItems;

/// <summary>
/// A value of <c>json.loads</c>, as <c>workitems.py</c> sees it (ticket 40): its rules are written against Python types —
/// <c>isinstance(p, int)</c> is true of <c>True</c>, <c>3.0 in (1, 2, 3, 5, 8)</c> is true, <c>str(1.0)</c> is <c>1.0</c> —
/// and the messages show the values the way Python prints them, so the same plan breaks the same rules with the same
/// messages (Invariant 12). <see cref="System.Text.Json"/> keeps none of those distinctions.
/// </summary>
internal abstract class PyValue
{
    public static readonly PyNone None = new();

    public static PyValue Of(bool value) => new PyBool(value);

    public static PyValue Of(BigInteger value) => new PyInt(value);

    public static PyValue Of(string? value) => value is null ? None : new PyStr(value);
}

internal sealed class PyNone : PyValue;

internal sealed class PyBool(bool value) : PyValue
{
    public bool Value { get; } = value;
}

internal sealed class PyInt(BigInteger value) : PyValue
{
    public BigInteger Value { get; } = value;
}

internal sealed class PyFloat(double value) : PyValue
{
    public double Value { get; } = value;
}

internal sealed class PyStr(string value) : PyValue
{
    public string Value { get; } = value;
}

internal sealed class PyList(List<PyValue> items) : PyValue
{
    public PyList() : this([])
    {
    }

    public List<PyValue> Items { get; } = items;
}

/// <summary>
/// A <c>dict</c> with string keys, as a JSON object gives: keys in their order of first insertion; setting a key again keeps
/// its place (a key twice in the JSON keeps the last value at the first place, as <c>json.loads</c> does).
/// </summary>
internal sealed class PyDict : PyValue
{
    private readonly List<string> _keys = [];
    private readonly Dictionary<string, PyValue> _values = new(StringComparer.Ordinal);

    public IEnumerable<string> Keys => _keys;

    public IEnumerable<KeyValuePair<string, PyValue>> Items => _keys.Select(k => new KeyValuePair<string, PyValue>(k, _values[k]));

    public int Count => _keys.Count;

    public bool Contains(string key) => _values.ContainsKey(key);

    /// <summary><c>d.get(key)</c>: <c>null</c> when the key is missing (Python's <c>None</c> is <see cref="PyValue.None"/>).</summary>
    public PyValue? Get(string key) => _values.GetValueOrDefault(key);

    /// <summary><c>d[key]</c>: a missing key is Python's <c>KeyError</c>, whose text is the key quoted.</summary>
    public PyValue this[string key]
    {
        get => _values.TryGetValue(key, out var value) ? value : throw new PyKeyError(key);
        set
        {
            if (!_values.ContainsKey(key))
                _keys.Add(key);
            _values[key] = value;
        }
    }
}

/// <summary>
/// A plan, target or <c>az</c> answer not of the shape the script reads: the script stops there with a Python error
/// (<c>KeyError</c>, <c>TypeError</c>, <c>AttributeError</c>), exit 1. The message is Python's.
/// </summary>
internal class PyShapeException(string message) : Exception(message);

/// <summary>
/// Python's <c>KeyError</c>: <c>d[key]</c> on a dict without the key; its text is the key quoted. Told apart from the other
/// shape errors because <c>create</c> catches it (<c>except (FactoryError, KeyError, json.JSONDecodeError)</c>, ticket 41).
/// </summary>
internal sealed class PyKeyError(string key) : PyShapeException(Py.Repr(new PyStr(key)));

/// <summary>A dict key of Python: <c>1</c>, <c>1.0</c> and <c>True</c> are the same key; a list or a dict cannot be one.</summary>
internal readonly record struct PyKey(string Canonical)
{
    public static PyKey Of(PyValue value) => new(value switch
    {
        PyNone => "none",
        PyBool b => b.Value ? "n:1" : "n:0",
        PyInt i => "n:" + i.Value.ToString(CultureInfo.InvariantCulture),
        PyFloat { Value: var d } when double.IsNaN(d) => "nan:" + Guid.NewGuid().ToString("N"), // NaN is never equal to itself
        PyFloat { Value: var d } when double.IsFinite(d) && Math.Floor(d) == d => "n:" + new BigInteger(d).ToString(CultureInfo.InvariantCulture),
        PyFloat f => "f:" + f.Value.ToString("R", CultureInfo.InvariantCulture),
        PyStr s => "s:" + s.Value,
        _ => throw new PyShapeException($"cannot use '{Py.TypeName(value)}' as a dict key (unhashable type: '{Py.TypeName(value)}')"),
    });
}

/// <summary>An ordered <c>dict</c> whose keys are any hashable value (<c>by_key</c> of the script); the first key object is kept.</summary>
internal sealed class PyKeyedDict<T>
{
    private readonly List<PyKey> _order = [];
    private readonly Dictionary<PyKey, (PyValue Key, T Value)> _items = [];

    public IEnumerable<(PyValue Key, T Value)> Items => _order.Select(k => _items[k]);

    public IEnumerable<T> Values => _order.Select(k => _items[k].Value);

    public bool Contains(PyValue key) => _items.ContainsKey(PyKey.Of(key));

    public bool TryGet(PyValue key, out T value)
    {
        var found = _items.TryGetValue(PyKey.Of(key), out var item);
        value = item.Value;
        return found;
    }

    public void Set(PyValue key, T value)
    {
        var k = PyKey.Of(key);
        if (_items.TryGetValue(k, out var existing))
            _items[k] = (existing.Key, value);
        else
        {
            _order.Add(k);
            _items[k] = (key, value);
        }
    }
}

/// <summary>The few Python built-ins the rules use: <c>isinstance</c>, <c>str</c>, <c>repr</c>, <c>==</c>, <c>&lt;</c>, truth.</summary>
internal static class Py
{
    public static string TypeName(PyValue value) => value switch
    {
        PyNone => "NoneType",
        PyBool => "bool",
        PyInt => "int",
        PyFloat => "float",
        PyStr => "str",
        PyList => "list",
        _ => "dict",
    };

    /// <summary><c>isinstance(value, int)</c>: <c>bool</c> is an <c>int</c> in Python.</summary>
    public static bool IsInt(PyValue? value) => value is PyInt or PyBool;

    /// <summary><c>isinstance(value, str)</c>, with the string.</summary>
    public static bool IsStr(PyValue? value, out string text)
    {
        text = (value as PyStr)?.Value ?? "";
        return value is PyStr;
    }

    public static bool Truthy(PyValue? value) => value switch
    {
        null or PyNone => false,
        PyBool b => b.Value,
        PyInt i => !i.Value.IsZero,
        PyFloat f => f.Value != 0,
        PyStr s => s.Value.Length > 0,
        PyList l => l.Items.Count > 0,
        PyDict d => d.Count > 0,
        _ => true,
    };

    /// <summary>The value of a number, for <c>==</c> and <c>&lt;</c> between <c>bool</c>, <c>int</c> and <c>float</c>.</summary>
    private static bool Number(PyValue value, out BigInteger integer, out double real, out bool isReal)
    {
        (integer, real, isReal) = (BigInteger.Zero, 0, false);
        switch (value)
        {
            case PyBool b:
                integer = b.Value ? BigInteger.One : BigInteger.Zero;
                return true;
            case PyInt i:
                integer = i.Value;
                return true;
            case PyFloat f:
                (real, isReal) = (f.Value, true);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Python's <c>a == b</c>.</summary>
    public static bool Eq(PyValue a, PyValue b)
    {
        if (Number(a, out var ai, out var ar, out var aReal) && Number(b, out var bi, out var br, out var bReal))
        {
            if (!aReal && !bReal)
                return ai == bi;
            if (aReal && bReal)
                return ar == br;
            var (i, r) = aReal ? (bi, ar) : (ai, br);
            return double.IsFinite(r) && Math.Floor(r) == r && new BigInteger(r) == i;
        }
        return (a, b) switch
        {
            (PyNone, PyNone) => true,
            (PyStr x, PyStr y) => x.Value == y.Value,
            (PyList x, PyList y) => x.Items.Count == y.Items.Count && x.Items.Zip(y.Items).All(p => Eq(p.First, p.Second)),
            (PyDict x, PyDict y) => x.Count == y.Count && x.Items.All(p => y.Get(p.Key) is { } v && Eq(p.Value, v)),
            _ => false,
        };
    }

    /// <summary>Python's <c>a &lt; b</c> between numbers (<c>min</c> of priorities).</summary>
    public static bool Less(PyValue a, PyValue b)
    {
        if (!Number(a, out var ai, out var ar, out var aReal) || !Number(b, out var bi, out var br, out var bReal))
            throw new PyShapeException($"'<' not supported between instances of '{TypeName(a)}' and '{TypeName(b)}'");
        if (!aReal && !bReal)
            return ai < bi;
        return (aReal ? ar : (double)ai) < (bReal ? br : (double)bi);
    }

    /// <summary><c>min(values)</c>: the first of the smallest.</summary>
    public static PyValue Min(IReadOnlyList<PyValue> values)
    {
        var min = values[0];
        foreach (var value in values.Skip(1))
            if (Less(value, min))
                min = value;
        return min;
    }

    /// <summary><c>str(value)</c>, as an f-string writes it.</summary>
    public static string Str(PyValue? value) => value switch
    {
        null or PyNone => "None",
        PyStr s => s.Value,
        _ => Repr(value),
    };

    /// <summary><c>repr(value)</c>.</summary>
    public static string Repr(PyValue? value)
    {
        switch (value)
        {
            case null or PyNone:
                return "None";
            case PyBool b:
                return b.Value ? "True" : "False";
            case PyInt i:
                return i.Value.ToString(CultureInfo.InvariantCulture);
            case PyFloat f:
                return FloatRepr(f.Value);
            case PyStr s:
                return StrRepr(s.Value);
            case PyList l:
                return "[" + string.Join(", ", l.Items.Select(Repr)) + "]";
            case PyDict d:
                return "{" + string.Join(", ", d.Items.Select(p => StrRepr(p.Key) + ": " + Repr(p.Value))) + "}";
            default:
                return value.ToString() ?? "";
        }
    }

    /// <summary>
    /// <c>repr(float)</c>: the shortest digits that read back as the same double (both runtimes find them), in fixed notation
    /// when the decimal point falls within 16 digits and from the fourth place after it, otherwise <c>1e+16</c>, <c>1e-05</c>.
    /// </summary>
    public static string FloatRepr(double value)
    {
        if (double.IsNaN(value))
            return "nan";
        if (double.IsInfinity(value))
            return value > 0 ? "inf" : "-inf";
        var sign = value < 0 || (value == 0 && double.IsNegative(value)) ? "-" : "";
        if (value == 0)
            return sign + "0.0";
        var shortest = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var e = shortest.IndexOf('E');
        var exponent = e < 0 ? 0 : int.Parse(shortest[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? shortest : shortest[..e];
        var dot = mantissa.IndexOf('.');
        var digits = mantissa.Replace(".", "", StringComparison.Ordinal);
        var point = (dot < 0 ? mantissa.Length : dot) + exponent;
        var leading = digits.Length - digits.TrimStart('0').Length;
        digits = digits.Trim('0');
        point -= leading;
        if (point <= -4 || point > 16)
        {
            var exp = point - 1;
            var head = digits.Length > 1 ? digits[..1] + "." + digits[1..] : digits;
            return $"{sign}{head}e{(exp < 0 ? "-" : "+")}{Math.Abs(exp):00}";
        }
        if (point <= 0)
            return $"{sign}0.{new string('0', -point)}{digits}";
        if (point >= digits.Length)
            return $"{sign}{digits}{new string('0', point - digits.Length)}.0";
        return $"{sign}{digits[..point]}.{digits[point..]}";
    }

    /// <summary><c>repr(str)</c>: single quotes unless the text has one and no double quote; non-printable characters escaped.</summary>
    public static string StrRepr(string text)
    {
        var quote = text.Contains('\'') && !text.Contains('"') ? '"' : '\'';
        var builder = new StringBuilder().Append(quote);
        foreach (var rune in EnumerateCodePoints(text))
        {
            var c = rune;
            if (c == quote || c == '\\')
                builder.Append('\\').Append((char)c);
            else if (c == '\t')
                builder.Append("\\t");
            else if (c == '\n')
                builder.Append("\\n");
            else if (c == '\r')
                builder.Append("\\r");
            else if (IsPrintable(c))
                builder.Append(char.ConvertFromUtf32(c));
            else if (c < 0x100)
                builder.Append("\\x").Append(c.ToString("x2", CultureInfo.InvariantCulture));
            else if (c < 0x10000)
                builder.Append("\\u").Append(c.ToString("x4", CultureInfo.InvariantCulture));
            else
                builder.Append("\\U").Append(c.ToString("x8", CultureInfo.InvariantCulture));
        }
        return builder.Append(quote).ToString();
    }

    // str.isprintable: every character but those of categories Cc, Cf, Cs, Co, Cn, Zl, Zp and Zs, the space excepted.
    private static bool IsPrintable(int c)
    {
        if (c == ' ')
            return true;
        if (c is >= 0xD800 and <= 0xDFFF)
            return false;
        var category = CharUnicodeInfo.GetUnicodeCategory(c);
        return category is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
            or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator);
    }

    /// <summary>The code points of a string; a lone surrogate is one code point, as in a Python <c>str</c>.</summary>
    public static IEnumerable<int> EnumerateCodePoints(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                yield return char.ConvertToUtf32(text[i], text[i + 1]);
                i++;
            }
            else
                yield return text[i];
        }
    }

    /// <summary><c>len(str)</c>: code points, not UTF-16 units.</summary>
    public static int Len(string text) => EnumerateCodePoints(text).Count();

    /// <summary><c>sorted</c> of strings: by code point, which ordinal comparison of UTF-16 units is not past U+D7FF.</summary>
    public static readonly IComparer<string> CodePointOrder = Comparer<string>.Create((a, b) =>
    {
        using var x = EnumerateCodePoints(a).GetEnumerator();
        using var y = EnumerateCodePoints(b).GetEnumerator();
        while (true)
        {
            var (hasX, hasY) = (x.MoveNext(), y.MoveNext());
            if (!hasX || !hasY)
                return hasX.CompareTo(hasY);
            if (x.Current != y.Current)
                return x.Current.CompareTo(y.Current);
        }
    });
}

/// <summary>A JSON text <c>json.loads</c> refuses: its message, as Python's <c>JSONDecodeError</c> prints it.</summary>
internal sealed class PyJsonDecodeException(string message) : Exception(message);

/// <summary>
/// <c>json.loads</c> of Python 3.14 (its C scanner): the same values — <c>int</c> or <c>float</c> from the number's text,
/// <c>NaN</c> and <c>Infinity</c> taken, the last of a repeated key kept — and the same refusals, with the message and the
/// position (line, column, character, in code points) Python gives.
/// </summary>
internal sealed class PyJsonReader
{
    private readonly int[] _s;
    private readonly string _text;

    private PyJsonReader(string text)
    {
        _text = text;
        _s = [.. Py.EnumerateCodePoints(text)];
    }

    public static PyValue Loads(string text) => new PyJsonReader(text).Decode();

    private PyValue Decode()
    {
        if (_s.Length > 0 && _s[0] == 0xFEFF)
            throw Error("Unexpected UTF-8 BOM (decode using utf-8-sig)", 0);
        var idx = Whitespace(0);
        PyValue value;
        try
        {
            (value, idx) = ScanOnce(idx);
        }
        catch (StopIteration stop)
        {
            throw Error("Expecting value", stop.Index);
        }
        var end = Whitespace(idx);
        return end != _s.Length ? throw Error("Extra data", end) : value;
    }

    private sealed class StopIteration(int index) : Exception
    {
        public int Index { get; } = index;
    }

    private PyJsonDecodeException Error(string message, int pos)
    {
        var line = 1;
        var lastBreak = -1;
        for (var i = 0; i < pos && i < _s.Length; i++)
            if (_s[i] == '\n')
                (line, lastBreak) = (line + 1, i);
        return new PyJsonDecodeException($"{message}: line {line} column {pos - lastBreak} (char {pos})");
    }

    private int Whitespace(int idx)
    {
        while (idx < _s.Length && _s[idx] is ' ' or '\t' or '\n' or '\r')
            idx++;
        return idx;
    }

    private bool At(int idx, string word)
    {
        if (idx + word.Length > _s.Length)
            return false;
        for (var i = 0; i < word.Length; i++)
            if (_s[idx + i] != word[i])
                return false;
        return true;
    }

    private (PyValue, int) ScanOnce(int idx)
    {
        if (idx >= _s.Length)
            throw new StopIteration(idx);
        switch (_s[idx])
        {
            case '"':
                var (text, end) = ScanString(idx + 1);
                return (new PyStr(text), end);
            case '{':
                return Object(idx + 1);
            case '[':
                return Array(idx + 1);
            case 'n' when At(idx, "null"):
                return (PyValue.None, idx + 4);
            case 't' when At(idx, "true"):
                return (new PyBool(true), idx + 4);
            case 'f' when At(idx, "false"):
                return (new PyBool(false), idx + 5);
            case 'N' when At(idx, "NaN"):
                return (new PyFloat(double.NaN), idx + 3);
            case 'I' when At(idx, "Infinity"):
                return (new PyFloat(double.PositiveInfinity), idx + 8);
            case '-' when At(idx, "-Infinity"):
                return (new PyFloat(double.NegativeInfinity), idx + 9);
            default:
                return Number(idx);
        }
    }

    private static bool IsDigit(int c) => c is >= '0' and <= '9';

    // _match_number_unicode: the integer part, then ".digits" and an exponent only when complete (else left as extra data).
    private (PyValue, int) Number(int start)
    {
        var idx = start;
        var last = _s.Length - 1;
        if (_s[idx] == '-')
        {
            idx++;
            if (idx > last)
                throw new StopIteration(start);
        }
        if (_s[idx] is >= '1' and <= '9')
        {
            idx++;
            while (idx <= last && IsDigit(_s[idx]))
                idx++;
        }
        else if (_s[idx] == '0')
            idx++;
        else
            throw new StopIteration(start);
        var isFloat = false;
        if (idx < last && _s[idx] == '.' && IsDigit(_s[idx + 1]))
        {
            isFloat = true;
            idx += 2;
            while (idx <= last && IsDigit(_s[idx]))
                idx++;
        }
        if (idx < last && _s[idx] is 'e' or 'E')
        {
            var eStart = idx;
            idx++;
            if (idx < last && _s[idx] is '-' or '+')
                idx++;
            while (idx <= last && IsDigit(_s[idx]))
                idx++;
            if (IsDigit(_s[idx - 1]))
                isFloat = true;
            else
                idx = eStart;
        }
        var number = string.Concat(_s[start..idx].Select(c => (char)c));
        return isFloat
            ? (new PyFloat(double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture)), idx)
            : (new PyInt(BigInteger.Parse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)), idx);
    }

    // scanstring_unicode, strict: a control character in a string is refused.
    private (string, int) ScanString(int end)
    {
        var begin = end - 1;
        var builder = new StringBuilder();
        while (true)
        {
            var next = end;
            while (next < _s.Length && _s[next] != '"' && _s[next] != '\\' && _s[next] >= 0x20)
                next++;
            if (next >= _s.Length)
                throw Error("Unterminated string starting at", begin);
            for (var i = end; i < next; i++)
                AppendCodePoint(builder, _s[i]);
            var c = _s[next];
            if (c == '"')
                return (builder.ToString(), next + 1);
            if (c != '\\')
                throw Error("Invalid control character at", next);
            next++;
            if (next >= _s.Length)
                throw Error("Unterminated string starting at", begin);
            c = _s[next];
            if (c != 'u')
            {
                end = next + 1;
                var escaped = c switch
                {
                    '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t',
                    _ => throw Error("Invalid \\escape", end - 2),
                };
                builder.Append(escaped);
                continue;
            }
            next++;
            end = next + 4;
            if (end >= _s.Length)
                throw Error("Invalid \\uXXXX escape", next - 1);
            var code = Hex(next, end);
            if (code is >= 0xD800 and <= 0xDBFF && end + 6 < _s.Length && _s[end] == '\\' && _s[end + 1] == 'u')
            {
                var low = Hex(end + 2, end + 6);
                if (low is >= 0xDC00 and <= 0xDFFF)
                {
                    code = char.ConvertToUtf32((char)code, (char)low);
                    end += 6;
                }
            }
            AppendCodePoint(builder, code);
        }
    }

    private int Hex(int from, int end)
    {
        var value = 0;
        for (var i = from; i < end; i++)
        {
            var d = _s[i];
            int digit = d switch
            {
                >= '0' and <= '9' => d - '0',
                >= 'a' and <= 'f' => d - 'a' + 10,
                >= 'A' and <= 'F' => d - 'A' + 10,
                _ => throw Error("Invalid \\uXXXX escape", end - 5),
            };
            value = (value << 4) | digit;
        }
        return value;
    }

    private static void AppendCodePoint(StringBuilder builder, int c)
    {
        if (c is >= 0xD800 and <= 0xDFFF)
            builder.Append((char)c); // a lone surrogate, kept as Python keeps it
        else
            builder.Append(char.ConvertFromUtf32(c));
    }

    private (PyValue, int) Object(int idx)
    {
        var dict = new PyDict();
        idx = Whitespace(idx);
        if (idx < _s.Length && _s[idx] == '}')
            return (dict, idx + 1);
        while (true)
        {
            if (idx >= _s.Length || _s[idx] != '"')
                throw Error("Expecting property name enclosed in double quotes", idx);
            var (key, end) = ScanString(idx + 1);
            idx = Whitespace(end);
            if (idx >= _s.Length || _s[idx] != ':')
                throw Error("Expecting ':' delimiter", idx);
            idx = Whitespace(idx + 1);
            var (value, after) = ScanOnce(idx);
            dict[key] = value;
            idx = Whitespace(after);
            if (idx < _s.Length && _s[idx] == '}')
                return (dict, idx + 1);
            if (idx >= _s.Length || _s[idx] != ',')
                throw Error("Expecting ',' delimiter", idx);
            var comma = idx;
            idx = Whitespace(idx + 1);
            if (idx < _s.Length && _s[idx] == '}')
                throw Error("Illegal trailing comma before end of object", comma);
        }
    }

    private (PyValue, int) Array(int idx)
    {
        var list = new PyList();
        idx = Whitespace(idx);
        if (idx < _s.Length && _s[idx] == ']')
            return (list, idx + 1);
        while (true)
        {
            var (value, after) = ScanOnce(idx);
            list.Items.Add(value);
            idx = Whitespace(after);
            if (idx < _s.Length && _s[idx] == ']')
                return (list, idx + 1);
            if (idx >= _s.Length || _s[idx] != ',')
                throw Error("Expecting ',' delimiter", idx);
            var comma = idx;
            idx = Whitespace(idx + 1);
            if (idx < _s.Length && _s[idx] == ']')
                throw Error("Illegal trailing comma before end of array", comma);
        }
    }

    public override string ToString() => _text;
}

/// <summary><c>json.dumps(value, indent=2, ensure_ascii=False)</c>: the text of every JSON the script prints or writes.</summary>
internal static class PyJsonWriter
{
    public static string Dumps(PyValue value)
    {
        var builder = new StringBuilder();
        Write(builder, value, 0);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, PyValue value, int level)
    {
        switch (value)
        {
            case PyNone:
                builder.Append("null");
                break;
            case PyBool b:
                builder.Append(b.Value ? "true" : "false");
                break;
            case PyInt i:
                builder.Append(i.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case PyFloat { Value: var d } when double.IsNaN(d):
                builder.Append("NaN");
                break;
            case PyFloat { Value: var d } when double.IsInfinity(d):
                builder.Append(d > 0 ? "Infinity" : "-Infinity");
                break;
            case PyFloat f:
                builder.Append(Py.FloatRepr(f.Value));
                break;
            case PyStr s:
                String(builder, s.Value);
                break;
            case PyList { Items.Count: 0 }:
                builder.Append("[]");
                break;
            case PyDict { Count: 0 }:
                builder.Append("{}");
                break;
            case PyList l:
                builder.Append('[');
                for (var n = 0; n < l.Items.Count; n++)
                {
                    builder.Append(n == 0 ? "\n" : ",\n").Append(' ', 2 * (level + 1));
                    Write(builder, l.Items[n], level + 1);
                }
                builder.Append('\n').Append(' ', 2 * level).Append(']');
                break;
            case PyDict d:
                builder.Append('{');
                var first = true;
                foreach (var (key, item) in d.Items)
                {
                    builder.Append(first ? "\n" : ",\n").Append(' ', 2 * (level + 1));
                    first = false;
                    String(builder, key);
                    builder.Append(": ");
                    Write(builder, item, level + 1);
                }
                builder.Append('\n').Append(' ', 2 * level).Append('}');
                break;
        }
    }

    // ensure_ascii=False: only '"', '\' and the control characters below U+0020 are escaped.
    private static void String(StringBuilder builder, string text)
    {
        builder.Append('"');
        foreach (var c in text)
        {
            builder.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\b' => "\\b",
                '\f' => "\\f",
                < ' ' => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture),
                _ => c.ToString(),
            });
        }
        builder.Append('"');
    }
}
