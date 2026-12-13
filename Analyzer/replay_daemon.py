"""Unified persistent warm headless STS2 worker pool + cached PyTorch model daemon."""
import argparse
import base64
from collections import deque
from concurrent.futures import ThreadPoolExecutor
import ctypes
import hashlib
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import socketserver
import subprocess
import sys
import tempfile
import threading
import time

REPO = Path(__file__).resolve().parents[1]
WORKSPACE = REPO.parent
VENDOR = REPO / "vendor" / "spire-advisor"
PROBE_DIR = REPO / "Tools" / "ReplayProbe"
PROBE_NAME = "SpireReviewReplayProbe"

sys.path.insert(0, str(VENDOR / "server"))
sys.path.insert(0, str(Path(__file__).resolve().parent))
from version_compat import MIN_TURN_DIFF_VERSION, MOD_VERSION, version_gte  # noqa: E402

WORKER_SCRIPT = """extends SceneTree
func _initialize():
    call_deferred("start")
func start():
    if OS.get_user_data_dir().simplify_path() != OS.get_environment("SPIRE_REVIEW_REPLAY_USERDIR"):
        quit(2)
        return
    var game = load("res://scenes/game.tscn").instantiate()
    game.set("StartOnMainMenu", false)
    root.add_child(game)
    await create_timer(4.5).timeout
    var ts = OS.get_environment("SPIRE_REVIEW_TIME_SCALE").to_float()
    Engine.time_scale = ts if ts > 0.0 else 24.0
    var test = load("res://scenes/debug/multiplayer_test.tscn").instantiate()
    root.add_child(test)
"""


def app_data_dir() -> Path:
    d = Path(os.environ.get("LOCALAPPDATA", tempfile.gettempdir())) / "SpireReview"
    d.mkdir(parents=True, exist_ok=True)
    return d


def daemon_info_path() -> Path:
    return app_data_dir() / "daemon.json"


def find_dotnet() -> str:
    local = WORKSPACE / "tools" / "dotnet" / "dotnet.exe"
    return str(local) if local.is_file() else "dotnet"


def pid_alive(pid: int) -> bool:
    if pid <= 0:
        return False
    if os.name == "nt":
        SYNCHRONIZE = 0x00100000
        handle = ctypes.windll.kernel32.OpenProcess(SYNCHRONIZE, False, pid)
        if not handle:
            return False
        try:
            WAIT_TIMEOUT = 0x00000102
            res = ctypes.windll.kernel32.WaitForSingleObject(handle, 0)
            return res == WAIT_TIMEOUT
        finally:
            ctypes.windll.kernel32.CloseHandle(handle)
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def _hidden_startupinfo():
    if os.name != "nt":
        return None
    si = subprocess.STARTUPINFO()
    si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
    si.wShowWindow = 0  # SW_HIDE
    return si


def ensure_probe_built(game_dir: Path, dotnet: str):
    out_dll = PROBE_DIR / "bin" / "Release" / "net9.0" / f"{PROBE_NAME}.dll"
    if out_dll.is_file():
        dll_mtime = out_dll.stat().st_mtime
        sources = [*PROBE_DIR.glob("*.cs"), PROBE_DIR / f"{PROBE_NAME}.csproj"]
        if all(src.stat().st_mtime <= dll_mtime for src in sources if src.is_file()):
            return
    env = dict(os.environ)
    dotnet_home = WORKSPACE / "tools" / "dotnet-home"
    if dotnet_home.is_dir():
        env["DOTNET_CLI_HOME"] = str(dotnet_home)
    ref_dll = REPO / "Mod" / "obj" / "ref-game" / "sts2.dll"
    if not ref_dll.is_file():
        subprocess.run(
            [dotnet, "run", "--disable-build-servers", "-p:UseSharedCompilation=false",
             "--project", str(REPO / "Tools" / "PublicReference"), "-c", "Release",
             "--", str(game_dir / "data_sts2_windows_x86_64" / "sts2.dll"), str(ref_dll)],
            check=True, env=env, stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            creationflags=_NO_WINDOW, startupinfo=_hidden_startupinfo(),
        )
    subprocess.run(
        [dotnet, "build", "--disable-build-servers", "-p:UseSharedCompilation=false",
         str(PROBE_DIR / f"{PROBE_NAME}.csproj"), "-c", "Release",
         f"-p:GameDir={game_dir}"],
        check=True, env=env, stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        creationflags=_NO_WINDOW, startupinfo=_hidden_startupinfo(),
    )


def ensure_sandbox(game_dir: Path) -> Path:
    sandbox = app_data_dir() / "replay-sandbox"
    game_copy = sandbox / "game"
    src_release = (game_dir / "release_info.json").read_text(encoding="utf-8")
    dst_release_path = game_copy / "release_info.json"

    need_copy = not (game_copy / "SlayTheSpire2.exe").is_file() or not dst_release_path.is_file()
    if not need_copy and dst_release_path.read_text(encoding="utf-8") != src_release:
        need_copy = True

    if need_copy:
        if game_copy.exists():
            shutil.rmtree(game_copy)
        game_copy.mkdir(parents=True, exist_ok=True)
        for src in [*game_dir.glob("*.dll"), game_dir / "SlayTheSpire2.exe", game_dir / "SlayTheSpire2.pck",
                    game_dir / "release_info.json"]:
            shutil.copy2(src, game_copy)
        for name in ("data_sts2_windows_x86_64", "controller_config"):
            shutil.copytree(game_dir / name, game_copy / name)

    mods_dir = game_copy / "mods" / PROBE_NAME
    mods_dir.mkdir(parents=True, exist_ok=True)
    src_dll = PROBE_DIR / "bin" / "Release" / "net9.0" / f"{PROBE_NAME}.dll"
    dst_dll = mods_dir / f"{PROBE_NAME}.dll"

    def _same_file(a: Path, b: Path) -> bool:
        if not a.is_file() or not b.is_file():
            return False
        sa, sb = a.stat(), b.stat()
        return sa.st_size == sb.st_size and int(sa.st_mtime) == int(sb.st_mtime)

    if not _same_file(src_dll, dst_dll):
        try:
            shutil.copy2(src_dll, dst_dll)
        except PermissionError:
            if not dst_dll.is_file() or dst_dll.stat().st_size != src_dll.stat().st_size:
                raise
    src_json = PROBE_DIR / f"{PROBE_NAME}.json"
    dst_json = mods_dir / f"{PROBE_NAME}.json"
    if not _same_file(src_json, dst_json):
        shutil.copy2(src_json, dst_json)
    vocab_dst = mods_dir / "vocab"
    vocab_dst.mkdir(exist_ok=True)
    for name in ("vocab.json", "catalog.json"):
        s_v, d_v = VENDOR / "vocab" / name, vocab_dst / name
        if not _same_file(s_v, d_v):
            shutil.copy2(s_v, d_v)

    worker_gd = game_copy / "probe_worker.gd"
    if not worker_gd.is_file() or worker_gd.read_text(encoding="utf-8") != WORKER_SCRIPT:
        worker_gd.write_text(WORKER_SCRIPT, encoding="utf-8")
    override_cfg = game_copy / "override.cfg"
    override_text = '[application]\nconfig/use_custom_user_dir=true\nconfig/custom_user_dir_name="SpireReviewWorker"\n'
    if not override_cfg.is_file() or override_cfg.read_text(encoding="utf-8") != override_text:
        override_cfg.write_text(override_text, encoding="utf-8")
    return game_copy


class WorkerSlot:
    """One persistent muted headless Godot worker managed by the unified pool."""

    def __init__(self, slot_id: int, game_copy: Path, time_scale: float):
        self.slot_id = slot_id
        self.game_copy = game_copy
        self.time_scale = time_scale
        self.game_key = f"pool_w{slot_id}"
        self.alive = False

        self.listen_sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.listen_sock.bind(("127.0.0.1", 0))
        self.listen_sock.listen(1)
        self.listen_sock.settimeout(45.0)
        self.port = self.listen_sock.getsockname()[1]

        self.tmp = tempfile.TemporaryDirectory(prefix=f"SpireReviewPoolW{slot_id}-")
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

        cmd = [
            str(game_copy / "SlayTheSpire2.exe"),
            "--headless",
            "--audio-driver", "Dummy",
            "--force-steam=off",
            "--path", str(game_copy),
            "--log-file", str(tmp_path / "worker.log"),
            "--script", str(game_copy / "probe_worker.gd"),
        ]
        self.proc = subprocess.Popen(
            cmd, cwd=game_copy, env=env,
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            creationflags=_NO_WINDOW, startupinfo=_hidden_startupinfo(),
        )
        conn, _ = self.listen_sock.accept()
        conn.settimeout(45.0)
        self.sock = conn
        self.rfile = conn.makefile("r", encoding="utf-8")
        self.wfile = conn.makefile("w", encoding="utf-8")
        ready = self.rfile.readline()
        if not ready or json.loads(ready).get("type") != "ready":
            self.close()
            raise RuntimeError(f"Worker slot {slot_id} failed to signal ready")
        self.alive = True

    def execute(self, job_payload: dict, engine, infer_lock: threading.Lock, reset_flags: int, on_heartbeat=None) -> dict:
        out_tmp = Path(self.tmp.name) / f"out_{int(time.time() * 1000)}_{self.slot_id}.json"
        with infer_lock:
            engine.reset_game(self.game_key)
        payload = dict(job_payload, output=str(out_tmp), resetFlags=reset_flags)
        try:
            self.wfile.write(json.dumps(payload) + "\n")
            self.wfile.flush()
            while True:
                line = self.rfile.readline()
                if not line:
                    raise RuntimeError(f"Worker slot {self.slot_id} disconnected during job")
                msg = json.loads(line)
                mtype = msg.get("type")
                if mtype == "heartbeat":
                    if on_heartbeat:
                        on_heartbeat(msg)
                    continue
                if mtype == "infer":
                    if on_heartbeat:
                        on_heartbeat({"stage": "infer", "step": msg.get("step", 0)})
                    try:
                        frame_bytes = base64.b64decode(msg["frame"])
                        prev_action = msg.get("prevAction")
                        req_id = int(msg.get("step", 0))
                        with infer_lock:
                            resp = engine.infer(
                                req_id=req_id,
                                game=self.game_key,
                                frame_bytes=frame_bytes,
                                prev_action=-1 if prev_action is None else int(prev_action),
                            )
                            if not resp.get("ok"):
                                raise ValueError(resp.get("error", "inference failed"))
                            chosen = engine.games[self.game_key].pending_recommended
                        actions = [a for a in resp["actions"] if not a["banned"]]
                        actions.sort(key=lambda a: (a["row"] != chosen, -a["prob"]))
                        prob = next((a["prob"] for a in actions if a["row"] == chosen), 0.0)
                        reply = {
                            "row": int(chosen),
                            "pwin": float(resp["pwin"]),
                            "prob": float(prob),
                            "ranking": [int(a["row"]) for a in actions],
                            "guardEvent": resp.get("ux_guard_event"),
                        }
                    except Exception as exc:
                        reply = {"error": str(exc)}
                    self.wfile.write(json.dumps(reply) + "\n")
                    self.wfile.flush()
                elif mtype == "done":
                    if not msg.get("ok"):
                        raise RuntimeError(msg.get("error", "Worker job failed"))
                    break
        except Exception:
            self.alive = False
            raise

        result = json.loads(out_tmp.read_text(encoding="utf-8-sig"))
        out_tmp.unlink(missing_ok=True)
        return result

    def is_healthy(self) -> bool:
        return self.alive and self.proc.poll() is None

    def close(self):
        self.alive = False
        try:
            self.wfile.write('{"type":"quit"}\n')
            self.wfile.flush()
        except Exception:
            pass
        for obj in (getattr(self, "rfile", None), getattr(self, "wfile", None),
                    getattr(self, "sock", None), getattr(self, "listen_sock", None)):
            if obj:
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


class BatchTurnJob:
    """One active or completed full-run turn-level diff job running inside the unified worker pool."""

    def __init__(self, daemon: "WarmReplayDaemon", report_path: Path, model_path: Path,
                 output_path: Path, max_workers: int, time_scale: float):
        self.daemon = daemon
        self.report_path = report_path
        self.model_path = model_path
        self.output_path = output_path
        self.max_workers = max(1, min(6, int(max_workers)))
        self.time_scale = float(time_scale)

        self.lock = threading.Lock()
        self.cv = threading.Condition(self.lock)
        self.running = True
        self.done_tasks = 0
        self.total_tasks = 1
        self.last_floor = 0
        self.last_turn = 0
        self.stage = "loading_model"
        self.error: str | None = None
        self.t_start = time.monotonic()
        self.t_work_start: float | None = None
        self.done_work_units = 0.0
        self.active_work_units = 0.0
        self.recent_completions: deque[tuple[float, float]] = deque(maxlen=24)
        self.combat_turn_counts: dict[tuple[int, int], int] = {}
        self.turn_weights: dict[tuple[int, int, int], float] = {}
        self.baseline_weights: dict[tuple[int, int], float] = {}

        self.pending_turns: list[tuple[int, int, int]] = []
        self.needed_combats: set[tuple[int, int]] = set()
        self.priority_combats: list[tuple[int, int]] = []
        self.deferred_priorities: list[tuple[int, int, int]] = []
        self.queue_ready = False
        self.baseline_state: dict[tuple[int, int], str] = {}
        self.baselines: dict[tuple[int, int], dict] = {}
        self.turn_results: dict[tuple[int, int, int], dict] = {}
        self.mcr_by_combat: dict[tuple[int, int], Path] = {}
        self.mcr_sha_by_combat: dict[tuple[int, int], str] = {}
        self.total_combat_turns = 0
        self.run_id = ""
        self.character = ""
        self.model_sha = ""
        self.worker_states: dict[int, dict] = {}
        self.active_subworkers = 0

    def _turn_weight(self, fl: int, cb: int, turn_num: int) -> float:
        w = self.turn_weights.get((fl, cb, turn_num))
        if w is not None:
            return w
        act_factor = 1.0 + 0.012 * max(0, int(fl) - 1)
        return (1.5 + 0.9 * max(0, int(turn_num) - 1)) * act_factor

    def _baseline_weight(self, combat_key: tuple[int, int]) -> float:
        w = self.baseline_weights.get(combat_key)
        if w is not None:
            return w
        max_t = self.combat_turn_counts.get(combat_key, 4)
        act_factor = 1.0 + 0.012 * max(0, int(combat_key[0]) - 1)
        return (1.2 + 0.8 * max(1, max_t)) * act_factor

    def _record_completion(self, weight: float, include_in_window: bool = True):
        now = time.monotonic()
        if self.t_work_start is None:
            self.t_work_start = now
        self.done_work_units += weight
        if include_in_window:
            self.recent_completions.append((now, weight))

    def status_dict(self) -> dict:
        with self.lock:
            now = time.monotonic()
            rem_units = sum(self._turn_weight(fl, cb, tn) for fl, cb, tn in self.pending_turns)
            rem_units += sum(
                self._baseline_weight(cb_key)
                for cb_key in self.needed_combats
                if self.baseline_state.get(cb_key, "none") == "none"
            )
            # Estimate active in-flight tasks at half of their actual weight so ETA stays smooth
            rem_units += 0.5 * self.active_work_units
            if not self.running:
                eta = 0
            elif self.t_work_start is None or self.done_work_units <= 0.0:
                prior_rate = max(1.0, 2.0 * self.max_workers * (self.time_scale / 24.0))
                eta = int(round(rem_units / prior_rate))
            else:
                work_elapsed = max(now - self.t_work_start, 0.5)
                overall_rate = self.done_work_units / work_elapsed
                win_rate = None
                if len(self.recent_completions) >= 4:
                    dt_win = self.recent_completions[-1][0] - self.recent_completions[0][0]
                    if dt_win >= 1.5:
                        # Sum work units after the oldest sample timestamp in the sliding window
                        win_units = sum(w for _, w in list(self.recent_completions)[1:])
                        if win_units > 0:
                            win_rate = win_units / dt_win
                rate = (0.7 * win_rate + 0.3 * overall_rate) if win_rate is not None else overall_rate
                eta = int(round(max(0.0, rem_units) / max(rate, 0.1)))
            diffs = sum(1 for r in self.turn_results.values() if r.get("isDiff") and r.get("status", "ok") == "ok")
            if not self.running and self.error is None:
                pct = 100.0
            elif self.stage == "loading_model":
                pct = 3.0
            elif self.stage == "starting_workers":
                pct = 8.0
            else:
                pct = 8.0 + 92.0 * self.done_tasks / max(1, self.total_tasks)
            workers_snapshot = []
            for wid in range(self.max_workers):
                ws = self.worker_states.get(wid)
                if not ws or ws.get("stage") == "idle":
                    workers_snapshot.append({"worker": wid + 1, "stage": "idle"})
                else:
                    workers_snapshot.append({
                        "worker": wid + 1,
                        "kind": ws.get("kind", "turn"),
                        "floor": ws.get("floor", 0),
                        "combat": ws.get("combat", 0),
                        "turn": ws.get("turn", 0),
                        "stage": ws.get("stage", "running"),
                        "elapsed": round(max(0.0, now - ws.get("startedAt", now)), 1),
                    })
            return {
                "running": self.running,
                "done": self.done_tasks,
                "total": self.total_tasks,
                "percent": round(pct, 1),
                "floor": self.last_floor,
                "turn": self.last_turn,
                "diffs": diffs,
                "eta": eta,
                "stage": self.stage,
                "error": self.error,
                "workers": workers_snapshot,
            }

    def _apply_prioritize_locked(self, floor: int, combat: int, turn: int = 0) -> bool:
        moved = False
        if turn > 0:
            key = (floor, combat, turn)
            if key in self.pending_turns:
                self.pending_turns.remove(key)
                self.pending_turns.insert(0, key)
                moved = True
            elif key in self.turn_results:
                moved = True
        else:
            matching = [k for k in self.pending_turns if k[0] == floor and k[1] == combat]
            for k in reversed(matching):
                self.pending_turns.remove(k)
                self.pending_turns.insert(0, k)
                moved = True
        if (floor, combat) in self.needed_combats:
            if (floor, combat) not in self.priority_combats:
                self.priority_combats.insert(0, (floor, combat))
            moved = True
        return moved

    def prioritize(self, floor: int, combat: int, turn: int = 0) -> bool:
        with self.cv:
            if not self.queue_ready:
                self.deferred_priorities.append((floor, combat, turn))
                return True
            ok = self._apply_prioritize_locked(floor, combat, turn)
            if ok:
                self.cv.notify_all()
            return ok

    def _write_snapshot(self, final_status: str) -> dict:
        ordered = [self.turn_results[k] for k in sorted(self.turn_results.keys())]
        diff_cnt = sum(1 for r in ordered if r.get("isDiff") and r.get("status", "ok") == "ok")
        eq_cnt = sum(1 for r in ordered if not r.get("isDiff") and r.get("status", "ok") == "ok")
        failed_cnt = sum(1 for r in ordered if r.get("status") in ("error", "aborted", "baseline_failed"))
        missing_cnt = sum(1 for r in ordered if r.get("status") == "missing_replay")
        payload = {
            "modVersion": MOD_VERSION,
            "runId": self.run_id,
            "status": final_status,
            "workers": self.max_workers,
            "timeScale": self.time_scale,
            "elapsedSeconds": round(time.monotonic() - self.t_start, 2),
            "model": {"file": self.model_path.name, "sha256": self.model_sha},
            "totalCombatTurns": self.total_combat_turns,
            "checkedTurns": sum(1 for r in ordered if r.get("status", "ok") == "ok"),
            "turnDiffCount": diff_cnt,
            "equivalentTurnsSaved": eq_cnt,
            "failedTurns": failed_cnt,
            "missingReplays": missing_cnt,
            "turns": ordered,
        }
        self.output_path.parent.mkdir(parents=True, exist_ok=True)
        tmp_out = self.output_path.with_suffix(".json.tmp")
        tmp_out.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
        for _retry in range(20):
            try:
                os.replace(tmp_out, self.output_path)
                break
            except PermissionError:
                if _retry == 19:
                    raise
                time.sleep(0.05)
        return payload

    def _next_task(self):
        while True:
            for cb_key in list(self.priority_combats):
                if self.baseline_state.get(cb_key, "none") == "none" and cb_key in self.needed_combats:
                    self.baseline_state[cb_key] = "running"
                    return ("baseline", cb_key[0], cb_key[1], 0)
            for idx, (fl, cb, tn) in enumerate(self.pending_turns):
                st = self.baseline_state.get((fl, cb), "none")
                if st == "done":
                    self.pending_turns.pop(idx)
                    return ("turn", fl, cb, tn)
                if st == "failed":
                    self.pending_turns.pop(idx)
                    return ("skip_no_baseline", fl, cb, tn)
            for fl, cb, _ in self.pending_turns:
                if self.baseline_state.get((fl, cb), "none") == "none":
                    self.baseline_state[(fl, cb)] = "running"
                    return ("baseline", fl, cb, 0)
            if not self.pending_turns or self.active_subworkers == 0:
                return None
            self.cv.wait(timeout=1.0)

    def _append_timing_archive(self, final_status: str):
        """Append per-run timing stats to timing-history.jsonl outside reports/ so cache clears preserve it."""
        try:
            archive_path = self.output_path.parent.parent / "timing-history.jsonl"
            ordered = sorted(self.turn_results.values(), key=lambda r: (r["floor"], r["combat"], r["turn"]))
            if not ordered:
                return
            per_act = {}
            turn_rows = []
            for r in ordered:
                el = r.get("elapsedSeconds")
                if not isinstance(el, (int, float)):
                    continue
                fl = int(r.get("floor", 0))
                act = 1 if fl <= 17 else (2 if fl <= 34 else 3)
                per_act.setdefault(str(act), []).append(float(el))
                turn_rows.append({
                    "floor": fl, "combat": int(r.get("combat", 0)), "turn": int(r.get("turn", 0)),
                    "elapsed": round(float(el), 2), "status": r.get("status", "ok"),
                })
            act_summary = {}
            for act_k, vals in sorted(per_act.items()):
                sv = sorted(vals)
                act_summary[act_k] = {
                    "count": len(sv),
                    "avg": round(sum(sv) / len(sv), 2),
                    "p50": round(sv[len(sv) // 2], 2),
                    "max": round(sv[-1], 2),
                }
            record = {
                "ts": time.strftime("%Y-%m-%dT%H:%M:%S"),
                "runId": self.run_id,
                "character": self.character,
                "status": final_status,
                "workers": self.max_workers,
                "timeScale": self.time_scale,
                "wallSeconds": round(time.monotonic() - self.t_start, 2),
                "workerSumSeconds": round(sum(t["elapsed"] for t in turn_rows), 2),
                "checkedTurns": sum(1 for r in ordered if r.get("status", "ok") == "ok"),
                "failedTurns": sum(1 for r in ordered if r.get("status") in ("error", "aborted", "baseline_failed")),
                "perAct": act_summary,
                "turns": turn_rows,
            }
            with archive_path.open("a", encoding="utf-8") as fh:
                fh.write(json.dumps(record, ensure_ascii=False) + "\n")
        except Exception:
            pass

    def run(self):
        from batch_turn_replay import diff_post_turn_states
        try:
            report = json.loads(self.report_path.read_text(encoding="utf-8-sig"))
            self.run_id = report["runId"]
            self.character = report.get("character", "")
            replays_dir = self.report_path.parent.parent / "replays" / self.run_id

            combat_turns: dict[tuple[int, int], set[int]] = {}
            diff_turns_by_combat: dict[tuple[int, int], set[int]] = {}
            steps_per_turn: dict[tuple[int, int, int], int] = {}
            event_choices_by_floor: dict[int, list[str]] = {}
            combat_seen_on_floor: set[int] = set()
            for s in report.get("steps") or []:
                kind = s.get("kind")
                fl_raw = int(s.get("floor") or 0)
                if kind == "Event" and fl_raw > 0 and fl_raw not in combat_seen_on_floor:
                    act = s.get("actual") or {}
                    a_rows = act.get("rows") or []
                    rows = s.get("rows") or []
                    if act.get("status") == "confirmed" and len(a_rows) == 1 and isinstance(a_rows[0], int) and 0 <= a_rows[0] < len(rows):
                        lbl = rows[a_rows[0]].get("label")
                        if isinstance(lbl, str) and lbl:
                            event_choices_by_floor.setdefault(fl_raw, []).append(lbl)
                    continue
                if not s.get("turn"):
                    continue
                if kind == "Combat":
                    fl, cb, tn = fl_raw, int(s.get("combat") or 0), int(s["turn"])
                    combat_seen_on_floor.add(fl)
                elif kind == "CardSelect" and s.get("combat"):
                    fl, cb, tn = fl_raw, int(s.get("combat") or 0), int(s["turn"])
                else:
                    continue
                combat_turns.setdefault((fl, cb), set()).add(tn)
                steps_per_turn[(fl, cb, tn)] = steps_per_turn.get((fl, cb, tn), 0) + 1
                if (s.get("status") == "analyzed" and s.get("agreesWithFirst") is False
                        and s.get("equivalentChoice") != "identical_card"):
                    diff_turns_by_combat.setdefault((fl, cb), set()).add(tn)

            # Precompute action-count & act-complexity weights for accurate ETA
            for (fl, cb), tset in combat_turns.items():
                act_factor = 1.0 + 0.012 * max(0, fl - 1)
                prefix_steps = 0
                for tn in sorted(tset):
                    cur_steps = max(1, steps_per_turn.get((fl, cb, tn), 1))
                    self.turn_weights[(fl, cb, tn)] = (1.5 + 0.18 * prefix_steps + 0.30 * cur_steps) * act_factor
                    prefix_steps += cur_steps
                self.baseline_weights[(fl, cb)] = (1.2 + 0.18 * prefix_steps) * act_factor

            engine, self.model_sha, reset_flags = self.daemon.get_engine(self.model_path)

            self.total_combat_turns = sum(len(v) for v in combat_turns.values())
            work_combats = []
            candidate_turns: set[tuple[int, int, int]] = set()
            for (fl, cb), dturns in sorted(diff_turns_by_combat.items()):
                mcr = replays_dir / f"floor{fl}-combat{cb}.mcr"
                if mcr.is_file():
                    mcr_sha = hashlib.sha256(mcr.read_bytes()).hexdigest()[:16]
                    work_combats.append((fl, cb, mcr, sorted(dturns)))
                    self.mcr_by_combat[(fl, cb)] = mcr
                    self.mcr_sha_by_combat[(fl, cb)] = mcr_sha
                    for tn in dturns:
                        candidate_turns.add((fl, cb, tn))
                else:
                    for tn in sorted(dturns):
                        self.turn_results[(fl, cb, tn)] = {
                            "floor": fl, "combat": cb, "turn": tn,
                            "status": "missing_replay", "isDiff": False,
                            "reasons": ["missing_replay"],
                            "playerHpAfter": None, "modelHpAfter": None, "modelActions": [],
                        }

            if self.output_path.is_file():
                try:
                    prev_doc = json.loads(self.output_path.read_text(encoding="utf-8-sig"))
                    prev_sha = (prev_doc.get("model") or {}).get("sha256")
                    if (prev_doc.get("runId") == self.run_id
                            and prev_sha == self.model_sha
                            and version_gte(prev_doc.get("modVersion"), MIN_TURN_DIFF_VERSION)):
                        for item in prev_doc.get("turns") or []:
                            key = (int(item["floor"]), int(item["combat"]), int(item["turn"]))
                            if key not in candidate_turns:
                                continue
                            item_mcr_sha = item.get("mcrSha")
                            if item_mcr_sha is not None and item_mcr_sha != self.mcr_sha_by_combat.get((key[0], key[1])):
                                continue
                            if item.get("status", "ok") == "ok" and "missing_baseline" not in (item.get("reasons") or []):
                                self.turn_results[key] = item
                except Exception:
                    pass

            with self.cv:
                self.pending_turns = [
                    (fl, cb, tn)
                    for fl, cb, _, dturns in work_combats
                    for tn in dturns
                    if (fl, cb, tn) not in self.turn_results
                ]
                self.needed_combats = {(fl, cb) for fl, cb, _ in self.pending_turns}
                self.queue_ready = True
                for p_fl, p_cb, p_tn in self.deferred_priorities:
                    self._apply_prioritize_locked(p_fl, p_cb, p_tn)
                self.deferred_priorities.clear()
                self.total_tasks = max(1, len(self.needed_combats) + len(self.pending_turns))

            if not self.pending_turns:
                with self.cv:
                    has_gaps = any(r.get("status") not in (None, "ok") for r in self.turn_results.values())
                    final_st = "partial" if has_gaps else "completed"
                    self._write_snapshot(final_st)
                    self.running = False
                    self.stage = final_st
                return

            with self.cv:
                self.stage = "starting_workers"

            # Scale pool up to max_workers (reusing any already-warmed worker-0 immediately!)
            self.daemon.scale_pool(self.max_workers, self.time_scale)
            with self.cv:
                self.combat_turn_counts = {k: max(v) for k, v in combat_turns.items() if v}
                self.t_work_start = time.monotonic()

            def subworker(wid: int):
                while True:
                    if getattr(self.daemon, "shutting_down", False):
                        return
                    with self.cv:
                        task = self._next_task()
                        if task is None:
                            self.worker_states[wid] = {"worker": wid + 1, "stage": "idle"}
                            return
                        kind, fl, cb, tn = task
                        task_w = (
                            self._baseline_weight((fl, cb)) if kind == "baseline"
                            else (0.0 if kind == "skip_no_baseline" else self._turn_weight(fl, cb, tn))
                        )
                        self.active_subworkers += 1
                        self.active_work_units += task_w
                        self.worker_states[wid] = {
                            "worker": wid + 1, "kind": kind, "floor": fl, "combat": cb, "turn": tn,
                            "stage": "starting", "startedAt": time.monotonic(),
                        }
                    mcr = self.mcr_by_combat[(fl, cb)]
                    ev_choices = event_choices_by_floor.get(fl) or []
                    t_task_start = time.monotonic()

                    def _on_hb(msg: dict, _wid: int = wid):
                        st_name = msg.get("stage")
                        if st_name:
                            with self.lock:
                                if _wid in self.worker_states:
                                    self.worker_states[_wid]["stage"] = st_name

                    try:
                        if kind == "baseline":
                            ok = False
                            for _ in range(2):
                                if getattr(self.daemon, "shutting_down", False):
                                    return
                                try:
                                    req_payload = {"type": "run", "mcr": mcr.resolve().as_posix(), "fromTurn": 0, "maxTurns": 0}
                                    if ev_choices:
                                        req_payload["eventChoices"] = ev_choices
                                    res = self.daemon.execute_in_pool(
                                        req_payload,
                                        engine, reset_flags, high_priority=False, time_scale=self.time_scale,
                                        on_heartbeat=_on_hb,
                                    )
                                    bmap = res.get("baselinePostTurns") or {}
                                    if bmap:
                                        with self.cv:
                                            self.baselines[(fl, cb)] = bmap
                                            self.baseline_state[(fl, cb)] = "done"
                                        ok = True
                                        break
                                except Exception:
                                    pass
                            if not ok:
                                with self.cv:
                                    self.baseline_state[(fl, cb)] = "failed"
                            with self.cv:
                                self.done_tasks += 1
                                self._record_completion(task_w, include_in_window=ok)
                                self.last_floor, self.last_turn, self.stage = fl, 0, "baseline"
                                self.cv.notify_all()
                        elif kind == "skip_no_baseline":
                            with self.cv:
                                self.turn_results[(fl, cb, tn)] = {
                                    "floor": fl, "combat": cb, "turn": tn,
                                    "status": "baseline_failed", "isDiff": False,
                                    "reasons": ["baseline_failed"],
                                    "elapsedSeconds": round(time.monotonic() - t_task_start, 2),
                                    "playerHpAfter": None, "modelHpAfter": None, "modelActions": [],
                                }
                                self.done_tasks += 1
                                self.last_floor, self.last_turn, self.stage = fl, tn, "turn"
                                self._write_snapshot("running")
                        else:
                            last_exc = None
                            res = None
                            for _attempt in range(2):
                                if getattr(self.daemon, "shutting_down", False):
                                    return
                                try:
                                    req_payload = {"type": "run", "mcr": mcr.resolve().as_posix(), "fromTurn": tn, "maxTurns": 1}
                                    if ev_choices:
                                        req_payload["eventChoices"] = ev_choices
                                    res = self.daemon.execute_in_pool(
                                        req_payload,
                                        engine, reset_flags, high_priority=False, time_scale=self.time_scale,
                                        on_heartbeat=_on_hb,
                                    )
                                    last_exc = None
                                    if res.get("status") in ("completed", "turn_completed"):
                                        break
                                except Exception as exc:
                                    last_exc = exc
                                if _attempt == 0:
                                    time.sleep(0.5)
                            task_elapsed = round(time.monotonic() - t_task_start, 2)
                            if last_exc is not None or res is None:
                                with self.cv:
                                    self.turn_results[(fl, cb, tn)] = {
                                        "floor": fl, "combat": cb, "turn": tn,
                                        "status": "error", "isDiff": False,
                                        "reasons": [f"error:{type(last_exc).__name__}" if last_exc else "error:Unknown"],
                                        "elapsedSeconds": task_elapsed,
                                        "playerHpAfter": None, "modelHpAfter": None, "modelActions": [],
                                    }
                                    self.done_tasks += 1
                                    self._record_completion(task_w, include_in_window=False)
                                    self.last_floor, self.last_turn, self.stage = fl, tn, "turn"
                                    self._write_snapshot("running")
                            else:
                                base_map = self.baselines.get((fl, cb)) or {}
                                p_snap = base_map.get(str(tn))
                                m_snap = res.get("postTurnState")
                                run_status = res.get("status")
                                if run_status not in ("completed", "turn_completed"):
                                    is_diff, reasons, st_str = False, [f"replay_{run_status or 'aborted'}"], "aborted"
                                elif p_snap and m_snap:
                                    is_diff, reasons = diff_post_turn_states(p_snap, m_snap)
                                    st_str = "ok"
                                else:
                                    is_diff, reasons, st_str = False, ["baseline_missing_turn"], "baseline_failed"
                                t_actions = []
                                for te in res.get("turns") or []:
                                    if int(te.get("turn", 0)) == tn:
                                        t_actions = te.get("actions") or []
                                        break
                                rec = {
                                    "floor": fl, "combat": cb, "turn": tn,
                                    "status": st_str, "isDiff": is_diff, "reasons": reasons,
                                    "elapsedSeconds": task_elapsed,
                                    "mcrSha": self.mcr_sha_by_combat.get((fl, cb)),
                                    "playerHpAfter": (p_snap or {}).get("state", {}).get("hp") if p_snap else None,
                                    "modelHpAfter": (m_snap or {}).get("state", {}).get("hp") if m_snap else None,
                                    "modelActions": t_actions,
                                }
                                with self.cv:
                                    self.turn_results[(fl, cb, tn)] = rec
                                    self.done_tasks += 1
                                    self._record_completion(task_w, include_in_window=(st_str == "ok"))
                                    self.last_floor, self.last_turn, self.stage = fl, tn, "turn"
                                    self._write_snapshot("running")
                    finally:
                        with self.cv:
                            self.active_subworkers -= 1
                            self.active_work_units = max(0.0, self.active_work_units - task_w)
                            self.worker_states[wid] = {"worker": wid + 1, "stage": "idle"}
                            self.cv.notify_all()

            with ThreadPoolExecutor(max_workers=self.max_workers) as pool:
                futs = [pool.submit(subworker, wid) for wid in range(self.max_workers)]
                for f in futs:
                    f.result()

            with self.cv:
                interrupted = bool(getattr(self.daemon, "shutting_down", False))
                missing_expected = any(k not in self.turn_results for k in candidate_turns)
                has_gaps = any(r.get("status") not in (None, "ok") for r in self.turn_results.values())
                final_st = "partial" if (interrupted or missing_expected or has_gaps) else "completed"
                self._write_snapshot(final_st)
                if not interrupted and not missing_expected:
                    self._append_timing_archive(final_st)
                self.running = False
                self.stage = final_st
        except Exception as exc:
            with self.cv:
                self.error = str(exc)
                self.running = False
                self.stage = "error"
        finally:
            # Scale pool back down to 1 warm worker once batch finishes
            if not getattr(self.daemon, "shutting_down", False):
                self.daemon.shrink_pool_to(1)


class WarmReplayDaemon:
    def __init__(self, game_dir: Path, dotnet: str, parent_pid: int, idle_timeout: float):
        self.game_dir = game_dir
        self.dotnet = dotnet
        self.parent_pid = parent_pid
        self.idle_timeout = idle_timeout
        self.last_activity = time.monotonic()

        self.model_lock = threading.Lock()
        self.infer_lock = threading.Lock()
        self.models: dict[str, tuple] = {}

        self.sandbox_lock = threading.Lock()
        self.game_copy: Path | None = None

        # Unified dynamic worker pool with interactive high-priority preemption
        self.pool_lock = threading.Lock()
        self.pool_cv = threading.Condition(self.pool_lock)
        self.all_slots: list[WorkerSlot] = []
        self.free_slots: list[WorkerSlot] = []
        self.next_slot_id = 0
        self.high_priority_waiters = 0
        self.default_time_scale = float(os.environ.get("SPIRE_REVIEW_TIME_SCALE", "24.0") or "24.0")

        self.batch_lock = threading.Lock()
        self.batch_jobs: dict[str, BatchTurnJob] = {}
        self.shutting_down = False

    def _ensure_game_copy(self) -> Path:
        with self.sandbox_lock:
            if self.game_copy is None:
                ensure_probe_built(self.game_dir, self.dotnet)
                self.game_copy = ensure_sandbox(self.game_dir)
            return self.game_copy

    def get_engine(self, model_path: Path):
        resolved = model_path.resolve()
        key = str(resolved)
        sha = hashlib.sha256(resolved.read_bytes()).hexdigest()
        with self.model_lock:
            cached = self.models.get(key)
            if cached is None or cached[1] != sha:
                from infer import AdvisorEngine, load_model, resolve_device
                model = load_model(resolved, device=resolve_device("cpu"), vocab_dir=VENDOR / "vocab")
                engine = AdvisorEngine.from_loaded_model(model, ux_guard=True, allow_auto_switch=False)
                self.models[key] = (engine, sha, int(model.reset_flags))
            return self.models[key]

    def _spawn_slot(self, time_scale: float) -> WorkerSlot:
        if self.shutting_down:
            raise RuntimeError("Replay daemon is shutting down")
        gc = self._ensure_game_copy()
        if self.shutting_down:
            raise RuntimeError("Replay daemon is shutting down")
        with self.pool_lock:
            sid = self.next_slot_id
            self.next_slot_id += 1
        return WorkerSlot(sid, gc, time_scale)

    def scale_pool(self, target_count: int, time_scale: float | None = None):
        if self.shutting_down:
            return
        ts = float(time_scale) if time_scale and time_scale > 0 else self.default_time_scale
        with self.pool_lock:
            current = len(self.all_slots)
        need = max(0, target_count - current)
        if need <= 0:
            return
        with ThreadPoolExecutor(max_workers=need) as boot:
            futs = [boot.submit(self._spawn_slot, ts) for _ in range(need)]
            for f in futs:
                try:
                    sl = f.result()
                    if self.shutting_down:
                        sl.close()
                        continue
                    with self.pool_cv:
                        if self.shutting_down:
                            sl.close()
                            continue
                        self.all_slots.append(sl)
                        self.free_slots.append(sl)
                        self.last_spawn_error = None
                        self.pool_cv.notify_all()
                except Exception as exc:
                    with self.pool_cv:
                        self.last_spawn_error = str(exc)
                        self.pool_cv.notify_all()

    def shrink_pool_to(self, keep_count: int = 1):
        to_close: list[WorkerSlot] = []
        with self.pool_cv:
            # Never shrink while any batch job is still running
            with self.batch_lock:
                if any(j.running for j in self.batch_jobs.values()):
                    return
            while len(self.all_slots) > keep_count and self.free_slots:
                sl = self.free_slots.pop()
                if sl in self.all_slots:
                    self.all_slots.remove(sl)
                to_close.append(sl)
        for sl in to_close:
            sl.close()

    def _acquire_slot(self, high_priority: bool, time_scale: float, on_queue_tick=None) -> WorkerSlot:
        if self.shutting_down:
            raise RuntimeError("Replay daemon is shutting down")
        # Ensure at least 1 slot exists
        with self.pool_lock:
            empty = len(self.all_slots) == 0
        if empty:
            if on_queue_tick:
                on_queue_tick()
            self.scale_pool(1, time_scale)

        last_tick = 0.0
        with self.pool_cv:
            if self.shutting_down:
                raise RuntimeError("Replay daemon is shutting down")
            if len(self.all_slots) == 0:
                err = getattr(self, "last_spawn_error", None) or "no workers could be started"
                raise RuntimeError(f"Replay worker pool unavailable: {err}")
            if high_priority:
                self.high_priority_waiters += 1
            try:
                while True:
                    if self.shutting_down:
                        raise RuntimeError("Replay daemon is shutting down")
                    if self.free_slots and (high_priority or self.high_priority_waiters == 0):
                        sl = self.free_slots.pop(0)
                        break
                    if len(self.all_slots) == 0:
                        err = getattr(self, "last_spawn_error", None) or "all workers exited"
                        raise RuntimeError(f"Replay worker pool empty: {err}")
                    now = time.monotonic()
                    if on_queue_tick and now - last_tick >= 2.0:
                        last_tick = now
                        on_queue_tick()
                    self.pool_cv.wait(timeout=0.5)
            finally:
                if high_priority:
                    self.high_priority_waiters -= 1
                    self.pool_cv.notify_all()

        if not sl.is_healthy():
            sl.close()
            with self.pool_lock:
                if sl in self.all_slots:
                    self.all_slots.remove(sl)
            if self.shutting_down:
                raise RuntimeError("Replay daemon is shutting down")
            sl = self._spawn_slot(time_scale)
            with self.pool_lock:
                if self.shutting_down:
                    sl.close()
                    raise RuntimeError("Replay daemon is shutting down")
                self.all_slots.append(sl)
        return sl

    def _release_slot(self, sl: WorkerSlot, time_scale: float):
        if self.shutting_down:
            sl.close()
            with self.pool_cv:
                if sl in self.all_slots:
                    self.all_slots.remove(sl)
                self.pool_cv.notify_all()
            return
        if not sl.is_healthy():
            sl.close()
            with self.pool_lock:
                if sl in self.all_slots:
                    self.all_slots.remove(sl)
            if self.shutting_down:
                return
            try:
                sl = self._spawn_slot(time_scale)
                with self.pool_cv:
                    if self.shutting_down:
                        sl.close()
                        return
                    self.all_slots.append(sl)
                    self.free_slots.append(sl)
                    self.pool_cv.notify_all()
            except Exception:
                pass
            return
        with self.pool_cv:
            if self.shutting_down:
                sl.close()
                return
            self.free_slots.append(sl)
            self.pool_cv.notify_all()

    def execute_in_pool(self, job_payload: dict, engine, reset_flags: int,
                        high_priority: bool = True, time_scale: float | None = None,
                        on_queue_tick=None, on_heartbeat=None) -> dict:
        self.last_activity = time.monotonic()
        ts = float(time_scale) if time_scale and time_scale > 0 else self.default_time_scale
        sl = self._acquire_slot(high_priority=high_priority, time_scale=ts, on_queue_tick=on_queue_tick)
        try:
            res = sl.execute(job_payload, engine, self.infer_lock, reset_flags, on_heartbeat=on_heartbeat)
            if job_payload.get("type") == "run_shop" and res.get("status") != "complete":
                # Recycle worker cleanly if an interactive shop popup task (e.g. Orrery/Cauldron) remained pending
                sl.alive = False
            self.last_activity = time.monotonic()
            return res
        finally:
            self._release_slot(sl, ts)

    def warmup(self, model_path: Path | None = None, time_scale: float | None = None):
        self.last_activity = time.monotonic()
        if time_scale and time_scale > 0:
            self.default_time_scale = float(time_scale)
        if model_path and model_path.is_file():
            self.get_engine(model_path)
        self.scale_pool(1, self.default_time_scale)

    def _run_interactive_job(self, job_payload: dict, model_path: Path,
                             output_path: Path | None = None, time_scale: float | None = None,
                             on_queue_tick=None, on_heartbeat=None) -> dict:
        t0 = time.monotonic()
        engine, model_sha, reset_flags = self.get_engine(model_path)
        result = self.execute_in_pool(
            job_payload, engine, reset_flags, high_priority=True, time_scale=time_scale,
            on_queue_tick=on_queue_tick, on_heartbeat=on_heartbeat,
        )
        result["modVersion"] = MOD_VERSION
        result["model"] = {"file": model_path.name, "sha256": model_sha, "resetFlags": reset_flags}
        result["elapsedSeconds"] = round(time.monotonic() - t0, 2)
        if output_path:
            output_path.parent.mkdir(parents=True, exist_ok=True)
            output_path.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
        return result

    def run_job(self, mcr_path: Path, model_path: Path, output_path: Path | None = None,
                from_turn: int = 1, max_turns: int = 0, time_scale: float | None = None,
                max_seconds: int = 180, event_choices: list[str] | None = None, on_queue_tick=None, on_heartbeat=None):
        payload = {"type": "run", "mcr": mcr_path.resolve().as_posix(),
                   "fromTurn": max(0, int(from_turn)), "maxTurns": max(0, int(max_turns)),
                   "maxSeconds": max(30, min(1800, int(max_seconds)))}
        if event_choices:
            payload["eventChoices"] = list(event_choices)
        res = self._run_interactive_job(
            payload,
            model_path, output_path, time_scale=time_scale,
            on_queue_tick=on_queue_tick, on_heartbeat=on_heartbeat,
        )
        res["mcr"] = mcr_path.name
        return res

    def run_shop_job(self, save_path: Path, model_path: Path,
                     output_path: Path | None = None, time_scale: float | None = None,
                     on_queue_tick=None, on_heartbeat=None):
        return self._run_interactive_job(
            {"type": "run_shop", "save": str(save_path.resolve())},
            model_path, output_path, time_scale=time_scale,
            on_queue_tick=on_queue_tick, on_heartbeat=on_heartbeat,
        )

    def run_rest_job(self, save_path: Path, model_path: Path,
                     output_path: Path | None = None, time_scale: float | None = None,
                     on_queue_tick=None, on_heartbeat=None):
        return self._run_interactive_job(
            {"type": "run_rest", "save": str(save_path.resolve())},
            model_path, output_path, time_scale=time_scale,
            on_queue_tick=on_queue_tick, on_heartbeat=on_heartbeat,
        )

    def run_reward_job(self, save_path: Path, model_path: Path,
                       output_path: Path | None = None, time_scale: float | None = None,
                       on_queue_tick=None, on_heartbeat=None):
        return self._run_interactive_job(
            {"type": "run_reward", "save": str(save_path.resolve())},
            model_path, output_path, time_scale=time_scale,
            on_queue_tick=on_queue_tick, on_heartbeat=on_heartbeat,
        )

    def start_batch(self, report_path: Path, model_path: Path, output_path: Path,
                    max_workers: int, time_scale: float) -> dict:
        self.last_activity = time.monotonic()
        key = str(output_path.resolve())
        with self.batch_lock:
            existing = self.batch_jobs.get(key)
            if existing and existing.running:
                return existing.status_dict()
            job = BatchTurnJob(self, report_path, model_path, output_path, max_workers, time_scale)
            self.batch_jobs[key] = job
            threading.Thread(target=job.run, daemon=True).start()
            return job.status_dict()

    def prioritize_batch(self, output_path: Path, floor: int, combat: int, turn: int = 0) -> bool:
        key = str(output_path.resolve())
        with self.batch_lock:
            job = self.batch_jobs.get(key)
        if not job:
            return False
        return bool(job.prioritize(floor, combat, turn))

    def get_batch_status(self, output_path: Path) -> dict | None:
        key = str(output_path.resolve())
        with self.batch_lock:
            job = self.batch_jobs.get(key)
        return job.status_dict() if job else None

    def shutdown(self):
        with self.pool_cv:
            self.shutting_down = True
            slots_copy = list(self.all_slots)
            self.all_slots.clear()
            self.free_slots.clear()
            self.pool_cv.notify_all()
        for sl in slots_copy:
            sl.close()


def serve(args):
    daemon = WarmReplayDaemon(args.game, args.dotnet, args.parent_pid, args.idle_timeout)
    session_token = secrets.token_hex(24)

    class ClientHandler(socketserver.StreamRequestHandler):
        def handle(self):
            raw = self.rfile.readline()
            if not raw:
                return
            try:
                req = json.loads(raw.decode("utf-8"))
                if not secrets.compare_digest(str(req.get("token", "")), session_token):
                    raise PermissionError("Unauthorized replay daemon request")
                cmd = req.get("cmd", "run")
                ts = req.get("timeScale")
                if cmd == "ping":
                    resp = {"ok": True, "pid": os.getpid(), "workers": len(daemon.all_slots)}
                elif cmd == "warmup":
                    mp = Path(req["model"]) if req.get("model") else None
                    threading.Thread(target=daemon.warmup, args=(mp, ts), daemon=True).start()
                    resp = {"ok": True, "warming": True}
                elif cmd == "shutdown":
                    resp = {"ok": True}
                    threading.Thread(target=server.shutdown, daemon=True).start()
                elif cmd == "run_shop":
                    last_emit = [0.0]
                    def _emit_shop(ev: dict):
                        now = time.monotonic()
                        if now - last_emit[0] < 1.5:
                            return
                        last_emit[0] = now
                        try:
                            self.wfile.write((json.dumps(ev, ensure_ascii=False) + "\n").encode("utf-8"))
                            self.wfile.flush()
                        except Exception:
                            pass
                    res = daemon.run_shop_job(
                        Path(req["save"]),
                        Path(req["model"]),
                        Path(req["output"]) if req.get("output") else None,
                        time_scale=ts,
                        on_queue_tick=lambda: _emit_shop({"event": "queued"}),
                        on_heartbeat=lambda m: _emit_shop({"event": "running", "stage": m.get("stage", "")}),
                    )
                    resp = {"ok": True, "result": res}
                elif cmd == "run_rest":
                    res = daemon.run_rest_job(
                        Path(req["save"]),
                        Path(req["model"]),
                        Path(req["output"]) if req.get("output") else None,
                        time_scale=ts,
                    )
                    resp = {"ok": True, "result": res}
                elif cmd == "run_reward":
                    res = daemon.run_reward_job(
                        Path(req["save"]),
                        Path(req["model"]),
                        Path(req["output"]) if req.get("output") else None,
                        time_scale=ts,
                    )
                    resp = {"ok": True, "result": res}
                elif cmd == "batch_start":
                    st = daemon.start_batch(
                        Path(req["report"]),
                        Path(req["model"]),
                        Path(req["output"]),
                        max_workers=int(req.get("maxWorkers", 2)),
                        time_scale=float(ts or daemon.default_time_scale),
                    )
                    resp = {"ok": True, "status": st}
                elif cmd == "batch_prioritize":
                    ok = daemon.prioritize_batch(
                        Path(req["output"]),
                        int(req["floor"]),
                        int(req["combat"]),
                        int(req.get("turn", 0)),
                    )
                    resp = {"ok": True, "prioritized": ok}
                elif cmd == "batch_status":
                    st = daemon.get_batch_status(Path(req["output"]))
                    resp = {"ok": True, "status": st}
                else:
                    last_emit = [0.0]
                    def _emit_run(ev: dict):
                        now = time.monotonic()
                        if now - last_emit[0] < 1.5:
                            return
                        last_emit[0] = now
                        try:
                            self.wfile.write((json.dumps(ev, ensure_ascii=False) + "\n").encode("utf-8"))
                            self.wfile.flush()
                        except Exception:
                            pass
                    res = daemon.run_job(
                        Path(req["mcr"]),
                        Path(req["model"]),
                        Path(req["output"]) if req.get("output") else None,
                        from_turn=int(req.get("fromTurn", 1)),
                        max_turns=int(req.get("maxTurns", 0)),
                        time_scale=ts,
                        max_seconds=int(req.get("maxSeconds", 180)),
                        event_choices=req.get("eventChoices") or None,
                        on_queue_tick=lambda: _emit_run({"event": "queued"}),
                        on_heartbeat=lambda m: _emit_run({"event": "running", "stage": m.get("stage", ""), "turn": m.get("turn", 0)}),
                    )
                    resp = {"ok": True, "result": res}
            except Exception as exc:
                resp = {"ok": False, "error": str(exc)}
            self.wfile.write((json.dumps(resp, ensure_ascii=False) + "\n").encode("utf-8"))
            self.wfile.flush()

    class ThreadedTCPServer(socketserver.ThreadingMixIn, socketserver.TCPServer):
        allow_reuse_address = True
        daemon_threads = True

    server = ThreadedTCPServer(("127.0.0.1", 0), ClientHandler)
    port = server.server_address[1]
    info_path = daemon_info_path()
    info_path.write_text(json.dumps({
        "pid": os.getpid(),
        "port": port,
        "token": session_token,
        "parentPid": args.parent_pid,
        "gameDir": str(args.game.resolve()),
    }), encoding="utf-8")

    def _cleanup_info():
        try:
            if info_path.is_file() and json.loads(info_path.read_text(encoding="utf-8")).get("pid") == os.getpid():
                info_path.unlink(missing_ok=True)
        except Exception:
            pass

    def watchdog():
        parent_handle = None
        if os.name == "nt" and args.parent_pid > 0:
            SYNCHRONIZE = 0x00100000
            parent_handle = ctypes.windll.kernel32.OpenProcess(SYNCHRONIZE, False, args.parent_pid)
        try:
            while True:
                if parent_handle:
                    res = ctypes.windll.kernel32.WaitForSingleObject(parent_handle, 500)
                    if res != 0x00000102:
                        daemon.shutdown()
                        _cleanup_info()
                        os._exit(0)
                else:
                    time.sleep(0.5)
                    if args.parent_pid > 0 and not pid_alive(args.parent_pid):
                        daemon.shutdown()
                        _cleanup_info()
                        os._exit(0)
                with daemon.batch_lock:
                    batch_busy = any(j.running for j in daemon.batch_jobs.values())
                if not batch_busy and time.monotonic() - daemon.last_activity > args.idle_timeout:
                    daemon.shutdown()
                    server.shutdown()
                    return
        finally:
            if parent_handle:
                ctypes.windll.kernel32.CloseHandle(parent_handle)

    threading.Thread(target=watchdog, daemon=True).start()
    try:
        server.serve_forever()
    finally:
        daemon.shutdown()
        _cleanup_info()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", default=Path(r"D:\Programs\Steam\steamapps\common\Slay the Spire 2"), type=Path)
    parser.add_argument("--dotnet", default=find_dotnet())
    parser.add_argument("--parent-pid", type=int, default=0)
    parser.add_argument("--idle-timeout", type=float, default=600.0)
    serve(parser.parse_args())
