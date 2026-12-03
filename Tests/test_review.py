import copy
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "Analyzer"))
from review import analyze, resolve

FIXTURE = ROOT / "Tests" / "fixtures" / "synthetic-combat.review.jsonl"


class Engine:
    def __init__(self, fmt):
        self.model = SimpleNamespace(reset_flags=fmt["resetFlags"], allowed_n_tables=[32],
                                     accepted_vocab_hashes={fmt["vocabHash"] - 2**32},
                                     catalog=SimpleNamespace(hash=fmt["catalogHash"]))
        self.previous = []
        self.games = {}

    def reset_game(self, game):
        self.games.pop(game, None)

    def infer(self, *, req_id, game, frame_bytes, prev_action):
        self.previous.append(prev_action)
        self.games[game] = SimpleNamespace(pending_recommended=0)
        return dict(ok=True, frame_character="NECROBINDER", actions=[
            dict(row=0, prob=.7, banned=False), dict(row=1, prob=.3, banned=False)],
            trackers_reset=False, pwin=.58, ux_guard_event=None, ux_guard_reason=None)


class OfflineReviewTest(unittest.TestCase):
    def setUp(self):
        self.events = resolve(FIXTURE)
        self.model = Engine(self.events[1]["data"])
        self.frames = [e for e in self.events if e["kind"] == "decision_frame"]

    def steps(self):
        return [s for s in analyze(self.events, self.model)["steps"] if "step" in s]

    def test_actual_action_and_grouped_selection(self):
        play, selection = self.steps()
        self.assertEqual(self.model.previous, [-1, 1])
        self.assertFalse(play["agreesWithFirst"])
        self.assertEqual(selection["actual"]["rows"], [1, 0])
        self.assertEqual(len(selection["candidatePriority"]), 2)
        self.assertNotIn("agreesWithFirst", selection)

    def test_gap_and_unconfirmed_action(self):
        self.events.insert(self.events.index(self.frames[1]), dict(kind="decision_gap"))
        self.steps()
        self.assertEqual(self.model.previous, [-1, -1])
        self.events = [e for e in self.events if e["kind"] not in ("decision_gap", "play_committed")]
        self.assertEqual(self.steps()[0]["actual"]["status"], "unconfirmed_execution")
        self.assertEqual(self.model.previous[-2:], [-1, -1])

    def test_unfinished_and_incompatible(self):
        ending = self.events.pop()
        self.assertEqual([s["status"] for s in self.steps()], ["combat_unfinished"] * 2)
        self.events.append(ending)
        self.model.model.reset_flags += 1
        self.assertEqual([s["status"] for s in self.steps()], ["unavailable"] * 2)
        self.assertEqual(self.model.previous, [])

    def test_multiselect_resets_before_next_input(self):
        from spire.proto import parse_frame
        from spire.schema import H
        import base64
        import struct
        third = copy.deepcopy(self.frames[0])
        raw = bytearray(base64.b64decode(third["data"]["bytes"]))
        struct.pack_into("<i", raw, 4 * H.STEP_ID, 3)
        self.assertEqual(parse_frame(raw).step_id, 3)
        third["data"].update(step=3, bytes=base64.b64encode(raw).decode())
        self.events.insert(-1, third)
        self.steps()
        self.assertEqual(self.model.previous, [-1, 1, -1])

    def test_room_chain_and_grid(self):
        self.events = resolve(FIXTURE.with_name("synthetic-rooms.review.jsonl"))
        steps = self.steps()
        self.assertEqual([s["kind"] for s in steps], ["Map", "Event", "CardSelect", "Shop", "Rest", "Reward", "CardReward"])
        self.assertEqual(steps[2]["actual"]["instances"], [21])
        self.assertEqual(steps[3]["actual"]["status"], "room_declined")
        self.assertNotIn("agreesWithFirst", steps[3])
        self.assertEqual(self.model.previous, [-1, 1, 1, 1, -1, 1, 1])

    def test_room_requires_postgame_boundary_and_unique_confirmation(self):
        self.events = resolve(FIXTURE.with_name("synthetic-rooms.review.jsonl"))
        end = self.events.pop()
        self.assertTrue(all(s["status"] == "awaiting_combat_or_run_end" for s in self.steps()))
        self.events.append(end)
        outcome = next(e for e in self.events if e["kind"] == "room_confirmed")
        self.events.insert(self.events.index(outcome), copy.deepcopy(outcome))
        self.assertEqual(self.steps()[0]["actual"]["status"], "unconfirmed_execution")

    def test_deck_index_shift(self):
        self.events = resolve(FIXTURE.with_name("synthetic-rooms.review.jsonl"))
        result = next(e for e in self.events if e["kind"] == "choice_result")
        result["data"]["stableDeck"] = False
        self.assertEqual(self.steps()[2]["actual"]["status"], "deck_changed_during_selection")

    def test_wrong_target_and_ambiguous_result(self):
        self.frames[0]["data"]["rows"][1]["targetId"] = 123
        self.events.insert(-1, next(e for e in self.events if e["kind"] == "choice_result"))
        play, choice = self.steps()
        self.assertEqual(play["actual"]["status"], "card_or_target_mismatch")
        self.assertEqual(choice["actual"]["status"], "missing_or_ambiguous_result")


if __name__ == "__main__":
    unittest.main()
