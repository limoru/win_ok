# -*- coding: utf-8 -*-
"""Replays logs/branch-prediction.jsonl and scores what the tracker's prediction would have been."""
import json
import sys
from collections import Counter, defaultdict
from pathlib import Path

DEFAULT = r"D:\work\win_ok\Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\logs\branch-prediction.jsonl"
path = Path(sys.argv[1] if len(sys.argv) > 1 else DEFAULT)

records = []
for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
    start = line.find("{")
    if start < 0:
        continue
    try:
        records.append(json.loads(line[start:]))
    except json.JSONDecodeError:
        continue

records.sort(key=lambda r: r.get("recordedAt", ""))

MIN_SAMPLES = 5
MIN_CONFIDENCE = 0.8

counts = defaultdict(Counter)
qualified_total = 0
qualified_hit = 0
weak_total = 0
weak_hit = 0
wrong = Counter()
per_group = defaultdict(lambda: [0, 0])

for rec in records:
    group = (rec.get("fromConsumerId", ""), rec.get("actionKey", ""))
    actual = rec.get("toRouteId", "")
    prior = counts[group]
    total_prior = sum(prior.values())
    if total_prior > 0:
        predicted, hits = prior.most_common(1)[0]
        confidence = hits / total_prior
        matched = predicted == actual
        if total_prior >= MIN_SAMPLES and confidence >= MIN_CONFIDENCE:
            qualified_total += 1
            qualified_hit += matched
            per_group[group][0] += 1
            per_group[group][1] += matched
            if not matched:
                wrong[(group[0], group[1], predicted, actual)] += 1
        else:
            weak_total += 1
            weak_hit += matched
    counts[group][actual] += 1

def pct(part, whole):
    return f"{part / whole * 100:5.1f}%" if whole else "  n/a"

print(f"记录数: {len(records)}")
print(f"分组数: {len(counts)}")
print()
print(f"合格预测(样本>={MIN_SAMPLES} 且置信度>={MIN_CONFIDENCE:.0%}): {qualified_total} 次, 命中 {qualified_hit} 次 -> {pct(qualified_hit, qualified_total)}")
print(f"不合格样本(预测不可用): {weak_total} 次, 若按多数猜测命中 {weak_hit} 次 -> {pct(weak_hit, weak_total)}")
print()
print("按动作分组（前 15，按合格预测次数排序）:")
rows = sorted(per_group.items(), key=lambda kv: -kv[1][0])[:15]
for (consumer, action), (total, hit) in rows:
    print(f"  {consumer:<24} {action:<28} 合格 {total:>3} 次, 命中 {hit:>3} 次 -> {pct(hit, total)}")
print()
print("合格预测里判错的组合（前 15）:")
for (consumer, action, predicted, actual), n in wrong.most_common(15):
    print(f"  {consumer:<20} {action:<24} 预测={predicted:<20} 实际={actual:<20} x{n}")
