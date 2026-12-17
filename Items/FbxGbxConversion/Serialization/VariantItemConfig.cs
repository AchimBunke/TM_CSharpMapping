using System.Text.Json.Serialization;

namespace TM_GenericMapping.Items.FbxGbxConversion.Serialization;

public class VariantItemConfig
{
    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("Tags")]
    [JsonConverter(typeof(TagListJsonConverter))]
    public List<KeyValuePair<string, string>> Tags { get; set; } = [];

    [JsonPropertyName("HiddenInManualCycle")]
    public bool HiddenInManualCycle { get; set; }
}
