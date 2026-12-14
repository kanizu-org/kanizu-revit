# -*- coding: utf-8 -*-
import json
import os
import shutil
import tempfile
import unittest

from helpers import load_standard

from kanizu_gis import drift


def entry(field, gdb, layer="unit", revit=u"", base=None, parameter=u"", binding=u"", conflict=False,
          unique_id=u"u-1", label=u"改札"):
    return {
        "revitKey": u"model|%s|0" % unique_id, "uniqueId": unique_id, "layer": layer, "field": field,
        "parameter": parameter, "guid": u"", "binding": binding, "label": label,
        "revit": revit, "gdb": gdb, "base": revit if base is None else base, "conflict": conflict,
    }


def text(rows, schema=drift.SCHEMA, version=drift.VERSION):
    return json.dumps({"schema": schema, "version": version, "model": u"abc", "appliedVersion": u"v/2",
                       "rows": rows})


class Model(object):
    """Parameter values by (unique id, parameter, binding); a missing key is a missing parameter."""

    def __init__(self, values):
        self.values = values

    def __call__(self, unique_id, parameter, binding):
        return self.values.get((unique_id, parameter, binding))


class ParseTests(unittest.TestCase):
    def test_reads_rows_and_takes_the_unique_id_from_the_key_when_missing(self):
        row = entry("name", u"北改札")
        del row["uniqueId"]

        parsed = drift.parse(text([row, entry("alt_name", None)]))

        self.assertEqual(parsed.model, u"abc")
        self.assertEqual(parsed.applied_version, u"v/2")
        self.assertEqual(parsed.rows[0].unique_id, u"u-1")
        self.assertEqual(parsed.rows[0].gdb, u"北改札")
        self.assertEqual(parsed.rows[1].gdb, u"")

    def test_refuses_another_schema_or_version(self):
        with self.assertRaises(ValueError):
            drift.parse(text([], schema="kanizu.link"))
        with self.assertRaises(ValueError):
            drift.parse(text([], version=2))
        with self.assertRaises(ValueError):
            drift.parse("not json")

    def test_fails_closed_on_malformed_drift_documents(self):
        malformed = [
            '[]',
            '{"schema":"kanizu.gis-drift","version":true,"rows":[]}',
            '{"schema":"kanizu.gis-drift","version":"1","rows":[]}',
            '{"schema":"kanizu.gis-drift","version":1.5,"rows":[]}',
            '{"schema":"kanizu.gis-drift","version":1,"model":null}',
            '{"schema":"kanizu.gis-drift","version":1,"model":123}',
            '{"schema":"kanizu.gis-drift","version":1,"appliedVersion":null}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":"bad"}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":{}}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":null}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":[123]}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":[null]}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":[{"revitKey":123}]}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":[{"layer":null}]}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":[{"gdb":42}]}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":[{"conflict":"true"}]}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":[{"conflict":1}]}',
            '{"schema":"kanizu.gis-drift","version":1,"rows":[{"conflict":null}]}',
            '{"schema":"kanizu.gis-drift","version":1,"shapes":"bad"}',
            '{"schema":"kanizu.gis-drift","version":1,"shapes":[123]}',
            '{"schema":"kanizu.gis-drift","version":1,"shapes":[{"edit":"split","keeps":"yes"}]}',
            '{"schema":"kanizu.gis-drift","version":1,"shapes":[{"edit":"reshaped","outline":"bad"}]}',
            '{"schema":"kanizu.gis-drift","version":1,"shapes":[{"edit":"reshaped","outline":{"type":"Polygon","coordinates":[[[true,0],[1,0],[1,1],[0,0]]]}}]}',
            '{"schema":"kanizu.gis-drift","version":1,"epsg":"6677"}',
            '{"schema":"kanizu.gis-drift","version":1,"epsg":-1}',
            '{"schema":"kanizu.gis-drift","version":1,"epsg":true}',
            '{"schema":"kanizu.gis-drift","version":1,"notPlaced":"m|u|0"}',
            '{"schema":"kanizu.gis-drift","version":1,"notPlaced":[123]}',
            '{"schema":"kanizu.gis-drift","version":1,"gdbs":[123]}',
            '{"schema":"kanizu.gis-drift","version":1,"notPlacedStops":[{"revitKey":123}]}',
        ]
        for payload in malformed:
            with self.assertRaises(ValueError, msg=payload):
                drift.parse(payload)

    def test_accepts_well_formed_minimal_and_nullable_drift_document(self):
        payload = json.dumps({
            "schema": drift.SCHEMA,
            "version": 1,
            "epsg": None,
            "notPlaced": [u"m|x|0"],
            "notPlacedStops": [{"revitKey": u"m|x|0", "layer": u"unit", "levelId": u"L1"}],
            "gdbs": [u"station.gdb"],
            "futureField": {"extra": [1, 2]},
            "rows": [
                {"revitKey": u"m|u-1|0", "layer": u"unit", "field": u"name",
                 "revit": None, "gdb": None, "base": None, "gdbCategory": None, "gdbRestriction": None, "levelId": u"L1"}
            ],
            "shapes": [
                {"edit": u"deleted", "revitKey": u"m|u-2|0", "layer": u"unit", "outline": None,
                 "gdbName": None, "gdbAltName": None, "gdbCategory": None, "gdbRestriction": None}
            ],
        })
        parsed = drift.parse(payload)
        self.assertEqual(parsed.model, u"")
        self.assertEqual(parsed.applied_version, u"")
        self.assertEqual(len(parsed.rows), 1)
        self.assertEqual(parsed.rows[0].unique_id, u"u-1")

    def test_file_name_matches_kanizus(self):
        self.assertEqual(drift.file_name(u"0f3a-B2"), u"0f3a-B2.gis-drift.json")
        self.assertEqual(drift.file_name(u"a b|c"), u"a_b_c.gis-drift.json")
        self.assertEqual(drift.model_key(u" 0F3A "), u"0f3a")

    def test_reads_a_file_with_a_byte_order_mark(self):
        folder = tempfile.mkdtemp()
        try:
            path = os.path.join(folder, drift.file_name(u"abc"))
            with open(path, "wb") as stream:
                stream.write(b"\xef\xbb\xbf" + text([entry("name", u"北")]).encode("utf-8"))
            self.assertEqual(drift.read(path).rows[0].gdb, u"北")
        finally:
            shutil.rmtree(folder)


KANIZU_FIXTURE = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))),
                              "tests", "Fixtures", "Conformance", "gis-drift", "8d7f3c1e-0000.gis-drift.json")


class KanizuWrittenFileTests(unittest.TestCase):
    """A file written by Kanizu's own DriftFile::save (tests/Fixtures/Conformance/gis-drift/README.md)."""

    def test_reads_and_plans_a_file_kanizu_wrote(self):
        parsed = drift.read(KANIZU_FIXTURE)
        self.assertEqual(parsed.model, u"8d7f3c1e-0000")
        self.assertEqual(drift.file_name(parsed.model), os.path.basename(KANIZU_FIXTURE))
        self.assertEqual(len(parsed.rows), 8)
        model = Model({
            (u"u-1", "name", "instance"): u"改札",
            (u"u-1", "short_name", "instance"): u"",
            (u"u-1", "kanizu_shop_hours", "type"): u"9-21",
            (u"u-2", "category", "instance"): u"retail",
            (u"u-2", "gis_restriction", "type"): u"rachi_gai",
            (u"u-3", "name", "instance"): u"店舗",
            (u"lvl", "ordinal", "instance"): u"1",
        })

        changes, problems = drift.plan(parsed, model, load_standard())

        self.assertEqual([(c.unique_id, c.parameter, c.old, c.new, c.conflict) for c in changes], [
            (u"u-1", "name", u"改札", u"北改札", False),
            (u"u-1", "short_name", u"", u"北", False),
            (u"u-1", u"kanizu_shop_hours", u"9-21", u"10-20", False),
            (u"u-2", "category", u"retail", u"walkway", True),
            (u"u-3", "name", u"店舗", u"", False),
            (u"lvl", "ordinal", u"1", u"2", False),
        ])
        # restrict (employeesonly to private) and level_id are listed for a change by hand.
        self.assertEqual(len(problems), 2)
        self.assertIn(u"restrict", problems[0])


class PlanTests(unittest.TestCase):
    def setUp(self):
        self.standard = load_standard()

    def test_core_fields_map_to_their_parameters_and_station_fields_to_their_own(self):
        rows = [
            entry("name", u"北改札", revit=u"改札"),
            entry("alt_name", u"北", revit=u""),
            entry("restrict", u"employeesonly", revit=u""),
            entry("shop_hours", u"10-20", parameter=u"kanizu_shop_hours", binding=u"type"),
            entry("ordinal", u"2", layer="level", revit=u"1", unique_id=u"lvl"),
            entry("short_name", u"B1", layer="level", revit=u"", unique_id=u"lvl"),
        ]
        model = Model({
            (u"u-1", "name", "instance"): u"改札",
            (u"u-1", "short_name", "instance"): u"",
            (u"u-1", "gis_restriction", "type"): u"",
            (u"u-1", "kanizu_shop_hours", "type"): u"",
            (u"lvl", "ordinal", "instance"): u"1",
            (u"lvl", "short_name", "instance"): u"",
        })

        changes, problems = drift.plan(drift.parse(text(rows)), model, self.standard)

        # restrict holds IMDF restrictions in the GDB; gis_restriction is the side of the gates.
        self.assertEqual(len(problems), 1)
        self.assertIn(u"restrict", problems[0])
        self.assertIn(u"by hand", problems[0])
        self.assertEqual([(c.parameter, c.binding, c.new) for c in changes], [
            ("name", "instance", u"北改札"),
            ("short_name", "instance", u"北"),
            (u"kanizu_shop_hours", "type", u"10-20"),
            ("ordinal", "instance", u"2"),
            ("short_name", "instance", u"B1"),
        ])
        self.assertIn(u"every element of the type", changes[2].label())

    def test_rows_revit_already_agrees_with_are_left_out(self):
        rows = [entry("name", u"北改札"), entry("ordinal", u"2", layer="level", unique_id=u"lvl")]
        model = Model({(u"u-1", "name", "instance"): u" 北改札", (u"lvl", "ordinal", "instance"): u"2"})

        changes, problems = drift.plan(drift.parse(text(rows)), model, self.standard)

        self.assertEqual((changes, problems), ([], []))

    def test_fields_without_a_parameter_bad_values_and_missing_elements_are_problems(self):
        rows = [
            entry("level_id", u"x"),
            entry("category", u"not-a-category"),
            entry("ordinal", u"two", layer="level", unique_id=u"lvl"),
            entry("name", u"北", unique_id=u"gone"),
            entry("direction", u"上り", revit=u"down"),
            entry("category", u"checkin.desk", layer="fixture", revit=u"checkin.kiosk"),
            entry("name", u"B1ラチ外", layer="level", revit=u"B1FL", unique_id=u"lvl"),
        ]
        model = Model({(u"u-1", "gis_direction", "instance"): u"down", (u"lvl", "ordinal", "instance"): u"1"})

        changes, problems = drift.plan(drift.parse(text(rows)), model, self.standard)

        self.assertEqual([(c.parameter, c.new) for c in changes], [("gis_direction", "up")])
        self.assertEqual(len(problems), 6)
        self.assertIn(u"by hand", problems[0])
        self.assertIn(u"not-a-category", problems[1])
        self.assertIn(u"whole number", problems[2])
        self.assertIn(u"not in this model", problems[3])
        # A fixture's category only marks it a fixture, and a level's name is the Revit level's.
        self.assertIn(u"fixture", problems[4])
        self.assertIn(u"by hand", problems[4])
        self.assertIn(u"level", problems[5])
        self.assertIn(u"by hand", problems[5])

    def test_a_station_category_code_is_written_as_its_revit_category_and_its_side_of_the_gates(self):
        inside = entry("category", u"walkway_sta", revit=u"walkway")
        inside.update({"gdbCategory": u"walkway", "gdbRestriction": u"rachi_nai"})
        store = entry("category", u"store", revit=u"ticket office", unique_id=u"u-2")
        store.update({"gdbCategory": u"retail"})
        wrong_side = entry("category", u"walkway_sta", revit=u"walkway", unique_id=u"u-3")
        wrong_side.update({"gdbCategory": u"walkway", "gdbRestriction": u"rachi_nai"})
        model = Model({
            (u"u-1", "category", "instance"): u"room",
            (u"u-1", "gis_restriction", "type"): u"rachi_nai",
            (u"u-2", "category", "instance"): u"ticketing",
            (u"u-2", "gis_restriction", "type"): u"",
            (u"u-3", "category", "instance"): u"walkway",
            (u"u-3", "gis_restriction", "type"): u"rachi_gai",
            (u"u-4", "category", "instance"): u"walkway",
            (u"u-4", "gis_restriction", "type"): u"RACHI-NAI",
        })
        spelled = entry("category", u"walkway_sta", revit=u"walkway", unique_id=u"u-4")
        spelled.update({"gdbCategory": u"walkway", "gdbRestriction": u"rachi_nai"})

        changes, problems = drift.plan(drift.parse(text([inside, store, wrong_side, spelled])), model,
                                       self.standard)

        # u-4's type spells rachi_nai another way: it agrees, and walkway is what it already has.
        self.assertEqual([(c.unique_id, c.parameter, c.new) for c in changes],
                         [(u"u-1", "category", u"walkway"), (u"u-2", "category", u"retail")])
        self.assertEqual(len(problems), 1)
        self.assertIn(u"rachi_nai", problems[0])
        self.assertIn(u"floor type", problems[0])

    def test_conflicts_are_marked(self):
        rows = [entry("name", u"北改札", revit=u"南改札", base=u"改札", conflict=True)]
        model = Model({(u"u-1", "name", "instance"): u"南改札"})

        changes, _ = drift.plan(drift.parse(text(rows)), model, self.standard)

        self.assertTrue(changes[0].conflict)
        self.assertIn(u"also changed in Revit", changes[0].label())


class MultistoryAndLinkedKeyTests(unittest.TestCase):
    HOST = u"8d7f3c1e-0000-4000-8000-000000000001"
    LINKED = u"5a5a5a5a-0000-4000-8000-000000000002"
    LINK_INSTANCE = u"link-platform-1"

    def setUp(self):
        self.standard = load_standard()

    def _row(self, revit_key, unique_id=u"", field="name", gdb=u"East Stairs", revit=u"Stairs"):
        row = entry(field, gdb, revit=revit, unique_id=unique_id or u"u-1")
        row["revitKey"] = revit_key
        if unique_id is None:
            del row["uniqueId"]
        else:
            row["uniqueId"] = unique_id
        return row

    def test_multistory_key_and_unique_id_normalize_to_base_element_unique_id(self):
        ms_key_lower = u"%s|u-stair:ms101|0" % self.HOST
        ms_key_upper = u"%s|u-stair:ms202|0" % self.HOST
        ms_key_neg = u"%s|u-neg:ms-7|0" % self.HOST
        rows = [
            self._row(ms_key_lower, None, field="name", gdb=u"East Stairs"),
            self._row(ms_key_upper, u"u-stair:ms202", field="alt_name", gdb=u"Stair A"),
            self._row(ms_key_neg, u"u-neg:ms-7", field="name", gdb=u"Basement Stairs"),
        ]
        parsed = drift.parse(text(rows))

        self.assertEqual([r.unique_id for r in parsed.rows], [u"u-stair", u"u-stair", u"u-neg"])

        looked_up = []

        def current(uid, parameter, binding):
            looked_up.append(uid)
            values = {
                (u"u-stair", "name", "instance"): u"Old Stairs",
                (u"u-stair", "short_name", "instance"): u"",
                (u"u-neg", "name", "instance"): u"",
            }
            return values.get((uid, parameter, binding))

        changes, problems = drift.plan(parsed, current, self.standard, host_model=self.HOST)

        self.assertEqual(problems, [])
        self.assertEqual([(c.unique_id, c.parameter, c.new) for c in changes], [
            (u"u-stair", "name", u"East Stairs"),
            (u"u-stair", "short_name", u"Stair A"),
            (u"u-neg", "name", u"Basement Stairs"),
        ])
        self.assertTrue(all(u":ms" not in uid for uid in looked_up))

    def test_base_unique_id_keeps_non_multistory_tokens_intact(self):
        self.assertEqual(drift.base_unique_id(u"u-stair:ms101"), u"u-stair")
        self.assertEqual(drift.base_unique_id(u"u-stair:ms-42"), u"u-stair")
        self.assertEqual(drift.base_unique_id(u"u-stair:msabc"), u"u-stair:msabc")
        self.assertEqual(drift.base_unique_id(u":ms101"), u":ms101")
        self.assertEqual(drift.base_unique_id(u"  u-1  "), u"u-1")
        self.assertEqual(drift.base_unique_id(u""), u"")

    def test_linked_rows_including_multistory_are_blocked_even_without_host_model(self):
        linked_same_model = u"%s@%s|u-1|0" % (self.HOST, self.LINK_INSTANCE)
        linked_multistory = u"%s@%s|u-stair:ms101|0" % (self.LINKED, self.LINK_INSTANCE)
        linked_empty_instance = u"%s@|u-1|0" % self.HOST
        host_row = u"%s|u-1|0" % self.HOST
        rows = [
            self._row(linked_same_model, u"u-1", gdb=u"Wrong Linked Edit"),
            self._row(linked_multistory, u"u-stair:ms101", gdb=u"Wrong Linked Stair"),
            self._row(linked_empty_instance, u"u-1", gdb=u"Wrong Trailing At"),
            self._row(host_row, u"u-1", gdb=u"Host Edit"),
        ]
        looked_up = []

        def current(uid, parameter, binding):
            looked_up.append(uid)
            return {
                (u"u-1", "name", "instance"): u"Original",
                (u"u-stair", "name", "instance"): u"Original Stair",
            }.get((uid, parameter, binding))

        changes, problems = drift.plan(drift.parse(text(rows)), current, self.standard)

        self.assertEqual([(c.unique_id, c.new) for c in changes], [(u"u-1", u"Host Edit")])
        self.assertEqual(len(problems), 3)
        self.assertIn(self.LINK_INSTANCE, problems[0])
        self.assertIn(u"Nothing is written here.", problems[0])
        self.assertIn(self.LINK_INSTANCE, problems[1])
        self.assertNotIn(u"u-stair", looked_up)

    def test_scope_to_host_rejects_linked_foreign_malformed_and_mismatched_keys(self):
        rows = [
            self._row(u"%s|u-host|0" % self.HOST.upper(), u"u-host", gdb=u"Host OK"),
            self._row(u"%s|u-stair:ms101|0" % self.HOST, u"u-stair", gdb=u"Host MS OK"),
            self._row(u"%s@%s|u-host|0" % (self.HOST, self.LINK_INSTANCE), u"u-host", gdb=u"Linked SaveAs"),
            self._row(u"%s|u-host|0" % self.LINKED, u"u-host", gdb=u"Foreign Model"),
            self._row(u"%s|u-A|0" % self.HOST, u"u-B", gdb=u"Mismatched UniqueId"),
            self._row(u"", u"u-host", gdb=u"Blank Key"),
            self._row(u"u-host", u"u-host", gdb=u"No Pipes"),
            self._row(u"%s|u-host|-1" % self.HOST, u"u-host", gdb=u"Negative Part"),
            self._row(u"%s|u-host|+1" % self.HOST, u"u-host", gdb=u"Plus Part"),
            self._row(u"%s|u-host|1 " % self.HOST, u"u-host", gdb=u"Trailing Space Part"),
            self._row(u"%s|u-host|0|0" % self.HOST, u"u-host", gdb=u"Four Parts"),
        ]
        parsed = drift.parse(text(rows))

        scoped, problems = drift.scope_to_host(parsed, self.HOST)

        self.assertEqual([(r.unique_id, r.gdb) for r in scoped.rows], [
            (u"u-host", u"Host OK"),
            (u"u-stair", u"Host MS OK"),
        ])
        self.assertEqual(len(problems), 9)
        self.assertIn(u"linked model", problems[0])
        self.assertIn(self.LINKED, problems[1])
        self.assertIn(u"uniqueId u-B is not the element its key names", problems[2])
        for problem in problems[3:]:
            self.assertIn(u"no element key", problem)

    def test_scope_to_host_rejects_everything_when_host_key_is_blank(self):
        parsed = drift.parse(text([self._row(u"%s|u-1|0" % self.HOST, u"u-1", gdb=u"Edit")]))
        scoped, problems = drift.scope_to_host(parsed, u"  ")
        self.assertEqual(scoped.rows, [])
        self.assertEqual(len(problems), 1)
        self.assertIn(u"no key to compare", problems[0])

    def test_scope_to_host_supports_document_key_models(self):
        host = u"doc:path:C:\\MODELS\\TOKYO.RVT"
        rows = [
            self._row(u"%s|u-1|0" % host, u"u-1", gdb=u"Own Doc"),
            self._row(u"%s@%s|u-1|0" % (host, self.LINK_INSTANCE), u"u-1", gdb=u"Linked Doc"),
            self._row(u"doc:path:C:\\MODELS\\OTHER.RVT|u-1|0", u"u-1", gdb=u"Other Doc"),
        ]
        scoped, problems = drift.scope_to_host(drift.parse(text(rows)), host)
        self.assertEqual([r.gdb for r in scoped.rows], [u"Own Doc"])
        self.assertEqual(len(problems), 2)

    def test_revit_io_and_button_wire_base_unique_id_and_host_scope(self):
        ext_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        with open(os.path.join(ext_root, "lib", "kanizu_gis", "revit_io.py"), "rb") as handle:
            revit_io_src = handle.read().decode("utf-8")
        with open(os.path.join(ext_root, "KanizuGIS.tab", "Export.panel",
                               "ReviewGDBEdits.pushbutton", "script.py"), "rb") as handle:
            button_src = handle.read().decode("utf-8")
        self.assertIn(u"drift.base_unique_id(", revit_io_src)
        self.assertIn(u"def host_model_key(", revit_io_src)
        self.assertIn(u"host_model=", button_src)
        self.assertIn(u"revit_io.host_model_key(", button_src)

    def test_differing_writes_to_one_physical_parameter_are_refused_order_independently_and_preserve_conflicts(self):
        north = self._row(u"%s|u-stair:ms101|0" % self.HOST, u"u-stair:ms101", field="name", gdb=u"North", revit=u"Old")
        north["conflict"] = False
        south = self._row(u"%s|u-stair:ms202|0" % self.HOST, u"u-stair:ms202", field="name", gdb=u"South", revit=u"Old")
        south["conflict"] = True
        model = Model({(u"u-stair", "name", "instance"): u"Old"})

        fwd_changes, fwd_problems = drift.plan(drift.parse(text([north, south])), model, self.standard, host_model=self.HOST)
        rev_changes, rev_problems = drift.plan(drift.parse(text([south, north])), model, self.standard, host_model=self.HOST)

        self.assertEqual(fwd_changes, [])
        self.assertEqual(rev_changes, [])
        self.assertEqual(len(fwd_problems), 1)
        self.assertEqual(fwd_problems, rev_problems)
        self.assertIn(u"North", fwd_problems[0])
        self.assertIn(u"South", fwd_problems[0])
        self.assertIn(u"also changed in Revit", fwd_problems[0])
        self.assertIn(u"Nothing is written here.", fwd_problems[0])

        # Also refused when neither row has conflict=True, and without mentioning a Revit conflict.
        south_no_conflict = dict(south, conflict=False)
        nc_fwd_changes, nc_fwd_problems = drift.plan(
            drift.parse(text([north, south_no_conflict])), model, self.standard, host_model=self.HOST)
        nc_rev_changes, nc_rev_problems = drift.plan(
            drift.parse(text([south_no_conflict, north])), model, self.standard, host_model=self.HOST)
        self.assertEqual(nc_fwd_changes, [])
        self.assertEqual(nc_rev_changes, [])
        self.assertEqual(nc_fwd_problems, nc_rev_problems)
        self.assertNotIn(u"also changed in Revit", nc_fwd_problems[0])

        # Also refused when live Revit already matches one of the differing rows (prevents ping-pong).
        already_north = Model({(u"u-stair", "name", "instance"): u"North"})
        pp_changes, pp_problems = drift.plan(
            drift.parse(text([north, south])), already_north, self.standard, host_model=self.HOST)
        self.assertEqual(pp_changes, [])
        self.assertEqual(len(pp_problems), 1)

    def test_same_value_duplicates_collapse_and_preserve_any_conflict_order_independently(self):
        first = self._row(u"%s|u-stair:ms101|0" % self.HOST, u"u-stair:ms101", field="name", gdb=u"North", revit=u"Old")
        first["conflict"] = False
        second = self._row(u"%s|u-stair:ms202|0" % self.HOST, u"u-stair:ms202", field="name", gdb=u" North ", revit=u"Old")
        second["conflict"] = True
        model = Model({(u"u-stair", "name", "instance"): u"Old"})

        fwd_changes, fwd_problems = drift.plan(drift.parse(text([first, second])), model, self.standard, host_model=self.HOST)
        rev_changes, rev_problems = drift.plan(drift.parse(text([second, first])), model, self.standard, host_model=self.HOST)

        self.assertEqual(fwd_problems, [])
        self.assertEqual(rev_problems, [])
        self.assertEqual(len(fwd_changes), 1)
        self.assertEqual(len(rev_changes), 1)
        self.assertEqual(fwd_changes[0].unique_id, u"u-stair")
        self.assertEqual(fwd_changes[0].new, u"North")
        self.assertTrue(fwd_changes[0].conflict)
        self.assertTrue(rev_changes[0].conflict)
        self.assertEqual(rev_changes[0].new, u"North")

        # Non-conflicting same-value duplicates remain unconflicted.
        second_clean = dict(second, conflict=False)
        clean_changes, clean_problems = drift.plan(
            drift.parse(text([first, second_clean])), model, self.standard, host_model=self.HOST)
        self.assertEqual(clean_problems, [])
        self.assertEqual(len(clean_changes), 1)
        self.assertFalse(clean_changes[0].conflict)

    def test_mismatched_multistory_qualifier_is_rejected_while_exact_and_bare_pass(self):
        ms_key = u"%s|u-stair:ms101|0" % self.HOST
        bare_key = u"%s|u-plain|0" % self.HOST
        rows = [
            self._row(ms_key, u"u-stair:ms101", field="name", gdb=u"Exact MS OK"),
            self._row(ms_key, u"u-stair", field="alt_name", gdb=u"Bare OK"),
            self._row(ms_key, None, field="direction", gdb=u"up"),
            self._row(ms_key, u"u-stair:ms202", field="name", gdb=u"Wrong MS Qualifier"),
            self._row(ms_key, u"u-stair:ms-101", field="name", gdb=u"Wrong Sign Qualifier"),
            self._row(ms_key, u"u-stair:ms0101", field="name", gdb=u"Leading Zero Qualifier"),
            self._row(ms_key, u"u-stair:msabc", field="name", gdb=u"Malformed Qualifier"),
            self._row(bare_key, u"u-plain:ms202", field="name", gdb=u"Spurious Qualifier"),
            self._row(u"%s@%s|u-stair:ms101|0" % (self.HOST, self.LINK_INSTANCE), u"u-stair:ms101", gdb=u"Linked Exact"),
            self._row(u"%s@%s|u-stair:ms101|0" % (self.HOST, self.LINK_INSTANCE), u"u-stair", gdb=u"Linked Bare"),
            self._row(u"%s@%s|u-stair:ms101|0" % (self.HOST, self.LINK_INSTANCE), u"u-stair:ms202", gdb=u"Linked Wrong MS"),
            self._row(u"%s|u-stair:ms101|-1" % self.HOST, u"u-stair:ms101", gdb=u"Malformed Neg Part"),
            self._row(u"%s|u-stair:ms101|0|0" % self.HOST, u"u-stair", gdb=u"Malformed Four Parts"),
            self._row(u"%s|u-stair:ms101" % self.HOST, u"u-stair:ms101", gdb=u"Malformed Two Parts"),
            self._row(u"", u"u-stair:ms101", gdb=u"Blank Key"),
        ]
        parsed = drift.parse(text(rows))

        scoped, scope_problems = drift.scope_to_host(parsed, self.HOST)
        self.assertEqual([(r.unique_id, r.gdb) for r in scoped.rows], [
            (u"u-stair", u"Exact MS OK"),
            (u"u-stair", u"Bare OK"),
            (u"u-stair", u"up"),
        ])
        self.assertEqual(len(scope_problems), 12)
        self.assertIn(u"u-stair:ms202", scope_problems[0])
        self.assertIn(u"u-stair:ms101", scope_problems[0])

        # Also verify unscoped plan(host_model=None) rejects mismatched qualifiers, linked keys, and malformed keys.
        model = Model({
            (u"u-stair", "name", "instance"): u"Old",
            (u"u-stair", "short_name", "instance"): u"",
            (u"u-stair", "gis_direction", "instance"): u"down",
            (u"u-plain", "name", "instance"): u"Old",
        })
        changes, plan_problems = drift.plan(parsed, model, self.standard)
        self.assertEqual([(c.unique_id, c.parameter, c.new) for c in changes], [
            (u"u-stair", "name", u"Exact MS OK"),
            (u"u-stair", "short_name", u"Bare OK"),
            (u"u-stair", "gis_direction", u"up"),
        ])
        self.assertEqual(len(plan_problems), 12)


if __name__ == "__main__":
    unittest.main()
