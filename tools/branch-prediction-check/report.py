# -*- coding: utf-8 -*-
import json
from collections import Counter, defaultdict
from pathlib import Path

LOG = r"D:\work\win_ok\Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\logs\branch-prediction.jsonl"
records = []
for line in Path(LOG).read_text(encoding="utf-8", errors="replace").splitlines():
    start = line.find("{")
    if start >= 0:
        try:
            records.append(json.loads(line[start:]))
        except json.JSONDecodeError:
            pass

def report(predicate, title, lines):
    counter = defaultdict(Counter)
    for rec in records:
        if predicate(rec):
            counter[rec.get("action", "")][rec.get("toRouteId") or "(无路由)"] += 1
    lines.append(f"### {title}")
    lines.append("")
    lines.append("| 动作 | 观测次数 | 之后出现的路由 |")
    lines.append("|---|---|---|")
    for action, targets in sorted(counter.items(), key=lambda kv: -sum(kv[1].values()))[:12]:
        total = sum(targets.values())
        detail = "、".join(f"{name}×{n}" for name, n in targets.most_common(5))
        lines.append(f"| {action[:44]} | {total} | {detail} |")
    lines.append("")

lines = ["# 从日志推导的路由组（branch-prediction.jsonl）", ""]
report(lambda r: r.get("fromRouteId") == "rest", "休息区（rest）", lines)
report(lambda r: "冥想" in r.get("action", ""), "冥想相关动作", lines)
report(lambda r: r.get("fromRouteId") == "snow-season", "雪季（snow-season）", lines)
report(lambda r: r.get("fromRouteId") == "select-card", "选卡（select-card）", lines)

Path(r"D:\work\win_ok\.artifacts\route-groups-report.md").write_text("\n".join(lines), encoding="utf-8")
print("written")
