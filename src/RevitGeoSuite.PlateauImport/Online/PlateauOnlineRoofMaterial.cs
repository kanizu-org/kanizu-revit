using System;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitGeoSuite.PlateauImport.Online;

/// <summary>
/// Neutral roof material for detailed online buildings, kept apart from
/// <see cref="PlateauImportMaterialFactory"/>. An existing material with the same name is reused
/// unchanged, so a user's edits to it survive re-imports.
/// </summary>
internal static class PlateauOnlineRoofMaterial
{
    internal const string Name = "PLATEAU Building Roofs";

    internal static ElementId FindOrCreate(Document document)
    {
        Material? existing = new FilteredElementCollector(document)
            .OfClass(typeof(Material))
            .Cast<Material>()
            .FirstOrDefault(material => string.Equals(material.Name, Name, StringComparison.Ordinal));
        if (existing is not null) return existing.Id;

        ElementId id = Material.Create(document, Name);
        if (document.GetElement(id) is not Material created) return ElementId.InvalidElementId;
        created.Color = new Color(168, 170, 172);
        created.UseRenderAppearanceForShading = false;
        created.Transparency = 0;
        return id;
    }
}
