import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Analyzer"))
from timeline import resolve


class ReloadTest(unittest.TestCase):
    def test_committed_branch_with_recorded_necrobinder_actions(self):
        trace = json.loads((Path(__file__).parent / "fixtures/v114-necrobinder-turn1.json").read_text())
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp, "example.review.jsonl")
            rows = [
                {"schema": 2, "custom": True, "ascension": 10, "modifiers": []},
                {"id": 1, "parent": 0, "save": "entry", "events": []},
                {"id": 2, "parent": 1, "save": "later", "events": [{"kind": "old_attempt"}]},
                {"id": 3, "parent": 1, "save": None, "events": []},
                {"id": 4, "parent": 3, "save": "win", "events": trace},
            ]
            path.write_bytes(b"".join(json.dumps(r).encode() + b"\n" for r in rows) + b"{partial")
            result = resolve(path)
            self.assertEqual(result[1:-1], trace)
            self.assertTrue(result[0]["data"]["custom"])
            self.assertEqual(result[-1]["kind"], "gap")
            self.assertEqual([e["cards"] for e in trace if e["kind"] == "choice_result"], [[2]])

    def test_selected_lineage(self):
        with tempfile.TemporaryDirectory() as tmp:
            def segment(sid, loaded, events):
                header = dict(schema=1, segment=sid, historyStartTime=100, profile=1,
                              character="NECROBINDER", mode="Standard", ascension=10, loadedSave=loaded)
                path = Path(tmp, sid + ".jsonl")
                rows = [("segment_started", header), *events]
                path.write_text("".join(json.dumps(dict(seq=i, kind=k, data=d)) + "\n"
                                        for i, (k, d) in enumerate(rows, 1)), encoding="utf-8")
                return path

            segment("a", None, [("keep", {}), ("discard", {}), ("checkpoint", dict(hash="S", cursor=2))])
            b = segment("b", "S", [("new", {}), ("checkpoint", dict(hash="T", cursor=2)), ("discard", {})])
            c = segment("c", "T", [("final", {})])
            self.assertEqual([r["kind"] for r in resolve(c)],
                             ["segment_started", "keep", "segment_started", "new", "segment_started", "final"])
            self.assertIn("discard", [r["kind"] for r in resolve(b)])
            segment("d", None, [("checkpoint", dict(hash="S", cursor=1))])
            result = resolve(c)
            self.assertEqual(result[0]["kind"], "gap")
            self.assertNotIn("keep", [r["kind"] for r in result])
            self.assertEqual(resolve(segment("e", "unknown", []))[0]["kind"], "gap")


if __name__ == "__main__":
    unittest.main()
