"""Run a full model-driven combat replay from a native .mcr file using an isolated headless STS2 engine."""
import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import shutil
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

SCRIPT = """extends SceneTree
func _initialize():
    call_deferred("start")
func start():
    if OS.get_user_data_dir().simplify_path() != OS.get_environment("SPIRE_REVIEW_REPLAY_USERDIR"):
        quit(2)
        return
    var game = load("res://scenes/game.tscn").instantiate()
    game.set("StartOnMainMenu", false)
    root.add_child(game)
    await create_timer(5.0).timeout
    Engine.time_scale = 3.0
    var test = load("res://scenes/debug/multiplayer_test.tscn").instantiate()
    root.add_child(test)
    test.call("LoadReplay", OS.get_environment("SPIRE_REVIEW_MCR"))
"""


def find_dotnet():
    local = WORKSPACE / "tools" / "dotnet" / "dotnet.exe"
    return str(local) if local.is_file() else "dotnet"


def ensure_probe_built(game_dir: Path, dotnet: str):
    env = dict(os.environ)
    dotnet_home = WORKSPACE / "tools" / "dotnet-home"
    if dotnet_home.is_dir():
        env["DOTNET_CLI_HOME"] = str(dotnet_home)
    ref_dll = PROBE_DIR / "obj" / "ref-game" / "sts2.dll"
    if not ref_dll.is_file():
        subprocess.run(
            [dotnet, "run", "--project", str(REPO / "Tools" / "PublicReference"), "-c", "Release",
             "--", str(game_dir / "data_sts2_windows_x86_64" / "sts2.dll"), str(ref_dll)],
            check=True, env=env, stdout=subprocess.DEVNULL
        )
    subprocess.run(
        [dotnet, "build", str(PROBE_DIR / f"{PROBE_NAME}.csproj"), "-c", "Release",
         f"-p:GameDir={game_dir}"],
        check=True, env=env, stdout=subprocess.DEVNULL
    )


def ensure_sandbox(game_dir: Path) -> Path:
    """Maintain a reusable Steam-free game copy in %LOCALAPPDATA% so subsequent replays skip copying 2GB."""
    sandbox = Path(os.environ.get("LOCALAPPDATA", tempfile.gettempdir())) / "SpireReview" / "replay-sandbox"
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

    # Always refresh the lightweight probe mod & vocab
    mods_dir = game_copy / "mods" / PROBE_NAME
    if mods_dir.exists():
        shutil.rmtree(mods_dir)
    mods_dir.mkdir(parents=True, exist_ok=True)
    shutil.copy2(PROBE_DIR / "bin" / "Release" / "net9.0" / f"{PROBE_NAME}.dll", mods_dir)
    shutil.copy2(PROBE_DIR / f"{PROBE_NAME}.json", mods_dir)
    vocab_dst = mods_dir / "vocab"
    vocab_dst.mkdir(exist_ok=True)
    for name in ("vocab.json", "catalog.json"):
        shutil.copy2(VENDOR / "vocab" / name, vocab_dst)

    (game_copy / "probe.gd").write_text(SCRIPT, encoding="utf-8")
    return game_copy


def start_model_server(engine):
    game_id = "takeover"

    class Handler(socketserver.StreamRequestHandler):
        def handle(self):
            for raw_line in self.rfile:
                line = raw_line.decode("utf-8").strip()
                if not line:
                    continue
                try:
                    req = json.loads(line)
                    frame_bytes = base64.b64decode(req["frame"])
                    prev_action = req.get("prevAction")
                    req_id = int(req.get("step", 0))
                    resp = engine.infer(
                        req_id=req_id,
                        game=game_id,
                        frame_bytes=frame_bytes,
                        prev_action=-1 if prev_action is None else int(prev_action),
                    )
                    if not resp.get("ok"):
                        raise ValueError(resp.get("error", "inference failed"))
                    chosen = engine.games[game_id].pending_recommended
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
                self.wfile.write((json.dumps(reply) + "\n").encode("utf-8"))
                self.wfile.flush()

    server = socketserver.TCPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    return server


def run_takeover(mcr_path: Path, model_path: Path, game_dir: Path, dotnet: str, output_path: Path | None = None, log_out: Path | None = None):
    from infer import AdvisorEngine, load_model, resolve_device

    model = load_model(model_path.resolve(), device=resolve_device("cpu"), vocab_dir=VENDOR / "vocab")
    engine = AdvisorEngine.from_loaded_model(model, ux_guard=True, allow_auto_switch=False)

    ensure_probe_built(game_dir, dotnet)
    game_copy = ensure_sandbox(game_dir)

    server = start_model_server(engine)
    host, port = server.server_address
    try:
        with tempfile.TemporaryDirectory(prefix="SpireReviewTakeover-") as tmp_str:
            tmp = Path(tmp_str)
            userdir = tmp / "roaming" / tmp.name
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
            (game_copy / "override.cfg").write_text(
                f'[application]\nconfig/use_custom_user_dir=true\nconfig/custom_user_dir_name="{tmp.name}"\n',
                encoding="utf-8",
            )
            log_path = tmp / "engine.log"
            out_file = tmp / "takeover.json"
            env = dict(
                os.environ,
                APPDATA=str(userdir.parent),
                LOCALAPPDATA=str(tmp / "local"),
                SPIRE_REVIEW_REPLAY_USERDIR=userdir.as_posix(),
                SPIRE_REVIEW_MCR=mcr_path.resolve().as_posix(),
                SPIRE_REVIEW_MODEL_SERVER=f"{host}:{port}",
                SPIRE_REVIEW_MODEL_OUTPUT=str(out_file),
                SPIRE_REVIEW_RESET_FLAGS=str(model.reset_flags),
            )
            env.pop("SPIRE_REVIEW_EXECUTION_FRAMES", None)
            command = [
                str(game_copy / "SlayTheSpire2.exe"),
                "--headless",
                "--audio-driver", "Dummy",
                "--force-steam=off",
                "--path", str(game_copy),
                "--log-file", str(log_path),
                "--script", str(game_copy / "probe.gd"),
            ]
            with subprocess.Popen(
                command, cwd=game_copy, env=env,
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                creationflags=subprocess.CREATE_NO_WINDOW,
            ) as proc:
                deadline = time.monotonic() + 120
                while time.monotonic() < deadline and proc.poll() is None:
                    if out_file.is_file():
                        break
                    time.sleep(0.3)
                if proc.poll() is None:
                    proc.terminate()
                proc.wait(timeout=10)

            if log_out and log_path.is_file():
                shutil.copy2(log_path, log_out)

            if not out_file.is_file():
                tail = ""
                if log_path.is_file():
                    tail = "\n".join(log_path.read_text(encoding="utf-8", errors="replace").splitlines()[-25:])
                raise RuntimeError(f"Model takeover did not produce output.\nEngine log tail:\n{tail}")

            result = json.loads(out_file.read_text(encoding="utf-8-sig"))
            result["model"] = {
                "file": model_path.name,
                "sha256": hashlib.sha256(model_path.read_bytes()).hexdigest(),
                "resetFlags": model.reset_flags,
            }
            result["mcr"] = mcr_path.name
            if output_path:
                output_path.parent.mkdir(parents=True, exist_ok=True)
                output_path.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
            return result
    finally:
        server.shutdown()
        server.server_close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mcr", type=Path, help="Path to native combat .mcr file")
    parser.add_argument("--model", required=True, type=Path, help="Path to character .pt checkpoint")
    parser.add_argument("--game", default=Path(r"D:\Programs\Steam\steamapps\common\Slay the Spire 2"), type=Path)
    parser.add_argument("--dotnet", default=find_dotnet())
    parser.add_argument("--output", type=Path)
    parser.add_argument("--log", type=Path)
    args = parser.parse_args()
    result = run_takeover(args.mcr, args.model, args.game, args.dotnet, args.output, args.log)
    print(json.dumps({
        "status": result.get("status"),
        "victory": result.get("victory"),
        "startHp": result.get("startHp"),
        "finalHp": result.get("finalHp"),
        "hpLost": result.get("hpLost"),
        "turnsCount": result.get("turnsCount"),
        "stepsCount": result.get("stepsCount"),
        "potionsUsed": result.get("potionsUsed"),
    }, ensure_ascii=False))


if __name__ == "__main__":
    main()
