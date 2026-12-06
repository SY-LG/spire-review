"""Native v114 public observations, profile3 floor 7 and profile2's first removal."""

import base64
import json
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
import zlib

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "Analyzer"))
from review import display_vocab, shop_snapshot, shop_continuation
from unittest.mock import patch
from shop_branch import Unsupported, pack, removal_prompt, simulate, transition
from spire.proto import parse_frame
from spire.schema import H, OptionCol, Table, Verb


class ShopBranchTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        fixture = json.loads((ROOT / "Tests/fixtures/v114-shop-public.json").read_bytes())

        def decode(key):
            return [
                parse_frame(zlib.decompress(base64.b64decode(x)), verify_hashes=True) for x in fixture[key]
            ]

        cls.store = decode("purchases")
        cls.actual = fixture["actualRows"]
        cls.prompt = decode("removal")
        cls.removal_row = fixture["removalRow"]
        cls.selection_row = fixture["selectionRow"]
        cls.costs = cls.store[0].tables[Table.OPTIONS][:, OptionCol.PRICE]

    def assert_native(self, raw, native):
        # Capture duration and sequence number can differ across independent executions.
        actual = parse_frame(raw, verify_hashes=True).words.copy()
        expected = native.words.copy()
        for field in (H.HOST_US, H.STEP_ID):
            actual[field] = expected[field]
        self.assertTrue((actual == expected).all())

    def test_recorded_purchases(self):
        for before, choice, after in zip(self.store, self.actual, self.store[1:]):
            with self.subTest(step=before.step_id):
                self.assert_native(transition(before, choice, display_vocab(), self.costs), after)

    def test_divergent_branch_uses_its_own_state_until_exit(self):
        initial = self.store[0]
        game = "test"
        engine = SimpleNamespace(
            games={game: SimpleNamespace(history=None, cycle=None, pending_recommended=10)},
            ux_guard=SimpleNamespace(_ep={game: {"seen": [1]}}),
        )

        def infer(*, game, frame_bytes, prev_action, **kwargs):
            parsed = parse_frame(frame_bytes)
            snapshot = shop_snapshot(frame_bytes)
            self.assertEqual(prev_action, 10)
            self.assertEqual((snapshot["gold"], snapshot["belt"]), (403, {"0": "COLORLESS_POTION"}))
            engine.ux_guard._ep[game]["seen"].append(2)
            engine.games[game].pending_recommended = len(parsed.actions) - 1
            return {"ok": True}

        def reset(game):
            engine.games.pop(game, None)
            engine.ux_guard._ep.pop(game, None)

        engine.infer = infer
        engine.reset_game = reset
        with patch("review.observation") as decode:
            result = simulate(engine, game, initial.payload, display_vocab(), None, lambda _: None)
            decode.assert_not_called()
        self.assertEqual(result["status"], "complete")
        self.assertEqual(result["steps"][-1], {"verb": 13, "gold": 403})
        self.assertEqual(engine.games[game].pending_recommended, 10)
        self.assertEqual(engine.ux_guard._ep, {game: {"seen": [1]}})

    def test_recorded_restock_only_after_matching_purchase(self):
        frame = dict(kind="decision_frame", segment="a", floor=7, action=10, data=dict(kind="Shop", step=1))
        confirmed = dict(kind="room_confirmed", segment="a", floor=7, action=10)
        submit = dict(kind="room_submitted", segment="a", floor=7, action=11, data=dict(kind="Shop"))
        following = dict(frame, action=11, data=dict(kind="Shop", step=2))
        events = [frame, confirmed, submit, following]
        with patch("review.actual", return_value=({"status": "confirmed", "rows": [2]}, 1)), patch(
            "review.observation", return_value=b"restock"
        ) as decode:
            read = shop_continuation(events, 0, None, None, None, None)
            self.assertIsNone(read(1))
            decode.assert_not_called()
            self.assertEqual(read(2), b"restock")
            events.insert(2, dict(confirmed, kind="decision_gap"))
            self.assertIsNone(shop_continuation(events, 0, None, None, None, None)(2))

    def test_native_removal_prompt(self):
        self.assert_native(removal_prompt(self.prompt[0]), self.prompt[1])

    def test_native_removal_payment_and_deck(self):
        from spire.schema import ActionCol, CardCol

        start, prompt, after = self.prompt
        action = prompt.actions[self.selection_row]
        choice = prompt.tables[Table.CARDS][action[ActionCol.SRC_ROW]]
        raw = transition(
            start,
            self.removal_row,
            display_vocab(),
            start.tables[Table.OPTIONS][:, OptionCol.PRICE],
            remove=int(choice[CardCol.LINK_ROW]),
        )
        self.assert_native(raw, after)

    def test_courier_does_not_invent_restock(self):
        frame = self.store[0]
        tables = [t.copy() for t in frame.tables]
        tables[Table.RELICS][0, 3] = display_vocab().id("relic", "THE_COURIER")
        with_courier = parse_frame(pack(frame, tables))
        with self.assertRaisesRegex(Unsupported, "送货员补货"):
            transition(with_courier, self.actual[0], display_vocab(), self.costs)

    def test_discard_then_buy_in_freed_slot(self):
        full = self.store[-1]
        discard = next(i for i, a in enumerate(full.actions) if a[0] == Verb.DISCARD_POTION)
        raw = transition(full, discard, display_vocab(), self.costs)
        self.assertEqual(shop_snapshot(raw)["belt"], {"1": "COLORLESS_POTION"})
        after = parse_frame(raw)
        purchase = next(i for i, a in enumerate(after.actions) if a[0] == Verb.CHOOSE_OPTION and a[3] == 12)
        final = shop_snapshot(transition(after, purchase, display_vocab(), self.costs))
        self.assertEqual(final["belt"], {"0": "FYSH_OIL", "1": "COLORLESS_POTION"})
        self.assertEqual(final["gold"], 15)

    def test_deck_mirror_and_enchant_mutations(self):
        from shop_branch import apply_deck_mutation, deck_select_prompt
        from spire.schema import CardCol
        vocab = display_vocab()
        frame = self.store[0]
        deck_before = int(frame.tables[Table.SEATS][0, 18])  # DECK_COUNT
        prompt_raw = deck_select_prompt(frame, prompt_key=4, sel_min=1, sel_max=1, sel_flags=2)
        self.assertIsNotNone(prompt_raw)
        duped = parse_frame(apply_deck_mutation(frame, vocab, duplicate_link=0))
        self.assertEqual(int(duped.tables[Table.SEATS][0, 18]), deck_before + 1)

        sharp_id = vocab.id("enchantment", "SHARP")
        ench_prompt = deck_select_prompt(frame, prompt_key=9, sel_min=0, sel_max=3, sel_flags=6,
                                         allowed_types={"Attack"}, require_unenchanted=True,
                                         enchant_id=sharp_id, enchant_amount=3)
        self.assertIsNotNone(ench_prompt)
        ench_frame = parse_frame(apply_deck_mutation(frame, vocab, enchant_links=[0], enchant_id=sharp_id, enchant_amount=3))
        enchanted_rows = [r for r in ench_frame.tables[Table.CARDS] if int(r[CardCol.ZONE]) == 6 and int(r[CardCol.ENCHANT_ID]) == sharp_id]
        self.assertEqual(len(enchanted_rows), 1)
        self.assertEqual(int(enchanted_rows[0][CardCol.ENCHANT_AMOUNT]), 3)
