import json
import sys
import tempfile
from pathlib import Path
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Analyzer"))
from batch_turn_replay import diff_post_turn_states  # noqa: E402
from replay_daemon import BatchTurnJob, WarmReplayDaemon  # noqa: E402
from version_compat import MOD_VERSION  # noqa: E402


def _make_snap(**overrides):
    state = {
        "hp": 50,
        "maxHp": 66,
        "block": 0,
        "energy": 3,
        "gold": 100,
        "stars": 0,
        "orbCapacity": 0,
        "orbs": [],
        "powers": [{"id": "STRENGTH_POWER", "amount": 2}],
        "relics": [{"id": "PEN_NIB", "counter": 5, "status": "Normal", "usedUp": False}],
        "potions": ["SPEED_POTION", ""],
        "allies": [],
        "enemies": [{"target": 1, "model": "SLUDGE_SPINNER", "hp": 20, "maxHp": 42, "block": 0, "alive": True, "powers": []}],
        "drawPile": [
            {"card": "STRIKE", "level": 0, "cost": 1, "enchant": "", "enchantAmount": 0},
            {"card": "DEFEND", "level": 0, "cost": 1, "enchant": "", "enchantAmount": 0},
        ],
        "hand": [],
        "discardPile": [],
        "exhaustPile": [],
        "deck": [],
    }
    state.update(overrides)
    return {"combatEnded": False, "victory": False, "state": state}


class _FakeDaemon:
    def __init__(self, sha: str, responses: dict):
        self.sha = sha
        self.responses = responses
        self.exec_calls = 0

    def get_engine(self, model_path):
        return (None, self.sha, 0)

    def scale_pool(self, n, ts):
        pass

    def shrink_pool_to(self, n):
        pass

    def execute_in_pool(self, payload, engine, reset_flags, high_priority=False, time_scale=24.0):
        self.exec_calls += 1
        key = (Path(payload["mcr"]).name, payload.get("fromTurn"), payload.get("maxTurns"))
        val = self.responses[key]
        if isinstance(val, Exception):
            raise val
        return val


class BatchTurnDiffTest(unittest.TestCase):
    def test_identical_states_not_diff(self):
        diff, reasons = diff_post_turn_states(_make_snap(), _make_snap())
        self.assertFalse(diff)
        self.assertEqual(reasons, [])

    def test_energy_difference_detected(self):
        diff, reasons = diff_post_turn_states(_make_snap(energy=1), _make_snap(energy=3))
        self.assertTrue(diff)
        self.assertIn("energy(1->3)", reasons)

    def test_discard_pile_order_ignored(self):
        a = _make_snap(discardPile=[
            {"card": "STRIKE", "level": 0, "cost": 1, "enchant": "", "enchantAmount": 0},
            {"card": "DEFEND", "level": 0, "cost": 1, "enchant": "", "enchantAmount": 0},
        ])
        b = _make_snap(discardPile=[
            {"card": "DEFEND", "level": 0, "cost": 1, "enchant": "", "enchantAmount": 0},
            {"card": "STRIKE", "level": 0, "cost": 1, "enchant": "", "enchantAmount": 0},
        ])
        diff, reasons = diff_post_turn_states(a, b)
        self.assertFalse(diff)
        self.assertEqual(reasons, [])

    def test_draw_pile_order_difference_detected(self):
        a = _make_snap()
        b = _make_snap(drawPile=[
            {"card": "DEFEND", "level": 0, "cost": 1, "enchant": "", "enchantAmount": 0},
            {"card": "STRIKE", "level": 0, "cost": 1, "enchant": "", "enchantAmount": 0},
        ])
        diff, reasons = diff_post_turn_states(a, b)
        self.assertTrue(diff)
        self.assertIn("drawPile_order", reasons)

    def test_relic_counter_and_powers_and_potions_detected(self):
        a = _make_snap()
        b = _make_snap(
            relics=[{"id": "PEN_NIB", "counter": 6, "status": "Normal", "usedUp": False}],
            powers=[{"id": "STRENGTH_POWER", "amount": 3}],
            potions=["", ""],
        )
        diff, reasons = diff_post_turn_states(a, b)
        self.assertTrue(diff)
        self.assertIn("relics", reasons)
        self.assertIn("player_powers", reasons)
        self.assertIn("potions", reasons)

    def test_batch_job_rejects_old_model_sha_cache(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            rep_dir = root / "reports"
            rep_dir.mkdir()
            mcr_dir = root / "replays" / "RUN1"
            mcr_dir.mkdir(parents=True)
            (mcr_dir / "floor1-combat1.mcr").write_bytes(b"mcr")
            report_path = rep_dir / "rep.json"
            report_path.write_text(json.dumps({
                "runId": "RUN1",
                "steps": [
                    {"kind": "Combat", "floor": 1, "combat": 1, "turn": 1, "status": "analyzed", "agreesWithFirst": False},
                ],
            }), encoding="utf-8")
            out_path = rep_dir / "turns-RUN1.json"
            out_path.write_text(json.dumps({
                "runId": "RUN1",
                "status": "completed",
                "modVersion": MOD_VERSION,
                "model": {"file": "old.pt", "sha256": "OLD_SHA"},
                "turns": [{"floor": 1, "combat": 1, "turn": 1, "status": "ok", "isDiff": False, "reasons": []}],
            }), encoding="utf-8")
            fake = _FakeDaemon("NEW_SHA", {
                ("floor1-combat1.mcr", 0, 0): {"baselinePostTurns": {"1": _make_snap()}},
                ("floor1-combat1.mcr", 1, 1): {"status": "turn_completed", "postTurnState": _make_snap(hp=45), "turns": []},
            })
            job = BatchTurnJob(fake, report_path, root / "new.pt", out_path, max_workers=1, time_scale=24.0)
            job.run()
            self.assertEqual(fake.exec_calls, 2)
            res = json.loads(out_path.read_text(encoding="utf-8"))
            self.assertEqual(res["model"]["sha256"], "NEW_SHA")
            self.assertEqual(res["status"], "completed")
            self.assertEqual(res["turnDiffCount"], 1)

    def test_batch_job_marks_aborted_and_missing_replay_as_partial(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            rep_dir = root / "reports"
            rep_dir.mkdir()
            mcr_dir = root / "replays" / "RUN2"
            mcr_dir.mkdir(parents=True)
            (mcr_dir / "floor1-combat1.mcr").write_bytes(b"mcr")
            # floor2-combat2.mcr intentionally missing
            report_path = rep_dir / "rep.json"
            report_path.write_text(json.dumps({
                "runId": "RUN2",
                "steps": [
                    {"kind": "Combat", "floor": 1, "combat": 1, "turn": 1, "status": "analyzed", "agreesWithFirst": False},
                    {"kind": "Combat", "floor": 2, "combat": 2, "turn": 1, "status": "analyzed", "agreesWithFirst": False},
                ],
            }), encoding="utf-8")
            out_path = rep_dir / "turns-RUN2.json"
            fake = _FakeDaemon("SHA2", {
                ("floor1-combat1.mcr", 0, 0): {"baselinePostTurns": {"1": _make_snap()}},
                ("floor1-combat1.mcr", 1, 1): {"status": "aborted", "postTurnState": _make_snap(), "turns": []},
            })
            job = BatchTurnJob(fake, report_path, root / "m.pt", out_path, max_workers=1, time_scale=24.0)
            job.run()
            res = json.loads(out_path.read_text(encoding="utf-8"))
            self.assertEqual(res["status"], "partial")
            self.assertEqual(res["checkedTurns"], 0)
            self.assertEqual(res["failedTurns"], 1)
            self.assertEqual(res["missingReplays"], 1)
            statuses = {(t["floor"], t["turn"]): t["status"] for t in res["turns"]}
            self.assertEqual(statuses[(1, 1)], "aborted")
            self.assertEqual(statuses[(2, 1)], "missing_replay")

    def test_empty_worker_pool_raises_instead_of_hanging(self):
        daemon = WarmReplayDaemon(Path("."), "dotnet", 0, 60.0)
        daemon._spawn_slot = lambda ts: (_ for _ in ()).throw(RuntimeError("boom_spawn"))
        with self.assertRaises(RuntimeError) as ctx:
            daemon._acquire_slot(high_priority=True, time_scale=24.0)
        self.assertIn("boom_spawn", str(ctx.exception))


if __name__ == "__main__":
    unittest.main()
