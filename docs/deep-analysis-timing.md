# Deep Analysis Timing Log

Per-run deep-analysis timing records collected from real runs. New runs are also automatically appended to `spire-review/timing-history.jsonl` (outside `reports/`, so clearing review cache preserves timing history).

| Date | Run ID | Character | Turns | Worker Sum | Act 1 avg / p50 / max (n) | Act 2 avg / p50 / max (n) | Act 3 avg / p50 / max (n) |
| --- | --- | --- | ---: | ---: | --- | --- | --- |
| 2026-12-10 11:56 | `4D4A9C205FB0` | NECROBINDER | 73 | 385.0s | 3.83s / 3.61s / 7.97s (34) | 6.53s / 4.16s / 49.75s (39) | - |
| 2026-12-10 16:54 | `823CBF4C23EF` | NECROBINDER | 103 | 1322.0s | 3.96s / 3.69s / 7.39s (32) | 11.38s / 4.80s / 58.84s (27) | 20.18s / 8.34s / 124.56s (44) |
| 2026-12-13 08:53 | `EB40E02B9AEF` | NECROBINDER | 77 (0 fail) | 1772.8s (wall 788.0s, 3w 32x) | 9.19s / 3.22s / 62.86s (26) | 13.26s / 3.95s / 72.55s (26) | 47.56s / 42.11s / 124.84s (25) |
