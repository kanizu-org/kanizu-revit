using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using RevitGeoSuite.RevitInterop.Storage;

namespace RevitGeoSuite.PlateauImport;

/// <summary>Where an imported-looking element came from, judged by its ownership stamp.</summary>
internal enum PlateauElementOrigin
{
    /// <summary>Not this importer's geometry, or stamped by another owner.</summary>
    Foreign,

    /// <summary>Created by this importer: the stamp names the element's own UniqueId.</summary>
    Original,

    /// <summary>A user copy: it carries an importer stamp that names another element.</summary>
    Copy,

    /// <summary>Importer geometry from a version that did not stamp; provenance rests on its group or its uniqueness.</summary>
    Legacy
}

/// <summary>Where a group holding superseded elements came from.</summary>
internal enum PlateauGroupOrigin
{
    /// <summary>The instance this importer created, proven by the type stamp.</summary>
    Importer,

    /// <summary>An unstamped group that has every trait of a group an older importer created.</summary>
    LegacyImporter,

    /// <summary>Another instance of an importer group type: a user copy.</summary>
    UserCopy,

    /// <summary>A group the user made or a type the user duplicated.</summary>
    UserGroup,

    /// <summary>An unstamped type with several instances: the original cannot be told from its copies.</summary>
    Ambiguous
}

internal sealed class PlateauImportOwnership
{
    /// <param name="stampApplicationId">The owner written into new stamps.</param>
    /// <param name="isOwnedApplicationId">Recognizes this importer's current and legacy application ids.</param>
    /// <param name="legacyGroupKeyOf">The key an older importer grouped an element by, read from its ApplicationDataId; null when unreadable.</param>
    /// <param name="isLegacyGroupName">Whether a group type name is one an older importer generated for a group key.</param>
    public PlateauImportOwnership(
        string stampApplicationId,
        Func<string?, bool> isOwnedApplicationId,
        Func<string?, string?> legacyGroupKeyOf,
        Func<string, string, bool> isLegacyGroupName)
    {
        StampApplicationId = stampApplicationId ?? throw new ArgumentNullException(nameof(stampApplicationId));
        IsOwnedApplicationId = isOwnedApplicationId ?? throw new ArgumentNullException(nameof(isOwnedApplicationId));
        LegacyGroupKeyOf = legacyGroupKeyOf ?? throw new ArgumentNullException(nameof(legacyGroupKeyOf));
        IsLegacyGroupName = isLegacyGroupName ?? throw new ArgumentNullException(nameof(isLegacyGroupName));
    }

    public string StampApplicationId { get; }

    public Func<string?, bool> IsOwnedApplicationId { get; }

    public Func<string?, string?> LegacyGroupKeyOf { get; }

    public Func<string, string, bool> IsLegacyGroupName { get; }
}

internal sealed class PlateauMemberFacts
{
    public PlateauMemberFacts(
        long elementId,
        PlateauElementOrigin origin,
        bool superseded,
        string? legacyGroupKey = null,
        bool hasLegacyTwin = false)
    {
        ElementId = elementId;
        Origin = origin;
        Superseded = superseded;
        LegacyGroupKey = legacyGroupKey;
        HasLegacyTwin = hasLegacyTwin;
    }

    public long ElementId { get; }

    public PlateauElementOrigin Origin { get; }

    /// <summary>The replacement policy chose this element for removal.</summary>
    public bool Superseded { get; }

    public string? LegacyGroupKey { get; }

    /// <summary>Another importer element with identical metadata might be its original or its copy.</summary>
    public bool HasLegacyTwin { get; }
}

internal sealed class PlateauGroupFacts
{
    public PlateauGroupFacts(
        long groupId,
        long typeId,
        string typeName,
        string instanceUniqueId,
        string typeUniqueId,
        string? typeStampKey,
        int typeInstanceCount,
        bool isNested,
        IReadOnlyList<PlateauMemberFacts> members)
    {
        GroupId = groupId;
        TypeId = typeId;
        TypeName = typeName ?? string.Empty;
        InstanceUniqueId = instanceUniqueId ?? string.Empty;
        TypeUniqueId = typeUniqueId ?? string.Empty;
        TypeStampKey = typeStampKey;
        TypeInstanceCount = typeInstanceCount;
        IsNested = isNested;
        Members = members ?? throw new ArgumentNullException(nameof(members));
    }

    public long GroupId { get; }

    public long TypeId { get; }

    public string TypeName { get; }

    public string InstanceUniqueId { get; }

    public string TypeUniqueId { get; }

    /// <summary>The type's stamp key when this importer wrote it; null otherwise.</summary>
    public string? TypeStampKey { get; }

    public int TypeInstanceCount { get; }

    /// <summary>The group is itself a member of another group.</summary>
    public bool IsNested { get; }

    public IReadOnlyList<PlateauMemberFacts> Members { get; }
}

internal sealed class PlateauRemovalPlan
{
    public List<long> GroupIdsToDelete { get; } = new List<long>();

    public List<long> GroupIdsToDissolve { get; } = new List<long>();

    public List<long> ElementIdsToDelete { get; } = new List<long>();

    /// <summary>Importer group types to delete once no instance of them remains.</summary>
    public List<long> GroupTypeIdsToDeleteIfUnused { get; } = new List<long>();

    public List<string> Warnings { get; } = new List<string>();
}

/// <summary>
/// Deletes superseded import elements without touching anything else. Only elements and group instances
/// this importer provably created are deleted: stamps written at creation name each element's own
/// UniqueId and each group type's type and original-instance UniqueIds, so user copies (which carry the
/// stamp but have new UniqueIds) and user-made groups (which carry none) are kept. Unstamped legacy
/// geometry is deleted only where its provenance is unambiguous.
/// </summary>
internal static class PlateauOwnedElementRemover
{
    private const string ElementStampPrefix = "plateau-element|";
    private const string GroupStampPrefix = "plateau-group|type=";
    private const string GroupStampInstanceSeparator = "|instance=";

    internal static string ElementStampKey(string uniqueId) => ElementStampPrefix + uniqueId;

    internal static string GroupStampKey(string typeUniqueId, string instanceUniqueId)
        => GroupStampPrefix + typeUniqueId + GroupStampInstanceSeparator + instanceUniqueId;

    internal static bool ShouldDeleteGroupType(bool allOriginalMembersOwned, int remainingInstanceCount)
        => allOriginalMembersOwned && remainingInstanceCount == 0;

    internal static string BuildPartialGroupWarning(string groupName, int replacedCount, int keptCount)
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "Dissolved group '{0}' to replace {1} matched element(s). Its other {2} element(s) were kept as ungrouped elements.",
            groupName,
            replacedCount,
            keptCount);
    }

    internal static PlateauElementOrigin ClassifyElement(
        bool hasOwnedApplicationId,
        string? stampOwner,
        string? stampKey,
        string uniqueId,
        Func<string?, bool> isOwnedApplicationId)
    {
        if (!hasOwnedApplicationId)
        {
            return PlateauElementOrigin.Foreign;
        }

        if (string.IsNullOrEmpty(stampOwner) && string.IsNullOrEmpty(stampKey))
        {
            return PlateauElementOrigin.Legacy;
        }

        if (!isOwnedApplicationId(stampOwner))
        {
            return PlateauElementOrigin.Foreign;
        }

        return string.Equals(stampKey, ElementStampKey(uniqueId), StringComparison.Ordinal)
            ? PlateauElementOrigin.Original
            : PlateauElementOrigin.Copy;
    }

    internal static PlateauGroupOrigin ClassifyGroup(PlateauGroupFacts group, Func<string, string, bool> isLegacyGroupName)
    {
        if (group is null) throw new ArgumentNullException(nameof(group));
        if (isLegacyGroupName is null) throw new ArgumentNullException(nameof(isLegacyGroupName));

        if (group.IsNested)
        {
            return PlateauGroupOrigin.UserGroup;
        }

        if (group.Members.Any(member => member.HasLegacyTwin))
        {
            return PlateauGroupOrigin.Ambiguous;
        }

        if (group.TypeStampKey is not null)
        {
            if (!group.TypeStampKey.StartsWith(GroupStampPrefix + group.TypeUniqueId + GroupStampInstanceSeparator, StringComparison.Ordinal))
            {
                // A duplicated type copies the stamp but has its own UniqueId.
                return PlateauGroupOrigin.UserGroup;
            }

            return string.Equals(group.TypeStampKey, GroupStampKey(group.TypeUniqueId, group.InstanceUniqueId), StringComparison.Ordinal)
                ? PlateauGroupOrigin.Importer
                : PlateauGroupOrigin.UserCopy;
        }

        // Unstamped: an older importer made one group per key with a generated name, from its own shapes.
        // Foreign members may have been added by a group edit; stamped shapes or copies mean the user grouped them.
        List<PlateauMemberFacts> imported = group.Members.Where(member => member.Origin != PlateauElementOrigin.Foreign).ToList();
        if (imported.Count == 0 || imported.Any(member => member.Origin != PlateauElementOrigin.Legacy))
        {
            return PlateauGroupOrigin.UserGroup;
        }

        string? key = imported[0].LegacyGroupKey;
        if (string.IsNullOrEmpty(key)
            || imported.Any(member => !string.Equals(member.LegacyGroupKey, key, StringComparison.Ordinal))
            || !isLegacyGroupName(group.TypeName, key!))
        {
            return PlateauGroupOrigin.UserGroup;
        }

        return group.TypeInstanceCount == 1 ? PlateauGroupOrigin.LegacyImporter : PlateauGroupOrigin.Ambiguous;
    }

    /// <summary>Decides what to delete. Pure: the Revit adapter gathers the facts and applies the plan.</summary>
    internal static PlateauRemovalPlan Plan(
        IEnumerable<PlateauMemberFacts> looseCandidates,
        IEnumerable<PlateauGroupFacts> groups,
        Func<string, string, bool> isLegacyGroupName)
    {
        if (looseCandidates is null) throw new ArgumentNullException(nameof(looseCandidates));
        if (groups is null) throw new ArgumentNullException(nameof(groups));

        PlateauRemovalPlan plan = new PlateauRemovalPlan();
        int keptCopies = 0;
        int keptAmbiguous = 0;
        foreach (PlateauMemberFacts candidate in looseCandidates.Where(candidate => candidate.Superseded))
        {
            switch (candidate.Origin)
            {
                case PlateauElementOrigin.Original:
                    plan.ElementIdsToDelete.Add(candidate.ElementId);
                    break;
                case PlateauElementOrigin.Legacy when !candidate.HasLegacyTwin:
                    plan.ElementIdsToDelete.Add(candidate.ElementId);
                    break;
                case PlateauElementOrigin.Legacy:
                    keptAmbiguous++;
                    break;
                default:
                    keptCopies++;
                    break;
            }
        }

        if (keptCopies > 0)
        {
            plan.Warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Kept {0} copied element(s) that carry PLATEAU import data; copies are never replaced.",
                keptCopies));
        }

        if (keptAmbiguous > 0)
        {
            plan.Warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Kept {0} older imported element(s) that cannot be told apart from copies with identical import data. Delete stale ones manually.",
                keptAmbiguous));
        }

        Dictionary<long, bool> typeCandidates = new Dictionary<long, bool>();
        foreach (PlateauGroupFacts group in groups)
        {
            int supersededCount = group.Members.Count(member => member.Superseded);
            if (supersededCount == 0)
            {
                continue;
            }

            PlateauGroupOrigin origin = ClassifyGroup(group, isLegacyGroupName);
            if (origin != PlateauGroupOrigin.Importer && origin != PlateauGroupOrigin.LegacyImporter)
            {
                typeCandidates[group.TypeId] = false;
                plan.Warnings.Add(BuildProtectedGroupWarning(group.TypeName, supersededCount, origin));
                continue;
            }

            // Inside a proven importer group, group provenance vouches for unstamped members.
            List<PlateauMemberFacts> removable = group.Members
                .Where(member => member.Superseded
                    && (member.Origin == PlateauElementOrigin.Original || member.Origin == PlateauElementOrigin.Legacy))
                .ToList();
            bool allMembersOwned = group.Members.All(member
                => member.Origin == PlateauElementOrigin.Original || member.Origin == PlateauElementOrigin.Legacy);
            typeCandidates[group.TypeId] = allMembersOwned && (!typeCandidates.TryGetValue(group.TypeId, out bool owned) || owned);

            if (removable.Count == group.Members.Count)
            {
                plan.GroupIdsToDelete.Add(group.GroupId);
                continue;
            }

            if (removable.Count == 0)
            {
                continue;
            }

            plan.GroupIdsToDissolve.Add(group.GroupId);
            plan.ElementIdsToDelete.AddRange(removable.Select(member => member.ElementId));
            plan.Warnings.Add(BuildPartialGroupWarning(group.TypeName, removable.Count, group.Members.Count - removable.Count));
        }

        plan.GroupTypeIdsToDeleteIfUnused.AddRange(typeCandidates.Where(entry => entry.Value).Select(entry => entry.Key));
        return plan;
    }

    /// <summary>Stamps a new element with its own UniqueId. Must run inside an active transaction.</summary>
    internal static bool TryStampElement(Element element, string ownerApplicationId)
        => TryStamp(element, ownerApplicationId, ElementStampKey(element.UniqueId));

    /// <summary>Stamps a new group's type with the type's and the original instance's UniqueIds.</summary>
    internal static bool TryStampGroup(Group group, string ownerApplicationId)
    {
        GroupType groupType = group.GroupType;
        return TryStamp(groupType, ownerApplicationId, GroupStampKey(groupType.UniqueId, group.UniqueId));
    }

    internal static string BuildUnstampedWarning(int count)
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "Could not record import ownership on {0} element(s) or group(s). A later import may keep them instead of replacing them.",
            count);
    }

    /// <summary>Must run inside an active transaction.</summary>
    internal static void Remove(
        Document document,
        IEnumerable<long> elementIds,
        PlateauImportOwnership ownership,
        ICollection<string> warnings)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (ownership is null) throw new ArgumentNullException(nameof(ownership));
        HashSet<long> removeIds = new HashSet<long>(elementIds);
        if (removeIds.Count == 0)
        {
            return;
        }

        // Identical metadata always produces the same replacement decision. Count only
        // pre-import candidates, including group members. IDs do not encode import order.
        HashSet<string>? duplicates = null;
        bool HasTwin(DirectShape shape)
        {
            duplicates ??= DuplicateMetadata(removeIds.Select(id =>
                (document.GetElement(new ElementId(id)) as DirectShape)?.ApplicationDataId));
            return duplicates.Contains(shape.ApplicationDataId);
        }

        List<PlateauMemberFacts> loose = new List<PlateauMemberFacts>();
        HashSet<long> groupIds = new HashSet<long>();
        foreach (long id in removeIds)
        {
            Element? element = document.GetElement(new ElementId(id));
            if (element is null)
            {
                continue;
            }

            if (element.GroupId == ElementId.InvalidElementId)
            {
                loose.Add(DescribeMember(element, superseded: true, ownership, HasTwin));
            }
            else
            {
                groupIds.Add(element.GroupId.Value);
            }
        }

        List<PlateauGroupFacts> groups = new List<PlateauGroupFacts>();
        Dictionary<long, Group> groupsById = new Dictionary<long, Group>();
        foreach (long groupId in groupIds)
        {
            if (document.GetElement(new ElementId(groupId)) is not Group group)
            {
                continue;
            }

            GroupType groupType = group.GroupType;
            List<PlateauMemberFacts> members = group.GetMemberIds()
                .Select(memberId => document.GetElement(memberId))
                .Where(member => member is not null)
                .Select(member => DescribeMember(member!, removeIds.Contains(member!.Id.Value), ownership, HasTwin))
                .ToList();
            KanizuElementOwnershipStorage.TryRead(groupType, out string? stampOwner, out string? stampKey);
            groups.Add(new PlateauGroupFacts(
                group.Id.Value,
                groupType.Id.Value,
                groupType.Name,
                group.UniqueId,
                groupType.UniqueId,
                ClassifyTypeStamp(stampOwner, stampKey, ownership.IsOwnedApplicationId),
                groupType.Groups.Size,
                group.GroupId != ElementId.InvalidElementId,
                members));
            groupsById[group.Id.Value] = group;
        }

        PlateauRemovalPlan plan = Plan(loose, groups, ownership.IsLegacyGroupName);
        foreach (long groupId in plan.GroupIdsToDissolve)
        {
            groupsById[groupId].UngroupMembers();
        }

        if (plan.GroupIdsToDelete.Count > 0)
        {
            document.Delete(plan.GroupIdsToDelete.Select(id => new ElementId(id)).ToList());
        }

        if (plan.ElementIdsToDelete.Count > 0)
        {
            document.Delete(plan.ElementIdsToDelete.Select(id => new ElementId(id)).ToList());
        }

        List<ElementId> unusedTypeIds = plan.GroupTypeIdsToDeleteIfUnused
            .Where(id => document.GetElement(new ElementId(id)) is GroupType groupType
                && ShouldDeleteGroupType(allOriginalMembersOwned: true, groupType.Groups.Size))
            .Select(id => new ElementId(id))
            .ToList();
        if (unusedTypeIds.Count > 0)
        {
            document.Delete(unusedTypeIds);
        }

        foreach (string warning in plan.Warnings)
        {
            warnings.Add(warning);
        }
    }

    private static string BuildProtectedGroupWarning(string groupName, int matchedCount, PlateauGroupOrigin origin)
    {
        string reason = origin switch
        {
            PlateauGroupOrigin.UserCopy => "it is a copy of an imported group",
            PlateauGroupOrigin.Ambiguous => "it cannot be told apart from its copies",
            _ => "it was not created by the import"
        };
        return string.Format(
            CultureInfo.InvariantCulture,
            "Kept group '{0}' and its {1} matched element(s) because {2}. Delete stale geometry in it manually.",
            groupName,
            matchedCount,
            reason);
    }

    private static PlateauMemberFacts DescribeMember(
        Element element,
        bool superseded,
        PlateauImportOwnership ownership,
        Func<DirectShape, bool> hasTwin)
    {
        if (element is not DirectShape directShape || !ownership.IsOwnedApplicationId(directShape.ApplicationId))
        {
            return new PlateauMemberFacts(element.Id.Value, PlateauElementOrigin.Foreign, superseded);
        }

        KanizuElementOwnershipStorage.TryRead(directShape, out string? stampOwner, out string? stampKey);
        PlateauElementOrigin origin = ClassifyElement(true, stampOwner, stampKey, directShape.UniqueId, ownership.IsOwnedApplicationId);
        return new PlateauMemberFacts(
            directShape.Id.Value,
            origin,
            superseded,
            ownership.LegacyGroupKeyOf(directShape.ApplicationDataId),
            origin == PlateauElementOrigin.Legacy && hasTwin(directShape));
    }

    internal static HashSet<string> DuplicateMetadata(IEnumerable<string?> candidates)
    {
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? value in candidates)
        {
            if (!string.IsNullOrEmpty(value) && !seen.Add(value!))
            {
                duplicates.Add(value!);
            }
        }

        return duplicates;
    }

    // Only the absence of a stamp can qualify as legacy. An unrelated stamp cannot.
    internal static string? ClassifyTypeStamp(string? owner, string? key, Func<string?, bool> owns)
        => string.IsNullOrEmpty(owner) && string.IsNullOrEmpty(key)
            ? null
            : owns(owner) ? key ?? string.Empty : string.Empty;

    internal static bool MatchesGeneratedName(string name, string preferred)
    {
        if (string.Equals(name, preferred, StringComparison.Ordinal)) return true;
        if (!name.StartsWith(preferred + " ", StringComparison.Ordinal)) return false;
        string suffix = name.Substring(preferred.Length + 1);
        if (suffix.Length == 6 && suffix.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return true;
        return suffix.Length >= 3 && suffix.Length <= 5
            && suffix[0] == '(' && suffix[1] != '0' && suffix[suffix.Length - 1] == ')'
            && int.TryParse(suffix.Substring(1, suffix.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            && index >= 2 && index < 1000;
    }

    private static bool TryStamp(Element element, string ownerApplicationId, string key)
    {
        try
        {
            KanizuElementOwnershipStorage.Stamp(element, ownerApplicationId, key);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
