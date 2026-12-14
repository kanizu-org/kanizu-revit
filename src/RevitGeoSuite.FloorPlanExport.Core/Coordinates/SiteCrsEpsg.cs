using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Coordinates;

/// <summary>
/// The EPSG code Revit's site coordinate system names: its id, else the authority of the CRS its WKT
/// definition describes. A WKT CRS nests the authorities of its parts (ellipsoid, datum, base CRS,
/// units) before its own, so only the authority of the outermost object counts, and none is guessed
/// when that object names none.
/// </summary>
public static class SiteCrsEpsg
{
    private const int MaxDepth = 64;

    public static int? TryResolve(string? siteCoordinateSystemId, string? siteCoordinateSystemDefinition)
    {
        if (JapanPlaneRectangular.TryResolveEpsg(siteCoordinateSystemId, out int idEpsg))
        {
            return idEpsg;
        }

        return TryReadOuterEpsg(siteCoordinateSystemDefinition);
    }

    /// <summary>
    /// The EPSG code in the <c>AUTHORITY</c> (WKT1) or <c>ID</c> (WKT2) of the outermost WKT object,
    /// or null when the text is not one whole WKT object or that object names no single EPSG code.
    /// </summary>
    private static int? TryReadOuterEpsg(string? wkt)
    {
        WktReader reader = new(wkt ?? string.Empty);
        if (!reader.TryReadObject(0, out WktObject? root) || !reader.AtEnd || IsAuthority(root!.Keyword))
        {
            return null;
        }

        List<int?> codes = root.Values
            .Select(value => value.Object)
            .Where(child => child != null && IsAuthority(child.Keyword) && child.Values.Count >= 2 &&
                            string.Equals(child.Values[0].Text, "EPSG", StringComparison.OrdinalIgnoreCase))
            .Select(authority => ParseCode(authority!.Values[1]))
            .Distinct()
            .ToList();
        return codes.Count == 1 ? codes[0] : null;
    }

    private static bool IsAuthority(string keyword) =>
        string.Equals(keyword, "AUTHORITY", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(keyword, "ID", StringComparison.OrdinalIgnoreCase);

    private static int? ParseCode(WktValue value)
    {
        string? text = (value.Text ?? value.Token)?.Trim();
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int code) && code > 0 ? code : null;
    }

    private sealed class WktObject
    {
        public WktObject(string keyword, List<WktValue> values)
        {
            Keyword = keyword;
            Values = values;
        }

        public string Keyword { get; }

        public List<WktValue> Values { get; }
    }

    /// <summary>One value of a WKT object: a quoted text, a bare number or enumeration, or a nested object.</summary>
    private readonly struct WktValue
    {
        public WktValue(string? text, string? token, WktObject? @object)
        {
            Text = text;
            Token = token;
            Object = @object;
        }

        public string? Text { get; }

        public string? Token { get; }

        public WktObject? Object { get; }
    }

    private sealed class WktReader
    {
        private readonly string _text;
        private int _position;

        public WktReader(string text) => _text = text;

        public bool AtEnd
        {
            get
            {
                SkipWhitespace();
                return _position == _text.Length;
            }
        }

        public bool TryReadObject(int depth, out WktObject? result)
        {
            result = null;
            SkipWhitespace();
            string keyword = ReadWord();
            if (keyword.Length == 0 || !char.IsLetter(keyword[0]) || depth > MaxDepth)
            {
                return false;
            }

            SkipWhitespace();
            char close = Peek() switch
            {
                '[' => ']',
                '(' => ')',
                _ => '\0',
            };
            if (close == '\0')
            {
                return false;
            }

            _position++;
            List<WktValue> values = new();
            while (true)
            {
                if (!TryReadValue(depth, out WktValue value))
                {
                    return false;
                }

                values.Add(value);
                SkipWhitespace();
                char next = Peek();
                _position++;
                if (next == close)
                {
                    result = new WktObject(keyword, values);
                    return true;
                }

                if (next != ',')
                {
                    return false;
                }
            }
        }

        private bool TryReadValue(int depth, out WktValue value)
        {
            value = default;
            SkipWhitespace();
            if (Peek() == '"')
            {
                string? text = ReadQuoted();
                value = new WktValue(text, null, null);
                return text != null;
            }

            int start = _position;
            string word = ReadWord();
            SkipWhitespace();
            if (word.Length > 0 && char.IsLetter(word[0]) && Peek() is '[' or '(')
            {
                _position = start;
                bool read = TryReadObject(depth + 1, out WktObject? child);
                value = new WktValue(null, null, child);
                return read;
            }

            value = new WktValue(null, word, null);
            return word.Length > 0;
        }

        /// <summary>A quoted text, with a doubled quote read as one, or null when it never closes.</summary>
        private string? ReadQuoted()
        {
            _position++;
            System.Text.StringBuilder text = new();
            while (_position < _text.Length)
            {
                char c = _text[_position++];
                if (c != '"')
                {
                    text.Append(c);
                }
                else if (Peek() == '"')
                {
                    text.Append('"');
                    _position++;
                }
                else
                {
                    return text.ToString();
                }
            }

            return null;
        }

        /// <summary>A keyword, number or enumeration: everything up to a delimiter.</summary>
        private string ReadWord()
        {
            int start = _position;
            while (_position < _text.Length && !char.IsWhiteSpace(_text[_position]) && _text[_position] is not ('[' or ']' or '(' or ')' or ',' or '"'))
            {
                _position++;
            }

            return _text.Substring(start, _position - start);
        }

        private void SkipWhitespace()
        {
            while (_position < _text.Length && char.IsWhiteSpace(_text[_position]))
            {
                _position++;
            }
        }

        private char Peek() => _position < _text.Length ? _text[_position] : '\0';
    }
}
