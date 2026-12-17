using System.Text.Json;
using System.Text.Json.Serialization;

namespace TM_GenericMapping.Items.FbxGbxConversion.Serialization;

/// <summary>
/// Variant tags are a key/value list in the game (duplicate keys allowed, e.g. MatModifier=Grass, MatModifier=Dirt).
/// Written as [["Key","Value"], ...]; also reads the old object form {"Key":"Value"} (keeps duplicate keys) and
/// [{"Key":..,"Value":..}].
/// </summary>
public sealed class TagListJsonConverter : JsonConverter<List<KeyValuePair<string, string>>>
{
    public override List<KeyValuePair<string, string>> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var tags = new List<KeyValuePair<string, string>>();
        if (reader.TokenType == JsonTokenType.Null)
            return tags;
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var key = reader.GetString() ?? "";
                reader.Read();
                tags.Add(new(key, ReadValue(ref reader)));
            }
            return tags;
        }
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("Tags: expected an array of [key, value] pairs or an object.");
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.StartArray)
            {
                reader.Read();
                var key = ReadValue(ref reader);
                reader.Read();
                var value = reader.TokenType == JsonTokenType.EndArray ? "" : ReadValue(ref reader);
                while (reader.TokenType != JsonTokenType.EndArray)
                    reader.Read();
                tags.Add(new(key, value));
            }
            else if (reader.TokenType == JsonTokenType.StartObject)
            {
                string key = "", value = "";
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var name = reader.GetString();
                    reader.Read();
                    if (string.Equals(name, "Key", StringComparison.OrdinalIgnoreCase)) key = ReadValue(ref reader);
                    else if (string.Equals(name, "Value", StringComparison.OrdinalIgnoreCase)) value = ReadValue(ref reader);
                    else reader.Skip();
                }
                tags.Add(new(key, value));
            }
            else
                throw new JsonException("Tags: expected [key, value] pairs.");
        }
        return tags;
    }

    static string ReadValue(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString() ?? "",
        JsonTokenType.Null => "",
        JsonTokenType.Number => System.Text.Encoding.UTF8.GetString(reader.ValueSpan),
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        _ => throw new JsonException("Tags: a key or value must be a string."),
    };

    public override void Write(Utf8JsonWriter writer, List<KeyValuePair<string, string>> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var (key, val) in value)
        {
            writer.WriteStartArray();
            writer.WriteStringValue(key);
            writer.WriteStringValue(val);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }
}
