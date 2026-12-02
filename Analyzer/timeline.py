"""Resolve one selected attempt into public events up to its exact save checkpoints."""
import argparse
import json
from pathlib import Path


def read_segment(path):
    rows = []
    with path.open("rb") as stream:
        for line in stream:
            if not line.endswith(b"\n"):
                rows.append({"kind": "gap", "reason": "incomplete final record"})
                break
            row = json.loads(line)
            if row["seq"] != len(rows) + 1:
                raise ValueError(f"{path.name}: missing or repeated sequence {row['seq']}")
            rows.append(row)
    if not rows or rows[0].get("kind") != "segment_started":
        raise ValueError(f"{path.name}: missing segment header")
    return rows


def read_journal(path):
    batches = {}
    incomplete = False
    with path.open("rb") as stream:
        header = json.loads(stream.readline())
        if header.get("schema") != 2:
            raise ValueError("Unsupported journal schema")
        for line in stream:
            if not line.endswith(b"\n"):
                incomplete = True
                break
            batch = json.loads(line)
            index, parent = batch["id"], batch["parent"]
            if index != len(batches) + 1 or not 0 <= parent < index:
                raise ValueError("Invalid journal lineage")
            batches[index] = batch
    lineage = []
    head = len(batches)
    while head:
        batch = batches[head]
        lineage.append(batch["events"])
        head = batch["parent"]
    result = [{"kind": "run_header", "data": header}]
    result.extend(row for batch in reversed(lineage) for row in batch)
    if incomplete:
        result.append({"kind": "gap", "reason": "incomplete final batch"})
    return result


def resolve(path):
    with path.open("rb") as stream:
        if json.loads(stream.readline()).get("schema") == 2:
            return read_journal(path)
    chosen = read_segment(path)
    metadata = chosen[0]["data"]
    if metadata["schema"] != 1:
        raise ValueError("Unsupported recorder schema")
    segments = {metadata["segment"]: chosen}
    checkpoints = {}
    for other in path.parent.glob("*.jsonl"):
        # Inspect only headers of unrelated runs, including files still being created.
        with other.open("rb") as stream:
            line = stream.readline()
        if not line.endswith(b"\n"):
            continue
        head = json.loads(line).get("data", {})
        if any(head.get(k) != metadata[k] for k in ("schema", "historyStartTime", "profile", "character", "mode", "ascension")):
            continue
        sid = head["segment"]
        rows = chosen if other.resolve() == path.resolve() else read_segment(other)
        segments[sid] = rows
        for row in rows:
            if row["kind"] == "checkpoint":
                cursor = row["data"]["cursor"]
                if not 1 <= cursor < row["seq"]:
                    raise ValueError("Invalid checkpoint cursor")
                checkpoints.setdefault(row["data"]["hash"], set()).add((sid, cursor))

    parts = []
    sid, cursor = metadata["segment"], len(chosen)
    visited = set()
    while True:
        visited.add(sid)
        rows = segments[sid]
        parts.append([dict(row, segment=sid) for row in rows[:cursor] if row["kind"] != "checkpoint"])
        loaded = rows[0]["data"].get("loadedSave")
        if loaded is None:
            break
        candidates = checkpoints.get(loaded, set())
        if len(candidates) != 1 or next(iter(candidates))[0] in visited:
            parts.append([{"kind": "gap", "reason": "missing or ambiguous save checkpoint", "segment": sid}])
            break
        sid, cursor = next(iter(candidates))
    return [row for part in reversed(parts) for row in part]


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("segment", type=Path)
    args = parser.parse_args()
    for event in resolve(args.segment):
        print(json.dumps(event, ensure_ascii=False))
