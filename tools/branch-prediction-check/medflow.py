# -*- coding: utf-8 -*-
import json, re
from pathlib import Path

LOG_DIR = Path(r"D:\work\win_ok\Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\logs")
frames, order = {}, []
for line in (LOG_DIR / "analysis.log").read_text(encoding="utf-8", errors="replace").splitlines():
    m = re.search(r"\[frame\] #(\d+) .*?route=(\S+)", line)
    if m:
        seq = int(m.group(1)); frames[seq] = m.group(2); order.append(seq)
order.sort(); pos = {s: i for i, s in enumerate(order)}

out = []
for line in (LOG_DIR / "branch-prediction.jsonl").read_text(encoding="utf-8", errors="replace").splitlines():
    i = line.find("{")
    if i < 0: continue
    try: rec = json.loads(line[i:])
    except json.JSONDecodeError: continue
    action = rec.get("action", "")
    if "冥想" not in action:
        continue
    seq = rec.get("fromFrameSequence")
    if not isinstance(seq, int): continue
    idx = pos.get(seq)
    if idx is None: continue
    seq_list = [f"{order[k]}:{frames[order[k]]}" for k in range(idx + 1, min(idx + 8, len(order)))]
    out.append(f"{rec.get('recordedAt','')} [{rec.get('fromRouteId')}] {action[:30]} -> " + " | ".join(seq_list))

Path(r"D:\work\win_ok\.artifacts\meditation-flow.txt").write_text("\n".join(out[:10]), encoding="utf-8")
print("written", len(out))
