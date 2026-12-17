// Responses the mock bridge returns in `vite dev`. They describe one plausible project
// (Tokyo Station concourse, JGD2011 / Japan Plane Rectangular CS IX) so every route renders
// with data. Values are illustrative, not taken from a real model.
import type {
  BootstrapCreateInspectRequest,
  CesiumExportStateResponse,
  ExporterInitialStateResponse,
  ExporterSettingsPayload,
  GeoreferenceBasePointSnapshot,
  GeoreferenceCurrentStateResponse,
  GeoreferenceGridCandidatesResponse,
  GeoreferenceHasUndoResponse,
  GisExportOptionsResponse,
  GisStandardInspectResponse,
  MeshOverlayResponse,
  PreviewInitialStateResponse,
  PreviewViewPayload,
  ProjectSnapshotResponse,
  ReadinessStatusResponse,
  Tiles3DExportOptionsResponse
} from '../contracts.generated'

export type MockScenario = 'existing' | 'fresh'

const GIS_STANDARD_REVIEW_STALE = 'GIS_STANDARD_REVIEW_STALE'

/** A refusal the mock bridge sends as the host does: the code, and the UiLocalizer text of the key in the page language. */
export class MockRpcError extends Error {
  constructor(
    public code: string,
    public key: string
  ) {
    super(key)
  }
}

const point = (name: string, sharedEastWestFeet = 0, sharedNorthSouthFeet = 0): GeoreferenceBasePointSnapshot => ({
  name,
  xFeet: -18438.6,
  yFeet: -116536.7,
  zFeet: 10.5,
  sharedEastWestFeet,
  sharedNorthSouthFeet,
  estimatedLatitudeDegrees: 35.6812,
  estimatedLongitudeDegrees: 139.7671
})

export function currentState(scenario: MockScenario): GeoreferenceCurrentStateResponse {
  const existing = scenario === 'existing'
  return {
    documentId: 'mock-doc-tokyo-station',
    documentTitle: 'TokyoStation_Concourse.rvt',
    existingSetupDetected: existing,
    existingSetupMessage: '',
    hasDetectedExistingPointSetup: existing,
    hasStoredGeoInfo: existing,
    isReadOnly: false,
    isSupportedDocument: true,
    projectBasePoint: point('Project Base Point', -18438.6, -116536.7),
    projectPosition: {} as GeoreferenceCurrentStateResponse['projectPosition'],
    surveyPoint: point('Survey Point', 0, 0),
    statusMessage: '',
    storedCrsEpsgCode: existing ? 6677 : undefined,
    storedOriginLatitude: existing ? 35.6812 : undefined,
    storedOriginLongitude: existing ? 139.7671 : undefined,
    siteLatitudeDegrees: 35.6812,
    siteLongitudeDegrees: 139.7671
  }
}

export function projectSnapshot(scenario: MockScenario): ProjectSnapshotResponse {
  const state = currentState(scenario)
  return {
    state: 'active',
    documentId: state.documentId,
    revision: 1,
    title: state.documentTitle,
    modelId: scenario === 'existing' ? 'mock-model-tokyo-station' : undefined,
    crsEpsg: state.storedCrsEpsgCode,
    verticalDatumEpsg: scenario === 'existing' ? 6695 : undefined,
    templateStatus: scenario === 'existing' ? 'current' : 'notSetUp'
  }
}

// Readiness follows the scenario: a fresh model has no geo metadata yet (blocked); the existing
// setup has two warnings. localStorage `mockReadiness=ready` clears them for clean captures.
function readiness(scenario: MockScenario): ReadinessStatusResponse {
  let ready = false
  try {
    ready = localStorage.getItem('mockReadiness') === 'ready'
  } catch {
    ready = false
  }
  if (ready) {
    return { status: 'Ready', statusMessage: '', findings: [], exportReadiness: { status: 'ready', statusMessage: '', statusTitle: 'Ready', items: [] } }
  }
  if (scenario === 'fresh') {
    return {
      status: 'Blocked',
      statusMessage: '',
      findings: [
        { severity: 'error', code: 'missing-info', message: 'Shared geo metadata is missing. Run Georeference Setup before relying on downstream mesh, import, or export workflows.' }
      ],
      exportReadiness: { status: 'blocked', statusMessage: '', statusTitle: 'Blocked', items: [] }
    }
  }
  return {
    status: 'Needs attention',
    statusMessage: '',
    findings: [
      { severity: 'warning', code: 'unknown-confidence', message: 'Confidence is still Unknown. Record whether the georeference came from approximate map selection or verified coordinates.' },
      { severity: 'warning', code: 'stale-mesh', message: 'Primary mesh code does not match the current canonical location state.' },
      { severity: 'info', code: 'read-only-document', message: 'This Revit project is read-only.' }
    ],
    exportReadiness: { status: 'needsattention', statusMessage: '', statusTitle: 'Needs attention', items: [] }
  }
}

const mesh: MeshOverlayResponse = { primaryMeshCode: '53394611', neighborMeshCodes: [], statusMessage: '' }

const gridCandidates: GeoreferenceGridCandidatesResponse = {
  candidates: [
    { tileId: '53394611', isPrimary: true, isSeedCandidate: true },
    { tileId: '53394612', isPrimary: false, isSeedCandidate: false }
  ],
  centerLat: 35.6812,
  centerLon: 139.7671,
  overlayGeoJson: '{"type":"FeatureCollection","features":[]}'
}

const settings: ExporterSettingsPayload = {
  activeSchemaProfileName: 'Default',
  auditErrorsAccepted: false,
  activeValidationPolicyProfileName: 'Default',
  coordinateMode: 'shared',
  detail: true,
  fixture: true,
  generateDiagnosticsReport: false,
  generatePackageOutput: false,
  generateQgisArtifacts: false,
  includeLinkedModels: false,
  includePackageLegend: false,
  incrementalExportMode: 'off',
  keep3DTempViewsForDebug: false,
  launchQgis: false,
  level: true,
  opening: true,
  openOutputFolder: true,
  outputDirectory: 'C:\\Exports\\TokyoStation',
  outputFormat: 'geopackage',
  outputNamePrefix: '',
  packagingMode: 'single',
  roomCategoryParameterName: 'Category',
  sectionBoxAboveFloorMeters: 2,
  sectionBoxBelowFloorMeters: 0.5,
  selectedLinkIds: [],
  selectedViewIds: [11],
  simplifyEscalatorUnits: true,
  simplifyStairUnits: true,
  targetEpsg: 6677,
  unit: true,
  unitAttributeSource: 'room',
  unitCategories: ['room'],
  unitGeometrySource: 'room',
  use3DSectionBoxExport: false,
  validateAfterWrite: true
}

const floorPlanState: ExporterInitialStateResponse = {
  coordinateDetail: 'EPSG:6677',
  coordinateStatus: 'ok',
  crsPresetGroups: [{ region: 'Japan', entries: [{ displayName: 'JGD2011 / Japan Plane Rectangular CS IX', epsg: 6677 }] }],
  documentName: 'TokyoStation_Concourse.rvt',
  links: [{ displayName: 'Structure.rvt', id: 5, sourceDocumentName: 'Structure.rvt' }],
  profiles: [{ displayName: 'Station default', name: 'station', scope: 'user', settings }],
  schemaProfiles: [{ name: 'Default' }],
  settings,
  unitCategoryOptions: ['room', 'walkway', 'retail'],
  validationPolicies: [{ name: 'Default' }],
  version: '1',
  views: [
    { displayName: '1F Plan', id: 11, levelName: '1F', name: '1F Plan' },
    { displayName: 'B1 Plan', id: 12, levelName: 'B1', name: 'B1 Plan' }
  ]
}

function unit(index: number, category: string, name: string): PreviewViewPayload['features'][number] {
  const x = index * 45
  const ring = [
    { x, y: 0 },
    { x: x + 40, y: 0 },
    { x: x + 40, y: 25 },
    { x, y: 25 },
    { x, y: 0 }
  ]
  return {
    category,
    exportId: `unit-${index}`,
    featureType: 'unit',
    fillColor: category === 'retail' ? '#ccbb99' : '#99ccbb',
    floorTypeName: `FT${index}`,
    geometryType: 'polygon',
    hasWarning: index === 2,
    index,
    isUnassignedFloor: index === 3,
    name,
    parsedZoneCandidate: '',
    points: [],
    restriction: '',
    rings: [ring],
    searchText: name,
    sourceLabel: 'Room',
    strokeColor: '#336655',
    supportsFloorCategoryAssignment: true,
    usesFloorCategoryOverride: false
  }
}

/** The floor plan dialogs report the UI language back; keep the one the mock was opened in. */
function mockLanguage(): string {
  try {
    return localStorage.getItem('mockLanguage') === 'japanese' ? 'japanese' : 'english'
  } catch {
    return 'english'
  }
}

const previewView: PreviewViewPayload = {
  assignmentPendingMessage: '',
  assignmentSourceLabel: 'Room',
  bounds: { isEmpty: false, minX: 0, minY: 0, maxX: 175, maxY: 25 },
  features: [unit(0, 'room', 'Concourse'), unit(1, 'walkway', 'Passage'), unit(2, 'retail', 'Shop A'), unit(3, 'room', 'Office')],
  hasPendingAssignments: false,
  instruction: 'Click a feature',
  legend: [
    { count: 2, fillColor: '#99ccbb', label: 'room' },
    { count: 1, fillColor: '#ccbb99', label: 'retail' }
  ],
  levelName: '1F',
  quickSummary: '4 features',
  unassignedFloors: [{ floorTypeName: 'FT3', parsedCandidate: 'room', unitCount: 1 }],
  viewId: 11,
  viewName: '1F Plan',
  warnings: ['One unit has no category']
}

const previewState: PreviewInitialStateResponse = {
  assignmentSummary: {
    assignedFloorTypeCount: 3,
    floorTypeCount: 4,
    hasPendingAssignments: false,
    pendingMessage: '',
    rows: [
      {
        category: 'room',
        floorTypeName: 'FT0',
        isUnassigned: false,
        parsedCandidate: 'room',
        sampleUnits: ['Concourse'],
        status: 'ok',
        unitCount: 1,
        usesOverride: false,
        viewCount: 1,
        viewNames: ['1F Plan']
      }
    ],
    sourceLabel: 'Room',
    unassignedFloorTypeCount: 1
  },
  coordinateSummary: 'EPSG:6677',
  currentView: previewView,
  language: 'en',
  readinessIssueCount: 1,
  readinessUnassignedFloorTypeCount: 1,
  readinessWarningCount: 1,
  supportedCategories: ['room', 'walkway', 'retail'],
  views: [
    { displayName: '1F Plan', id: 11, name: '1F Plan' },
    { displayName: 'B1 Plan', id: 12, name: 'B1 Plan' }
  ]
}

const previewViewB1: PreviewViewPayload = {
  ...previewView,
  features: [unit(0, 'walkway', 'Gate concourse'), unit(1, 'retail', 'Kiosk'), unit(2, 'room', 'Staff room')],
  legend: [
    { count: 1, fillColor: '#99ccbb', label: 'room' },
    { count: 1, fillColor: '#ccbb99', label: 'retail' }
  ],
  levelName: 'B1',
  quickSummary: '3 features',
  unassignedFloors: [],
  viewId: 12,
  viewName: 'B1 Plan',
  warnings: []
}

const tiles3dOptions: Tiles3DExportOptionsResponse = {
  defaultViewUniqueId: 'view-3d',
  links: [{ uniqueId: 'link-structure', title: 'Structure.rvt', description: 'Linked model' }],
  views: [{ uniqueId: 'view-3d', title: '{3D}', description: 'Default 3D view', viewId: 21 }]
}

const gisOptions: GisExportOptionsResponse = {
  defaultLevelId: 31,
  levels: [
    { id: 30, name: 'B1', elevationFeet: -16.4 },
    { id: 31, name: '1F', elevationFeet: 0 },
    { id: 32, name: '2F', elevationFeet: 19.7 }
  ]
}

const cesiumState: CesiumExportStateResponse = {
  documentKey: 'mock:station',
  firstRun: false,
  floorPlanProfiles: ['station'],
  hasToken: false,
  lastHeightDatum: 'ellipsoid',
  lastKeepVersions: true,
  lastOutputFolder: 'C:\\Exports\\Cesium',
  viewerUrl: 'http://localhost:8080'
}

const undo: GeoreferenceHasUndoResponse = { hasSnapshot: false, summary: '' }

// The GIS standard page: a model with two floor types that need a category, one the matcher
// cannot place, and an escalator family without gis_kind. Applying a step clears what it fixes.
const range = (start: number, count: number) => Array.from({ length: count }, (_, index) => start + index)

function gisStandard(scenario: MockScenario) {
  let setUp = scenario === 'existing'
  let templatePrepared = false
  let fixed = false
  let platformReset = false
  // Revit's project revision: every repair advances it, so a check's stamp is good for one repair at most.
  let revision = 0
  const reviewStamp = () => `mock-standard-${revision}`
  const reviewed = (payload: { reviewStamp?: string | null } | undefined) => {
    if (payload?.reviewStamp !== reviewStamp()) throw new MockRpcError(GIS_STANDARD_REVIEW_STALE, 'GisStandard.Refused.ReviewStale')
    revision += 1
  }
  const inspect = (payload?: { mode?: string }): GisStandardInspectResponse => {
    const mode = payload?.mode === 'template' ? 'template' : 'project'
    const groups = [
      {
        id: 'parameters',
        title: 'Shared parameters & standard',
        status: setUp ? 'pass' : 'fail',
        passCount: setUp ? 2 : 0,
        warnCount: 0,
        failCount: setUp ? 0 : 2,
        notApplicableCount: 0,
        items: [
          {
            id: 'standard-version',
            title: 'Kanizu GIS standard version',
            status: setUp ? 'pass' : 'fail',
            detail: setUp ? 'Stamped at current Kanizu GIS standard v2.' : 'gis_standard_version is not stamped.',
            action: setUp ? 'none' : 'prepareTemplate',
            elementIds: []
          },
          {
            id: 'shared-parameters',
            title: 'Shared parameters (15 frozen GUIDs)',
            status: setUp ? 'pass' : 'fail',
            detail: setUp ? 'All 15 shared parameters match the shipped GUIDs, bindings, and categories.' : '3 missing (gis_category, gis_restriction, gis_standard_version).',
            action: setUp ? 'none' : 'prepareTemplate',
            elementIds: []
          }
        ]
      },
      {
        id: 'template-views',
        title: 'QA schedules & export view template',
        status: templatePrepared ? 'pass' : 'fail',
        passCount: templatePrepared ? 4 : 0,
        warnCount: 0,
        failCount: templatePrepared ? 0 : 4,
        notApplicableCount: 0,
        items: [
          { id: 'qa-schedule-floors', title: 'Kanizu GIS - Floors', status: templatePrepared ? 'pass' : 'fail', detail: templatePrepared ? 'Present with required QA fields (gis_category, gis_restriction, category).' : 'Missing QA schedule.', action: templatePrepared ? 'none' : 'prepareTemplate', elementIds: [] },
          { id: 'qa-schedule-circulation', title: 'Kanizu GIS - Circulation', status: templatePrepared ? 'pass' : 'fail', detail: templatePrepared ? 'Present with required QA fields (gis_kind, gis_direction, gis_levels_served).' : 'Missing QA schedule.', action: templatePrepared ? 'none' : 'prepareTemplate', elementIds: [] },
          { id: 'qa-schedule-doors', title: 'Kanizu GIS - Doors', status: templatePrepared ? 'pass' : 'fail', detail: templatePrepared ? 'Present with required QA fields (gis_door, gis_access_con).' : 'Missing QA schedule.', action: templatePrepared ? 'none' : 'prepareTemplate', elementIds: [] },
          { id: 'view-template-export-plan', title: 'GIS Export', status: templatePrepared ? 'pass' : 'fail', detail: templatePrepared ? 'View template is present and configured for GIS export.' : 'Missing view template.', action: templatePrepared ? 'none' : 'prepareTemplate', elementIds: [] }
        ]
      },
      {
        id: 'project-setup',
        title: 'Project georeferencing, Model IDs & levels',
        status: mode === 'template' ? 'not_applicable' : 'pass',
        passCount: mode === 'template' ? 0 : 3,
        warnCount: 0,
        failCount: 0,
        notApplicableCount: mode === 'template' ? 3 : 0,
        items: [
          { id: 'project-crs', title: 'Japan Plane Rectangular CRS (EPSG:6669–6687)', status: mode === 'template' ? 'not_applicable' : 'pass', detail: mode === 'template' ? 'Not required in Template mode.' : 'Verified on EPSG:6677.', action: 'none', elementIds: [] },
          { id: 'model-ids', title: 'Host & linked model stable ModelId', status: mode === 'template' ? 'not_applicable' : 'pass', detail: mode === 'template' ? 'Not required in Template mode.' : 'Host ModelId is present.', action: 'none', elementIds: [] },
          { id: 'level-metadata', title: 'Level ordinal & short_name completeness', status: mode === 'template' ? 'not_applicable' : 'pass', detail: mode === 'template' ? 'Not required in Template mode.' : 'All levels have unique ordinals and short_name.', action: 'none', elementIds: [] }
        ]
      }
    ]
    const applicable = groups.flatMap((g) => g.items).filter((i) => i.status !== 'not_applicable')
    const passCount = applicable.filter((i) => i.status === 'pass').length
    const warnCount = applicable.filter((i) => i.status === 'warn').length
    const failCount = applicable.filter((i) => i.status === 'fail').length
    const notApplicableCount = groups.flatMap((g) => g.items).filter((i) => i.status === 'not_applicable').length
    return {
      documentKey: 'mock:station',
      documentTitle: 'TokyoStation_Concourse.rvt',
      standardVersion: 2,
      modelVersion: setUp ? '2' : '',
      exportSummary: setUp ? 'On the current Kanizu GIS standard (version 2).' : 'Not set up with the Kanizu GIS standard.',
      exportBlockers: [],
      reviewStamp: reviewStamp(),
      findings: [
        ...(setUp && !platformReset
          ? [
              {
                severity: 'error',
                topic: 'floor types',
                message: "Floor type j ホーム_床 is a standard type, but its gis_category 'walkway' differs from the standard ('platform'). Its 4 floors export as 'walkway', not as the name says. Reset it to the standard.",
                elementIds: range(361, 4),
                fix: 'resetFloorType',
                fixTargetId: 204
              }
            ]
          : []),
        ...(setUp ? [] : [{ severity: 'warning', topic: 'standard', message: 'The model has not been set up with the Kanizu GIS standard. Run Set up model.', elementIds: [] }]),
        ...(fixed
          ? []
          : [
              { severity: 'warning', topic: 'floor types', message: 'Floor type 1F ラチ内 床 (14 floors) has no gis_category, so its floors export by type name. Run Fix floor types.', elementIds: range(301, 14) },
              { severity: 'warning', topic: 'floor types', message: 'Floor type j 店舗_床 (6 floors) uses an old name. Run Fix floor types to rename it to j ラチ外店舗_床 or j ラチ内店舗_床. All 6 floors of this type get the name you choose. If some belong to the other one, duplicate the type and move those floors to the copy first.', elementIds: range(331, 6) }
            ]),
        { severity: 'warning', topic: 'floor types', message: 'Floor type 機械室 (2 floors) has no gis_category, so its floors export by type name. Run Fix floor types.', elementIds: [321, 322] },
        { severity: 'error', topic: 'families', message: "Lift : A has gis_kind 'lift', which the export does not know; its instances export as plain fixtures.", elementIds: [501] },
        { severity: 'warning', topic: 'levels', message: 'Level B1FL has no short_name, so the export guesses it from the level name.', elementIds: [11] },
        { severity: 'warning', topic: 'families', message: 'ESC_1200 : S800 looks like an escalator but has no gis_kind, so it is found only by its family name, if at all.', elementIds: [401, 402] },
        { severity: 'info', topic: 'parameters', message: 'Parameter name uses its own GUID 1f0c9e2a-0000-4000-8000-000000000001, not the standard\'s 47b8db20-e756-4280-a842-f570dc847db5. It exports, but other models cannot share schedules or families with it.', elementIds: [] }
      ].map((finding) => ({ fix: '', fixTargetId: 0, ...finding })),
      setupLines: setUp
        ? []
        : [
            'Bind gis_category (type) to Floors',
            'Bind gis_restriction (type) to Floors',
            'Bind gis_standard_version to Project Information',
            'Create material GIS_ラチ内コンコース #F2E6C9',
            'Create material GIS_店舗 #F7C6A3',
            'Create floor type j ラチ内コンコース_床 (walkway, rachi_nai, GIS_ラチ内コンコース)',
            'Create floor type j ラチ外スロープ_床 (ramp, rachi_gai, GIS_ラチ外コンコース)',
            'Set gis_standard_version 2'
          ],
      proposals:
        !setUp || fixed
          ? []
          : [
              { floorTypeId: 201, floorTypeName: '1F ラチ内 床', floorCount: 14, standardTypeName: 'j ラチ内コンコース_床', gisCategory: 'walkway', gisRestriction: 'rachi_nai', material: 'GIS_ラチ内コンコース', newName: '', reason: 'words' },
              { floorTypeId: 202, floorTypeName: 'j 店舗_床', floorCount: 6, standardTypeName: 'j ラチ外店舗_床', gisCategory: 'retail', gisRestriction: 'rachi_gai', material: 'GIS_店舗', newName: 'j ラチ外店舗_床', reason: 'oldName' },
              { floorTypeId: 202, floorTypeName: 'j 店舗_床', floorCount: 6, standardTypeName: 'j ラチ内店舗_床', gisCategory: 'retail', gisRestriction: 'rachi_nai', material: 'GIS_店舗', newName: 'j ラチ内店舗_床', reason: 'oldName' }
            ],
      unmatched: [{ floorTypeId: 203, name: '機械室', floorIds: [321, 322] }],
      fixBlocker: setUp ? '' : 'gis_category is not bound yet. Run Set up model first.',
      readiness: {
        mode,
        suggestedMode: 'project',
        scorePercent: applicable.length ? Math.round((100 * passCount) / applicable.length) : 100,
        isReady: failCount === 0 && warnCount === 0,
        applicableCount: applicable.length,
        passCount,
        warnCount,
        failCount,
        notApplicableCount,
        canPrepareTemplate: !setUp || !templatePrepared,
        canSetupModel: !setUp,
        canFixFloorTypes: setUp && !fixed,
        prepareTemplateLines: templatePrepared
          ? []
          : [
              'Create QA schedule Kanizu GIS - Floors (gis_category, gis_restriction, category)',
              'Create QA schedule Kanizu GIS - Circulation (gis_kind, gis_direction, gis_levels_served)',
              'Create QA schedule Kanizu GIS - Doors (gis_door, gis_access_con)',
              'Create view template GIS Export'
            ],
        groups
      }
    }
  }
  const templateReadiness = () => {
    const missingItems = [
      ...(setUp
        ? []
        : [
            { id: 'standard-version', label: 'Kanizu GIS standard version', detail: 'gis_standard_version is not stamped.', severity: 'fail', fixableByPrepare: true },
            { id: 'shared-parameters', label: 'Shared parameters', detail: '3 missing (gis_category, gis_restriction, gis_standard_version).', severity: 'fail', fixableByPrepare: true },
            { id: 'standard-floor-types', label: 'Standard floor types', detail: 'Standard floor types are missing.', severity: 'fail', fixableByPrepare: true }
          ]),
      ...(templatePrepared
        ? []
        : [
            { id: 'view-template-export-plan', label: 'GIS Export view template', detail: "View template 'GIS Export' is missing.", severity: 'fail', fixableByPrepare: true },
            { id: 'qa-schedules', label: 'Kanizu QA schedules', detail: '3 QA schedule(s) missing or incomplete.', severity: 'fail', fixableByPrepare: true }
          ])
    ]
    const ready = missingItems.length === 0
    return {
      documentKey: 'mock:station',
      documentTitle: 'TokyoStation_Concourse.rvt',
      status: ready ? 'ready' : 'not_prepared',
      isReady: ready,
      canPrepareTemplate: !ready,
      isReadOnly: false,
      hasGisAreaScheme: true,
      missingGisAreaScheme: false,
      prepareStepCount: ready ? 0 : 4,
      missingItems,
      reviewStamp: reviewStamp()
    }
  }
  return {
    'gisStandard.inspect': inspect,
    'gisStandard.templateReadiness': templateReadiness,
    'gisStandard.setup': (payload?: { reviewStamp?: string | null }) => {
      reviewed(payload)
      setUp = true
      return { log: ['Bound gis_category', 'Bound gis_restriction', 'Material GIS_店舗 #F7C6A3', 'Created floor type j 店舗_床 from j 床', 'gis_standard_version = 2'], skipped: [] }
    },
    'gisStandard.prepareTemplate': (payload?: { reviewStamp?: string | null }) => {
      reviewed(payload)
      setUp = true
      templatePrepared = true
      return {
        log: [
          'Bound gis_category',
          'gis_standard_version = 2',
          'Created QA schedule Kanizu GIS - Floors (gis_category, gis_restriction, category)',
          'Created QA schedule Kanizu GIS - Circulation (gis_kind, gis_direction, gis_levels_served)',
          'Created QA schedule Kanizu GIS - Doors (gis_door, gis_access_con)',
          'Created view template GIS Export'
        ],
        skipped: []
      }
    },
    'gisStandard.validateRfaFolder': (payload: { folderPath?: string }) => ({
      folderPath: payload?.folderPath ?? 'C:\\Families',
      totalFilesFound: 2,
      inspectedFileCount: 2,
      truncated: false,
      passCount: 2,
      warnCount: 0,
      failCount: 0,
      items: [
        { familyName: 'j EV : EV_1500', category: 'OST_MechanicalEquipment', status: 'pass', detail: 'Matches standard elevator family with gis_kind = elevator.', filePath: 'C:\\Families\\j EV.rfa' },
        { familyName: 'StationDoor : Sliding_1800', category: 'OST_Doors', status: 'pass', detail: 'Door type carries gis_door and gis_access_con parameters.', filePath: 'C:\\Families\\StationDoor.rfa' }
      ]
    }),
    'gisStandard.fixFloorTypes': (payload: { accepted?: { floorTypeId: number; standardTypeName: string }[]; reviewStamp?: string | null }) => {
      reviewed(payload)
      fixed = true
      const names: Record<number, string> = {
        201: '1F ラチ内 床: gis_category walkway, gis_restriction rachi_nai',
        202: 'j 店舗_床: gis_category retail'
      }
      return {
        log: (payload?.accepted ?? []).flatMap(({ floorTypeId, standardTypeName }) => [
          names[floorTypeId] ?? `Floor type ${floorTypeId}`,
          ...(floorTypeId === 202 ? [`Renamed j 店舗_床 to ${standardTypeName}`] : [])
        ]),
        skipped: []
      }
    },
    'gisStandard.resetFloorType': (payload?: { reviewStamp?: string | null }) => {
      reviewed(payload)
      platformReset = true
      return { log: ['Reset floor type j ホーム_床: gis_category walkway to platform'], skipped: [] }
    },
    'gisStandard.select': (payload: { elementIds?: number[] }) => ({ selected: payload?.elementIds?.length ?? 0 }),
    ...gisParameters(),
    ...gisDrift(),
    ...gisNetwork()
  }
}

// Parameters: an edited CSV with three changes and two rows that will not be written.
function gisParameters() {
  const changes = [
    { elementId: '301', kind: 'floor', column: 'name', oldValue: '', newValue: '北改札内コンコース' },
    { elementId: '301', kind: 'floor', column: 'category', oldValue: '', newValue: 'walkway' },
    { elementId: '11', kind: 'level', column: 'short_name', oldValue: '', newValue: 'B1' }
  ]
  return {
    'gisParameters.write': () => ({ path: 'C:\\Users\\me\\Documents\\TokyoStation_Concourse_gis-parameters.csv', rowCount: 412 }),
    'gisParameters.read': () => ({
      path: 'C:\\Users\\me\\Documents\\TokyoStation_Concourse_gis-parameters.csv',
      rowCount: 412,
      changes,
      problems: ["Line 57: 'shop' is not a unit category.", 'Line 203: element 99001 is not in the model.']
    }),
    'gisParameters.apply': (payload: { changes?: typeof changes }) => ({
      log: (payload?.changes ?? []).map((change) => `${change.kind} ${change.elementId}: ${change.column} ${change.oldValue || '(empty)'} to ${change.newValue}`),
      skipped: []
    })
  }
}

// Review GDB edits: Kanizu's drift file for this model, with a conflict and a row it cannot write.
function gisDrift() {
  // Rows already accepted, by label, and a stamp that changes with every edit of the model, as Revit's does.
  const accepted = new Set<string>()
  let review = 1
  let reshaped = false
  // A shop the GDB widened and a concourse it cut a notch out of, in model metres.
  const shapes = [
    {
      uniqueId: 'f-shop', kind: 'reshape', floors: 1, typeName: '', elementId: 412233, feature: 'コンビニ', label: 'Reshape floor 412233 (コンビニ) to the GDB outline',
      before: [[[0, 0], [8, 0], [8, 6], [0, 6], [0, 0]]],
      after: [[[0, 0], [10, 0], [10, 6], [0, 6], [0, 0]]]
    },
    {
      uniqueId: 'f-walk', kind: 'reshape', floors: 1, typeName: '', elementId: 412240, feature: '中央通路', label: 'Reshape floor 412240 (中央通路) to the GDB outline',
      before: [[[0, 0], [30, 0], [30, 12], [0, 12], [0, 0]]],
      after: [[[0, 0], [30, 0], [30, 12], [18, 12], [18, 9], [12, 9], [12, 12], [0, 12], [0, 0]]]
    },
    {
      uniqueId: 'f-store', kind: 'split', floors: 2, typeName: '', elementId: 412250, feature: '売店', label: 'Split floor 412250 (売店) into 2 floors by the GDB',
      before: [[[0, 0], [12, 0], [12, 8], [0, 8], [0, 0]]],
      after: [[[0, 0], [7, 0], [7, 8], [0, 8], [0, 0]], [[7, 0], [12, 0], [12, 8], [7, 8], [7, 0]]]
    },
    {
      uniqueId: 'f-wait', kind: 'merge', floors: 2, typeName: '', elementId: 412260, feature: '待合室', label: 'Merge floor(s) 412261 into floor 412260 (待合室) by the GDB',
      before: [[[0, 0], [6, 0], [6, 6], [0, 6], [0, 0]], [[6, 0], [10, 0], [10, 6], [6, 6], [6, 0]]],
      after: [[[0, 0], [10, 0], [10, 6], [0, 6], [0, 0]]]
    },
    // Hand-drawn in the GDB: one whose category names a standard type, one the page asks about.
    {
      uniqueId: 'handDrawn:4', kind: 'create', floors: 1, typeName: 'j ラチ外店舗_床', elementId: 0, feature: 'ポップアップ', label: 'Create a floor for the hand-drawn unit ポップアップ from the GDB',
      before: [], after: [[[0, 0], [4, 0], [4, 3], [0, 3], [0, 0]]]
    },
    {
      uniqueId: 'handDrawn:5', kind: 'create', floors: 1, typeName: '', elementId: 0, feature: '休憩所', label: 'Create a floor for the hand-drawn unit 休憩所 from the GDB',
      before: [], after: [[[0, 0], [6, 0], [3, 4], [0, 0]]]
    }
  ]
  const station = 'D:\\Stations\\Tokyo'
  const path = `${station}\\gis-drift\\8d7f3c1e-0000.gis-drift.json`
  // The rows of tests/Fixtures/Conformance/gis-drift/8d7f3c1e-0000.gis-drift.json, which Kanizu wrote.
  const changes = [
    { uniqueId: 'u-1', layer: 'unit', field: 'name', feature: '北改札', parameter: 'name', binding: 'instance', oldValue: '改札', newValue: '北改札', conflict: false, label: 'unit 北改札 name: name 改札 to 北改札' },
    { uniqueId: 'u-1', layer: 'unit', field: 'alt_name', feature: '北改札', parameter: 'short_name', binding: 'instance', oldValue: '', newValue: '北', conflict: false, label: 'unit 北改札 alt_name: short_name (empty) to 北' },
    { uniqueId: 'u-1', layer: 'unit', field: 'shop_hours', feature: '北改札', parameter: 'kanizu_shop_hours', binding: 'type', oldValue: '9-21', newValue: '10-20', conflict: false, label: 'unit 北改札 shop_hours: kanizu_shop_hours 9-21 to 10-20 (type parameter: every element of the type changes)' },
    { uniqueId: 'u-2', layer: 'unit', field: 'category', feature: '北改札', parameter: 'category', binding: 'instance', oldValue: 'retail', newValue: 'walkway', conflict: true, label: 'unit 北改札 category: category retail to walkway (also changed in Revit since the last apply)' },
    { uniqueId: 'lvl', layer: 'level', field: 'ordinal', feature: '北改札', parameter: 'ordinal', binding: 'instance', oldValue: '1', newValue: '2', conflict: false, label: 'level 北改札 ordinal: ordinal 1 to 2' }
  ]
  const inspect = (payload: { path?: string; pick?: boolean }) => ({
    cancelled: false,
    source: payload?.pick ? 'picked' : 'station',
    path: payload?.pick ? 'C:\\Users\\me\\Downloads\\0f3a-b2.gis-drift.json' : path,
    documentTitle: 'TokyoStation_Concourse.rvt',
    modelKey: '8d7f3c1e-0000',
    fileModel: payload?.pick ? '0f3a-b2' : '8d7f3c1e-0000',
    stationFolder: station,
    expectedPath: path,
    appliedVersion: 'revit/tokyo-8d7f3c1e/20261110T000000Z-aaaaaaaa',
    reviewStamp: `mock-review-${review}`,
    changes: changes.filter((change) => !accepted.has(change.label)),
    shapes: reshaped ? [] : shapes,
    shapeFloorTypes: ['j ラチ外コンコース_床', 'j ラチ内コンコース_床', 'j ラチ外店舗_床', 'j ラチ内店舗_床'],
    problems: [
      'unit 北改札 restrict: no Revit parameter holds this field; change it in Revit by hand (GDB: private).',
      'unit 北改札 level_id: no Revit parameter holds this field; change it in Revit by hand (GDB: b).'
    ]
  })
  return {
    'gisDrift.inspect': inspect,
    // What the ribbon and the export page count: every value change, hand-made row and shape still waiting.
    'gisDrift.waiting': () => {
      const shown = inspect({})
      return { count: shown.changes.length + shown.problems.length + shown.shapes.length, path }
    },
    'gisDrift.apply': (payload: { changes?: typeof changes }) => {
      const written = payload?.changes ?? []
      written.forEach((change) => accepted.add(change.label))
      review += 1
      return { expectedReviewStamp: inspect({}).reviewStamp, log: written.map((change) => change.label), skipped: [] }
    },
    'gisDrift.keep': (payload: { changes?: typeof changes }) => {
      // Keep writes the station's keep file only: the drift file, its rows and the stamp stay as they are.
      const kept = payload?.changes ?? []
      return {
        expectedReviewStamp: inspect({}).reviewStamp,
        log: kept.map((change) => `${change.layer} ${change.field} of 8d7f3c1e-0000|${change.uniqueId}|0: Revit's ${change.oldValue || '(empty)'} is kept over the GDB's ${change.newValue || '(empty)'}; Kanizu takes it in at its next apply.`),
        skipped: []
      }
    },
    'gisDrift.showShape': () => ({ view: 'GIS_1FL' }),
    'gisDrift.clearShape': () => undefined,
    'gisDrift.applyShapes': (payload: { uniqueIds?: string[] }) => {
      reshaped = true
      review += 1
      // Revit's notes on an edit come indented under it, as the Shell writes them.
      const log = shapes
        .filter((shape) => payload?.uniqueIds?.includes(shape.uniqueId))
        .flatMap((shape) => (shape.uniqueId === 'f-walk' ? [shape.label, '  Revit deleted opening 412301, which hung on the floor outside its new outline.'] : [shape.label]))
      return { expectedReviewStamp: inspect({}).reviewStamp, log, skipped: [] }
    }
  }
}

// Kanizu's walking network for this model: tests/Fixtures/Conformance/gis-network, drawn at this model's levels.
function gisNetwork() {
  let shown = false
  const response = () => ({
    documentTitle: 'TokyoStation_Concourse.rvt',
    source: 'station',
    path: 'D:\\Stations\\Tokyo\\gis-network\\8d7f3c1e-0000.gis-network.json',
    problem: '',
    refused: '',
    basedOn: 'revit/tokyo-8d7f3c1e/20261113T050000Z-ab12cd34',
    writtenUtc: '2026-11-13T05:30:00Z',
    kanizu: '0.1.12',
    links: 4,
    connectors: 5,
    findings: 1,
    unknownLevel: 0,
    notShown: 0,
    shown,
    items: [
      {
        severity: 'warning',
        topic: 'network',
        message: 'A stair, escalator or elevator on 2F reaches no unit on the next floor, so the walking network has no link through it. Check its run and levels, or its unit on the other floor. (Kanizu: stairs on 2F match no unit on the next floor)',
        elementIds: [601]
      },
      {
        severity: 'warning',
        topic: 'network',
        message: 'A floor has walking links, but no stair, escalator, elevator or ramp reaches it. (Kanizu: floor 3F has links but no level connector reaches it)',
        elementIds: []
      }
    ]
  })
  return {
    'gisNetwork.inspect': response,
    'gisNetwork.show': (payload: { show?: boolean }) => {
      shown = !!payload?.show
      return response()
    }
  }
}

/** Settings: the mock keeps only whether a Cesium ion token was saved, never the token. */
function settingsCard() {
  let hasToken = false
  return {
    'updates.check': { status: 'upToDate', currentVersion: '0.1.60', latestVersion: '0.1.60', revitYear: '2024', releasesUrl: 'https://github.com/kanizu-org/kanizu-revit/releases/latest' },
    // The browser stands in for Revit's theme, so Match Revit can be tried under `vite dev`.
    'revitTheme.get': () => ({ theme: window.matchMedia?.('(prefers-color-scheme: dark)').matches ? 'dark' : 'light' }),
    'cesiumIon.token.get': () => ({ hasToken }),
    'cesiumIon.token.set': () => ({ hasToken: (hasToken = true) }),
    'cesiumIon.token.clear': () => ({ hasToken: (hasToken = false) })
  }
}

/** Request/response fixtures. A function gets the request payload. */
export function responses(scenario: MockScenario): Record<string, unknown | ((payload: any) => unknown)> {
  const project = projectSnapshot(scenario)
  const staleIdentity = { hasStaleIdentity: false, isShowcaseModel: false, findings: [] }
  return {
    ...gisStandard(scenario),
    ...settingsCard(),
    'georeference.getCurrentState': currentState(scenario),
    'project.getSnapshot': project,
    'plateau.context.inspect': (p: { documentId: string; revision: number }) => ({
      ...p, legacyCount: 0, entries: [{
        entryId: 'mock-link', contextId: 'local', layer: 'dxf', partition: 'grid:53394611|shared', count: 1,
        status: 'original', representation: 'linked-dxf', linkStatus: 'loaded', lod: null, isProtected: false,
        protectionReasons: [], supportedActions: ['select', 'reload', 'refresh', 'remove']
      }]
    }),
    'plateau.context.select': (p: { documentId: string; revision: number }) => ({ ...p, selectedCount: 1 }),
    'newProject.getState': {
      hasEditableActiveDocument: !!project.documentId, documentId: project.documentId, revision: project.revision,
      documentTitle: project.title, isWorkshared: false, revitYear: '2027', kitVersion: '1.0.0',
      defaultMode: 'createFromTemplate', initialStationName: '', initialEnableWorksharing: false, staleIdentity,
      defaultStarterKitOutputDir: 'C:/Demo', defaultTemplatePath: 'C:/Demo/Station.rte',
      defaultLevels: ['B1F', '1F', '2F'].map((name, i) => ({ name, shortName: name, ordinal: i - 1, elevationMeters: (i - 1) * 4.5 }))
    },
    'newProject.validate': { isValid: true, projectKey: 'demo', suggestedRvtFileName: 'demo.rvt', plannedViewCount: 9, plannedWorksetCount: 0, errors: [], warnings: [], staleIdentity },
    'bootstrapSync.create.inspect': ({ saveAsRvtPath, explicitTemplatePath, dxfOutputDirectory }: BootstrapCreateInspectRequest) => ({
      planId: saveAsRvtPath ? 'demo-review' : null, stationId: 'demo', stationName: 'Demo Station', defaultRvtFileName: 'demo.rvt',
      saveAsRvtPath, dxfOutputDirectory: dxfOutputDirectory || 'C:/Demo/dxf-ref', projectEpsg: 6677, coordinateAction: 'ApplySharedCoordinates',
      templateSeed: { path: explicitTemplatePath || 'C:/Demo/Station.rte', isProvisional: true, description: 'Revit will verify the Starter Kit contents on open.' },
      orderedSteps: [], levels: [{ name: '1F', action: 'CreateLevel' }], siteMapDxf: { action: 'CreateNewLink' }, floorGdbDxfs: [],
      contextBuildings3D: { action: 'SkipEmpty', buildingCount: 0 }, shellImportAction: 'ExecuteImport', verticalImportAction: 'SkipMissingFile', warnings: []
    }),
    'dialog.saveFile': { path: 'C:/Demo/demo.rvt' },
    'handover.check.getLatest': { report: null },
    'handover.check.openReceipt': { opened: true },
    'georeference.getAvailableCrs': {
      groups: [{ region: 'Japan', entries: [{ epsgCode: 6677, name: 'JGD2011 / Japan Plane Rectangular CS IX', areaSummary: 'Tokyo' }] }]
    },
    'georeference.getCrsOrigin': { lat: 36, lon: 139.8333 },
    'georeference.getGridCandidates': gridCandidates,
    'georeference.hasUndoSnapshot': undo,
    // Tokyo Station, so the preview and apply steps can be walked in a browser.
    'georeference.resolveGridBasePoint': (p: { selectedMeshCodes?: string[] }) => ({
      easting: -6000.123, northing: -35000.456, lat: 35.6795, lon: 139.7625, selectedMeshCodes: p?.selectedMeshCodes ?? []
    }),
    'georeference.resolveManualBasePoint': (p: { projectBasePoint?: { easting: number; northing: number } }) => ({
      easting: p?.projectBasePoint?.easting ?? 0, northing: p?.projectBasePoint?.northing ?? 0, lat: 35.6812, lon: 139.7671, selectedMeshCodes: []
    }),
    'georeference.apply': { success: true, message: 'Georeference applied to TokyoStation_Concourse.rvt.' },
    'plateau.areaLocation': (p: { areaCode?: string }) => ({ areaCode: p?.areaCode ?? '', latitude: 35.6938, longitude: 139.7034, zoom: 12 }),
    // A made-up project beside the two mock tiles, so the radius and the footprint can be tried.
    'plateau.selectionContext': (p: { documentId?: string }) => ({
      documentId: p?.documentId ?? '',
      latitude: 35.6895,
      longitude: 139.6995,
      footprintGeoJson: JSON.stringify({
        type: 'Polygon',
        coordinates: [[[139.6989, 35.6892], [139.7001, 35.6892], [139.7001, 35.6898], [139.6989, 35.6898], [139.6989, 35.6892]]]
      }),
      featureTypes: ['Building', 'Bridge', 'Road', 'Sidewalk', 'Vegetation', 'LandUse', 'Railway', 'WaterBody', 'Square', 'CityFurniture'],
      geometryModes: ['LightweightExtrusion', 'DetailedDirectShape', 'LightweightMassOnRelief']
    }),
    'mesh.getOverlay': mesh,
    'readiness.getStatus': () => readiness(scenario),
    'floorplan.getInitialState': floorPlanState,
    'floorplan.preparePreview': () => ({ ...previewState, language: mockLanguage() }),
    'floorplan.preview.getInitialState': () => ({ ...previewState, language: mockLanguage() }),
    'floorplan.preview.loadView': (payload: any) => (payload?.viewId === 12 ? previewViewB1 : previewView),
    'floorplan.saveProfile': (payload: any) => ({
      ...floorPlanState,
      profiles: [...floorPlanState.profiles, { displayName: payload?.name ?? 'New', name: payload?.name ?? 'New', scope: 'global', settings: payload?.settings ?? settings }]
    }),
    'floorplan.deleteProfile': { ...floorPlanState, profiles: [] },
    'floorplan.cancel': {},
    'floorplan.run': () => ({
      success: true,
      result: {
        canOpenOutputDirectory: true,
        changes: [],
        files: [],
        message: '2 views exported as GeoPackage.',
        outputDirectory: 'C:\\Exports\\TokyoStation\\floorplan',
        packageLines: [],
        summary: { artifactCount: 6, featureCount: 7, packageErrorCount: 0, packageWarningCount: 0, reusedArtifactCount: 1, viewCount: 2, warningCount: 1, writtenArtifactCount: 5 },
        timings: [],
        title: 'Export finished',
        language: mockLanguage(),
        warnings: ['Unit FT3 on 1F has no category and was exported as unspecified.']
      }
    }),
    'floorplan.execution.result.openOutputFolder': { success: true },
    'tiles3d.exportOptions': tiles3dOptions,
    'gis.exportOptions': gisOptions,
    'cesium.export.getState': cesiumState,
    'station.send.getState': { stationFolder: '\\\\share\\JRTokyoSta', profileName: 'station', documentKey: 'tokyo-station-1a2b3c4d', folderKind: 'station', lastSentFromAnotherFile: false },
    'cesium.settings.save': (payload: any) => ({ hasToken: false, viewerUrl: payload?.viewerUrl ?? '' }),
    'tiles3d.export.prepare': { crs: 'JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)', elementCount: 4_812, triangleCount: 1_284_330, geoidOffsetMeters: 36.71, warnings: ['3 elements have no geometry in the 3D view and are skipped.'] },
    'citygml.export.prepare': { crs: 'JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)', featureCount: 1_206, warnings: [] },
    'dialog.openFolder': { path: 'C:\\Data\\PLATEAU\\13100_tokyo23-ku_2023' },
    'dialog.openFile': (payload: { filter?: string; title?: string }) =>
      payload?.filter === 'bootstrap' ? { path: 'C:/Demo/bundle/kanizu-bootstrap.json' } :
      payload?.filter === 'rte' ? { path: 'C:/Demo/Station.rte', paths: ['C:/Demo/Station.rte'] } : payload?.filter === 'json'
        ? payload?.title?.toLowerCase().includes('shell')
          ? { path: 'C:\\Data\\Kanizu\\station_shell.json', paths: ['C:\\Data\\Kanizu\\station_shell.json'] }
          : { path: 'C:\\Data\\Kanizu\\vertical_circulation.json', paths: ['C:\\Data\\Kanizu\\vertical_circulation.json'] }
        : { paths: ['C:\\Data\\GIS\\concourse_units.gpkg'] },
    'verticalImport.inspect': () => ({
      stationName: 'Demo Station',
      schemaVersion: 1,
      originLon: 139.7671,
      originLat: 35.6812,
      originTpMeters: 3.5,
      levels: [
        { kanizuLevelId: 'b1f', kanizuLevelName: 'B1F', buildingKey: 'main', ordinal: -1, kanizuElevationMeters: -5.0, matchedLevelId: 30, matchedLevelName: 'B1', matchedElevationMeters: -5.0, matchKind: 'NormalizedName', elevationDeltaMeters: 0 },
        { kanizuLevelId: '1f', kanizuLevelName: '1F', buildingKey: 'main', ordinal: 0, kanizuElevationMeters: 0.0, matchedLevelId: 31, matchedLevelName: '1F', matchedElevationMeters: 0.0, matchKind: 'NormalizedName', elevationDeltaMeters: 0 },
        { kanizuLevelId: '2f', kanizuLevelName: '2F', buildingKey: 'main', ordinal: 1, kanizuElevationMeters: 6.0, matchedLevelId: 32, matchedLevelName: '2F', matchedElevationMeters: 6.0, matchKind: 'NormalizedName', elevationDeltaMeters: 0 }
      ],
      modelLevels: gisOptions.levels,
      stairTypes: [
        { id: 801, name: 'KNZ_Stair_Monolithic', familyName: 'Cast-In-Place Stair', isStarterKit: true },
        { id: 802, name: 'Monolithic Stair', familyName: 'Cast-In-Place Stair', isStarterKit: false }
      ],
      circulationFamilies: [
        { id: 811, name: 'KNZ_CIRC_Escalator', familyName: 'KNZ_CIRC_Escalator', isStarterKit: true },
        { id: 812, name: 'KNZ_CIRC_MovingWalkway', familyName: 'KNZ_CIRC_MovingWalkway', isStarterKit: true },
        { id: 813, name: 'KNZ_CIRC_Elevator', familyName: 'KNZ_CIRC_Elevator', isStarterKit: true }
      ],
      defaultStairTypeId: 801,
      flightCount: 4,
      stairCount: 2,
      escalatorCount: 1,
      movingWalkwayCount: 1,
      elevatorCount: 1,
      voidCount: 2,
      hasExistingLinkFile: false,
      existingLinkFilePath: undefined,
      warnings: []
    }),
    'verticalImport.preview': () => ({
      stationName: 'Demo Station',
      totalItems: 5,
      createCount: 7,
      updateCount: 0,
      skipCount: 0,
      nativeStairCount: 1,
      fallbackStairCount: 1,
      escalatorCount: 1,
      movingWalkwayCount: 1,
      elevatorCount: 1,
      voidCount: 2,
      unmatchedLevelCount: 0,
      levelMappings: [
        { kanizuLevelId: 'b1f', kanizuLevelName: 'B1F', buildingKey: 'main', ordinal: -1, kanizuElevationMeters: -5.0, matchedLevelId: 30, matchedLevelName: 'B1', matchedElevationMeters: -5.0, matchKind: 'NormalizedName', elevationDeltaMeters: 0 },
        { kanizuLevelId: '1f', kanizuLevelName: '1F', buildingKey: 'main', ordinal: 0, kanizuElevationMeters: 0.0, matchedLevelId: 31, matchedLevelName: '1F', matchedElevationMeters: 0.0, matchKind: 'NormalizedName', elevationDeltaMeters: 0 }
      ],
      items: [
        { id: 'flight:stairs:b1f:st1:to:1f', name: 'Central Stair', kind: 'stairs', shape: 'straight', buildMode: 'NativeStraightRuns', action: 'Create', baseLevelName: 'B1', topLevelName: '1F', riseMeters: 5.0, widthMeters: 2.4, lengthMeters: 8.5, runCount: 1, landingCount: 0, desiredRisers: 28, direction: '', familyOrTypeName: 'KNZ_Stair_Monolithic', gisId: 'st-001', warningKeys: [], warnings: [] },
        { id: 'flight:stairs:1f:st2:to:2f', name: 'North Stair', kind: 'stairs', shape: 'u_turn', buildMode: 'FallbackSteppedDirectShape', action: 'Create', baseLevelName: '1F', topLevelName: '2F', riseMeters: 6.0, widthMeters: 3.2, lengthMeters: 5.2, runCount: 2, landingCount: 1, desiredRisers: 34, direction: '', familyOrTypeName: 'KNZ_Stair_Monolithic', gisId: 'st-002', warningKeys: ['verticalImport.warn.stairTightGeometryFallback'], warnings: ['Tight geometry fallback'] },
        { id: 'flight:escalator:b1f:esc1:to:1f', name: 'Up Escalator', kind: 'escalator', shape: 'straight', buildMode: 'FamilyInstance', action: 'Create', baseLevelName: 'B1', topLevelName: '1F', riseMeters: 5.0, widthMeters: 1.2, lengthMeters: 9.8, runCount: 1, landingCount: 0, desiredRisers: 0, direction: 'up', familyOrTypeName: 'KNZ_CIRC_Escalator', gisId: 'esc-001', warningKeys: [], warnings: [] },
        { id: 'flight:movingwalkway:1f:mw1', name: 'Concourse Walkway', kind: 'movingwalkway', shape: 'straight', buildMode: 'FamilyInstance', action: 'Create', baseLevelName: '1F', topLevelName: '1F', riseMeters: 0.0, widthMeters: 1.4, lengthMeters: 22.0, runCount: 1, landingCount: 0, desiredRisers: 0, direction: 'both', familyOrTypeName: 'KNZ_CIRC_MovingWalkway', gisId: 'mw-001', warningKeys: [], warnings: [] },
        { id: 'shaft:ev1', name: 'Central Elevator', kind: 'elevator', shape: 'shaft', buildMode: 'FamilyInstance', action: 'Create', baseLevelName: 'B1', topLevelName: '2F', riseMeters: 11.0, widthMeters: 2.2, lengthMeters: 2.2, runCount: 0, landingCount: 0, desiredRisers: 0, direction: '', familyOrTypeName: 'KNZ_CIRC_Elevator', gisId: 'ev-001', warningKeys: [], warnings: [] }
      ],
      voids: [
        { id: 'void:1f:st1', reason: 'flight_upper', levelName: '1F', areaSquareMeters: 20.4, action: 'Create', sourceFlightId: 'flight:stairs:b1f:st1:to:1f', sourceShaftId: undefined, warningKeys: [], warnings: [] },
        { id: 'void:1f:ev1', reason: 'elevator_shaft', levelName: '1F', areaSquareMeters: 4.84, action: 'Create', sourceFlightId: undefined, sourceShaftId: 'shaft:ev1', warningKeys: [], warnings: [] }
      ],
      warnings: [
        { code: 'VI-ST-005', localizationKey: 'verticalImport.warn.stairTightGeometryFallback', itemId: 'flight:stairs:1f:st2:to:2f', severity: 'Warning', message: 'Tight stair geometry fell back to stepped DirectShape.' }
      ]
    }),
    'verticalImport.apply': () => ({
      created: 7,
      updated: 0,
      skipped: 0,
      failed: 0,
      stairsCreated: 2,
      escalatorsCreated: 1,
      movingWalkwaysCreated: 1,
      elevatorsCreated: 1,
      voidsCreated: 2,
      linkFilePath: 'C:\\Data\\Kanizu\\vertical_circulation.vertical-import.json',
      results: [
        { id: 'flight:stairs:b1f:st1:to:1f', kind: 'stairs', action: 'Create', status: 'Created', elementId: 9001, uniqueId: 'u-st-1', buildMode: 'NativeStraightRuns', message: '' },
        { id: 'flight:stairs:1f:st2:to:2f', kind: 'stairs', action: 'Create', status: 'Created', elementId: 9002, uniqueId: 'u-st-2', buildMode: 'FallbackSteppedDirectShape', message: '' },
        { id: 'flight:escalator:b1f:esc1:to:1f', kind: 'escalator', action: 'Create', status: 'Created', elementId: 9003, uniqueId: 'u-esc-1', buildMode: 'FamilyInstance', message: '' },
        { id: 'flight:movingwalkway:1f:mw1', kind: 'movingwalkway', action: 'Create', status: 'Created', elementId: 9004, uniqueId: 'u-mw-1', buildMode: 'FamilyInstance', message: '' },
        { id: 'shaft:ev1', kind: 'elevator', action: 'Create', status: 'Created', elementId: 9005, uniqueId: 'u-ev-1', buildMode: 'FamilyInstance', message: '' },
        { id: 'void:1f:st1', kind: 'void', action: 'Create', status: 'Created', elementId: 9006, uniqueId: 'u-void-1', buildMode: 'Opening', message: '' },
        { id: 'void:1f:ev1', kind: 'void', action: 'Create', status: 'Created', elementId: 9007, uniqueId: 'u-void-2', buildMode: 'Opening', message: '' }
      ],
      warnings: []
    }),
    'shellImport.inspect': () => ({
      stationName: 'Demo Station',
      schemaVersion: 1,
      originLon: 139.7671,
      originLat: 35.6812,
      originTpMeters: 3.5,
      levels: [
        { kanizuLevelId: 'b1f', kanizuLevelName: 'B1F', buildingKey: 'main', ordinal: -1, kanizuElevationMeters: -5.0, matchedLevelId: 30, matchedLevelName: 'B1', matchedElevationMeters: -5.0, matchKind: 'NormalizedName', elevationDeltaMeters: 0 },
        { kanizuLevelId: '1f', kanizuLevelName: '1F', buildingKey: 'main', ordinal: 0, kanizuElevationMeters: 0.0, matchedLevelId: 31, matchedLevelName: '1F', matchedElevationMeters: 0.0, matchKind: 'NormalizedName', elevationDeltaMeters: 0 }
      ],
      modelLevels: gisOptions.levels,
      wallTypes: [
        { id: 901, name: 'KNZ_Wall_Perimeter_250', familyName: 'Basic Wall', thicknessMeters: 0.25, isStarterKit: true },
        { id: 902, name: 'KNZ_Wall_Partition_150', familyName: 'Basic Wall', thicknessMeters: 0.15, isStarterKit: true },
        { id: 903, name: 'KNZ_Wall_GlassGuard_1100', familyName: 'Basic Wall', thicknessMeters: 0.06, isStarterKit: true },
        { id: 904, name: 'Generic - 200mm', familyName: 'Basic Wall', thicknessMeters: 0.2, isStarterKit: false }
      ],
      openingFamilies: [
        { id: 911, name: 'KNZ_OPEN_DoorSwing', familyName: 'KNZ_OPEN_DoorSwing', isStarterKit: true },
        { id: 912, name: 'KNZ_OPEN_DoorAuto', familyName: 'KNZ_OPEN_DoorAuto', isStarterKit: true },
        { id: 913, name: 'KNZ_OPEN_Opening', familyName: 'KNZ_OPEN_Opening', isStarterKit: true }
      ],
      ticketGateFamilies: [
        { id: 921, name: '5-Lane', familyName: 'KNZ_FIX_TicketGateBank', isStarterKit: true }
      ],
      defaultPerimeterWallTypeId: 901,
      defaultPartitionWallTypeId: 902,
      defaultGuardWallTypeId: 903,
      wallCount: 3,
      perimeterWallCount: 1,
      partitionWallCount: 1,
      guardWallCount: 1,
      openingCount: 2,
      hostedOpeningCount: 1,
      unhostedOpeningCount: 1,
      ticketGateCount: 1,
      hasExistingLinkFile: false,
      existingLinkFilePath: undefined,
      warnings: []
    }),
    'shellImport.preview': () => ({
      stationName: 'Demo Station',
      totalItems: 6,
      createCount: 5,
      updateCount: 0,
      skipCount: 1,
      wallCount: 3,
      perimeterWallCount: 1,
      partitionWallCount: 1,
      guardWallCount: 1,
      hostedOpeningCount: 1,
      unhostedOpeningCount: 1,
      ticketGateCount: 1,
      directShapeFallbackGateCount: 0,
      unmatchedLevelCount: 0,
      levelMappings: [
        { kanizuLevelId: 'b1f', kanizuLevelName: 'B1F', buildingKey: 'main', ordinal: -1, kanizuElevationMeters: -5.0, matchedLevelId: 30, matchedLevelName: 'B1', matchedElevationMeters: -5.0, matchKind: 'NormalizedName', elevationDeltaMeters: 0 },
        { kanizuLevelId: '1f', kanizuLevelName: '1F', buildingKey: 'main', ordinal: 0, kanizuElevationMeters: 0.0, matchedLevelId: 31, matchedLevelName: '1F', matchedElevationMeters: 0.0, matchKind: 'NormalizedName', elevationDeltaMeters: 0 }
      ],
      walls: [
        { id: 'wall:1f:w1', wallClass: 'perimeter', buildMode: 'NativeBasicWall', action: 'Create', levelName: '1F', lengthMeters: 18.5, thicknessMeters: 0.25, heightMeters: 4.0, wallTypeName: 'KNZ_Wall_Perimeter_250', hostedOpeningCount: 1, gisId: 'wall:1f:w1', warningKeys: [], warnings: [] },
        { id: 'wall:1f:w2', wallClass: 'partition', buildMode: 'NativeBasicWall', action: 'Create', levelName: '1F', lengthMeters: 9.2, thicknessMeters: 0.15, heightMeters: 3.6, wallTypeName: 'KNZ_Wall_Partition_150', hostedOpeningCount: 0, gisId: 'wall:1f:w2', warningKeys: [], warnings: [] },
        { id: 'wall:1f:w3', wallClass: 'guard', buildMode: 'NativeBasicWall', action: 'Create', levelName: '1F', lengthMeters: 6.4, thicknessMeters: 0.06, heightMeters: 1.1, wallTypeName: 'KNZ_Wall_GlassGuard_1100', hostedOpeningCount: 0, gisId: 'wall:1f:w3', warningKeys: [], warnings: [] }
      ],
      openings: [
        { id: 'open:1f:d1', name: 'Main Entrance', doorKind: 'auto', category: 'pedestrian.principal', buildMode: 'HostedDoorFamily', action: 'Create', levelName: '1F', hostWallId: 'wall:1f:w1', widthMeters: 2.4, heightMeters: 2.4, sillHeightMeters: 0.0, wasWidthClamped: false, familyName: 'KNZ_OPEN_DoorAuto', gisId: 'op-001', gisDoor: 'automatic', gisOpeningCategory: 'pedestrian.principal', warningKeys: [], warnings: [] },
        { id: 'open:1f:tg1', name: 'Central Fareline', doorKind: 'transit_gate', category: 'pedestrian.transit', buildMode: 'UnhostedOpening', action: 'SkipUnhosted', levelName: '1F', hostWallId: undefined, widthMeters: 5.2, heightMeters: 2.4, sillHeightMeters: 0.0, wasWidthClamped: false, familyName: 'KNZ_OPEN_Opening', gisId: 'op-002', gisDoor: 'open', gisOpeningCategory: 'pedestrian.transit', warningKeys: ['shellImport.warn.openingUnhosted'], warnings: ['Opening has no host wall and will be skipped as an unhosted opening.'] }
      ],
      ticketGates: [
        { id: 'tg:1f:central', name: 'Central Gates', buildMode: 'FamilyInstance', action: 'Create', levelName: '1F', widthMeters: 5.04, depthMeters: 1.6, heightMeters: 1.02, laneCount: 5, familyName: 'KNZ_FIX_TicketGateBank', familyTypeName: '5-Lane', gisId: 'tg-001', warningKeys: [], warnings: [] }
      ],
      warnings: [
        { code: 'SH-OP-001', localizationKey: 'shellImport.warn.openingUnhosted', itemId: 'open:1f:tg1', severity: 'Info', message: 'Opening has no host wall and will be skipped as an unhosted opening.' }
      ]
    }),
    'shellImport.apply': () => ({
      created: 5,
      updated: 0,
      skipped: 1,
      failed: 0,
      wallsCreated: 3,
      openingsCreated: 1,
      ticketGatesCreated: 1,
      linkFilePath: 'C:\\Data\\Kanizu\\station_shell.shell-import.json',
      results: [
        { id: 'wall:1f:w1', kind: 'wall', action: 'Create', status: 'Created', elementId: 9101, uniqueId: 'u-w-1', buildMode: 'NativeBasicWall', message: '' },
        { id: 'wall:1f:w2', kind: 'wall', action: 'Create', status: 'Created', elementId: 9102, uniqueId: 'u-w-2', buildMode: 'NativeBasicWall', message: '' },
        { id: 'wall:1f:w3', kind: 'wall', action: 'Create', status: 'Created', elementId: 9103, uniqueId: 'u-w-3', buildMode: 'NativeBasicWall', message: '' },
        { id: 'open:1f:d1', kind: 'opening', action: 'Create', status: 'Created', elementId: 9104, uniqueId: 'u-op-1', buildMode: 'HostedDoorFamily', message: '' },
        { id: 'open:1f:tg1', kind: 'opening', action: 'SkipUnhosted', status: 'Skipped', elementId: undefined, uniqueId: '', buildMode: 'UnhostedOpening', message: 'SkipUnhosted' },
        { id: 'tg:1f:central', kind: 'ticket_gate', action: 'Create', status: 'Created', elementId: 9105, uniqueId: 'u-tg-1', buildMode: 'FamilyInstance', message: '' }
      ],
      warnings: []
    }),
    'window.minimize': {},
    'window.maximize': {},
    'window.resize': {},
    'window.close': {}
  }
}

/** Long-running jobs: the method replies `{ jobId }`, then progress and the result arrive as events. */
const mockMutation = { documentId: 'mock-doc-tokyo-station', previousRevision: 1, newRevision: 2, entryId: 'mock-link', affectedCount: 1, undoable: true }
export const jobResults: Record<string, unknown> = {
  'plateau.context.reload': { ...mockMutation, action: 'reload', linkStatus: 'loaded', summary: 'Reloaded linked DXF.' },
  'plateau.context.unload': { ...mockMutation, action: 'unload', undoable: false, linkStatus: 'unloaded', summary: 'Unloaded linked Revit model. Cannot be undone.' },
  'plateau.context.remove': { ...mockMutation, action: 'remove', summary: 'Removed linked DXF.' },
  'newProject.generateStarterKit': { templatePath: 'C:/Demo/New.rte', templateFileName: 'New.rte', outputDirectory: 'C:/Demo', familyCount: 12 },
  'bootstrapSync.create.run': {
    succeeded: true, stationId: 'demo', stationName: 'Demo Station', documentTitle: 'Demo', savedRvtPath: 'C:/Demo/demo.rvt',
    dxfOutputDirectory: 'C:/Demo/dxf-ref', projectEpsg: 6677, levelsCreated: 1, levelsReused: 0, floorPlanViewsCreated: 1,
    dxfLinksCreated: 1, dxfLinksReloaded: 0, contextBuildingsExtruded: 0, contextBuildingsReplaced: false, shellElementsCreated: 3,
    shellElementsUpdated: 0, verticalElementsCreated: 0, verticalElementsUpdated: 0, legacyFilesForCleanup: [], steps: [], warnings: []
  },
  'newProject.run': {
    documentTitle: 'Demo', createdFromTemplate: true, savedRvtPath: 'C:/Demo/demo.rvt', openedInRevit: true,
    modelId: 'demo', modelRole: 'authoring', kitVersion: '1.0.0', gisStandardVersion: 3, postInitReady: true,
    postInitReadinessFailures: [], staleIdentityCleared: false, worksharingEnabled: false, levels: [], createdWorksets: [], createdViews: [], warnings: []
  },
  'plateau.onlineCatalog': {
    areaCount: 2,
    datasetCount: 2,
    dracoAvailable: true,
    dracoMessage: '',
    areas: [
      { aliases: ['Shinjuku', '新宿'], city: '新宿区', code: '13104', codeLabel: '13104', displayLabel: '東京都 新宿区 (Shinjuku)', hasBuildings: true, label: '新宿区', latitude: 35.6938, longitude: 139.7034, prefecture: '東京都', searchTokens: 'shinjuku 新宿 13104', ward: '新宿区' },
      { aliases: ['Chiyoda', '千代田'], city: '千代田区', code: '13101', codeLabel: '13101', displayLabel: '東京都 千代田区 (Chiyoda)', hasBuildings: true, label: '千代田区', latitude: 35.694, longitude: 139.7536, prefecture: '東京都', searchTokens: 'chiyoda 千代田 13101', ward: '千代田区' }
    ]
  },
  'plateau.scanFolder': {
    tiles: [
      { id: '53394611', featureCount: 812, lod: 2, fileSize: 18_400_000, themes: ['bldg', 'dem', 'tran'], unthemedFiles: false, geometry: { type: 'Polygon', coordinates: [[[139.6875, 35.6833], [139.7, 35.6833], [139.7, 35.69163], [139.6875, 35.69163], [139.6875, 35.6833]]] } },
      { id: '53394612', featureCount: 784, lod: 2, fileSize: 17_100_000, themes: ['bldg', 'tran'], unthemedFiles: false, geometry: { type: 'Polygon', coordinates: [[[139.7, 35.6833], [139.71249999999998, 35.6833], [139.71249999999998, 35.69163], [139.7, 35.69163], [139.7, 35.6833]]] } }
    ]
  },
  'plateau.importTiles': { tilesImported: 2, importedElements: 1596, groups: 2, mode: 'solids', warnings: [] },
  'plateau.exportContext.prepare': {
    crs: 'JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)',
    featureCount: 1_596,
    perLayerCounts: { PLATEAU_BLDG: 1_402, PLATEAU_TRAN: 118, GSI_SIDEWALKS: 46, GSI_RAILWAYS: 12, GSI_WATER: 18 },
    warnings: []
  },
  'plateau.exportContext': { crs: 'EPSG:6677', exportedElements: 1_596, exportedFeatures: 1_596, filePaths: [], files: 10, summary: 'Shapefile and DXF for 2 tiles', warnings: [] },
  'tiles3d.export': { crs: 'EPSG:6677', exportedElements: 4_809, files: 38, summary: 'tileset.json and 37 b3dm tiles', tilesetPath: 'C:\\Exports\\Tower\\tileset.json', triangleCount: 1_284_330, warnings: [] },
  'citygml.export': { crs: 'EPSG:6677', exportedElements: 1_206, exportPath: 'C:\\Exports\\Tower\\tower.gml', featureCount: 1_206, files: 1, summary: 'CityGML 2.0, 1 file', warnings: [] },
  'cesium.export.run': {
    gisArtifacts: ['floorplan.gpkg'],
    manifestPath: 'C:\\Exports\\Tower-cesium\\cesium-package.json',
    packageRoot: 'C:\\Exports\\Tower-cesium',
    pushed: false,
    pushMessage: 'The viewer did not answer; the package is in the folder.',
    summary: '3D Tiles and floor plan written to C:\\Exports\\Tower-cesium',
    tilesetPath: 'C:\\Exports\\Tower-cesium\\tiles\\tileset.json',
    warnings: []
  },
  'cesium.push': { message: 'Sent to the Cesium viewer.', pushed: true },
  'station.send.run': {
    versionFolder: '\\\\share\\JRTokyoSta\\revit\\tokyo-station-8d7f3c1e\\20261116T013000Z-0dd17673',
    hasPrevious: true,
    changesCounted: true,
    rulesDiffer: false,
    elementsAdded: 3,
    elementsRemoved: 1,
    elementsEdited: 8,
    elementsChanged: 12,
    layers: [
      { layer: 'detail', added: 4, removed: 0, edited: 2 },
      { layer: 'unit', added: 3, removed: 1, edited: 7 }
    ],
    seconds: 4.2,
    warnings: []
  },
  'handover.check.run': {
    current: true,
    diagnostics: [],
    documentId: 'mock-doc-tokyo-station',
    documentVersionGuid: '11111111-2222-3333-4444-555555555555',
    generatedAtUtc: '2026-12-16T09:30:00Z',
    numberOfSaves: 42,
    receiptHtmlPath: 'C:\\Projects\\Sample Station\\handover\\sample-station.handover-receipt.html',
    receiptJsonPath: 'C:\\Projects\\Sample Station\\handover\\sample-station.handover-receipt.json',
    revision: 1,
    rules: [
      { count: 2, ruleId: 'KZ-HO-003', severity: 'warning', status: 'warn', summary: 'Two families exceed the per-instance triangle budget.', waived: false },
      { count: 0, ruleId: 'KZ-HO-001', severity: 'error', status: 'pass', summary: '2D GeoPackage scratch export wrote every GIS_ view.', waived: false },
      { count: 0, ruleId: 'KZ-HO-002', severity: 'error', status: 'pass', summary: '3D Tiles scratch export wrote the model and its links.', waived: false }
    ],
    scorePercent: 92,
    verdict: 'pass',
    waiverIssueCount: 0
  },
  'gis.export': {
    outputs: [{ dxfPath: 'C:\\Exports\\DXF\\concourse_units.dxf' }],
    summary: '1 file, 412 features, 4 layers',
    warnings: []
  }
}
