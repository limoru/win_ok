"""Step 0 baseline metrics for the frame-dispatch bus.

Reads the runtime logs produced by Kes.Gui and answers three questions:

1. How fast is the capture/OCR/route loop really, and where does the time go?
2. How many frames are delivered per page state (duplicate dispatch ratio)?
3. What share of OCR results never produced a new decision?

Usage:
    python analyze.py [--log-dir <path>] [--json <path>]
"""

from __future__ import annotations

import argparse
import json
import math
import re
import statistics
import sys
from collections import Counter, defaultdict
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path

DEFAULT_LOG_DIR = Path(
    r"D:\work\win_ok\Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\logs"
)

LINE_RE = re.compile(
    r"^(?P<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})\t"
    r"(?P<source>[^\t]*?)\s+"
    r"(?P<msg>\[(?P<tag>[^\]]*)\].*)$"
)

# [roi-probe] 帧 #88 全图路由=obtain-reward，当前探测=False
ROUTE_RE = re.compile(r"\[roi-probe\] 帧 #(?P<seq>\d+) 全图路由=(?P<route>[^，,]*)")
# [frame] #88 route=obtain-reward wait=0 ocr=625 det=210 rec=410 boxes=18 lines=16
#         batch=1 routeMs=434 dt=1104 mae=2.1/0.4/3.8/1.2 pub=Published text=412
FRAME_RE = re.compile(r"\[frame\] #(?P<seq>\d+) ")
KV_RE = re.compile(r"(?P<key>[a-zA-Z]+)=(?P<value>[^\s]+)")
# [suppress] route=event-task frames=171 running=0
SUPPRESS_RE = re.compile(
    r"\[suppress\] route=(?P<route>\S+) frames=(?P<frames>\d+) running=(?P<running>[01])"
)
# [roi-probe] 帧 #12 scope=center-confirmation box=... hit=false miss=1/2 ocr=15ms
PROBE_RE = re.compile(
    r"\[roi-probe\] 帧 #(?P<seq>\d+) scope=(?P<scope>[^\s]+).*hit=(?P<hit>true|false)"
)
PERF_RE = re.compile(
    r"wait=(?P<wait>-?\d+)ms ocr=(?P<ocr>\d+)ms route=(?P<route>\d+)ms "
    r"sample=(?P<sample>\d+)ms archive=(?P<archive>\d+)ms "
    r"publish=(?P<publish>\d+)ms total=(?P<total>\d+)ms"
)


def pct(values: list[float], q: float) -> float:
    """Linear-interpolated percentile, q in [0, 100]."""
    if not values:
        return float("nan")
    ordered = sorted(values)
    if len(ordered) == 1:
        return float(ordered[0])
    pos = (len(ordered) - 1) * (q / 100.0)
    low = int(pos)
    high = min(low + 1, len(ordered) - 1)
    frac = pos - low
    return ordered[low] * (1 - frac) + ordered[high] * frac


def hist(values: list[float], buckets: list[float], label: str) -> str:
    """Render a compact ASCII histogram with explicit bucket edges."""
    if not values:
        return f"{label}: (no data)"
    total = len(values)
    lines = [f"{label} (n={total})"]
    edges = buckets
    counts = []
    for i in range(len(edges) - 1):
        lo, hi = edges[i], edges[i + 1]
        counts.append(sum(1 for v in values if lo <= v < hi))
    counts.append(sum(1 for v in values if v >= edges[-1]))
    labels = [f"[{edges[i]:g},{edges[i + 1]:g})" for i in range(len(edges) - 1)]
    labels.append(f"[{edges[-1]:g},inf)")
    width = max(len(x) for x in labels)
    peak = max(counts) if counts else 1
    for lab, cnt in zip(labels, counts):
        bar = "#" * int(round(40 * cnt / peak)) if peak else ""
        share = 100.0 * cnt / total
        lines.append(f"  {lab:<{width}} {cnt:>5}  {share:>5.1f}%  {bar}")
    return "\n".join(lines)


@dataclass
class Frame:
    seq: int
    ts: datetime
    route: str = "?"
    suppressed: bool = False      # action boundary withheld ownership
    consumer_rejected: bool = False
    run: int = 0
    mae_full: float = float("nan")
    mae_center: float = float("nan")
    mae_bottom: float = float("nan")
    mae_top: float = float("nan")
    dt_ms: float = float("nan")
    ocr_ms: float = float("nan")
    det_ms: float = float("nan")
    rec_ms: float = float("nan")
    route_ms: float = float("nan")
    handle_ms: float = float("nan")
    frame_source: str = ""
    boxes: int = 0
    lines: int = 0
    batched: int = 0


@dataclass
class RunState:
    frames: list[Frame] = field(default_factory=list)
    started: datetime | None = None
    ended: datetime | None = None


def parse_technical(
    path: Path,
    analysis_path: Path | None = None,
) -> tuple[list[Frame], dict[str, int], list[datetime], Counter, Counter]:
    frames: list[Frame] = []
    counters: Counter[str] = Counter()
    current: Frame | None = None
    action_times: list[datetime] = []
    actions_by_route: Counter[str] = Counter()
    suppressed_by_route: Counter[str] = Counter()

    # Per-frame diagnostics live in analysis.log; activity/business lines stay in
    # technical.log. Merge both by timestamp so clicks still attribute to their frame.
    sources = [path]
    if analysis_path is not None and analysis_path.exists():
        sources.append(analysis_path)
    merged: list[str] = []
    for source in sources:
        with source.open("r", encoding="utf-8", errors="replace") as handle:
            merged.extend(handle.readlines())
    merged.sort(key=lambda line: line[:23])

    if merged:
        for raw in merged:
            m = LINE_RE.match(raw.rstrip("\n"))
            if not m:
                counters["unparsed_lines"] += 1
                continue
            msg = m.group("msg")
            ts = datetime.strptime(m.group("ts"), "%Y-%m-%d %H:%M:%S.%f")

            frame_m = FRAME_RE.search(msg)
            if frame_m:
                frame = Frame(seq=int(frame_m.group("seq")), ts=ts, route="?")
                for kv in KV_RE.finditer(msg):
                    key, value = kv.group("key"), kv.group("value")
                    try:
                        if key == "route":
                            frame.route = value
                        elif key == "dt":
                            frame.dt_ms = float(value)
                        elif key == "ocr":
                            frame.ocr_ms = float(value)
                        elif key == "det":
                            frame.det_ms = float(value)
                        elif key == "rec":
                            frame.rec_ms = float(value)
                        elif key == "routeMs":
                            frame.route_ms = float(value)
                        elif key == "handle":
                            frame.handle_ms = float(value)
                        elif key == "src":
                            frame.frame_source = value
                        elif key == "boxes":
                            frame.boxes = int(value)
                        elif key == "lines":
                            frame.lines = int(value)
                        elif key == "batch":
                            frame.batched = int(value)
                        elif key == "mae":
                            parts = value.split("/")
                            if len(parts) == 4 and all(p not in ("-", "NaN") for p in parts):
                                frame.mae_full = float(parts[0])
                                frame.mae_center = float(parts[1])
                                frame.mae_bottom = float(parts[2])
                                frame.mae_top = float(parts[3])
                    except ValueError:
                        pass

                frames.append(frame)
                current = frame
                counters["frames_new_format"] += 1
                continue

            suppress_m = SUPPRESS_RE.search(msg)
            if suppress_m:
                if suppress_m.group("running") == "0":
                    route = suppress_m.group("route")
                    suppressed_by_route[route] += int(suppress_m.group("frames"))
                    counters["suppress_runs_finished"] += 1
                counters["suppress_summaries"] += 1
                continue

            route_m = ROUTE_RE.search(msg)
            if route_m:
                current = Frame(seq=int(route_m.group("seq")), ts=ts,
                                route=route_m.group("route").strip() or "none")
                frames.append(current)
                counters["frames_routed"] += 1
                continue

            probe_m = PROBE_RE.search(msg)
            if probe_m:
                current = Frame(seq=int(probe_m.group("seq")), ts=ts, route="<probe-miss>")
                frames.append(current)
                counters["frames_probe_miss"] += 1
                if probe_m.group("hit") == "true":
                    counters["probe_hit"] += 1
                else:
                    counters["probe_miss"] += 1
                continue

            if "页面观察未释放动作权" in msg:
                counters["suppressed_by_action_boundary"] += 1
                suppressed_by_route[current.route if current is not None else "?"] += 1
                if current is not None:
                    current.suppressed = True
                continue

            if "已接收帧" in msg and "未处理当前页面" in msg:
                counters["consumer_rejected"] += 1
                if current is not None:
                    current.consumer_rejected = True
                continue

            if "[NoConsumer]" in msg or "NoConsumer" in msg:
                counters["no_consumer_errors"] += 1
                continue

            if "等待新画面超时" in msg:
                counters["frame_wait_timeouts"] += 1
                continue

            if "点击 (" in msg:
                counters["actions"] += 1
                action_times.append(ts)
                actions_by_route[current.route if current is not None else "?"] += 1
                continue

            if "未识别页面" in msg:
                counters["unrecognized_page"] += 1

    # Split into runs: sequence reset or a long wall-clock gap.
    run_id = 0
    prev: Frame | None = None
    for frame in frames:
        if prev is not None:
            gap = (frame.ts - prev.ts).total_seconds()
            if frame.seq <= prev.seq or gap > 120:
                run_id += 1
        frame.run = run_id
        prev = frame
    counters["runs"] = run_id + 1
    return frames, dict(counters), action_times, actions_by_route, suppressed_by_route


def parse_performance(path: Path) -> list[dict[str, float]]:
    rows: list[dict[str, float]] = []
    with path.open("r", encoding="utf-8", errors="replace") as handle:
        for raw in handle:
            m = PERF_RE.search(raw)
            if not m:
                continue
            row = {k: float(v) for k, v in m.groupdict().items()}
            row["ts"] = datetime.strptime(raw[:23], "%Y-%m-%d %H:%M:%S.%f").timestamp()
            rows.append(row)
    return rows


def parse_branches(path: Path) -> list[dict]:
    out: list[dict] = []
    with path.open("r", encoding="utf-8", errors="replace") as handle:
        for raw in handle:
            idx = raw.find("{")
            if idx < 0:
                continue
            try:
                out.append(json.loads(raw[idx:]))
            except json.JSONDecodeError:
                continue
    return out


def page_epochs(frames: list[Frame]) -> list[list[Frame]]:
    """Collapse consecutive frames with the same route into one page epoch."""
    epochs: list[list[Frame]] = []
    for frame in frames:
        if epochs and frame.run == epochs[-1][-1].run and frame.route == epochs[-1][-1].route:
            epochs[-1].append(frame)
        else:
            epochs.append([frame])
    return epochs


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--log-dir", type=Path, default=DEFAULT_LOG_DIR)
    parser.add_argument("--json", type=Path, default=None)
    args = parser.parse_args()

    log_dir: Path = args.log_dir
    tech = log_dir / "technical.log"
    perf = log_dir / "performance.log"
    branch = log_dir / "branch-prediction.jsonl"
    for required in (tech, perf, branch):
        if not required.exists():
            print(f"missing log file: {required}", file=sys.stderr)
            return 2

    frames, counters, action_times, actions_by_route, suppressed_by_route = parse_technical(
        tech, log_dir / "analysis.log")
    perf_rows = parse_performance(perf)
    branches = parse_branches(branch)

    report: dict[str, object] = {}
    report["source"] = {
        "log_dir": str(log_dir),
        "technical_lines": sum(1 for _ in tech.open("rb")),
        "performance_lines": sum(1 for _ in perf.open("rb")),
        "branch_lines": len(branches),
    }
    report["counters"] = counters

    # ---------- 1. loop cadence ----------
    intervals: list[float] = []
    per_run: dict[int, list[Frame]] = defaultdict(list)
    for frame in frames:
        per_run[frame.run].append(frame)
    for run_frames in per_run.values():
        for a, b in zip(run_frames, run_frames[1:]):
            intervals.append((b.ts - a.ts).total_seconds() * 1000.0)

    # frames skipped between two processed frames reveal capture > OCR rate
    skipped: list[int] = []
    for run_frames in per_run.values():
        for a, b in zip(run_frames, run_frames[1:]):
            if b.seq > a.seq:
                skipped.append(b.seq - a.seq - 1)

    seq_span = counters.get("frames_routed", 0) + counters.get("frames_probe_miss", 0)
    report["cadence"] = {
        "frames_processed": seq_span,
        "interval_ms": {
            "p50": pct(intervals, 50), "p90": pct(intervals, 90),
            "p99": pct(intervals, 99), "max": max(intervals) if intervals else None,
            "mean": statistics.fmean(intervals) if intervals else None,
        },
        "frames_skipped_between_processed": {
            "total": sum(skipped),
            "mean": statistics.fmean(skipped) if skipped else 0,
            "p90": pct(skipped, 90) if skipped else 0,
            "max": max(skipped) if skipped else 0,
            "share_of_captured": (sum(skipped) / (sum(skipped) + len(frames))
                                  if frames else 0),
        },
    }

    ocr = [r["ocr"] for r in perf_rows]
    route = [r["route"] for r in perf_rows]
    wait = [r["wait"] for r in perf_rows]
    total = [r["total"] for r in perf_rows]
    report["performance"] = {
        "n": len(perf_rows),
        "note": "ReportSlowFrame filters (ocr>=300 or route>=300 or total>=800) and rate-limits to 1/2s, so this is a slow-frame-biased sample.",
        "ocr_ms": {"p50": pct(ocr, 50), "p90": pct(ocr, 90), "p99": pct(ocr, 99),
                   "mean": statistics.fmean(ocr) if ocr else None, "max": max(ocr) if ocr else None},
        "route_ms": {"p50": pct(route, 50), "p90": pct(route, 90), "p99": pct(route, 99),
                     "mean": statistics.fmean(route) if route else None, "max": max(route) if route else None},
        "wait_ms": {"p50": pct(wait, 50), "p90": pct(wait, 90), "max": max(wait) if wait else None},
        "total_ms": {"p50": pct(total, 50), "p90": pct(total, 90), "p99": pct(total, 99),
                     "mean": statistics.fmean(total) if total else None, "max": max(total) if total else None},
        "share": {
            "ocr": statistics.fmean(ocr) / statistics.fmean(total) if ocr and total else None,
            "route": statistics.fmean(route) / statistics.fmean(total) if route and total else None,
            "wait": statistics.fmean(wait) / statistics.fmean(total) if wait and total else None,
        },
    }

    # ---------- 2. duplicate delivery per page state ----------
    epochs = page_epochs(frames)
    sizes = [len(e) for e in epochs]
    repeat_frames = sum(s - 1 for s in sizes)
    route_counts = Counter(e[0].route for e in epochs)
    frame_route_counts = Counter(f.route for f in frames)
    biggest = sorted(epochs, key=len, reverse=True)[:8]

    epoch_seconds = [(e[-1].ts - e[0].ts).total_seconds() for e in epochs]
    report["page_states"] = {
        "epochs": len(epochs),
        "frames": len(frames),
        "epoch_seconds": {
            "mean": statistics.fmean(epoch_seconds) if epoch_seconds else 0,
            "p50": pct(epoch_seconds, 50), "p90": pct(epoch_seconds, 90),
            "max": max(epoch_seconds) if epoch_seconds else 0,
            "total": sum(epoch_seconds),
        },
        "frames_per_epoch": {
            "mean": statistics.fmean(sizes) if sizes else 0,
            "p50": pct(sizes, 50), "p90": pct(sizes, 90), "p99": pct(sizes, 99),
            "max": max(sizes) if sizes else 0,
        },
        "repeat_frames": repeat_frames,
        "repeat_share": repeat_frames / len(frames) if frames else 0,
        "epochs_per_route": dict(route_counts.most_common()),
        "frames_per_route": dict(frame_route_counts.most_common()),
        "longest_epochs": [
            {"route": e[0].route, "frames": len(e),
             "first_seq": e[0].seq, "last_seq": e[-1].seq,
             "seconds": (e[-1].ts - e[0].ts).total_seconds()}
            for e in biggest
        ],
    }

    # ---------- 3. OCR results that never produced a decision ----------
    no_consumer_frames = sum(1 for f in frames if f.route == "none")
    probe_miss_frames = sum(1 for f in frames if f.route == "<probe-miss>")
    suppressed_frames = sum(1 for f in frames if f.suppressed)
    rejected_frames = sum(1 for f in frames if f.consumer_rejected)

    # A frame is "productive" if it starts a new page epoch (first observation of a state).
    first_of_epoch = {id(e[0]) for e in epochs}
    productive = sum(1 for f in frames if id(f) in first_of_epoch)
    unproductive = len(frames) - productive

    report["ocr_efficiency"] = {
        "frames": len(frames),
        "productive_frames_first_of_state": productive,
        "productive_share": productive / len(frames) if frames else 0,
        "unproductive_frames": unproductive,
        "unproductive_share": unproductive / len(frames) if frames else 0,
        "strict_no_decision_frames": suppressed_frames + no_consumer_frames,
        "strict_no_decision_share": (suppressed_frames + no_consumer_frames) / len(frames)
                                    if frames else 0,
        "estimated_wasted_ocr_seconds": {
            "strict": (suppressed_frames + no_consumer_frames) * pct(ocr, 50) / 1000.0,
            "loose": unproductive * pct(ocr, 50) / 1000.0,
        },
        "breakdown": {
            "route_none_no_consumer": no_consumer_frames,
            "probe_miss_no_full_ocr": probe_miss_frames,
            "action_boundary_suppressed": suppressed_frames,
            "consumer_rejected": rejected_frames,
            "repeat_state_frames": repeat_frames,
        },
    }

    # ---------- 4. action -> next page latency and predictability ----------
    delays = [b["captureDelayMs"] for b in branches if b.get("captureDelayMs") is not None]
    deltas = [b["frameDelta"] for b in branches if b.get("frameDelta") is not None]
    same_consumer = sum(1 for b in branches if b.get("toConsumerId") == b.get("fromConsumerId"))
    qualified = sum(1 for b in branches if b.get("isQualified"))
    same_delays = [b["captureDelayMs"] for b in branches
                   if b.get("captureDelayMs") is not None
                   and b.get("toConsumerId") == b.get("fromConsumerId")]
    changed_delays = [b["captureDelayMs"] for b in branches
                      if b.get("captureDelayMs") is not None
                      and b.get("toConsumerId") != b.get("fromConsumerId")]
    by_action: dict[str, list[float]] = defaultdict(list)
    for b in branches:
        key = f"{b.get('fromConsumerId')}->{b.get('toConsumerId') or 'none'}"
        if b.get("captureDelayMs") is not None:
            by_action[key].append(b["captureDelayMs"])

    report["branch"] = {
        "samples": len(branches),
        "capture_delay_ms": {
            "p50": pct(delays, 50), "p90": pct(delays, 90),
            "mean": statistics.fmean(delays) if delays else None, "max": max(delays) if delays else None,
        },
        "capture_delay_same_consumer_ms": {
            "n": len(same_delays), "p50": pct(same_delays, 50), "p90": pct(same_delays, 90),
        },
        "capture_delay_changed_consumer_ms": {
            "n": len(changed_delays), "p50": pct(changed_delays, 50), "p90": pct(changed_delays, 90),
        },
        "frame_delta": {"p50": pct(deltas, 50), "p90": pct(deltas, 90), "max": max(deltas) if deltas else None},
        "same_consumer_share": same_consumer / len(branches) if branches else 0,
        "qualified_branches": qualified,
        "top_transitions": [
            {"transition": k, "n": len(v), "p50_delay_ms": pct(v, 50)}
            for k, v in sorted(by_action.items(), key=lambda kv: len(kv[1]), reverse=True)[:12]
        ],
    }

    # ---------- throughput: OCR calls per action ----------
    gaps_between_actions = [
        (b - a).total_seconds() for a, b in zip(action_times, action_times[1:])
        if 0 < (b - a).total_seconds() < 60
    ]
    active_seconds = sum(epoch_seconds) if epoch_seconds else 0.0
    report["throughput"] = {
        "actions": len(action_times),
        "frames": len(frames),
        "ocr_per_action": len(frames) / len(action_times) if action_times else None,
        "actions_per_minute_active": (len(action_times) / active_seconds * 60.0)
                                     if active_seconds else None,
        "seconds_between_actions": {
            "p50": pct(gaps_between_actions, 50), "p90": pct(gaps_between_actions, 90),
            "mean": statistics.fmean(gaps_between_actions) if gaps_between_actions else None,
        },
        "active_seconds": active_seconds,
        "suppressed_by_route": dict(suppressed_by_route.most_common()),
        "per_route": [
            {
                "route": route,
                "frames": n,
                "actions": actions_by_route.get(route, 0),
                "frames_per_action": (n / actions_by_route[route]
                                      if actions_by_route.get(route) else None),
            }
            for route, n in frame_route_counts.most_common()
            if route not in ("<probe-miss>",)
        ],
    }

    # ---------- 5. screen-change threshold calibration ----------
    pairs = [
        (a, b) for a, b in zip(frames, frames[1:])
        if a.run == b.run and not math.isnan(b.mae_full)
    ]
    same_mae = [b[1].mae_full for b in pairs if b[0].route == b[1].route]
    changed_mae = [b[1].mae_full for b in pairs if b[0].route != b[1].route]
    thresholds = [0.5, 1, 2, 3, 5, 8, 12, 20]
    calibration = []
    for threshold in thresholds:
        skipped_same = sum(1 for value in same_mae if value < threshold)
        skipped_changed = sum(1 for value in changed_mae if value < threshold)
        pair_total = len(same_mae) + len(changed_mae)
        calibration.append({
            "threshold": threshold,
            "skip_same_route": skipped_same,
            "skip_changed_route": skipped_changed,
            "ocr_saved_share": (skipped_same + skipped_changed) / pair_total if pair_total else 0,
            "miss_rate_on_change": skipped_changed / len(changed_mae) if changed_mae else 0,
        })

    report["change"] = {
        "pairs": len(pairs),
        "same_route_pairs": len(same_mae),
        "changed_route_pairs": len(changed_mae),
        "mae_same_route": {
            "p50": pct(same_mae, 50), "p90": pct(same_mae, 90), "max": max(same_mae) if same_mae else None,
        },
        "mae_changed_route": {
            "p50": pct(changed_mae, 50), "p90": pct(changed_mae, 90), "max": max(changed_mae) if changed_mae else None,
        },
        "calibration": calibration,
        "det_ms": {
            "p50": pct([f.det_ms for f in frames if not math.isnan(f.det_ms)], 50),
            "p90": pct([f.det_ms for f in frames if not math.isnan(f.det_ms)], 90),
        },
        "rec_ms": {
            "p50": pct([f.rec_ms for f in frames if not math.isnan(f.rec_ms)], 50),
            "p90": pct([f.rec_ms for f in frames if not math.isnan(f.rec_ms)], 90),
        },
        "batched_share": (
            sum(1 for f in frames if f.batched) / len(frames) if frames else 0
        ),
    }

    # ---------- console summary ----------
    print("=" * 78)
    print("STEP 0  FRAME BUS BASELINE")
    print("=" * 78)
    print(f"log dir : {log_dir}")
    print(f"runs    : {counters.get('runs')}   frames processed: {len(frames)}")
    if not frames:
        print()
        print("no [frame] lines found in analysis.log/technical.log — nothing to report.")
        return 0
    print()
    print("-- loop cadence --")
    print(f"frame interval ms : p50={pct(intervals,50):.0f} p90={pct(intervals,90):.0f} "
          f"max={max(intervals) if intervals else 0:.0f}")
    if skipped:
        print(f"captured-but-skipped frames between processed frames: total={sum(skipped)} "
              f"mean={statistics.fmean(skipped):.2f} max={max(skipped)}")
    print()
    print(hist(ocr, [0, 300, 500, 700, 900, 1200, 1600, 2400, 4000], "OCR ms (slow-frame sample)"))
    print()
    print(hist(total, [0, 500, 800, 1000, 1300, 1600, 2000, 3000, 6000], "frame total ms (slow-frame sample)"))
    print()
    print("-- page states --")
    print(f"epochs={len(epochs)}  frames={len(frames)}  "
          f"frames/epoch mean={statistics.fmean(sizes) if sizes else 0:.2f} "
          f"p50={pct(sizes,50):.0f} p90={pct(sizes,90):.0f} max={max(sizes) if sizes else 0}")
    print(f"seconds/epoch  mean={statistics.fmean(epoch_seconds) if epoch_seconds else 0:.1f} "
          f"p50={pct(epoch_seconds,50):.1f} p90={pct(epoch_seconds,90):.1f} "
          f"max={max(epoch_seconds) if epoch_seconds else 0:.1f}  "
          f"total={sum(epoch_seconds):.1f}s")
    print(f"repeat frames = {repeat_frames} ({100*repeat_frames/len(frames) if frames else 0:.1f}%)")
    print("longest page states:")
    for row in report["page_states"]["longest_epochs"][:6]:
        print(f"  {row['route']:<22} frames={row['frames']:<4} "
              f"seq {row['first_seq']}-{row['last_seq']:<5} {row['seconds']:.1f}s")
    print()
    print("-- OCR productivity --")
    print(f"first-of-state (productive) = {productive} ({100*productive/len(frames):.1f}%)")
    print(f"no new route               = {unproductive} ({100*unproductive/len(frames):.1f}%)")
    print(f"strict (suppressed + none) = {suppressed_frames + no_consumer_frames} "
          f"({100*(suppressed_frames + no_consumer_frames)/len(frames):.1f}%)")
    print(f"  route none / no consumer : {no_consumer_frames}")
    print(f"  action-boundary suppress : {suppressed_frames}")
    print(f"  consumer rejected        : {rejected_frames}")
    print(f"  probe miss (no full OCR) : {probe_miss_frames}")
    print(f"  est. wasted OCR time (strict, p50 ocr) : "
          f"{(suppressed_frames + no_consumer_frames) * pct(ocr, 50) / 1000:.0f}s")
    print()
    print("-- throughput --")
    print(f"actions={len(action_times)}  frames={len(frames)}  "
          f"OCR per action={len(frames)/len(action_times) if action_times else 0:.1f}")
    print(f"active seconds={active_seconds:.0f}s  "
          f"actions/min={len(action_times)/active_seconds*60 if active_seconds else 0:.2f}")
    print(f"seconds between actions p50={pct(gaps_between_actions,50):.1f} "
          f"p90={pct(gaps_between_actions,90):.1f}")
    print("frames per action by route (top 12 by frames):")
    print(f"  {'route':<24}{'frames':>7}{'actions':>9}{'suppressed':>11}{'frames/action':>14}")
    for row in report["throughput"]["per_route"][:12]:
        fa = f"{row['frames_per_action']:.1f}" if row["frames_per_action"] else "-"
        sup = suppressed_by_route.get(row["route"], 0)
        print(f"  {row['route']:<24}{row['frames']:>7}{row['actions']:>9}{sup:>11}{fa:>14}")
    print()
    print()
    print("-- consumer runtime (sync watchdog calibration) --")
    handles = [f.handle_ms for f in frames if not math.isnan(f.handle_ms)]
    if handles:
        p50 = pct(handles, 50)
        p99 = pct(handles, 99)
        suggestion = max(10.0, round(p99 * 5 / 1000, 1))
        print(f"handle ms (n={len(handles)}) : p50={p50:.0f} p90={pct(handles,90):.0f} "
              f"p99={p99:.0f} max={max(handles):.0f}")
        print(f"suggested sync timeout = max(10s, 5 x p99) = {suggestion:.0f}s "
              f"(current ChaosModeTask.SynchronousConsumerTimeout = 10s)")
        slow = [f for f in frames if not math.isnan(f.handle_ms) and f.handle_ms >= 2000]
        if slow:
            print("slow consumers (handle >= 2000 ms):")
            for row in slow[:10]:
                print(f"  #{row.seq:<5} route={row.route:<22} handle={row.handle_ms:.0f}ms")
    else:
        print("handle ms: (no synchronous-dispatch frame in these logs)")

    print("-- branch (action -> next page) --")
    print(f"samples={len(branches)}  captureDelay p50={pct(delays,50):.0f}ms p90={pct(delays,90):.0f}ms")
    print(f"  same consumer    n={len(same_delays):<4} p50={pct(same_delays,50):.0f}ms")
    print(f"  changed consumer n={len(changed_delays):<4} p50={pct(changed_delays,50):.0f}ms")
    print(f"frameDelta p50={pct(deltas,50):.1f} p90={pct(deltas,90):.1f}  "
          f"same-consumer={100*same_consumer/len(branches) if branches else 0:.0f}%")
    print()
    print("top transitions:")
    for row in report["branch"]["top_transitions"]:
        print(f"  {row['transition']:<42} n={row['n']:<4} p50={row['p50_delay_ms']:.0f}ms")

    print()
    print("-- screen change (settle calibration) --")
    print(f"pairs={len(pairs)} same-route={len(same_mae)} changed-route={len(changed_mae)}")
    if same_mae:
        print(f"mae same-route    p50={pct(same_mae,50):.1f} p90={pct(same_mae,90):.1f}")
    if changed_mae:
        print(f"mae changed-route p50={pct(changed_mae,50):.1f} p90={pct(changed_mae,90):.1f}")
    print(f"  {'thr':>6}{'skip same':>11}{'skip changed':>13}{'ocr saved':>11}{'miss rate':>11}")
    for row in calibration:
        print(f"  {row['threshold']:>6}{row['skip_same_route']:>11}{row['skip_changed_route']:>13}"
              f"{100*row['ocr_saved_share']:>10.1f}%{100*row['miss_rate_on_change']:>10.1f}%")
    print(f"ocr det p50={report['change']['det_ms']['p50']:.0f}ms "
          f"rec p50={report['change']['rec_ms']['p50']:.0f}ms "
          f"batched={100*report['change']['batched_share']:.0f}%")

    if args.json:
        args.json.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"\njson -> {args.json}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
