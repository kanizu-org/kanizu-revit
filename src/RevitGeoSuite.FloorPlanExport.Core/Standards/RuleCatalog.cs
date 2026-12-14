using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Standards;

/// <summary>Severity assigned to a <see cref="RuleCatalogEntry"/>.</summary>
public enum RuleSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>One stable Kanizu readiness rule, identified by a canonical <c>KZ-*</c> ID.</summary>
public sealed class RuleCatalogEntry
{
    public RuleCatalogEntry(
        string ruleId,
        string group,
        RuleSeverity severity,
        string title,
        string description,
        IReadOnlyList<string>? legacyItemIds = null,
        string? titleJa = null,
        string? descriptionJa = null)
    {
        RuleId = ruleId ?? throw new ArgumentNullException(nameof(ruleId));
        Group = group ?? throw new ArgumentNullException(nameof(group));
        Severity = severity;
        Title = title ?? string.Empty;
        Description = description ?? string.Empty;
        LegacyItemIds = Array.AsReadOnly((legacyItemIds ?? Array.Empty<string>()).ToArray());
        TitleJa = titleJa ?? string.Empty;
        DescriptionJa = descriptionJa ?? string.Empty;
    }

    /// <summary>Canonical stable id, e.g. <c>KZ-TPL-002</c>.</summary>
    public string RuleId { get; }

    /// <summary>Category/group, e.g. <c>parameters</c>, <c>template</c>, <c>view</c>, <c>family</c>.</summary>
    public string Group { get; }

    public RuleSeverity Severity { get; }

    public string Title { get; }

    public string Description { get; }

    /// <summary>Japanese title for bilingual readiness/receipt surfaces.</summary>
    public string TitleJa { get; }

    /// <summary>Japanese description for bilingual readiness/receipt surfaces.</summary>
    public string DescriptionJa { get; }

    /// <summary>Legacy Phase 4B ItemIds that resolve to this canonical rule (UI and test back-compat).</summary>
    public IReadOnlyList<string> LegacyItemIds { get; }
}

/// <summary>
/// The stable Kanizu readiness rule catalog. Every <see cref="ReadinessCheckItem"/> emitted by
/// <see cref="ProjectReadinessEvaluator"/> carries a canonical <c>KZ-*</c> <see cref="RuleCatalogEntry.RuleId"/>
/// so handover receipts, dashboards and automation can match rules by a stable identifier that
/// survives UI label changes. Phase 4B legacy ItemIds remain resolvable via <see cref="TryLookupByLegacyItemId"/>.
/// </summary>
public static class RuleCatalog
{
    private static readonly RuleCatalogEntry[] EntriesArray =
    {
        // KZ-PARAM-*: shared parameter bindings
        new RuleCatalogEntry(
            "KZ-PARAM-001",
            "parameters",
            RuleSeverity.Error,
            "Kanizu GIS standard version stamped",
            "gis_standard_version must be stamped on the model at the current standard version.",
            new[] { "standard-version" }),
        new RuleCatalogEntry(
            "KZ-PARAM-002",
            "parameters",
            RuleSeverity.Error,
            "Shared parameters bound with shipped GUIDs",
            "All 19 Kanizu shared parameters must be bound to their expected categories with the shipped GUID and binding (type/instance).",
            new[] { "shared-parameters" }),

        // KZ-TPL-*: template hygiene (.rte) and QA artifacts
        new RuleCatalogEntry(
            "KZ-TPL-001",
            "template",
            RuleSeverity.Error,
            "No baked-in project identity on template",
            "In Template mode the document must not carry a baked-in GeoProjectInfo.ModelId or GisStationFolder; a template is zero-identity by construction.",
            new[] { "template-identity" }),
        new RuleCatalogEntry(
            "KZ-TPL-002",
            "template",
            RuleSeverity.Error,
            "No baked-in element or level identity",
            "In Template mode no level may carry a non-empty level_id and no placed element may carry a baked-in id or gis_key; those are per-project values.",
            new[] { "template-element-ids" }),
        new RuleCatalogEntry(
            "KZ-TPL-003",
            "template",
            RuleSeverity.Error,
            "QA schedules present",
            "The standard Kanizu QA review and exception schedules (Floors, Circulation, Doors, Columns, Structural Columns, and the empty-means-pass exception schedules) must exist with their required fields and filters; an exception schedule must carry no other filter.",
            new[]
            {
                "qa-schedule-floors",
                "qa-schedule-circulation",
                "qa-schedule-doors",
                "qa-schedule-columns",
                "qa-schedule-structural-columns",
                "qa-exception-floors-missing-category",
                "qa-exception-doors-unmapped",
                "qa-exception-escalators-missing-direction",
                "qa-exception-moving-walkways-missing-direction",
            }),

        // KZ-FLOOR-*: floors & materials
        new RuleCatalogEntry(
            "KZ-FLOOR-001",
            "floors",
            RuleSeverity.Error,
            "GIS materials present and on-theme",
            "GIS_* theme materials must be present at the Kanizu theme colour.",
            new[] { "gis-materials" }),
        new RuleCatalogEntry(
            "KZ-FLOOR-002",
            "floors",
            RuleSeverity.Error,
            "Standard floor types",
            "All standard Kanizu floor types must exist and match their gis_category, gis_restriction and material.",
            new[] { "standard-floor-types" }),
        new RuleCatalogEntry(
            "KZ-FLOOR-003",
            "floors",
            RuleSeverity.Warning,
            "In-use floor type categories",
            "In-use floor types must map to a known gis_category (Fix floor types can repair them).",
            new[] { "untyped-floor-types" }),

        // KZ-RFA-*: deep .rfa family linting & loaded family rules (KZ-RFA-001..013)
        new RuleCatalogEntry(
            "KZ-RFA-001",
            "family",
            RuleSeverity.Error,
            "Family name, category and catalog registration",
            "Family name and BuiltInCategory (OST_*) must match the Starter Kit spec (KNZ_* naming) and standards/families.json registration where applicable; loaded circulation families must bind Kanizu shared parameters.",
            new[] { "circulation-families" },
            titleJa: "ファミリ名・カテゴリ・標準カタログ登録の一致",
            descriptionJa: "ファミリ名（KNZ_* 命名）および BuiltInCategory（OST_*）は Starter Kit 仕様と一致し、該当する場合は standards/families.json に登録されている必要があります。"),
        new RuleCatalogEntry(
            "KZ-RFA-002",
            "family",
            RuleSeverity.Error,
            "Required shared parameters bound with shipped GUIDs",
            "Required Kanizu shared parameters must be bound inside the family with exact frozen GUIDs and type/instance bindings (including OST_Doors gis_door and gis_access_con).",
            new[] { "door-families" },
            titleJa: "必須共有パラメータの標準GUIDおよびタイプ/インスタンスバインド",
            descriptionJa: "必須の Kanizu 共有パラメータは、固定された標準 GUID および正しいタイプ／インスタンス設定でファミリにバインドされている必要があります。"),
        new RuleCatalogEntry(
            "KZ-RFA-003",
            "family",
            RuleSeverity.Error,
            "Coarse K_Footprint vs Medium/Fine subcategory separation",
            "Coarse geometry must reside exclusively on subcategory K_Footprint (Coarse-only visibility), and Medium/Fine geometry must use only approved K_Body/K_Glass/K_Accent/K_Frame subcategories (never visible in Coarse).",
            titleJa: "詳細レベル（簡略 K_Footprint と標準・詳細サブカテゴリ）の分離",
            descriptionJa: "簡略表示ジオメトリは K_Footprint サブカテゴリ（簡略のみ表示）に限定し、標準・詳細ジオメトリは承認済みサブカテゴリ（K_Body/K_Glass/K_Accent/K_Frame、簡略では非表示）のみを使用する必要があります。"),
        new RuleCatalogEntry(
            "KZ-RFA-004",
            "family",
            RuleSeverity.Error,
            "Coarse K_Footprint downward bottom PlanarFace at Z=0",
            "Polygonal Coarse K_Footprint solid must include a downward bottom PlanarFace at Z = 0 within 1 mm tolerance with FaceNormal.Z < -0.9 (matching UnitExtractor).",
            titleJa: "簡略 K_Footprint 底面 PlanarFace（Z=0・下向き法線）契約",
            descriptionJa: "ポリゴン出力対象ファミリの簡略 K_Footprint ソリッドは、Z = 0（許容誤差 1 mm 以内）かつ FaceNormal.Z < -0.9 の下向き PlanarFace を持つ必要があります。"),
        new RuleCatalogEntry(
            "KZ-RFA-005",
            "family",
            RuleSeverity.Error,
            "Anti-Z-fighting clearances on Medium/Fine solids",
            "Medium/Fine solids must preserve anti-Z-fighting clearances (+4 mm slab clear, +8 mm side clear, 8 mm glass tuck).",
            titleJa: "標準・詳細ソリッドの Z ファイティング防止クリアランス",
            descriptionJa: "標準・詳細ソリッドは Z ファイティング防止クリアランス（スラブ +4 mm、側面 +8 mm、ガラス引き込み 8 mm）を満たす必要があります。"),
        new RuleCatalogEntry(
            "KZ-RFA-006",
            "family",
            RuleSeverity.Error,
            "Coarse and Medium/Fine triangle budgets",
            "Coarse (when required) and Medium/Fine triangle counts must be > 0 and within both the family triangleBudget and kit.json ceilings.",
            titleJa: "簡略および標準・詳細の三角形ポリゴン数上限",
            descriptionJa: "簡略（必須時）および標準・詳細の三角形数は 0 より大きく、ファミリ仕様および kit.json の上限以内である必要があります。"),
        new RuleCatalogEntry(
            "KZ-RFA-007",
            "family",
            RuleSeverity.Error,
            "Zero imported CAD/mesh or embedded raster images",
            "The .rfa family must contain zero imported CAD/DWG/mesh instances (ImportInstance) and zero embedded raster images.",
            titleJa: "インポート CAD/メッシュ・埋め込み画像の禁止",
            descriptionJa: ".rfa ファミリ内に CAD/DWG/メッシュのインポート（ImportInstance）や埋め込みラスター画像を含めることはできません。"),
        new RuleCatalogEntry(
            "KZ-RFA-008",
            "family",
            RuleSeverity.Error,
            "Zero unapproved nested families or excessive nesting",
            "The .rfa family must not embed unapproved non-starter nested families or exceed the maximum allowed nesting depth.",
            titleJa: "未承認ネストファミリおよび過度なネスト階層の禁止",
            descriptionJa: "未承認の非 Starter Kit ネストファミリや許容階層を超えるネストを含めることはできません。"),
        new RuleCatalogEntry(
            "KZ-RFA-009",
            "family",
            RuleSeverity.Error,
            "Approved 3D materials with valid sRGB values",
            "All geometry materials must be assigned from materials-3d.json (K3D_*/M3D_*) with matching sRGB values and transparency (no unnamed default grey material).",
            titleJa: "materials-3d.json 準拠マテリアルと sRGB 値",
            descriptionJa: "すべてのジオメトリには materials-3d.json に定義された K3D_*/M3D_* マテリアルを正確な sRGB 値で割り当てる必要があります（未指定デフォルト灰色マテリアル不可）。"),
        new RuleCatalogEntry(
            "KZ-RFA-010",
            "family",
            RuleSeverity.Error,
            "No baked project or element identity defaults",
            "Default family parameters must not contain baked-in project or element identity values (id, level_id, gis_key).",
            titleJa: "プロジェクト・要素 ID の固定埋め込み禁止",
            descriptionJa: "ファミリの既定パラメータ値に id、level_id、gis_key などのプロジェクト／要素識別子を固定値として埋め込んではいけません。"),
        new RuleCatalogEntry(
            "KZ-RFA-011",
            "family",
            RuleSeverity.Error,
            "Family .rfa file size within kit budget",
            "The saved .rfa file size must not exceed the kit.json maxRfaFileSizeKb budget.",
            titleJa: ".rfa ファイルサイズ上限",
            descriptionJa: "保存された .rfa ファイルのサイズは kit.json の maxRfaFileSizeKb 上限以内である必要があります。"),
        new RuleCatalogEntry(
            "KZ-RFA-012",
            "family",
            RuleSeverity.Error,
            "Valid GIS default domain values",
            "Default values of GIS domain parameters (gis_kind, gis_door, gis_opening_category, gis_fixture_type, gis_category, gis_restriction, gis_direction, gis_access_con) must belong to the closed standards domains.",
            titleJa: "GIS パラメータ既定値のドメイン整合性",
            descriptionJa: "gis_kind、gis_door、gis_opening_category、gis_fixture_type 等の既定値は、fields.json / opening-types.json / families.json の定義済みドメイン値である必要があります。"),
        new RuleCatalogEntry(
            "KZ-RFA-013",
            "family",
            RuleSeverity.Error,
            "Circulation family dimensional and metadata contract",
            "KNZ_CIRC_* circulation families must expose positive Width, Length/Depth, Height (and Rise for escalators) parameters plus required directionality, levels-served, or elevator-door metadata.",
            titleJa: "縦動線ファミリ（KNZ_CIRC_*）の寸法・メタデータ契約",
            descriptionJa: "KNZ_CIRC_* ファミリは正の Width・Length/Depth・Height（エスカレーターは Rise を含む）パラメータおよび方向・停止階・エレベーター扉メタデータを持つ必要があります。"),

        // KZ-ELEM-*: placed element data quality
        new RuleCatalogEntry(
            "KZ-ELEM-001",
            "element",
            RuleSeverity.Error,
            "Door gis_door values present",
            "In Project mode, once any placed door type has a value, all placed door types require valid gis_door values from the closed domain, and any populated gis_access_con or gis_opening_category value must match its closed domain.",
            new[] { "door-values" }),
        new RuleCatalogEntry(
            "KZ-ELEM-002",
            "element",
            RuleSeverity.Warning,
            "Circulation gis_kind completeness",
            "Placed circulation elements should carry gis_kind matching standards/families.json."),
        new RuleCatalogEntry(
            "KZ-ELEM-003",
            "element",
            RuleSeverity.Warning,
            "Floor gis_category completeness",
            "Placed floors should map to a known gis_category by type or override."),
        new RuleCatalogEntry(
            "KZ-ELEM-004",
            "element",
            RuleSeverity.Warning,
            "Element gis_key stamped",
            "Exported elements should carry a stable gis_key written by the last export."),
        new RuleCatalogEntry(
            "KZ-ELEM-005",
            "element",
            RuleSeverity.Error,
            "No showcase elements in authoring model",
            "Authoring models and templates must not contain Forma Companion showcase elements (ApplicationId 'Kanizu.Showcase', KNZ_FRM_* families/types, or KS_*/ks_* companion parameters).",
            new[] { "showcase-elements" },
            titleJa: "オーサリングモデル内にショーケース要素がないこと",
            descriptionJa: "オーサリングモデルおよびテンプレートに Forma Companion ショーケース要素（ApplicationId 'Kanizu.Showcase'、KNZ_FRM_* ファミリ／タイプ、または KS_*/ks_* パラメータ）を含めることはできません。"),

        // KZ-VIEW-*: export view template & hide filters
        new RuleCatalogEntry(
            "KZ-VIEW-001",
            "view",
            RuleSeverity.Error,
            "GIS Export view template present",
            "The canonical 'GIS Export' view template must exist and be configured for GIS export.",
            new[] { "view-template-export-plan" }),
        new RuleCatalogEntry(
            "KZ-VIEW-002",
            "view",
            RuleSeverity.Warning,
            "GIS Export view template settings",
            "The 'GIS Export' view template must show the categories the export reads and hide the others."),
        new RuleCatalogEntry(
            "KZ-VIEW-003",
            "view",
            RuleSeverity.Warning,
            "GIS_* plans use canonical template",
            "Every GIS_* plan view must use the 'GIS Export' view template."),
        new RuleCatalogEntry(
            "KZ-VIEW-004",
            "view",
            RuleSeverity.Error,
            "No parameter hide-filter on export views",
            "Export plan views and their templates require visible parameter filters.",
            new[] { "view-template-hide-filter" }),
        new RuleCatalogEntry(
            "KZ-VIEW-005",
            "view",
            RuleSeverity.Warning,
            "GIS_* plan crop coverage",
            "GIS_* plan crop frames should contain the footprint of their level."),

        // KZ-FED-*: federation / project only checks (CRS, pose, ModelIds, levels, station folder, double-publish)
        new RuleCatalogEntry(
            "KZ-FED-001",
            "federation",
            RuleSeverity.Error,
            "Shared coordinate / CRS consistency and 3-control-point pose check",
            "Project mode requires a verified Japan Plane Rectangular CRS (EPSG:6669..6687) with matching EPSG, heightDatum, geoidModel, and 3-noncollinear-control-point shared-coordinate pose agreement across host, linked, and station-folder models.",
            new[] { "project-crs" },
            titleJa: "共有座標・CRS 整合性および 3 制御点姿勢チェック",
            descriptionJa: "プロジェクトモードでは検証済みの平面直角座標系（EPSG:6669..6687）が必要であり、ホスト・リンク・駅フォルダ間で EPSG、標高基準（heightDatum）、ジオイドモデル、および一直線上にない 3 制御点による共有座標姿勢が一致している必要があります。"),
        new RuleCatalogEntry(
            "KZ-FED-002",
            "federation",
            RuleSeverity.Error,
            "Host, linked & station-folder unique stable ModelId",
            "Host document, every loaded authoring link, and every station-folder model must carry a non-empty, unique GeoProjectInfo.ModelId (catching Save-As identity cloning).",
            new[] { "model-ids" },
            titleJa: "ホスト・リンク・駅フォルダ間の ModelId 一意性",
            descriptionJa: "ホストモデル、読み込み済みオーサリングリンク、および駅フォルダ内の全モデルに空でない一意の GeoProjectInfo.ModelId が設定されている必要があります（名前を付けて保存による ID 複製を検出します）。"),
        new RuleCatalogEntry(
            "KZ-FED-003",
            "federation",
            RuleSeverity.Error,
            "Level metadata completeness & unique level_id across federated models",
            "Every level with floors must carry a unique ordinal and short_name, and level_id values must be unique within each model and across distinct federated models.",
            new[] { "level-metadata" },
            titleJa: "レベルメタデータ整合性とフェデレーション間の level_id 一意性",
            descriptionJa: "床を持つ全レベルに一意の ordinal と short_name が必要であり、level_id はモデル内および異なるフェデレーションモデル間で重複してはいけません。"),
        new RuleCatalogEntry(
            "KZ-FED-004",
            "federation",
            RuleSeverity.Error,
            "Cross-link / cross-building near-miss level elevation drift (15-150 mm)",
            "Linked and peer building level elevations (ProjectElevation in shared/T.P. frame) must either align within < 15 mm (with matching ordinal and short_name) or differ by > 150 mm as distinct floors; drift in the 15-150 mm band fails to protect UnitExtractor to_level matching.",
            new[] { "federation-level-drift" },
            titleJa: "リンク・建物間のレベル標高ニアミスずれ検査（15〜150 mm）",
            descriptionJa: "リンクおよび他建物のレベル標高（共有／T.P. 基準の ProjectElevation）は 15 mm 未満で一致（ordinal・short_name も一致）するか、別フロアとして 150 mm 超離れている必要があり、15〜150 mm のニアミス誤差はエラーになります。"),
        new RuleCatalogEntry(
            "KZ-FED-005",
            "federation",
            RuleSeverity.Error,
            "Tiles3DLevelGrouper normalized level-key collision check",
            "Distinct levels (different elevations, ordinals, short names, or punctuation-aliased names) within or across federated models must not collide onto the same normalized 3D Tiles level group key.",
            new[] { "federation-tiles-level-keys" },
            titleJa: "Tiles3DLevelGrouper 正規化レベルキー衝突チェック",
            descriptionJa: "モデル内またはフェデレーションモデル間で、標高・ordinal・short_name・表記ゆれが異なる別レベルが同一の 3D Tiles 正規化レベルキーへ衝突してはいけません。"),
        new RuleCatalogEntry(
            "KZ-FED-006",
            "federation",
            RuleSeverity.Error,
            "Station-folder federation check for unlinked independent buildings",
            "Exported and staged models in a shared station folder (gis-models/*.gis-model.json and revit/*/cesium-package.json) must agree on CRS, heightDatum, and geoidModel, carry unique ModelId and level_id values, and avoid cross-building near-miss level drift or 3D Tiles level-key collisions.",
            new[] { "federation-station-folder" },
            titleJa: "独立建物向け駅フォルダフェデレーション整合性チェック",
            descriptionJa: "共有駅フォルダ内のモデル群（gis-models/*.gis-model.json および revit/*/cesium-package.json）は CRS・heightDatum・geoidModel が一致し、ModelId と level_id が一意で、建物間のレベル標高ニアミスや 3D Tiles キー衝突がない必要があります。"),
        new RuleCatalogEntry(
            "KZ-FED-007",
            "federation",
            RuleSeverity.Error,
            "No double-publishing across hub and standalone station-folder packages",
            "The same authoring building/model (by ModelId or source file identity) must not be published both inside a hub package (as an exported link) and standalone in the same station folder, nor twice across overlapping hub packages.",
            new[] { "federation-double-publishing" },
            titleJa: "ハブ／単独パッケージ間の二重パブリッシュ禁止",
            descriptionJa: "同一のオーサリング建物モデル（ModelId またはファイル識別子）を、同じ駅フォルダ内でハブパッケージ内のリンクと単独パッケージの両方、または重複する複数ハブから二重出力してはいけません。"),
        new RuleCatalogEntry(
            "KZ-FED-008",
            "federation",
            RuleSeverity.Warning,
            "Link load state and federation role metadata hygiene",
            "Non-showcase Revit links should be loaded before verification/export, and federation.mode / hubModelId metadata must be self-consistent (Spoke requires a valid non-self hubModelId; Standalone/Independent/Hub roles must not conflict with spokes).",
            new[] { "federation-link-hygiene" },
            titleJa: "リンク読込状態およびフェデレーション役割メタデータの整合性",
            descriptionJa: "ショーケース以外の Revit リンクは検証・出力前に読み込み済みである必要があり、federation.mode と hubModelId の指定に矛盾（Spoke の hubModelId 欠落／自己参照、Hub/Standalone の矛盾等）があってはいけません。"),
        new RuleCatalogEntry(
            "KZ-FED-009",
            "federation",
            RuleSeverity.Error,
            "No showcase companion model role conflict",
            "An authoring model must not carry gis_model_role = 'showcase' and must not link a Forma Companion showcase model (gis_model_role = 'showcase') into authoring federation.",
            new[] { "showcase-model-role" },
            titleJa: "ショーケースモデルの役割競合がないこと",
            descriptionJa: "オーサリングモデル自身を gis_model_role = 'showcase' に設定してはならず、Forma Companion ショーケースモデル（gis_model_role = 'showcase'）をオーサリング用フェデレーションにリンクしないでください。"),

        // KZ-HO-*: contractor handover export & 3D budget checks (T11)
        new RuleCatalogEntry(
            "KZ-HO-001",
            "handover",
            RuleSeverity.Error,
            "Scratch-copy 2D GeoPackage export verification",
            "The actual 2D floor-plan GeoPackage exporter must run cleanly against a scratch copy and produce valid non-empty export artifacts without mutating the authoring model.",
            new[] { "handover-export-2d" },
            titleJa: "スクラッチコピーでの 2D GeoPackage エクスポート検証",
            descriptionJa: "オーサリングモデルを変更せずにスクラッチコピー上で実際の 2D 平面図 GeoPackage エクスポータを実行し、空でない有効な出力ファイルが生成される必要があります。"),
        new RuleCatalogEntry(
            "KZ-HO-002",
            "handover",
            RuleSeverity.Error,
            "Scratch-copy 3D Tiles export verification",
            "The actual 3D Tiles exporter must run cleanly at Fine detail (un-decimated) against a scratch copy including loaded non-showcase links, with zero skipped models or elements, and produce valid non-empty 3D tile geometry without mutating the authoring model.",
            new[] { "handover-export-3d" },
            titleJa: "スクラッチコピーでの 3D Tiles エクスポート検証",
            descriptionJa: "オーサリングモデルを変更せずにスクラッチコピー上で実際の 3D Tiles エクスポータ（詳細レベル Fine・間引きなし、ロード済み非ショーケースリンク込み）を実行し、モデルや要素のスキップなく空でない有効な 3D タイルジオメトリが出力される必要があります。"),
        new RuleCatalogEntry(
            "KZ-HO-003",
            "handover",
            RuleSeverity.Warning,
            "Host-model 3D triangle budget and Top-10 heaviest host families",
            "The host model's un-decimated Fine-detail 3D geometry (walls, floors, stairs, imports, and host families; excluding linked models owned by separate handover receipts) must stay within the 500,000-triangle model budget and 600-triangle peak per-instance host family budget; the Top-10 heaviest host families breakdown is included in the handover receipt.",
            new[] { "handover-heavy-families" },
            titleJa: "ホストモデルの 3D 三角形ポリゴン上限および上位 10 ファミリ検査",
            descriptionJa: "ホストモデル全体の 3D ジオメトリ（詳細レベル Fine・間引きなし、壁・床・階段・インポート・ホストファミリを含み別納品のリンクモデルは除外）は合計 500,000 三角形以内、各ホストファミリの最大単体三角形数は 600 以内である必要があり、上位 10 ファミリ内訳が引渡しレシートに記録されます。"),
    };

    private static readonly Dictionary<string, RuleCatalogEntry> ByRuleId = BuildById();
    private static readonly Dictionary<string, RuleCatalogEntry> ByLegacy = BuildByLegacy();

    /// <summary>The whole catalog, in a stable published order.</summary>
    public static IReadOnlyList<RuleCatalogEntry> Entries { get; } = Array.AsReadOnly(EntriesArray);

    public static RuleCatalogEntry Lookup(string ruleId)
    {
        if (ruleId == null)
        {
            throw new ArgumentNullException(nameof(ruleId));
        }

        if (!ByRuleId.TryGetValue(ruleId, out RuleCatalogEntry? entry) || entry is null)
        {
            throw new KeyNotFoundException($"Unknown Kanizu rule id '{ruleId}'.");
        }

        return entry;
    }

    public static bool TryLookup(string ruleId, out RuleCatalogEntry entry)
    {
        if (ruleId != null && ByRuleId.TryGetValue(ruleId, out RuleCatalogEntry? found) && found != null)
        {
            entry = found;
            return true;
        }

        entry = null!;
        return false;
    }

    /// <summary>Resolve a Phase 4B legacy ItemId (e.g. <c>view-template-export-plan</c>) to a canonical rule.</summary>
    public static bool TryLookupByLegacyItemId(string legacyItemId, out RuleCatalogEntry entry)
    {
        if (legacyItemId != null && ByLegacy.TryGetValue(legacyItemId, out RuleCatalogEntry? found) && found != null)
        {
            entry = found;
            return true;
        }

        entry = null!;
        return false;
    }

    /// <summary>The canonical rule id for a Phase 4B legacy ItemId, or the input unchanged when no mapping exists.</summary>
    public static string CanonicalRuleId(string legacyItemId)
    {
        if (legacyItemId != null && ByLegacy.TryGetValue(legacyItemId, out RuleCatalogEntry? entry) && entry != null)
        {
            return entry.RuleId;
        }

        return legacyItemId ?? string.Empty;
    }

    private static Dictionary<string, RuleCatalogEntry> BuildById()
    {
        Dictionary<string, RuleCatalogEntry> map = new(StringComparer.Ordinal);
        foreach (RuleCatalogEntry entry in EntriesArray)
        {
            if (map.ContainsKey(entry.RuleId))
            {
                throw new InvalidOperationException($"Duplicate Kanizu rule id '{entry.RuleId}' in catalog.");
            }

            map[entry.RuleId] = entry;
        }

        return map;
    }

    private static Dictionary<string, RuleCatalogEntry> BuildByLegacy()
    {
        Dictionary<string, RuleCatalogEntry> map = new(StringComparer.Ordinal);
        foreach (RuleCatalogEntry entry in EntriesArray)
        {
            foreach (string legacy in entry.LegacyItemIds)
            {
                map.Add(legacy, entry);
            }
        }

        return map;
    }
}
