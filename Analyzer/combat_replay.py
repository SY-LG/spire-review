"""Run a full model-driven combat replay via the persistent warm headless STS2 daemon."""
import argparse
import json
from pathlib import Path
import socket
import subprocess
import sys
import time

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

from replay_daemon import daemon_info_path, find_dotnet, pid_alive  # noqa: E402


def _send_request(port: int, payload: dict, token: str = "", timeout: float = 45.0) -> dict:
    body = dict(payload)
    if token:
        body["token"] = token
    with socket.create_connection(("127.0.0.1", port), timeout=timeout) as sock:
        sock.settimeout(timeout)
        sock.sendall((json.dumps(body, ensure_ascii=False) + "\n").encode("utf-8"))
        rfile = sock.makefile("r", encoding="utf-8")
        try:
            while True:
                line = rfile.readline()
                if not line:
                    raise ConnectionError("Replay daemon closed connection unexpectedly")
                msg = json.loads(line)
                # Keepalive events ("queued" while waiting for a worker slot, "running" during active replay)
                # reset the liveness timer without consuming execution timeout budget.
                if "ok" in msg:
                    return msg
        finally:
            rfile.close()


def _get_live_daemon(game_dir: Path) -> tuple[int, str] | None:
    info_path = daemon_info_path()
    if not info_path.is_file():
        return None
    try:
        info = json.loads(info_path.read_text(encoding="utf-8"))
        if not pid_alive(int(info.get("pid", 0))):
            return None
        if Path(info.get("gameDir", "")).resolve() != game_dir.resolve():
            return None
        port = int(info["port"])
        token = str(info.get("token", ""))
        pong = _send_request(port, {"cmd": "ping"}, token=token, timeout=3.0)
        if pong.get("ok"):
            return (port, token)
    except Exception:
        return None
    return None


def ensure_daemon(game_dir: Path, dotnet: str, parent_pid: int, idle_timeout: float) -> tuple[int, str]:
    live = _get_live_daemon(game_dir)
    if live is not None:
        return live

    cmd = [
        sys.executable,
        str(HERE / "replay_daemon.py"),
        "--game", str(game_dir),
        "--dotnet", dotnet,
        "--parent-pid", str(parent_pid),
        "--idle-timeout", str(idle_timeout),
    ]
    flags = (subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP) if hasattr(subprocess, "CREATE_NO_WINDOW") else 0
    si = None
    if hasattr(subprocess, "STARTUPINFO"):
        si = subprocess.STARTUPINFO()
        si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        si.wShowWindow = 0
    subprocess.Popen(
        cmd,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        creationflags=flags,
        startupinfo=si,
        close_fds=True,
    )

    deadline = time.monotonic() + 20.0
    while time.monotonic() < deadline:
        live = _get_live_daemon(game_dir)
        if live is not None:
            return live
        time.sleep(0.25)
    raise RuntimeError("Timed out starting SpireReview warm replay daemon")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mcr", nargs="?", type=Path, help="Path to native combat .mcr file")
    parser.add_argument("--shop-save", type=Path, help="Path to archived shop SerializableRun .run.json")
    parser.add_argument("--rest-save", type=Path, help="Path to archived campfire SerializableRun .run.json")
    parser.add_argument("--reward-save", type=Path, help="Path to archived post-combat reward SerializableRun .post.run.json")
    parser.add_argument("--batch-report", type=Path, help="Start/watch unified-pool batch turn analysis for a report JSON")
    parser.add_argument("--batch-prioritize", type=str, help="Prioritize floor:combat[:turn] in active batch job")
    parser.add_argument("--workers", type=int, default=2, help="Max parallel workers for batch turn analysis (1-6)")
    parser.add_argument("--time-scale", type=float, default=0.0, help="Headless engine time_scale override")
    parser.add_argument("--warmup", action="store_true", help="Start daemon and warm up headless worker + model asynchronously")
    parser.add_argument("--model", type=Path, help="Path to character .pt checkpoint")
    parser.add_argument("--game", default=Path(r"D:\Programs\Steam\steamapps\common\Slay the Spire 2"), type=Path)
    parser.add_argument("--dotnet", default=find_dotnet())
    parser.add_argument("--output", type=Path)
    parser.add_argument("--from-turn", type=int, default=1, help="Turn number from which the model takes over (default 1)")
    parser.add_argument("--max-turns", type=int, default=0, help="Stop after N model-controlled turns (0 = full combat)")
    parser.add_argument("--max-seconds", type=int, default=180, help="Safety time limit for a single combat replay in seconds")
    parser.add_argument("--event-choices", type=str, default="", help="Optional JSON array of event option TextKeys before an event combat")
    parser.add_argument("--parent-pid", type=int, default=0, help="Auto-shutdown daemon when this PID exits")
    parser.add_argument("--idle-timeout", type=float, default=600.0)
    args = parser.parse_args()

    port, token = ensure_daemon(args.game, args.dotnet, args.parent_pid, args.idle_timeout)
    ts = args.time_scale if args.time_scale and args.time_scale > 0 else None

    if args.batch_prioritize:
        if not args.output:
            parser.error("--output is required with --batch-prioritize")
        parts = [int(x) for x in args.batch_prioritize.split(":")]
        fl, cb = parts[0], parts[1]
        tn = parts[2] if len(parts) >= 3 else 0
        resp = _send_request(port, {
            "cmd": "batch_prioritize",
            "output": str(args.output.resolve()),
            "floor": fl,
            "combat": cb,
            "turn": tn,
        }, token=token, timeout=10.0)
        if not resp.get("ok"):
            sys.exit(resp.get("error", "Prioritize failed"))
        print(json.dumps(resp))
        return

    if args.batch_report:
        if not args.model or not args.output:
            parser.error("--model and --output are required with --batch-report")
        resp = _send_request(port, {
            "cmd": "batch_start",
            "report": str(args.batch_report.resolve()),
            "model": str(args.model.resolve()),
            "output": str(args.output.resolve()),
            "maxWorkers": max(1, min(6, int(args.workers))),
            "timeScale": ts,
        }, token=token, timeout=15.0)
        if not resp.get("ok"):
            sys.exit(resp.get("error", "Batch start failed"))
        last_line = ""
        while True:
            st_resp = _send_request(port, {
                "cmd": "batch_status",
                "output": str(args.output.resolve()),
            }, token=token, timeout=10.0)
            st = st_resp.get("status") if st_resp.get("ok") else None
            if not st:
                break
            line = f"PROGRESS {st['done']}/{max(1, st['total'])} {st['floor']} {st['turn']} {st['diffs']} {st['eta']} {st['stage']}"
            if line != last_line:
                print(line, file=sys.stderr, flush=True)
                last_line = line
            if st.get("workers"):
                print("WORKERS " + json.dumps(st["workers"], ensure_ascii=False), file=sys.stderr, flush=True)
            if not st.get("running"):
                if st.get("error"):
                    sys.exit(st["error"])
                break
            time.sleep(0.6)
        print(json.dumps({"status": "completed", "output": str(args.output.resolve())}))
        return

    if args.warmup:
        resp = _send_request(port, {
            "cmd": "warmup",
            "model": str(args.model.resolve()) if args.model else None,
            "timeScale": ts,
        }, token=token, timeout=10.0)
        if not resp.get("ok"):
            sys.exit(resp.get("error", "Warmup failed"))
        print(json.dumps(resp))
        return

    if not args.model:
        parser.error("--model is required unless --warmup is set")

    if args.shop_save:
        resp = _send_request(port, {
            "cmd": "run_shop",
            "save": str(args.shop_save.resolve()),
            "model": str(args.model.resolve()),
            "output": str(args.output.resolve()) if args.output else None,
            "timeScale": ts,
        }, token=token)
        if not resp.get("ok"):
            sys.exit(resp.get("error", "Warm shop replay failed"))
        res = resp["result"]
        if args.output:
            print(json.dumps({
                "status": res.get("status"),
                "floor": res.get("floor"),
                "startGold": res.get("startGold"),
                "finalGold": res.get("finalGold"),
                "stepsCount": len(res.get("steps") or []),
                "elapsedSeconds": res.get("elapsedSeconds"),
            }, ensure_ascii=False))
        else:
            print(json.dumps(res, ensure_ascii=False))
        return

    if args.rest_save:
        resp = _send_request(port, {
            "cmd": "run_rest",
            "save": str(args.rest_save.resolve()),
            "model": str(args.model.resolve()),
            "output": str(args.output.resolve()) if args.output else None,
            "timeScale": ts,
        }, token=token)
        if not resp.get("ok"):
            sys.exit(resp.get("error", "Warm rest replay failed"))
        res = resp["result"]
        if args.output:
            print(json.dumps({
                "status": res.get("status"),
                "floor": res.get("floor"),
                "startHp": res.get("startHp"),
                "finalHp": res.get("finalHp"),
                "actionsCount": len(res.get("actions") or []),
            }, ensure_ascii=False))
        else:
            print(json.dumps(res, ensure_ascii=False))
        return

    if args.reward_save:
        resp = _send_request(port, {
            "cmd": "run_reward",
            "save": str(args.reward_save.resolve()),
            "model": str(args.model.resolve()),
            "output": str(args.output.resolve()) if args.output else None,
            "timeScale": ts,
        }, token=token)
        if not resp.get("ok"):
            sys.exit(resp.get("error", "Warm reward replay failed"))
        res = resp["result"]
        if args.output:
            print(json.dumps({
                "status": res.get("status"),
                "floor": res.get("floor"),
                "startGold": res.get("startGold"),
                "finalGold": res.get("finalGold"),
                "actionsCount": len(res.get("actions") or []),
            }, ensure_ascii=False))
        else:
            print(json.dumps(res, ensure_ascii=False))
        return

    if not args.mcr:
        parser.error("mcr path is required unless --warmup or --shop-save is set")

    req_run = {
        "cmd": "run",
        "mcr": str(args.mcr.resolve()),
        "model": str(args.model.resolve()),
        "output": str(args.output.resolve()) if args.output else None,
        "fromTurn": max(0, int(args.from_turn)),
        "maxTurns": max(0, int(args.max_turns)),
        "maxSeconds": max(30, min(1800, int(args.max_seconds))),
        "timeScale": ts,
    }
    if args.event_choices:
        try:
            evc = json.loads(args.event_choices)
            if isinstance(evc, list) and evc:
                req_run["eventChoices"] = evc
        except Exception:
            pass
    resp = _send_request(port, req_run, token=token)
    if not resp.get("ok"):
        sys.exit(resp.get("error", "Warm combat replay failed"))

    result = resp["result"]
    print(json.dumps({
        "status": result.get("status"),
        "victory": result.get("victory"),
        "startHp": result.get("startHp"),
        "finalHp": result.get("finalHp"),
        "hpLost": result.get("hpLost"),
        "turnsCount": result.get("turnsCount"),
        "stepsCount": result.get("stepsCount"),
        "potionsUsed": result.get("potionsUsed"),
        "elapsedSeconds": result.get("elapsedSeconds"),
    }, ensure_ascii=False))


if __name__ == "__main__":
    main()
