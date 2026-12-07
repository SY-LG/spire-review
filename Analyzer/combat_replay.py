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


def _send_request(port: int, payload: dict, timeout: float = 150.0) -> dict:
    with socket.create_connection(("127.0.0.1", port), timeout=timeout) as sock:
        sock.settimeout(timeout)
        sock.sendall((json.dumps(payload, ensure_ascii=False) + "\n").encode("utf-8"))
        buf = bytearray()
        while True:
            chunk = sock.recv(65536)
            if not chunk:
                break
            buf.extend(chunk)
            if b"\n" in chunk:
                break
        return json.loads(buf.decode("utf-8").strip())


def _get_live_daemon_port(game_dir: Path) -> int | None:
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
        pong = _send_request(port, {"cmd": "ping"}, timeout=3.0)
        if pong.get("ok"):
            return port
    except Exception:
        return None
    return None


def ensure_daemon(game_dir: Path, dotnet: str, parent_pid: int, idle_timeout: float) -> int:
    port = _get_live_daemon_port(game_dir)
    if port is not None:
        return port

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
        port = _get_live_daemon_port(game_dir)
        if port is not None:
            return port
        time.sleep(0.25)
    raise RuntimeError("Timed out starting SpireReview warm replay daemon")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mcr", nargs="?", type=Path, help="Path to native combat .mcr file")
    parser.add_argument("--shop-save", type=Path, help="Path to archived shop SerializableRun .run.json")
    parser.add_argument("--warmup", action="store_true", help="Start daemon and warm up headless worker + model asynchronously")
    parser.add_argument("--model", type=Path, help="Path to character .pt checkpoint")
    parser.add_argument("--game", default=Path(r"D:\Programs\Steam\steamapps\common\Slay the Spire 2"), type=Path)
    parser.add_argument("--dotnet", default=find_dotnet())
    parser.add_argument("--output", type=Path)
    parser.add_argument("--from-turn", type=int, default=1, help="Turn number from which the model takes over (default 1)")
    parser.add_argument("--max-turns", type=int, default=0, help="Stop after N model-controlled turns (0 = full combat)")
    parser.add_argument("--parent-pid", type=int, default=0, help="Auto-shutdown daemon when this PID exits")
    parser.add_argument("--idle-timeout", type=float, default=600.0)
    args = parser.parse_args()

    port = ensure_daemon(args.game, args.dotnet, args.parent_pid, args.idle_timeout)
    if args.warmup:
        resp = _send_request(port, {
            "cmd": "warmup",
            "model": str(args.model.resolve()) if args.model else None,
        }, timeout=10.0)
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
        })
        if not resp.get("ok"):
            sys.exit(resp.get("error", "Warm shop replay failed"))
        print(json.dumps(resp["result"], ensure_ascii=False))
        return

    if not args.mcr:
        parser.error("mcr path is required unless --warmup or --shop-save is set")

    resp = _send_request(port, {
        "cmd": "run",
        "mcr": str(args.mcr.resolve()),
        "model": str(args.model.resolve()),
        "output": str(args.output.resolve()) if args.output else None,
        "fromTurn": max(1, int(args.from_turn)),
        "maxTurns": max(0, int(args.max_turns)),
    })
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
