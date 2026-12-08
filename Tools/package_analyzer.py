"""Build the standalone source distribution for the offline analyzer."""
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED

ROOT = Path(__file__).resolve().parents[1]
vendor = ROOT / "vendor" / "spire-advisor"
out = ROOT / "dist" / "SpireReviewAnalyzer-0.4.3.zip"
out.parent.mkdir(exist_ok=True)
files = [ROOT / "Analyzer" / name for name in ("review.py", "shop_branch.py", "history_reports.py", "timeline.py", "version_compat.py", "viewer.html", "names-zh.js", "README.md")]
files += [vendor / "server" / name for name in ("infer.py", "ux_guard.py", "requirements.txt")]
files += sorted((vendor / "server" / "spire").glob("*.py"))
files += [vendor / "vocab" / name for name in ("vocab.json", "catalog.json", "removal-ratings.json", "fair-localization-eng.json")]
files += [vendor / "LICENSE", ROOT / "vendor" / "README.md", ROOT / "vendor" / "UPSTREAM.sha256"]
with ZipFile(out, "w", compression=ZIP_DEFLATED) as archive:
    for file in files:
        archive.write(file, file.relative_to(ROOT))
print(out)
