# -*- coding: utf-8 -*-
"""Second view: how would a 'hard gate' vs a 'soft gate' have behaved?"""
import json
from collections import Counter, defaultdict
from pathlib import Path

DEFAULT = r"D:\work\win_ok\Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\logs\branch-prediction.jsonl"
records = []
for line in Path(DEFAULT).read_text(encoding="utf-8", errors="replace").splitlines():
    start = line.find("{")
    if start >= 0:
        try:
            records.append(json.loads(line[start:]))
        except json.JSONDecodeError:
            pass
records.sort(key=lambda r: r.get("recordedAt", ""))

MIN_SAMPLES, MIN_CONFIDENCE = 5, 0.8
counts = defaultdict(Counter)
same_page = different = empty = hit = 0
qualified = 0
suspicious = Counter()
hard_blocked_correct = 0

for rec in records:
    group = (rec.get("fromConsumerId", ""), rec.get("actionKey", ""))
    actual = rec.get("toRouteId", "")
    source = rec.get("fromRouteId", "")
    prior = counts[group]
    total_prior = sum(prior.values())
    if total_prior >= MIN_SAMPLES:
        predicted, hits = prior.most_common(1)[0]
        confidence = hits / total_prior
        if confidence >= MIN_CONFIDENCE:
            qualified += 1
            if actual == predicted:
                hit += 1
            elif actual == "" :
                empty += 1
            elif actual == source:
                same_page += 1
            else:
                different += 1
                suspicious[(source, predicted, actual)] += 1
                # a hard gate would have blocked this route
                hard_blocked_correct += 1
    counts[group][actual] += 1

print(f"qualified={qualified}")
print(f"  actual == predicted : {hit} ({hit/qualified*100:.1f}%)")
print(f"  actual == same page : {same_page} ({same_page/qualified*100:.1f}%)")
print(f"  actual == '' (unrouted): {empty} ({empty/qualified*100:.1f}%)")
print(f"  actual == other page: {different} ({different/qualified*100:.1f}%)  <- a hard gate would block these")
print()
print("other-page transitions seen under a qualified prediction:")
for (source, predicted, actual), n in suspicious.most_common(12):
    print(f"  from={source:<20} predicted={predicted:<20} actual={actual:<20} x{n}")
