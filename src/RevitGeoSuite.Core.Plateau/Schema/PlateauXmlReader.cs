using System.IO;
using System.Xml;

namespace RevitGeoSuite.Core.Plateau.Schema;

/// <summary>
/// Creates forward-only readers for PLATEAU CityGML, GSI Kiban GML and codelist files.
/// The files come from downloads and user folders, so a document type declaration is
/// rejected outright: no entity expansion and no external resolution are possible.
/// </summary>
public static class PlateauXmlReader
{
    public static XmlReaderSettings CreateSettings(bool ignoreWhitespace)
    {
        return new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreWhitespace = ignoreWhitespace,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CloseInput = false
        };
    }

    public static XmlReader Create(Stream stream, string baseUri)
    {
        return XmlReader.Create(stream, CreateSettings(ignoreWhitespace: true), baseUri);
    }
}
