"""Quick OCR det/rec split report for the current frame trace."""

import json
import statistics
import sys
from pathlib import Path

DEFAULT = (
    r"D:\work\win_ok\Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0"
    r"\logs\frame-trace-WIN-01.jsonl"
)


def median(values):
    return statistics.median(values) if values else float("nan")


def main() -> int:
    path = Path(sys.argv[1] if len(sys.argv) > 1 else DEFAULT)
    rows = [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines() if line.strip()]
    print(f"trace: {path.name}  frames={len(rows)}")

    for key in ("ocrMs", "detectMs", "recognizeMs", "routeMs", "intervalMs", "frameWaitMs"):
        values = [r[key] for r in rows if isinstance(r.get(key), (int, float))]
        print(f"  {key:12} median={median(values):8.1f}  p90={sorted(values)[int(len(values) * 0.9)] if values else float('nan'):8.1f}")

    boxes = [r["boxCount"] for r in rows if r.get("boxCount")]
    lines = [r["lineCount"] for r in rows if r.get("lineCount")]
    print(f"  boxes        median={median(boxes):8.1f}")
    print(f"  lines        median={median(lines):8.1f}")

    batched = [r for r in rows if r.get("ocrBatched") and r.get("lineCount")]
    unbatched = [r for r in rows if not r.get("ocrBatched") and r.get("lineCount")]
    print(f"batched frames={len(batched)}  unbatched frames={len(unbatched)}")
    if batched:
        per = [r["recognizeMs"] / max(1, r["lineCount"]) for r in batched]
        print(f"  rec ms/line batched   median={median(per):.1f}")
    if unbatched:
        per = [r["recognizeMs"] / max(1, r["lineCount"]) for r in unbatched]
        print(f"  rec ms/line unbatched median={median(per):.1f}")

    det_share = [
        r["detectMs"] / r["ocrMs"] for r in rows
        if r.get("ocrMs") and r.get("detectMs") is not None
    ]
    if det_share:
        print(f"  detector share of OCR median={median(det_share):.3f}")

    slow = sorted(rows, key=lambda r: r.get("ocrMs", 0), reverse=True)[:5]
    print("slowest frames:")
    for row in slow:
        print(
            f"  #{row.get('frameSequence')} route={row.get('route'):<22} "
            f"ocr={row.get('ocrMs', 0):.0f} det={row.get('detectMs', 0):.0f} "
            f"rec={row.get('recognizeMs', 0):.0f} boxes={row.get('boxCount', 0)} "
            f"lines={row.get('lineCount', 0)} batch={row.get('ocrBatched')} "
            f"text={row.get('textLength', 0)}"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
