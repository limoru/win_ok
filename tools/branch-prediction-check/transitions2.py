# -*- coding: utf-8 -*-
"""Action -> first *settled* route afterwards (same route in two consecutive frames)."""
import json
import re
from collections import Counter, defaultdict
from pathlib import Path

LOG_DIR = Path(r"D:\work\win_ok\Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\logs")
CATCH_ALL = {"none", "battle-auto-check", "battle-crash"}

frames = {}
order = []
for line in (LOG_DIR / "analysis.log").read_text(encoding="utf-8", errors="replace").splitlines():
    match = re.search(r"\[frame\] #(\d+) .*?route=(\S+)", line)
    if match:
        seq = int(match.group(1))
        frames[seq] = match.group(2)
        order.append(seq)
order.sort()
position = {seq: i for i, seq in enumerate(order)}

actions = []
for line in (LOG_DIR / "branch-prediction.jsonl").read_text(encoding="utf-8", errors="replace").splitlines():
    start = line.find("{")
    if start < 0:
        continue
    try:
        rec = json.loads(line[start:])
    except json.JSONDecodeError:
        continue
    seq = rec.get("fromFrameSequence")
    if isinstance(seq, int):
        actions.append((seq, rec.get("fromRouteId", ""), rec.get("action", "")))
actions.sort()

table = defaultdict(Counter)
for seq, source, action in actions:
    index = position.get(seq)
    if index is None:
        continue
    for i in range(index + 1, min(index + 9, len(order) - 1)):
        route = frames[order[i]]
        next_route = frames[order[i + 1]]
        if route == source or route in CATCH_ALL:
            continue
        if route == next_route:          # settled: two frames in a row
            table[action][route] += 1
            break

lines = ["# 动作 → 之后稳定出现的页面（连续两帧同一路由，排除过渡路由）", ""]
lines.append("| 动作 | 次数 | 之后出现的页面 |")
lines.append("|---|---|---|")
rows = sorted(table.items(), key=lambda kv: -sum(kv[1].values()))
for action, targets in rows[:28]:
    total = sum(targets.values())
    if total < 2:
        continue
    detail = "、".join(f"{name}×{n}" for name, n in targets.most_common(5))
    lines.append(f"| {action[:46]} | {total} | {detail} |")
Path(r"D:\work\win_ok\.artifacts\route-transitions-settled.md").write_text("\n".join(lines), encoding="utf-8")
print("groups:", len(table), "rows written:", min(len(rows), 28))
