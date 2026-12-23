# -*- coding: utf-8 -*-
"""Draft route groups: keep only actions whose following page is concentrated."""
import json
import re
from collections import Counter, defaultdict
from pathlib import Path

LOG_DIR = Path(r"D:\work\win_ok\Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\logs")
CATCH_ALL = {"none", "battle-auto-check", "battle-crash"}

frames, order = {}, []
for line in (LOG_DIR / "analysis.log").read_text(encoding="utf-8", errors="replace").splitlines():
    m = re.search(r"\[frame\] #(\d+) .*?route=(\S+)", line)
    if m:
        seq = int(m.group(1))
        frames[seq] = m.group(2)
        order.append(seq)
order.sort()
pos = {s: i for i, s in enumerate(order)}

actions = []
for line in (LOG_DIR / "branch-prediction.jsonl").read_text(encoding="utf-8", errors="replace").splitlines():
    i = line.find("{")
    if i < 0:
        continue
    try:
        rec = json.loads(line[i:])
    except json.JSONDecodeError:
        continue
    seq = rec.get("fromFrameSequence")
    if isinstance(seq, int):
        actions.append((seq, rec.get("fromRouteId", ""), rec.get("action", "")))
actions.sort()

table = defaultdict(Counter)
for seq, source, action in actions:
    i = pos.get(seq)
    if i is None:
        continue
    for k in range(i + 1, min(i + 9, len(order) - 1)):
        route, nxt = frames[order[k]], frames[order[k + 1]]
        if route == source or route in CATCH_ALL:
            continue
        if route == nxt:
            table[action][route] += 1
            break

def normalize(action):
    text = re.sub(r"「[^」]*」", "「…」", action)
    text = re.sub(r"第\d+张", "第N张", text)
    text = re.sub(r"\d+(\.\d+)?", "N", text)
    return text

groups = defaultdict(Counter)
for action, targets in table.items():
    groups[normalize(action)].update(targets)

lines = ["# 路由组初稿（从日志推断）", "", "阈值：样本 ≥4 且首位页面占比 ≥60% 才建组。", ""]
lines.append("| 动作关键词 | 样本 | 允许的路由（占比） | 建议 |")
lines.append("|---|---|---|---|")
build, skip = [], []
for action, targets in sorted(groups.items(), key=lambda kv: -sum(kv[1].values())):
    total = sum(targets.values())
    if total < 4:
        continue
    top, count = targets.most_common(1)[0]
    share = count / total
    detail = "、".join(f"{name}({n})" for name, n in targets.most_common(4))
    if share >= 0.6:
        build.append((action, targets, total, share))
        lines.append(f"| {action[:40]} | {total} | {detail} | 建组（首位 {share:.0%}） |")
    else:
        skip.append((action, total, share))
        lines.append(f"| {action[:40]} | {total} | {detail} | 不建组（太散，首位 {share:.0%}） |")

Path(r"D:\work\win_ok\.artifacts\route-groups-draft.md").write_text("\n".join(lines), encoding="utf-8")
print("build:", len(build), "skip:", len(skip))
