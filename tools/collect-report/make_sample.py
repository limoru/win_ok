# -*- coding: utf-8 -*-
"""生成 sample/ 下的合成采集数据（格式与 C# BranchCollectRecorder 写出的一致，字段顺序相同）。

    python make_sample.py            # 重新生成 sample/collect-20261226.jsonl.gz 和 sample/collect-20261227.jsonl

合成场景（每个循环 4 个决策帧、4 次点击）：
  skip（点「跳过」）→ shared-confirmation（中心确认，局部探测）→ event-task（选事件选项）
  → continue（点「继续」）→ 下一循环的 skip。
  event-task 之后 90% 进入 continue、10% 仍是 event-task（不可信）；其余跳转 100%（样本够就可信）。
  另有复用识别（src = reuse）、无路由（NoConsumer）和 same 去重的帧。
"""
from __future__ import annotations

import gzip
import hashlib
import json
import random
from datetime import datetime, timedelta, timezone
from pathlib import Path

HERE = Path(__file__).resolve().parent
SAMPLE = HERE / "sample"
TZ = timezone(timedelta(hours=8))
W, H = 1600, 900


def ts(value: datetime) -> str:
    return value.strftime("%Y-%m-%dT%H:%M:%S.") + f"{value.microsecond // 1000:03d}" + "+08:00"


def rel(px: float, extent: int) -> float:
    return round(px / extent, 4)


def fingerprint(lines: list[list]) -> str:
    # C# PageFingerprint：规范化文字 + 位置桶的 SHA-256，64 位大写十六进制。这里只要同页同值。
    canonical = "\n".join(f"{item[0]}@{item[1]:.1f},{item[2]:.1f}" for item in lines) or f"empty:{W}x{H}"
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest().upper()


def line(text: str, x: int, y: int, w: int, h: int, score: float) -> list:
    return [text, rel(x, W), rel(y, H), rel(w, W), rel(h, H), round(score, 3)]


class Writer:
    def __init__(self, sid: str, run: str):
        self.sid = sid
        self.run = run
        self.records: list[dict] = []
        self.actions: list[dict] = []
        self.last_lines: list | None = None
        self.last_seq = 0

    def header(self, kind: str, at: datetime) -> dict:
        return {"k": kind, "v": 1, "t": ts(at), "sid": self.sid, "run": self.run}

    def run_record(self, at: datetime) -> None:
        record = self.header("run", at)
        record.update({
            "ver": "0.9.0+sample", "cores": 12, "ocrThreads": 3, "ocrCfg": "threads=3 batch=0 detSide=960 ep=cpu",
            "stable": True, "settleMs": 800, "adaptive": True, "lang": "简体中文", "season": "不启用赛季内容",
        })
        self.records.append(record)

    def action(self, at: datetime, seq: int, route: str, key: str, raw: str, normalized: str,
               x: float | None, y: float | None, expect_center: bool) -> None:
        record = self.header("action", at)
        record.update({
            "seq": seq, "route": route, "key": key, "action": normalized, "raw": raw[:120],
            "x": None if x is None else round(x, 4), "y": None if y is None else round(y, 4),
            "expectCenter": expect_center,
        })
        self.records.append(record)
        self.actions.append({"at": at, "route": route, "key": key, "action": normalized, "seq": seq, "frames": 0})

    def frame(self, at: datetime, seq: int, src: str, route: str | None, routes: list[str], pub: str,
              ocr: int, det: int | None, rec: int | None, lines: list[list]) -> None:
        prev = None
        for action in reversed(self.actions):
            if action["at"] <= at:
                action["frames"] += 1
                prev = {
                    "route": action["route"], "key": action["key"], "action": action["action"],
                    "seq": action["seq"], "ms": round((at - action["at"]).total_seconds() * 1000), "n": action["frames"],
                }
                break
        record = self.header("frame", at)
        record.update({
            "seq": seq, "w": W, "h": H, "stable": True, "src": src, "route": route, "routes": routes, "pub": pub,
            "fp": fingerprint(lines), "chg": 23.4, "wait": 812, "ocr": ocr, "det": det, "rec": rec,
            "routeMs": 74, "pred": 69,
            "boxes": None if det is None else len(lines), "nLines": None if rec is None else len(lines), "prev": prev,
        })
        # same 去重：文字和框与上一条 frame 相同（不比分数）。
        comparable = [item[:5] for item in lines]
        if self.last_lines is not None and comparable == self.last_lines:
            record["same"] = self.last_seq
        else:
            record["lines"] = lines
        self.last_lines = comparable
        self.last_seq = seq
        self.records.append(record)


def build_day(day: datetime, sid: str, run: str, cycles: int, rng: random.Random) -> list[dict]:
    writer = Writer(sid, run)
    clock = day
    writer.run_record(clock)
    seq = 0
    options = ["获得资源", "挑战敌人", "离开"]
    for cycle in range(cycles):
        # skip 页
        clock += timedelta(milliseconds=900)
        seq += 1
        writer.frame(clock, seq, "full", "skip", ["skip"], "Published", rng.randint(520, 640), 180, rng.randint(300, 420), [
            line("战斗结束", 700, 60, 200, 40, 0.99),
            line("跳过", 1485, 810, 60, 30, 0.98),
            line("第 3 层", 60, 40, 90, 28, 0.97),
        ])
        clock += timedelta(milliseconds=rng.randint(150, 250))
        writer.action(clock, seq, "skip", "skip", "检测到跳过按钮", "检测到跳过按钮", 0.9469, 0.9167, True)
        # 中心确认（局部探测）
        clock += timedelta(milliseconds=850)
        seq += 1
        writer.frame(clock, seq, "probe-center", "shared-confirmation", ["shared-confirmation"], "Published",
                     rng.randint(90, 130), 40, rng.randint(50, 80), [
                         line("确认", 740, 640, 80, 25, 0.99),
                         line("取消", 940, 640, 80, 25, 0.99),
                     ])
        clock += timedelta(milliseconds=rng.randint(100, 200))
        writer.action(clock, seq, "shared-confirmation", "shared-confirmation", "点击确认 (0.487, 0.725)",
                      "点击确认 (#.#, #.#)", 0.487, 0.725, False)
        # 事件页
        clock += timedelta(milliseconds=880)
        seq += 1
        choice = options[cycle % len(options)]
        event_lines = [
            line("事件", 760, 50, 80, 36, 0.99),
            line("一位旅人拦住了去路", 520, 300, 560, 34, 0.95),
            line(options[0], 260, 700, 180, 30, 0.98),
            line(options[1], 760, 700, 180, 30, 0.98),
            line(options[2], 1180, 700, 120, 30, 0.98),
        ]
        writer.frame(clock, seq, "full", "event-task", ["event-task"], "Published", rng.randint(680, 820), 190,
                     rng.randint(480, 600), event_lines)
        clock += timedelta(milliseconds=rng.randint(150, 250))
        writer.action(clock, seq, "event-task", f"event-task-{cycle}", f"选择事件选项「{choice}」",
                      "选择事件选项<value>", 0.4, 0.795, False)
        # 10% 的事件选择后还是事件页（多一帧 event-task，复用识别后 NoConsumer 一帧）
        if cycle % 10 == 9:
            clock += timedelta(milliseconds=900)
            seq += 1
            writer.frame(clock, seq, "full", "event-task", ["event-task"], "Published", 700, 190, 500, event_lines)
            clock += timedelta(milliseconds=900)
            seq += 1
            writer.frame(clock, seq, "reuse", None, [], "NoConsumer", 0, None, None, event_lines)
        # 继续页
        clock += timedelta(milliseconds=900)
        seq += 1
        writer.frame(clock, seq, "full", "continue", ["continue"], "Published", rng.randint(400, 480), 160,
                     rng.randint(200, 280), [
                         line("获得奖励", 700, 120, 200, 40, 0.99),
                         line("信用点 +30", 720, 420, 160, 30, 0.96),
                         line("继续", 800, 820, 80, 30, 0.99),
                     ])
        clock += timedelta(milliseconds=rng.randint(150, 250))
        writer.action(clock, seq, "continue", "continue", "检测到继续按钮", "检测到继续按钮", 0.525, 0.928, False)
    return writer.records


def main() -> None:
    SAMPLE.mkdir(exist_ok=True)
    rng = random.Random(20261228)
    day1 = build_day(datetime(2026, 12, 26, 20, 0, 0, tzinfo=TZ), "WIN-01", "WIN-01-1-20261226200000000", 30, rng)
    day2 = build_day(datetime(2026, 12, 27, 21, 0, 0, tzinfo=TZ), "WIN-01", "WIN-01-1-20261227210000000", 3, rng)
    encode = lambda records: "".join(json.dumps(record, ensure_ascii=False, separators=(",", ":")) + "\n" for record in records)
    with gzip.GzipFile(SAMPLE / "collect-20261226.jsonl.gz", "wb", mtime=0) as handle:
        handle.write(encode(day1).encode("utf-8"))
    (SAMPLE / "collect-20261227.jsonl").write_text(encode(day2), encoding="utf-8", newline="\n")
    for path in sorted(SAMPLE.iterdir()):
        print(f"{path.name} {path.stat().st_size} bytes")


if __name__ == "__main__":
    main()
