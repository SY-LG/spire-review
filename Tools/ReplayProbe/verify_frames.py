"""Check one floor's pre-payment frames against its analyzed report and checkpoint."""
import argparse
import json
from collections import Counter
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "Analyzer"))
import review
from infer import load_model, resolve_device
from spire.schema import SeatCol, Table


def verify(frames, report, floor, model_path):
    ref = json.loads(report.read_text(encoding="utf-8"))
    if review.digest(model_path) != ref["model"]["sha256"]:
        raise ValueError("Checkpoint differs from the reference report")
    model = load_model(model_path, device=resolve_device("cpu"), vocab_dir=review.VENDOR / "vocab")
    steps = [s for s in ref["steps"] if s["floor"] == floor and s["kind"] == "Combat"
             and s.get("actual", {}).get("card")]
    if not steps or len({(s["segment"], s["combat"]) for s in steps}) != 1:
        raise ValueError("Expected one recorded combat on the selected floor")
    observations = [json.loads(line) for line in frames.read_text(encoding="utf-8").splitlines()]
    vocab_hash = json.loads((review.VENDOR / "vocab/catalog.json").read_text(encoding="utf-8"))["vocab_hash"]
    diffs = Counter()
    for seq, (obs, step) in enumerate(zip(observations, steps, strict=True), 1):
        selected = obs["rows"][obs["inputIndex"]]
        actual = step["actual"]
        old = step["rows"][actual["rows"][0]]
        if (obs["sequence"], obs["turn"], obs["card"], selected["instance"], selected["target"]) != (
                seq, step["turn"], actual["card"], old["instance"], old["targetId"]):
            raise ValueError(f"Action identity differs at frame {seq}")
        data = dict(step=seq, kind="Combat", rows=[dict(row, seat=0) for row in obs["rows"]])
        fmt = dict(schema=1, encoder=ref["encoderBaseline"], resetFlags=obs["resetFlags"],
                   vocabHash=vocab_hash & 0xffffffff,
                   catalogHash=model.catalog.hash & 0xffffffff)
        _, frame = review.decode(data, fmt, model, obs["frame"])
        seat = frame.table(Table.SEATS)[0]
        if tuple(seat[c] for c in (SeatCol.ENERGY, SeatCol.HP, SeatCol.BLOCK, SeatCol.HAND_COUNT)) != (
                obs["energy"], obs["hp"], obs["block"], len(obs["hand"])):
            raise ValueError(f"Encoded player state differs at frame {seq}")
        public = step["publicView"]
        for field in ("energy", "hp", "block", "hand"):
            if obs[field] != public[field]:
                diffs[field] += 1
        if obs["enemies"] != [{k: e[k] for k in ("target", "model", "hp", "block")} for e in public["enemies"]]:
            diffs["enemies"] += 1
        new_rows = [(r["verb"], r["slot"], r["instance"], r["target"]) for r in obs["rows"]]
        old_rows = [(r["verb"], r["source"], r["instance"], r["targetId"]) for r in step["rows"]]
        if new_rows != old_rows:
            diffs["legal_actions"] += 1
    gaps = [s for s in ref["steps"] if s["floor"] == floor and s["kind"] == "decision_gap"]
    return dict(report=report.name, floor=floor, verified=len(steps), public_view_differences=dict(diffs),
                original_gaps_on_floor=len(gaps))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("frames", type=Path)
    parser.add_argument("report", type=Path)
    parser.add_argument("--floor", type=int, required=True)
    parser.add_argument("--model", type=Path, required=True)
    args = parser.parse_args()
    print(json.dumps(verify(args.frames, args.report, args.floor, args.model)))
