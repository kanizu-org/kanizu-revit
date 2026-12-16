#!/usr/bin/env python3
"""Generate and verify docs/revit-template-guide.md from Kanizu GIS v3 and Starter Kit specs.

Uses Python standard library modules only. Output is deterministic UTF-8 with LF line endings.

Usage:
    python tools/generate_revit_template_guide.py
    python tools/generate_revit_template_guide.py --check
    python tools/generate_revit_template_guide.py --stdout
"""

from __future__ import annotations

import argparse
import difflib
import json
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any


REGEN_COMMAND = "python tools/generate_revit_template_guide.py"
CHECK_COMMAND = "python tools/generate_revit_template_guide.py --check"
TESTS_COMMAND = "python -m unittest discover -s tools/tests"


class SpecValidationError(ValueError):
    """Raised when starter-kit or standard specification files are inconsistent or invalid."""


@dataclass(frozen=True)
class SharedParameterEntry:
    name: str
    guid: str
    data_type: str
    binding: str
    categories: tuple[str, ...]
    user_modifiable: bool
    description: str


@dataclass(frozen=True)
class SpecBundle:
    kit: dict[str, Any]
    rte: dict[str, Any]
    materials_3d: dict[str, Any]
    starter_families: tuple[tuple[dict[str, Any], dict[str, Any]], ...]
    shared_parameters: tuple[SharedParameterEntry, ...]
    floor_types: dict[str, Any]
    families_registry: dict[str, Any]
    opening_types: dict[str, Any]
    color_theme: dict[str, Any]


def _load_json(path: Path) -> dict[str, Any]:
    if not path.is_file():
        raise SpecValidationError(f"Required specification file is missing: {path}")
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except json.JSONDecodeError as exc:
        raise SpecValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(data, dict):
        raise SpecValidationError(f"Expected JSON object in {path}")
    return data


def _parse_shared_parameters_txt(path: Path) -> dict[str, dict[str, Any]]:
    if not path.is_file():
        raise SpecValidationError(f"Required shared parameter file is missing: {path}")
    entries: dict[str, dict[str, Any]] = {}
    for line_no, raw_line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), start=1):
        if not raw_line.startswith("PARAM\t"):
            continue
        parts = raw_line.split("\t")
        if len(parts) < 9:
            raise SpecValidationError(f"Malformed PARAM row at {path}:{line_no}")
        guid = parts[1].strip()
        name = parts[2].strip()
        data_type = parts[3].strip().lower()
        description = parts[7].strip()
        user_modifiable = parts[8].strip() == "1"
        if name in entries:
            raise SpecValidationError(f"Duplicate parameter '{name}' in {path}")
        entries[name] = {
            "guid": guid,
            "data_type": data_type,
            "description": description,
            "user_modifiable": user_modifiable,
        }
    return entries


def load_specs(repo_root: Path) -> SpecBundle:
    standards_dir = repo_root / "standards"
    kit_dir = standards_dir / "starter-kit"

    kit = _load_json(kit_dir / "kit.json")
    if kit.get("schema") != "kanizu.starter-kit":
        raise SpecValidationError(
            f"Unexpected kit.json schema '{kit.get('schema')}', expected 'kanizu.starter-kit'."
        )

    rte_spec_rel = kit.get("rteSpec")
    materials_spec_rel = kit.get("materialsSpec")
    if not isinstance(rte_spec_rel, str) or not rte_spec_rel:
        raise SpecValidationError("kit.json is missing rteSpec.")
    if not isinstance(materials_spec_rel, str) or not materials_spec_rel:
        raise SpecValidationError("kit.json is missing materialsSpec.")

    rte = _load_json(kit_dir / rte_spec_rel)
    if rte.get("schema") != "kanizu.starter-kit.rte":
        raise SpecValidationError(
            f"Unexpected rte.json schema '{rte.get('schema')}', expected 'kanizu.starter-kit.rte'."
        )

    materials_3d = _load_json(kit_dir / materials_spec_rel)
    if materials_3d.get("schema") != "kanizu.starter-kit.materials-3d":
        raise SpecValidationError(
            f"Unexpected materials-3d.json schema '{materials_3d.get('schema')}', "
            "expected 'kanizu.starter-kit.materials-3d'."
        )

    bindings_json = _load_json(standards_dir / "shared-parameter-bindings.json")
    shared_txt = _parse_shared_parameters_txt(standards_dir / "KanizuGIS.SharedParameters.txt")
    floor_types = _load_json(standards_dir / "floor-types.json")
    families_registry = _load_json(standards_dir / "families.json")
    opening_types = _load_json(standards_dir / "opening-types.json")
    color_theme = _load_json(standards_dir / "color_theme.json")

    standard_versions = {
        "kit.json": kit.get("gisStandardVersion"),
        "rte.json": rte.get("gisStandardVersion"),
        "floor-types.json": floor_types.get("standard_version"),
        "opening-types.json": opening_types.get("standard_version"),
    }
    distinct_versions = set(standard_versions.values())
    if len(distinct_versions) != 1 or not isinstance(next(iter(distinct_versions)), int):
        raise SpecValidationError(f"Mismatched GIS standard versions across specs: {standard_versions}")

    canonical_vt = rte.get("canonicalExportViewTemplate")
    if canonical_vt != "GIS Export":
        raise SpecValidationError(
            f"Canonical 2D export view template must be 'GIS Export', found '{canonical_vt}'."
        )

    view_templates = rte.get("viewTemplates", [])
    canonical_matches = [vt for vt in view_templates if vt.get("name") == canonical_vt]
    if len(canonical_matches) != 1:
        raise SpecValidationError(f"Expected exactly one '{canonical_vt}' entry in rte.json viewTemplates.")
    if not canonical_matches[0].get("isCanonical2DExport"):
        raise SpecValidationError(f"View template '{canonical_vt}' must set isCanonical2DExport=true.")
    if canonical_matches[0].get("allowVisibilityHidingFilters") is not False:
        raise SpecValidationError(
            f"View template '{canonical_vt}' must set allowVisibilityHidingFilters=false."
        )

    hygiene = rte.get("hygiene", {})
    forbidden_schedule_cats = set(hygiene.get("forbiddenScheduleCategories", []))
    forbidden_schedule_cats.add("OST_Levels")
    for sched in rte.get("schedules", []):
        cat = sched.get("category", "")
        if cat in forbidden_schedule_cats:
            raise SpecValidationError(
                f"Schedule '{sched.get('name')}' targets forbidden category '{cat}'."
            )

    for qa_filter in rte.get("qaViewFilters", []):
        if qa_filter.get("visible") is not True:
            raise SpecValidationError(
                f"QA view filter '{qa_filter.get('name')}' must keep visible=true (KZ-VIEW-004)."
            )

    starter_families: list[tuple[dict[str, Any], dict[str, Any]]] = []
    seen_family_ids: set[str] = set()
    for entry in kit.get("families", []):
        fam_id = entry.get("id")
        spec_rel = entry.get("specPath")
        if not fam_id or not spec_rel:
            raise SpecValidationError(f"Invalid family entry in kit.json: {entry}")
        if fam_id in seen_family_ids:
            raise SpecValidationError(f"Duplicate family id '{fam_id}' in kit.json.")
        seen_family_ids.add(fam_id)

        fam_spec = _load_json(kit_dir / spec_rel)
        if fam_spec.get("schema") != "kanizu.starter-kit.family":
            raise SpecValidationError(
                f"Unexpected family schema '{fam_spec.get('schema')}' in {spec_rel}."
            )
        if fam_spec.get("id") != fam_id:
            raise SpecValidationError(
                f"Family id mismatch: kit.json has '{fam_id}', {spec_rel} has '{fam_spec.get('id')}'."
            )
        starter_families.append((entry, fam_spec))

    # Cross-check shared-parameter-bindings.json against KanizuGIS.SharedParameters.txt.
    shared_parameters: list[SharedParameterEntry] = []
    seen_param_names: set[str] = set()
    seen_param_guids: set[str] = set()
    for param in bindings_json.get("parameters", []):
        name = param["name"]
        guid = param["guid"]
        data_type = param["data_type"].lower()
        binding = param["binding"]
        categories = tuple(param["categories"])
        user_modifiable = bool(param["user_modifiable"])

        if name in seen_param_names:
            raise SpecValidationError(f"Duplicate parameter '{name}' in shared-parameter-bindings.json.")
        if guid.lower() in seen_param_guids:
            raise SpecValidationError(f"Duplicate GUID '{guid}' in shared-parameter-bindings.json.")
        seen_param_names.add(name)
        seen_param_guids.add(guid.lower())

        txt_row = shared_txt.get(name)
        if txt_row is None:
            raise SpecValidationError(
                f"Parameter '{name}' is in shared-parameter-bindings.json but missing from KanizuGIS.SharedParameters.txt."
            )
        if txt_row["guid"].lower() != guid.lower():
            raise SpecValidationError(
                f"GUID mismatch for '{name}': bindings has {guid}, txt has {txt_row['guid']}."
            )
        if txt_row["data_type"] != data_type:
            raise SpecValidationError(
                f"Data type mismatch for '{name}': bindings has {data_type}, txt has {txt_row['data_type']}."
            )
        if txt_row["user_modifiable"] != user_modifiable:
            raise SpecValidationError(
                f"user_modifiable mismatch for '{name}' between bindings JSON and SharedParameters.txt."
            )

        shared_parameters.append(
            SharedParameterEntry(
                name=name,
                guid=guid,
                data_type=data_type,
                binding=binding,
                categories=categories,
                user_modifiable=user_modifiable,
                description=txt_row["description"],
            )
        )

    extra_in_txt = set(shared_txt.keys()) - seen_param_names
    if extra_in_txt:
        raise SpecValidationError(
            f"Parameters in KanizuGIS.SharedParameters.txt missing from shared-parameter-bindings.json: "
            f"{sorted(extra_in_txt)}"
        )

    # Validate families.json uniqueness.
    seen_kinds: set[str] = set()
    seen_registered_families: dict[str, str] = {}
    for kind_entry in families_registry.get("kinds", []):
        kind = kind_entry["kind"]
        if kind in seen_kinds:
            raise SpecValidationError(f"Duplicate kind '{kind}' in standards/families.json.")
        seen_kinds.add(kind)
        for fam_name in kind_entry.get("families", []):
            if fam_name in seen_registered_families:
                raise SpecValidationError(
                    f"Family '{fam_name}' appears under both '{seen_registered_families[fam_name]}' "
                    f"and '{kind}' in standards/families.json."
                )
            seen_registered_families[fam_name] = kind

    # Cross-check floor-types.json materials against color_theme.json areas.
    theme_hex_by_area = {area["key"]: area["hex"].upper() for area in color_theme.get("areas", [])}
    for mat in floor_types.get("materials", []):
        area_key = mat.get("area")
        if area_key == "unlisted":
            continue
        expected_hex = theme_hex_by_area.get(area_key)
        if expected_hex is None:
            raise SpecValidationError(
                f"Material '{mat.get('name')}' references unknown color_theme.json area '{area_key}'."
            )
        if mat.get("fill", "").upper() != expected_hex:
            raise SpecValidationError(
                f"Material '{mat.get('name')}' fill '{mat.get('fill')}' disagrees with "
                f"color_theme.json '{expected_hex}'."
            )

    return SpecBundle(
        kit=kit,
        rte=rte,
        materials_3d=materials_3d,
        starter_families=tuple(starter_families),
        shared_parameters=tuple(shared_parameters),
        floor_types=floor_types,
        families_registry=families_registry,
        opening_types=opening_types,
        color_theme=color_theme,
    )


def _escape_cell(text: str) -> str:
    return text.replace("|", "\\|").replace("\n", " ").strip()


def _md_table(headers: list[str], rows: list[list[str]]) -> str:
    lines = [
        "| " + " | ".join(_escape_cell(h) for h in headers) + " |",
        "| " + " | ".join("---" for _ in headers) + " |",
    ]
    for row in rows:
        lines.append("| " + " | ".join(_escape_cell(c) for c in row) + " |")
    return "\n".join(lines)


def _format_number(value: int | float) -> str:
    if isinstance(value, float) and value.is_integer():
        return str(int(value))
    return str(value)


def _format_code_list(items: list[str] | tuple[str, ...]) -> str:
    if not items:
        return "None"
    return ", ".join(f"`{item}`" for item in items)


def _format_filter_rules(rules: list[dict[str, Any]]) -> str:
    if not rules:
        return "None"
    formatted: list[str] = []
    for rule in rules:
        param = rule["parameter"]
        op = rule["operator"]
        val = rule.get("value", "")
        if val:
            formatted.append(f"`{param} {op} '{val}'`")
        else:
            formatted.append(f"`{param} {op}`")
    return " and ".join(formatted)


def _format_required_family_params(spec: dict[str, Any]) -> str:
    params = spec.get("sharedParameters", [])
    required = [p for p in params if p.get("required")]
    if not required:
        optional_names = [p["name"] for p in params if not p.get("required")]
        if optional_names:
            return f"None required ({_format_code_list(optional_names)} optional)"
        return "None required"
    parts: list[str] = []
    for param in required:
        name = param["name"]
        binding = param["binding"]
        default_val = param.get("defaultValue", "")
        if default_val:
            parts.append(f"`{name}` ({binding}, default `{default_val}`)")
        else:
            parts.append(f"`{name}` ({binding})")
    return ", ".join(parts)


def _sanitize_spec_prose(text: str) -> str:
    cleaned = text.strip()
    cleaned = cleaned.replace("—", ", ").replace("–", " to ")
    cleaned = cleaned.replace("“", '"').replace("”", '"').replace("‘", "'").replace("’", "'")
    return cleaned


def render_guide(specs: SpecBundle) -> str:
    kit = specs.kit
    rte = specs.rte
    budgets = kit["budgets"]
    clearances = budgets["antiZFightingClearancesMm"]
    hygiene = rte["hygiene"]
    starting_view = rte["startingView"]

    kit_version = kit["kitVersion"]
    std_version = kit["gisStandardVersion"]
    revit_years = list(kit["supportedRevitVersions"])
    revit_years_text = " and ".join(f"Revit {year}" for year in revit_years)
    template_name = rte["templateName"]
    template_file = f"{template_name}.rte"
    canonical_vt = rte["canonicalExportViewTemplate"]

    all_families = specs.starter_families
    required_families = [item for item in all_families if not item[0].get("optional", False)]
    optional_families = [item for item in all_families if item[0].get("optional", False)]

    schedules = rte["schedules"]
    review_schedules = [s for s in schedules if s.get("kind") == "review"]
    exception_schedules = [s for s in schedules if s.get("kind") == "exception"]

    materials_2d = specs.floor_types["materials"]
    floor_types_list = specs.floor_types["floor_types"]
    former_names = specs.floor_types.get("former_names", [])
    materials_3d = specs.materials_3d["materials"]
    view_templates = rte["viewTemplates"]
    qa_filters = rte["qaViewFilters"]
    line_styles = rte["lineStyles"]
    system_families = rte["systemFamilies"]

    zip_names = [f"`Kanizu-Revit-StarterKit-v{kit_version}-Revit{year}.zip`" for year in revit_years]
    zip_list_text = " and ".join(zip_names)
    optional_names_text = (
        ", ".join(f"`{spec['familyName']}`" for _, spec in optional_families)
        if optional_families
        else "none"
    )
    gis_kind_param = next((p for p in specs.shared_parameters if p.name == "gis_kind"), None)
    gis_kind_guid = gis_kind_param.guid if gis_kind_param is not None else "unknown"
    theme_area_count = len(specs.color_theme.get("areas", []))

    sections: list[str] = []

    sections.append(
        "\n".join(
            [
                "<!--",
                "  GENERATED FILE. Do not edit by hand.",
                "  Sources: standards/starter-kit/* and standards/*",
                f"  Regenerate: {REGEN_COMMAND}",
                f"  Check: {CHECK_COMMAND}",
                "-->",
                "",
                "# Kanizu Revit template and Starter Kit guide",
                "",
                (
                    f"This guide covers Starter Kit `v{kit_version}` and Kanizu GIS standard `v{std_version}` "
                    f"for {revit_years_text}. It covers how to prepare `{template_file}`, how **Prepare template** "
                    f"behaves on an existing file, what the {len(schedules)} QA schedules check, and how to verify "
                    "templates and `.rfa` families."
                ),
            ]
        )
    )

    # Section 1: Supported Revit versions and ribbon layout
    ribbon_rows = [
        [
            "Project",
            "**Project**, **New project**, **Coordinates**",
            "Create a project from the template, run **Generate Starter Kit...**, or set coordinates. **New project** is native and works without WebView2 or an open document.",
        ],
        [
            "Station",
            "**Kanizu Sync**, **Native Sync from Kanizu**, **Contractor handover check**, **PLATEAU Context**",
            "Sync with Kanizu bundles, run the native handover receipt check, or import PLATEAU context. The **Kanizu Sync** menu opens **Pull latest** and **Send changes** for review. **Native Sync from Kanizu** and **Contractor handover check** work without WebView2.",
        ],
        [
            "Deliver",
            "**Export**, **Settings**, **Updates**, **Help**, **Check**",
            "Export 2D and 3D packages, change settings, or open **GIS standard** (`#/check`) through **Check**.",
        ],
    ]

    sections.append(
        "\n".join(
            [
                "## Supported Revit versions and ribbon entry points",
                "",
                (
                    f"Kanizu Revit supports {revit_years_text}. Revit 2024 runs the `net48` add-in and Revit 2027 "
                    "runs the `net10.0-windows` add-in. Both versions embed the same `standards/` and "
                    "`standards/starter-kit/` files."
                ),
                "",
                (
                    f"You can build separate Starter Kit archives for each supported year ({zip_list_text}) from the "
                    "same specs. Revit 2027 also upgrades a `.rte` file built in Revit 2024 when you open it."
                ),
                "",
                "The **Kanizu Revit** ribbon organizes commands into three panels:",
                "",
                _md_table(["Panel", "Buttons", "Template and sync role"], ribbon_rows),
                "",
                (
                    "Opening **Check** (`#/check`) reads and changes nothing on its own. Click **Check model** "
                    "to audit the active document, then review the preview before clicking an apply button."
                ),
            ]
        )
    )

    # Section 2: Preparing the Starter Kit and templates
    sections.append(
        "\n".join(
            [
                "## Prepare the Starter Kit and templates",
                "",
                (
                    "Choose the full Starter Kit builder when you need a fresh `KanizuStationStarter.rte` and all "
                    f"{len(all_families)} `KNZ_*` `.rfa` families. Choose **Prepare template** when you want to bring "
                    "an existing `.rte` template or `.rvt` project onto Kanizu GIS standard "
                    f"`v{std_version}` without rebuilding it from scratch."
                ),
                "",
                "### Build the Starter Kit inside Revit",
                "",
                (
                    "This path uses the v3 specs embedded in the add-in. You do not need a Git checkout or "
                    "PowerShell script."
                ),
                "",
                "1. On the **Kanizu Revit** tab, in the **Project** panel, click **New project**. This works on Revit Home with no document open.",
                "2. In the template row, click **Generate Starter Kit...** and confirm the output folder.",
                (
                    "3. Wait for Revit to build the `.rfa` families and `"
                    f"{template_file}` from your installed English or Japanese metric seed templates."
                ),
                (
                    "4. Confirm the generated files in the output folder: `"
                    f"{template_file}`, `Families/*.rfa`, `manifest.json`, `manifest-diff.json`, "
                    "`build-report.json`, `README.md`, and `START_HERE.txt`."
                ),
                "",
                (
                    f"By default, Kanizu Revit writes outputs to "
                    f"`%LocalAppData%\\KanizuRevit\\StarterKit\\v{kit_version}\\Revit<year>\\` and saves the last "
                    "used template path per Revit year in `%LocalAppData%\\KanizuRevit\\starter-kit-settings.json`."
                ),
                "",
                "### Build and package the Starter Kit from the command line",
                "",
                "Run `scripts/Build-StarterKit.ps1` on a Windows machine with Revit 2024, Revit 2027, or both installed:",
                "",
                "```powershell",
                f"pwsh scripts/Build-StarterKit.ps1 -RevitYears {','.join(revit_years)}",
                "```",
                "",
                (
                    "To package pre-built per-year staging folders without launching Revit, pass "
                    "`-SkipRevitLaunch -ArtifactsDir <dir>` with one subfolder per year (for example, `2024` and `2027`). "
                    f"The script validates `standards/starter-kit/`, checks `manifest.json` and `manifest-diff.json`, "
                    f"writes `SHA256SUMS.txt`, and creates {zip_list_text}."
                ),
                "",
                "### Prepare an existing template or project with Prepare template",
                "",
                "1. Open the `.rte` template or `.rvt` project in Revit.",
                "2. On the **Deliver** panel, click **Check**, then click **Check model**.",
                (
                    "3. Confirm the readiness mode. **Check** selects **Template** mode for `.rte` files and empty "
                    "unsaved models, and **Project** mode for `.rvt` files."
                ),
                (
                    "4. In **Template** mode, click **Prepare template**. In **Project** mode, click the create "
                    "schedules and view template button in the footer bar."
                ),
                "5. Load any required station `.rfa` families, verify readiness, and save the file.",
                "",
                (
                    "**Prepare template** runs idempotently inside one undoable Revit transaction "
                    "(`Kanizu GIS: Prepare template`). It applies these changes:"
                ),
                "",
                (
                    f"- Binds all {len(specs.shared_parameters)} frozen shared parameters from "
                    "`standards/KanizuGIS.SharedParameters.txt` with their shipped GUIDs, bindings, and categories."
                ),
                (
                    f"- Creates or updates all {len(materials_2d)} `GIS_*` 2D floor materials from "
                    "`standards/floor-types.json`."
                ),
                (
                    f"- Creates or updates all {len(floor_types_list)} standard `j *_床` floor types with "
                    "`gis_category`, `gis_restriction`, and top-layer material."
                ),
                f"- Stamps `gis_standard_version = {std_version}` on Project Information.",
                (
                    "- In **Project** mode only, creates missing `GIS_*` export plan views and assigns missing "
                    "`level_id` values. In **Template** mode, it leaves `level_id` unset to keep zero project identity."
                ),
                (
                    f"- Creates or updates the {len(schedules)} standard QA schedules by adding missing required "
                    "fields and missing required filters."
                ),
                (
                    f"- Creates or repairs the canonical `{canonical_vt}` view template with Coarse detail, "
                    "Coordination discipline, cut plane 1200 mm, top clip 2300 mm, no underlay, Show Complete phase "
                    "filter, import categories hidden, export-read model categories visible, and only `GIS_*` line "
                    "styles visible."
                ),
                "",
                (
                    "Readiness recognizes the legacy `Kanizu GIS Export Plan` view template name on older drafts so "
                    "they are not flagged for a duplicate template. **Prepare template** and **Set up model** only "
                    f"create or repair `{canonical_vt}`. In **Project** mode, if all {len(schedules)} QA schedules "
                    f"and `{canonical_vt}` already exist, the primary action switches to **Set up model**."
                ),
                "",
                "**Prepare template** does not create or change these items:",
                "",
                (
                    f"- It does not build or load the {len(all_families)} `KNZ_*` `.rfa` families, the "
                    f"{len(materials_3d)} 3D materials (`K3D_*` and `M3D_*`), the {len(line_styles)} `GIS_*` line "
                    f"styles, the {len(system_families)} system family types, the {len(view_templates) - 1} other "
                    f"Starter Kit view templates, the {len(qa_filters)} QA view filters, the `GIS Area` color scheme, "
                    f"or the `{starting_view['name']}` starting view."
                ),
                (
                    "- It does not stamp `gis_kit_version`. Use the Starter Kit builder (`Generate Starter Kit...` "
                    "or `scripts/Build-StarterKit.ps1`) when you need the complete Starter Kit `.rte`."
                ),
                "- It never deletes existing elements, changes a floor's assigned type, or removes existing schedule filters.",
                "",
                "### Create a new station project from the template",
                "",
                (
                    f"Always start a station `.rvt` from `{template_file}` with **New project** on the **Project** "
                    "panel. Do not use Save As on an existing station `.rvt`, because copied `ModelId` and `level_id` "
                    "values break multi-building federation and Kanizu sync."
                ),
            ]
        )
    )

    # Section 3: Shared parameters and closed pick lists
    param_rows = [
        [
            f"`{p.name}`",
            f"`{p.guid}`",
            p.data_type,
            p.binding,
            "Yes" if p.user_modifiable else "No",
            _format_code_list(p.categories),
        ]
        for p in specs.shared_parameters
    ]

    domain_keys = [
        ("gis_door", "Door type exported to the opening `door` field"),
        ("gis_access_con", "Access control exported to the opening `access_con` field"),
        ("gis_opening_category", "Explicit IMDF opening category on doors and windows"),
        ("gis_fixture_type", "Explicit fixture subtype on fixture families"),
        ("gis_model_role", "Project workflow role on Project Information (blank acts as `authoring`)"),
    ]
    domain_rows: list[list[str]] = []
    for key, purpose in domain_keys:
        if key in specs.opening_types:
            domain_rows.append([f"`{key}`", _format_code_list(specs.opening_types[key]), purpose])
    # Include any extra closed domains if added to opening-types.json later.
    known_domain_keys = {k for k, _ in domain_keys}
    for key, values in specs.opening_types.items():
        if key in ("standard_version", "note") or key in known_domain_keys:
            continue
        if isinstance(values, list):
            domain_rows.append([f"`{key}`", _format_code_list(values), "Closed standard domain"])

    sections.append(
        "\n".join(
            [
                f"## Shared parameters ({len(specs.shared_parameters)} frozen GUIDs) and pick lists",
                "",
                (
                    "All shared parameters embedded inside `.rfa` families must come from "
                    "`standards/KanizuGIS.SharedParameters.txt` so their GUIDs and type or instance bindings match "
                    "project bindings and QA schedules."
                ),
                "",
                _md_table(
                    ["Parameter", "GUID", "Type", "Binding", "User editable", "Revit categories"],
                    param_rows,
                ),
                "",
                "### Closed parameter pick lists (`standards/opening-types.json`)",
                "",
                (
                    "Values outside these closed domains fail readiness validation for loaded and placed families "
                    f"under standard `v{std_version}`:"
                ),
                "",
                _md_table(["Parameter", "Allowed values", "Purpose"], domain_rows),
            ]
        )
    )

    # Section 4: Materials and standard floor types
    mat_2d_rows = [
        [f"`{m['name']}`", f"`{m['area']}`", m["name_ja"], f"`{m['fill']}`"]
        for m in materials_2d
    ]
    floor_rows = [
        [
            f"`{ft['name']}`",
            f"`{ft['gis_category']}`",
            f"`{ft['gis_restriction']}`" if ft.get("gis_restriction") else "Empty (by location)",
            f"`{ft['material']}`",
            f"`{ft['fill']}`",
        ]
        for ft in floor_types_list
    ]
    mat_3d_rows = [
        [
            f"`{m['name']}`",
            f"`{m['role']}`",
            f"`{m['hex']}`",
            f"{m['transparency']}%",
            f"`{m['alphaMode']}`",
            _sanitize_spec_prose(m["description"]),
        ]
        for m in materials_3d
    ]

    materials_block = [
        "## Materials and standard floor types",
        "",
        (
            f"Standard `v{std_version}` defines {len(materials_2d)} `GIS_*` 2D floor materials "
            f"({theme_area_count} theme areas from `standards/color_theme.json` plus `GIS_unlisted`), "
            f"{len(floor_types_list)} standard floor types, and {len(materials_3d)} Starter Kit 3D materials."
        ),
        "",
        f"### 2D floor materials ({len(materials_2d)} `GIS_*` materials)",
        "",
        _md_table(["Material", "Area key", "Japanese label", "Fill hex"], mat_2d_rows),
        "",
        f"### Standard floor types ({len(floor_types_list)} types)",
        "",
        _md_table(
            ["Floor type", "`gis_category`", "`gis_restriction`", "Material", "Fill hex"],
            floor_rows,
        ),
    ]

    if former_names:
        former_rows = [
            [f"`{entry['name']}`", _format_code_list(entry["now"])]
            for entry in former_names
        ]
        materials_block.extend(
            [
                "",
                "Legacy floor type names flagged by Audit and renamed by **Fix floor types**:",
                "",
                _md_table(["Former name", "Standard replacement"], former_rows),
            ]
        )

    materials_block.extend(
        [
            "",
            f"### Starter Kit 3D materials ({len(materials_3d)} `K3D_*` and `M3D_*` materials)",
            "",
            (
                "3D export passes `K3D_*` and `M3D_*` materials through unchanged across Kanizu palettes while "
                "remapping `GIS_*` floor materials. Recessed glazing uses opaque `K3D_Glass_Opaque` to avoid "
                "glTF alpha-sorting artifacts."
            ),
            "",
            _md_table(["Material", "Role", "Hex", "Transparency", "Alpha mode", "Purpose"], mat_3d_rows),
        ]
    )
    sections.append("\n".join(materials_block))

    # Section 5: Starter Kit families and approved family registry
    starter_fam_rows = [
        [
            f"`{spec['familyName']}`",
            entry["group"],
            "Optional" if entry.get("optional", False) else "Required",
            f"`{spec['category']}`",
            _format_required_family_params(spec),
            str(spec["triangleBudget"]["coarseMax"]),
            str(spec["triangleBudget"]["mediumFineMax"]),
        ]
        for entry, spec in all_families
    ]

    registry_notes: dict[str, str] = {
        "escalator": "`gis_direction` (`up`, `down`, `both`)",
        "moving_walkway": "`gis_direction` (`up`, `down`, `both`)",
        "elevator": "`gis_levels_served` (comma-separated level names or `short_name` values)",
        "ticket_gate": "`gis_fixture_type` (`turnstile`), `name`, `short_name`",
    }
    registry_rows = [
        [
            f"`{k['kind']}`",
            _format_code_list(k["families"]),
            _format_code_list(k["required_type_parameters"]),
            registry_notes.get(k["kind"], "None"),
        ]
        for k in specs.families_registry["kinds"]
    ]

    sections.append(
        "\n".join(
            [
                f"## Starter Kit families ({len(all_families)} families) and `.rfa` authoring rules",
                "",
                (
                    f"The Starter Kit defines {len(required_families)} required `.rfa` families and "
                    f"{len(optional_families)} optional family ({optional_names_text}). Each polygonal family "
                    "places its 2D Coarse footprint on subcategory `K_Footprint` (`K3D_Footprint`) and its 3D "
                    "Medium and Fine geometry on `K_Body`, `K_Glass`, `K_Accent`, and `K_Frame`."
                ),
                "",
                _md_table(
                    [
                        "Family",
                        "Group",
                        "Inclusion",
                        "Revit category",
                        "Required shared parameters",
                        "Coarse max triangles",
                        "Medium max triangles",
                    ],
                    starter_fam_rows,
                ),
                "",
                "### Approved circulation and ticket gate family names (`standards/families.json`)",
                "",
                (
                    f"Every type inside a listed family must set `gis_kind` (`{gis_kind_guid}`) "
                    "as a Type shared parameter matching its kind. Duplicating a type inside an approved family keeps "
                    "it standard when `gis_kind` stays intact. To approve another family name, add it under one "
                    "kind in `standards/families.json`."
                ),
                "",
                _md_table(
                    ["`gis_kind`", "Approved family names", "Required type parameters", "Key instance or fixture parameters"],
                    registry_rows,
                ),
                "",
                "### Door and window families (`OST_Doors` and `OST_Windows`)",
                "",
                (
                    "Prepared templates and projects bind `gis_door`, `gis_access_con`, and `gis_opening_category` "
                    "as Type shared parameters on `OST_Doors` (and `gis_opening_category` on `OST_Windows`). "
                    "Standalone `.rfa` door families do not need to embed them, because project bindings supply "
                    "them on load. If you do embed them in a `.rfa` file, use the exact shipped GUIDs, Type "
                    "binding, and closed-domain values from the tables above."
                ),
            ]
        )
    )

    # Section 6: Nine QA schedules
    schedule_rows = [
        [
            f"`{s['name']}`",
            "Exception (empty means pass)" if s.get("emptyMeansPass") else "Review",
            f"`{s['category']}`" if s.get("category") else "Multi-Category",
            _format_code_list(s["fields"]),
            _format_filter_rules(s.get("filters", [])),
        ]
        for s in schedules
    ]

    sections.append(
        "\n".join(
            [
                f"## QA schedules ({len(schedules)} total: {len(review_schedules)} review and {len(exception_schedules)} exception)",
                "",
                (
                    f"Both the Starter Kit builder and **Prepare template** align on the same {len(schedules)} QA "
                    "schedules from `standards/starter-kit/rte.json`:"
                ),
                "",
                _md_table(
                    ["Schedule name", "Kind", "Category", "Shared parameter fields", "Required filters (all ANDed)"],
                    schedule_rows,
                ),
                "",
                "**Prepare template** handles existing schedules under these rules:",
                "",
                (
                    f"- **Review schedules ({len(review_schedules)} schedules).** You can add custom filters such as "
                    "a level filter. **Prepare template** adds missing required fields and missing required filters "
                    "without removing existing filters."
                ),
                (
                    f"- **Exception schedules ({len(exception_schedules)} schedules).** Each exception schedule must "
                    "have zero rows before handover. Extra filters can hide broken elements and create a false pass, "
                    "so readiness flags unexpected filters for manual review. **Prepare template** never deletes your "
                    "filters. Remove conflicting filters from the standard schedule, or rename the schedule so "
                    "**Prepare template** can create a clean standard schedule, and use a copy for custom filters."
                ),
                (
                    "- **Key schedules, unfilterable schedules, and category mismatches.** If an existing schedule "
                    "uses a standard name with the wrong category, as a key schedule, or as a schedule type Revit "
                    "cannot filter, **Prepare template** skips it unchanged. Rename or delete the conflicting "
                    "schedule, then run **Prepare template** again."
                ),
                (
                    "- **Legacy `✗ Circulation incomplete` schedule.** Separate escalator and moving walkway "
                    "exception schedules replace it because Revit ANDs schedule filters. **Prepare template** leaves "
                    "the legacy schedule in place if an older template still contains it."
                ),
                (
                    "- **Levels cannot be scheduled.** Revit does not allow `OST_Levels` in "
                    "`ViewSchedule.CreateSchedule`. Check `ordinal` and `short_name` with Project mode's "
                    "`level-metadata` readiness check and edit values on the **Parameters** tab in **Check**."
                ),
            ]
        )
    )

    # Section 7: View templates, QA filters, line styles, system families, and starting view
    vt_rows = [
        [
            f"`{vt['name']}`",
            vt["viewType"],
            vt["detailLevel"],
            "Yes" if vt.get("isCanonical2DExport") else "No",
            str(len(vt.get("filters", []))),
            _format_code_list(vt.get("hideSubcategories", [])),
        ]
        for vt in view_templates
    ]

    qa_filter_rows = [
        [
            f"`{f['name']}`",
            f["severity"],
            f"`{f['overrideColorHex']}`",
            _format_code_list(f["categories"]),
            _format_filter_rules(f["rules"]),
        ]
        for f in qa_filters
    ]

    line_style_rows = [
        [
            f"`{ls['name']}`",
            str(ls["lineWeight"]),
            f"`{ls['colorHex']}`",
            ls["linePattern"],
            _sanitize_spec_prose(ls["purpose"]),
        ]
        for ls in line_styles
    ]

    sys_fam_rows = []
    for sf in system_families:
        details: list[str] = []
        if "thicknessMm" in sf:
            details.append(f"thickness {sf['thicknessMm']} mm")
        if "defaultHeightMm" in sf:
            details.append(f"height {sf['defaultHeightMm']} mm")
        if "triangleBudgetPerFlight" in sf:
            details.append(f"budget {sf['triangleBudgetPerFlight']} triangles per flight")
        if "gisCategory" in sf:
            details.append(f"`gis_category={sf['gisCategory']}`")
        sys_fam_rows.append(
            [
                f"`{sf['id']}`",
                f"`{sf['typeName']}`",
                f"`{sf['category']}`",
                f"`{sf['materialRef']}`",
                ", ".join(details) if details else _sanitize_spec_prose(sf["description"]),
            ]
        )

    sections.append(
        "\n".join(
            [
                "## View templates, QA filters, line styles, and system families",
                "",
                (
                    f"The Starter Kit `{template_file}` configures {len(view_templates)} view templates, "
                    f"{len(qa_filters)} QA view filters, {len(line_styles)} `GIS_*` line styles, "
                    f"{len(system_families)} system family types, the `GIS Area` color fill scheme, and the "
                    f"`{starting_view['name']}` bilingual ({', '.join(starting_view['languages'])}) drafting view."
                ),
                "",
                f"### View templates ({len(view_templates)} templates)",
                "",
                _md_table(
                    ["View template", "View type", "Detail level", "Canonical 2D export", "QA filters", "Hidden subcategories"],
                    vt_rows,
                ),
                "",
                f"### QA view filters ({len(qa_filters)} color-override filters)",
                "",
                (
                    "All QA view filters keep `visible = true` so they highlight elements by color without hiding "
                    "geometry (`KZ-VIEW-004`)."
                ),
                "",
                _md_table(["Filter name", "Severity", "Color hex", "Categories", "Rules (all ANDed)"], qa_filter_rows),
                "",
                f"### Line styles ({len(line_styles)} styles) and system families ({len(system_families)} types)",
                "",
                _md_table(["Line style", "Weight", "Color hex", "Pattern", "Purpose"], line_style_rows),
                "",
                _md_table(["System family ID", "Revit type name", "Category", "Material", "Key properties"], sys_fam_rows),
            ]
        )
    )

    # Section 8: Budgets, hygiene rules, and limits
    forbidden_identity_list = _format_code_list(hygiene["forbiddenIdentityFields"])
    forbidden_sched_list = _format_code_list(hygiene["forbiddenScheduleCategories"])
    budget_rows = [
        ["Maximum `.rfa` file size", f"`{budgets['maxRfaFileSizeKb']} KB` per family"],
        ["Maximum `.rte` file size", f"`{budgets['maxRteFileSizeMb']} MB` for `{template_file}`"],
        ["Coarse family triangle budget", f"`{budgets['maxCoarseTrianglesPerFamily']}` triangles per family"],
        ["Medium and Fine family triangle budget", f"`{budgets['maxMediumTrianglesPerFamily']}` triangles per family"],
        ["Monolithic stair flight budget", f"`{budgets['maxStairFlightTriangles']}` triangles per flight"],
        ["Slab anti-Z-fighting clearance", f"`{_format_number(clearances['slabClearMm'])} mm`"],
        ["Side anti-Z-fighting clearance", f"`{_format_number(clearances['sideClearMm'])} mm`"],
        ["Glass tuck clearance", f"`{_format_number(clearances['glassTuckMm'])} mm`"],
        ["External `.rfa` folder scan cap", "`200` `.rfa` files per scan (`RfaFamilyValidator.MaxFilesPerScan`)"],
    ]
    sections.append(
        "\n".join(
            [
                "## Budgets, hygiene rules, and limits",
                "",
                "The Starter Kit specs (`standards/starter-kit/kit.json` and `rte.json`) enforce these numeric budgets:",
                "",
                _md_table(["Limit", "Value"], budget_rows),
                "",
                "Templates and export views must also satisfy these hygiene rules:",
                "",
                (
                    f"- **Zero-identity template hygiene (`KZ-TPL-001`, `KZ-TPL-002`).** A reusable `.rte` must have "
                    f"zero worksets and zero baked-in identity values ({forbidden_identity_list})."
                ),
                (
                    f"- **No hide filters on export views (`KZ-VIEW-004`).** Never attach a visibility-hiding "
                    f"parameter filter to `{canonical_vt}` or any `GIS_*` export plan view, because the 2D exporter "
                    "collects visible elements per view."
                ),
                f"- **Unschedulable categories.** {forbidden_sched_list} cannot be used in Revit QA schedules.",
                (
                    "- **Read-only `.rfa` folder scan.** **Validate .rfa folder...** opens each `.rfa` file read-only "
                    "in memory and closes it without saving, leaving already-open documents untouched."
                ),
            ]
        )
    )

    # Section 9: Verification
    readiness_rows = [
        [
            f"Shared parameters ({len(specs.shared_parameters)} frozen GUIDs) and `gis_standard_version = {std_version}`",
            "Required",
            "Required",
        ],
        [
            f"{len(floor_types_list)} standard floor types and {len(materials_2d)} `GIS_*` materials",
            "Required",
            "Required",
        ],
        [
            "Loaded families (`families.json` `gis_kind`, door and window opening bindings and domains)",
            "Required",
            "Required",
        ],
        [
            f"{len(schedules)} QA schedules, `{canonical_vt}` view template, and hide-filter guard (`KZ-VIEW-004`)",
            "Required",
            "Required",
        ],
        [
            "Showcase isolation and export-loop guards (`KZ-ELEM-005`, `KZ-FED-009`)",
            "Required",
            "Required",
        ],
        [
            f"Zero-identity template hygiene (`KZ-TPL-001`, `KZ-TPL-002`, forbidding {forbidden_identity_list})",
            "Required",
            "N/A",
        ],
        [
            "Japan Plane Rectangular CRS (`EPSG:6669` to `EPSG:6687`) verified",
            "N/A",
            "Required",
        ],
        [
            "Host `ModelId` and all loaded Revit links carry unique stable `ModelId`",
            "N/A",
            "Required",
        ],
        [
            "Project levels have complete, non-duplicate `ordinal` and `short_name`",
            "N/A",
            "Required",
        ],
        [
            "Placed door and window closed-domain values and federation checks (`KZ-FED-001` to `KZ-FED-009`)",
            "N/A",
            "Required",
        ],
    ]

    sections.append(
        "\n".join(
            [
                "## Verification",
                "",
                "### Template mode and Project mode readiness",
                "",
                (
                    "Open **Check** (`#/check`) on the **Deliver** panel and click **Check model**. "
                    "Confirm **Template** mode reaches 100% ready before saving a reusable `.rte`:"
                ),
                "",
                _md_table(["Check group", "Template mode (`.rte`)", "Project mode (`.rvt`)"], readiness_rows),
                "",
                "### Validate external `.rfa` folders",
                "",
                (
                    "In **Check** (`#/check`), click **Validate .rfa folder...** to inspect a folder of "
                    "external `.rfa` files read-only against `standards/families.json`, opening parameter GUIDs "
                    "and bindings, and closed domains before loading them into a template."
                ),
                "",
                "### Verify Starter Kit build packages",
                "",
                (
                    "Every Starter Kit build reopens the saved `.rte` from disk, writes `manifest.json` and "
                    "`manifest-diff.json`, and fails packaging unless `diffCount == 0`, `rfaLintErrorCount == 0`, "
                    "`zeroIdentityVerified == true`, `zeroWorksetsVerified == true`, and "
                    "`fileSizeBudgetPassed == true`. Packaged archives include `SHA256SUMS.txt`."
                ),
                "",
                "### Verify contractor project handovers",
                "",
                (
                    "For saved station `.rvt` deliverables, run **Contractor handover check** on the **Station** "
                    "panel. See [Kanizu Contractor Handover Guide](contractor-handover-guide.md) for receipt "
                    "verification, host 3D triangle budgets, and waivers."
                ),
                "",
                "### Regenerate and check this guide",
                "",
                "Run these commands from the repository root after any change under `standards/`:",
                "",
                "```bash",
                REGEN_COMMAND,
                CHECK_COMMAND,
                TESTS_COMMAND,
                "```",
            ]
        )
    )

    return "\n\n".join(sections) + "\n"


def normalize_newlines(text: str) -> str:
    return text.replace("\r\n", "\n").replace("\r", "\n")


def check_guide(repo_root: Path, output_path: Path) -> tuple[bool, str]:
    specs = load_specs(repo_root)
    expected = render_guide(specs)

    if not output_path.is_file():
        return (
            False,
            f"Generated guide is missing at {output_path}. Run `{REGEN_COMMAND}` to create it.",
        )

    actual = normalize_newlines(output_path.read_text(encoding="utf-8-sig"))
    if actual == expected:
        return True, f"OK: {output_path} matches standards/starter-kit/ and standards/ specs."

    diff_lines = list(
        difflib.unified_diff(
            actual.splitlines(keepends=True),
            expected.splitlines(keepends=True),
            fromfile=str(output_path),
            tofile=f"{output_path} (generated)",
            n=3,
        )
    )
    diff_preview = "".join(diff_lines[:120])
    if len(diff_lines) > 120:
        diff_preview += f"\n... ({len(diff_lines) - 120} more diff lines omitted)\n"

    return (
        False,
        f"STALE: {output_path} does not match current specs.\n"
        f"Run `{REGEN_COMMAND}` to regenerate it.\n\n{diff_preview}",
    )


def write_guide(repo_root: Path, output_path: Path) -> Path:
    specs = load_specs(repo_root)
    rendered = render_guide(specs)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    with output_path.open("w", encoding="utf-8", newline="\n") as handle:
        handle.write(rendered)
    return output_path


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    default_root = Path(__file__).resolve().parent.parent
    parser = argparse.ArgumentParser(
        description="Generate or verify docs/revit-template-guide.md from v3 starter-kit specs."
    )
    parser.add_argument(
        "--repo-root",
        type=Path,
        default=default_root,
        help="Repository root containing standards/ and docs/ (default: parent of tools/).",
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=None,
        help="Output Markdown path (default: <repo-root>/docs/revit-template-guide.md).",
    )
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument(
        "--check",
        action="store_true",
        help="Verify that the committed guide matches generated output; exit non-zero if stale.",
    )
    mode.add_argument(
        "--stdout",
        action="store_true",
        help="Write generated Markdown to stdout without modifying files.",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    repo_root = args.repo_root.resolve()
    output_path = args.output.resolve() if args.output is not None else repo_root / "docs" / "revit-template-guide.md"

    try:
        if args.stdout:
            specs = load_specs(repo_root)
            sys.stdout.write(render_guide(specs))
            return 0
        if args.check:
            ok, message = check_guide(repo_root, output_path)
            stream = sys.stdout if ok else sys.stderr
            stream.write(message.rstrip("\n") + "\n")
            return 0 if ok else 1

        written = write_guide(repo_root, output_path)
        sys.stdout.write(f"Wrote {written}\n")
        return 0
    except SpecValidationError as exc:
        sys.stderr.write(f"Spec validation error: {exc}\n")
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
