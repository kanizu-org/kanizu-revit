using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core;

/// <summary>
/// Reads an import link sidecar only when the file itself states its <c>format</c>, an integer
/// <c>version</c> and an <c>elements</c> array, and holds nothing after that object. The sidecar
/// classes default those members, so deserializing <c>{}</c> or another program's JSON straight
/// into them would yield an empty, apparently valid sidecar.
/// </summary>
internal static class ImportLinkSidecarJson
{
    public static T Load<T>(string path, string format, int currentVersion, string description)
    {
        JToken document;
        using (var reader = new JsonTextReader(new StringReader(File.ReadAllText(path, Encoding.UTF8))) { DateParseHandling = DateParseHandling.None })
        {
            document = JToken.ReadFrom(reader);
            // ReadFrom stops after the first value: anything but whitespace after it means the file
            // is not the sidecar it starts like.
            bool trailing;
            try
            {
                trailing = reader.Read();
            }
            catch (JsonReaderException)
            {
                trailing = true;
            }

            if (trailing)
            {
                throw new InvalidDataException($"{path} has content after its JSON document.");
            }
        }

        if (document is not JObject root
            || root.GetValue("format", StringComparison.Ordinal) is not JValue { Type: JTokenType.String } declaredFormat
            || !string.Equals((string?)declaredFormat, format, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{path} is not a {description}.");
        }

        if (root.GetValue("version", StringComparison.Ordinal) is not JValue { Type: JTokenType.Integer } declaredVersion)
        {
            throw new InvalidDataException($"{path} does not declare an integer version.");
        }

        long version = (long)declaredVersion;
        if (version < 1 || version > currentVersion)
        {
            throw new InvalidDataException($"{path} has version {version}; this build reads versions 1..{currentVersion}.");
        }

        if (root.GetValue("elements", StringComparison.Ordinal) is not JArray)
        {
            throw new InvalidDataException($"{path} has no elements list.");
        }

        return root.ToObject<T>()
            ?? throw new InvalidDataException($"{path} is not a {description}.");
    }
}
