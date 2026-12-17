# -*- coding: utf-8 -*-
"""revit_io runs only inside Revit; these tests load it against a stand-in Revit API."""
import sys
import types
import unittest

import helpers  # noqa: F401  (puts lib on sys.path)


class _Status(object):
    Committed = "Committed"
    RolledBack = "RolledBack"


class _Transaction(object):
    status = _Status.Committed

    def __init__(self, doc, name):
        self.name = name
        self.started = self.ended = self.rolled_back = False

    def GetName(self):
        return self.name

    def Start(self):
        self.started = True

    def Commit(self):
        self.ended = True
        return _Transaction.status

    def RollBack(self):
        self.rolled_back = self.ended = True

    def HasStarted(self):
        return self.started

    def HasEnded(self):
        return self.ended


def _load_revit_io():
    db = types.SimpleNamespace(
        Transaction=_Transaction,
        TransactionStatus=_Status,
        FilteredElementCollector=lambda doc: types.SimpleNamespace(OfClass=lambda cls: []),
        Material=object,
        BuiltInCategory=types.SimpleNamespace(OST_GenericModel=1, OST_SpecialityEquipment=2))
    autodesk = types.ModuleType("Autodesk")
    revit = types.ModuleType("Autodesk.Revit")
    revit.DB = db
    autodesk.Revit = revit
    stubs = {"System": types.ModuleType("System"), "Autodesk": autodesk, "Autodesk.Revit": revit}
    saved = dict((name, sys.modules.get(name)) for name in list(stubs) + ["kanizu_gis.revit_io"])
    sys.modules.update(stubs)
    sys.modules.pop("kanizu_gis.revit_io", None)
    try:
        from kanizu_gis import revit_io
        return revit_io
    finally:
        for name, module in saved.items():
            if module is None:
                sys.modules.pop(name, None)
            else:
                sys.modules[name] = module


class CommitTests(unittest.TestCase):
    def setUp(self):
        self.revit_io = _load_revit_io()
        _Transaction.status = _Status.Committed

    def _writers(self):
        revit_io = self.revit_io
        return [lambda: revit_io.apply_parameter_changes(None, [], self.fail),
                lambda: revit_io.apply_proposals(None, None, [], self.fail),
                lambda: revit_io.apply_drift_changes(None, [], self.fail)]

    def test_a_committed_transaction_returns_normally(self):
        self.assertEqual([write() for write in self._writers()], [0, None, 0])

    def test_a_rolled_back_commit_raises_instead_of_reporting_writes(self):
        _Transaction.status = _Status.RolledBack
        for write in self._writers():
            with self.assertRaises(RuntimeError) as raised:
                write()
            self.assertIn(u"did not commit", u"%s" % raised.exception)
            self.assertIn(_Status.RolledBack, u"%s" % raised.exception)

    def test_no_writer_commits_without_checking_the_status(self):
        with open(self.revit_io.__file__, "rb") as handle:
            source = handle.read().decode("utf-8")
        self.assertEqual(source.count(u".Commit()"), 1)
        self.assertEqual(source.splitlines().count(u"        commit(transaction)"), 4)


if __name__ == "__main__":
    unittest.main()
