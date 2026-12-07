import sys
from pathlib import Path
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Analyzer"))
from batch_turn_replay import diff_post_turn_states  # noqa: E402


def _make_snap(**overrides):
    state = {
        "hp": 50,
        "maxHp": 66,
        "block": 0,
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


class BatchTurnDiffTest(unittest.TestCase):
    def test_identical_states_not_diff(self):
        diff, reasons = diff_post_turn_states(_make_snap(), _make_snap())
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


if __name__ == "__main__":
    unittest.main()
