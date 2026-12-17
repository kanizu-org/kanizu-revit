# -*- coding: utf-8 -*-
"""The Revit side of the tools: read a ModelSnapshot, and apply a SetupPlan or proposals.

Runs only inside Revit (pyRevit, IronPython). Written for Revit 2024 and later: element ids are
read with ElementId.Value, parameters are grouped with GroupTypeId.
"""
import System
from Autodesk.Revit import DB

from kanizu_gis import drift, parameter_table, setup_plan, snapshot
from kanizu_gis.standards import hex_to_rgb, normalize, parse_whole_number, rgb_to_hex

FAMILY_CATEGORIES = [DB.BuiltInCategory.OST_GenericModel, DB.BuiltInCategory.OST_SpecialityEquipment]


def commit(transaction):
    """Commits, or raises when Revit did not (it rolled back an error it could not resolve, or the
    user cancelled a failure dialog), so a caller never reports writes that did not land."""
    status = transaction.Commit()
    if status != DB.TransactionStatus.Committed:
        raise RuntimeError(u"Revit did not commit '%s' (%s)." % (transaction.GetName(), status))


def id_value(element_id):
    value = getattr(element_id, "Value", None)
    return int(value if value is not None else element_id.IntegerValue)


def to_element_id(value):
    return DB.ElementId(System.Int64(value))


def element_name(element):
    return DB.Element.Name.GetValue(element)


def read_string(element, name):
    parameter = element.LookupParameter(name) if element is not None else None
    if parameter is None or parameter.StorageType != DB.StorageType.String:
        return ""
    return normalize(parameter.AsString())


def read_integer(element, name):
    """A whole-number parameter's value, or None. Older models hold ordinal as text; a text value
    that is a whole number counts, as it does in RevitGeoSuite's export."""
    parameter = element.LookupParameter(name)
    if parameter is None or not parameter.HasValue:
        return None
    if parameter.StorageType == DB.StorageType.Integer:
        return parameter.AsInteger()
    if parameter.StorageType == DB.StorageType.String:
        return parse_whole_number(parameter.AsString())
    return None


def category_name(category):
    built_in = getattr(category, "BuiltInCategory", None)
    if built_in is not None and built_in != DB.BuiltInCategory.INVALID:
        return str(built_in)
    return str(System.Enum.ToObject(DB.BuiltInCategory, id_value(category.Id)))


# ---------------------------------------------------------------- reading

def read_bound_parameters(doc):
    bound = []
    seen = set()
    iterator = doc.ParameterBindings.ForwardIterator()
    iterator.Reset()
    while iterator.MoveNext():
        definition = iterator.Key
        binding = iterator.Current
        if definition is None or binding is None or definition.Name in seen:
            continue
        seen.add(definition.Name)
        shared = doc.GetElement(definition.Id) if isinstance(definition, DB.InternalDefinition) else None
        guid = str(shared.GuidValue) if isinstance(shared, DB.SharedParameterElement) else ""
        kind = "type" if isinstance(binding, DB.TypeBinding) else "instance"
        categories = [category_name(category) for category in binding.Categories]
        bound.append(snapshot.BoundParameter(definition.Name, guid, kind, categories))
    return bound


def top_layer_material(doc, floor_type):
    structure = floor_type.GetCompoundStructure()
    if structure is None or structure.LayerCount == 0:
        return ""
    material = doc.GetElement(structure.GetMaterialId(0))
    return element_name(material) if material is not None else ""


def read_snapshot(doc):
    floors = list(DB.FilteredElementCollector(doc).OfClass(DB.Floor).WhereElementIsNotElementType())
    floors_by_type = {}
    floors_with_category = []
    level_ids_with_floors = set()
    for floor in floors:
        floors_by_type.setdefault(id_value(floor.GetTypeId()), []).append(id_value(floor.Id))
        level_ids_with_floors.add(id_value(floor.LevelId))
        category = read_string(floor, "category")
        if category:
            floors_with_category.append(snapshot.FloorInfo(id_value(floor.Id), id_value(floor.GetTypeId()), category))

    floor_types = []
    for floor_type in DB.FilteredElementCollector(doc).OfClass(DB.FloorType):
        type_id = id_value(floor_type.Id)
        floor_types.append(snapshot.FloorTypeInfo(
            type_id,
            element_name(floor_type),
            read_string(floor_type, "gis_category"),
            read_string(floor_type, "gis_restriction"),
            top_layer_material(doc, floor_type),
            floors_by_type.get(type_id, [])))

    materials = []
    for material in DB.FilteredElementCollector(doc).OfClass(DB.Material):
        color = material.Color
        hex_color = rgb_to_hex(color.Red, color.Green, color.Blue) if color is not None and color.IsValid else ""
        materials.append(snapshot.MaterialInfo(id_value(material.Id), element_name(material), hex_color))

    levels = []
    for level in DB.FilteredElementCollector(doc).OfClass(DB.Level):
        levels.append(snapshot.LevelInfo(
            id_value(level.Id), element_name(level), read_integer(level, "ordinal"),
            read_string(level, "short_name"), id_value(level.Id) in level_ids_with_floors))

    family_types = {}
    for built_in in FAMILY_CATEGORIES:
        collector = DB.FilteredElementCollector(doc).OfCategory(built_in).OfClass(DB.FamilyInstance)
        for instance in collector:
            symbol = instance.Symbol
            key = id_value(symbol.Id)
            if key not in family_types:
                kind = read_string(instance, "gis_kind") or read_string(symbol, "gis_kind")
                category = read_string(instance, "category") or read_string(symbol, "gis_category")
                family_types[key] = snapshot.FamilyTypeInfo(
                    key, symbol.FamilyName, element_name(symbol), kind, gis_category=category)
            family_types[key].instance_ids.append(id_value(instance.Id))

    return snapshot.ModelSnapshot(
        bound_parameters=read_bound_parameters(doc),
        floor_types=floor_types,
        floors=floors_with_category,
        materials=materials,
        levels=levels,
        family_types=list(family_types.values()),
        standard_version=read_string(doc.ProjectInformation, "gis_standard_version"))


def _level_name(doc, element):
    level_id = getattr(element, "LevelId", None)
    if level_id is None or level_id == DB.ElementId.InvalidElementId:
        parameter = element.get_Parameter(DB.BuiltInParameter.STAIRS_BASE_LEVEL_PARAM)
        level_id = parameter.AsElementId() if parameter is not None else None
    level = doc.GetElement(level_id) if level_id is not None and level_id != DB.ElementId.InvalidElementId else None
    return element_name(level) if level is not None else ""


def _type_name(doc, element):
    element_type = doc.GetElement(element.GetTypeId())
    if element_type is None:
        return ""
    family = getattr(element_type, "FamilyName", "") or ""
    name = element_name(element_type)
    return u"%s : %s" % (family, name) if family and family != name else name


def _parameter_row(doc, element, kind):
    values = {}
    for column in parameter_table.EDITABLE[kind]:
        if column in parameter_table.INTEGER_COLUMNS:
            number = read_integer(element, column)
            values[column] = u"" if number is None else number
        else:
            values[column] = read_string(element, column)
    return parameter_table.row(
        id_value(element.Id), kind, level=_level_name(doc, element) if kind != "level" else element_name(element),
        family_type=_type_name(doc, element) if kind != "level" else u"",
        gis_key=read_string(element, "gis_key"), **values)


def revitgeosuite_standard_check(doc):
    """RevitGeoSuite's own standards check (the one its export applies), when RevitGeoSuite is
    loaded in this Revit: (summary, [(blocks_export, message)]). None without RevitGeoSuite."""
    for assembly in System.AppDomain.CurrentDomain.GetAssemblies():
        if assembly.GetName().Name != "RevitGeoSuite.FloorPlanExport":
            continue
        reader = assembly.GetType("RevitGeoSuite.FloorPlanExport.Export.GisStandardStateReader")
        if reader is None:
            return None
        status = reader.GetMethod("Check").Invoke(None, System.Array[System.Object]([doc]))
        return status.Summary, [(issue.BlocksExport, issue.Message) for issue in status.Issues]
    return None


def read_parameter_rows(doc):
    """Every floor, placed room, stair, escalator-like family instance and level, as table rows."""
    rows = []
    for floor in DB.FilteredElementCollector(doc).OfClass(DB.Floor).WhereElementIsNotElementType():
        rows.append(_parameter_row(doc, floor, "floor"))
    rooms = DB.FilteredElementCollector(doc).OfCategory(DB.BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
    for room in rooms:
        if getattr(room, "Area", 0) > 0:
            rows.append(_parameter_row(doc, room, "room"))
    stairs = DB.FilteredElementCollector(doc).OfCategory(DB.BuiltInCategory.OST_Stairs).WhereElementIsNotElementType()
    for stair in stairs:
        if isinstance(stair, DB.Architecture.Stairs):
            rows.append(_parameter_row(doc, stair, "stair"))
    for built_in in FAMILY_CATEGORIES:
        for instance in DB.FilteredElementCollector(doc).OfCategory(built_in).OfClass(DB.FamilyInstance):
            rows.append(_parameter_row(doc, instance, "family"))
    levels = sorted(DB.FilteredElementCollector(doc).OfClass(DB.Level), key=lambda level: level.Elevation)
    for level in levels:
        rows.append(_parameter_row(doc, level, "level"))
    return rows


def apply_parameter_changes(doc, changes, log):
    """Writes the accepted changes in one transaction. A cell whose parameter is missing or
    read-only is skipped and logged; the rest still apply."""
    transaction = DB.Transaction(doc, "Kanizu GIS: Parameters")
    transaction.Start()
    try:
        written = 0
        for change in changes:
            element = doc.GetElement(to_element_id(int(change.element_id)))
            parameter = element.LookupParameter(change.column) if element is not None else None
            if parameter is None or parameter.IsReadOnly:
                log(u"Skipped %s: the parameter is missing or read-only" % change.label())
                continue
            if parameter.StorageType == DB.StorageType.Integer:
                parameter.Set(int(change.new))
            else:
                parameter.Set(change.new)
            written += 1
        commit(transaction)
        return written
    except Exception:
        if transaction.HasStarted() and not transaction.HasEnded():
            transaction.RollBack()
        raise


# ---------------------------------------------------------------- writing

def _category_set(doc, app, names, existing=None):
    categories = app.Create.NewCategorySet()
    if existing is not None:
        for category in existing.Categories:
            categories.Insert(category)
    for name in names:
        built_in = getattr(DB.BuiltInCategory, name, None)
        category = DB.Category.GetCategory(doc, built_in) if built_in is not None else None
        if category is not None and category.AllowsBoundParameters:
            categories.Insert(category)
    return categories


def _new_binding(app, kind, categories):
    if kind == "type":
        return app.Create.NewTypeBinding(categories)
    return app.Create.NewInstanceBinding(categories)


def _find_binding(doc, name):
    iterator = doc.ParameterBindings.ForwardIterator()
    iterator.Reset()
    while iterator.MoveNext():
        if iterator.Key is not None and iterator.Key.Name == name:
            return iterator.Key, iterator.Current
    return None, None


def bind_parameters(doc, standard, plan, log):
    """Binds from the shipped shared parameter file. A parameter the model holds under another
    GUID keeps its definition and only gains the missing categories."""
    app = doc.Application
    original = app.SharedParametersFilename
    app.SharedParametersFilename = standard.shared_parameter_file
    try:
        definition_file = app.OpenSharedParameterFile()
        group = definition_file.Groups.get_Item("RevitGeoSuite FloorPlanExport") if definition_file else None
        if group is None:
            raise Exception("Cannot open the shared parameter file %s." % standard.shared_parameter_file)
        for step in plan.parameters:
            parameter = standard.parameter(step.name)
            if step.action == setup_plan.BIND:
                definition = group.Definitions.get_Item(step.name)
                binding = _new_binding(app, parameter.binding, _category_set(doc, app, parameter.categories))
                if not doc.ParameterBindings.Insert(definition, binding, DB.GroupTypeId.General):
                    doc.ParameterBindings.ReInsert(definition, binding, DB.GroupTypeId.General)
                log("Bound %s" % step.name)
            elif step.action in (setup_plan.EXTEND, setup_plan.EXTEND_LEGACY):
                definition, current = _find_binding(doc, step.name)
                binding = _new_binding(app, parameter.binding, _category_set(doc, app, parameter.categories, current))
                doc.ParameterBindings.ReInsert(definition, binding, definition.GetGroupTypeId())
                log("Extended %s" % step.name)
    finally:
        app.SharedParametersFilename = original


def _solid_fill_pattern_id(doc):
    for pattern in DB.FilteredElementCollector(doc).OfClass(DB.FillPatternElement):
        fill = pattern.GetFillPattern()
        if fill.IsSolidFill and fill.Target == DB.FillPatternTarget.Drafting:
            return pattern.Id
    return DB.ElementId.InvalidElementId


def ensure_materials(doc, standard, plan, log):
    """Creates or recolours the GIS_ materials. Returns {name: ElementId} for every standard material."""
    solid = _solid_fill_pattern_id(doc)
    existing = dict((element_name(material), material) for material in DB.FilteredElementCollector(doc).OfClass(DB.Material))
    changed = set(step.name for step in plan.materials)
    ids = {}
    for entry in standard.materials:
        material = existing.get(entry.name)
        if material is None:
            material = doc.GetElement(DB.Material.Create(doc, entry.name))
        if entry.name in changed:
            red, green, blue = hex_to_rgb(entry.fill)
            color = DB.Color(red, green, blue)
            material.Color = color
            material.UseRenderAppearanceForShading = False
            if solid != DB.ElementId.InvalidElementId:
                material.SurfaceForegroundPatternId = solid
                material.SurfaceForegroundPatternColor = color
                material.CutForegroundPatternId = solid
                material.CutForegroundPatternColor = color
            log("Material %s %s" % (entry.name, entry.fill))
        ids[entry.name] = material.Id
    return ids


def _base_floor_type(doc):
    candidates = [floor_type for floor_type in DB.FilteredElementCollector(doc).OfClass(DB.FloorType)
                  if not floor_type.IsFoundationSlab and floor_type.GetCompoundStructure() is not None]
    for floor_type in candidates:
        if element_name(floor_type).startswith("j "):
            return floor_type
    if not candidates:
        raise Exception("The model has no floor type to copy from.")
    return candidates[0]


def set_type_values(floor_type, gis_category, gis_restriction, material_id):
    for name, value in (("gis_category", gis_category), ("gis_restriction", gis_restriction or "")):
        parameter = floor_type.LookupParameter(name)
        if parameter is not None and not parameter.IsReadOnly:
            parameter.Set(value)
    if material_id is not None:
        structure = floor_type.GetCompoundStructure()
        if structure is not None and structure.LayerCount > 0:
            structure.SetMaterialId(0, material_id)
            floor_type.SetCompoundStructure(structure)


def ensure_floor_types(doc, plan, material_ids, log):
    if not plan.floor_types:
        return
    doc.Regenerate()
    base = None
    for step in plan.floor_types:
        standard_type = step.standard
        if step.action == setup_plan.CREATE:
            base = base or _base_floor_type(doc)
            floor_type = base.Duplicate(standard_type.name)
            log("Created floor type %s from %s" % (standard_type.name, element_name(base)))
        else:
            floor_type = doc.GetElement(to_element_id(step.element_id))
            log("Updated floor type %s" % standard_type.name)
        set_type_values(floor_type, standard_type.gis_category, standard_type.gis_restriction,
                        material_ids.get(standard_type.material))


def clear_floor_categories(doc, floor_ids):
    for value in floor_ids:
        parameter = doc.GetElement(to_element_id(value)).LookupParameter("category")
        if parameter is not None and not parameter.IsReadOnly:
            parameter.Set("")


def set_standard_version(doc, version):
    parameter = doc.ProjectInformation.LookupParameter("gis_standard_version")
    if parameter is None:
        raise Exception("gis_standard_version is not bound to Project Information.")
    parameter.Set(str(version))


def apply_setup(doc, standard, plan, log):
    """Applies the whole plan in one transaction, so a failure leaves the model unchanged."""
    transaction = DB.Transaction(doc, "Kanizu GIS: Set up model")
    transaction.Start()
    try:
        bind_parameters(doc, standard, plan, log)
        doc.Regenerate()
        material_ids = ensure_materials(doc, standard, plan, log)
        ensure_floor_types(doc, plan, material_ids, log)
        if plan.echo_floor_ids:
            clear_floor_categories(doc, plan.echo_floor_ids)
            log("Cleared the repeated category of %d floors" % len(plan.echo_floor_ids))
        if plan.sets_version:
            set_standard_version(doc, plan.version_to)
            log("gis_standard_version = %s" % plan.version_to)
        commit(transaction)
    except Exception:
        if transaction.HasStarted() and not transaction.HasEnded():
            transaction.RollBack()
        raise


def apply_proposals(doc, standard, proposals, log, echo_floor_ids=None):
    """Writes each accepted proposal onto its floor type, renames an old-named type when the
    proposal carries a new name, and clears the floors' own category
    where it only repeats the new gis_category. Floors keep their type."""
    materials = dict((element_name(material), material.Id) for material in DB.FilteredElementCollector(doc).OfClass(DB.Material))
    transaction = DB.Transaction(doc, "Kanizu GIS: Fix floor types")
    transaction.Start()
    try:
        for proposal in proposals:
            floor_type = doc.GetElement(to_element_id(proposal.floor_type.element_id))
            set_type_values(floor_type, proposal.gis_category, proposal.gis_restriction, materials.get(proposal.material))
            log(u"%s: gis_category %s%s" % (
                proposal.floor_type.name, proposal.gis_category,
                ", gis_restriction " + proposal.gis_restriction if proposal.gis_restriction else ""))
            if proposal.new_name:
                floor_type.Name = proposal.new_name
                log(u"Renamed %s to %s" % (proposal.floor_type.name, proposal.new_name))
        if echo_floor_ids:
            clear_floor_categories(doc, echo_floor_ids)
            log("Cleared the repeated category of %d floors" % len(echo_floor_ids))
        commit(transaction)
    except Exception:
        if transaction.HasStarted() and not transaction.HasEnded():
            transaction.RollBack()
        raise


# ---------------------------------------------------------------- GDB edits

# RevitGeoSuite keeps GeoProjectInfo (the model id and station folder) as JSON on Project
# Information, in this extensible storage schema (GeoProjectInfoStorage).
GEO_PROJECT_INFO_SCHEMA = "1AA3F739-27A4-4426-B9A6-B0A6D7088F8D"


def read_geo_project_info(doc):
    """RevitGeoSuite's GeoProjectInfo as a dictionary, or None when the model has none."""
    import json
    schema = DB.ExtensibleStorage.Schema.Lookup(System.Guid(GEO_PROJECT_INFO_SCHEMA))
    if schema is None:
        return None
    entity = doc.ProjectInformation.GetEntity(schema)
    if entity is None or not entity.IsValid():
        return None
    payload = entity.Get[System.String](schema.GetField("PayloadJson"))
    if not payload:
        return None
    try:
        return json.loads(payload)
    except ValueError:
        return None


def host_model_key(doc, info=None):
    """The host model key written into revit_key: lowercase ModelId, or doc:<documentKey>."""
    if info is None:
        info = read_geo_project_info(doc) or {}
    model_id = info.get("ModelId") if isinstance(info, dict) else u""
    path = normalize(getattr(doc, "PathName", u""))
    if path:
        try:
            path = System.IO.Path.GetFullPath(path)
        except Exception:
            pass
        document_key = u"path:" + path.upper()
    else:
        title = normalize(getattr(doc, "Title", u""))
        document_key = u"title:" + title if title else u"title:<unsaved>"
    return drift.create_model_key(model_id, document_key)


def _drift_parameter(doc, unique_id, name, binding):
    base_id = drift.base_unique_id(unique_id)
    element = doc.GetElement(base_id) if base_id else None
    if element is None:
        return None
    if binding == "type":
        type_id = element.GetTypeId()
        element = doc.GetElement(type_id) if type_id != DB.ElementId.InvalidElementId else None
        if element is None:
            return None
    return element.LookupParameter(name)


def drift_current_value(doc, unique_id, name, binding):
    """A parameter's value as text for drift.plan, or None when the element or parameter is missing."""
    parameter = _drift_parameter(doc, unique_id, name, binding)
    if parameter is None:
        return None
    if parameter.StorageType == DB.StorageType.Integer:
        return u"" if not parameter.HasValue else u"%d" % parameter.AsInteger()
    if parameter.StorageType == DB.StorageType.String:
        return normalize(parameter.AsString())
    return None


def apply_drift_changes(doc, changes, log):
    """Writes the accepted GDB values in one transaction. A parameter that went missing or is
    read-only is skipped and logged; the rest still apply."""
    transaction = DB.Transaction(doc, "Kanizu GIS: Review GDB edits")
    transaction.Start()
    try:
        written = 0
        # Several rows can reach one type parameter through different instances. The first
        # accepted value wins; a later, different one is skipped rather than silently overwriting it.
        set_values = {}
        for change in changes:
            parameter = _drift_parameter(doc, change.unique_id, change.parameter, change.binding)
            if parameter is None or parameter.IsReadOnly:
                log(u"Skipped %s: the parameter is missing or read-only" % change.label())
                continue
            target = (id_value(parameter.Element.Id), change.parameter)
            if target in set_values:
                if set_values[target] != change.new:
                    log(u"Skipped %s: another accepted row already set this type parameter to %s"
                        % (change.label(), set_values[target] or u"(empty)"))
                continue
            if parameter.StorageType == DB.StorageType.Integer:
                try:
                    parameter.Set(int(change.new))
                except ValueError:
                    log(u"Skipped %s: the parameter takes a whole number" % change.label())
                    continue
            else:
                parameter.Set(change.new)
            set_values[target] = change.new
            written += 1
        commit(transaction)
        return written
    except Exception:
        if transaction.HasStarted() and not transaction.HasEnded():
            transaction.RollBack()
        raise
