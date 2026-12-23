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

def dump(title, predicate, limit=12):
    counter = defaultdict(Counter)
    for rec in records:
        if predicate(rec):
            counter[(rec.get("fromRouteId", ""), rec.get("action", "")[:36])][
                rec.get("toRouteId") or "(none)"] += 1
    print(title)
    for (source, action), targets in sorted(counter.items(), key=lambda kv: -sum(kv[1].values()))[:limit]:
        text = ", ".join(f"{k}×{v}" for k, v in targets.most_common(5))
        print(f"  [{source}] {action} -> {text}")
    print()

dump("含「冥想」的动作：", lambda r: "冥想" in r.get("action", ""))
dump("休息区(rest)各动作：", lambda r: r.get("fromRouteId") == "rest")
dump("雪季(snow-season)各动作：", lambda r: r.get("fromRouteId") == "snow-season")
