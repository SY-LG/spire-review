"""Configurable multi-worker turn-level combat diff analyzer with full state fingerprinting."""
import argparse
import base64
from concurrent.futures import ThreadPoolExecutor, as_completed
import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import threading
import time

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

from replay_daemon import (  # noqa: E402
    VENDOR,
    _NO_WINDOW,
    _hidden_startupinfo,
    ensure_probe_built,
    ensure_sandbox,
    find_dotnet,
)


def _card_sig(c: dict) -> tuple:
    return (c.get("card", ""), int(c.get("level", 0)), int(c.get("cost", 0)),
            c.get("enchant", ""), int(c.get("enchantAmount", 0)))


def _card_multiset(cards: list[dict]) -> list[tuple]:
    return sorted(_card_sig(c) for c in cards)


def diff_post_turn_states(player_snap: dict, model_snap: dict) -> tuple[bool, list[str]]:
    """Compare two post-turn snapshots across all gameplay-relevant dimensions."""
    reasons: list[str] = []
    p_end = bool(player_snap.get("combatEnded"))
    m_end = bool(model_snap.get("combatEnded"))
    if p_end != m_end:
        reasons.append("combat_ended_diff")
    if bool(player_snap.get("victory")) != bool(model_snap.get("victory")):
        reasons.append("victory_diff")

    ps = player_snap.get("state") or {}
    ms = model_snap.get("state") or {}

    if ps.get("hp") != ms.get("hp"):
        reasons.append(f"hp({ps.get('hp')}->{ms.get('hp')})")
    if ps.get("maxHp") != ms.get("maxHp"):
        reasons.append(f"maxHp({ps.get('maxHp')}->{ms.get('maxHp')})")
    if ps.get("gold") != ms.get("gold"):
        reasons.append(f"gold({ps.get('gold')}->{ms.get('gold')})")
    if not (p_end and m_end):
        if ps.get("block") != ms.get("block"):
            reasons.append(f"block({ps.get('block')}->{ms.get('block')})")
        if ps.get("stars") != ms.get("stars"):
            reasons.append("stars")
        if ps.get("orbCapacity") != ms.get("orbCapacity") or ps.get("orbs") != ms.get("orbs"):
            reasons.append("orbs")
        if ps.get("powers") != ms.get("powers"):
            reasons.append("player_powers")
        if ps.get("allies") != ms.get("allies"):
            reasons.append("allies")
        if ps.get("enemies") != ms.get("enemies"):
            reasons.append("enemies")

    if ps.get("potions") != ms.get("potions"):
        reasons.append("potions")
    if ps.get("relics") != ms.get("relics"):
        reasons.append("relics")
    if ps.get("deck") != ms.get("deck"):
        reasons.append("deck")

    if not (p_end and m_end):
        p_draw = [_card_sig(c) for c in (ps.get("drawPile") or [])]
        m_draw = [_card_sig(c) for c in (ms.get("drawPile") or [])]
        if p_draw != m_draw:
            if sorted(p_draw) == sorted(m_draw):
                reasons.append("drawPile_order")
            else:
                reasons.append("drawPile")
        p_hand = [_card_sig(c) for c in (ps.get("hand") or [])]
        m_hand = [_card_sig(c) for c in (ms.get("hand") or [])]
        if p_hand != m_hand:
            reasons.append("hand")
        p_disc = [_card_sig(c) for c in (ps.get("discardPile") or [])]
        m_disc = [_card_sig(c) for c in (ms.get("discardPile") or [])]
        if p_disc != m_disc:
            if sorted(p_disc) == sorted(m_disc):
                reasons.append("discardPile_order")
            else:
                reasons.append("discardPile")
        if _card_multiset(ps.get("exhaustPile") or []) != _card_multiset(ms.get("exhaustPile") or []):
            reasons.append("exhaustPile")

    return (len(reasons) > 0, reasons)


class HeadlessWorkerSlot:
    """One persistent muted headless Godot worker with isolated APPDATA/userdir."""

    def __init__(self, slot_id: int, game_copy: Path, engine, infer_lock: threading.Lock, reset_flags: int, time_scale: float):
        self.slot_id = slot_id
        self.game_copy = game_copy
        self.engine = engine
        self.infer_lock = infer_lock
        self.reset_flags = reset_flags
        self.time_scale = time_scale
        self.game_key = f"batch_w{slot_id}"

        self.listen_sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.listen_sock.bind(("127.0.0.1", 0))
        self.listen_sock.listen(1)
        self.listen_sock.settimeout(45.0)
        self.port = self.listen_sock.getsockname()[1]

        self.tmp = tempfile.TemporaryDirectory(prefix=f"SpireReviewBatchW{slot_id}-")
        tmp_path = Path(self.tmp.name)
        userdir = tmp_path / "roaming" / "SpireReviewWorker"
        settings = userdir / "default" / "1" / "settings.save"
        settings.parent.mkdir(parents=True, exist_ok=True)
        settings.write_text(json.dumps({
            "schema_version": 8,
            "mod_settings": {"mods_enabled": True},
            "volume_master": 0.0,
            "volume_sfx": 0.0,
            "volume_bgm": 0.0,
            "volume_ambience": 0.0,
        }), encoding="utf-8")

        env = dict(
            os.environ,
            APPDATA=str(userdir.parent),
            LOCALAPPDATA=str(tmp_path / "local"),
            SPIRE_REVIEW_REPLAY_USERDIR=userdir.as_posix(),
            SPIRE_REVIEW_WORKER_SERVER=f"127.0.0.1:{self.port}",
            SPIRE_REVIEW_TIME_SCALE=str(self.time_scale),
        )
        env.pop("SPIRE_REVIEW_EXECUTION_FRAMES", None)
        env.pop("SPIRE_REVIEW_MODEL_SERVER", None)

        log_path = tmp_path / "worker.log"
        cmd = [
            str(game_copy / "SlayTheSpire2.exe"),
            "--headless",
            "--audio-driver", "Dummy",
            "--force-steam=off",
            "--path", str(game_copy),
            "--log-file", str(log_path),
            "--script", str(game_copy / "probe_worker.gd"),
        ]
        self.proc = subprocess.Popen(
            cmd, cwd=game_copy, env=env,
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            creationflags=_NO_WINDOW, startupinfo=_hidden_startupinfo(),
        )
        conn, _ = self.listen_sock.accept()
        conn.settimeout(90.0)
        self.sock = conn
        self.rfile = conn.makefile("r", encoding="utf-8")
        self.wfile = conn.makefile("w", encoding="utf-8")
        ready = self.rfile.readline()
        if not ready or json.loads(ready).get("type") != "ready":
            self.close()
            raise RuntimeError(f"Worker slot {slot_id} failed to signal ready")

    def run_task(self, mcr: Path, from_turn: int, max_turns: int) -> dict:
        out_tmp = Path(self.tmp.name) / f"out_{int(time.time() * 1000)}_{from_turn}.json"
        with self.infer_lock:
            self.engine.reset_game(self.game_key)
        payload = {
            "type": "run",
            "mcr": mcr.resolve().as_posix(),
            "fromTurn": int(from_turn),
            "maxTurns": int(max_turns),
            "output": str(out_tmp),
            "resetFlags": self.reset_flags,
        }
        self.wfile.write(json.dumps(payload) + "\n")
        self.wfile.flush()

        while True:
            line = self.rfile.readline()
            if not line:
                raise RuntimeError(f"Worker slot {self.slot_id} disconnected")
            msg = json.loads(line)
            mtype = msg.get("type")
            if mtype == "infer":
                try:
                    frame_bytes = base64.b64decode(msg["frame"])
                    prev_action = msg.get("prevAction")
                    req_id = int(msg.get("step", 0))
                    with self.infer_lock:
                        resp = self.engine.infer(
                            req_id=req_id,
                            game=self.game_key,
                            frame_bytes=frame_bytes,
                            prev_action=-1 if prev_action is None else int(prev_action),
                        )
                        if not resp.get("ok"):
                            raise ValueError(resp.get("error", "inference failed"))
                        chosen = self.engine.games[self.game_key].pending_recommended
                    actions = [a for a in resp["actions"] if not a["banned"]]
                    actions.sort(key=lambda a: (a["row"] != chosen, -a["prob"]))
                    prob = next((a["prob"] for a in actions if a["row"] == chosen), 0.0)
                    reply = {
                        "row": int(chosen),
                        "pwin": float(resp["pwin"]),
                        "prob": float(prob),
                        "ranking": [int(a["row"]) for a in actions],
                    }
                except Exception as exc:
                    reply = {"error": str(exc)}
                self.wfile.write(json.dumps(reply) + "\n")
                self.wfile.flush()
            elif mtype == "done":
                if not msg.get("ok"):
                    raise RuntimeError(msg.get("error", "Worker job failed"))
                break

        data = json.loads(out_tmp.read_text(encoding="utf-8-sig"))
        out_tmp.unlink(missing_ok=True)
        return data

    def close(self):
        try:
            self.wfile.write('{"type":"quit"}\n')
            self.wfile.flush()
        except Exception:
            pass
        for obj in (self.rfile, self.wfile, self.sock, self.listen_sock):
            try:
                obj.close()
            except Exception:
                pass
        try:
            if self.proc.poll() is None:
                self.proc.terminate()
            self.proc.wait(timeout=4)
        except Exception:
            try:
                self.proc.kill()
            except Exception:
                pass
        try:
            self.tmp.cleanup()
        except Exception:
            pass


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", type=Path, help="Path to analyzed run report JSON")
    parser.add_argument("--model", required=True, type=Path)
    parser.add_argument("--game", default=Path(r"D:\Programs\Steam\steamapps\common\Slay the Spire 2"), type=Path)
    parser.add_argument("--dotnet", default=find_dotnet())
    parser.add_argument("--workers", type=int, default=2, help="Number of parallel headless workers (1-6)")
    parser.add_argument("--time-scale", type=float, default=24.0)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()

    workers_count = max(1, min(6, int(args.workers)))
    report = json.loads(args.report.read_text(encoding="utf-8-sig"))
    run_id = report["runId"]
    replays_dir = args.report.parent.parent / "replays" / run_id

    # Collect all combat turns and identify which turns have at least one step-level disagreement
    combat_turns: dict[tuple[int, int], set[int]] = {}
    diff_turns_by_combat: dict[tuple[int, int], set[int]] = {}
    for s in report.get("steps") or []:
        if s.get("kind") != "Combat" or not s.get("turn"):
            continue
        fl = int(s.get("floor") or 0)
        cb = int(s.get("combat") or 0)
        tn = int(s["turn"])
        combat_turns.setdefault((fl, cb), set()).add(tn)
        if (s.get("status") == "analyzed" and s.get("agreesWithFirst") is False
                and s.get("equivalentChoice") != "identical_card"):
            diff_turns_by_combat.setdefault((fl, cb), set()).add(tn)

    total_combat_turns = sum(len(v) for v in combat_turns.values())
    work_combats = []
    for (fl, cb), dturns in sorted(diff_turns_by_combat.items()):
        mcr = replays_dir / f"floor{fl}-combat{cb}.mcr"
        if mcr.is_file():
            work_combats.append((fl, cb, mcr, sorted(dturns)))

    total_tasks = sum(1 + len(dturns) for _, _, _, dturns in work_combats)
    print(f"PROGRESS 0/{max(1, total_tasks)} 0 0 0 loading_model", file=sys.stderr, flush=True)

    if total_tasks == 0:
        out = {
            "runId": run_id,
            "status": "completed",
            "workers": workers_count,
            "totalCombatTurns": total_combat_turns,
            "checkedTurns": 0,
            "turnDiffCount": 0,
            "equivalentTurnsSaved": 0,
            "turns": [],
        }
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(out, ensure_ascii=False, indent=2), encoding="utf-8")
        print(json.dumps(out, ensure_ascii=False))
        return

    # Load model once and prepare shared sandbox
    sys.path.insert(0, str(VENDOR / "server"))
    from infer import AdvisorEngine, load_model, resolve_device
    model = load_model(args.model.resolve(), device=resolve_device("cpu"), vocab_dir=VENDOR / "vocab")
    engine = AdvisorEngine.from_loaded_model(model, ux_guard=True, allow_auto_switch=False)
    reset_flags = int(model.reset_flags)
    model_sha = hashlib.sha256(args.model.read_bytes()).hexdigest()

    ensure_probe_built(args.game, args.dotnet)
    game_copy = ensure_sandbox(args.game)
    # Fixed custom user dir name; each worker gets its own isolated APPDATA directory
    (game_copy / "override.cfg").write_text(
        '[application]\nconfig/use_custom_user_dir=true\nconfig/custom_user_dir_name="SpireReviewWorker"\n',
        encoding="utf-8",
    )

    print(f"PROGRESS 0/{total_tasks} 0 0 0 starting_workers", file=sys.stderr, flush=True)
    infer_lock = threading.Lock()
    slots: list[HeadlessWorkerSlot] = []
    try:
        with ThreadPoolExecutor(max_workers=workers_count) as boot_pool:
            futs = [
                boot_pool.submit(HeadlessWorkerSlot, i, game_copy, engine, infer_lock, reset_flags, args.time_scale)
                for i in range(workers_count)
            ]
            for fut in as_completed(futs):
                slots.append(fut.result())

        # Shared work queue across all ready worker slots
        slot_queue: list[HeadlessWorkerSlot] = list(slots)
        slot_cv = threading.Condition()

        def acquire_slot() -> HeadlessWorkerSlot:
            with slot_cv:
                while not slot_queue:
                    slot_cv.wait()
                return slot_queue.pop()

        def release_slot(sl: HeadlessWorkerSlot):
            with slot_cv:
                slot_queue.append(sl)
                slot_cv.notify()

        progress_lock = threading.Lock()
        done_tasks = 0
        t_start = time.monotonic()
        baselines: dict[tuple[int, int], dict] = {}
        turn_results: list[dict] = []

        def report_progress(fl: int, tn: int, stage: str):
            nonlocal done_tasks
            with progress_lock:
                done_tasks += 1
                elapsed = time.monotonic() - t_start
                rate = done_tasks / max(elapsed, 0.1)
                eta = int((total_tasks - done_tasks) / max(rate, 0.01))
                diffs_so_far = sum(1 for r in turn_results if r.get("isDiff"))
                print(f"PROGRESS {done_tasks}/{total_tasks} {fl} {tn} {diffs_so_far} {eta} {stage}",
                      file=sys.stderr, flush=True)

        def replace_broken_slot(broken: HeadlessWorkerSlot) -> HeadlessWorkerSlot:
            sid = broken.slot_id
            broken.close()
            new_slot = HeadlessWorkerSlot(sid, game_copy, engine, infer_lock, reset_flags, args.time_scale)
            with progress_lock:
                if broken in slots:
                    slots.remove(broken)
                slots.append(new_slot)
            return new_slot

        def run_baseline(fl: int, cb: int, mcr: Path):
            sl = acquire_slot()
            try:
                res = sl.run_task(mcr, from_turn=0, max_turns=0)
                baselines[(fl, cb)] = res.get("baselinePostTurns") or {}
            except Exception as exc:
                print(f"WARN baseline floor={fl} combat={cb} failed: {exc}", file=sys.stderr, flush=True)
                try:
                    sl = replace_broken_slot(sl)
                except Exception:
                    pass
            finally:
                release_slot(sl)
                report_progress(fl, 0, "baseline")

        def run_single_turn(fl: int, cb: int, mcr: Path, tn: int):
            sl = acquire_slot()
            try:
                res = sl.run_task(mcr, from_turn=tn, max_turns=1)
                base_map = baselines.get((fl, cb)) or {}
                p_snap = base_map.get(str(tn))
                m_snap = res.get("postTurnState")
                if p_snap and m_snap:
                    is_diff, reasons = diff_post_turn_states(p_snap, m_snap)
                else:
                    is_diff, reasons = True, ["missing_baseline"]
                t_actions = []
                for tentry in res.get("turns") or []:
                    if int(tentry.get("turn", 0)) == tn:
                        t_actions = tentry.get("actions") or []
                        break
                rec = {
                    "floor": fl,
                    "combat": cb,
                    "turn": tn,
                    "isDiff": is_diff,
                    "reasons": reasons,
                    "playerHpAfter": (p_snap or {}).get("state", {}).get("hp") if p_snap else None,
                    "modelHpAfter": (m_snap or {}).get("state", {}).get("hp") if m_snap else None,
                    "modelActions": t_actions,
                }
                with progress_lock:
                    turn_results.append(rec)
            except Exception as exc:
                print(f"WARN turn floor={fl} combat={cb} turn={tn} failed: {exc}", file=sys.stderr, flush=True)
                try:
                    sl = replace_broken_slot(sl)
                except Exception:
                    pass
            finally:
                release_slot(sl)
                report_progress(fl, tn, "turn")

        # Phase 1: run all combat baselines in parallel
        with ThreadPoolExecutor(max_workers=workers_count) as pool:
            base_futs = [pool.submit(run_baseline, fl, cb, mcr) for fl, cb, mcr, _ in work_combats]
            for fut in as_completed(base_futs):
                fut.result()

            # Phase 2: run all single-turn model takeovers in parallel
            turn_futs = [
                pool.submit(run_single_turn, fl, cb, mcr, tn)
                for fl, cb, mcr, dturns in work_combats
                for tn in dturns
            ]
            for fut in as_completed(turn_futs):
                fut.result()

        turn_results.sort(key=lambda r: (r["floor"], r["combat"], r["turn"]))
        diff_cnt = sum(1 for r in turn_results if r["isDiff"])
        eq_cnt = sum(1 for r in turn_results if not r["isDiff"])
        out = {
            "runId": run_id,
            "status": "completed",
            "workers": workers_count,
            "timeScale": args.time_scale,
            "elapsedSeconds": round(time.monotonic() - t_start, 2),
            "model": {"file": args.model.name, "sha256": model_sha},
            "totalCombatTurns": total_combat_turns,
            "checkedTurns": len(turn_results),
            "turnDiffCount": diff_cnt,
            "equivalentTurnsSaved": eq_cnt,
            "turns": turn_results,
        }
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(out, ensure_ascii=False, indent=2), encoding="utf-8")
        print(json.dumps({
            "status": "completed",
            "totalCombatTurns": total_combat_turns,
            "checkedTurns": len(turn_results),
            "turnDiffCount": diff_cnt,
            "equivalentTurnsSaved": eq_cnt,
            "elapsedSeconds": out["elapsedSeconds"],
        }, ensure_ascii=False))
    finally:
        for sl in slots:
            sl.close()


if __name__ == "__main__":
    main()
