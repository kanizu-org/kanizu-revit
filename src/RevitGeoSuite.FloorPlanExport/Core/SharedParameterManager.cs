using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.Utilities;
using RevitGeoSuite.FloorPlanExport.Export;

namespace RevitGeoSuite.FloorPlanExport.Core;

public sealed class SharedParameterManager
{
    public const string ImdfIdParameterName = GisSharedParameters.Id;
    public const string ImdfLevelIdParameterName = GisSharedParameters.LevelId;
    public const string ImdfNameParameterName = GisSharedParameters.Name;
    public const string ImdfAltNameParameterName = GisSharedParameters.ShortName;
    public const string ImdfCategoryParameterName = GisSharedParameters.Category;
    public const string ImdfOrdinalParameterName = GisSharedParameters.Ordinal;

    private readonly Document _document;
    private readonly Autodesk.Revit.ApplicationServices.Application _application;

    public SharedParameterManager(Document document)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _application = _document.Application;
    }

    public Document Document => _document;

    /// <summary>
    /// Binds every parameter of the Kanizu GIS standard from the shipped shared parameter file, so
    /// every PC binds the same GUIDs. A parameter the model already has under another GUID (from the
    /// per-PC file older versions created) is kept, gets any missing categories, and is reported.
    /// </summary>
    /// <param name="extraParameters">
    /// Parameters a station's field list adds (<see cref="GisFieldList.ExtraParameters"/>). They are
    /// bound the same way, from a file that holds them beside the standard's.
    /// </param>
    public void EnsureParameters(ICollection<string> warnings, IReadOnlyList<GisParameterDefinition>? extraParameters = null)
    {
        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        List<GisParameterDefinition> definitions = GisSharedParameters.All.ToList();
        definitions.AddRange((extraParameters ?? Array.Empty<GisParameterDefinition>())
            .Where(extra => !GisSharedParameters.TryGet(extra.Name, out _)));
        string sharedParameterFile = definitions.Count == GisSharedParameters.All.Count
            ? WriteShippedSharedParameterFile()
            : WriteSharedParameterFile("KanizuGIS.SharedParameters.fields.txt", GisSharedParameters.ToSharedParameterFileText(definitions));
        string originalPath = _application.SharedParametersFilename;
        _application.SharedParametersFilename = sharedParameterFile;
        try
        {
            DefinitionFile? file = _application.OpenSharedParameterFile();
            DefinitionGroup? group = file?.Groups.get_Item(GisSharedParameters.GroupName);
            if (group == null)
            {
                warnings.Add($"Unable to open shared parameter file at '{sharedParameterFile}'.");
                return;
            }

            Dictionary<string, BoundParameter> bound = ReadBoundParameters();
            List<string> keptLegacy = new();
            foreach (GisParameterDefinition standard in definitions)
            {
                ExternalDefinition? definition = group.Definitions.get_Item(standard.Name) as ExternalDefinition;
                if (definition == null || definition.GUID != standard.Guid)
                {
                    warnings.Add($"The shipped shared parameter file has no definition '{standard.Name}' with GUID {standard.Guid}.");
                    continue;
                }

                if (bound.TryGetValue(standard.Name, out BoundParameter existing) && existing.Guid != standard.Guid)
                {
                    keptLegacy.Add(standard.Name);
                    ExtendExistingBinding(existing, standard, warnings);
                    continue;
                }

                EnsureBinding(definition, standard, existing, warnings);
            }

            AllowVaryBetweenGroups(definitions, warnings);

            if (keptLegacy.Count > 0)
            {
                warnings.Add(
                    $"This model keeps its own definitions of {string.Join(", ", keptLegacy)}, with GUIDs that differ from the shipped standard. " +
                    "They still export; Set up model reports them.");
            }
        }
        finally
        {
            _application.SharedParametersFilename = originalPath;
        }
    }

    /// <summary>
    /// Lets each instance parameter of the standard hold its own value in every group instance. An
    /// element's id, level and category are its own, not its group type's: aligned per group type,
    /// writing one on a group member edits the group, which Revit stops with a dialog when the type
    /// has one instance and refuses or copies to every instance when it has more. Turning it on keeps
    /// every value the model holds. A parameter Revit or another user keeps aligned is listed in
    /// <see cref="AlignedPerGroup"/> and warned about; nothing else changes.
    /// </summary>
    private void AllowVaryBetweenGroups(IEnumerable<GisParameterDefinition> definitions, ICollection<string> warnings)
    {
        // Every bound definition of each name: a model can bind two definitions named id (an old
        // project parameter beside a shared one), and an element may carry either.
        HashSet<string> names = new(GisSharedParameters.VaryByGroupInstance(definitions), StringComparer.Ordinal);
        DefinitionBindingMapIterator iterator = _document.ParameterBindings.ForwardIterator();
        List<InternalDefinition> aligned = new();
        while (iterator.MoveNext())
        {
            if (iterator.Key is InternalDefinition definition &&
                iterator.Current is InstanceBinding &&
                names.Contains(definition.Name) &&
                definition.GetDataType() != SpecTypeId.Int.Integer &&
                !definition.VariesAcrossGroups)
            {
                aligned.Add(definition);
            }
        }

        foreach (InternalDefinition definition in aligned)
        {
            string? refused = OwnedElsewhere(definition.Id);
            if (refused == null)
            {
                try
                {
                    definition.SetAllowVaryBetweenGroups(_document, true);
                    continue;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    refused = ex.Message;
                }
            }

            string line = GisSharedParameters.AlignedPerGroupLine(definition.Name, refused);
            if (!_alignedPerGroup.Contains(line))
            {
                _alignedPerGroup.Add(line);
                warnings.Add(line);
            }
        }
    }

    private readonly List<string> _alignedPerGroup = new();

    /// <summary>The instance parameters that still hold one value per group type, each with Revit's or the owner's reason.</summary>
    public IReadOnlyList<string> AlignedPerGroup => _alignedPerGroup;

    // Changing a definition another user borrowed, or one changed in central since the last reload,
    // fails at commit and takes the whole transaction back with it, so it is not tried.
    private string? OwnedElsewhere(ElementId id)
    {
        if (!_document.IsWorkshared)
        {
            return null;
        }

        if (WorksharingUtils.GetCheckoutStatus(_document, id) == CheckoutStatus.OwnedByOtherUser)
        {
            string owner = WorksharingUtils.GetWorksharingTooltipInfo(_document, id)?.Owner ?? "another user";
            return $"{owner} has borrowed it; ask them to synchronize and relinquish";
        }

        return WorksharingUtils.GetModelUpdatesStatus(_document, id) is ModelUpdatesStatus.UpdatedInCentral or ModelUpdatesStatus.DeletedInCentral
            ? "it changed in the central model; reload latest"
            : null;
    }

    public void EnsureLevelIds(IEnumerable<Level> levels, ICollection<string> warnings)
    {
        if (levels is null)
        {
            throw new ArgumentNullException(nameof(levels));
        }

        foreach (Level level in levels)
        {
            _ = GetOrCreateStringParameter(level, ImdfLevelIdParameterName, warnings);
        }
    }

    public void EnsureElementIds(IEnumerable<Element> elements, ICollection<string> warnings)
    {
        if (elements is null)
        {
            throw new ArgumentNullException(nameof(elements));
        }

        foreach (Element element in elements)
        {
            _ = GetOrCreateStringParameter(element, ImdfIdParameterName, warnings);
        }
    }

    /// <summary>
    /// Gives each copy that kept its original's id a new one. Revit numbers elements in the order it
    /// makes them, so the lowest element id among those sharing an id is the original: it keeps the
    /// id Kanizu knows, and every later copy, such as a placed group's member, gets its own. A grouped
    /// copy whose id holds one value per group type is left alone: a new value would reach every
    /// instance of the group, the original's too. So is a copy whose id is held by several legacy
    /// parameters, or by a read-only one. Each note says what the model holds afterwards.
    /// </summary>
    public void ReissueCopiedIds(IReadOnlyCollection<Element> elements, ICollection<string> warnings)
    {
        Dictionary<long, Element> byId = elements.ToDictionary(element => element.Id.Value);
        List<AuditIdValue> values = elements.Select(element => new AuditIdValue(element.Id.Value, GetOptionalStringParameter(element, ImdfIdParameterName) ?? string.Empty)).ToList();
        foreach (CopiedId copied in CopiedIds.Find(values))
        {
            Dictionary<long, string?> keptBecause = copied.Copies.ToDictionary(copy => copy, copy => WhyIdIsKept(byId[copy]));
            (IReadOnlyList<long> reissue, IReadOnlyList<long> kept) = CopiedIds.Split(copied, copy => keptBecause[copy] != null);
            foreach (IGrouping<string, long> because in kept.GroupBy(copy => keptBecause[copy]!, StringComparer.Ordinal))
            {
                warnings.Add(CopiedIds.StillSharedLine(copied, because.ToList(), because.Key));
            }

            foreach (long copy in reissue)
            {
                RegenerateElementId(byId[copy], warnings);
            }

            List<long> failed = reissue.Where(copy => !HoldsOtherId(byId[copy], copied.Id)).ToList();
            if (!HoldsId(byId[copied.Original], copied.Id))
            {
                warnings.Add($"Element {copied.Original}, the oldest with id {copied.Id}, no longer holds it after its copies got new ids. Check its id before Kanizu reads this export.");
            }

            List<long> reissued = reissue.Except(failed).ToList();
            if (reissued.Count > 0)
            {
                warnings.Add(CopiedIds.ReissuedLine(copied, reissued));
            }

            if (failed.Count > 0)
            {
                warnings.Add(CopiedIds.StillSharedLine(copied, failed, "Revit did not take a new id on them"));
            }
        }
    }

    // Asked of the parameter a new id would be written into, not the first definition by that name.
    private string? WhyIdIsKept(Element element)
    {
        (IdentityParameterValue value, Parameter? holder) = FindIdentityParameter(element, ImdfIdParameterName);
        if (holder == null)
        {
            return null;
        }

        if (element.GroupId != ElementId.InvalidElementId && !(holder.Definition is InternalDefinition { VariesAcrossGroups: true }))
        {
            return _alignedPerGroup.Count > 0
                ? string.Join(" ", _alignedPerGroup)
                : "their id holds one value per group type, so a new id would reach every copy of the group";
        }

        if (value.RewriteProblem != null)
        {
            return value.RewriteProblem;
        }

        return holder.IsReadOnly ? $"the '{ImdfIdParameterName}' parameter that holds it is read-only" : null;
    }

    private bool HoldsId(Element element, string id) =>
        string.Equals(GetOptionalStringParameter(element, ImdfIdParameterName), id, StringComparison.OrdinalIgnoreCase);

    private bool HoldsOtherId(Element element, string id) =>
        GetOptionalStringParameter(element, ImdfIdParameterName) is string held && !string.Equals(held, id, StringComparison.OrdinalIgnoreCase);

    public string GetOrCreateElementId(Element element, ICollection<string> warnings)
    {
        return GetOrCreateStringParameter(element, ImdfIdParameterName, warnings);
    }

    public string GetOrCreateLevelId(Level level, ICollection<string> warnings)
    {
        return GetOrCreateStringParameter(level, ImdfLevelIdParameterName, warnings);
    }

    public string? GetOptionalStringParameter(Element element, string parameterName)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (string.IsNullOrWhiteSpace(parameterName))
        {
            throw new ArgumentException("Parameter name is required.", nameof(parameterName));
        }

        return ReadStringParameter(element, parameterName);
    }

    /// <summary>
    /// A string parameter's trimmed value, or null. The identity parameters (<c>id</c>,
    /// <c>level_id</c>) are read by <see cref="ReadIdentity"/>; any other is read by name, as before.
    /// </summary>
    public static string? ReadStringParameter(Element element, string parameterName)
    {
        if (IsIdentityParameter(parameterName))
        {
            return ReadIdentity(element, parameterName).Value;
        }

        Parameter? parameter = element.LookupParameter(parameterName);
        if (parameter == null || parameter.StorageType != StorageType.String)
        {
            return null;
        }

        string? value = parameter.AsString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>The level's saved <c>level_id</c>, read as <see cref="ReadIdentity"/> does, or null.</summary>
    public static string? ReadLevelId(Element level) => ReadIdentity(level, ImdfLevelIdParameterName).Value;

    /// <summary>
    /// The id an identity parameter holds: the parameter bound with the standard GUID first, then
    /// another of the same name only when no other one disagrees (<see cref="IdentityParameterValue"/>).
    /// </summary>
    public static IdentityParameterValue ReadIdentity(Element element, string parameterName) =>
        FindIdentityParameter(element, parameterName).Value;

    private static bool IsIdentityParameter(string parameterName) =>
        string.Equals(parameterName, ImdfIdParameterName, StringComparison.Ordinal) ||
        string.Equals(parameterName, ImdfLevelIdParameterName, StringComparison.Ordinal);

    /// <summary>
    /// The identity read, with the parameter that holds the id, or the one a new id is written into
    /// when there is none.
    /// </summary>
    private static (IdentityParameterValue Value, Parameter? Parameter) FindIdentityParameter(Element element, string parameterName)
    {
        Guid? standardGuid = GisSharedParameters.TryGet(parameterName, out GisParameterDefinition definition)
            ? definition.Guid
            : null;
        Parameter? standard = standardGuid.HasValue ? element.get_Parameter(standardGuid.Value) : null;
        if (standard != null && standard.StorageType != StorageType.String)
        {
            standard = null;
        }

        List<Parameter> others = (element.GetParameters(parameterName) ?? new List<Parameter>())
            .Where(parameter => parameter.StorageType == StorageType.String &&
                                !(standardGuid.HasValue && parameter.IsShared && parameter.GUID == standardGuid.Value))
            .ToList();
        IdentityParameterValue value = IdentityParameterValue.Choose(
            parameterName,
            standard != null,
            standard?.AsString(),
            others.Select(parameter => parameter.AsString()).ToList());
        Parameter? holder = value.Source switch
        {
            IdentityValueSource.Standard => standard,
            IdentityValueSource.Legacy => others.First(parameter => string.Equals(parameter.AsString()?.Trim(), value.Value, StringComparison.Ordinal)),
            _ => value.WriteTarget switch
            {
                IdentityWriteTarget.Standard => standard,
                IdentityWriteTarget.Legacy => others[0],
                _ => null,
            },
        };
        return (value, holder);
    }

    public string RegenerateElementId(Element element, ICollection<string> warnings)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        string newValue = Guid.NewGuid().ToString();
        return TrySetIdentityParameter(element, ImdfIdParameterName, newValue, warnings)
            ? newValue
            : string.Empty;
    }

    public bool WriteLevelId(Element element, string levelId, ICollection<string> warnings)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        if (string.IsNullOrWhiteSpace(levelId))
        {
            return false;
        }

        (IdentityParameterValue current, Parameter? parameter) = FindIdentityParameter(element, ImdfLevelIdParameterName);
        if (current.Value != null)
        {
            return false;
        }

        if (parameter == null)
        {
            warnings.Add(current.Source == IdentityValueSource.Ambiguous
                ? $"Element {element.Id.Value}: {current.Problem}, so the level id was not written."
                : $"Element {element.Id.Value} is missing string parameter '{ImdfLevelIdParameterName}', so the level id could not be written.");
            return false;
        }

        return TrySetParameter(element, parameter, ImdfLevelIdParameterName, levelId, warnings);
    }

    public bool WriteOrdinal(Element element, int ordinal, ICollection<string> warnings)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        Parameter? parameter = element.LookupParameter(ImdfOrdinalParameterName);
        if (parameter == null)
        {
            warnings.Add($"Element {element.Id.Value} is missing parameter '{ImdfOrdinalParameterName}', so the ordinal could not be written.");
            return false;
        }

        if (parameter.IsReadOnly)
        {
            warnings.Add($"Element {element.Id.Value} parameter '{ImdfOrdinalParameterName}' is read-only, so the ordinal could not be written.");
            return false;
        }

        switch (parameter.StorageType)
        {
            case StorageType.Integer:
                if (parameter.AsInteger() == ordinal)
                {
                    return false;
                }

                if (!parameter.Set(ordinal))
                {
                    warnings.Add($"Failed to update parameter '{ImdfOrdinalParameterName}' for element {element.Id.Value}.");
                    return false;
                }

                return true;

            case StorageType.String:
                string newText = ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string? currentText = parameter.AsString();
                if (string.Equals(currentText, newText, StringComparison.Ordinal))
                {
                    return false;
                }

                return TrySetStringParameter(element, ImdfOrdinalParameterName, newText, warnings);

            default:
                warnings.Add($"Element {element.Id.Value} parameter '{ImdfOrdinalParameterName}' has unsupported storage type '{parameter.StorageType}'.");
                return false;
        }
    }

    public bool WriteCategory(Element element, string category, ICollection<string> warnings)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        if (string.IsNullOrWhiteSpace(category))
        {
            return false;
        }

        Parameter? parameter = element.LookupParameter(ImdfCategoryParameterName);
        if (parameter == null || parameter.StorageType != StorageType.String)
        {
            warnings.Add($"Element {element.Id.Value} is missing string parameter '{ImdfCategoryParameterName}', so the category could not be written.");
            return false;
        }

        string? currentValue = parameter.AsString();
        if (string.Equals(currentValue, category, StringComparison.Ordinal))
        {
            return false;
        }

        return TrySetStringParameter(element, ImdfCategoryParameterName, category, warnings);
    }

    /// <summary>
    /// Writes the element's first <c>revit_key</c> into <c>gis_key</c>, by the standard GUID or, for a
    /// definition the model kept, by name. An element without <c>gis_key</c> is skipped without a warning.
    /// </summary>
    public bool WriteGisKey(Element element, string revitKey, ICollection<string> warnings)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        // The standard GUID first; a model that kept its own gis_key definition is found by name.
        Parameter? parameter = GisSharedParameters.TryGet(GisSharedParameters.GisKey, out GisParameterDefinition definition)
            ? element.get_Parameter(definition.Guid)
            : null;
        parameter ??= element.LookupParameter(GisSharedParameters.GisKey);
        if (parameter == null || parameter.IsReadOnly || parameter.StorageType != StorageType.String ||
            string.IsNullOrWhiteSpace(revitKey) ||
            string.Equals(parameter.AsString(), revitKey, StringComparison.Ordinal))
        {
            return false;
        }

        if (!parameter.Set(revitKey))
        {
            warnings.Add($"Failed to update parameter '{GisSharedParameters.GisKey}' for element {element.Id.Value}.");
            return false;
        }

        return true;
    }

    /// <summary>Writes the embedded standard file to app data, where Revit can open it, and returns its path.</summary>
    private static string WriteShippedSharedParameterFile()
    {
        return WriteSharedParameterFile(GisSharedParameters.FileName, GisStandardFiles.ReadSharedParameterFile());
    }

    private static string WriteSharedParameterFile(string fileName, string content)
    {
        string filePath = Path.Combine(FloorPlanExportAppDataPaths.CurrentBaseDirectory, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        if (!File.Exists(filePath) || !string.Equals(File.ReadAllText(filePath), content, StringComparison.Ordinal))
        {
            File.WriteAllText(filePath, content, new UTF8Encoding(false));
        }

        return filePath;
    }

    /// <summary>The parameters bound in the model, by name, with their GUID (empty for a project parameter).</summary>
    private Dictionary<string, BoundParameter> ReadBoundParameters()
    {
        Dictionary<string, BoundParameter> bound = new(StringComparer.Ordinal);
        DefinitionBindingMapIterator iterator = _document.ParameterBindings.ForwardIterator();
        iterator.Reset();
        while (iterator.MoveNext())
        {
            if (iterator.Key is not InternalDefinition definition || iterator.Current is not ElementBinding binding)
            {
                continue;
            }

            Guid guid = _document.GetElement(definition.Id) is SharedParameterElement shared
                ? shared.GuidValue
                : Guid.Empty;
            if (!bound.ContainsKey(definition.Name))
            {
                bound[definition.Name] = new BoundParameter(definition, binding, guid);
            }
        }

        return bound;
    }

    private void EnsureBinding(
        ExternalDefinition definition,
        GisParameterDefinition standard,
        BoundParameter? existing,
        ICollection<string> warnings)
    {
        if (existing != null && !HasStandardBindingKind(existing, standard, warnings))
        {
            return;
        }

        CategorySet categories = BuildCategorySet(standard, existing?.Binding, warnings);
        if (categories.Size == 0)
        {
            warnings.Add($"No valid categories found for shared parameter '{standard.Name}'.");
            return;
        }

        if (existing != null && existing.Binding is ElementBinding current && CoversAll(current, categories))
        {
            return;
        }

        Binding binding = standard.Binding == GisParameterBinding.Type
            ? _application.Create.NewTypeBinding(categories)
            : _application.Create.NewInstanceBinding(categories);
        BindingMap map = _document.ParameterBindings;
        if (!map.Insert(definition, binding, GroupTypeId.General))
        {
            map.ReInsert(definition, binding, GroupTypeId.General);
        }
    }

    /// <summary>Adds the standard's categories to a binding the model already had, keeping the binding itself.</summary>
    private void ExtendExistingBinding(BoundParameter existing, GisParameterDefinition standard, ICollection<string> warnings)
    {
        if (!HasStandardBindingKind(existing, standard, warnings))
        {
            return;
        }

        bool isType = existing.Binding is TypeBinding;
        CategorySet categories = BuildCategorySet(standard, existing.Binding, warnings);
        if (CoversAll(existing.Binding, categories))
        {
            return;
        }

        Binding binding = isType
            ? _application.Create.NewTypeBinding(categories)
            : _application.Create.NewInstanceBinding(categories);
        _document.ParameterBindings.ReInsert(existing.Definition, binding, existing.Definition.GetGroupTypeId());
    }

    /// <summary>
    /// Whether the model binds the parameter the way the standard does (type or instance). Rebinding it
    /// as the other kind would drop the values it holds, so a mismatch is only reported: the export
    /// reads the parameter where the standard puts it and does not see values held on the other side.
    /// </summary>
    private static bool HasStandardBindingKind(BoundParameter existing, GisParameterDefinition standard, ICollection<string> warnings)
    {
        bool isType = existing.Binding is TypeBinding;
        if (isType == (standard.Binding == GisParameterBinding.Type))
        {
            return true;
        }

        string actual = isType ? "type" : "instance";
        string expected = isType ? "instance" : "type";
        warnings.Add(
            $"Parameter '{standard.Name}' is bound as a {actual} parameter in this model; the standard binds it to the {expected}. " +
            $"It was left as it is, and the export reads '{standard.Name}' only from the {expected}, so its values are not used.");
        return false;
    }

    /// <summary>The standard's categories plus every category the binding already covers, so nothing is unbound.</summary>
    private CategorySet BuildCategorySet(GisParameterDefinition standard, ElementBinding? current, ICollection<string> warnings)
    {
        CategorySet set = _application.Create.NewCategorySet();
        if (current != null)
        {
            foreach (Category category in current.Categories)
            {
                set.Insert(category);
            }
        }

        foreach (string name in standard.Categories)
        {
            if (!Enum.TryParse(name, out BuiltInCategory builtInCategory))
            {
                warnings.Add($"Unknown category '{name}' for shared parameter '{standard.Name}'.");
                continue;
            }

            Category? category = Category.GetCategory(_document, builtInCategory);
            if (category != null && category.AllowsBoundParameters)
            {
                set.Insert(category);
            }
        }

        return set;
    }

    private static bool CoversAll(ElementBinding binding, CategorySet categories)
    {
        foreach (Category category in categories)
        {
            if (!binding.Categories.Contains(category))
            {
                return false;
            }
        }

        return true;
    }

    private sealed class BoundParameter
    {
        public BoundParameter(InternalDefinition definition, ElementBinding binding, Guid guid)
        {
            Definition = definition;
            Binding = binding;
            Guid = guid;
        }

        public InternalDefinition Definition { get; }

        public ElementBinding Binding { get; }

        public Guid Guid { get; }
    }

    private string GetOrCreateStringParameter(
        Element element,
        string parameterName,
        ICollection<string> warnings)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        // Only the identity parameters come here; an id that exists is returned, never replaced.
        (IdentityParameterValue current, Parameter? parameter) = FindIdentityParameter(element, parameterName);
        if (current.Value != null)
        {
            return current.Value;
        }

        if (parameter == null)
        {
            string generated = CreateDeterministicFallbackId(element, parameterName);
            warnings.Add(current.Source == IdentityValueSource.Ambiguous
                ? $"Element {element.Id.Value}: {current.Problem}. Generated deterministic non-persisted ID '{generated}'."
                : $"Element {element.Id.Value} is missing string parameter '{parameterName}'. Generated deterministic non-persisted ID '{generated}'.");
            return generated;
        }

        if (parameter.IsReadOnly)
        {
            string generated = CreateDeterministicFallbackId(element, parameterName);
            warnings.Add(
                $"Element {element.Id.Value} parameter '{parameterName}' is read-only. Generated deterministic non-persisted ID '{generated}'.");
            return generated;
        }

        if (!_document.IsModifiable)
        {
            string generated = CreateDeterministicFallbackId(element, parameterName);
            warnings.Add(
                $"Element {element.Id.Value} parameter '{parameterName}' is empty outside an active transaction. Generated deterministic non-persisted ID '{generated}'.");
            return generated;
        }

        string newValue = Guid.NewGuid().ToString();
        bool setResult = parameter.Set(newValue);
        if (!setResult)
        {
            string fallback = CreateDeterministicFallbackId(element, parameterName);
            warnings.Add(
                $"Failed to write parameter '{parameterName}' for element {element.Id.Value}. Generated deterministic non-persisted ID '{fallback}'.");
            return fallback;
        }

        return newValue;
    }

    private string CreateDeterministicFallbackId(Element element, string parameterName)
    {
        string docKey = DocumentProjectKeyBuilder.Create(_document);
        string elementToken = string.IsNullOrWhiteSpace(element.UniqueId)
            ? element.Id.Value.ToString(CultureInfo.InvariantCulture)
            : element.UniqueId.Trim();
        return DeterministicIdGenerator.CreateGuid(
            "host-element-fallback",
            docKey,
            parameterName,
            elementToken);
    }

    /// <summary>Writes into the parameter that holds the element's id, as <see cref="FindIdentityParameter"/> finds it.</summary>
    private static bool TrySetIdentityParameter(
        Element element,
        string parameterName,
        string value,
        ICollection<string> warnings)
    {
        (IdentityParameterValue current, Parameter? parameter) = FindIdentityParameter(element, parameterName);
        if (parameter == null)
        {
            warnings.Add(current.Source == IdentityValueSource.Ambiguous
                ? $"Element {element.Id.Value}: {current.Problem}, so the value was not updated."
                : $"Element {element.Id.Value} is missing string parameter '{parameterName}', so the value could not be updated.");
            return false;
        }

        return TrySetParameter(element, parameter, parameterName, value, warnings);
    }

    private static bool TrySetStringParameter(
        Element element,
        string parameterName,
        string value,
        ICollection<string> warnings)
    {
        Parameter? parameter = element.LookupParameter(parameterName);
        if (parameter == null || parameter.StorageType != StorageType.String)
        {
            warnings.Add($"Element {element.Id.Value} is missing string parameter '{parameterName}', so the value could not be updated.");
            return false;
        }

        return TrySetParameter(element, parameter, parameterName, value, warnings);
    }

    private static bool TrySetParameter(
        Element element,
        Parameter parameter,
        string parameterName,
        string value,
        ICollection<string> warnings)
    {
        if (parameter.IsReadOnly)
        {
            warnings.Add($"Element {element.Id.Value} parameter '{parameterName}' is read-only, so the value could not be updated.");
            return false;
        }

        if (!parameter.Set(value))
        {
            warnings.Add($"Failed to update parameter '{parameterName}' for element {element.Id.Value}.");
            return false;
        }

        return true;
    }
}
