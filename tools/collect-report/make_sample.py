# -*- coding: utf-8 -*-
"""生成 sample/ 下的合成采集数据（格式与 C# BranchCollectRecorder 写出的一致，字段顺序相同）。

    python make_sample.py            # 重新生成 sample/collect-20261226.jsonl.gz 和 sample/collect-20261227.jsonl

合成场景（每个循环 4 个决策帧、4 次点击）：
  skip（点「跳过」）→ shared-confirmation（中心确认，局部探测）→ event-task（选事件选项）
  → continue（点「继续」）→ 下一循环的 skip。
  event-task 之后 90% 进入 continue、10% 仍是 event-task（不可信）；其余跳转 100%（样本够就可信）。
  另有复用识别（src = reuse）、无路由（NoConsumer）和 same 去重的帧。

第 1 天是格式 v2：每次点击之后有一条 settle 记录（点击后等待 800 ms，自适应），时间线按动作固定：
  跳过 → 370 ms 开始变化、460 ms 停稳，提前结束（early）；
  点确认 → 280 ms 就开始变化但一直在动，等满（full），最后那一帧（805 ms）才停稳；
  选事件选项 → 550 ms 才开始变化，等满，最后那一帧停稳；
  点继续 → 280 ms 开始变化、370 ms 停稳，提前结束。
  每 10 个循环有一次点确认是 passed（处理器在点击后又忙了 900 ms，开始取帧时已经过了设定值）。
  每个（route + 动作）前 3 次带等待过程截图（img / nImg），之后 imgSkip = quota。
第 2 天是格式 v1（没有 settle），用来检查 v1 / v2 混读。
settle 的数值不用随机数，不改变 frame / action 的随机序列。

批次 W7：第 1 天（v2）的 action 带 in、frame 带 cap、settle 轮询带第 6 项（同样不用随机数），照实机第一晚的样子：
  点击：找窗口 801.1 ms（读进程路径 797 ms），每 10 次有 1 次 105.1 ms（读进程路径 101 ms，系统计时器精度高的时候）；
       PostMessage 0.2 ms，点击前日志 0.1，写路由样本 0.1，写采集记录 0.2。
  决策帧：PrintWindow，找窗口同上 + 4.1 ms，抓取 38.5 / 像素转换 9.1；每 20 帧有 1 帧 PrintWindow 全黑换 BitBlt（fb 41.5，
       抓取 4.0 / 转换 3.5）；第一帧 wake = first，其余 now。
  轮询帧：抓帧 60 ms（与轮询第 4 项一致）= 找窗口 2.0（没有读进程路径）+ 抓取 45.0 + 转换 9.0 + 其他 4.0。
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


# 每种动作的点击后等待时间线：轮询 [ms, 与决策帧差异, 与上一轮询帧差异, 抓帧耗时, 与最后那一帧的差异]，
# 结果，最后那一帧 [fms, fchg[0], fchg[1], fcap]（提前结束时为 None：最后那一帧就是最后一张轮询帧）。
SETTLE_PLANS = {
    "检测到跳过按钮": {
        "polls": [[280, 3.1, None, 60, 30.0], [370, 28.0, 25.1, 60, 2.9], [460, 30.2, 1.4, 60, 0.0]],
        "stop": "settled", "end": "early", "final": None,
    },
    "点击确认 (#.#, #.#)": {
        "polls": [[280, 12.0, None, 60, 26.5], [370, 25.0, 13.0, 60, 13.2], [460, 33.0, 8.0, 60, 5.1],
                  [550, 36.0, 3.1, 60, 2.0], [640, 37.0, 2.8, 60, 1.1]],
        "stop": "deadline", "end": "full", "final": [805, 38.0, 1.2, 60],
    },
    "选择事件选项<value>": {
        "polls": [[280, 2.0, None, 60, 30.0], [370, 2.2, 0.4, 60, 29.8], [460, 2.1, 0.3, 60, 29.9],
                  [550, 15.0, 14.0, 60, 16.0], [640, 30.0, 16.0, 60, 1.9]],
        "stop": "deadline", "end": "full", "final": [805, 31.0, 2.0, 60],
    },
    "检测到继续按钮": {
        "polls": [[280, 40.0, None, 60, 0.9], [370, 41.0, 0.8, 60, 0.0]],
        "stop": "settled", "end": "early", "final": None,
    },
}


def window_resolve(path: float, pq: int = 1) -> dict:
    """in.win / cap.win（字段顺序与 C# BranchCollectRecorder 相同）。"""
    return {"n": 143, "q": 21, "name": 3.2, "pq": pq, "path": path, "hit": round(path + 0.8, 1) if pq else 1.9,
            "found": True, "fixed": False}


def input_timing(index: int) -> dict:
    """第 index 次点击的 in（批次 W7）。"""
    path = 101.0 if index % 10 == 9 else 797.0
    res = round(path + 3.2 + 0.9, 1)
    sink = round(0.0 + res + 0.2, 1)
    call = round(sink + 0.1, 1)
    return {"kind": "click", "via": "post", "log": 0.1, "call": call, "gate": 0.0, "res": res, "win": window_resolve(path),
            "post": 0.2, "fg": None, "sink": sink, "mark": 0.0, "smp": 0.1, "tot": round(0.1 + call + 0.0 + 0.1, 1),
            "col": 0.2}


def capture_timing(index: int) -> dict:
    """第 index 个决策帧的 cap（批次 W7）。"""
    path = 101.0 if index % 10 == 9 else 797.0
    res = round(path + 3.2 + 0.9 + 4.1, 1)
    black = index % 20 == 19
    fb, grab, cvt = (41.5, 4.0, 3.5) if black else (None, 38.5, 9.1)
    tot = round(res + (fb or 0.0) + grab + cvt + 0.4, 1)
    first = index == 0
    return {"be": "BitBlt" if black else "PrintWindow", "wake": "first" if first else "now", "wait": 0.0 if first else 3.0,
            "plan": 0 if first else 600, "res": res, "win": window_resolve(path), "grab": grab, "cvt": cvt, "fb": fb, "tot": tot}


POLL_CAPTURE = {"be": "PrintWindow", "wake": "now", "wait": 2.0, "plan": 100, "res": 2.0, "win": window_resolve(0.0, pq=0),
                "grab": 45.0, "cvt": 9.0, "fb": None, "tot": 60.0}


class Writer:
    def __init__(self, sid: str, run: str, version: int = 1):
        self.sid = sid
        self.run = run
        self.version = version
        self.records: list[dict] = []
        self.actions: list[dict] = []
        self.last_lines: list | None = None
        self.last_seq = 0
        self.image_quota: dict[tuple[str, str], int] = {}
        self.inputs = 0
        self.frames = 0

    def header(self, kind: str, at: datetime) -> dict:
        return {"k": kind, "v": self.version, "t": ts(at), "sid": self.sid, "run": self.run}

    def settle(self, passed: bool = False) -> None:
        """最近一次动作之后的等待（字段顺序与 C# BranchCollectRecorder.BuildSettle 相同）。只有 v2 写。"""
        if self.version < 2 or not self.actions:
            return
        action = self.actions[-1]
        plan = SETTLE_PLANS[action["action"]]
        polls = [] if passed else [list(poll) + [dict(POLL_CAPTURE)] for poll in plan["polls"]]
        final = [1100, 35.0, None, 60] if passed else plan["final"]
        if final is None:
            final = polls[-1]
        ams = 900 if passed else 5
        wait = (final[0] + final[3]) - ams
        quota_key = (action["route"], action["action"])
        used = self.image_quota.get(quota_key, 0)
        record = self.header("settle", action["at"])
        record.update({
            "seq": action["seq"], "route": action["route"], "key": action["key"], "action": action["action"], "alag": 0,
            "settleMs": 800, "adaptive": True, "minMs": 280, "dms": -1150, "ams": ams,
            "polls": polls, "stop": "deadline" if passed else plan["stop"], "end": "passed" if passed else plan["end"],
            "rej": 0, "fseq": action["seq"] + 1, "fms": final[0], "fchg": [final[1], final[2]], "fcap": final[3],
            "waitMs": wait,
        })
        if used < 3:
            self.image_quota[quota_key] = used + 1
            folder = f"{action['route']}__{action['action']}".replace("<", "-").replace(">", "-").replace(" ", "-")
            images = len(polls) + 1 + (0 if plan["final"] is None and not passed else 1)
            record.update({"img": f"diagnostics/collect-frames/{action['at']:%Y%m%d}/{folder}/{action['seq']}",
                           "nImg": images, "imgSkip": None})
        else:
            record.update({"img": None, "nImg": 0, "imgSkip": "quota"})
        self.records.append(record)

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
        if self.version >= 2:
            record["in"] = input_timing(self.inputs)
            self.inputs += 1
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
            "boxes": None if det is None else len(lines), "nLines": None if rec is None else len(lines),
        })
        if self.version >= 2:
            record["cap"] = capture_timing(self.frames)
            self.frames += 1
        record["prev"] = prev
        # same 去重：文字和框与上一条 frame 相同（不比分数）。
        comparable = [item[:5] for item in lines]
        if self.last_lines is not None and comparable == self.last_lines:
            record["same"] = self.last_seq
        else:
            record["lines"] = lines
        self.last_lines = comparable
        self.last_seq = seq
        self.records.append(record)


def build_day(day: datetime, sid: str, run: str, cycles: int, rng: random.Random, version: int = 1) -> list[dict]:
    writer = Writer(sid, run, version)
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
        writer.settle()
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
        writer.settle(passed=cycle % 10 == 5)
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
        writer.settle()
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
        writer.settle()
    return writer.records


def main() -> None:
    SAMPLE.mkdir(exist_ok=True)
    rng = random.Random(20261228)
    day1 = build_day(datetime(2026, 12, 26, 20, 0, 0, tzinfo=TZ), "WIN-01", "WIN-01-1-20261226200000000", 30, rng, version=2)
    day2 = build_day(datetime(2026, 12, 27, 21, 0, 0, tzinfo=TZ), "WIN-01", "WIN-01-1-20261227210000000", 3, rng)
    encode = lambda records: "".join(json.dumps(record, ensure_ascii=False, separators=(",", ":")) + "\n" for record in records)
    with gzip.GzipFile(SAMPLE / "collect-20261226.jsonl.gz", "wb", mtime=0) as handle:
        handle.write(encode(day1).encode("utf-8"))
    (SAMPLE / "collect-20261227.jsonl").write_text(encode(day2), encoding="utf-8", newline="\n")
    for path in sorted(SAMPLE.iterdir()):
        print(f"{path.name} {path.stat().st_size} bytes")


if __name__ == "__main__":
    main()
