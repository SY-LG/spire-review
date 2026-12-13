"""Resolve a completed history entry to its offline report."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from version_compat import MIN_REPORT_VERSION, version_gte  # noqa: E402


def association(journal, run_id, model_hash):
    if not re.fullmatch(r"[0-9A-F]{64}", run_id) or not re.fullmatch(r"[0-9a-f]{64}", model_hash):
        raise ValueError("Invalid run or checkpoint identity")
    return journal.parent / "reports-index" / f"{run_id}.{model_hash}.json"


def register(journal, run_id, model_hash, output):
    index = association(journal, run_id, model_hash)
    index.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=index.parent, delete=False) as stream:
        tmp = Path(stream.name)
    try:
        tmp.write_text(json.dumps(str(output.resolve())), encoding="utf8")
        os.replace(tmp, index)
    finally:
        tmp.unlink(missing_ok=True)


def default_report_path(journal, header, model_hash):
    return journal.parent / "reports" / f"{header['historyStartTime']}-{header['character']}-{model_hash[:12]}.json"


def resolve_report(journal, models):
    with journal.open("rb") as stream:
        header = json.loads(stream.readline())
    run_id, character = header["runId"], header["character"]
    mode = header.get("mode")
    if mode and mode != "Standard":
        mode_zh = {"Blitz": "极速模式", "Daily": "每日挑战", "Dread": "恐惧模式", "Custom": "自定义模式"}.get(mode, mode)
        raise ValueError(f"暂不支持「{mode_zh}」对局的模型复盘（当前仅支持单人标准模式）")
    if header.get("modifiers"):
        raise ValueError("暂不支持包含自定义词条的对局复盘（当前仅支持无词条的单人标准模式）")
    if header.get("custom") and header.get("ascension") != 10:
        raise ValueError("暂不支持该自定义种子对局的模型复盘（仅支持常规标准模式或进阶 10 自定义种子）")
    if character not in {"IRONCLAD","SILENT","DEFECT","REGENT","NECROBINDER","FOOL"}:
        raise ValueError("当前角色没有默认权重")
    # The selected local release contains exactly one pinned checkpoint per character.
    files = list(models.glob(character + "-*.pt"))
    if len(files) != 1:
        raise ValueError(f"{character} 需要唯一的默认权重 · {models}")
    model = files[0]
    digest = hashlib.sha256()
    with model.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    key = digest.hexdigest()
    index = association(journal, run_id, key)
    default = default_report_path(journal, header, key)
    legacy = journal.with_suffix(f".{key}.json")
    candidates = [default, legacy]
    if index.is_file():
        try:
            candidates.insert(0, Path(json.loads(index.read_text(encoding="utf8"))))
        except (OSError, ValueError, TypeError):
            pass
    def matches(path):
        try:
            report = json.loads(path.read_bytes())
            return (version_gte(report.get("modVersion"), MIN_REPORT_VERSION)
                    and report.get("runId") == run_id and report.get("character") == character
                    and report.get("mode") == "inference" and (report.get("model") or {}).get("sha256") == key
                    and isinstance(report.get("steps"), list))
        except (OSError, ValueError, AttributeError):
            return False
    for path in candidates:
        if matches(path):
            return path.resolve()
    env = {**os.environ, "OMP_NUM_THREADS": "2", "MKL_NUM_THREADS": "2"}
    subprocess.run([sys.executable, str(Path(__file__).with_name("review.py")), str(journal),
                    "--model", str(model), "--output", str(default)],
                   check=True, stdout=sys.stderr, env=env,
                   creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if not matches(default):
        raise ValueError("分析结果与本局或权重不匹配")
    return default.resolve()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("journal", type=Path)
    parser.add_argument("models", type=Path)
    args = parser.parse_args()
    try:
        print(resolve_report(args.journal, args.models))
    except subprocess.CalledProcessError as exc:
        sys.exit(f"离线分析进程异常退出（退出码 {exc.returncode}）")
    except (OSError, ValueError) as exc:
        sys.exit(str(exc))
