using System;
using System.Collections.Generic;
using System.IO;

namespace RevitGeoSuite.PlateauImport;

/// <summary>
/// Tokenizes the whitespace-separated numbers of a gml:pos or gml:posList.
/// </summary>
internal static class GmlCoordinateText
{
    /// <summary>
    /// Most numbers one coordinate list may hold: one million 3D points. Real PLATEAU and
    /// Kiban rings are orders of magnitude smaller; a longer list is rejected, not truncated.
    /// </summary>
    public const int MaxValuesPerList = 3_000_000;

    // Beyond this the value is already infinite or zero, and more digits would overflow.
    private const int MaxExponent = 1_000;

    public static List<double> ParseDoubleValues(string rawText)
    {
        List<double> values = new List<double>();
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return values;
        }

        int index = 0;
        while (TryReadNextDouble(rawText, ref index, out double value))
        {
            if (values.Count == MaxValuesPerList)
            {
                throw new InvalidDataException($"A GML coordinate list holds more than {MaxValuesPerList} numbers.");
            }

            values.Add(value);
        }

        return values;
    }

    private static bool TryReadNextDouble(string rawText, ref int index, out double value)
    {
        int length = rawText.Length;
        while (index < length && char.IsWhiteSpace(rawText[index]))
        {
            index++;
        }

        if (index >= length)
        {
            value = 0d;
            return false;
        }

        bool isNegative = false;
        if (rawText[index] == '+' || rawText[index] == '-')
        {
            isNegative = rawText[index] == '-';
            index++;
        }

        double integerPart = 0d;
        bool hasDigits = false;
        while (index < length && char.IsDigit(rawText[index]))
        {
            hasDigits = true;
            integerPart = (integerPart * 10d) + (rawText[index] - '0');
            index++;
        }

        double fractionalPart = 0d;
        double divisor = 1d;
        if (index < length && rawText[index] == '.')
        {
            index++;
            while (index < length && char.IsDigit(rawText[index]))
            {
                hasDigits = true;
                fractionalPart = (fractionalPart * 10d) + (rawText[index] - '0');
                divisor *= 10d;
                index++;
            }
        }

        if (!hasDigits)
        {
            throw new FormatException("Encountered an invalid coordinate token while parsing GML geometry.");
        }

        int exponent = 0;
        bool exponentNegative = false;
        if (index < length && (rawText[index] == 'e' || rawText[index] == 'E'))
        {
            index++;
            if (index < length && (rawText[index] == '+' || rawText[index] == '-'))
            {
                exponentNegative = rawText[index] == '-';
                index++;
            }

            bool hasExponentDigits = false;
            while (index < length && char.IsDigit(rawText[index]))
            {
                hasExponentDigits = true;
                if (exponent < MaxExponent)
                {
                    exponent = (exponent * 10) + (rawText[index] - '0');
                }

                index++;
            }

            if (!hasExponentDigits)
            {
                throw new FormatException("Encountered an invalid exponent while parsing GML geometry.");
            }
        }

        if (index < length && !char.IsWhiteSpace(rawText[index]))
        {
            throw new FormatException("Encountered an invalid character while parsing GML geometry.");
        }

        double parsed = integerPart + (fractionalPart / divisor);
        if (exponent != 0)
        {
            parsed *= Math.Pow(10d, exponentNegative ? -exponent : exponent);
        }

        value = isNegative ? -parsed : parsed;
        return true;
    }
}
