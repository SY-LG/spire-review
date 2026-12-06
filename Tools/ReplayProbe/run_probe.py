"""Run one native v114 combat replay in a temporary, Steam-free Windows game copy."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import time

PROBE = "SpireReviewReplayProbe"
HERE = Path(__file__).resolve().parent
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
    await create_timer(6.0).timeout
    Engine.time_scale = 3.0
    var test = load("res://scenes/debug/multiplayer_test.tscn").instantiate()
    root.add_child(test)
    test.call("LoadReplay", OS.get_environment("SPIRE_REVIEW_MCR"))
"""


def inspect(log, fixture):
    if "Replay state diver" in log or "does not match ours" in log:
        raise ValueError("Native replay compatibility or checksum mismatch")
    header = re.search(r"ReplayProbe events=(\d+) checksums=(\d+) first=(\d+)", log)
    end = re.search(r"ReplayProbe combat-ended hp=(\d+)", log)
    if not (header and end and "ReplayProbe submitted the final event" in log):
        return None
    events, count, first = map(int, header.groups())
    ids = [int(x) for x in re.findall(r"Generating checksum for context: .* id: (\d+)", log)]
    if len(ids) < count:
        return None
    if not count or ids != list(range(first, first + count)):
        raise ValueError("Incomplete or out-of-order checksum coverage")
    actions = []
    for line in log.splitlines():
        if not line.endswith(" began executing"):
            continue
        card = re.search(r"PlayCardAction card: CARD\.(\w+) \(\d+\) index: (\d+) targetid: (\d*)", line)
        turn = re.search(r"EndPlayerTurnAction for player \d+ turn (\d+)", line)
        if card:
            actions.append([card[1], int(card[2]), int(card[3]) if card[3] else None])
        elif turn:
            actions.append(["END", int(turn[1])])
    if fixture and actions != fixture["expected"]:
        raise ValueError("Card instances, targets or end-turn sequence differ from fixture")
    return dict(events=events, checksums=count, cards_and_end_turns=len(actions),
                reference_matched=True if fixture else None, final_hp=int(end[1]))


def run(args, tmp):
    game = args.game.resolve()
    if json.loads((game / "release_info.json").read_text())["commit"] != "a7b9a9c0":
        raise ValueError("This probe was validated with v114 a7b9a9c0")
    replay = args.replay.resolve(strict=True)
    fixture = json.loads(args.fixture.read_text()) if args.fixture else None
    if fixture and hashlib.sha256(replay.read_bytes()).hexdigest() != fixture["sha256"]:
        raise ValueError("Fixture belongs to another replay")
    subprocess.run([args.dotnet, "run", "--project", str(HERE.parent / "PublicReference"), "-c", "Release",
                    "--", str(game / "data_sts2_windows_x86_64/sts2.dll"),
                    str(HERE / "obj/ref-game/sts2.dll")], check=True)
    subprocess.run([args.dotnet, "build", str(HERE / (PROBE + ".csproj")), "-c", "Release",
                    "-p:GameDir=" + str(game)], check=True)
    copy = tmp / "game"
    copy.mkdir()
    for src in [*game.glob("*.dll"), game / "SlayTheSpire2.exe", game / "SlayTheSpire2.pck",
                game / "release_info.json"]:
        shutil.copy2(src, copy)
    for name in ("data_sts2_windows_x86_64", "controller_config"):
        shutil.copytree(game / name, copy / name)
    mods = copy / "mods" / PROBE
    mods.mkdir(parents=True)
    shutil.copy2(HERE / "bin/Release/net9.0" / (PROBE + ".dll"), mods)
    shutil.copy2(HERE / (PROBE + ".json"), mods)
    if args.frames:
        (mods / "vocab").mkdir()
        for name in ("vocab.json", "catalog.json"):
            shutil.copy2(HERE.parents[1] / "vendor/spire-advisor/vocab" / name, mods / "vocab")
        if args.frames.exists():
            raise FileExistsError(args.frames)
    userdir = tmp / "roaming" / tmp.name
    settings = userdir / "default/1/settings.save"
    settings.parent.mkdir(parents=True)
    settings.write_text(json.dumps({"schema_version": 8, "mod_settings": {"mods_enabled": True}}))
    (copy / "override.cfg").write_text('[application]\nconfig/use_custom_user_dir=true\n'
                                        f'config/custom_user_dir_name="{tmp.name}"\n')
    script = copy / "probe.gd"
    script.write_text(SCRIPT)
    log_path = tmp / "engine.log"
    env = dict(os.environ, APPDATA=str(userdir.parent), LOCALAPPDATA=str(tmp / "local"),
               SPIRE_REVIEW_REPLAY_USERDIR=userdir.as_posix(), SPIRE_REVIEW_MCR=replay.as_posix())
    env.pop("SPIRE_REVIEW_EXECUTION_FRAMES", None)
    if args.frames:
        env["SPIRE_REVIEW_EXECUTION_FRAMES"] = str(tmp / "frames.jsonl")
    command = [copy / "SlayTheSpire2.exe", "--headless", "--force-steam=off", "--path", copy,
               "--log-file", log_path, "--script", script]
    with subprocess.Popen(command, cwd=copy, env=env, stdout=subprocess.DEVNULL,
                          stderr=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW) as proc:
        try:
            deadline = time.monotonic() + 180
            while time.monotonic() < deadline and proc.poll() is None:
                if log_path.exists():
                    result = inspect(log_path.read_text(encoding="utf-8", errors="replace"), fixture)
                    if result:
                        if args.frames:
                            records = [json.loads(line) for line in (tmp / "frames.jsonl").read_text().splitlines()]
                            with args.frames.open("x", encoding="utf-8") as out:
                                for record in records:
                                    out.write(json.dumps(record, separators=(",", ":")) + "\n")
                            began = re.findall(r"^.*Action PlayCardAction card: CARD\.(\w+) \(\d+\) index: (\d+) targetid: (\d*) +began executing$", log_path.read_text(encoding="utf-8").strip(), re.M)
                            paid = [(r["card"], str(r["instance"]), "" if r["target"] is None else str(r["target"])) for r in records if "error" not in r]
                            if len(paid) != len(records) or paid != began:
                                raise ValueError("Pre-payment frames do not match executed plays; see frame output")
                            result["execution_frames"] = len(paid)
                        return result
                time.sleep(0.5)
            raise RuntimeError("Process exited or timed out before complete replay verification")
        finally:
            if proc.poll() is None:
                proc.terminate()
            proc.wait()
            if args.log and log_path.exists():
                with args.log.open("xb") as output, log_path.open("rb") as source:
                    shutil.copyfileobj(source, output)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("replay", type=Path)
    parser.add_argument("--game", required=True, type=Path)
    parser.add_argument("--fixture", type=Path, help="Expected card/turn sequence with replay SHA-256")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--log", type=Path, help="Keep a native diagnostic log at a new path")
    parser.add_argument("--frames", type=Path, help="Write and verify pre-payment public observations at a new path")
    options = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="SpireReviewReplay-") as directory:
        print(json.dumps(run(options, Path(directory))))
