# -*- coding: utf-8 -*-
"""Action -> first *different* route observed afterwards, using frame sequence numbers."""
import json
import re
from collections import Counter, defaultdict
from pathlib import Path

LOG_DIR = Path(r"D:\work\win_ok\Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\logs")

frames = {}
order = []
for line in (LOG_DIR / "analysis.log").read_text(encoding="utf-8", errors="replace").splitlines():
    if "[frame]" not in line:
        continue
    match = re.search(r"\[frame\] #(\d+) .*?route=(\S+)", line)
    if match:
        seq = int(match.group(1))
        frames[seq] = match.group(2)
        order.append(seq)
order.sort()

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
    for later in order:
        if later <= seq:
            continue
        route = frames[later]
        if route == source or route == "none":
            continue
        table[action][route] += 1
        break

lines = ["# 动作 → 之后第一个不同页面（跳过同页/无路由帧）", ""]
lines.append("| 动作 | 次数 | 之后出现的页面 |")
lines.append("|---|---|---|")
for action, targets in sorted(table.items(), key=lambda kv: -sum(kv[1].values()))[:30]:
    total = sum(targets.values())
    detail = "、".join(f"{name}×{n}" for name, n in targets.most_common(5))
    lines.append(f"| {action[:46]} | {total} | {detail} |")
Path(r"D:\work\win_ok\.artifacts\route-transitions.md").write_text("\n".join(lines), encoding="utf-8")
print("actions:", len(actions), "groups:", len(table))
