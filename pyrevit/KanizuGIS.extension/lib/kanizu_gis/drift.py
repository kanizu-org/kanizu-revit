# -*- coding: utf-8 -*-
"""Review GDB edits: the values the station's GDB holds that this model's export does not.

Kanizu writes `gis-drift/<model>.gis-drift.json` into the station folder every time it applies
this model's GIS export to the GDB. Each row is a Revit-owned field someone changed in the GDB.
Accepting a row writes the GDB's value into the Revit parameter the field comes from, so the
next export agrees and the GDB edit survives it. Rows the model already agrees with are left
out, so reading the file twice changes nothing the second time.

The format is described in docs/kanizu-link-contract.md. This module is pure Python so it can
be tested outside Revit; revit_io does the reading and writing in Revit.
"""
import io
import json
import math
import re

from kanizu_gis import parameter_table
from kanizu_gis.standards import normalize

SCHEMA = "kanizu.gis-drift"
VERSION = 1
FOLDER = "gis-drift"

INSTANCE = "instance"
TYPE = "type"

KEY_SEPARATOR = u"|"
LINK_SEPARATOR = u"@"
MULTISTORY_PREFIX = u":ms"
DOCUMENT_KEY_PREFIX = u"doc:"
_SIGNED_INT = re.compile(r"^[+-]?[0-9]+$")
_NON_NEGATIVE_DIGITS = re.compile(r"^[0-9]+$")
_INT64_MIN = -(1 << 63)
_INT64_MAX = (1 << 63) - 1
_NOTHING_WRITTEN = u"Nothing is written here."

# The Revit parameter behind each core field, for rows whose field has no parameter of its own
# in the field list. Fields Revit works out (geometry, ids, the level, the detail, opening and
# fixture categories, the level's name) are not here: a GDB edit to them can only be made again
# in Revit by hand. Kanizu reads a fixture's type as the GDB's category and a level's level_name
# as its name, so rows name those fields as the GDB does. A fixture's category only says it is a
# fixture (a ticket gate), so writing a GDB category into it would make the gate a unit. Nor is
# unit restrict: the GDB holds IMDF restrictions there (employeesonly), while the floor type's
# gis_restriction says which side of the ticket gates it is on and picks the station category
# code, so writing one into the other would change the unit's category.
CORE_PARAMETERS = {
    ("unit", "name"): ("name", INSTANCE),
    ("unit", "alt_name"): ("short_name", INSTANCE),
    ("unit", "category"): ("category", INSTANCE),
    ("unit", "direction"): ("gis_direction", INSTANCE),
    ("fixture", "name"): ("name", INSTANCE),
    ("fixture", "alt_name"): ("short_name", INSTANCE),
    ("level", "short_name"): ("short_name", INSTANCE),
    ("level", "ordinal"): ("ordinal", INSTANCE),
}

# The floor type parameter that says which side of the ticket gates a unit is on.
RESTRICTION_PARAMETER = "gis_restriction"


class DriftRow(object):
    def __init__(self, revit_key, unique_id, layer, field, parameter, guid, binding, label,
                 revit, gdb, base, conflict, gdb_category=u"", gdb_restriction=u"",
                 supplied_unique_id=None):
        self.revit_key = revit_key
        self.unique_id = unique_id
        self.supplied_unique_id = unique_id if supplied_unique_id is None else supplied_unique_id
        self.layer = layer
        self.field = field
        self.parameter = parameter
        self.guid = guid
        self.binding = binding
        self.label = label
        self.revit = revit
        self.gdb = gdb
        self.base = base
        self.conflict = conflict
        # For a unit's category: the GDB's station code (walkway_sta, store) as the Revit
        # category it comes from, and the floor type restriction it needs (rachi_nai, rachi_gai;
        # empty when the code says nothing about one). Kanizu works these out from its station
        # code table, so this tool keeps no copy of it.
        self.gdb_category = gdb_category
        self.gdb_restriction = gdb_restriction

    def describe(self):
        return u"%s %s %s" % (self.layer, self.label or self.unique_id, self.field)


class DriftFile(object):
    def __init__(self, model, applied_version, rows):
        self.model = model
        self.applied_version = applied_version
        self.rows = rows


class Change(object):
    """One parameter to set on one element: the GDB's value, accepted into Revit."""

    def __init__(self, row, parameter, binding, old, new, rows=None):
        self.row = row
        self.rows = list(rows) if rows else [row]
        self.unique_id = row.unique_id
        self.parameter = parameter
        self.binding = binding
        self.old = old
        self.new = new
        self.conflict = any(item.conflict for item in self.rows)

    def label(self):
        text = u"%s: %s %s to %s" % (self.row.describe(), self.parameter, self.old or u"(empty)",
                                     self.new or u"(empty)")
        if self.binding == TYPE:
            text += u" (type parameter: every element of the type changes)"
        if self.conflict:
            text += u" (also changed in Revit since the last apply)"
        return text


def file_name(model):
    """The drift file's name for a model id, as Kanizu writes it."""
    safe = u"".join(c if (c.isalnum() and ord(c) < 128) or c == u"-" else u"_" for c in model)
    return safe + u".gis-drift.json"


def model_key(model_id):
    """The model key Kanizu files the drift under: the model id in lower case."""
    return normalize(model_id).lower()


def parse(text):
    """The drift file from its JSON text. Raises ValueError for another schema, version, or malformed structure."""
    if not _is_str(text):
        raise ValueError(u"The drift file is not JSON.")
    try:
        data = json.loads(text)
    except ValueError as error:
        raise ValueError(u"The drift file is not JSON: %s" % error)
    if not isinstance(data, dict) or not _is_str(data.get("schema")) or data.get("schema") != SCHEMA:
        raise ValueError(u"The file is not a Kanizu drift file (schema %s)." % SCHEMA)
    version = data.get("version")
    if not _is_finite_number(version) or version != VERSION:
        raise ValueError(u"The drift file is version %s; this tool reads version %d. Update the tools."
                         % (version, VERSION))
    model = _string_field(data, "model", "root")
    applied_version = _string_field(data, "appliedVersion", "root")
    _validate_optional_epsg(data)
    _validate_string_array(data, "notPlaced")
    _validate_not_placed_stops(data)
    _validate_string_array(data, "gdbs")
    _validate_shapes(data)

    rows = []
    if "rows" in data:
        raw_rows = data["rows"]
        if not isinstance(raw_rows, list):
            raise ValueError(u"The drift file's rows field must be a JSON array.")
        for index, entry in enumerate(raw_rows):
            if not isinstance(entry, dict):
                raise ValueError(u"The drift file's rows[%d] must be a JSON object." % index)
            context = u"rows[%d]" % index
            revit_key = _string_field(entry, "revitKey", context)
            raw_unique_id = _string_field(entry, "uniqueId", context)
            resolved_unique_id = _resolve_parsed_unique_id(revit_key, raw_unique_id)
            _string_field(entry, "levelId", context)
            rows.append(DriftRow(
                revit_key=revit_key,
                unique_id=resolved_unique_id,
                layer=_string_field(entry, "layer", context),
                field=_string_field(entry, "field", context),
                parameter=_string_field(entry, "parameter", context),
                guid=_string_field(entry, "guid", context),
                binding=_string_field(entry, "binding", context),
                label=_string_field(entry, "label", context),
                revit=_optional_string_field(entry, "revit", context),
                gdb=_optional_string_field(entry, "gdb", context),
                base=_optional_string_field(entry, "base", context),
                conflict=_bool_field(entry, "conflict", context),
                gdb_category=_optional_string_field(entry, "gdbCategory", context),
                gdb_restriction=_optional_string_field(entry, "gdbRestriction", context),
                supplied_unique_id=raw_unique_id))
    return DriftFile(model, applied_version, rows)


def read(path):
    with io.open(path, "r", encoding="utf-8-sig") as stream:
        return parse(stream.read())


def target(row):
    """The Revit parameter and binding a row writes, or None when no parameter holds the field."""
    if row.parameter:
        return row.parameter, (TYPE if row.binding == TYPE else INSTANCE)
    return CORE_PARAMETERS.get((row.layer, row.field))


def try_parse_revit_key(key):
    """Reads a key strictly as model|UniqueId|part, mirroring C# RevitKey.TryParse."""
    if not key:
        return None
    text = _text(key)
    parts = text.split(KEY_SEPARATOR)
    if len(parts) != 3:
        return None
    model_part, unique_id_part, part_token = parts
    if not model_part.strip() or not unique_id_part.strip():
        return None
    if not _NON_NEGATIVE_DIGITS.match(part_token):
        return None
    part_index = int(part_token)
    if part_index > 0x7FFFFFFF:
        return None
    return model_part, unique_id_part, part_index


def split_multistory_unique_id(unique_id_part):
    """Splits UniqueId:ms<BaseLevelId> into (base_unique_id, base_level_id), or None."""
    if not unique_id_part:
        return None
    trimmed = _text(unique_id_part).strip()
    marker = trimmed.rfind(MULTISTORY_PREFIX)
    if marker <= 0:
        return None
    level_token = trimmed[marker + len(MULTISTORY_PREFIX):]
    if not _SIGNED_INT.match(level_token):
        return None
    level_id = int(level_token)
    if level_id < _INT64_MIN or level_id > _INT64_MAX:
        return None
    base = trimmed[:marker]
    return (base, level_id) if base else None


def base_unique_id(unique_id_part):
    """Returns the underlying Revit element UniqueId with any :ms<BaseLevelId> suffix removed."""
    if not unique_id_part:
        return u""
    trimmed = _text(unique_id_part).strip()
    if not trimmed:
        return u""
    split = split_multistory_unique_id(trimmed)
    return split[0] if split is not None else trimmed


def link_instance_of(model_part):
    """The UniqueId of the link instance in model@LinkUniqueId, or empty without one."""
    if not model_part:
        return u""
    text = _text(model_part)
    index = text.rfind(LINK_SEPARATOR)
    return u"" if index < 0 else text[index + 1:].strip()


def create_model_key(model_id, document_key):
    """The model part of a key: lowercase model id, or doc:<document_key> without one."""
    trimmed = normalize(model_id)
    if trimmed:
        return trimmed.lower()
    return DOCUMENT_KEY_PREFIX + normalize(document_key)


def unique_id_matches_key(supplied_unique_id, key_unique_id):
    """Checks a supplied uniqueId against the key's UniqueId segment BEFORE stripping :ms<BaseLevelId>.

    Accepts empty/omitted, exact match (including exact :ms qualifier), or bare base UniqueId without :ms.
    Refuses mismatched or spurious :ms qualifiers such as u:ms202 against host|u:ms101|0 or host|u|0.
    """
    named = normalize(supplied_unique_id)
    if not named:
        return True
    trimmed_key_uid = _text(key_unique_id).strip()
    if named == trimmed_key_uid:
        return True
    return split_multistory_unique_id(named) is None and named == base_unique_id(trimmed_key_uid)


def _resolve_parsed_unique_id(revit_key, raw_unique_id):
    trimmed_raw = _text(raw_unique_id).strip()
    parsed = try_parse_revit_key(revit_key)
    if not trimmed_raw:
        return base_unique_id(parsed[1]) if parsed is not None else u""
    if parsed is not None and unique_id_matches_key(trimmed_raw, parsed[1]):
        return base_unique_id(parsed[1])
    return trimmed_raw


def _why_not_the_hosts(revit_key, unique_id, host):
    if not host:
        return u"the open model has no key to compare it with. %s" % _NOTHING_WRITTEN
    parsed = try_parse_revit_key(revit_key)
    if parsed is None:
        return (u"it carries no element key (revitKey) of the form model|UniqueId|part, "
                u"so nothing says which model it belongs to. %s" % _NOTHING_WRITTEN)
    model_part, key_unique_id, _ = parsed
    model = model_part.strip()
    if model.lower() != host.lower():
        link = link_instance_of(model)
        if link or LINK_SEPARATOR in model:
            return (u"it belongs to a linked model (link instance %s), not to the open model; "
                    u"change it in the linked model. %s" % (link or u"(unknown)", _NOTHING_WRITTEN))
        return u"it belongs to the model %s, not to the open model (%s). %s" % (model, host, _NOTHING_WRITTEN)
    named = normalize(unique_id)
    trimmed_key_uid = key_unique_id.strip()
    if not unique_id_matches_key(named, trimmed_key_uid):
        return u"its uniqueId %s is not the element its key names (%s). %s" % (
            named, trimmed_key_uid, _NOTHING_WRITTEN)
    return None


def _has_linked_qualifier(model_part):
    if LINK_SEPARATOR not in model_part:
        return False
    if model_part.startswith(DOCUMENT_KEY_PREFIX):
        suffix = model_part[model_part.rfind(LINK_SEPARATOR) + 1:]
        return u"/" not in suffix and u"\\" not in suffix
    return True


def _why_unsafe_without_host(revit_key, unique_id):
    """Even without a host model key, never allow linked-model qualifiers, malformed keys, or mismatched uniqueIds."""
    if not revit_key:
        return (u"it carries no element key (revitKey) of the form model|UniqueId|part, "
                u"so nothing says which model it belongs to. %s" % _NOTHING_WRITTEN)
    parsed = try_parse_revit_key(revit_key)
    if parsed is None:
        first_part = _text(revit_key).split(KEY_SEPARATOR)[0].strip()
        if _has_linked_qualifier(first_part):
            link = link_instance_of(first_part)
            return (u"it belongs to a linked model (link instance %s), not to the open model; "
                    u"change it in the linked model. %s" % (link or u"(unknown)", _NOTHING_WRITTEN))
        return (u"it carries no element key (revitKey) of the form model|UniqueId|part, "
                u"so nothing says which model it belongs to. %s" % _NOTHING_WRITTEN)
    model_part, key_unique_id, _ = parsed
    model = model_part.strip()
    if _has_linked_qualifier(model):
        link = link_instance_of(model)
        return (u"it belongs to a linked model (link instance %s), not to the open model; "
                u"change it in the linked model. %s" % (link or u"(unknown)", _NOTHING_WRITTEN))
    named = normalize(unique_id)
    trimmed_key_uid = key_unique_id.strip()
    if not unique_id_matches_key(named, trimmed_key_uid):
        return u"its uniqueId %s is not the element its key names (%s). %s" % (
            named, trimmed_key_uid, _NOTHING_WRITTEN)
    return None


def scope_to_host(drift_file, host_model_key):
    """Filters a DriftFile to only the rows belonging to host_model_key, mirroring GisDriftHostScope.Of."""
    host = normalize(host_model_key)
    rows = []
    problems = []
    for row in drift_file.rows:
        supplied = getattr(row, "supplied_unique_id", row.unique_id)
        why_not = _why_not_the_hosts(row.revit_key, supplied, host)
        if why_not is None:
            rows.append(row)
        else:
            problems.append(u"%s: %s" % (row.describe(), why_not))
    if not problems:
        return drift_file, []
    return DriftFile(drift_file.model, drift_file.applied_version, rows), problems


def plan(drift_file, current, standard=None, host_model=None):
    """The changes accepting the drift would make, and the rows that cannot be written.

    current(unique_id, parameter, binding) returns the parameter's text in the model, or None
    when the element or the parameter is missing. A row the model already agrees with is left
    out. Conflicts come with the rest; the button leaves them unticked."""
    changes = []
    problems = []
    if host_model is not None:
        drift_file, scope_problems = scope_to_host(drift_file, host_model)
        problems.extend(scope_problems)
    group_order = []
    groups = {}
    for row in drift_file.rows:
        if host_model is None:
            supplied = getattr(row, "supplied_unique_id", row.unique_id)
            unsafe = _why_unsafe_without_host(row.revit_key, supplied)
            if unsafe is not None:
                problems.append(u"%s: %s" % (row.describe(), unsafe))
                continue
        lookup_uid = base_unique_id(row.unique_id)
        where = target(row)
        if where is None:
            problems.append(u"%s: no Revit parameter holds this field; change it in Revit by hand (GDB: %s)."
                            % (row.describe(), row.gdb or u"(empty)"))
            continue
        parameter, binding = where
        new = row.gdb
        if row.gdb_category:
            new = row.gdb_category
            if row.gdb_restriction:
                restriction = current(lookup_uid, RESTRICTION_PARAMETER, TYPE)
                if side_of_gates(restriction) != row.gdb_restriction:
                    problems.append(u"%s: the GDB's %s needs a floor type with %s %s (this one has %s); "
                                    u"change the floor type in Revit by hand."
                                    % (row.describe(), row.gdb, RESTRICTION_PARAMETER,
                                       row.gdb_restriction, restriction or u"none"))
                    continue
        if standard is not None or parameter == "ordinal":
            value, problem = parameter_table.check_value(parameter, new, standard)
            if problem:
                problems.append(u"%s: %s" % (row.describe(), problem))
                continue
            new = value
        old = current(lookup_uid, parameter, binding)
        if old is None:
            problems.append(u"%s: the element or its %s parameter is not in this model." % (row.describe(), parameter))
            continue
        if lookup_uid != row.unique_id:
            row = DriftRow(
                row.revit_key, lookup_uid, row.layer, row.field, row.parameter, row.guid,
                row.binding, row.label, row.revit, row.gdb, row.base, row.conflict,
                row.gdb_category, row.gdb_restriction,
                supplied_unique_id=getattr(row, "supplied_unique_id", row.unique_id))
        key = (lookup_uid, parameter, binding)
        if key not in groups:
            group_order.append(key)
            groups[key] = []
        groups[key].append((row, new, old))

    for key in group_order:
        lookup_uid, parameter, binding = key
        entries = groups[key]
        distinct_values = []
        for _, candidate_new, _ in entries:
            if not any(_same(parameter, existing, candidate_new) for existing in distinct_values):
                distinct_values.append(candidate_new)
        if len(distinct_values) > 1:
            shown = sorted(normalize(v) or u"(empty)" for v in distinct_values)
            has_conflict = any(item_row.conflict for item_row, _, _ in entries)
            describe = min(item_row.describe() for item_row, _, _ in entries)
            conflict_note = u" (also changed in Revit since the last apply)" if has_conflict else u""
            problems.append(
                u"%s: multiple differing GDB values (%s) target the same Revit parameter %s on %s%s; "
                u"change it in Revit by hand. %s"
                % (describe, u", ".join(shown), parameter, lookup_uid, conflict_note, _NOTHING_WRITTEN))
            continue
        first_row, agreed_new, old = entries[0]
        if len(entries) > 1 and any(candidate_new != agreed_new for _, candidate_new, _ in entries[1:]):
            agreed_new = normalize(agreed_new)
        if _same(parameter, old, agreed_new):
            continue
        changes.append(Change(
            first_row, parameter, binding, old, agreed_new,
            rows=[item_row for item_row, _, _ in entries]))
    return changes, problems


def side_of_gates(restriction):
    """rachi_nai or rachi_gai however the type spells it (RACHI_GAI, rachinai, rachi-nai), as the
    export writes it; any other restriction stripped."""
    text = normalize(restriction or u"")
    compact = u"".join(c for c in text if c not in u"_-" and not c.isspace()).lower()
    return {u"rachinai": u"rachi_nai", u"rachigai": u"rachi_gai"}.get(compact, text)


def _same(parameter, old, new):
    if parameter in parameter_table.INTEGER_COLUMNS:
        try:
            return int(old) == int(new)
        except ValueError:
            return False
    return normalize(old) == normalize(new)


def _unique_id_of(revit_key):
    parts = _text(revit_key).split(KEY_SEPARATOR)
    return base_unique_id(parts[1]) if len(parts) >= 3 else u""


def _is_str(value):
    try:
        return isinstance(value, basestring)  # noqa: F821  (IronPython 2.7)
    except NameError:
        return isinstance(value, str)


def _is_int(value):
    if isinstance(value, bool):
        return False
    try:
        return isinstance(value, (int, long))  # noqa: F821  (IronPython 2.7)
    except NameError:
        return isinstance(value, int)


def _is_finite_number(value):
    if isinstance(value, bool):
        return False
    if _is_int(value):
        return True
    if isinstance(value, float):
        return not math.isnan(value) and not math.isinf(value)
    return False


def _string_field(obj, field, context):
    if field not in obj:
        return u""
    value = obj[field]
    if not _is_str(value):
        raise ValueError(u"The drift file's %s.%s must be a string." % (context, field))
    return _text(value)


def _optional_string_field(obj, field, context):
    if field not in obj or obj[field] is None:
        return u""
    value = obj[field]
    if not _is_str(value):
        raise ValueError(u"The drift file's %s.%s must be a string or null." % (context, field))
    return _text(value)


def _bool_field(obj, field, context):
    if field not in obj:
        return False
    value = obj[field]
    if not isinstance(value, bool):
        raise ValueError(u"The drift file's %s.%s must be a boolean." % (context, field))
    return value


def _validate_optional_epsg(data):
    if "epsg" not in data or data["epsg"] is None:
        return
    value = data["epsg"]
    if not _is_int(value) or value < 0 or value > 0x7FFFFFFF:
        raise ValueError(u"The drift file's epsg must be a non-negative integer.")


def _validate_string_array(data, field):
    if field not in data:
        return
    items = data[field]
    if not isinstance(items, list):
        raise ValueError(u"The drift file's %s field must be a JSON array of strings." % field)
    for index, item in enumerate(items):
        if not _is_str(item):
            raise ValueError(u"The drift file's %s[%d] must be a string." % (field, index))


def _validate_not_placed_stops(data):
    if "notPlacedStops" not in data:
        return
    items = data["notPlacedStops"]
    if not isinstance(items, list):
        raise ValueError(u"The drift file's notPlacedStops field must be a JSON array.")
    for index, item in enumerate(items):
        if not isinstance(item, dict):
            raise ValueError(u"The drift file's notPlacedStops[%d] must be a JSON object." % index)
        context = u"notPlacedStops[%d]" % index
        _string_field(item, "revitKey", context)
        _string_field(item, "layer", context)
        _string_field(item, "levelId", context)


def _validate_shapes(data):
    if "shapes" not in data:
        return
    items = data["shapes"]
    if not isinstance(items, list):
        raise ValueError(u"The drift file's shapes field must be a JSON array.")
    for index, entry in enumerate(items):
        if not isinstance(entry, dict):
            raise ValueError(u"The drift file's shapes[%d] must be a JSON object." % index)
        context = u"shapes[%d]" % index
        for field in ("edit", "revitKey", "uniqueId", "layer", "label", "levelId", "group"):
            _string_field(entry, field, context)
        _bool_field(entry, "keeps", context)
        for field in ("gdbName", "gdbAltName", "gdbCategory", "gdbRestriction"):
            _optional_string_field(entry, field, context)
        if "outline" in entry and entry["outline"] is not None:
            _validate_outline(entry["outline"], context)


def _validate_outline(geometry, context):
    outline_ctx = u"%s.outline" % context
    if not isinstance(geometry, dict):
        raise ValueError(u"The drift file's %s must be a GeoJSON object or null." % outline_ctx)
    geom_type = _string_field(geometry, "type", outline_ctx)
    coordinates = geometry.get("coordinates")
    if geom_type == u"Polygon":
        _validate_rings(coordinates, u"%s.coordinates" % outline_ctx)
    elif geom_type == u"MultiPolygon":
        if not isinstance(coordinates, list):
            raise ValueError(u"The drift file's %s.coordinates must be a JSON array." % outline_ctx)
        for idx, poly in enumerate(coordinates):
            _validate_rings(poly, u"%s.coordinates[%d]" % (outline_ctx, idx))
    else:
        raise ValueError(u"The drift file's %s has unsupported geometry type '%s'." % (outline_ctx, geom_type))


def _validate_rings(rings, context):
    if not isinstance(rings, list):
        raise ValueError(u"The drift file's %s must be a JSON array of rings." % context)
    for ring_index, ring in enumerate(rings):
        if not isinstance(ring, list):
            raise ValueError(u"The drift file's %s[%d] must be a JSON array of points." % (context, ring_index))
        for pt_index, point in enumerate(ring):
            if (not isinstance(point, list) or len(point) < 2 or
                    not _is_finite_number(point[0]) or not _is_finite_number(point[1])):
                raise ValueError(u"The drift file's %s[%d][%d] must be a finite [x, y] coordinate pair."
                                 % (context, ring_index, pt_index))


def _text(value):
    return parameter_table._text(value) if value is not None else u""
