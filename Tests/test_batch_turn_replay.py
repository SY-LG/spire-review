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

    def execute_in_pool(self, payload, engine, reset_flags, high_priority=False, time_scale=24.0, on_heartbeat=None):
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

    def test_identical_card_respects_cost_and_enchant(self):
        from review import annotate_combat_equivalence
        step = {
            "kind": "Combat", "status": "analyzed", "agreesWithFirst": False,
            "segment": 0, "combat": 1, "turn": 1, "recommendedRow": 1,
            "actual": {"status": "confirmed", "rows": [0]},
            "rows": [
                {"verb": 3, "instance": 10, "targetId": 1},
                {"verb": 3, "instance": 20, "targetId": 1},
            ],
            "publicView": {
                "hand": [
                    {"instance": 10, "card": "STRIKE", "level": 0, "cost": 0},
                    {"instance": 20, "card": "STRIKE", "level": 0, "cost": 1, "enchant": "SHARP"},
                ],
            },
        }
        annotate_combat_equivalence([step])
        self.assertNotIn("equivalentChoice", step)

    def test_identical_card_uses_full_card_sig(self):
        from review import annotate_combat_equivalence
        diff_var_step = {
            "kind": "Combat", "status": "analyzed", "agreesWithFirst": False,
            "segment": 0, "combat": 1, "turn": 1, "recommendedRow": 1,
            "actual": {"status": "confirmed", "rows": [0]},
            "rows": [
                {"verb": 3, "instance": 10, "targetId": 1},
                {"verb": 3, "instance": 20, "targetId": 1},
            ],
            "publicView": {
                "hand": [
                    {"instance": 10, "card": "RAMPAGE", "level": 0, "cost": 1, "cardSig": [5, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [[0, 1, 8, 8, 0, 0]]]},
                    {"instance": 20, "card": "RAMPAGE", "level": 0, "cost": 1, "cardSig": [5, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [[0, 1, 13, 13, 0, 0]]]},
                ],
            },
        }
        same_sig_step = {
            "kind": "Combat", "status": "analyzed", "agreesWithFirst": False,
            "segment": 0, "combat": 1, "turn": 1, "recommendedRow": 1,
            "actual": {"status": "confirmed", "rows": [0]},
            "rows": [
                {"verb": 3, "instance": 10, "targetId": 1},
                {"verb": 3, "instance": 20, "targetId": 1},
            ],
            "publicView": {
                "hand": [
                    {"instance": 10, "card": "STRIKE", "level": 0, "cost": 1, "cardSig": [1, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [[0, 1, 6, 6, 0, 0]]]},
                    {"instance": 20, "card": "STRIKE", "level": 0, "cost": 1, "cardSig": [1, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [[0, 1, 6, 6, 0, 0]]]},
                ],
            },
        }
        annotate_combat_equivalence([diff_var_step, same_sig_step])
        self.assertNotIn("equivalentChoice", diff_var_step)
        self.assertEqual(same_sig_step.get("equivalentChoice"), "identical_card")

    def test_batch_job_includes_combat_card_select_and_ignores_out_of_combat(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            rep_dir = root / "reports"
            rep_dir.mkdir()
            mcr_dir = root / "replays" / "RUN_CS"
            mcr_dir.mkdir(parents=True)
            (mcr_dir / "floor3-combat1.mcr").write_bytes(b"mcr")
            report_path = rep_dir / "rep.json"
            report_path.write_text(json.dumps({
                "runId": "RUN_CS",
                "steps": [
                    {"kind": "Combat", "floor": 3, "combat": 1, "turn": 1, "status": "analyzed", "agreesWithFirst": True},
                    {"kind": "CardSelect", "floor": 3, "combat": 1, "turn": 1, "status": "analyzed", "agreesWithFirst": False},
                    {"kind": "CardSelect", "floor": 4, "combat": None, "turn": None, "status": "analyzed", "agreesWithFirst": False},
                ],
            }), encoding="utf-8")
            out_path = rep_dir / "turns-RUN_CS.json"
            fake = _FakeDaemon("SHA_CS", {
                ("floor3-combat1.mcr", 0, 0): {"baselinePostTurns": {"1": _make_snap(hp=50)}},
                ("floor3-combat1.mcr", 1, 1): {"status": "turn_completed", "postTurnState": _make_snap(hp=48), "turns": []},
            })
            job = BatchTurnJob(fake, report_path, root / "m.pt", out_path, max_workers=1, time_scale=24.0)
            job.run()
            self.assertEqual(fake.exec_calls, 2)
            res = json.loads(out_path.read_text(encoding="utf-8"))
            self.assertEqual(res["totalCombatTurns"], 1)
            self.assertEqual(res["checkedTurns"], 1)
            self.assertEqual(res["turnDiffCount"], 1)

    def test_batch_job_filters_stale_cached_turns_and_changed_mcr(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            rep_dir = root / "reports"
            rep_dir.mkdir()
            mcr_dir = root / "replays" / "RUN_CACHE"
            mcr_dir.mkdir(parents=True)
            (mcr_dir / "floor1-combat1.mcr").write_bytes(b"new_mcr_bytes")
            report_path = rep_dir / "rep.json"
            report_path.write_text(json.dumps({
                "runId": "RUN_CACHE",
                "steps": [
                    {"kind": "Combat", "floor": 1, "combat": 1, "turn": 1, "status": "analyzed", "agreesWithFirst": False},
                ],
            }), encoding="utf-8")
            out_path = rep_dir / "turns-RUN_CACHE.json"
            out_path.write_text(json.dumps({
                "modVersion": MOD_VERSION,
                "runId": "RUN_CACHE",
                "model": {"file": "m.pt", "sha256": "SHA_C"},
                "turns": [
                    {"floor": 29, "combat": 5, "turn": 3, "status": "ok", "isDiff": True, "reasons": ["hp(50->40)"]},
                    {"floor": 1, "combat": 1, "turn": 1, "status": "ok", "isDiff": False, "reasons": [], "mcrSha": "old_sha_mismatch"},
                ],
            }), encoding="utf-8")
            fake = _FakeDaemon("SHA_C", {
                ("floor1-combat1.mcr", 0, 0): {"baselinePostTurns": {"1": _make_snap(hp=50)}},
                ("floor1-combat1.mcr", 1, 1): {"status": "turn_completed", "postTurnState": _make_snap(hp=45), "turns": []},
            })
            job = BatchTurnJob(fake, report_path, root / "m.pt", out_path, max_workers=1, time_scale=24.0)
            job.run()
            self.assertEqual(fake.exec_calls, 2)
            res = json.loads(out_path.read_text(encoding="utf-8"))
            self.assertEqual(res["checkedTurns"], 1)
            self.assertEqual(res["turnDiffCount"], 1)
            self.assertEqual([(t["floor"], t["turn"]) for t in res["turns"]], [(1, 1)])

    def test_batch_job_marks_partial_on_shutdown_with_unchecked_turns(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            rep_dir = root / "reports"
            rep_dir.mkdir()
            mcr_dir = root / "replays" / "RUN_SHUT"
            mcr_dir.mkdir(parents=True)
            (mcr_dir / "floor1-combat1.mcr").write_bytes(b"fake_mcr")
            report_path = rep_dir / "rep.json"
            report_path.write_text(json.dumps({
                "runId": "RUN_SHUT",
                "steps": [
                    {"kind": "Combat", "floor": 1, "combat": 1, "turn": 1, "status": "analyzed", "agreesWithFirst": False},
                    {"kind": "Combat", "floor": 1, "combat": 1, "turn": 2, "status": "analyzed", "agreesWithFirst": False},
                ],
            }), encoding="utf-8")
            out_path = rep_dir / "turns-RUN_SHUT.json"
            fake = _FakeDaemon("SHA_SHUT", {
                ("floor1-combat1.mcr", 0, 0): {"baselinePostTurns": {"1": _make_snap(hp=50), "2": _make_snap(hp=50)}},
                ("floor1-combat1.mcr", 1, 1): {"status": "turn_completed", "postTurnState": _make_snap(hp=48), "turns": []},
                ("floor1-combat1.mcr", 2, 1): {"status": "turn_completed", "postTurnState": _make_snap(hp=50), "turns": []},
            })
            fake.shutting_down = True
            job = BatchTurnJob(fake, report_path, root / "m.pt", out_path, max_workers=1, time_scale=24.0)
            job.run()
            self.assertEqual(fake.exec_calls, 0)
            res = json.loads(out_path.read_text(encoding="utf-8"))
            self.assertEqual(res["status"], "partial")
            self.assertEqual(res["checkedTurns"], 0)
            self.assertFalse((root / "timing-history.jsonl").exists())

    def test_get_engine_reloads_when_model_file_changes_at_same_path(self):
        import types
        with tempfile.TemporaryDirectory() as tmp:
            mpath = Path(tmp) / "model.pt"
            mpath.write_bytes(b"weights-v1")
            load_calls = []

            class _FakeModel:
                def __init__(self, rf):
                    self.reset_flags = rf

            class _FakeEngine:
                @staticmethod
                def from_loaded_model(model, ux_guard=True, allow_auto_switch=False):
                    return f"engine-{model.reset_flags}"

            fake_infer = types.ModuleType("infer")
            fake_infer.AdvisorEngine = _FakeEngine
            fake_infer.resolve_device = lambda d: d

            def _fake_load(p, device=None, vocab_dir=None):
                load_calls.append(p.read_bytes())
                return _FakeModel(len(load_calls))

            fake_infer.load_model = _fake_load
            orig = sys.modules.get("infer")
            sys.modules["infer"] = fake_infer
            try:
                daemon = WarmReplayDaemon(Path("."), "dotnet", 0, 60.0)
                e1, sha1, rf1 = daemon.get_engine(mpath)
                e1b, sha1b, rf1b = daemon.get_engine(mpath)
                self.assertEqual((e1, sha1, rf1), (e1b, sha1b, rf1b))
                self.assertEqual(len(load_calls), 1)
                mpath.write_bytes(b"weights-v2-changed")
                e2, sha2, rf2 = daemon.get_engine(mpath)
                self.assertNotEqual(sha1, sha2)
                self.assertEqual(rf2, 2)
                self.assertEqual(e2, "engine-2")
                self.assertEqual(len(load_calls), 2)
            finally:
                if orig is None:
                    sys.modules.pop("infer", None)
                else:
                    sys.modules["infer"] = orig

    def test_victory_diff_not_emitted_when_only_one_side_ended_combat(self):
        p_ended = _make_snap()
        p_ended["combatEnded"] = True
        p_ended["victory"] = True
        m_ongoing = _make_snap()
        m_ongoing["combatEnded"] = False
        m_ongoing["victory"] = False
        diff, reasons = diff_post_turn_states(p_ended, m_ongoing)
        self.assertTrue(diff)
        self.assertIn("combat_ended_diff", reasons)
        self.assertNotIn("victory_diff", reasons)

        # When both ended combat with opposite outcomes, victory_diff IS emitted
        m_lost = _make_snap()
        m_lost["combatEnded"] = True
        m_lost["victory"] = False
        diff2, reasons2 = diff_post_turn_states(p_ended, m_lost)
        self.assertTrue(diff2)
        self.assertIn("victory_diff", reasons2)

    def test_prioritize_buffers_before_queue_ready_and_reports_miss(self):
        daemon = WarmReplayDaemon(Path("."), "dotnet", 0, 60.0)
        job = BatchTurnJob(daemon, Path("r.json"), Path("m.pt"), Path("o.json"), 1, 24.0)
        # Early prioritize before queue_ready should buffer and return True
        self.assertTrue(job.prioritize(5, 2, 3))
        self.assertEqual(job.deferred_priorities, [(5, 2, 3)])
        # Once queue is ready, missing target returns False
        job.queue_ready = True
        self.assertFalse(job.prioritize(9, 9, 9))


if __name__ == "__main__":
    unittest.main()
