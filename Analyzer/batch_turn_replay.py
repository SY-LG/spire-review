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
        if ps.get("energy") != ms.get("energy"):
            reasons.append(f"energy({ps.get('energy')}->{ms.get('energy')})")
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

        # Dynamic priority work scheduler with streaming saves and baseline-first dependency
        existing_turns: dict[tuple[int, int, int], dict] = {}
        if args.output.is_file():
            try:
                prev_doc = json.loads(args.output.read_text(encoding="utf-8-sig"))
                if prev_doc.get("runId") == run_id:
                    for item in prev_doc.get("turns") or []:
                        if item.get("status", "ok") == "ok" and "missing_baseline" not in (item.get("reasons") or []):
                            existing_turns[(int(item["floor"]), int(item["combat"]), int(item["turn"]))] = item
            except Exception:
                pass

        mcr_by_combat = {(fl, cb): mcr for fl, cb, mcr, _ in work_combats}
        pending_turns: list[tuple[int, int, int]] = [
            (fl, cb, tn)
            for fl, cb, _, dturns in work_combats
            for tn in dturns
            if (fl, cb, tn) not in existing_turns
        ]
        # Track per-combat baseline state: "none" | "running" | "done" | "failed"
        baseline_state: dict[tuple[int, int], str] = {}
        baselines: dict[tuple[int, int], dict] = {}
        turn_results: dict[tuple[int, int, int], dict] = dict(existing_turns)

        needed_combats = {(fl, cb) for fl, cb, _ in pending_turns}
        total_tasks = len(needed_combats) + len(pending_turns)
        done_tasks = 0
        t_start = time.monotonic()

        sched_lock = threading.Lock()
        sched_cv = threading.Condition(sched_lock)
        priority_combats: list[tuple[int, int]] = []
        priority_turns: list[tuple[int, int, int]] = []
        active_workers = 0

        def write_snapshot(final_status: str):
            ordered = [turn_results[k] for k in sorted(turn_results.keys())]
            diff_cnt = sum(1 for r in ordered if r.get("isDiff") and r.get("status", "ok") == "ok")
            eq_cnt = sum(1 for r in ordered if not r.get("isDiff") and r.get("status", "ok") == "ok")
            payload = {
                "runId": run_id,
                "status": final_status,
                "workers": workers_count,
                "timeScale": args.time_scale,
                "elapsedSeconds": round(time.monotonic() - t_start, 2),
                "model": {"file": args.model.name, "sha256": model_sha},
                "totalCombatTurns": total_combat_turns,
                "checkedTurns": len(ordered),
                "turnDiffCount": diff_cnt,
                "equivalentTurnsSaved": eq_cnt,
                "turns": ordered,
            }
            args.output.parent.mkdir(parents=True, exist_ok=True)
            tmp_out = args.output.with_suffix(".json.tmp")
            tmp_out.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
            os.replace(tmp_out, args.output)
            return payload

        def stdin_listener():
            try:
                for raw_line in sys.stdin:
                    parts = raw_line.strip().split()
                    if not parts:
                        continue
                    cmd = parts[0].upper()
                    with sched_cv:
                        if cmd == "PRIORITIZE_TURN" and len(parts) >= 4:
                            fl, cb, tn = int(parts[1]), int(parts[2]), int(parts[3])
                            key = (fl, cb, tn)
                            if key in pending_turns:
                                pending_turns.remove(key)
                                pending_turns.insert(0, key)
                            if (fl, cb) in needed_combats and (fl, cb) not in priority_combats:
                                priority_combats.insert(0, (fl, cb))
                            if key not in priority_turns:
                                priority_turns.insert(0, key)
                            sched_cv.notify_all()
                        elif cmd == "PRIORITIZE_COMBAT" and len(parts) >= 3:
                            fl, cb = int(parts[1]), int(parts[2])
                            matching = [k for k in pending_turns if k[0] == fl and k[1] == cb]
                            for k in reversed(matching):
                                pending_turns.remove(k)
                                pending_turns.insert(0, k)
                            if (fl, cb) in needed_combats and (fl, cb) not in priority_combats:
                                priority_combats.insert(0, (fl, cb))
                            sched_cv.notify_all()
            except Exception:
                pass

        threading.Thread(target=stdin_listener, daemon=True).start()

        def emit_progress(fl: int, tn: int, stage: str):
            elapsed = time.monotonic() - t_start
            rate = done_tasks / max(elapsed, 0.1)
            eta = int(max(0, total_tasks - done_tasks) / max(rate, 0.01))
            diffs_so_far = sum(1 for r in turn_results.values() if r.get("isDiff") and r.get("status", "ok") == "ok")
            print(f"PROGRESS {done_tasks}/{max(1, total_tasks)} {fl} {tn} {diffs_so_far} {eta} {stage}",
                  file=sys.stderr, flush=True)

        def replace_broken_slot(broken: HeadlessWorkerSlot) -> HeadlessWorkerSlot:
            sid = broken.slot_id
            broken.close()
            new_slot = HeadlessWorkerSlot(sid, game_copy, engine, infer_lock, reset_flags, args.time_scale)
            with sched_lock:
                if broken in slots:
                    slots.remove(broken)
                slots.append(new_slot)
            return new_slot

        def next_task():
            """Pick next ready task: prioritize baseline for priority_combats, then ready priority turns, then ready turns."""
            while True:
                # 1. Any priority combat whose baseline hasn't started yet
                for cb_key in list(priority_combats):
                    st = baseline_state.get(cb_key, "none")
                    if st == "none" and cb_key in needed_combats:
                        baseline_state[cb_key] = "running"
                        return ("baseline", cb_key[0], cb_key[1], 0)
                # 2. Any pending turn whose combat baseline is already done (priority turns are at the front of pending_turns)
                for idx, (fl, cb, tn) in enumerate(pending_turns):
                    st = baseline_state.get((fl, cb), "none")
                    if st == "done":
                        pending_turns.pop(idx)
                        return ("turn", fl, cb, tn)
                    if st == "failed":
                        pending_turns.pop(idx)
                        return ("skip_no_baseline", fl, cb, tn)
                # 3. Any combat with pending turns whose baseline hasn't started yet
                for fl, cb, _ in pending_turns:
                    if baseline_state.get((fl, cb), "none") == "none":
                        baseline_state[(fl, cb)] = "running"
                        return ("baseline", fl, cb, 0)
                # 4. If nothing left pending, done; otherwise wait for a running baseline to finish
                if not pending_turns:
                    return None
                if active_workers == 0:
                    return None
                sched_cv.wait(timeout=1.0)

        def worker_loop(sl: HeadlessWorkerSlot):
            nonlocal done_tasks, active_workers
            while True:
                with sched_cv:
                    task = next_task()
                    if task is None:
                        return
                    active_workers += 1
                kind, fl, cb, tn = task
                mcr = mcr_by_combat[(fl, cb)]
                try:
                    if kind == "baseline":
                        ok = False
                        for attempt in range(2):
                            try:
                                res = sl.run_task(mcr, from_turn=0, max_turns=0)
                                bmap = res.get("baselinePostTurns") or {}
                                if bmap:
                                    with sched_cv:
                                        baselines[(fl, cb)] = bmap
                                        baseline_state[(fl, cb)] = "done"
                                    ok = True
                                    break
                            except Exception as exc:
                                print(f"WARN baseline floor={fl} combat={cb} attempt={attempt + 1} failed: {exc}",
                                      file=sys.stderr, flush=True)
                                try:
                                    sl = replace_broken_slot(sl)
                                except Exception:
                                    break
                        if not ok:
                            with sched_cv:
                                baseline_state[(fl, cb)] = "failed"
                        with sched_cv:
                            done_tasks += 1
                            emit_progress(fl, 0, "baseline")
                            sched_cv.notify_all()
                    elif kind == "skip_no_baseline":
                        with sched_cv:
                            turn_results[(fl, cb, tn)] = {
                                "floor": fl,
                                "combat": cb,
                                "turn": tn,
                                "status": "baseline_failed",
                                "isDiff": False,
                                "reasons": ["baseline_failed"],
                                "playerHpAfter": None,
                                "modelHpAfter": None,
                                "modelActions": [],
                            }
                            done_tasks += 1
                            write_snapshot("running")
                            emit_progress(fl, tn, "turn")
                    else:
                        try:
                            res = sl.run_task(mcr, from_turn=tn, max_turns=1)
                            base_map = baselines.get((fl, cb)) or {}
                            p_snap = base_map.get(str(tn))
                            m_snap = res.get("postTurnState")
                            run_status = res.get("status")
                            if run_status not in ("completed", "turn_completed"):
                                is_diff, reasons = False, [f"replay_{run_status or 'aborted'}"]
                                status_str = "aborted"
                            elif p_snap and m_snap:
                                is_diff, reasons = diff_post_turn_states(p_snap, m_snap)
                                status_str = "ok"
                            else:
                                is_diff, reasons = False, ["baseline_missing_turn"]
                                status_str = "baseline_failed"
                            t_actions = []
                            for tentry in res.get("turns") or []:
                                if int(tentry.get("turn", 0)) == tn:
                                    t_actions = tentry.get("actions") or []
                                    break
                            rec = {
                                "floor": fl,
                                "combat": cb,
                                "turn": tn,
                                "status": status_str,
                                "isDiff": is_diff,
                                "reasons": reasons,
                                "playerHpAfter": (p_snap or {}).get("state", {}).get("hp") if p_snap else None,
                                "modelHpAfter": (m_snap or {}).get("state", {}).get("hp") if m_snap else None,
                                "modelActions": t_actions,
                            }
                            with sched_cv:
                                turn_results[(fl, cb, tn)] = rec
                                done_tasks += 1
                                write_snapshot("running")
                                emit_progress(fl, tn, "turn")
                        except Exception as exc:
                            print(f"WARN turn floor={fl} combat={cb} turn={tn} failed: {exc}",
                                  file=sys.stderr, flush=True)
                            try:
                                sl = replace_broken_slot(sl)
                            except Exception:
                                pass
                            with sched_cv:
                                done_tasks += 1
                                emit_progress(fl, tn, "turn")
                finally:
                    with sched_cv:
                        active_workers -= 1
                        sched_cv.notify_all()

        with ThreadPoolExecutor(max_workers=len(slots)) as pool:
            futs = [pool.submit(worker_loop, sl) for sl in list(slots)]
            for fut in as_completed(futs):
                fut.result()

        out = write_snapshot("completed")
        print(json.dumps({
            "status": "completed",
            "totalCombatTurns": out["totalCombatTurns"],
            "checkedTurns": out["checkedTurns"],
            "turnDiffCount": out["turnDiffCount"],
            "equivalentTurnsSaved": out["equivalentTurnsSaved"],
            "elapsedSeconds": out["elapsedSeconds"],
        }, ensure_ascii=False))
    finally:
        for sl in slots:
            sl.close()


if __name__ == "__main__":
    main()
