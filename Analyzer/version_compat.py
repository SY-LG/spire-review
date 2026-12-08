"""Single-source-of-truth Mod version and cache compatibility thresholds."""
import json
from pathlib import Path

_REPO = Path(__file__).resolve().parents[1]


def _load_mod_version() -> str:
    for candidate in (
        _REPO / "Mod" / "SpireReview.json",
        Path(__file__).resolve().parent.parent / "SpireReview.json",
    ):
        if candidate.is_file():
            try:
                ver = json.loads(candidate.read_text(encoding="utf-8-sig")).get("version")
                if isinstance(ver, str) and ver.strip():
                    return ver.strip()
            except Exception:
                pass
    return "0.21.0"


MOD_VERSION = _load_mod_version()

# Minimum compatible Mod versions for each cached artifact type.
# Bump a threshold to the current MOD_VERSION only when a change invalidates older caches.
MIN_REPORT_VERSION = "0.21.0"
MIN_TURN_DIFF_VERSION = "0.21.0"
MIN_SHOP_CACHE_VERSION = "0.21.0"


def parse_version(ver: str | None) -> tuple[int, ...]:
    if not ver or not isinstance(ver, str):
        return (0,)
    parts = []
    for seg in ver.strip().split("."):
        try:
            parts.append(int(seg))
        except ValueError:
            break
    return tuple(parts) if parts else (0,)


def version_gte(actual: str | None, min_required: str) -> bool:
    return parse_version(actual) >= parse_version(min_required)
