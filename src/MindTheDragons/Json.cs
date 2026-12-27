// Small helpers for reading and writing JSON the same way in every language.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MindTheDragons;

internal static class Json
{
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = false };

    /// <summary>Reads one JSON text. Null when it is not one JSON text.</summary>
    internal static JsonElement? Read(ReadOnlySpan<byte> text)
    {
        try
        {
            var reader = new Utf8JsonReader(text);
            var value = JsonElement.ParseValue(ref reader);
            // Anything after the first value means this is not one JSON text.
            if (reader.Read()) return null;
            return value;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Reads one JSON text so that it can be changed and written out again. Every number stays as it was written.</summary>
    internal static JsonNode? ReadExact(ReadOnlySpan<byte> text)
    {
        try
        {
            var reader = new Utf8JsonReader(text);
            var node = JsonNode.Parse(ref reader);
            if (reader.Read()) return null;
            return node;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Writes a value as JSON, on one line.</summary>
    internal static byte[]? Write(JsonNode? value)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                if (value is null) writer.WriteNullValue();
                else value.WriteTo(writer);
            }
            return buffer.WrittenSpan.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static JsonElement ToElement(JsonNode node) => Read(Write(node)) ?? default;

    /// <summary>Adds one item to a list.</summary>
    internal static void Put(this JsonArray list, JsonNode? item) => list.Add(item);

    // ---- Reading parts of a value ----

    internal static bool IsObject(this JsonElement value) => value.ValueKind == JsonValueKind.Object;

    /// <summary>The part of an object under a name. The last one wins when a name is written twice.</summary>
    internal static JsonElement? Get(this JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        JsonElement? found = null;
        foreach (var one in value.EnumerateObject()) if (one.NameEquals(name)) found = one.Value;
        return found;
    }

    internal static JsonElement? Get(this JsonElement? value, string name) => value?.Get(name);

    internal static JsonElement? Object(this JsonElement? value, string name) => value?.Get(name) is { ValueKind: JsonValueKind.Object } found ? found : null;

    internal static JsonElement? Object(this JsonElement value, string name) => value.Get(name) is { ValueKind: JsonValueKind.Object } found ? found : null;

    internal static JsonElement? Array(this JsonElement? value, string name) => value?.Get(name) is { ValueKind: JsonValueKind.Array } found ? found : null;

    internal static JsonElement? Array(this JsonElement value, string name) => value.Get(name) is { ValueKind: JsonValueKind.Array } found ? found : null;

    internal static string? Text(this JsonElement? value, string name) => value?.Get(name) is { ValueKind: JsonValueKind.String } found ? TextOf(found) : null;

    internal static string? Text(this JsonElement value, string name) => value.Get(name) is { ValueKind: JsonValueKind.String } found ? TextOf(found) : null;

    internal static bool IsTrue(this JsonElement? value, string name) => value?.Get(name) is { ValueKind: JsonValueKind.True };

    internal static bool IsTrue(this JsonElement value, string name) => value.Get(name) is { ValueKind: JsonValueKind.True };

    internal static bool Has(this JsonElement? value, string name) => value?.Get(name) is not null;

    internal static double? Number(this JsonElement? value) => value is { ValueKind: JsonValueKind.Number } found && found.TryGetDouble(out var number) ? number : null;

    internal static string? TextOf(JsonElement value)
    {
        try
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The parts of an object by name, in the order they are written. The last one wins when a name is written twice.</summary>
    internal static List<KeyValuePair<string, JsonElement>> Parts(this JsonElement value)
    {
        var parts = new List<KeyValuePair<string, JsonElement>>();
        if (value.ValueKind != JsonValueKind.Object) return parts;
        Dictionary<string, int>? seen = null;
        foreach (var one in value.EnumerateObject())
        {
            seen ??= new Dictionary<string, int>(StringComparer.Ordinal);
            if (seen.TryGetValue(one.Name, out var at)) parts[at] = new(one.Name, one.Value);
            else
            {
                seen[one.Name] = parts.Count;
                parts.Add(new(one.Name, one.Value));
            }
        }
        return parts;
    }

    // ---- Writing the way JavaScript does ----

    /// <summary>Writes a number the way JSON does in every language: 1.0 is "1".</summary>
    internal static string NumberText(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "null";
        if (value == 0) return "0";
        var written = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        string digits;
        int point;
        var exponentAt = written.IndexOf('E');
        if (exponentAt >= 0)
        {
            var mantissa = written[..exponentAt];
            var exponent = int.Parse(written[(exponentAt + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            var dot = mantissa.IndexOf('.');
            digits = dot >= 0 ? mantissa.Remove(dot, 1) : mantissa;
            point = (dot >= 0 ? dot : mantissa.Length) + exponent;
        }
        else
        {
            var dot = written.IndexOf('.');
            digits = dot >= 0 ? written.Remove(dot, 1) : written;
            point = dot >= 0 ? dot : written.Length;
        }
        var leading = 0;
        while (leading < digits.Length - 1 && digits[leading] == '0') leading++;
        digits = digits[leading..];
        point -= leading;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0) return "0";
        var count = digits.Length;
        string text;
        if (count <= point && point <= 21) text = digits + new string('0', point - count);
        else if (point > 0 && point <= 21) text = digits[..point] + "." + digits[point..];
        else if (point > -6 && point <= 0) text = "0." + new string('0', -point) + digits;
        else
        {
            var exponent = point - 1;
            text = (count == 1 ? digits : digits[..1] + "." + digits[1..]) + "e" + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString(CultureInfo.InvariantCulture);
        }
        return value < 0 ? "-" + text : text;
    }

    /// <summary>Writes text the way JSON.stringify does.</summary>
    internal static void Quote(StringBuilder text, string value)
    {
        text.Append('"');
        foreach (var sign in value)
        {
            switch (sign)
            {
                case '"': text.Append("\\\""); break;
                case '\\': text.Append("\\\\"); break;
                case '\b': text.Append("\\b"); break;
                case '\f': text.Append("\\f"); break;
                case '\n': text.Append("\\n"); break;
                case '\r': text.Append("\\r"); break;
                case '\t': text.Append("\\t"); break;
                default:
                    if (sign < 0x20) text.Append("\\u").Append(((int)sign).ToString("x4", CultureInfo.InvariantCulture));
                    else text.Append(sign);
                    break;
            }
        }
        text.Append('"');
    }

    /// <summary>
    /// Writes a value as JSON with the keys of every object in alphabetical order, so the same
    /// definition always gives the same text, in every language.
    /// </summary>
    internal static void Stable(StringBuilder text, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                Quote(text, TextOf(value) ?? "");
                break;
            case JsonValueKind.True:
                text.Append("true");
                break;
            case JsonValueKind.False:
                text.Append("false");
                break;
            case JsonValueKind.Number:
                text.Append(value.TryGetDouble(out var number) ? NumberText(number) : "null");
                break;
            case JsonValueKind.Array:
                text.Append('[');
                var first = true;
                foreach (var item in value.EnumerateArray())
                {
                    if (!first) text.Append(',');
                    first = false;
                    Stable(text, item);
                }
                text.Append(']');
                break;
            case JsonValueKind.Object:
                var parts = value.Parts();
                // In the order JavaScript sorts text: by UTF-16 code unit.
                parts.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                text.Append('{');
                for (var at = 0; at < parts.Count; at++)
                {
                    if (at > 0) text.Append(',');
                    Quote(text, parts[at].Key);
                    text.Append(':');
                    Stable(text, parts[at].Value);
                }
                text.Append('}');
                break;
            default:
                text.Append("null");
                break;
        }
    }
}
