using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using RevitGeoSuite.FloorPlanExport.Core.Models;

namespace RevitGeoSuite.FloorPlanExport.Core.GisTools;

/// <summary>One Revit-owned field someone changed in the GDB, as Kanizu records it.</summary>
public sealed class GisDriftRow
{
    public GisDriftRow(
        string revitKey,
        string uniqueId,
        string layer,
        string field,
        string parameter,
        string guid,
        string binding,
        string label,
        string revit,
        string gdb,
        string @base,
        bool conflict,
        string gdbCategory = "",
        string gdbRestriction = "")
        : this(
            revitKey,
            uniqueId,
            layer,
            field,
            parameter,
            guid,
            binding,
            label,
            revit,
            gdb,
            @base,
            conflict,
            gdbCategory,
            gdbRestriction,
            suppliedUniqueId: uniqueId)
    {
    }

    internal GisDriftRow(
        string revitKey,
        string uniqueId,
        string layer,
        string field,
        string parameter,
        string guid,
        string binding,
        string label,
        string revit,
        string gdb,
        string @base,
        bool conflict,
        string gdbCategory,
        string gdbRestriction,
        string suppliedUniqueId)
    {
        RevitKey = revitKey;
        UniqueId = uniqueId;
        SuppliedUniqueId = suppliedUniqueId ?? string.Empty;
        Layer = layer;
        Field = field;
        Parameter = parameter;
        Guid = guid;
        Binding = binding;
        Label = label;
        Revit = revit;
        Gdb = gdb;
        Base = @base;
        Conflict = conflict;
        GdbCategory = gdbCategory ?? string.Empty;
        GdbRestriction = gdbRestriction ?? string.Empty;
    }

    public string RevitKey { get; }

    public string UniqueId { get; }

    /// <summary>The exact uniqueId supplied before any :ms&lt;BaseLevelId&gt; stripping, for qualifier validation.</summary>
    internal string SuppliedUniqueId { get; }

    /// <summary>unit, fixture, level, ...</summary>
    public string Layer { get; }

    public string Field { get; }

    /// <summary>The station field's own parameter, empty for a core field.</summary>
    public string Parameter { get; }

    public string Guid { get; }

    /// <summary>"instance" or "type" for a station field's parameter.</summary>
    public string Binding { get; }

    public string Label { get; }

    /// <summary>The value the export wrote.</summary>
    public string Revit { get; }

    /// <summary>The value the GDB holds now.</summary>
    public string Gdb { get; }

    /// <summary>The value at the last apply.</summary>
    public string Base { get; }

    /// <summary>True when Revit changed the field too since the last apply.</summary>
    public bool Conflict { get; }

    /// <summary>
    /// For a unit's category: the GDB's station code (walkway_sta, store) as the Revit category it
    /// comes from. Kanizu works it out from its station code table, so this tool keeps no copy.
    /// </summary>
    public string GdbCategory { get; }

    /// <summary>With <see cref="GdbCategory"/>: the floor type restriction the code needs (rachi_nai, rachi_gai), or empty.</summary>
    public string GdbRestriction { get; }

    public string Describe() => $"{Layer} {(Label.Length > 0 ? Label : UniqueId)} {Field}";
}

public sealed class GisDriftFile
{
    public GisDriftFile(
        string model,
        string appliedVersion,
        IReadOnlyList<GisDriftRow> rows,
        int epsg = 0,
        IReadOnlyList<GisDriftShape>? shapes = null)
    {
        Model = model;
        AppliedVersion = appliedVersion;
        Rows = rows;
        Epsg = epsg;
        Shapes = shapes ?? Array.Empty<GisDriftShape>();
    }

    public string Model { get; }

    public string AppliedVersion { get; }

    public IReadOnlyList<GisDriftRow> Rows { get; }

    /// <summary>The CRS of every <see cref="GisDriftShape.Outline"/>: the export's, so the model's project CRS. 0 when Kanizu knew none, and then no shape has an outline.</summary>
    public int Epsg { get; }

    /// <summary>The units whose shape the GDB changed, with the GDB's outline.</summary>
    public IReadOnlyList<GisDriftShape> Shapes { get; }
}

/// <summary>
/// One unit whose shape someone changed in the GDB, as Kanizu records it. The rows of one split or
/// merge share a <see cref="Group"/>, the key of the element that keeps its row; in a split, every
/// piece still carries that key until Revit makes the new floors and the next apply writes theirs.
/// </summary>
public sealed class GisDriftShape
{
    public GisDriftShape(
        string edit,
        string revitKey,
        string uniqueId,
        string layer,
        string label,
        string levelId,
        string group,
        bool keeps,
        IReadOnlyList<IReadOnlyList<IReadOnlyList<(double X, double Y)>>> outline,
        string gdbName = "",
        string gdbAltName = "",
        string gdbCategory = "",
        string gdbRestriction = "")
        : this(
            edit,
            revitKey,
            uniqueId,
            layer,
            label,
            levelId,
            group,
            keeps,
            outline,
            gdbName,
            gdbAltName,
            gdbCategory,
            gdbRestriction,
            suppliedUniqueId: uniqueId)
    {
    }

    internal GisDriftShape(
        string edit,
        string revitKey,
        string uniqueId,
        string layer,
        string label,
        string levelId,
        string group,
        bool keeps,
        IReadOnlyList<IReadOnlyList<IReadOnlyList<(double X, double Y)>>> outline,
        string gdbName,
        string gdbAltName,
        string gdbCategory,
        string gdbRestriction,
        string suppliedUniqueId)
    {
        GdbName = gdbName;
        GdbAltName = gdbAltName;
        GdbCategory = gdbCategory;
        GdbRestriction = gdbRestriction;
        Edit = edit;
        RevitKey = revitKey;
        UniqueId = uniqueId;
        SuppliedUniqueId = suppliedUniqueId ?? string.Empty;
        Layer = layer;
        Label = label;
        LevelId = levelId;
        Group = group;
        Keeps = keeps;
        Outline = outline;
    }

    /// <summary>One of <see cref="GisDrift.Reshaped"/>, <see cref="GisDrift.Deleted"/>, <see cref="GisDrift.Moved"/>, <see cref="GisDrift.HandDrawn"/>, <see cref="GisDrift.Split"/> or <see cref="GisDrift.Merged"/>.</summary>
    public string Edit { get; }

    /// <summary>Empty for a unit drawn by hand in the GDB.</summary>
    public string RevitKey { get; }

    public string UniqueId { get; }

    /// <summary>The exact uniqueId supplied before any :ms&lt;BaseLevelId&gt; stripping, for qualifier validation.</summary>
    internal string SuppliedUniqueId { get; }

    public string Layer { get; }

    public string Label { get; }

    /// <summary>The level of the GDB floor the outline is on; empty when no level of the model is paired with it.</summary>
    public string LevelId { get; }

    /// <summary>For a split or merge: the key of the element that keeps its row. Empty otherwise.</summary>
    public string Group { get; }

    /// <summary>For a split or merge: this row keeps the element (and its key). The other pieces of a split become new floors; the other units of a merge are deleted.</summary>
    public bool Keeps { get; }

    /// <summary>The GDB outline in <see cref="GisDriftFile.Epsg"/>: polygons, each a list of rings (the outer one first), each point X easting and Y northing whatever axis order the EPSG code names. Empty for a deleted unit and for the units a merge took in.</summary>
    public IReadOnlyList<IReadOnlyList<IReadOnlyList<(double X, double Y)>>> Outline { get; }

    /// <summary>Optional, on a split piece that becomes a new floor and on a hand-drawn unit: the GDB's <c>name</c>. Empty when Kanizu did not write it.</summary>
    public string GdbName { get; }

    /// <summary>Optional, as <see cref="GdbName"/>: the GDB's <c>alt_name</c>.</summary>
    public string GdbAltName { get; }

    /// <summary>Optional, as <see cref="GdbName"/>: the IMDF category, spelled as on category rows.</summary>
    public string GdbCategory { get; }

    /// <summary>Optional, as <see cref="GdbName"/>: the restriction, spelled as on category rows.</summary>
    public string GdbRestriction { get; }

    public string Describe() => $"{Layer} {(Label.Length > 0 ? Label : UniqueId)} {Edit}";
}

/// <summary>One parameter to set on one element: the GDB's value, accepted into Revit.</summary>
public sealed class GisDriftChange
{
    public GisDriftChange(
        GisDriftRow row,
        string parameter,
        string binding,
        string oldValue,
        string newValue,
        IReadOnlyList<GisDriftRow>? rows = null)
    {
        Row = row;
        Rows = rows is { Count: > 0 } ? rows : new[] { row };
        Parameter = parameter;
        Binding = binding;
        OldValue = oldValue;
        NewValue = newValue;
    }

    public GisDriftRow Row { get; }

    /// <summary>
    /// Every drift row that maps to this element and parameter: usually just <see cref="Row"/>,
    /// and more than one when a split feature carries several GDB values for the same field.
    /// </summary>
    public IReadOnlyList<GisDriftRow> Rows { get; }

    public string UniqueId => Row.UniqueId;

    public string Parameter { get; }

    /// <summary><see cref="GisDrift.Instance"/> or <see cref="GisDrift.Type"/>.</summary>
    public string Binding { get; }

    public string OldValue { get; }

    public string NewValue { get; }

    public bool Conflict => Rows.Any(row => row.Conflict);

    public string Label()
    {
        string text = $"{Row.Describe()}: {Parameter} {(OldValue.Length > 0 ? OldValue : "(empty)")} to {(NewValue.Length > 0 ? NewValue : "(empty)")}";
        if (Binding == GisDrift.Type)
        {
            text += " (type parameter: every element of the type changes)";
        }

        if (Conflict)
        {
            text += " (also changed in Revit since the last apply)";
        }

        return text;
    }
}

/// <summary>
/// Review GDB edits: the values the station's GDB holds that this model's export does not. Kanizu
/// writes <c>gis-drift/&lt;model&gt;.gis-drift.json</c> into the station folder every time it applies
/// this model's GIS export to the GDB; each row is a Revit-owned field someone changed in the GDB.
/// Accepting a row writes the GDB's value into the Revit parameter the field comes from, so the
/// next export agrees and the GDB edit survives it. Rows the model already agrees with are left
/// out, so reading the file twice changes nothing the second time. The file also lists the units
/// whose shape the GDB changed (<see cref="GisDriftFile.Shapes"/>); <see cref="GisShapeEdits"/> plans
/// the ones the page applies. The format is described in docs/kanizu-link-contract.md.
/// </summary>
public static class GisDrift
{
    public const string Schema = "kanizu.gis-drift";
    public const int Version = 1;
    public const string Folder = "gis-drift";
    public const string Instance = "instance";
    public const string Type = "type";

    /// <summary>Shape edits (<see cref="GisDriftShape.Edit"/>): the GDB changed the outline.</summary>
    public const string Reshaped = "reshaped";

    /// <summary>The GDB deleted the unit.</summary>
    public const string Deleted = "deleted";

    /// <summary>The GDB moved the unit to another floor.</summary>
    public const string Moved = "moved";

    /// <summary>A unit drawn in the GDB that no element has.</summary>
    public const string HandDrawn = "handDrawn";

    /// <summary>The GDB cut the unit into several, one row per piece.</summary>
    public const string Split = "split";

    /// <summary>The GDB merged units into one: the one that keeps its row, then the ones it took in.</summary>
    public const string Merged = "merged";

    /// <summary>The floor type parameter that says which side of the ticket gates a unit is on.</summary>
    public const string RestrictionParameter = "gis_restriction";

    /// <summary>
    /// The Revit parameter behind each core field, for rows whose field has no parameter of its own
    /// in the field list. Fields Revit works out (geometry, ids, the level, the detail, opening and
    /// fixture categories, the level's name) are not here: a GDB edit to them can only be made again
    /// in Revit by hand. Kanizu reads a fixture's type as the GDB's category and a level's level_name
    /// as its name, so rows name those fields as the GDB does. A fixture's category only says it is a
    /// fixture (a ticket gate), so writing a GDB category into it would make the gate a unit. Nor is
    /// unit restrict: the GDB holds IMDF restrictions there (employeesonly), while the floor type's
    /// gis_restriction says which side of the ticket gates it is on and picks the station category
    /// code, so writing one into the other would change the unit's category.
    /// </summary>
    public static IReadOnlyDictionary<(string Layer, string Field), (string Parameter, string Binding)> CoreParameters { get; } =
        new Dictionary<(string, string), (string, string)>
        {
            [("unit", "name")] = ("name", Instance),
            [("unit", "alt_name")] = ("short_name", Instance),
            [("unit", "category")] = ("category", Instance),
            [("unit", "direction")] = ("gis_direction", Instance),
            [("fixture", "name")] = ("name", Instance),
            [("fixture", "alt_name")] = ("short_name", Instance),
            [("level", "short_name")] = ("short_name", Instance),
            [("level", "ordinal")] = ("ordinal", Instance),
        };

    /// <summary>The drift file's name for a model id, as Kanizu writes it.</summary>
    public static string FileName(string model) => SafeName(model) + ".gis-drift.json";

    /// <summary>A model id as Kanizu names its files: ASCII letters, digits and '-' kept, anything else '_'.</summary>
    public static string SafeName(string model)
    {
        StringBuilder safe = new();
        foreach (char character in model ?? string.Empty)
        {
            bool asciiLetterOrDigit = character < 128 && char.IsLetterOrDigit(character);
            safe.Append(asciiLetterOrDigit || character == '-' ? character : '_');
        }

        return safe.ToString();
    }

    /// <summary>The model key Kanizu files the drift under: the model id in lower case.</summary>
    public static string ModelKey(string? modelId) => GisToolStandard.Normalize(modelId).ToLowerInvariant();

    /// <summary>The drift file from its JSON text. Throws <see cref="FormatException"/> for another schema or version.</summary>
    public static GisDriftFile Parse(string text)
    {
        JToken data;
        try
        {
            // Dates stay text: a label or version that looks like a date must read back as written.
            using JsonTextReader reader = new(new StringReader(text ?? string.Empty)) { DateParseHandling = DateParseHandling.None };
            data = JToken.ReadFrom(reader);
            if (reader.Read())
            {
                throw new FormatException("The drift file has trailing content after its JSON root.");
            }
        }
        catch (JsonException error)
        {
            throw new FormatException($"The drift file is not JSON: {error.Message}", error);
        }

        if (data is not JObject root || root["schema"] is not JValue { Type: JTokenType.String } schemaToken || (string?)schemaToken.Value != Schema)
        {
            throw new FormatException($"The file is not a Kanizu drift file (schema {Schema}).");
        }

        JToken? version = root["version"];
        // Kanizu writes the version as an integer (a u32); a number equal to it, such as 1.0, is the same version.
        if (version is not JValue { Type: JTokenType.Integer or JTokenType.Float } number ||
            !TryFiniteDouble(number, out double versionNumber) ||
            versionNumber != Version)
        {
            throw new FormatException($"The drift file is version {version}; this tool reads version {Version}. Update Kanizu Revit.");
        }

        string model = StringField(root, "model", "root");
        string appliedVersion = StringField(root, "appliedVersion", "root");
        int epsg = OptionalEpsg(root);
        ValidateStringArray(root, "notPlaced");
        ValidateNotPlacedStops(root);
        ValidateStringArray(root, "gdbs");

        List<GisDriftRow> rows = new();
        JProperty? rowsProperty = root.Property("rows");
        if (rowsProperty is not null)
        {
            if (rowsProperty.Value is not JArray entries)
            {
                throw new FormatException("The drift file's rows field must be a JSON array.");
            }

            for (int index = 0; index < entries.Count; index++)
            {
                if (entries[index] is not JObject entry)
                {
                    throw new FormatException($"The drift file's rows[{index}] must be a JSON object.");
                }

                string context = $"rows[{index}]";
                string revitKey = StringField(entry, "revitKey", context);
                string uniqueId = StringField(entry, "uniqueId", context);
                string resolvedUniqueId = ResolveParsedUniqueId(revitKey, uniqueId);
                _ = StringField(entry, "levelId", context);
                rows.Add(new GisDriftRow(
                    revitKey,
                    resolvedUniqueId,
                    StringField(entry, "layer", context),
                    StringField(entry, "field", context),
                    StringField(entry, "parameter", context),
                    StringField(entry, "guid", context),
                    StringField(entry, "binding", context),
                    StringField(entry, "label", context),
                    OptionalStringField(entry, "revit", context),
                    OptionalStringField(entry, "gdb", context),
                    OptionalStringField(entry, "base", context),
                    BoolField(entry, "conflict", context),
                    OptionalStringField(entry, "gdbCategory", context),
                    OptionalStringField(entry, "gdbRestriction", context),
                    suppliedUniqueId: uniqueId));
            }
        }

        List<GisDriftShape> shapes = new();
        JProperty? shapesProperty = root.Property("shapes");
        if (shapesProperty is not null)
        {
            if (shapesProperty.Value is not JArray shapeEntries)
            {
                throw new FormatException("The drift file's shapes field must be a JSON array.");
            }

            for (int index = 0; index < shapeEntries.Count; index++)
            {
                if (shapeEntries[index] is not JObject entry)
                {
                    throw new FormatException($"The drift file's shapes[{index}] must be a JSON object.");
                }

                string context = $"shapes[{index}]";
                string revitKey = StringField(entry, "revitKey", context);
                string uniqueId = StringField(entry, "uniqueId", context);
                string resolvedUniqueId = ResolveParsedUniqueId(revitKey, uniqueId);
                shapes.Add(new GisDriftShape(
                    StringField(entry, "edit", context),
                    revitKey,
                    resolvedUniqueId,
                    StringField(entry, "layer", context),
                    StringField(entry, "label", context),
                    StringField(entry, "levelId", context),
                    StringField(entry, "group", context),
                    BoolField(entry, "keeps", context),
                    Polygons(entry["outline"], context),
                    OptionalStringField(entry, "gdbName", context),
                    OptionalStringField(entry, "gdbAltName", context),
                    OptionalStringField(entry, "gdbCategory", context),
                    OptionalStringField(entry, "gdbRestriction", context),
                    suppliedUniqueId: uniqueId));
            }
        }

        return new GisDriftFile(model, appliedVersion, rows, epsg, shapes);
    }

    /// <summary>Reads a drift file, with or without a byte order mark.</summary>
    public static GisDriftFile Read(string path)
    {
        using StreamReader reader = new(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>The Revit parameter and binding a row writes, or null when no parameter holds the field.</summary>
    public static (string Parameter, string Binding)? Target(GisDriftRow row)
    {
        if (row.Parameter.Length > 0)
        {
            return (row.Parameter, row.Binding == Type ? Type : Instance);
        }

        return CoreParameters.TryGetValue((row.Layer, row.Field), out (string Parameter, string Binding) target) ? target : null;
    }

    /// <summary>
    /// The changes accepting the drift would make, and the rows that cannot be written.
    /// <paramref name="current"/>(uniqueId, parameter, binding) returns the parameter's text in the
    /// model, or null when the element or the parameter is missing. A row the model already agrees
    /// with is left out. Conflicts come with the rest; the page leaves them unticked.
    /// </summary>
    public static (IReadOnlyList<GisDriftChange> Changes, IReadOnlyList<string> Problems) Plan(
        GisDriftFile driftFile,
        Func<string, string, string, string?> current,
        GisToolStandard standard)
    {
        List<string> problems = new();
        List<(string UniqueId, string Parameter, string Binding)> groupOrder = new();
        Dictionary<(string UniqueId, string Parameter, string Binding), List<(GisDriftRow Row, string NewValue, string OldValue)>> groups = new();
        foreach (GisDriftRow row in driftFile.Rows)
        {
            bool hasValidKey = RevitKey.TryParse(row.RevitKey, out _, out string keyUniqueId, out _);
            if (hasValidKey && !UniqueIdMatchesKey(row.SuppliedUniqueId, keyUniqueId))
            {
                string named = (row.SuppliedUniqueId ?? string.Empty).Trim();
                problems.Add($"{row.Describe()}: its uniqueId {named} is not the element its key names ({keyUniqueId.Trim()}). Nothing is written here.");
                continue;
            }

            string lookupUniqueId = hasValidKey
                ? RevitKey.BaseUniqueIdOf(row.UniqueId)
                : (row.UniqueId ?? string.Empty).Trim();
            (string Parameter, string Binding)? target = Target(row);
            if (target is null)
            {
                problems.Add($"{row.Describe()}: no Revit parameter holds this field; change it in Revit by hand (GDB: {(row.Gdb.Length > 0 ? row.Gdb : "(empty)")}).");
                continue;
            }

            (string parameter, string binding) = target.Value;
            string gdb = row.Gdb;
            if (row.GdbCategory.Length > 0)
            {
                gdb = row.GdbCategory;
                if (row.GdbRestriction.Length > 0)
                {
                    // Spelled as the export spells it, so RACHI_GAI agrees with rachi_gai.
                    string restriction = ImdfRestrictionNormalizer.FloorTypeRestriction(current(lookupUniqueId, RestrictionParameter, Type)) ?? string.Empty;
                    if (restriction != row.GdbRestriction)
                    {
                        problems.Add(
                            $"{row.Describe()}: the GDB's {row.Gdb} needs a floor type with {RestrictionParameter} {row.GdbRestriction} " +
                            $"(this one has {(restriction.Length > 0 ? restriction : "none")}); change the floor type in Revit by hand.");
                        continue;
                    }
                }
            }

            (string? value, string? problem) = ParameterTable.CheckValue(parameter, gdb, standard);
            if (problem != null)
            {
                problems.Add($"{row.Describe()}: {problem}");
                continue;
            }

            string? old = current(lookupUniqueId, parameter, binding);
            if (old is null)
            {
                problems.Add($"{row.Describe()}: the element or its {parameter} parameter is not in this model.");
                continue;
            }

            GisDriftRow plannedRow = string.Equals(lookupUniqueId, row.UniqueId, StringComparison.Ordinal)
                ? row
                : new GisDriftRow(
                    row.RevitKey,
                    lookupUniqueId,
                    row.Layer,
                    row.Field,
                    row.Parameter,
                    row.Guid,
                    row.Binding,
                    row.Label,
                    row.Revit,
                    row.Gdb,
                    row.Base,
                    row.Conflict,
                    row.GdbCategory,
                    row.GdbRestriction,
                    row.SuppliedUniqueId);

            (string UniqueId, string Parameter, string Binding) targetKey = (lookupUniqueId, parameter, binding);
            if (!groups.TryGetValue(targetKey, out List<(GisDriftRow Row, string NewValue, string OldValue)>? entries))
            {
                entries = new List<(GisDriftRow Row, string NewValue, string OldValue)>();
                groups[targetKey] = entries;
                groupOrder.Add(targetKey);
            }

            entries.Add((plannedRow, value!, old));
        }

        List<GisDriftChange> changes = new();
        foreach ((string lookupUniqueId, string parameter, string binding) in groupOrder)
        {
            List<(GisDriftRow Row, string NewValue, string OldValue)> entries = groups[(lookupUniqueId, parameter, binding)];
            List<string> distinctValues = new();
            foreach ((_, string candidateNew, _) in entries)
            {
                if (!distinctValues.Any(existing => Same(parameter, existing, candidateNew)))
                {
                    distinctValues.Add(candidateNew);
                }
            }

            if (distinctValues.Count > 1)
            {
                List<string> shown = distinctValues
                    .Select(v =>
                    {
                        string normalized = GisToolStandard.Normalize(v);
                        return normalized.Length > 0 ? normalized : "(empty)";
                    })
                    .OrderBy(v => v, StringComparer.Ordinal)
                    .ToList();
                bool hasConflict = entries.Any(item => item.Row.Conflict);
                string describe = entries.Select(item => item.Row.Describe()).OrderBy(d => d, StringComparer.Ordinal).First();
                string conflictNote = hasConflict ? " (also changed in Revit since the last apply)" : string.Empty;
                problems.Add(
                    $"{describe}: multiple differing GDB values ({string.Join(", ", shown)}) target the same Revit parameter {parameter} on {lookupUniqueId}{conflictNote}; change it in Revit by hand. Nothing is written here.");
                continue;
            }

            string agreedNew = entries[0].NewValue;
            if (entries.Count > 1 && entries.Skip(1).Any(item => !string.Equals(item.NewValue, agreedNew, StringComparison.Ordinal)))
            {
                agreedNew = GisToolStandard.Normalize(agreedNew);
            }

            if (Same(parameter, entries[0].OldValue, agreedNew))
            {
                continue;
            }

            changes.Add(new GisDriftChange(
                entries[0].Row,
                parameter,
                binding,
                entries[0].OldValue,
                agreedNew,
                entries.Select(item => item.Row).ToList().AsReadOnly()));
        }

        return (changes, problems);
    }

    /// <summary>
    /// The GDB edits that wait for this model: the value changes still planned, the rows that
    /// must be changed by hand (<see cref="Plan"/> lists each row at most once, as a change or a
    /// problem), and the shapes the model does not match yet. Zero once the model agrees with the file.
    /// </summary>
    public static int Waiting(IReadOnlyList<GisDriftChange> changes, IReadOnlyList<string> problems, ShapePlan shapes) =>
        changes.Count + problems.Count + shapes.Waiting;

    /// <summary>
    /// The planned changes the user chose, matched by element, parameter, binding, the Revit value
    /// they saw and the GDB value. A chosen change the plan no longer holds (the model or the drift
    /// file changed since the preview) is listed, not written.
    /// </summary>
    public static (IReadOnlyList<GisDriftChange> Changes, IReadOnlyList<string> Skipped) Accept(
        IReadOnlyList<GisDriftChange> planned,
        IEnumerable<(string UniqueId, string Parameter, string Binding, string OldValue, string NewValue, string Label)> accepted)
    {
        Dictionary<(string, string, string, string, string), GisDriftChange> byKey = new();
        foreach (GisDriftChange change in planned)
        {
            byKey[(change.UniqueId, change.Parameter, change.Binding, change.OldValue, change.NewValue)] = change;
        }

        List<GisDriftChange> changes = new();
        List<string> skipped = new();
        HashSet<(string, string, string, string, string)> seen = new();
        foreach ((string uniqueId, string parameter, string binding, string oldValue, string newValue, string label) in accepted)
        {
            (string, string, string, string, string) key = (uniqueId, parameter, binding, oldValue, newValue);
            if (!seen.Add(key))
            {
                continue;
            }

            if (byKey.TryGetValue(key, out GisDriftChange? change))
            {
                changes.Add(change);
            }
            else
            {
                skipped.Add($"Skipped {label}: the model or the drift file changed since the preview.");
            }
        }

        return (changes, skipped);
    }

    public static bool Same(string parameter, string old, string value)
    {
        if (ParameterTable.IntegerColumns.Contains(parameter))
        {
            if (string.IsNullOrWhiteSpace(old) && string.IsNullOrWhiteSpace(value))
            {
                return true;
            }

            return int.TryParse(old.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int left) &&
                   int.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int right) &&
                   left == right;
        }

        return GisToolStandard.Normalize(old) == GisToolStandard.Normalize(value);
    }

    /// <summary>A GeoJSON Polygon or MultiPolygon as polygons of rings; null/absent as none; malformed fails closed.</summary>
    private static IReadOnlyList<IReadOnlyList<IReadOnlyList<(double X, double Y)>>> Polygons(JToken? geometry, string context)
    {
        if (geometry is null || geometry.Type == JTokenType.Null)
        {
            return Array.Empty<IReadOnlyList<IReadOnlyList<(double X, double Y)>>>();
        }

        if (geometry is not JObject shape)
        {
            throw new FormatException($"The drift file's {context}.outline must be a GeoJSON object or null.");
        }

        string outlineContext = $"{context}.outline";
        string geometryType = StringField(shape, "type", outlineContext);
        JToken? coordinates = shape["coordinates"];
        if (geometryType == "Polygon")
        {
            return new[] { Rings(coordinates, $"{outlineContext}.coordinates") };
        }

        if (geometryType == "MultiPolygon")
        {
            if (coordinates is not JArray polygonTokens)
            {
                throw new FormatException($"The drift file's {outlineContext}.coordinates must be a JSON array.");
            }

            List<IReadOnlyList<IReadOnlyList<(double X, double Y)>>> polygons = new(polygonTokens.Count);
            for (int index = 0; index < polygonTokens.Count; index++)
            {
                polygons.Add(Rings(polygonTokens[index], $"{outlineContext}.coordinates[{index}]"));
            }

            return polygons;
        }

        throw new FormatException($"The drift file's {outlineContext} has unsupported geometry type '{geometryType}'.");
    }

    private static IReadOnlyList<IReadOnlyList<(double X, double Y)>> Rings(JToken? ringsToken, string context)
    {
        if (ringsToken is not JArray ringTokens)
        {
            throw new FormatException($"The drift file's {context} must be a JSON array of rings.");
        }

        List<IReadOnlyList<(double X, double Y)>> rings = new(ringTokens.Count);
        for (int ringIndex = 0; ringIndex < ringTokens.Count; ringIndex++)
        {
            if (ringTokens[ringIndex] is not JArray pointTokens)
            {
                throw new FormatException($"The drift file's {context}[{ringIndex}] must be a JSON array of points.");
            }

            List<(double X, double Y)> ring = new(pointTokens.Count);
            for (int pointIndex = 0; pointIndex < pointTokens.Count; pointIndex++)
            {
                if (pointTokens[pointIndex] is not JArray point ||
                    point.Count < 2 ||
                    !TryFiniteDouble(point[0], out double x) ||
                    !TryFiniteDouble(point[1], out double y))
                {
                    throw new FormatException($"The drift file's {context}[{ringIndex}][{pointIndex}] must be a finite [x, y] coordinate pair.");
                }

                ring.Add((x, y));
            }

            rings.Add(ring);
        }

        return rings;
    }

    /// <summary>
    /// Checks a supplied uniqueId against the key's UniqueId segment BEFORE stripping :ms&lt;BaseLevelId&gt;.
    /// Accepts empty/omitted, exact match (including exact :ms qualifier), or bare base UniqueId without :ms.
    /// </summary>
    internal static bool UniqueIdMatchesKey(string? suppliedUniqueId, string? keyUniqueId)
    {
        string named = (suppliedUniqueId ?? string.Empty).Trim();
        if (named.Length == 0)
        {
            return true;
        }

        string trimmedKeyUniqueId = (keyUniqueId ?? string.Empty).Trim();
        if (string.Equals(named, trimmedKeyUniqueId, StringComparison.Ordinal))
        {
            return true;
        }

        return !RevitKey.TrySplitMultistoryUniqueId(named, out _, out _) &&
               string.Equals(named, RevitKey.BaseUniqueIdOf(trimmedKeyUniqueId), StringComparison.Ordinal);
    }

    private static string ResolveParsedUniqueId(string revitKey, string rawUniqueId)
    {
        string trimmedRaw = (rawUniqueId ?? string.Empty).Trim();
        bool hasValidKey = RevitKey.TryParse(revitKey, out _, out string keyUniqueId, out _);
        if (trimmedRaw.Length == 0)
        {
            return hasValidKey ? RevitKey.BaseUniqueIdOf(keyUniqueId) : string.Empty;
        }

        if (hasValidKey && UniqueIdMatchesKey(trimmedRaw, keyUniqueId))
        {
            return RevitKey.BaseUniqueIdOf(keyUniqueId);
        }

        return trimmedRaw;
    }

    private static string StringField(JObject obj, string field, string context)
    {
        JProperty? property = obj.Property(field);
        if (property is null)
        {
            return string.Empty;
        }

        if (property.Value is not JValue { Type: JTokenType.String } value)
        {
            throw new FormatException($"The drift file's {context}.{field} must be a string.");
        }

        return (string)value.Value!;
    }

    private static string OptionalStringField(JObject obj, string field, string context)
    {
        JProperty? property = obj.Property(field);
        if (property is null || property.Value.Type == JTokenType.Null)
        {
            return string.Empty;
        }

        if (property.Value is not JValue { Type: JTokenType.String } value)
        {
            throw new FormatException($"The drift file's {context}.{field} must be a string or null.");
        }

        return (string)value.Value!;
    }

    private static bool BoolField(JObject obj, string field, string context)
    {
        JProperty? property = obj.Property(field);
        if (property is null)
        {
            return false;
        }

        if (property.Value is not JValue { Type: JTokenType.Boolean } value)
        {
            throw new FormatException($"The drift file's {context}.{field} must be a boolean.");
        }

        return (bool)value.Value!;
    }

    private static int OptionalEpsg(JObject root)
    {
        JProperty? property = root.Property("epsg");
        if (property is null || property.Value.Type == JTokenType.Null)
        {
            return 0;
        }

        if (property.Value is not JValue { Type: JTokenType.Integer } value ||
            !long.TryParse(Convert.ToString(value.Value, CultureInfo.InvariantCulture), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsed) ||
            parsed < 0 ||
            parsed > int.MaxValue)
        {
            throw new FormatException("The drift file's epsg must be a non-negative integer.");
        }

        return (int)parsed;
    }

    private static void ValidateStringArray(JObject root, string field)
    {
        JProperty? property = root.Property(field);
        if (property is null)
        {
            return;
        }

        if (property.Value is not JArray items)
        {
            throw new FormatException($"The drift file's {field} field must be a JSON array of strings.");
        }

        for (int index = 0; index < items.Count; index++)
        {
            if (items[index].Type != JTokenType.String)
            {
                throw new FormatException($"The drift file's {field}[{index}] must be a string.");
            }
        }
    }

    private static void ValidateNotPlacedStops(JObject root)
    {
        JProperty? property = root.Property("notPlacedStops");
        if (property is null)
        {
            return;
        }

        if (property.Value is not JArray items)
        {
            throw new FormatException("The drift file's notPlacedStops field must be a JSON array.");
        }

        for (int index = 0; index < items.Count; index++)
        {
            if (items[index] is not JObject stop)
            {
                throw new FormatException($"The drift file's notPlacedStops[{index}] must be a JSON object.");
            }

            string context = $"notPlacedStops[{index}]";
            _ = StringField(stop, "revitKey", context);
            _ = StringField(stop, "layer", context);
            _ = StringField(stop, "levelId", context);
        }
    }

    private static bool TryFiniteDouble(JToken? token, out double result)
    {
        result = 0d;
        if (token is not JValue { Type: JTokenType.Integer or JTokenType.Float } value)
        {
            return false;
        }

        string? text = Convert.ToString(value.Value, CultureInfo.InvariantCulture);
        if (text is null ||
            !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ||
            double.IsNaN(parsed) ||
            double.IsInfinity(parsed))
        {
            return false;
        }

        result = parsed;
        return true;
    }
}
