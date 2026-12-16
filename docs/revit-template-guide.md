<!--
  GENERATED FILE. Do not edit by hand.
  Sources: standards/starter-kit/* and standards/*
  Regenerate: python tools/generate_revit_template_guide.py
  Check: python tools/generate_revit_template_guide.py --check
-->

# Kanizu Revit template and Starter Kit guide

This guide covers Starter Kit `v1.0.0` and Kanizu GIS standard `v3` for Revit 2024 and Revit 2027. It covers how to prepare `KanizuStationStarter.rte`, how **Prepare template** behaves on an existing file, what the 9 QA schedules check, and how to verify templates and `.rfa` families.

## Supported Revit versions and ribbon entry points

Kanizu Revit supports Revit 2024 and Revit 2027. Revit 2024 runs the `net48` add-in and Revit 2027 runs the `net10.0-windows` add-in. Both versions embed the same `standards/` and `standards/starter-kit/` files.

You can build separate Starter Kit archives for each supported year (`Kanizu-Revit-StarterKit-v1.0.0-Revit2024.zip` and `Kanizu-Revit-StarterKit-v1.0.0-Revit2027.zip`) from the same specs. Revit 2027 also upgrades a `.rte` file built in Revit 2024 when you open it.

The **Kanizu Revit** ribbon organizes commands into three panels:

| Panel | Buttons | Template and sync role |
| --- | --- | --- |
| Project | **Project**, **New project**, **Coordinates** | Create a project from the template, run **Generate Starter Kit...**, or set coordinates. **New project** is native and works without WebView2 or an open document. |
| Station | **Kanizu Sync**, **Native Sync from Kanizu**, **Contractor handover check**, **PLATEAU Context** | Sync with Kanizu bundles, run the native handover receipt check, or import PLATEAU context. The **Kanizu Sync** menu opens **Pull latest** and **Send changes** for review. **Native Sync from Kanizu** and **Contractor handover check** work without WebView2. |
| Deliver | **Export**, **Settings**, **Updates**, **Help**, **Check** | Export 2D and 3D packages, change settings, or open **GIS standard** (`#/check`) through **Check**. |

Opening **Check** (`#/check`) reads and changes nothing on its own. Click **Check model** to audit the active document, then review the preview before clicking an apply button.

## Prepare the Starter Kit and templates

Choose the full Starter Kit builder when you need a fresh `KanizuStationStarter.rte` and all 16 `KNZ_*` `.rfa` families. Choose **Prepare template** when you want to bring an existing `.rte` template or `.rvt` project onto Kanizu GIS standard `v3` without rebuilding it from scratch.

### Build the Starter Kit inside Revit

This path uses the v3 specs embedded in the add-in. You do not need a Git checkout or PowerShell script.

1. On the **Kanizu Revit** tab, in the **Project** panel, click **New project**. This works on Revit Home with no document open.
2. In the template row, click **Generate Starter Kit...** and confirm the output folder.
3. Wait for Revit to build the `.rfa` families and `KanizuStationStarter.rte` from your installed English or Japanese metric seed templates.
4. Confirm the generated files in the output folder: `KanizuStationStarter.rte`, `Families/*.rfa`, `manifest.json`, `manifest-diff.json`, `build-report.json`, `README.md`, and `START_HERE.txt`.

By default, Kanizu Revit writes outputs to `%LocalAppData%\KanizuRevit\StarterKit\v1.0.0\Revit<year>\` and saves the last used template path per Revit year in `%LocalAppData%\KanizuRevit\starter-kit-settings.json`.

### Build and package the Starter Kit from the command line

Run `scripts/Build-StarterKit.ps1` on a Windows machine with Revit 2024, Revit 2027, or both installed:

```powershell
pwsh scripts/Build-StarterKit.ps1 -RevitYears 2024,2027
```

To package pre-built per-year staging folders without launching Revit, pass `-SkipRevitLaunch -ArtifactsDir <dir>` with one subfolder per year (for example, `2024` and `2027`). The script validates `standards/starter-kit/`, checks `manifest.json` and `manifest-diff.json`, writes `SHA256SUMS.txt`, and creates `Kanizu-Revit-StarterKit-v1.0.0-Revit2024.zip` and `Kanizu-Revit-StarterKit-v1.0.0-Revit2027.zip`.

### Prepare an existing template or project with Prepare template

1. Open the `.rte` template or `.rvt` project in Revit.
2. On the **Deliver** panel, click **Check**, then click **Check model**.
3. Confirm the readiness mode. **Check** selects **Template** mode for `.rte` files and empty unsaved models, and **Project** mode for `.rvt` files.
4. In **Template** mode, click **Prepare template**. In **Project** mode, click the create schedules and view template button in the footer bar.
5. Load any required station `.rfa` families, verify readiness, and save the file.

**Prepare template** runs idempotently inside one undoable Revit transaction (`Kanizu GIS: Prepare template`). It applies these changes:

- Binds all 19 frozen shared parameters from `standards/KanizuGIS.SharedParameters.txt` with their shipped GUIDs, bindings, and categories.
- Creates or updates all 8 `GIS_*` 2D floor materials from `standards/floor-types.json`.
- Creates or updates all 21 standard `j *_床` floor types with `gis_category`, `gis_restriction`, and top-layer material.
- Stamps `gis_standard_version = 3` on Project Information.
- In **Project** mode only, creates missing `GIS_*` export plan views and assigns missing `level_id` values. In **Template** mode, it leaves `level_id` unset to keep zero project identity.
- Creates or updates the 9 standard QA schedules by adding missing required fields and missing required filters.
- Creates or repairs the canonical `GIS Export` view template with Coarse detail, Coordination discipline, cut plane 1200 mm, top clip 2300 mm, no underlay, Show Complete phase filter, import categories hidden, export-read model categories visible, and only `GIS_*` line styles visible.

Readiness recognizes the legacy `Kanizu GIS Export Plan` view template name on older drafts so they are not flagged for a duplicate template. **Prepare template** and **Set up model** only create or repair `GIS Export`. In **Project** mode, if all 9 QA schedules and `GIS Export` already exist, the primary action switches to **Set up model**.

**Prepare template** does not create or change these items:

- It does not build or load the 16 `KNZ_*` `.rfa` families, the 11 3D materials (`K3D_*` and `M3D_*`), the 4 `GIS_*` line styles, the 3 system family types, the 4 other Starter Kit view templates, the 9 QA view filters, the `GIS Area` color scheme, or the `00_Start_Here` starting view.
- It does not stamp `gis_kit_version`. Use the Starter Kit builder (`Generate Starter Kit...` or `scripts/Build-StarterKit.ps1`) when you need the complete Starter Kit `.rte`.
- It never deletes existing elements, changes a floor's assigned type, or removes existing schedule filters.

### Create a new station project from the template

Always start a station `.rvt` from `KanizuStationStarter.rte` with **New project** on the **Project** panel. Do not use Save As on an existing station `.rvt`, because copied `ModelId` and `level_id` values break multi-building federation and Kanizu sync.

## Shared parameters (19 frozen GUIDs) and pick lists

All shared parameters embedded inside `.rfa` families must come from `standards/KanizuGIS.SharedParameters.txt` so their GUIDs and type or instance bindings match project bindings and QA schedules.

| Parameter | GUID | Type | Binding | User editable | Revit categories |
| --- | --- | --- | --- | --- | --- |
| `id` | `64e7d743-c3ae-4831-a208-33c2762ac50a` | text | instance | Yes | `OST_Floors`, `OST_Rooms`, `OST_Stairs`, `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment`, `OST_Doors`, `OST_Windows`, `OST_Columns`, `OST_StructuralColumns` |
| `level_id` | `84f1637a-1421-4c6c-9670-c000206ffea0` | text | instance | Yes | `OST_Levels`, `OST_Floors`, `OST_Rooms` |
| `name` | `47b8db20-e756-4280-a842-f570dc847db5` | text | instance | Yes | `OST_Floors`, `OST_Rooms`, `OST_Stairs`, `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment`, `OST_Doors` |
| `short_name` | `03f1849b-ac06-42c8-aff7-51a973f0a730` | text | instance | Yes | `OST_Floors`, `OST_Rooms`, `OST_Stairs`, `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment`, `OST_Levels` |
| `category` | `7fb0aa6b-c570-437d-a86a-f25f02537165` | text | instance | Yes | `OST_Floors`, `OST_Rooms`, `OST_Stairs`, `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` |
| `ordinal` | `6724ae86-07fe-44ba-b29b-1e9298bc3c8a` | integer | instance | Yes | `OST_Levels`, `OST_Floors`, `OST_Rooms` |
| `gis_category` | `d4ed1842-369c-4064-97fd-93fab33f0a87` | text | type | Yes | `OST_Floors`, `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` |
| `gis_restriction` | `6df45ec8-c9ee-4b56-a038-c8c125b3ae1e` | text | type | Yes | `OST_Floors`, `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` |
| `gis_kind` | `ff63e172-c407-4265-b075-4e1d5e9822b8` | text | type | Yes | `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` |
| `gis_direction` | `343f3126-afff-422c-99c1-0d1d4f1b1c95` | text | instance | Yes | `OST_Stairs`, `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` |
| `gis_levels_served` | `26b16279-ebcb-4baa-9a7e-b07addf4e5b4` | text | instance | Yes | `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` |
| `gis_door` | `e413bbb1-dab0-4acd-9b16-eeac608dca9b` | text | type | Yes | `OST_Doors` |
| `gis_access_con` | `0156f4b3-7806-4033-baa0-09838c299ddb` | text | type | Yes | `OST_Doors` |
| `gis_key` | `0816cab3-3717-4632-854f-c6c7c11e0881` | text | instance | No | `OST_Floors`, `OST_Rooms`, `OST_Stairs`, `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment`, `OST_Doors`, `OST_Windows`, `OST_Columns`, `OST_StructuralColumns` |
| `gis_standard_version` | `a5edd0e8-7877-4498-91c6-29691a6a01f5` | text | instance | No | `OST_ProjectInformation` |
| `gis_opening_category` | `41d2586a-c48e-4dd1-a05b-fc247b619b88` | text | type | Yes | `OST_Doors`, `OST_Windows` |
| `gis_fixture_type` | `d94ee829-ecb1-4ba1-bd26-6981b2a51616` | text | type | Yes | `OST_SpecialityEquipment`, `OST_GenericModel`, `OST_MechanicalEquipment` |
| `gis_model_role` | `90086db8-5f21-46cd-b4d5-5be2728a0e18` | text | instance | No | `OST_ProjectInformation` |
| `gis_kit_version` | `dffa7f89-f402-4a3a-8f1e-904e3fd31633` | text | instance | No | `OST_ProjectInformation` |

### Closed parameter pick lists (`standards/opening-types.json`)

Values outside these closed domains fail readiness validation for loaded and placed families under standard `v3`:

| Parameter | Allowed values | Purpose |
| --- | --- | --- |
| `gis_door` | `swinging`, `sliding`, `automatic`, `elevator`, `shutter`, `revolving`, `open` | Door type exported to the opening `door` field |
| `gis_access_con` | `none`, `employeesonly`, `emergency`, `scheduled`, `badgereader`, `restricted` | Access control exported to the opening `access_con` field |
| `gis_opening_category` | `pedestrian`, `emergencyexit`, `service`, `automobile`, `bicycle`, `pedestrian.principal`, `pedestrian.transit` | Explicit IMDF opening category on doors and windows |
| `gis_fixture_type` | `turnstile`, `wall`, `kiosk`, `equipment`, `furniture`, `obstruction` | Explicit fixture subtype on fixture families |
| `gis_model_role` | `authoring`, `showcase` | Project workflow role on Project Information (blank acts as `authoring`) |

## Materials and standard floor types

Standard `v3` defines 8 `GIS_*` 2D floor materials (7 theme areas from `standards/color_theme.json` plus `GIS_unlisted`), 21 standard floor types, and 11 Starter Kit 3D materials.

### 2D floor materials (8 `GIS_*` materials)

| Material | Area key | Japanese label | Fill hex |
| --- | --- | --- | --- |
| `GIS_free_area` | `free_area` | 改札外通路 | `#FFFFFF` |
| `GIS_paid_area` | `paid_area` | 在来線改札内 | `#F2F7FB` |
| `GIS_paid_area_shinkansen` | `paid_area_shinkansen` | 新幹線改札内 | `#E5EFF7` |
| `GIS_facilities` | `facilities` | 施設 | `#DDEBEC` |
| `GIS_restricted` | `restricted` | 進入制限エリア | `#F2F2F2` |
| `GIS_stairs_escalators` | `stairs_escalators` | 階段・エスカレーター | `#FFFFFF` |
| `GIS_road` | `road` | 道路・駐車場 | `#E4E5E5` |
| `GIS_unlisted` | `unlisted` | その他 | `#E5E5E5` |

### Standard floor types (21 types)

| Floor type | `gis_category` | `gis_restriction` | Material | Fill hex |
| --- | --- | --- | --- | --- |
| `j ラチ外コンコース_床` | `walkway` | `rachi_gai` | `GIS_free_area` | `#FFFFFF` |
| `j ラチ内コンコース_床` | `walkway` | `rachi_nai` | `GIS_paid_area` | `#F2F7FB` |
| `j ホーム_床` | `platform` | `rachi_nai` | `GIS_paid_area` | `#F2F7FB` |
| `j 新幹線コンコース_床` | `walkway` | `rachi_nai` | `GIS_paid_area_shinkansen` | `#E5EFF7` |
| `j 新幹線ホーム_床` | `platform` | `rachi_nai` | `GIS_paid_area_shinkansen` | `#E5EFF7` |
| `j ラチ外スロープ_床` | `ramp` | `rachi_gai` | `GIS_free_area` | `#FFFFFF` |
| `j ラチ内スロープ_床` | `ramp` | `rachi_nai` | `GIS_paid_area` | `#F2F7FB` |
| `j ラチ外店舗_床` | `retail` | `rachi_gai` | `GIS_facilities` | `#DDEBEC` |
| `j ラチ内店舗_床` | `retail` | `rachi_nai` | `GIS_facilities` | `#DDEBEC` |
| `j 男子トイレ_床` | `restroom.male` | Empty (by location) | `GIS_facilities` | `#DDEBEC` |
| `j 女子トイレ_床` | `restroom.female` | Empty (by location) | `GIS_facilities` | `#DDEBEC` |
| `j 多目的トイレ_床` | `restroom.unisex` | Empty (by location) | `GIS_facilities` | `#DDEBEC` |
| `j みどりの窓口_床` | `ticketing` | Empty (by location) | `GIS_facilities` | `#DDEBEC` |
| `j 案内所_床` | `information` | Empty (by location) | `GIS_restricted` | `#F2F2F2` |
| `j 待合室_床` | `waitingroom` | Empty (by location) | `GIS_restricted` | `#F2F2F2` |
| `j ベビー休憩室_床` | `mothersroom` | Empty (by location) | `GIS_restricted` | `#F2F2F2` |
| `j 喫煙所_床` | `smokingarea` | Empty (by location) | `GIS_restricted` | `#F2F2F2` |
| `j 駅事務室_床` | `nonpublic` | Empty (by location) | `GIS_restricted` | `#F2F2F2` |
| `j その他_床` | `nonpublic` | Empty (by location) | `GIS_restricted` | `#F2F2F2` |
| `j 道路_床` | `road` | Empty (by location) | `GIS_road` | `#E4E5E5` |
| `j 屋外_床` | `unenclosedarea` | Empty (by location) | `GIS_restricted` | `#F2F2F2` |

Legacy floor type names flagged by Audit and renamed by **Fix floor types**:

| Former name | Standard replacement |
| --- | --- |
| `j 店舗_床` | `j ラチ外店舗_床`, `j ラチ内店舗_床` |
| `smoking room` | `j 喫煙所_床` |
| `Baby room` | `j ベビー休憩室_床` |
| `Roof` | `j 屋外_床` |
| `Other` | `j その他_床` |

### Starter Kit 3D materials (11 `K3D_*` and `M3D_*` materials)

3D export passes `K3D_*` and `M3D_*` materials through unchanged across Kanizu palettes while remapping `GIS_*` floor materials. Recessed glazing uses opaque `K3D_Glass_Opaque` to avoid glTF alpha-sorting artifacts.

| Material | Role | Hex | Transparency | Alpha mode | Purpose |
| --- | --- | --- | --- | --- | --- |
| `K3D_Body` | `body` | `#ECEEF1` | 0% | `opaque` | Primary Mappedin-style matte light architectural massing body. |
| `K3D_Glass` | `glass` | `#B2D4E6` | 55% | `blend` | Translucent tinted architectural glazing for balustrades, sliding doors, and glazed barriers. |
| `K3D_Glass_Opaque` | `glass_opaque` | `#B8D2E2` | 0% | `opaque` | Opaque recessed glazing swatch avoiding glTF BLEND alpha-sorting artifacts. |
| `K3D_Accent` | `accent` | `#4285B4` | 0% | `opaque` | Transit accent color for handrails, IC readers, indicators, and wayfinding highlights. |
| `K3D_Frame` | `frame` | `#5C6670` | 0% | `opaque` | Dark architectural mullion, jamb, track, plinth, and stanchion frame metal. |
| `M3D_Stair_Monolithic` | `monolithic_stair` | `#E2E5E9` | 0% | `opaque` | Monolithic low-poly stair run material for KNZ_Stair_Monolithic. |
| `M3D_GlassGuard` | `glass_guard` | `#BADAEB` | 65% | `blend` | Frameless 1100 mm glazed atrium guard material for KNZ_Wall_GlassGuard_1100. |
| `K3D_Circulation` | `circulation` | `#D6DCE2` | 0% | `opaque` | Circulation truss, deck, and step-tread massing for escalators, moving walkways, and elevators. |
| `K3D_Fixture` | `fixture` | `#D0D7DE` | 0% | `opaque` | Station fixture massing for ticket gate banks, kiosks, and mechanical equipment. |
| `K3D_Column` | `column` | `#DCDFE3` | 0% | `opaque` | Neutral architectural column shaft finish for rectangular and round starter columns. |
| `K3D_Footprint` | `footprint` | `#D2D8DC` | 0% | `opaque` | Coarse-only 2D K_Footprint solid material (skipped by Tiles3DGeometryExtractor). |

## Starter Kit families (16 families) and `.rfa` authoring rules

The Starter Kit defines 15 required `.rfa` families and 1 optional family (`KNZ_POI_FacilityMarker`). Each polygonal family places its 2D Coarse footprint on subcategory `K_Footprint` (`K3D_Footprint`) and its 3D Medium and Fine geometry on `K_Body`, `K_Glass`, `K_Accent`, and `K_Frame`.

| Family | Group | Inclusion | Revit category | Required shared parameters | Coarse max triangles | Medium max triangles |
| --- | --- | --- | --- | --- | --- | --- |
| `KNZ_CIRC_Escalator` | circulation | Required | `OST_GenericModel` | `gis_kind` (type, default `escalator`), `gis_category` (type, default `escalator`), `gis_direction` (instance, default `up`) | 24 | 360 |
| `KNZ_CIRC_MovingWalkway` | circulation | Required | `OST_GenericModel` | `gis_kind` (type, default `moving_walkway`), `gis_category` (type, default `movingwalkway`), `gis_direction` (instance, default `both`) | 24 | 240 |
| `KNZ_CIRC_Elevator` | circulation | Required | `OST_SpecialityEquipment` | `gis_kind` (type, default `elevator`), `gis_category` (type, default `elevator`), `gis_levels_served` (instance) | 24 | 180 |
| `KNZ_CIRC_ElevatorDoor` | circulation | Required | `OST_Doors` | `gis_door` (type, default `elevator`), `gis_access_con` (type, default `none`), `gis_opening_category` (type, default `pedestrian`) | 24 | 160 |
| `KNZ_OPEN_DoorSwing` | openings | Required | `OST_Doors` | `gis_door` (type, default `swinging`), `gis_access_con` (type, default `none`), `gis_opening_category` (type, default `pedestrian`) | 24 | 120 |
| `KNZ_OPEN_DoorSlide` | openings | Required | `OST_Doors` | `gis_door` (type, default `sliding`), `gis_access_con` (type, default `none`), `gis_opening_category` (type, default `pedestrian`) | 24 | 160 |
| `KNZ_OPEN_DoorAuto` | openings | Required | `OST_Doors` | `gis_door` (type, default `automatic`), `gis_access_con` (type, default `none`), `gis_opening_category` (type, default `pedestrian.transit`) | 24 | 180 |
| `KNZ_OPEN_Shutter` | openings | Required | `OST_Doors` | `gis_door` (type, default `shutter`), `gis_access_con` (type, default `scheduled`), `gis_opening_category` (type, default `pedestrian`) | 24 | 150 |
| `KNZ_OPEN_Opening` | openings | Required | `OST_Doors` | `gis_door` (type, default `open`), `gis_access_con` (type, default `none`), `gis_opening_category` (type, default `pedestrian`) | 24 | 80 |
| `KNZ_FIX_TicketGateBank` | fixtures | Required | `OST_SpecialityEquipment` | `gis_kind` (type, default `ticket_gate`), `gis_category` (type, default `fixture`), `gis_fixture_type` (type, default `turnstile`) | 24 | 280 |
| `KNZ_FIX_BarrierFence` | fixtures | Required | `OST_SpecialityEquipment` | `gis_category` (type, default `fixture`), `gis_fixture_type` (type, default `wall`) | 24 | 120 |
| `KNZ_FIX_Kiosk` | fixtures | Required | `OST_SpecialityEquipment` | `gis_category` (type, default `fixture`), `gis_fixture_type` (type, default `kiosk`) | 24 | 120 |
| `KNZ_FIX_Equipment` | fixtures | Required | `OST_MechanicalEquipment` | `gis_category` (type, default `fixture`), `gis_fixture_type` (type, default `equipment`) | 24 | 96 |
| `KNZ_COL_Rect` | columns | Required | `OST_Columns` | None required (`id`, `gis_key` optional) | 24 | 48 |
| `KNZ_COL_Round` | columns | Required | `OST_Columns` | None required (`id`, `gis_key` optional) | 48 | 120 |
| `KNZ_POI_FacilityMarker` | poi | Optional | `OST_GenericModel` | None required (`id`, `name`, `short_name`, `gis_key` optional) | 24 | 120 |

### Approved circulation and ticket gate family names (`standards/families.json`)

Every type inside a listed family must set `gis_kind` (`ff63e172-c407-4265-b075-4e1d5e9822b8`) as a Type shared parameter matching its kind. Duplicating a type inside an approved family keeps it standard when `gis_kind` stays intact. To approve another family name, add it under one kind in `standards/families.json`.

| `gis_kind` | Approved family names | Required type parameters | Key instance or fixture parameters |
| --- | --- | --- | --- |
| `escalator` | `j エスカレータ-lightweight`, `j エスカレーター-lightweight`, `KNZ_CIRC_Escalator` | `gis_kind` | `gis_direction` (`up`, `down`, `both`) |
| `moving_walkway` | `KNZ_CIRC_MovingWalkway` | `gis_kind` | `gis_direction` (`up`, `down`, `both`) |
| `elevator` | `j EV`, `KNZ_CIRC_Elevator` | `gis_kind` | `gis_levels_served` (comma-separated level names or `short_name` values) |
| `ticket_gate` | `j 自動改札`, `KNZ_FIX_TicketGateBank` | `gis_kind` | `gis_fixture_type` (`turnstile`), `name`, `short_name` |

### Door and window families (`OST_Doors` and `OST_Windows`)

Prepared templates and projects bind `gis_door`, `gis_access_con`, and `gis_opening_category` as Type shared parameters on `OST_Doors` (and `gis_opening_category` on `OST_Windows`). Standalone `.rfa` door families do not need to embed them, because project bindings supply them on load. If you do embed them in a `.rfa` file, use the exact shipped GUIDs, Type binding, and closed-domain values from the tables above.

## QA schedules (9 total: 5 review and 4 exception)

Both the Starter Kit builder and **Prepare template** align on the same 9 QA schedules from `standards/starter-kit/rte.json`:

| Schedule name | Kind | Category | Shared parameter fields | Required filters (all ANDed) |
| --- | --- | --- | --- | --- |
| `Kanizu GIS - Floors` | Review | `OST_Floors` | `gis_category`, `gis_restriction`, `category`, `name`, `id` | None |
| `Kanizu GIS - Circulation` | Review | Multi-Category | `gis_kind`, `gis_direction`, `gis_levels_served`, `name`, `id` | `gis_kind hasValue` |
| `Kanizu GIS - Doors` | Review | `OST_Doors` | `gis_door`, `gis_access_con`, `gis_opening_category`, `name`, `id` | None |
| `Kanizu GIS - Columns` | Review | `OST_Columns` | `id`, `gis_key` | None |
| `Kanizu GIS - Structural Columns` | Review | `OST_StructuralColumns` | `id`, `gis_key` | None |
| `✗ Floors missing category` | Exception (empty means pass) | `OST_Floors` | `gis_category`, `category`, `gis_restriction`, `name` | `gis_category isEmpty` and `category isEmpty` |
| `✗ Doors unmapped` | Exception (empty means pass) | `OST_Doors` | `gis_door`, `gis_access_con`, `gis_opening_category`, `name` | `gis_door isEmpty` |
| `✗ Escalators missing direction` | Exception (empty means pass) | Multi-Category | `gis_kind`, `gis_direction`, `name` | `gis_kind equals 'escalator'` and `gis_direction isEmpty` |
| `✗ Moving walkways missing direction` | Exception (empty means pass) | Multi-Category | `gis_kind`, `gis_direction`, `name` | `gis_kind equals 'moving_walkway'` and `gis_direction isEmpty` |

**Prepare template** handles existing schedules under these rules:

- **Review schedules (5 schedules).** You can add custom filters such as a level filter. **Prepare template** adds missing required fields and missing required filters without removing existing filters.
- **Exception schedules (4 schedules).** Each exception schedule must have zero rows before handover. Extra filters can hide broken elements and create a false pass, so readiness flags unexpected filters for manual review. **Prepare template** never deletes your filters. Remove conflicting filters from the standard schedule, or rename the schedule so **Prepare template** can create a clean standard schedule, and use a copy for custom filters.
- **Key schedules, unfilterable schedules, and category mismatches.** If an existing schedule uses a standard name with the wrong category, as a key schedule, or as a schedule type Revit cannot filter, **Prepare template** skips it unchanged. Rename or delete the conflicting schedule, then run **Prepare template** again.
- **Legacy `✗ Circulation incomplete` schedule.** Separate escalator and moving walkway exception schedules replace it because Revit ANDs schedule filters. **Prepare template** leaves the legacy schedule in place if an older template still contains it.
- **Levels cannot be scheduled.** Revit does not allow `OST_Levels` in `ViewSchedule.CreateSchedule`. Check `ordinal` and `short_name` with Project mode's `level-metadata` readiness check and edit values on the **Parameters** tab in **Check**.

## View templates, QA filters, line styles, and system families

The Starter Kit `KanizuStationStarter.rte` configures 5 view templates, 9 QA view filters, 4 `GIS_*` line styles, 3 system family types, the `GIS Area` color fill scheme, and the `00_Start_Here` bilingual (en, ja) drafting view.

### View templates (5 templates)

| View template | View type | Detail level | Canonical 2D export | QA filters | Hidden subcategories |
| --- | --- | --- | --- | --- | --- |
| `GIS Export` | FloorPlan | Coarse | Yes | 0 | None |
| `GIS Working Plan` | FloorPlan | Medium | No | 1 | None |
| `GIS QA Plan` | FloorPlan | Coarse | No | 9 | None |
| `GIS QA 3D` | ThreeD | Medium | No | 9 | `K_Footprint` |
| `Kanizu 3D Export` | ThreeD | Medium | No | 0 | `K_Footprint` |

### QA view filters (9 color-override filters)

All QA view filters keep `visible = true` so they highlight elements by color without hiding geometry (`KZ-VIEW-004`).

| Filter name | Severity | Color hex | Categories | Rules (all ANDed) |
| --- | --- | --- | --- | --- |
| `KNZ_QA_ERR_Floor_MissingCategory` | error | `#E53935` | `OST_Floors` | `gis_category isEmpty` and `category isEmpty` |
| `KNZ_QA_ERR_Door_MissingType` | error | `#D32F2F` | `OST_Doors` | `gis_door isEmpty` |
| `KNZ_QA_ERR_Circulation_MissingKind` | error | `#C62828` | `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` | `gis_kind isEmpty` and `gis_category isEmpty` |
| `KNZ_QA_WARN_Escalator_MissingDirection` | warning | `#FB8C00` | `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` | `gis_kind equals 'escalator'` and `gis_direction isEmpty` |
| `KNZ_QA_WARN_MovingWalkway_MissingDirection` | warning | `#FB8C00` | `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` | `gis_kind equals 'moving_walkway'` and `gis_direction isEmpty` |
| `KNZ_QA_WARN_Elevator_MissingLevelsServed` | warning | `#F57C00` | `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` | `gis_kind equals 'elevator'` and `gis_levels_served isEmpty` |
| `KNZ_QA_WARN_Fixture_MissingType` | warning | `#FDD835` | `OST_SpecialityEquipment`, `OST_GenericModel`, `OST_MechanicalEquipment` | `gis_category equals 'fixture'` and `gis_fixture_type isEmpty` |
| `KNZ_QA_OK_Tagged_Ready` | ok | `#43A047` | `OST_Floors`, `OST_GenericModel`, `OST_SpecialityEquipment`, `OST_MechanicalEquipment` | `gis_category hasValue` |
| `KNZ_QA_INFO_GateSide_Check` | info | `#1E88E5` | `OST_Floors` | `gis_restriction equals 'rachi_nai'` |

### Line styles (4 styles) and system families (3 types)

| Line style | Weight | Color hex | Pattern | Purpose |
| --- | --- | --- | --- | --- |
| `GIS_detail_line` | 2 | `#657678` | Solid | General 2D GIS detail linework. |
| `GIS_platform_edge` | 4 | `#E6A817` | Solid | Platform edge and tactile safety boundary. |
| `GIS_fare_boundary` | 5 | `#1E88E5` | Dash | Fare gate paid/unpaid (rachi_nai / rachi_gai) boundary. |
| `GIS_curb` | 3 | `#5C6670` | Solid | Exterior curb and road edge. |

| System family ID | Revit type name | Category | Material | Key properties |
| --- | --- | --- | --- | --- |
| `KNZ_Stair_Monolithic` | `KNZ_Stair_Monolithic` | `OST_Stairs` | `M3D_Stair_Monolithic` | budget 450 triangles per flight |
| `KNZ_Wall_GlassGuard_1100` | `KNZ_Wall_GlassGuard_1100` | `OST_Walls` | `M3D_GlassGuard` | thickness 20 mm, height 1100 mm |
| `KNZ_Floor_OpenToBelow` | `opentobelow` | `OST_Floors` | `GIS_stairs_escalators` | thickness 50 mm, `gis_category=opentobelow` |

## Budgets, hygiene rules, and limits

The Starter Kit specs (`standards/starter-kit/kit.json` and `rte.json`) enforce these numeric budgets:

| Limit | Value |
| --- | --- |
| Maximum `.rfa` file size | `512 KB` per family |
| Maximum `.rte` file size | `25 MB` for `KanizuStationStarter.rte` |
| Coarse family triangle budget | `48` triangles per family |
| Medium and Fine family triangle budget | `600` triangles per family |
| Monolithic stair flight budget | `450` triangles per flight |
| Slab anti-Z-fighting clearance | `4 mm` |
| Side anti-Z-fighting clearance | `8 mm` |
| Glass tuck clearance | `8 mm` |
| External `.rfa` folder scan cap | `200` `.rfa` files per scan (`RfaFamilyValidator.MaxFilesPerScan`) |

Templates and export views must also satisfy these hygiene rules:

- **Zero-identity template hygiene (`KZ-TPL-001`, `KZ-TPL-002`).** A reusable `.rte` must have zero worksets and zero baked-in identity values (`GeoProjectInfo.ModelId`, `GeoProjectInfo.GisStationFolder`, `Level.level_id`, `Element.id`, `Element.gis_key`).
- **No hide filters on export views (`KZ-VIEW-004`).** Never attach a visibility-hiding parameter filter to `GIS Export` or any `GIS_*` export plan view, because the 2D exporter collects visible elements per view.
- **Unschedulable categories.** `OST_Levels` cannot be used in Revit QA schedules.
- **Read-only `.rfa` folder scan.** **Validate .rfa folder...** opens each `.rfa` file read-only in memory and closes it without saving, leaving already-open documents untouched.

## Verification

### Template mode and Project mode readiness

Open **Check** (`#/check`) on the **Deliver** panel and click **Check model**. Confirm **Template** mode reaches 100% ready before saving a reusable `.rte`:

| Check group | Template mode (`.rte`) | Project mode (`.rvt`) |
| --- | --- | --- |
| Shared parameters (19 frozen GUIDs) and `gis_standard_version = 3` | Required | Required |
| 21 standard floor types and 8 `GIS_*` materials | Required | Required |
| Loaded families (`families.json` `gis_kind`, door and window opening bindings and domains) | Required | Required |
| 9 QA schedules, `GIS Export` view template, and hide-filter guard (`KZ-VIEW-004`) | Required | Required |
| Showcase isolation and export-loop guards (`KZ-ELEM-005`, `KZ-FED-009`) | Required | Required |
| Zero-identity template hygiene (`KZ-TPL-001`, `KZ-TPL-002`, forbidding `GeoProjectInfo.ModelId`, `GeoProjectInfo.GisStationFolder`, `Level.level_id`, `Element.id`, `Element.gis_key`) | Required | N/A |
| Japan Plane Rectangular CRS (`EPSG:6669` to `EPSG:6687`) verified | N/A | Required |
| Host `ModelId` and all loaded Revit links carry unique stable `ModelId` | N/A | Required |
| Project levels have complete, non-duplicate `ordinal` and `short_name` | N/A | Required |
| Placed door and window closed-domain values and federation checks (`KZ-FED-001` to `KZ-FED-009`) | N/A | Required |

### Validate external `.rfa` folders

In **Check** (`#/check`), click **Validate .rfa folder...** to inspect a folder of external `.rfa` files read-only against `standards/families.json`, opening parameter GUIDs and bindings, and closed domains before loading them into a template.

### Verify Starter Kit build packages

Every Starter Kit build reopens the saved `.rte` from disk, writes `manifest.json` and `manifest-diff.json`, and fails packaging unless `diffCount == 0`, `rfaLintErrorCount == 0`, `zeroIdentityVerified == true`, `zeroWorksetsVerified == true`, and `fileSizeBudgetPassed == true`. Packaged archives include `SHA256SUMS.txt`.

### Verify contractor project handovers

For saved station `.rvt` deliverables, run **Contractor handover check** on the **Station** panel. See [Kanizu Contractor Handover Guide](contractor-handover-guide.md) for receipt verification, host 3D triangle budgets, and waivers.

### Regenerate and check this guide

Run these commands from the repository root after any change under `standards/`:

```bash
python tools/generate_revit_template_guide.py
python tools/generate_revit_template_guide.py --check
python -m unittest discover -s tools/tests
```
