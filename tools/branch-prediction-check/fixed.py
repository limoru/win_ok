# -*- coding: utf-8 -*-
import json, re
from collections import Counter, defaultdict
from pathlib import Path

LOG_DIR = Path(r"D:\work\win_ok\Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\logs")
frames, order = {}, []
for line in (LOG_DIR / "analysis.log").read_text(encoding="utf-8", errors="replace").splitlines():
    m = re.search(r"\[frame\] #(\d+) .*?route=(\S+)", line)
    if m:
        seq = int(m.group(1)); frames[seq] = m.group(2); order.append(seq)
order.sort(); pos = {s: i for i, s in enumerate(order)}

actions = []
for line in (LOG_DIR / "branch-prediction.jsonl").read_text(encoding="utf-8", errors="replace").splitlines():
    i = line.find("{")
    if i < 0: continue
    try: rec = json.loads(line[i:])
    except json.JSONDecodeError: continue
    seq = rec.get("fromFrameSequence")
    if isinstance(seq, int):
        actions.append((seq, rec.get("fromRouteId", ""), rec.get("action", "")))
actions.sort()

def targets_for(predicate):
    counter = Counter()
    for seq, source, action in actions:
        if not predicate(source, action): continue
        i = pos.get(seq)
        if i is None: continue
        for k in range(i + 1, min(i + 6, len(order))):
            counter[frames[order[k]]] += 1
            break
    return counter

print("商店购买相关动作：")
for action, count in Counter(a for _, s, a in actions if s == "shop" and ("购买" in a or "买" in a)).most_common(10):
    c = targets_for(lambda s, a, action=action: a == action)
    print(f"  {action[:44]} ×{count} -> " + "、".join(f"{k}×{v}" for k, v in c.most_common(4)))

print()
print("rest 各动作 -> 下一帧路由（不过滤）：")
for action in sorted({a for _, s, a in actions if s == "rest"}):
    c = targets_for(lambda s, a, action=action: a == action)
    print(f"  {action[:44]} -> " + "、".join(f"{k}×{v}" for k, v in c.most_common(4)))
