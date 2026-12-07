"""Persistent warm headless STS2 worker + cached PyTorch model daemon for fast combat replays."""
import argparse
import base64
import ctypes
import hashlib
import json
import os
from pathlib import Path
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
    ref_dll = PROBE_DIR / "obj" / "ref-game" / "sts2.dll"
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
            # Another running worker already has this DLL mapped; proceed if bytes match or size matches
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


class WarmReplayDaemon:
    def __init__(self, game_dir: Path, dotnet: str, parent_pid: int, idle_timeout: float):
        self.game_dir = game_dir
        self.dotnet = dotnet
        self.parent_pid = parent_pid
        self.idle_timeout = idle_timeout
        self.lock = threading.Lock()
        self.last_activity = time.monotonic()
        self.models = {}  # str(model_path) -> (engine, model_sha, reset_flags)

        self.worker_proc = None
        self.worker_sock = None
        self.worker_rfile = None
        self.worker_wfile = None
        self.worker_tmp = None
        self.game_copy = None

        self.listen_sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.listen_sock.bind(("127.0.0.1", 0))
        self.listen_sock.listen(1)
        self.listen_sock.settimeout(30.0)
        self.worker_port = self.listen_sock.getsockname()[1]

    def get_engine(self, model_path: Path):
        key = str(model_path.resolve())
        if key not in self.models:
            from infer import AdvisorEngine, load_model, resolve_device
            model = load_model(model_path.resolve(), device=resolve_device("cpu"), vocab_dir=VENDOR / "vocab")
            engine = AdvisorEngine.from_loaded_model(model, ux_guard=True, allow_auto_switch=False)
            sha = hashlib.sha256(model_path.read_bytes()).hexdigest()
            self.models[key] = (engine, sha, int(model.reset_flags))
        return self.models[key]

    def _stop_worker(self):
        if self.worker_wfile:
            try:
                self.worker_wfile.write('{"type":"quit"}\n')
                self.worker_wfile.flush()
            except OSError:
                pass
        for obj in (self.worker_rfile, self.worker_wfile, self.worker_sock):
            if obj:
                try:
                    obj.close()
                except OSError:
                    pass
        self.worker_rfile = self.worker_wfile = self.worker_sock = None
        if self.worker_proc:
            try:
                if self.worker_proc.poll() is None:
                    self.worker_proc.terminate()
                self.worker_proc.wait(timeout=5)
            except Exception:
                try:
                    self.worker_proc.kill()
                except Exception:
                    pass
            self.worker_proc = None
        if self.worker_tmp:
            try:
                self.worker_tmp.cleanup()
            except Exception:
                pass
            self.worker_tmp = None

    def _ensure_worker(self):
        if self.worker_proc and self.worker_proc.poll() is None and self.worker_sock:
            return
        self._stop_worker()
        if self.game_copy is None:
            ensure_probe_built(self.game_dir, self.dotnet)
            self.game_copy = ensure_sandbox(self.game_dir)

        self.worker_tmp = tempfile.TemporaryDirectory(prefix="SpireReviewWorker-")
        tmp = Path(self.worker_tmp.name)
        userdir = tmp / "roaming" / "SpireReviewWorker"
        settings = userdir / "default" / "1" / "settings.save"
        settings.parent.mkdir(parents=True)
        settings.write_text(json.dumps({
            "schema_version": 8,
            "mod_settings": {"mods_enabled": True},
            "volume_master": 0.0,
            "volume_sfx": 0.0,
            "volume_bgm": 0.0,
            "volume_ambience": 0.0,
        }), encoding="utf-8")
        log_path = tmp / "worker_engine.log"
        env = dict(
            os.environ,
            APPDATA=str(userdir.parent),
            LOCALAPPDATA=str(tmp / "local"),
            SPIRE_REVIEW_REPLAY_USERDIR=userdir.as_posix(),
            SPIRE_REVIEW_WORKER_SERVER=f"127.0.0.1:{self.worker_port}",
        )
        env.pop("SPIRE_REVIEW_EXECUTION_FRAMES", None)
        env.pop("SPIRE_REVIEW_MODEL_SERVER", None)
        command = [
            str(self.game_copy / "SlayTheSpire2.exe"),
            "--headless",
            "--audio-driver", "Dummy",
            "--force-steam=off",
            "--path", str(self.game_copy),
            "--log-file", str(log_path),
            "--script", str(self.game_copy / "probe_worker.gd"),
        ]
        self.worker_proc = subprocess.Popen(
            command, cwd=self.game_copy, env=env,
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            creationflags=_NO_WINDOW, startupinfo=_hidden_startupinfo(),
        )
        conn, _ = self.listen_sock.accept()
        conn.settimeout(90.0)
        self.worker_sock = conn
        self.worker_rfile = conn.makefile("r", encoding="utf-8")
        self.worker_wfile = conn.makefile("w", encoding="utf-8")
        ready_line = self.worker_rfile.readline()
        if not ready_line or json.loads(ready_line).get("type") != "ready":
            self._stop_worker()
            raise RuntimeError("Headless worker failed to signal ready")

    def warmup(self, model_path: Path | None = None):
        with self.lock:
            self.last_activity = time.monotonic()
            if model_path and model_path.is_file():
                self.get_engine(model_path)
            self._ensure_worker()

    def _run_worker_job(self, job_payload: dict, model_path: Path, output_path: Path | None = None):
        with self.lock:
            self.last_activity = time.monotonic()
            t0 = time.monotonic()
            engine, model_sha, reset_flags = self.get_engine(model_path)
            engine.reset_game("takeover")
            self._ensure_worker()

            out_tmp = Path(self.worker_tmp.name) / f"out_{int(time.time() * 1000)}.json"
            payload = dict(job_payload, output=str(out_tmp), resetFlags=reset_flags)
            try:
                self.worker_wfile.write(json.dumps(payload) + "\n")
                self.worker_wfile.flush()

                while True:
                    line = self.worker_rfile.readline()
                    if not line:
                        self._stop_worker()
                        raise RuntimeError("Headless worker disconnected during job")
                    msg = json.loads(line)
                    mtype = msg.get("type")
                    if mtype == "infer":
                        try:
                            frame_bytes = base64.b64decode(msg["frame"])
                            prev_action = msg.get("prevAction")
                            req_id = int(msg.get("step", 0))
                            resp = engine.infer(
                                req_id=req_id,
                                game="takeover",
                                frame_bytes=frame_bytes,
                                prev_action=-1 if prev_action is None else int(prev_action),
                            )
                            if not resp.get("ok"):
                                raise ValueError(resp.get("error", "inference failed"))
                            chosen = engine.games["takeover"].pending_recommended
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
                        self.worker_wfile.write(json.dumps(reply) + "\n")
                        self.worker_wfile.flush()
                    elif mtype == "done":
                        if not msg.get("ok"):
                            raise RuntimeError(msg.get("error", "Worker job failed"))
                        break
            except Exception:
                # Reset broken/timed-out worker socket immediately so subsequent jobs never hit "cannot read from timed out object"
                self._stop_worker()
                raise

            result = json.loads(out_tmp.read_text(encoding="utf-8-sig"))
            out_tmp.unlink(missing_ok=True)
            result["model"] = {
                "file": model_path.name,
                "sha256": model_sha,
                "resetFlags": reset_flags,
            }
            result["elapsedSeconds"] = round(time.monotonic() - t0, 2)
            if output_path:
                output_path.parent.mkdir(parents=True, exist_ok=True)
                output_path.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
            self.last_activity = time.monotonic()
            return result

    def run_job(self, mcr_path: Path, model_path: Path, output_path: Path | None = None, from_turn: int = 1, max_turns: int = 0):
        res = self._run_worker_job(
            {"type": "run", "mcr": mcr_path.resolve().as_posix(), "fromTurn": max(1, int(from_turn)), "maxTurns": max(0, int(max_turns))},
            model_path,
            output_path,
        )
        res["mcr"] = mcr_path.name
        return res

    def run_shop_job(self, save_path: Path, model_path: Path, output_path: Path | None = None):
        return self._run_worker_job({"type": "run_shop", "save": str(save_path.resolve())}, model_path, output_path)

    def shutdown(self):
        with self.lock:
            self._stop_worker()
            try:
                self.listen_sock.close()
            except OSError:
                pass


def serve(args):
    daemon = WarmReplayDaemon(args.game, args.dotnet, args.parent_pid, args.idle_timeout)

    class ClientHandler(socketserver.StreamRequestHandler):
        def handle(self):
            raw = self.rfile.readline()
            if not raw:
                return
            try:
                req = json.loads(raw.decode("utf-8"))
                cmd = req.get("cmd", "run")
                if cmd == "ping":
                    resp = {"ok": True, "pid": os.getpid()}
                elif cmd == "warmup":
                    mp = Path(req["model"]) if req.get("model") else None
                    threading.Thread(target=daemon.warmup, args=(mp,), daemon=True).start()
                    resp = {"ok": True, "warming": True}
                elif cmd == "shutdown":
                    resp = {"ok": True}
                    threading.Thread(target=server.shutdown, daemon=True).start()
                elif cmd == "run_shop":
                    res = daemon.run_shop_job(
                        Path(req["save"]),
                        Path(req["model"]),
                        Path(req["output"]) if req.get("output") else None,
                    )
                    resp = {"ok": True, "result": res}
                else:
                    res = daemon.run_job(
                        Path(req["mcr"]),
                        Path(req["model"]),
                        Path(req["output"]) if req.get("output") else None,
                        from_turn=int(req.get("fromTurn", 1)),
                        max_turns=int(req.get("maxTurns", 0)),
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
        "parentPid": args.parent_pid,
        "gameDir": str(args.game.resolve()),
    }), encoding="utf-8")

    def watchdog():
        parent_handle = None
        if os.name == "nt" and args.parent_pid > 0:
            SYNCHRONIZE = 0x00100000
            parent_handle = ctypes.windll.kernel32.OpenProcess(SYNCHRONIZE, False, args.parent_pid)
        try:
            while True:
                if parent_handle:
                    # Blocks up to 500ms, wakes up IMMEDIATELY (0ms latency) the instant parent game exits.
                    res = ctypes.windll.kernel32.WaitForSingleObject(parent_handle, 500)
                    if res != 0x00000102:  # not WAIT_TIMEOUT -> parent exited
                        daemon._stop_worker()
                        server.shutdown()
                        return
                else:
                    time.sleep(0.5)
                    if args.parent_pid > 0 and not pid_alive(args.parent_pid):
                        daemon._stop_worker()
                        server.shutdown()
                        return
                if time.monotonic() - daemon.last_activity > args.idle_timeout:
                    daemon._stop_worker()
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
        try:
            if info_path.is_file() and json.loads(info_path.read_text(encoding="utf-8")).get("pid") == os.getpid():
                info_path.unlink(missing_ok=True)
        except Exception:
            pass


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", default=Path(r"D:\Programs\Steam\steamapps\common\Slay the Spire 2"), type=Path)
    parser.add_argument("--dotnet", default=find_dotnet())
    parser.add_argument("--parent-pid", type=int, default=0)
    parser.add_argument("--idle-timeout", type=float, default=600.0)
    serve(parser.parse_args())
