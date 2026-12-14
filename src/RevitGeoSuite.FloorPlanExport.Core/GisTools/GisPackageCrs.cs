using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace RevitGeoSuite.FloorPlanExport.Core.GisTools;

/// <summary>
/// The CRS a package's GeoPackages are written in, read from every geometry layer, so the package
/// manifest's <c>crs.gisEpsg</c> names the CRS Kanizu will read and never one that was only configured.
/// </summary>
public static class GisPackageCrs
{
    /// <summary>
    /// Returns <paramref name="exportedEpsg"/> when every geometry layer of every GeoPackage at the
    /// top of <paramref name="gisDirectory"/> (the files the manifest lists) declares it as its EPSG
    /// code. A folder without a GeoPackage has nothing to label and returns it unchanged. A
    /// GeoPackage without any geometry layer is refused: it states no CRS at all.
    /// </summary>
    /// <param name="gisDirectory">The package's <c>gis/</c> folder.</param>
    /// <param name="exportedEpsg">The EPSG code the export wrote its GeoPackages in.</param>
    /// <exception cref="InvalidDataException">
    /// A GeoPackage cannot be read, has no geometry layer, has a geometry layer in another CRS or in
    /// one without an EPSG code, or the export did not say which CRS it wrote.
    /// </exception>
    public static int Verify(string gisDirectory, int exportedEpsg)
    {
        if (string.IsNullOrWhiteSpace(gisDirectory))
        {
            throw new ArgumentException("A GIS folder is required.", nameof(gisDirectory));
        }

        if (!Directory.Exists(gisDirectory))
        {
            return exportedEpsg;
        }

        List<string> files = Directory
            .EnumerateFiles(gisDirectory, "*.gpkg", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count == 0)
        {
            return exportedEpsg;
        }

        if (exportedEpsg <= 0)
        {
            throw new InvalidDataException(
                $"The GIS export did not say which CRS it wrote {Path.GetFileName(files[0])} in, so the package is not published with a CRS it may not have.");
        }

        foreach (string file in files)
        {
            List<(string Layer, int SrsId, int? Epsg)> layers = ReadLayers(file);
            if (layers.Count == 0)
            {
                // The export writes at least one geometry layer into every GeoPackage it makes.
                throw new InvalidDataException(
                    $"{Path.GetFileName(file)} declares no geometry layer, so it states no CRS and is not one this export wrote. The package is not published; remove the file from the GIS folder and send again.");
            }

            foreach ((string layer, int srsId, int? epsg) in layers)
            {
                if (epsg != exportedEpsg)
                {
                    string found = epsg.HasValue ? $"EPSG:{epsg.Value}" : $"srs {srsId}, which names no EPSG code";
                    throw new InvalidDataException(
                        $"{Path.GetFileName(file)} layer \"{layer}\" is in {found}, but the export wrote EPSG:{exportedEpsg}. The package is not published, so no CRS is claimed for it that its layers do not have.");
                }
            }
        }

        return exportedEpsg;
    }

    private static List<(string Layer, int SrsId, int? Epsg)> ReadLayers(string file)
    {
        var layers = new List<(string, int, int?)>();
        try
        {
            SqliteConnectionStringBuilder builder = new()
            {
                DataSource = file,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            };
            using SqliteConnection connection = new(builder.ConnectionString);
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText =
                @"SELECT gc.table_name, gc.srs_id, srs.organization, srs.organization_coordsys_id
                  FROM gpkg_geometry_columns gc
                  LEFT JOIN gpkg_spatial_ref_sys srs ON srs.srs_id = gc.srs_id
                  ORDER BY gc.table_name;";
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                string layer = reader.GetString(0);
                int srsId = reader.GetInt32(1);
                bool isEpsg = !reader.IsDBNull(2)
                    && string.Equals(reader.GetString(2).Trim(), "EPSG", StringComparison.OrdinalIgnoreCase)
                    && !reader.IsDBNull(3)
                    && reader.GetInt32(3) > 0;
                layers.Add((layer, srsId, isEpsg ? reader.GetInt32(3) : (int?)null));
            }
        }
        catch (SqliteException ex)
        {
            throw new InvalidDataException(
                $"{Path.GetFileName(file)} could not be read as a GeoPackage, so its CRS is unknown: {ex.Message}", ex);
        }

        return layers;
    }
}
