"""Synthetic regression tests for docs/revit-template-guide.md generation and Revit 2027 CI coverage."""

from __future__ import annotations

import hashlib
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
TOOLS_DIR = REPO_ROOT / "tools"
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import generate_revit_template_guide as gen  # noqa: E402


def _copy_standards_tree(dst_root: Path) -> Path:
    shutil.copytree(REPO_ROOT / "standards", dst_root / "standards")
    (dst_root / "docs").mkdir(parents=True, exist_ok=True)
    return dst_root


def _write_json(path: Path, payload: dict) -> None:
    path.write_text(json.dumps(payload, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")


class TemplateGuideDeterminismTests(unittest.TestCase):
    def test_live_generation_is_byte_deterministic_and_lf_only(self) -> None:
        specs_a = gen.load_specs(REPO_ROOT)
        specs_b = gen.load_specs(REPO_ROOT)

        first = gen.render_guide(specs_a)
        second = gen.render_guide(specs_b)

        self.assertEqual(first, second)
        self.assertEqual(
            hashlib.sha256(first.encode("utf-8")).hexdigest(),
            hashlib.sha256(second.encode("utf-8")).hexdigest(),
        )
        self.assertNotIn("\r", first)
        self.assertTrue(first.endswith("\n"))
        self.assertFalse(first.endswith("\n\n"))

    def test_synthetic_write_is_deterministic_across_repeated_runs(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = _copy_standards_tree(Path(tmp))
            out_a = root / "docs" / "a.md"
            out_b = root / "docs" / "b.md"

            with redirect_stdout(io.StringIO()):
                rc_a = gen.main(["--repo-root", str(root), "--output", str(out_a)])
                rc_b = gen.main(["--repo-root", str(root), "--output", str(out_b)])

            self.assertEqual(rc_a, 0)
            self.assertEqual(rc_b, 0)
            bytes_a = out_a.read_bytes()
            bytes_b = out_b.read_bytes()
            self.assertEqual(bytes_a, bytes_b)
            self.assertNotIn(b"\r\n", bytes_a)
            self.assertFalse(bytes_a.startswith(b"\xef\xbb\xbf"))


class TemplateGuideStaleDetectionTests(unittest.TestCase):
    def test_committed_guide_passes_check_gate(self) -> None:
        stdout = io.StringIO()
        stderr = io.StringIO()
        with redirect_stdout(stdout), redirect_stderr(stderr):
            rc = gen.main(["--repo-root", str(REPO_ROOT), "--check"])
        self.assertEqual(rc, 0, msg=stderr.getvalue())
        self.assertIn("OK:", stdout.getvalue())

    def test_check_gate_detects_missing_file(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = _copy_standards_tree(Path(tmp))
            missing = root / "docs" / "revit-template-guide.md"
            stderr = io.StringIO()
            with redirect_stderr(stderr):
                rc = gen.main(["--repo-root", str(root), "--output", str(missing), "--check"])
            self.assertEqual(rc, 1)
            self.assertIn("missing", stderr.getvalue().lower())
            self.assertIn(gen.REGEN_COMMAND, stderr.getvalue())

    def test_stdout_mode_matches_committed_guide(self) -> None:
        stdout = io.StringIO()
        stderr = io.StringIO()
        with redirect_stdout(stdout), redirect_stderr(stderr):
            rc = gen.main(["--repo-root", str(REPO_ROOT), "--stdout"])
        self.assertEqual(rc, 0, msg=stderr.getvalue())
        committed = gen.normalize_newlines((REPO_ROOT / "docs" / "revit-template-guide.md").read_text(encoding="utf-8"))
        self.assertEqual(stdout.getvalue(), committed)

    def test_check_gate_detects_hand_edited_stale_guide(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = _copy_standards_tree(Path(tmp))
            guide = root / "docs" / "revit-template-guide.md"
            with redirect_stdout(io.StringIO()):
                self.assertEqual(gen.main(["--repo-root", str(root), "--output", str(guide)]), 0)

            original = guide.read_text(encoding="utf-8")
            drifted = original.replace("`v1.0.0`", "`v0.9.9`", 1)
            self.assertNotEqual(original, drifted)
            guide.write_text(drifted, encoding="utf-8", newline="\n")

            stderr = io.StringIO()
            with redirect_stderr(stderr):
                rc = gen.main(["--repo-root", str(root), "--output", str(guide), "--check"])
            self.assertEqual(rc, 1)
            self.assertIn("STALE:", stderr.getvalue())
            self.assertIn("v0.9.9", stderr.getvalue())
            self.assertIn(gen.REGEN_COMMAND, stderr.getvalue())

    def test_check_gate_detects_spec_mutation_without_regeneration(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = _copy_standards_tree(Path(tmp))
            guide = root / "docs" / "revit-template-guide.md"
            with redirect_stdout(io.StringIO()):
                self.assertEqual(gen.main(["--repo-root", str(root), "--output", str(guide)]), 0)

            kit_path = root / "standards" / "starter-kit" / "kit.json"
            kit = json.loads(kit_path.read_text(encoding="utf-8"))
            kit["budgets"]["maxRfaFileSizeKb"] = 768
            _write_json(kit_path, kit)

            stderr = io.StringIO()
            with redirect_stderr(stderr):
                rc = gen.main(["--repo-root", str(root), "--output", str(guide), "--check"])
            self.assertEqual(rc, 1)
            self.assertIn("768 KB", stderr.getvalue())

            # Regenerating brings the guide back into parity.
            with redirect_stdout(io.StringIO()):
                self.assertEqual(gen.main(["--repo-root", str(root), "--output", str(guide)]), 0)
                self.assertEqual(gen.main(["--repo-root", str(root), "--output", str(guide), "--check"]), 0)

    def test_check_gate_accepts_crlf_checkout_on_windows(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = _copy_standards_tree(Path(tmp))
            guide = root / "docs" / "revit-template-guide.md"
            with redirect_stdout(io.StringIO()):
                self.assertEqual(gen.main(["--repo-root", str(root), "--output", str(guide)]), 0)

            lf_text = guide.read_text(encoding="utf-8")
            guide.write_bytes(lf_text.replace("\n", "\r\n").encode("utf-8"))

            stdout = io.StringIO()
            with redirect_stdout(stdout):
                rc = gen.main(["--repo-root", str(root), "--output", str(guide), "--check"])
            self.assertEqual(rc, 0)
            self.assertIn("OK:", stdout.getvalue())


class TemplateGuideSemanticParityTests(unittest.TestCase):
    def test_live_guide_covers_every_v3_spec_entity(self) -> None:
        specs = gen.load_specs(REPO_ROOT)
        rendered = gen.render_guide(specs)

        # Standard and kit metadata
        self.assertIn(f"`v{specs.kit['kitVersion']}`", rendered)
        self.assertIn(f"`v{specs.kit['gisStandardVersion']}`", rendered)
        self.assertIn(f"`{specs.rte['templateName']}.rte`", rendered)
        for year in specs.kit["supportedRevitVersions"]:
            self.assertIn(f"Revit {year}", rendered)

        # All 19 frozen shared parameters and GUIDs
        self.assertEqual(len(specs.shared_parameters), 19)
        for param in specs.shared_parameters:
            self.assertIn(f"`{param.name}`", rendered)
            self.assertIn(f"`{param.guid}`", rendered)

        # All closed pick-list domains from opening-types.json
        for domain_key in ("gis_door", "gis_access_con", "gis_opening_category", "gis_fixture_type", "gis_model_role"):
            self.assertIn(f"`{domain_key}`", rendered)
            for token in specs.opening_types[domain_key]:
                self.assertIn(f"`{token}`", rendered)

        # All 8 GIS_* 2D materials, 21 floor types, and 11 3D materials
        self.assertEqual(len(specs.floor_types["materials"]), 8)
        for mat in specs.floor_types["materials"]:
            self.assertIn(f"`{mat['name']}`", rendered)
            self.assertIn(f"`{mat['fill']}`", rendered)

        self.assertEqual(len(specs.floor_types["floor_types"]), 21)
        for ft in specs.floor_types["floor_types"]:
            self.assertIn(f"`{ft['name']}`", rendered)
            self.assertIn(f"`{ft['gis_category']}`", rendered)

        self.assertEqual(len(specs.materials_3d["materials"]), 11)
        for mat3d in specs.materials_3d["materials"]:
            self.assertIn(f"`{mat3d['name']}`", rendered)
            self.assertIn(f"`{mat3d['hex']}`", rendered)

        # All 16 Starter Kit families and budgets
        self.assertEqual(len(specs.starter_families), 16)
        for _, fam_spec in specs.starter_families:
            self.assertIn(f"`{fam_spec['familyName']}`", rendered)
            self.assertIn(f"`{fam_spec['category']}`", rendered)
            self.assertIn(str(fam_spec["triangleBudget"]["mediumFineMax"]), rendered)

        # All approved family names in standards/families.json
        for kind_entry in specs.families_registry["kinds"]:
            self.assertIn(f"`{kind_entry['kind']}`", rendered)
            for fam_name in kind_entry["families"]:
                self.assertIn(f"`{fam_name}`", rendered)

        # All 9 QA schedules, 5 view templates, 9 QA filters, 4 line styles, 3 system families
        self.assertEqual(len(specs.rte["schedules"]), 9)
        for sched in specs.rte["schedules"]:
            self.assertIn(f"`{sched['name']}`", rendered)

        self.assertEqual(len(specs.rte["viewTemplates"]), 5)
        for vt in specs.rte["viewTemplates"]:
            self.assertIn(f"`{vt['name']}`", rendered)

        self.assertEqual(len(specs.rte["qaViewFilters"]), 9)
        for qa_filter in specs.rte["qaViewFilters"]:
            self.assertIn(f"`{qa_filter['name']}`", rendered)

        self.assertEqual(len(specs.rte["lineStyles"]), 4)
        for line_style in specs.rte["lineStyles"]:
            self.assertIn(f"`{line_style['name']}`", rendered)

        self.assertEqual(len(specs.rte["systemFamilies"]), 3)
        for sys_fam in specs.rte["systemFamilies"]:
            self.assertIn(f"`{sys_fam['id']}`", rendered)
            self.assertIn(f"`{sys_fam['typeName']}`", rendered)

        # New ribbon panels and Prepare template boundaries
        for expected_phrase in (
            "**Kanizu Revit**",
            "**New project**",
            "**Generate Starter Kit...**",
            "**Check**",
            "**Prepare template**",
            "**Set up model**",
            "Kanizu GIS: Prepare template",
            "GIS Export",
            "OST_Levels",
        ):
            self.assertIn(expected_phrase, rendered)

    def test_synthetic_spec_changes_flow_dynamically_into_output(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = _copy_standards_tree(Path(tmp))
            kit_dir = root / "standards" / "starter-kit"

            # Add a synthetic optional family and synthetic QA schedule + custom budget.
            synth_family = {
                "schema": "kanizu.starter-kit.family",
                "schemaVersion": 1,
                "id": "KNZ_SYNTH_Bench",
                "familyName": "KNZ_SYNTH_Bench",
                "displayNameEn": "Synthetic Bench",
                "displayNameJa": "合成ベンチ",
                "group": "fixtures",
                "category": "OST_Furniture",
                "seedKind": "procedural",
                "isPolygonal": True,
                "subcategories": ["K_Footprint", "K_Body"],
                "sharedParameters": [
                    {"name": "gis_category", "binding": "type", "required": True, "defaultValue": "fixture"},
                    {"name": "gis_fixture_type", "binding": "type", "required": True, "defaultValue": "furniture"},
                ],
                "triangleBudget": {"coarseMax": 12, "mediumFineMax": 144},
            }
            _write_json(kit_dir / "families" / "KNZ_SYNTH_Bench.family.json", synth_family)

            kit = json.loads((kit_dir / "kit.json").read_text(encoding="utf-8"))
            kit["kitVersion"] = "2.3.4"
            kit["budgets"]["maxRteFileSizeMb"] = 30
            kit["families"].append(
                {
                    "id": "KNZ_SYNTH_Bench",
                    "specPath": "families/KNZ_SYNTH_Bench.family.json",
                    "group": "fixtures",
                    "phase": "T7",
                    "optional": True,
                }
            )
            _write_json(kit_dir / "kit.json", kit)

            rte = json.loads((kit_dir / "rte.json").read_text(encoding="utf-8"))
            rte["schedules"].append(
                {
                    "id": "qa-schedule-synthetic-furniture",
                    "name": "Kanizu GIS - Synthetic Furniture",
                    "kind": "review",
                    "category": "OST_Furniture",
                    "emptyMeansPass": False,
                    "fields": ["gis_fixture_type", "name"],
                    "filters": [],
                }
            )
            _write_json(kit_dir / "rte.json", rte)

            rendered = gen.render_guide(gen.load_specs(root))
            self.assertIn("`v2.3.4`", rendered)
            self.assertIn("`30 MB`", rendered)
            self.assertIn("`KNZ_SYNTH_Bench`", rendered)
            self.assertIn("`Kanizu GIS - Synthetic Furniture`", rendered)
            self.assertIn("(10 total: 6 review and 4 exception)", rendered)
            self.assertIn("(17 families)", rendered)

    def test_spec_validation_rejects_inconsistent_synthetic_specs(self) -> None:
        # 1. Forbidden OST_Levels schedule
        with tempfile.TemporaryDirectory() as tmp:
            root = _copy_standards_tree(Path(tmp))
            rte_path = root / "standards" / "starter-kit" / "rte.json"
            rte = json.loads(rte_path.read_text(encoding="utf-8"))
            rte["schedules"].append(
                {
                    "id": "bad-levels",
                    "name": "Bad Levels",
                    "kind": "review",
                    "category": "OST_Levels",
                    "emptyMeansPass": False,
                    "fields": ["ordinal"],
                    "filters": [],
                }
            )
            _write_json(rte_path, rte)
            with self.assertRaisesRegex(gen.SpecValidationError, "OST_Levels"):
                gen.load_specs(root)

        # 2. Visibility-hiding QA filter (KZ-VIEW-004)
        with tempfile.TemporaryDirectory() as tmp:
            root = _copy_standards_tree(Path(tmp))
            rte_path = root / "standards" / "starter-kit" / "rte.json"
            rte = json.loads(rte_path.read_text(encoding="utf-8"))
            rte["qaViewFilters"][0]["visible"] = False
            _write_json(rte_path, rte)
            with self.assertRaisesRegex(gen.SpecValidationError, "visible=true"):
                gen.load_specs(root)

        # 3. Standard version mismatch between kit.json and rte.json
        with tempfile.TemporaryDirectory() as tmp:
            root = _copy_standards_tree(Path(tmp))
            kit_path = root / "standards" / "starter-kit" / "kit.json"
            kit = json.loads(kit_path.read_text(encoding="utf-8"))
            kit["gisStandardVersion"] = 99
            _write_json(kit_path, kit)
            with self.assertRaisesRegex(gen.SpecValidationError, "Mismatched GIS standard versions"):
                gen.load_specs(root)

        # 4. Shared parameter GUID drift between bindings JSON and SharedParameters.txt
        with tempfile.TemporaryDirectory() as tmp:
            root = _copy_standards_tree(Path(tmp))
            bindings_path = root / "standards" / "shared-parameter-bindings.json"
            bindings = json.loads(bindings_path.read_text(encoding="utf-8"))
            bindings["parameters"][0]["guid"] = "00000000-0000-0000-0000-000000000000"
            _write_json(bindings_path, bindings)
            with self.assertRaisesRegex(gen.SpecValidationError, "GUID mismatch"):
                gen.load_specs(root)

    def test_generated_guide_passes_technical_writing_style_hygiene(self) -> None:
        guide_text = (REPO_ROOT / "docs" / "revit-template-guide.md").read_text(encoding="utf-8")
        # No em dashes, en dashes, or curly quotes anywhere in the generated guide.
        for forbidden_char, label in (
            ("\u2014", "em dash"),
            ("\u2013", "en dash"),
            ("\u201c", "left double curly quote"),
            ("\u201d", "right double curly quote"),
            ("\u2018", "left single curly quote"),
            ("\u2019", "right single curly quote"),
        ):
            self.assertNotIn(forbidden_char, guide_text, msg=f"Found forbidden {label} in guide.")

        # Exactly one H1 heading.
        h1_lines = [line for line in guide_text.splitlines() if line.startswith("# ")]
        self.assertEqual(len(h1_lines), 1)


class Revit2027CiCoverageTests(unittest.TestCase):
    def test_addin_slnf_includes_starter_sync_and_contract_tests(self) -> None:
        slnf = json.loads((REPO_ROOT / "RevitGeoSuite.AddIn.slnf").read_text(encoding="utf-8"))
        projects = set(slnf["solution"]["projects"])

        required_projects = {
            r"src\RevitGeoSuite.FloorPlanExport.Core\RevitGeoSuite.FloorPlanExport.Core.csproj",
            r"src\RevitGeoSuite.FloorPlanExport\RevitGeoSuite.FloorPlanExport.csproj",
            r"src\RevitGeoSuite.Shell\RevitGeoSuite.Shell.csproj",
            r"tests\RevitGeoSuite.FloorPlanExport.Core.Tests\RevitGeoSuite.FloorPlanExport.Core.Tests.csproj",
            r"tests\RevitGeoSuite.SharedUI.Tests\RevitGeoSuite.SharedUI.Tests.csproj",
            r"tests\RevitGeoSuite.Core.Tests\RevitGeoSuite.Core.Tests.csproj",
            r"tests\RevitGeoSuite.Georeference.Tests\RevitGeoSuite.Georeference.Tests.csproj",
            r"tests\RevitGeoSuite.Validation.Tests\RevitGeoSuite.Validation.Tests.csproj",
            r"tests\RevitGeoSuite.Verticals.Tests\RevitGeoSuite.Verticals.Tests.csproj",
            r"tests\RevitUiTests\RevitGeoSuite.TestHost\RevitGeoSuite.TestHost.csproj",
            r"tests\RevitUiTests\RevitGeoSuite.TestHost.Loader\RevitGeoSuite.TestHost.Loader.csproj",
        }
        missing = required_projects - projects
        self.assertEqual(missing, set(), msg=f"RevitGeoSuite.AddIn.slnf is missing: {sorted(missing)}")

    def test_starter_and_sync_test_suites_are_not_excluded_from_revit2027(self) -> None:
        fpe_tests = REPO_ROOT / "tests" / "RevitGeoSuite.FloorPlanExport.Core.Tests"
        for folder_name in ("StarterKit", "Bootstrap", "Standards", "Handover"):
            folder = fpe_tests / folder_name
            cs_files = sorted(folder.rglob("*.cs"))
            self.assertGreater(len(cs_files), 0, msg=f"Expected test files in {folder}")
            for cs_file in cs_files:
                text = cs_file.read_text(encoding="utf-8-sig")
                self.assertIsNone(
                    re.search(r"^\s*#if\s+(?:REVIT2024|NETFRAMEWORK)\b", text, flags=re.MULTILINE),
                    msg=f"{cs_file} guards tests behind REVIT2024/NETFRAMEWORK and would skip Revit 2027.",
                )

    def test_ci_workflow_runs_revit2027_tests_and_template_guide_gate(self) -> None:
        ci_text = (REPO_ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")

        job_2024_start = ci_text.index("  build-and-test:\n")
        job_2027_start = ci_text.index("  build-and-test-revit2027:\n")
        job_2024_block = ci_text[job_2024_start:job_2027_start]
        job_2027_block = ci_text[job_2027_start:]

        self.assertIn(gen.TESTS_COMMAND, job_2024_block)
        self.assertIn(gen.CHECK_COMMAND, job_2024_block)

        self.assertIn(
            "dotnet test RevitGeoSuite.AddIn.slnf --no-build --configuration Release -p:RevitYear=2027",
            job_2027_block,
        )
        self.assertIn(gen.TESTS_COMMAND, job_2027_block)
        self.assertIn(gen.CHECK_COMMAND, job_2027_block)

    def test_cli_invocation_as_subprocess(self) -> None:
        env = dict(os.environ)
        proc = subprocess.run(
            [sys.executable, str(TOOLS_DIR / "generate_revit_template_guide.py"), "--check"],
            cwd=str(REPO_ROOT),
            capture_output=True,
            text=True,
            env=env,
            check=False,
        )
        self.assertEqual(proc.returncode, 0, msg=proc.stderr)
        self.assertIn("OK:", proc.stdout)


if __name__ == "__main__":
    unittest.main()
