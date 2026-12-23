# -*- coding: utf-8 -*-
"""Derives the observed "action -> following routes" table from the branch log."""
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
records.sort(key=lambda r: r.get("recordedAt", ""))

by_action = defaultdict(Counter)
for rec in records:
    if not rec.get("pageChanged"):
        continue
    target = rec.get("toRouteId") or "(none)"
    if target == "(none)":
        continue
    key = (rec.get("fromRouteId", ""), rec.get("actionKey", ""))
    by_action[key][target] += 1

print(f"动作分组: {len(by_action)}\n")
rows = sorted(by_action.items(), key=lambda kv: -sum(kv[1].values()))
for (source, action), counter in rows[:22]:
    total = sum(counter.values())
    targets = ", ".join(f"{name}×{n}" for name, n in counter.most_common(6))
    print(f"[{source} / {action}] 共{total}次 -> {targets}")

# machine-readable proposal: everything observed, so it can seed a config
proposal = {
    f"{source}|{action}": [name for name, _ in counter.most_common()]
    for (source, action), counter in by_action.items()
    if sum(counter.values()) >= 3
}
out = Path(r"D:\work\win_ok\tools\branch-prediction-check\route-groups.json")
out.write_text(json.dumps(proposal, ensure_ascii=False, indent=2), encoding="utf-8")
print(f"\n已生成候选表: {out} （{len(proposal)} 组，仅保留≥3次观测的）")
