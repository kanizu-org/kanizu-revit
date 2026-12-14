using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// Strict JSON object reader for Kanizu bootstrap inputs: duplicate properties fail, ISO-looking strings
/// stay verbatim strings (<see cref="DateParseHandling.None"/>), and content after the root object fails.
/// </summary>
internal static class KanizuStrictJson
{
    private static readonly JsonLoadSettings LoadSettings = new()
    {
        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
    };

    /// <exception cref="JsonException">The JSON is malformed, is not an object, has duplicate properties, or has trailing content.</exception>
    public static JObject ParseObject(string json)
    {
        using JsonTextReader reader = new(new StringReader(json))
        {
            DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Double,
        };
        JObject root = JObject.Load(reader, LoadSettings);
        while (reader.Read())
        {
            if (reader.TokenType != JsonToken.Comment)
            {
                throw new JsonReaderException(
                    $"Unexpected content after the root object at line {reader.LineNumber}, position {reader.LinePosition}.");
            }
        }

        return root;
    }
}
