import copy
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "Analyzer"))
from review import actual, analyze, resolve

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

    def test_dual_profiles_share_one_decision_sequence(self):
        self.events = resolve(FIXTURE.with_name("synthetic-dual.review.jsonl"))
        validated = analyze(self.events)["steps"]
        for step in validated:
            self.assertEqual(step["validatedProfiles"], [16775963, 134216475])
        for flags, tables in [(16775963, 27), (134216475, 32)]:
            self.model.model.reset_flags = flags
            self.model.model.allowed_n_tables = [tables]
            self.model.previous.clear()
            steps = self.steps()
            self.assertEqual([s["status"] for s in steps], ["analyzed", "analyzed"])
            self.assertTrue(all(s["observationResetFlags"] == flags for s in steps))
            self.assertEqual(self.model.previous, [-1, 1])
        first = next(e for e in self.events if e["kind"] == "decision_frame")
        first["data"]["observations"][0].update(bytes=None, error="simulated encode failure")
        self.assertEqual(self.steps()[0]["status"], "analyzed")
        self.assertIn("simulated encode failure", analyze(self.events)["steps"][0]["reason"])
        first["data"]["observations"].pop()
        self.assertEqual(self.steps()[0]["status"], "unavailable")

    def test_v21_character_profiles(self):
        import json
        from review import SUPPORTED_CHARACTERS, decode, observation, supports_model_run
        from spire.schema import H, SeatCol, Table
        source = self.frames[0]["data"]
        fmt = dict(self.events[1]["data"])
        samples = json.loads(FIXTURE.with_name("v21-release-frames.json").read_text())
        for role in ("SILENT", "DEFECT", "REGENT", "NECROBINDER", "IRONCLAD", "FOOL"):
            self.assertIn(role, SUPPORTED_CHARACTERS)
            header = dict(character=role, mode="Standard", custom=True, ascension=10, modifiers=[])
            self.assertTrue(supports_model_run(header))
            self.assertFalse(supports_model_run({**header, "modifiers": ["test"]}))
            self.assertFalse(supports_model_run({**header, "ascension": 9}))
        for role, flags, tables, seat_id in [("SILENT", 795, 20, 10), ("DEFECT", 6939, 21, 2)]:
            self.model.model.reset_flags = flags
            self.model.model.allowed_n_tables = [tables]
            data = {**source, "observations": [{"resetFlags": flags, "bytes": samples[role]}]}
            selected = {}
            raw = observation(data, {**fmt, "profiles": [flags]}, self.model.model, selected)
            _, frame = decode(data, {**fmt, "resetFlags": flags}, self.model.model, samples[role])
            self.assertEqual(frame.header[H.N_TABLES], tables)
            self.assertEqual(frame.tables[Table.SEATS][0, SeatCol.CHARACTER_ID], seat_id)
            self.assertEqual(selected["observationResetFlags"], flags)
            self.assertTrue(raw)

    def test_actual_action_and_grouped_selection(self):
        play, selection = self.steps()
        self.assertEqual(self.model.previous, [-1, 1])
        self.assertFalse(play["agreesWithFirst"])
        self.assertEqual(selection["actual"]["rows"], [1, 0])
        self.assertEqual(len(selection["candidatePriority"]), 2)
        self.assertNotIn("agreesWithFirst", selection)

    def test_payment_frame_uses_execution_view_and_one_completed_action(self):
        play = self.frames[0]
        play["data"].update(capturePoint="before_payment", executionView={"energy": 2})
        submit = next(e for e in self.events if e["kind"] == "submitted")
        submit["data"]["view"] = {"energy": 3}
        self.events.remove(play)
        pos = self.events.index(submit) + 1
        def mark(kind):
            return {**submit, "kind": kind, "data": {}}
        self.events[pos:pos] = [mark("accepted"), mark("execution_started"), play]
        self.events[-1:-1] = [mark("paused_for_choice"), mark("resumed"), mark("execution_returned")]
        first, choice = self.steps()
        self.assertEqual(first["actual"]["status"], "confirmed")
        self.assertEqual(first["publicView"]["energy"], 2)
        self.assertEqual(choice["actual"]["status"], "confirmed_selection")
        self.events.pop(-2)
        self.assertEqual(self.steps()[0]["actual"]["status"], "unconfirmed_execution")
        self.events.insert(-1, mark("cancelled"))
        self.assertEqual(self.steps()[0]["actual"]["status"], "rejected_cancelled_or_faulted")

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

    def test_treasure_actions_require_matching_vote_and_confirmation(self):
        for name, verb, ordinal in [("OpenChest", 14, None), ("ChooseOption", 11, 1),
                                     ("Skip", 10, None), ("Proceed", 13, None)]:
            with self.subTest(name=name):
                row = dict(verb=verb, source=ordinal, label="test relic" if ordinal == 1 else name)
                frame = dict(segment="solo", action=1, data=dict(kind="Treasure", roomInput=True,
                             input=name, status="matched_input", inputIndex=0, rows=[row]))
                trace = [(1, dict(kind="room_submitted", data=dict(kind="Treasure", verb=name, ordinal=ordinal)))]
                actions = {("solo", 1): trace}
                self.assertEqual(actual(frame, actions, {})[0]["status"], "unconfirmed_execution")
                trace.append((3, dict(kind="room_confirmed")))
                result, pos = actual(frame, actions, {})
                self.assertEqual((result["rows"], pos), ([0], 3))
                if ordinal is not None:
                    row["source"] = 0
                    self.assertEqual(actual(frame, actions, {})[0]["status"], "action_mismatch")
                trace.append((4, dict(kind="cancelled")))
                self.assertNotIn("rows", actual(frame, actions, {})[0])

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

    def test_map_arrival_is_used_only_by_the_next_decision(self):
        for arrival, confirmed in [((0, 5, 2, 3), True), ((0, 5, 2, 4), False),
                                   ((1, 5, 2, 3), False), ((0, 6, 2, 3), False)]:
            with self.subTest(arrival=arrival):
                self.events = resolve(FIXTURE.with_name("synthetic-rooms.review.jsonl"))
                self.events.pop(4)  # no explicit confirmation of the map vote
                self.events[5]["floor"] = 5
                self.model.previous.clear()
                with patch("review.map_destination", return_value=(2, 3)), patch(
                    "review.public_location", side_effect=[(0, 4, 1, 2), arrival]
                ):
                    steps = self.steps()
                self.assertEqual(steps[0]["actual"]["status"], "confirmed" if confirmed else "unconfirmed_execution")
                self.assertEqual(self.model.previous[:2], [-1, 1 if confirmed else -1])

    def test_deck_index_shift(self):
        self.events = resolve(FIXTURE.with_name("synthetic-rooms.review.jsonl"))
        result = next(e for e in self.events if e["kind"] == "choice_result")
        result["data"]["stableDeck"] = False
        self.assertEqual(self.steps()[2]["actual"]["status"], "deck_changed_during_selection")

    def test_potion_requires_matching_slot_target_and_completed_use(self):
        from review import index_events
        key = dict(segment="example", action=12)
        identity = dict(potion="POWER_POTION", slot=1, target=0)
        events = [dict(**key, kind=k, data=data) for k, data in [
            ("submitted", dict(**identity, type="UsePotionAction")), ("accepted", {}),
            ("execution_started", {}), ("potion_committed", dict(identity)), ("execution_returned", {})]]
        frame = dict(**key, data=dict(kind="Combat", input="UsePotion", status="matched_input", inputIndex=0,
            rows=[dict(verb=4, source=1, targetId=0, label="POWER_POTION")]))
        def check():
            _, actions, choices = index_events(events)
            return actual(frame, actions, choices)[0]["status"]
        self.assertEqual(check(), "confirmed")
        events[3]["data"]["slot"] = 0
        self.assertEqual(check(), "potion_or_target_mismatch")
        events.pop()
        self.assertEqual(check(), "unconfirmed_execution")
        events.append(dict(**key, kind="cancelled", data={}))
        self.assertEqual(check(), "rejected_cancelled_or_faulted")

    def test_wrong_target_and_ambiguous_result(self):
        self.frames[0]["data"]["rows"][1]["targetId"] = 123
        self.events.insert(-1, next(e for e in self.events if e["kind"] == "choice_result"))
        play, choice = self.steps()
        self.assertEqual(play["actual"]["status"], "card_or_target_mismatch")
        self.assertEqual(choice["actual"]["status"], "missing_or_ambiguous_result")

    def test_combat_equivalence_identical_and_reordered(self):
        from review import annotate_combat_equivalence
        steps = [
            {
                "kind": "Combat", "segment": "s1", "combat": 1, "turn": 1, "status": "analyzed",
                "agreesWithFirst": False, "recommendedRow": 1,
                "actual": {"status": "confirmed", "rows": [0]},
                "rows": [
                    {"verb": 3, "instance": 10, "targetId": 1},
                    {"verb": 3, "instance": 11, "targetId": 1},
                ],
                "publicView": {"hand": [
                    {"instance": 10, "card": "STRIKE_IRONCLAD", "level": 0},
                    {"instance": 11, "card": "STRIKE_IRONCLAD", "level": 0},
                ]},
            },
            {
                "kind": "Combat", "segment": "s1", "combat": 1, "turn": 2, "status": "analyzed",
                "agreesWithFirst": False, "recommendedRow": 1,
                "actual": {"status": "confirmed", "rows": [0]},
                "rows": [
                    {"verb": 3, "instance": 20, "targetId": 1},
                    {"verb": 3, "instance": 21, "targetId": None},
                ],
                "publicView": {"hand": [
                    {"instance": 20, "card": "STRIKE_IRONCLAD", "level": 0},
                    {"instance": 21, "card": "DEFEND_IRONCLAD", "level": 0},
                ]},
            },
            {
                "kind": "Combat", "segment": "s1", "combat": 1, "turn": 2, "status": "analyzed",
                "agreesWithFirst": True, "recommendedRow": 0,
                "actual": {"status": "confirmed", "rows": [0]},
                "rows": [{"verb": 3, "instance": 21, "targetId": None}],
                "publicView": {"hand": [{"instance": 21, "card": "DEFEND_IRONCLAD", "level": 0}]},
            },
        ]
        annotate_combat_equivalence(steps)
        self.assertEqual(steps[0].get("equivalentChoice"), "identical_card")
        self.assertEqual(steps[1].get("equivalentChoice"), "same_turn_reordered")
        self.assertEqual(steps[1].get("playedLaterAtStep"), 3)
        self.assertNotIn("equivalentChoice", steps[2])


if __name__ == "__main__":
    unittest.main()
