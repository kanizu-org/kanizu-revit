using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.Verticals.Handover;

/// <summary>
/// Cross-language canonical JSON serializer and 16-hex SHA-256 facet hasher matching Kanizu's
/// <c>kanizu-core/src/revit/sync/canon.rs</c> byte for byte:
/// <list type="number">
/// <item><description>Object keys are sorted lexicographically in UTF-8 / Unicode codepoint order, compact with no whitespace.</description></item>
/// <item><description>Numbers under point-list fields (<c>pts</c>, <c>path</c>, <c>ring</c>, <c>at</c>, <c>min</c>, <c>max</c>, <c>via</c>) or <c>*_m</c> fields are quantized to 0.1 mm quanta via <c>floor(x / 0.0001 + 0.5)</c>.</description></item>
/// <item><description>Numbers outside length fields must be exact integers; fractional non-length numbers are rejected.</description></item>
/// <item><description>The facet hash is the first 16 lowercase hex characters of SHA-256 over the canonical UTF-8 bytes.</description></item>
/// </list>
/// </summary>
public static class CanonicalFacetHasher
{
    public const double QuantumMeters = 1e-4d;
    public const double ConvergenceToleranceMeters = 5e-4d;
    public const int HashHexLength = 16;

    private static readonly HashSet<string> PointListFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "pts",
        "path",
        "ring",
        "at",
        "min",
        "max",
        "via",
    };

    public static bool IsLengthField(string fieldName)
    {
        if (string.IsNullOrEmpty(fieldName))
        {
            return false;
        }

        return PointListFields.Contains(fieldName) ||
               fieldName.EndsWith("_m", StringComparison.Ordinal);
    }

    public static long QuantizeLengthMeters(double valueMeters, string fieldName = "")
    {
        if (double.IsNaN(valueMeters) || double.IsInfinity(valueMeters))
        {
            throw new InvalidOperationException(
                string.IsNullOrEmpty(fieldName)
                    ? "Non-finite number in canonical facet value."
                    : $"Non-finite number under field '{fieldName}'.");
        }

        double scaled = Math.Floor((valueMeters / QuantumMeters) + 0.5d);
        if (double.IsNaN(scaled) || double.IsInfinity(scaled) || scaled < long.MinValue || scaled >= long.MaxValue)
        {
            throw new InvalidOperationException(
                $"Length value {valueMeters.ToString(CultureInfo.InvariantCulture)} m under field '{fieldName}' is out of 64-bit quantum range.");
        }

        return (long)scaled;
    }

    public static string Canonicalize(JToken token)
    {
        if (token is null)
        {
            throw new ArgumentNullException(nameof(token));
        }

        StringBuilder sb = new StringBuilder(128);
        WriteCanonical(token, string.Empty, sb);
        return sb.ToString();
    }

    public static string HashFacet(JToken token)
    {
        string canonical = Canonicalize(token);
        byte[] utf8 = Encoding.UTF8.GetBytes(canonical);
        using SHA256 sha = SHA256.Create();
        byte[] digest = sha.ComputeHash(utf8);
        return FormatHexPrefix(digest, HashHexLength);
    }

    /// <summary>
    /// Minimal element identity + facet-hash entry used to compute deterministic v2 <c>handover_id</c> values
    /// across both <c>kanizu.station-shell</c> and <c>kanizu.vertical-circulation</c> documents.
    /// </summary>
    public readonly struct HandoverIdElement
    {
        public HandoverIdElement(string kind, string syncKey, IReadOnlyDictionary<string, string>? hashes)
        {
            Kind = kind ?? string.Empty;
            SyncKey = syncKey ?? string.Empty;
            Hashes = hashes;
        }

        public string Kind { get; }

        public string SyncKey { get; }

        public IReadOnlyDictionary<string, string>? Hashes { get; }
    }

    public static bool IsValidFacetHash(string? value)
    {
        if (string.IsNullOrEmpty(value) || value!.Length != HashHexLength)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool isLowerHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isLowerHex)
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidHandoverId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value!.Length != 2 + HashHexLength)
        {
            return false;
        }

        return value[0] == 'h'
            && value[1] == ':'
            && IsValidFacetHash(value.Substring(2));
    }

    /// <summary>
    /// Computes the deterministic <c>h:&lt;16-hex&gt;</c> <c>handover_id</c> matching Kanizu's
    /// <c>compute_handover_id</c> in <c>handover_v2.rs</c>.
    /// </summary>
    public static string ComputeHandoverId(
        string schema,
        string model,
        ulong seq,
        uint epsg,
        IReadOnlyList<VerticalHandoverV2Element> elements,
        IReadOnlyList<string> suppressed)
    {
        if (elements is null || elements.Count == 0)
        {
            return ComputeHandoverId(schema, model, seq, epsg, Array.Empty<HandoverIdElement>(), suppressed);
        }

        HandoverIdElement[] entries = new HandoverIdElement[elements.Count];
        for (int i = 0; i < elements.Count; i++)
        {
            VerticalHandoverV2Element el = elements[i];
            entries[i] = new HandoverIdElement(
                el?.Kind ?? string.Empty,
                el?.Sync?.Key ?? string.Empty,
                el?.Sync?.Hashes);
        }

        return ComputeHandoverId(schema, model, seq, epsg, entries, suppressed);
    }

    /// <summary>
    /// Computes the deterministic <c>h:&lt;16-hex&gt;</c> <c>handover_id</c> matching Kanizu's
    /// <c>compute_handover_id</c> in <c>handover_v2.rs</c> for any v2 handover document.
    /// </summary>
    public static string ComputeHandoverId(
        string schema,
        string model,
        ulong seq,
        uint epsg,
        IReadOnlyList<HandoverIdElement> elements,
        IReadOnlyList<string> suppressed)
    {
        using IncrementalHashBuffer buffer = new IncrementalHashBuffer();
        buffer.AppendUtf8(schema ?? string.Empty);
        buffer.AppendByte(0);
        buffer.AppendUtf8(model ?? string.Empty);
        buffer.AppendByte(0);
        buffer.AppendUInt64LittleEndian(seq);
        buffer.AppendUInt32LittleEndian(epsg);

        if (elements != null)
        {
            for (int i = 0; i < elements.Count; i++)
            {
                HandoverIdElement el = elements[i];
                buffer.AppendUtf8(el.Kind ?? string.Empty);
                buffer.AppendByte((byte)':');
                buffer.AppendUtf8(el.SyncKey ?? string.Empty);
                buffer.AppendByte((byte)':');
                if (el.Hashes != null)
                {
                    foreach (KeyValuePair<string, string> kvp in SortByUtf8Key(el.Hashes))
                    {
                        buffer.AppendUtf8(kvp.Key);
                        buffer.AppendByte((byte)'=');
                        buffer.AppendUtf8(kvp.Value ?? string.Empty);
                        buffer.AppendByte((byte)';');
                    }
                }

                buffer.AppendByte((byte)'\n');
            }
        }

        if (suppressed != null)
        {
            for (int i = 0; i < suppressed.Count; i++)
            {
                buffer.AppendByte((byte)'-');
                buffer.AppendUtf8(suppressed[i] ?? string.Empty);
                buffer.AppendByte((byte)'\n');
            }
        }

        byte[] digest = buffer.ComputeSha256();
        return "h:" + FormatHexPrefix(digest, HashHexLength);
    }

    internal static int CompareUtf8Ordinal(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        if (left is null)
        {
            return -1;
        }

        if (right is null)
        {
            return 1;
        }

        byte[] a = Encoding.UTF8.GetBytes(left);
        byte[] b = Encoding.UTF8.GetBytes(right);
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            int cmp = a[i].CompareTo(b[i]);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    private static List<KeyValuePair<string, TValue>> SortByUtf8Key<TValue>(IEnumerable<KeyValuePair<string, TValue>> pairs)
    {
        List<KeyValuePair<string, TValue>> list = new List<KeyValuePair<string, TValue>>(pairs);
        list.Sort((a, b) => CompareUtf8Ordinal(a.Key, b.Key));
        return list;
    }

    private static void WriteCanonical(JToken token, string fieldName, StringBuilder sb)
    {
        switch (token.Type)
        {
            case JTokenType.Null:
            case JTokenType.Undefined:
                sb.Append("null");
                break;

            case JTokenType.Boolean:
                sb.Append(token.Value<bool>() ? "true" : "false");
                break;

            case JTokenType.String:
                WriteEscapedJsonString(token.Value<string>() ?? string.Empty, sb);
                break;

            case JTokenType.Integer:
                if (IsLengthField(fieldName))
                {
                    long quantized = QuantizeLengthMeters(token.Value<double>(), fieldName);
                    sb.Append(quantized.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    JValue intVal = (JValue)token;
                    if (intVal.Value is ulong u)
                    {
                        sb.Append(u.ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(Convert.ToInt64(intVal.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                    }
                }

                break;

            case JTokenType.Float:
                double d = token.Value<double>();
                if (double.IsNaN(d) || double.IsInfinity(d))
                {
                    throw new InvalidOperationException($"Non-finite number under field '{fieldName}'.");
                }

                if (IsLengthField(fieldName))
                {
                    long quantized = QuantizeLengthMeters(d, fieldName);
                    sb.Append(quantized.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    if (Math.Truncate(d) != d)
                    {
                        throw new InvalidOperationException(
                            $"Non-integer number {d.ToString(CultureInfo.InvariantCulture)} under non-length field '{fieldName}'.");
                    }

                    if (d >= long.MinValue && d < long.MaxValue)
                    {
                        sb.Append(((long)d).ToString(CultureInfo.InvariantCulture));
                    }
                    else if (d >= 0d && d < ulong.MaxValue)
                    {
                        sb.Append(((ulong)d).ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"Non-integer number {d.ToString(CultureInfo.InvariantCulture)} under non-length field '{fieldName}'.");
                    }
                }

                break;

            case JTokenType.Array:
                sb.Append('[');
                JArray arr = (JArray)token;
                for (int i = 0; i < arr.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    WriteCanonical(arr[i], fieldName, sb);
                }

                sb.Append(']');
                break;

            case JTokenType.Object:
                sb.Append('{');
                JObject obj = (JObject)token;
                List<JProperty> props = new List<JProperty>(obj.Properties());
                props.Sort((a, b) => CompareUtf8Ordinal(a.Name, b.Name));
                for (int i = 0; i < props.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    WriteEscapedJsonString(props[i].Name, sb);
                    sb.Append(':');
                    WriteCanonical(props[i].Value, props[i].Name, sb);
                }

                sb.Append('}');
                break;

            default:
                throw new InvalidOperationException($"Unsupported JSON token type '{token.Type}' under field '{fieldName}'.");
        }
    }

    private static void WriteEscapedJsonString(string value, StringBuilder sb)
    {
        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            switch (ch)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append("\\u");
                        sb.Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }

        sb.Append('"');
    }

    private static string FormatHexPrefix(byte[] digest, int hexLen)
    {
        int byteCount = hexLen / 2;
        char[] chars = new char[hexLen];
        const string Hex = "0123456789abcdef";
        for (int i = 0; i < byteCount; i++)
        {
            byte b = digest[i];
            chars[i * 2] = Hex[b >> 4];
            chars[(i * 2) + 1] = Hex[b & 0x0F];
        }

        return new string(chars);
    }

    private sealed class IncrementalHashBuffer : IDisposable
    {
        private readonly System.IO.MemoryStream _stream = new System.IO.MemoryStream(512);

        public void AppendUtf8(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(text);
            _stream.Write(bytes, 0, bytes.Length);
        }

        public void AppendByte(byte b)
        {
            _stream.WriteByte(b);
        }

        public void AppendUInt32LittleEndian(uint value)
        {
            _stream.WriteByte((byte)(value & 0xFF));
            _stream.WriteByte((byte)((value >> 8) & 0xFF));
            _stream.WriteByte((byte)((value >> 16) & 0xFF));
            _stream.WriteByte((byte)((value >> 24) & 0xFF));
        }

        public void AppendUInt64LittleEndian(ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
            {
                _stream.WriteByte((byte)((value >> shift) & 0xFF));
            }
        }

        public byte[] ComputeSha256()
        {
            using SHA256 sha = SHA256.Create();
            return sha.ComputeHash(_stream.ToArray());
        }

        public void Dispose()
        {
            _stream.Dispose();
        }
    }
}
