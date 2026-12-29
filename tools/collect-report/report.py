# -*- coding: utf-8 -*-
"""分支预测采集数据分析（只用 Python 标准库）。

输入：「开发测试 → 分支预测数据采集 → 导出采集数据」生成的 zip，或解压后的目录，或单个
collect-*.jsonl / collect-*.jsonl.gz 文件（可以给多个）。自动识别 .jsonl 和 .jsonl.gz。
输出：中文 Markdown 报告（默认打印到 stdout，-o 写文件）。

    python report.py collect-export-20261228-140305.zip -o report.md
    python report.py logs\\collect --min-samples 20 --min-share 0.95

报告内容：
  1. 数据概况：天数、运行次数、frame/action/settle 条数、路由数、src 分布
  2. 每个路由的 OCR 耗时（占总耗时比例、ocr/det/rec 中位数与 p90、行数中位数）
  3. 跳转表：(上一动作的 route, key, action) → 动作后第一个决策帧（prev.n = 1）的路由分布
  4. 每个路由的锚点文字候选（位置、范围、误判风险）
  5. 区域 OCR 预估收益（估算，模型见报告第 5 节和 estimate_region_ms()）
  6. 帧循环时间拆分：wait / ocr / route 的总量和占比（动作后第 1 帧的 wait 单列）
  7. 跳转表（动作后第一个有路由的帧）：跳过无路由的过渡帧，附动作后第几帧、距动作 ms 的中位数
  8. 点击后等待（v2 的 settle 记录才有）：每种动作画面开始变化 / 停稳 / 取到帧的时间，early/full 次数，
     「停稳就结束等待」「开始变化就结束等待」各能省多少（估算，模型见报告第 8 节和 settle_timeline()）
  9. 输入与抓帧耗时（批次 W7 的 action.in、frame.cap、settle 轮询第 6 项才有）：点击 / 拖动 / 滚动 / 按键各段
     （点击前日志、等串行锁、找窗口、PostMessage / 前台 SendInput …）和抓帧各段（找窗口、抓取、像素转换 …，按后端分开）
     的中位 / p90，以及「去掉最大的一段能省多少」（估算，模型见报告第 9 节和 section_timing()）

格式版本 v1（run / frame / action）和 v2（多了 settle）都能读；v2 里没有 in / cap 的旧数据第 9 节只写一句说明。
记录格式见 18-frame-branch-prediction.md「数据采集（实机连续运行）」。
"""
from __future__ import annotations

import argparse
import gzip
import io
import json
import math
import re
import statistics
import sys
import zipfile
from collections import Counter, defaultdict
from dataclasses import dataclass, field
from pathlib import Path
from typing import Iterable, Iterator

FORMAT_VERSIONS = (1, 2)
NO_ROUTE = "(无路由)"
NO_ROUTED_FRAME = "(下一动作前没有有路由的帧)"
COLLECT_NAME = re.compile(r"^collect-\d{8}\.jsonl(\.gz)?$")
WHITESPACE = re.compile(r"\s+")
DIGITS = re.compile(r"\d+")


# ───────────────────────────── 读取 ─────────────────────────────

def _is_jsonl(name: str) -> bool:
    return name.endswith(".jsonl") or name.endswith(".jsonl.gz")


def _open_text(name: str, data: bytes) -> Iterator[str]:
    if name.endswith(".gz"):
        # gzip 允许多个成员（同一天压缩后又补写的记录），GzipFile 会连续读出。
        data = gzip.decompress(data)
    yield from io.TextIOWrapper(io.BytesIO(data), encoding="utf-8", errors="replace")


def _select(names: list[str]) -> list[str]:
    """优先只读 collect-yyyyMMdd.jsonl(.gz)；一个都没有时读全部 .jsonl / .jsonl.gz。"""
    jsonl = [name for name in names if _is_jsonl(name)]
    collect = [name for name in jsonl if COLLECT_NAME.match(Path(name).name)]
    return sorted(collect or jsonl)


def iter_input_lines(paths: Iterable[str]) -> Iterator[tuple[str, str]]:
    """逐行读出 (来源文件, 行)。支持 zip、目录、单个文件。"""
    for raw in paths:
        path = Path(raw)
        if path.is_dir():
            files = _select([str(item) for item in path.rglob("*") if item.is_file()])
            for name in files:
                for line in _open_text(name, Path(name).read_bytes()):
                    yield name, line
        elif path.suffix.lower() == ".zip":
            with zipfile.ZipFile(path) as archive:
                names = _select([info.filename for info in archive.infolist() if not info.is_dir()])
                for name in names:
                    for line in _open_text(name, archive.read(name)):
                        yield f"{path.name}:{name}", line
        elif path.is_file():
            for line in _open_text(path.name, path.read_bytes()):
                yield str(path), line
        else:
            raise FileNotFoundError(raw)


@dataclass
class Dataset:
    runs: list[dict] = field(default_factory=list)
    frames: list[dict] = field(default_factory=list)
    actions: list[dict] = field(default_factory=list)
    settles: list[dict] = field(default_factory=list)
    versions: Counter = field(default_factory=Counter)
    files: set[str] = field(default_factory=set)
    skipped: int = 0
    unresolved_same: int = 0


def load(paths: Iterable[str]) -> Dataset:
    data = Dataset()
    for source, line in iter_input_lines(paths):
        start = line.find("{")
        if start < 0:
            continue
        try:
            record = json.loads(line[start:])
        except json.JSONDecodeError:
            data.skipped += 1
            continue
        if not isinstance(record, dict) or record.get("v") not in FORMAT_VERSIONS:
            data.skipped += 1
            continue
        kind = record.get("k")
        if kind == "frame":
            data.frames.append(record)
        elif kind == "action":
            data.actions.append(record)
        elif kind == "run":
            data.runs.append(record)
        elif kind == "settle":
            data.settles.append(record)
        else:
            data.skipped += 1
            continue
        data.versions[record.get("v")] += 1
        data.files.add(source)
    resolve_same(data)
    return data


def resolve_same(data: Dataset) -> None:
    """把 "same": <seq> 换成那一帧的 lines（同一 sid+run；链式 same 逐级解开）。"""
    data.frames.sort(key=lambda frame: (frame.get("sid", ""), frame.get("run", ""), frame.get("seq", 0)))
    known: dict[tuple, list | None] = {}
    for frame in data.frames:
        scope = (frame.get("sid"), frame.get("run"))
        if "lines" in frame:
            lines = frame["lines"]
        elif "same" in frame:
            lines = known.get(scope + (frame["same"],))
            if lines is None:
                data.unresolved_same += 1
            frame["lines"] = lines
        else:
            lines = None
            frame["lines"] = None
        known[scope + (frame.get("seq"),)] = lines


# ───────────────────────────── 统计工具 ─────────────────────────────

def percentile(values: list[float], q: float) -> float | None:
    """线性插值分位数（q 取 0–1）。"""
    if not values:
        return None
    ordered = sorted(values)
    if len(ordered) == 1:
        return float(ordered[0])
    position = (len(ordered) - 1) * q
    low = math.floor(position)
    high = math.ceil(position)
    if low == high:
        return float(ordered[low])
    return ordered[low] + (ordered[high] - ordered[low]) * (position - low)


def median(values: list[float]) -> float | None:
    return float(statistics.median(values)) if values else None


def numbers(frames: Iterable[dict], key: str) -> list[float]:
    return [frame[key] for frame in frames if isinstance(frame.get(key), (int, float))]


def fmt_ms(value: float | None) -> str:
    return "-" if value is None else f"{value:.0f}"


def fmt_pct(value: float | None) -> str:
    return "-" if value is None else f"{value * 100:.1f}%"


def route_of(frame: dict) -> str:
    return frame.get("route") or NO_ROUTE


def normalize_key(key: str | None, keep_digits: bool) -> str:
    if not key:
        return "-"
    return key if keep_digits else DIGITS.sub("#", key)


def normalize_text(text: str) -> str:
    return WHITESPACE.sub("", text or "")


def md(text: object) -> str:
    return str(text).replace("|", "\\|").replace("\n", " ")


# ───────────────────────────── 1. 概况 ─────────────────────────────

def section_overview(data: Dataset, out: list[str]) -> None:
    days = sorted({record["t"][:10] for record in data.runs + data.frames + data.actions if isinstance(record.get("t"), str)})
    runs = {(record.get("sid"), record.get("run")) for record in data.runs + data.frames + data.actions}
    routes = {frame.get("route") for frame in data.frames if frame.get("route")}
    sources = Counter(frame.get("src", "?") for frame in data.frames)
    stable = Counter(bool(frame.get("stable")) for frame in data.frames)
    out.append("## 1. 数据概况")
    out.append("")
    out.append(f"- 天数：{len(days)}（{days[0]} ~ {days[-1]}）" if days else "- 天数：0")
    out.append(f"- 运行次数：{len(runs)}（run 记录 {len(data.runs)} 条）")
    out.append(f"- frame 记录：{len(data.frames)} 条；action 记录：{len(data.actions)} 条")
    versions = "，".join(f"v{version} {count} 条" for version, count in sorted(data.versions.items()))
    out.append(f"- settle 记录（v2，点击后等待）：{len(data.settles)} 条；格式版本：{versions or '-'}")
    out.append(f"- 出现过的路由：{len(routes)} 个（另有无路由帧 {sum(1 for frame in data.frames if not frame.get('route'))} 帧）")
    out.append(f"- 稳定模式帧：{stable.get(True, 0)}，非稳定模式帧：{stable.get(False, 0)}")
    out.append(f"- 读取文件：{len(data.files)} 个；跳过无法识别的行：{data.skipped}；"
               f"same 指向缺失帧（行未知）：{data.unresolved_same}")
    out.append("")
    out.append("| src | 帧数 | 占比 |")
    out.append("|---|---:|---:|")
    total = max(1, len(data.frames))
    for source, count in sources.most_common():
        out.append(f"| {md(source)} | {count} | {fmt_pct(count / total)} |")
    out.append("")


# ───────────────────────────── 2. 每个路由的 OCR 耗时 ─────────────────────────────

def section_routes(data: Dataset, out: list[str]) -> None:
    by_route: dict[str, list[dict]] = defaultdict(list)
    for frame in data.frames:
        by_route[route_of(frame)].append(frame)
    total_ocr = sum(numbers(data.frames, "ocr")) or 0.0
    rows = []
    for route, frames in by_route.items():
        ocr = numbers(frames, "ocr")
        rows.append((sum(ocr), route, frames, ocr))
    rows.sort(key=lambda row: (-row[0], row[1]))
    out.append("## 2. 每个路由的 OCR 耗时")
    out.append("")
    out.append(f"全部帧 OCR 总耗时 {total_ocr / 1000:.1f} 秒。按路由 OCR 总耗时降序；ocr 含复用帧（约 0 ms），det/rec 只统计实际调用了 OCR 的帧。")
    out.append("")
    out.append("| 路由 | 帧数 | 占 OCR 总耗时 | ocr 中位 | ocr p90 | det 中位 | det p90 | rec 中位 | rec p90 | 行数中位 |")
    out.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
    for ocr_sum, route, frames, ocr in rows:
        det = numbers(frames, "det")
        rec = numbers(frames, "rec")
        lines = numbers(frames, "nLines") or [len(frame["lines"]) for frame in frames if frame.get("lines") is not None]
        share = ocr_sum / total_ocr if total_ocr > 0 else None
        out.append(
            f"| {md(route)} | {len(frames)} | {fmt_pct(share)} | {fmt_ms(median(ocr))} | {fmt_ms(percentile(ocr, 0.9))} | "
            f"{fmt_ms(median(det))} | {fmt_ms(percentile(det, 0.9))} | {fmt_ms(median(rec))} | {fmt_ms(percentile(rec, 0.9))} | "
            f"{fmt_ms(median(lines))} |")
    out.append("")


# ───────────────────────────── 3. 跳转表 ─────────────────────────────

@dataclass
class Jump:
    source: tuple[str, str, str]
    targets: Counter

    @property
    def samples(self) -> int:
        return sum(self.targets.values())

    def ranked(self) -> list[tuple[str, int]]:
        return sorted(self.targets.items(), key=lambda item: (-item[1], item[0]))

    def share(self) -> float:
        ranked = self.ranked()
        return ranked[0][1] / self.samples if ranked else 0.0


def build_jumps(data: Dataset, keep_key_digits: bool) -> list[Jump]:
    table: dict[tuple[str, str, str], Counter] = defaultdict(Counter)
    for frame in data.frames:
        prev = frame.get("prev")
        if not isinstance(prev, dict) or prev.get("n") != 1:
            continue
        source = (
            prev.get("route") or NO_ROUTE,
            normalize_key(prev.get("key"), keep_key_digits),
            prev.get("action") or "",
        )
        table[source][route_of(frame)] += 1
    jumps = [Jump(source, targets) for source, targets in table.items()]
    jumps.sort(key=lambda jump: (-jump.samples, jump.source))
    return jumps


def is_trusted(jump: Jump, args: argparse.Namespace) -> bool:
    return jump.samples >= args.min_samples and jump.share() >= args.min_share


def section_jumps(jumps: list[Jump], args: argparse.Namespace, out: list[str]) -> None:
    out.append("## 3. 跳转表（动作 → 动作后第一个决策帧的路由）")
    out.append("")
    out.append(f"按 (上一动作的 route, key, action) 分组，只看动作后的第一个决策帧（prev.n = 1）。"
               f"占比 ≥ {args.min_share:.2f} 且样本 ≥ {args.min_samples} 标「可信」。"
               + ("key 原样比较。" if args.keep_key_digits else "key 里的数字换成 #（动作键里的计数器不拆分样本，--keep-key-digits 关闭）。"))
    out.append("")
    trusted = sum(1 for jump in jumps if is_trusted(jump, args))
    covered = sum(jump.samples for jump in jumps if is_trusted(jump, args))
    total = sum(jump.samples for jump in jumps)
    out.append(f"共 {len(jumps)} 种动作，{total} 个样本；可信 {trusted} 种，覆盖 {covered} 个样本（{fmt_pct(covered / total if total else None)}）。")
    out.append("")
    out.append("| 上一动作 route | key | action | 样本 | 最多目标 | 占比 | 第二目标 | 可信 |")
    out.append("|---|---|---|---:|---|---:|---|---|")
    shown = jumps[: args.max_rows]
    for jump in shown:
        ranked = jump.ranked()
        first, first_count = ranked[0]
        second = f"{md(ranked[1][0])}（{fmt_pct(ranked[1][1] / jump.samples)}）" if len(ranked) > 1 else "-"
        route, key, action = jump.source
        out.append(
            f"| {md(route)} | {md(key)} | {md(action[:60])} | {jump.samples} | {md(first)} | "
            f"{fmt_pct(first_count / jump.samples)} | {second} | {'可信' if is_trusted(jump, args) else ''} |")
    if len(jumps) > len(shown):
        out.append("")
        out.append(f"（只列出样本最多的 {len(shown)} 种，其余 {len(jumps) - len(shown)} 种见 --max-rows。）")
    out.append("")


# ───────────────────────────── 4. 锚点文字 ─────────────────────────────

@dataclass
class Anchor:
    route: str
    text: str
    presence: float
    center: tuple[float, float]
    box: tuple[float, float, float, float]          # 中位 x, y, w, h
    extent: tuple[float, float, float, float]       # 范围 left, top, right, bottom
    other_hits: int
    other_frames: int
    own_hits: int

    @property
    def other_share(self) -> float:
        return self.other_hits / self.other_frames if self.other_frames else 0.0

    @property
    def risk(self) -> float:
        hits = self.other_hits + self.own_hits
        return self.other_hits / hits if hits else 0.0


def _frame_boxes(frame: dict) -> dict[str, list[tuple[float, float, float, float]]]:
    boxes: dict[str, list[tuple[float, float, float, float]]] = defaultdict(list)
    for line in frame.get("lines") or []:
        if not isinstance(line, list) or len(line) < 5:
            continue
        text = normalize_text(line[0])
        if text:
            boxes[text].append((float(line[1]), float(line[2]), float(line[3]), float(line[4])))
    return boxes


def build_anchors(data: Dataset, args: argparse.Namespace) -> dict[str, list[Anchor]]:
    known = [frame for frame in data.frames if frame.get("lines") is not None]
    boxes = [(route_of(frame), _frame_boxes(frame)) for frame in known]
    frames_by_route = Counter(route for route, _ in boxes)
    # 文字 → [(路由, 帧下标, 中心 x, 中心 y)]
    index: dict[str, list[tuple[str, int, float, float]]] = defaultdict(list)
    for frame_id, (route, frame_boxes) in enumerate(boxes):
        for text, items in frame_boxes.items():
            for x, y, w, h in items:
                index[text].append((route, frame_id, x + w / 2, y + h / 2))

    anchors: dict[str, list[Anchor]] = {}
    for route, frame_count in frames_by_route.items():
        if route == NO_ROUTE or frame_count < args.anchor_min_frames:
            continue
        presence = Counter()
        first_boxes: dict[str, list[tuple[float, float, float, float]]] = defaultdict(list)
        for frame_route, frame_boxes in boxes:
            if frame_route != route:
                continue
            for text, items in frame_boxes.items():
                presence[text] += 1
                first_boxes[text].append(items[0])
        candidates = []
        for text, count in presence.items():
            share = count / frame_count
            if share < args.anchor_presence:
                continue
            items = first_boxes[text]
            cx = statistics.median(x + w / 2 for x, y, w, h in items)
            cy = statistics.median(y + h / 2 for x, y, w, h in items)
            box = (
                statistics.median(x for x, _, _, _ in items),
                statistics.median(y for _, y, _, _ in items),
                statistics.median(w for _, _, w, _ in items),
                statistics.median(h for _, _, _, h in items),
            )
            extent = (
                min(x for x, _, _, _ in items),
                min(y for _, y, _, _ in items),
                max(x + w for x, _, w, _ in items),
                max(y + h for _, y, _, h in items),
            )
            other_frames_hit = set()
            own_frames_hit = set()
            for hit_route, frame_id, x, y in index[text]:
                if math.hypot(x - cx, y - cy) >= args.anchor_distance:
                    continue
                (own_frames_hit if hit_route == route else other_frames_hit).add(frame_id)
            candidates.append(Anchor(
                route, text, share, (cx, cy), box, extent,
                len(other_frames_hit), len(known) - frame_count, len(own_frames_hit)))
        candidates.sort(key=lambda anchor: (anchor.risk, -anchor.presence, -len(anchor.text), anchor.text))
        if candidates:
            anchors[route] = candidates[: args.anchors_per_route]
    return anchors


def section_anchors(anchors: dict[str, list[Anchor]], args: argparse.Namespace, out: list[str]) -> None:
    out.append("## 4. 每个路由的锚点文字候选")
    out.append("")
    out.append(f"在该路由 ≥ {args.anchor_presence:.0%} 的帧里都出现的文字（去空白后精确匹配），只看帧数 ≥ {args.anchor_min_frames} 的路由，"
               f"每个路由最多 {args.anchors_per_route} 个，误判风险低的排前面。位置是 0–1 相对坐标。"
               f"「其他路由命中」= 其他路由的帧里同一文字出现在锚点中心 {args.anchor_distance} 以内的帧数（括号里是占其他路由帧的比例）；"
               "「误判风险」= 其他路由命中 /（其他路由命中 + 本路由命中）。")
    out.append("")
    if not anchors:
        out.append("没有满足条件的路由。")
        out.append("")
        return
    out.append("| 路由 | 文字 | 出现率 | 中心 (x, y) | 中位框 x, y, w, h | 范围 左, 上, 右, 下 | 其他路由命中 | 误判风险 |")
    out.append("|---|---|---:|---|---|---|---:|---:|")
    for route in sorted(anchors):
        for anchor in anchors[route]:
            box = ", ".join(f"{value:.3f}" for value in anchor.box)
            extent = ", ".join(f"{value:.3f}" for value in anchor.extent)
            out.append(
                f"| {md(route)} | {md(anchor.text)} | {fmt_pct(anchor.presence)} | "
                f"({anchor.center[0]:.3f}, {anchor.center[1]:.3f}) | {box} | {extent} | "
                f"{anchor.other_hits}（{fmt_pct(anchor.other_share)}） | {fmt_pct(anchor.risk)} |")
    out.append("")


# ───────────────────────────── 5. 预估收益（估算） ─────────────────────────────

def region_of(anchors: list[Anchor], pad: float) -> tuple[float, float, float, float]:
    left = max(0.0, min(anchor.extent[0] for anchor in anchors) - pad)
    top = max(0.0, min(anchor.extent[1] for anchor in anchors) - pad)
    right = min(1.0, max(anchor.extent[2] for anchor in anchors) + pad)
    bottom = min(1.0, max(anchor.extent[3] for anchor in anchors) + pad)
    return left, top, right, bottom


def lines_in_region(frame: dict, region: tuple[float, float, float, float]) -> int:
    left, top, right, bottom = region
    count = 0
    for line in frame.get("lines") or []:
        if not isinstance(line, list) or len(line) < 5:
            continue
        cx = float(line[1]) + float(line[3]) / 2
        cy = float(line[2]) + float(line[4]) / 2
        if left <= cx <= right and top <= cy <= bottom:
            count += 1
    return count


def estimate_region_ms(full_det_ms: float, area: float, region_lines: float, rec_per_line_ms: float,
                       args: argparse.Namespace) -> float:
    """区域 OCR 耗时估算模型：

    det = 目标路由整屏 det 中位数 × 区域面积比例 × --det-scale + --det-fixed-ms
    rec = 区域里的行数中位数 × 每行 rec 耗时（全部整屏帧 rec/nLines 的中位数）
    区域 OCR = det + rec + --region-overhead-ms（裁剪、调度）
    """
    det = full_det_ms * area * args.det_scale + args.det_fixed_ms
    rec = region_lines * rec_per_line_ms
    return det + rec + args.region_overhead_ms


def section_savings(data: Dataset, jumps: list[Jump], anchors: dict[str, list[Anchor]],
                    args: argparse.Namespace, out: list[str]) -> None:
    out.append("## 5. 预估收益（估算）")
    out.append("")
    full_frames = [frame for frame in data.frames if frame.get("src") == "full"]
    per_line = [frame["rec"] / frame["nLines"] for frame in full_frames
                if isinstance(frame.get("rec"), (int, float)) and isinstance(frame.get("nLines"), int) and frame["nLines"] > 0]
    rec_per_line = median(per_line)
    out.append("**这是估算，不是实测。** 对每条「可信」跳转，若目标路由有锚点：")
    out.append("")
    out.append(f"- 区域 = 目标路由误判风险最低的 {args.region_anchors} 个锚点（--region-anchors）的范围合并后四周各扩 "
               f"{args.region_pad}（--region-pad），裁到画面内；面积比例 = 区域宽 × 高。")
    out.append(f"- 估算区域 OCR = 目标路由整屏 det 中位数 × 面积比例 × {args.det_scale}（--det-scale）+ {args.det_fixed_ms} ms（--det-fixed-ms）"
               f" + 区域内行数中位数 × 每行 rec 耗时 + {args.region_overhead_ms} ms（--region-overhead-ms）。")
    out.append(f"- 每行 rec 耗时 = 全部整屏帧 rec / nLines 的中位数 = {fmt_ms(rec_per_line) if rec_per_line is None else f'{rec_per_line:.1f}'} ms。")
    out.append("- 估算节省 = 样本数 × (目标路由整屏 OCR 中位数 − 估算区域 OCR)，小于 0 记 0。整屏 OCR 中位数只用 src = full 的帧。")
    out.append("")
    if rec_per_line is None:
        out.append("没有带 rec / nLines 的整屏帧，无法估算。")
        out.append("")
        return

    rows = []
    skipped: list[str] = []
    for jump in jumps:
        if not is_trusted(jump, args):
            continue
        target = jump.ranked()[0][0]
        label = f"{jump.source[0]} / {jump.source[2][:40]} → {target}"
        target_anchors = anchors.get(target)
        target_full = [frame for frame in full_frames if route_of(frame) == target]
        if not target_anchors:
            skipped.append(f"{label}：目标路由没有锚点")
            continue
        if not target_full:
            skipped.append(f"{label}：目标路由没有整屏 OCR 帧（已经是局部 OCR 或复用）")
            continue
        full_ocr = median(numbers(target_full, "ocr"))
        full_det = median(numbers(target_full, "det"))
        if full_ocr is None or full_det is None:
            skipped.append(f"{label}：目标路由的整屏帧没有 ocr / det 耗时")
            continue
        region = region_of(target_anchors[: args.region_anchors], args.region_pad)
        area = (region[2] - region[0]) * (region[3] - region[1])
        region_lines = median([lines_in_region(frame, region) for frame in target_full if frame.get("lines") is not None]) or 0.0
        region_ms = estimate_region_ms(full_det, area, region_lines, rec_per_line, args)
        saving = max(0.0, full_ocr - region_ms)
        rows.append((jump.samples * saving, jump, target, full_ocr, area, region_lines, region_ms, saving, region))
    rows.sort(key=lambda row: -row[0])
    if not rows:
        out.append("没有同时满足「可信跳转」和「目标路由有锚点」的条目。")
        out.append("")
        append_skipped(skipped, out)
        return
    out.append("| 上一动作 | 目标路由 | 样本 | 整屏 OCR 中位 | 区域 左,上,右,下 | 面积 | 区域行数 | 估算区域 OCR | 每帧省 | 合计省 |")
    out.append("|---|---|---:|---:|---|---:|---:|---:|---:|---:|")
    total = 0.0
    for total_saving, jump, target, full_ocr, area, region_lines, region_ms, saving, region in rows:
        total += total_saving
        route, key, action = jump.source
        region_text = ", ".join(f"{value:.2f}" for value in region)
        out.append(
            f"| {md(route)} / {md(key)} / {md(action[:40])} | {md(target)} | {jump.samples} | {full_ocr:.0f} ms | "
            f"{region_text} | {area:.2f} | {region_lines:.0f} | {region_ms:.0f} ms | {saving:.0f} ms | {total_saving / 1000:.1f} s |")
    all_ocr = sum(numbers(data.frames, "ocr"))
    out.append("")
    out.append(f"合计估算节省 {total / 1000:.1f} 秒"
               + (f"，约占全部 OCR 耗时的 {fmt_pct(total / all_ocr)}" if all_ocr > 0 else "") + "（估算）。")
    out.append("")
    append_skipped(skipped, out)


def append_skipped(skipped: list[str], out: list[str]) -> None:
    if not skipped:
        return
    out.append("未估算的可信跳转：")
    out.append("")
    for item in skipped:
        out.append(f"- {md(item)}")
    out.append("")


# ───────────────────────────── 6. 帧循环时间拆分 ─────────────────────────────

@dataclass
class TimeSplit:
    wait: float
    ocr: float
    route: float
    first_wait: float
    first_frames: int
    other_wait: float
    other_frames: int

    @property
    def total(self) -> float:
        return self.wait + self.ocr + self.route


def is_first_after_action(frame: dict) -> bool:
    prev = frame.get("prev")
    return isinstance(prev, dict) and prev.get("n") == 1


def build_time_split(data: Dataset) -> TimeSplit:
    first = [frame for frame in data.frames if is_first_after_action(frame)]
    others = [frame for frame in data.frames if not is_first_after_action(frame)]
    return TimeSplit(
        wait=sum(numbers(data.frames, "wait")),
        ocr=sum(numbers(data.frames, "ocr")),
        route=sum(numbers(data.frames, "routeMs")),
        first_wait=sum(numbers(first, "wait")),
        first_frames=len(first),
        other_wait=sum(numbers(others, "wait")),
        other_frames=len(others),
    )


def section_time_split(data: Dataset, out: list[str]) -> None:
    split = build_time_split(data)
    out.append("## 6. 帧循环时间拆分")
    out.append("")
    out.append("只算帧循环里的三段：取帧等待（`wait`，稳定模式含点击后的等待和抓帧）、OCR（`ocr`）、路由（`routeMs`）；"
               "不含处理器里的点击输入和处理器自己的等待。占比 = 该项 / 三项合计。")
    out.append("")
    out.append("| 项目 | 帧数 | 合计 | 占比 | 每帧中位 | 每帧 p90 |")
    out.append("|---|---:|---:|---:|---:|---:|")
    total = split.total
    first = [frame for frame in data.frames if is_first_after_action(frame)]
    others = [frame for frame in data.frames if not is_first_after_action(frame)]
    rows = [
        ("wait（取帧等待）", data.frames, "wait", split.wait),
        ("　其中动作后第 1 帧", first, "wait", split.first_wait),
        ("　其中其他帧", others, "wait", split.other_wait),
        ("ocr", data.frames, "ocr", split.ocr),
        ("route（路由）", data.frames, "routeMs", split.route),
    ]
    for label, frames, key, amount in rows:
        values = numbers(frames, key)
        out.append(f"| {label} | {len(frames)} | {amount / 1000:.1f} s | {fmt_pct(amount / total if total else None)} | "
                   f"{fmt_ms(median(values))} | {fmt_ms(percentile(values, 0.9))} |")
    out.append(f"| 合计 | {len(data.frames)} | {total / 1000:.1f} s | 100.0% | - | - |")
    out.append("")


# ───────────────────────────── 7. 跳转表（动作后第一个有路由的帧） ─────────────────────────────

@dataclass
class RoutedJump:
    source: tuple[str, str, str]
    targets: Counter
    frame_index: list[int]
    milliseconds: list[float]

    @property
    def samples(self) -> int:
        return sum(self.targets.values())

    def ranked(self) -> list[tuple[str, int]]:
        return sorted(self.targets.items(), key=lambda item: (-item[1], item[0]))

    def share(self) -> float:
        ranked = self.ranked()
        return ranked[0][1] / self.samples if ranked else 0.0


def build_routed_jumps(data: Dataset, keep_key_digits: bool) -> list[RoutedJump]:
    """每次动作（同一 sid + run 的 prev.seq / route / key / action）之后，跳过无路由的帧，取第一个有路由的帧。
    下一次动作之前一直没有有路由的帧，目标记 NO_ROUTED_FRAME。帧按 (sid, run, seq) 顺序遍历（resolve_same 已排序）。"""
    sources: dict[tuple, tuple[str, str, str]] = {}
    chosen: dict[tuple, dict] = {}
    for frame in data.frames:
        prev = frame.get("prev")
        if not isinstance(prev, dict):
            continue
        identity = (frame.get("sid"), frame.get("run"), prev.get("seq"), prev.get("route"), prev.get("key"), prev.get("action"))
        if identity not in sources:
            sources[identity] = (
                prev.get("route") or NO_ROUTE,
                normalize_key(prev.get("key"), keep_key_digits),
                prev.get("action") or "",
            )
        if identity not in chosen and frame.get("route"):
            chosen[identity] = frame
    table: dict[tuple[str, str, str], RoutedJump] = {}
    for identity, source in sources.items():
        jump = table.setdefault(source, RoutedJump(source, Counter(), [], []))
        frame = chosen.get(identity)
        if frame is None:
            jump.targets[NO_ROUTED_FRAME] += 1
            continue
        jump.targets[route_of(frame)] += 1
        prev = frame["prev"]
        if isinstance(prev.get("n"), int):
            jump.frame_index.append(prev["n"])
        if isinstance(prev.get("ms"), (int, float)):
            jump.milliseconds.append(prev["ms"])
    jumps = list(table.values())
    jumps.sort(key=lambda jump: (-jump.samples, jump.source))
    return jumps


def is_trusted_routed(jump: RoutedJump, args: argparse.Namespace) -> bool:
    top = jump.ranked()[0][0] if jump.targets else NO_ROUTED_FRAME
    return top != NO_ROUTED_FRAME and jump.samples >= args.min_samples and jump.share() >= args.min_share


def section_routed_jumps(jumps: list[RoutedJump], first_frame_jumps: list[Jump], args: argparse.Namespace,
                         out: list[str]) -> None:
    out.append("## 7. 跳转表（动作 → 动作后第一个有路由的帧）")
    out.append("")
    out.append("和第 3 节一样按 (上一动作的 route, key, action) 分组，但跳过动作之后没有路由的过渡帧，取第一个有路由的决策帧；"
               f"下一次动作之前都没有有路由的帧记作「{NO_ROUTED_FRAME}」。「第几帧」是那一帧的 prev.n，「距动作」是 prev.ms。"
               f"可信条件同第 3 节（样本 ≥ {args.min_samples}、占比 ≥ {args.min_share:.2f}）。")
    out.append("")
    total = sum(jump.samples for jump in jumps)
    trusted = [jump for jump in jumps if is_trusted_routed(jump, args)]
    covered = sum(jump.samples for jump in trusted)
    first_total = sum(jump.samples for jump in first_frame_jumps)
    first_covered = sum(jump.samples for jump in first_frame_jumps if is_trusted(jump, args))
    no_routed = sum(jump.targets.get(NO_ROUTED_FRAME, 0) for jump in jumps)
    later = sum(1 for jump in jumps for index in jump.frame_index if index > 1)
    out.append(f"共 {len(jumps)} 种动作，{total} 个样本；可信 {len(trusted)} 种，覆盖 {covered} 个样本（{fmt_pct(covered / total if total else None)}）。"
               f"对比第 3 节（只看动作后第 1 帧）：覆盖 {fmt_pct(first_covered / first_total if first_total else None)}。"
               f"有路由的帧不是动作后第 1 帧的样本 {later} 个；下一动作前没有有路由的帧 {no_routed} 个。")
    out.append("")
    out.append("| 上一动作 route | key | action | 样本 | 最多目标 | 占比 | 第二目标 | 第几帧中位 | 距动作 ms 中位 | 可信 |")
    out.append("|---|---|---|---:|---|---:|---|---:|---:|---|")
    shown = jumps[: args.max_rows]
    for jump in shown:
        ranked = jump.ranked()
        first, first_count = ranked[0]
        second = f"{md(ranked[1][0])}（{fmt_pct(ranked[1][1] / jump.samples)}）" if len(ranked) > 1 else "-"
        route, key, action = jump.source
        out.append(
            f"| {md(route)} | {md(key)} | {md(action[:60])} | {jump.samples} | {md(first)} | "
            f"{fmt_pct(first_count / jump.samples)} | {second} | {fmt_ms(median(jump.frame_index))} | "
            f"{fmt_ms(median(jump.milliseconds))} | {'可信' if is_trusted_routed(jump, args) else ''} |")
    if len(jumps) > len(shown):
        out.append("")
        out.append(f"（只列出样本最多的 {len(shown)} 种，其余 {len(jumps) - len(shown)} 种见 --max-rows。）")
    out.append("")


# ───────────────────────────── 8. 点击后等待（settle） ─────────────────────────────

@dataclass
class SettleTimeline:
    """一条 settle 记录的时间线（都是距输入完成的毫秒数，拿不到为 None）。"""
    change_ms: float | None       # 第一次与决策帧差异 > change 阈值的观测帧（轮询帧或最后的帧）开始拍摄的时间
    change_ready_ms: float | None  # 那一帧抓完（+ 抓帧耗时）
    settled_ms: float | None      # 第一次「与决策帧差异 > change 阈值且与上一观测帧差异 < still 阈值」的观测帧
    settled_ready_ms: float | None
    end_ms: float | None          # 这次取帧结束（ams + waitMs），即实际等到可以做决策的时间
    final_ms: float | None        # 最后拿去做决策的帧开始拍摄的时间（fms）
    polls: int
    captures: list[float]


def _number(value: object) -> float | None:
    return float(value) if isinstance(value, (int, float)) and not isinstance(value, bool) else None


def settle_timeline(settle: dict, change_threshold: float, still_threshold: float) -> SettleTimeline:
    """观测帧 = 每张轮询帧 [ms, 与决策帧差异, 与上一轮询帧差异, 抓帧耗时, 与最后那一帧的差异]，再加上最后拿去做决策的帧
    [fms, fchg[0], fchg[1], fcap, 0]（提前结束时最后的帧就是最后一张轮询帧，不重复算）。
    开始变化 = 第一张与决策帧差异 > change_threshold 的观测帧；
    停稳 = 第一张变化了、并且与上一张观测帧差异 < still_threshold 或与最后那一帧差异 < still_threshold
    （后者说明那时画面已经是最后决策用的样子，第一张轮询帧也能算）。"""
    observations: list[tuple[float | None, float | None, float | None, float | None, float | None]] = []
    polls = settle.get("polls") if isinstance(settle.get("polls"), list) else []
    for poll in polls:
        if isinstance(poll, list) and len(poll) >= 4:
            from_final = _number(poll[4]) if len(poll) >= 5 else None
            observations.append((_number(poll[0]), _number(poll[1]), _number(poll[2]), _number(poll[3]), from_final))
    final_ms = _number(settle.get("fms"))
    fchg = settle.get("fchg") if isinstance(settle.get("fchg"), list) else [None, None]
    fchg = (fchg + [None, None])[:2]
    if final_ms is not None and not (observations and observations[-1][0] == final_ms):
        observations.append((final_ms, _number(fchg[0]), _number(fchg[1]), _number(settle.get("fcap")), 0.0))
    change = settled = None
    for ms, from_decision, from_previous, capture, from_final in observations:
        if ms is None or from_decision is None or from_decision <= change_threshold:
            continue
        if change is None:
            change = (ms, capture)
        still = ((from_previous is not None and from_previous < still_threshold)
                 or (from_final is not None and from_final < still_threshold))
        if settled is None and still:
            settled = (ms, capture)
    ams = _number(settle.get("ams"))
    wait = _number(settle.get("waitMs"))
    end = ams + wait if ams is not None and wait is not None else None

    def ready(point: tuple[float, float | None] | None) -> float | None:
        return None if point is None else point[0] + (point[1] or 0.0)

    return SettleTimeline(
        change_ms=None if change is None else change[0],
        change_ready_ms=ready(change),
        settled_ms=None if settled is None else settled[0],
        settled_ready_ms=ready(settled),
        end_ms=end,
        final_ms=final_ms,
        polls=len(polls),
        captures=[observation[3] for observation in observations if observation[3] is not None],
    )


def saving(end_ms: float | None, ready_ms: float | None) -> float:
    """在 ready_ms 就结束等待（那一帧抓完就用它）比实际 end_ms 早多少；任一未知或不更早记 0。"""
    if end_ms is None or ready_ms is None:
        return 0.0
    return max(0.0, end_ms - ready_ms)


def fmt_pair(values: list[float]) -> str:
    if not values:
        return "-"
    return f"{median(values):.0f} / {percentile(values, 0.9):.0f}"


def section_settles(data: Dataset, args: argparse.Namespace, out: list[str]) -> None:
    out.append("## 8. 点击后等待（settle 记录）")
    out.append("")
    if not data.settles:
        out.append("没有 settle 记录（v1 数据，或采集时不是稳定模式）。")
        out.append("")
        return
    threshold, still = args.change_threshold, args.still_threshold
    out.append("**「可省」是估算，不是实测。** 每条 settle 是稳定模式下一次输入之后的取帧等待；时间都从输入完成算起（毫秒）。")
    out.append("")
    out.append(f"- 观测帧 = 每张自适应轮询帧，加上最后拿去做决策的帧（`fms`、`fchg`）。")
    out.append(f"- 开始变化 = 第一张与决策帧差异 > {threshold}（--change-threshold）的观测帧开始拍摄的时间。")
    out.append(f"- 停稳 = 第一张与决策帧差异 > {threshold}，并且与上一张观测帧差异 < {still}（--still-threshold，"
               f"与自适应等待提前结束的条件相同）或与最后拿去做决策的那一帧差异 < {still}（轮询帧第 5 项：那时画面已经是最后的样子，"
               "第一张轮询帧也能算）的观测帧。最后那一帧本身变化了就算停稳（在它停稳不省时间）。")
    out.append("- 取到帧 = 这次取帧结束的时间（`ams + waitMs`），即实际能开始识别的时间。")
    out.append("- 停稳就结束可省 = 取到帧 −（停稳那一帧开始拍摄 + 它的抓帧耗时），小于 0 记 0；没有停稳的样本记 0。"
               "开始变化就结束可省同理（上限：要先用锚点区域确认下一页已经出现才能这样做）。")
    out.append("")
    ends = Counter(settle.get("end") or "?" for settle in data.settles)
    stops = Counter(settle.get("stop") or "?" for settle in data.settles)
    settings = Counter((settle.get("settleMs"), bool(settle.get("adaptive"))) for settle in data.settles)
    images = sum(int(settle.get("nImg") or 0) for settle in data.settles)
    with_images = sum(1 for settle in data.settles if settle.get("img"))
    skips = Counter(settle.get("imgSkip") for settle in data.settles if settle.get("imgSkip"))
    timelines = [(settle, settle_timeline(settle, threshold, still)) for settle in data.settles]
    poll_captures = [_number(poll[3]) for settle in data.settles for poll in settle.get("polls") or []
                     if isinstance(poll, list) and len(poll) >= 4 and _number(poll[3]) is not None]
    final_captures = numbers(data.settles, "fcap")
    out.append(f"- 共 {len(data.settles)} 条；结果：" + "，".join(f"{key} {count}" for key, count in ends.most_common())
               + "；轮询结束原因：" + "，".join(f"{key} {count}" for key, count in stops.most_common()) + "。")
    out.append("- 设定：" + "，".join(f"{ms} ms{'（自适应）' if adaptive else ''} {count} 条"
                                    for (ms, adaptive), count in sorted(settings.items(), key=lambda item: -item[1])) + "。")
    out.append(f"- 轮询张数中位 {fmt_ms(median([timeline.polls for _, timeline in timelines]))}；"
               f"轮询抓帧耗时中位 / p90 {fmt_pair(poll_captures)} ms；最后那一帧抓帧耗时中位 / p90 {fmt_pair(final_captures)} ms。")
    out.append(f"- 等待过程截图：{with_images} 次等待存了截图，共 {images} 张；没存的原因："
               + ("，".join(f"{key} {count}" for key, count in skips.most_common()) or "-") + "。")
    total_settled = sum(saving(timeline.end_ms, timeline.settled_ready_ms) for _, timeline in timelines)
    total_change = sum(saving(timeline.end_ms, timeline.change_ready_ms) for _, timeline in timelines)
    frame_wait = sum(numbers(data.frames, "wait"))
    share = (lambda value: f"，约占全部取帧等待的 {fmt_pct(value / frame_wait)}" if frame_wait > 0 else "")
    out.append(f"- 合计估算：停稳就结束可省 {total_settled / 1000:.1f} 秒{share(total_settled)}；"
               f"开始变化就结束可省 {total_change / 1000:.1f} 秒{share(total_change)}（估算）。")
    out.append("")
    groups: dict[tuple[str, str, str], list[tuple[dict, SettleTimeline]]] = defaultdict(list)
    for settle, timeline in timelines:
        source = (settle.get("route") or NO_ROUTE, normalize_key(settle.get("key"), args.keep_key_digits), settle.get("action") or "")
        groups[source].append((settle, timeline))
    rows = sorted(groups.items(), key=lambda item: (-len(item[1]), item[0]))
    out.append("| 上一动作 route | key | action | 样本 | early / full / passed / timeout | 轮询张数中位 | 开始变化 中位 / p90 | "
               "停稳 中位 / p90（样本） | 取到帧 中位 / p90 | 停稳就结束可省 | 开始变化就结束可省 |")
    out.append("|---|---|---|---:|---|---:|---|---|---|---:|---:|")
    for (route, key, action), items in rows[: args.max_rows]:
        ends_here = Counter(settle.get("end") for settle, _ in items)
        counts = " / ".join(str(ends_here.get(name, 0)) for name in ("early", "full", "passed", "timeout"))
        changes = [timeline.change_ms for _, timeline in items if timeline.change_ms is not None]
        settleds = [timeline.settled_ms for _, timeline in items if timeline.settled_ms is not None]
        ends_ms = [timeline.end_ms for _, timeline in items if timeline.end_ms is not None]
        save_settled = sum(saving(timeline.end_ms, timeline.settled_ready_ms) for _, timeline in items)
        save_change = sum(saving(timeline.end_ms, timeline.change_ready_ms) for _, timeline in items)
        out.append(
            f"| {md(route)} | {md(key)} | {md(action[:60])} | {len(items)} | {counts} | "
            f"{fmt_ms(median([timeline.polls for _, timeline in items]))} | {fmt_pair(changes)} | "
            f"{fmt_pair(settleds)}（{len(settleds)}） | {fmt_pair(ends_ms)} | {save_settled / 1000:.1f} s | {save_change / 1000:.1f} s |")
    if len(rows) > args.max_rows:
        out.append("")
        out.append(f"（只列出样本最多的 {args.max_rows} 种，其余 {len(rows) - args.max_rows} 种见 --max-rows。）")
    out.append("")


# ───────────────────────────── 9. 输入与抓帧耗时 ─────────────────────────────

# 输入各段（action 记录的 in）。rest = call − sink：TaskContext 等输入通道的时间里通道细分以外的部分；
# 通道不提供细分（测试替身）时就是整个 call。各段相加 = 这次输入从点击计时开始到采集写完的总耗时。
INPUT_SEGMENTS = [
    ("log", "点击前日志"),
    ("gate", "等输入串行锁"),
    ("res", "找窗口"),
    ("post", "PostMessage"),
    ("fg", "前台 SendInput"),
    ("rest", "输入通道其余"),
    ("mark", "记输入完成时间"),
    ("smp", "写路由样本"),
    ("col", "写采集记录"),
]

# 抓帧各段（frame.cap、settle 轮询第 6 项）。rest = tot − res − fb − grab − cvt（全黑检查、组帧等）；
# wait 是这次抓帧开始之前抓帧循环空等的时间，不在 tot 里。
CAPTURE_SEGMENTS = [
    ("res", "找窗口"),
    ("fb", "先试的方式失败 / 全黑"),
    ("grab", "抓取"),
    ("cvt", "像素转换"),
    ("rest", "其他"),
]

INPUT_LABELS = dict(INPUT_SEGMENTS)
CAPTURE_LABELS = dict(CAPTURE_SEGMENTS)


@dataclass
class InputSample:
    kind: str
    via: str | None
    segments: dict[str, float]
    win: dict | None

    @property
    def total(self) -> float:
        return sum(self.segments.values())


@dataclass
class CaptureSample:
    backend: str
    wake: str
    segments: dict[str, float]
    wait: float | None
    win: dict | None
    frame_wait: float | None = None  # 只有 frame 记录有：消费者等这一帧的时间（frame.wait）

    @property
    def total(self) -> float:
        return sum(self.segments.values())


def input_samples(data: Dataset) -> list[InputSample]:
    samples = []
    for action in data.actions:
        timing = action.get("in")
        if not isinstance(timing, dict):
            continue
        segments: dict[str, float] = {}
        for key, _ in INPUT_SEGMENTS:
            if key == "rest":
                continue
            value = _number(timing.get(key))
            if value is not None:
                segments[key] = value
        call = _number(timing.get("call"))
        if call is not None:
            segments["rest"] = max(0.0, call - (_number(timing.get("sink")) or 0.0))
        win = timing.get("win") if isinstance(timing.get("win"), dict) else None
        samples.append(InputSample(str(timing.get("kind") or "?"), timing.get("via"), segments, win))
    return samples


def capture_sample(cap: object, frame_wait: float | None = None) -> CaptureSample | None:
    if not isinstance(cap, dict):
        return None
    segments: dict[str, float] = {}
    for key, _ in CAPTURE_SEGMENTS:
        if key == "rest":
            continue
        value = _number(cap.get(key))
        if value is not None:
            segments[key] = value
    total = _number(cap.get("tot"))
    if total is not None:
        segments["rest"] = max(0.0, total - sum(segments.values()))
    win = cap.get("win") if isinstance(cap.get("win"), dict) else None
    return CaptureSample(str(cap.get("be") or "?"), str(cap.get("wake") or "?"), segments, _number(cap.get("wait")), win,
                         frame_wait)


def frame_capture_samples(data: Dataset) -> list[CaptureSample]:
    samples = []
    for frame in data.frames:
        sample = capture_sample(frame.get("cap"), _number(frame.get("wait")))
        if sample is not None:
            samples.append(sample)
    return samples


def poll_capture_samples(data: Dataset) -> list[CaptureSample]:
    samples = []
    for settle in data.settles:
        for poll in settle.get("polls") or []:
            if isinstance(poll, list) and len(poll) >= 6:
                sample = capture_sample(poll[5])
                if sample is not None:
                    samples.append(sample)
    return samples


def fmt_tenths(value: float | None) -> str:
    return "-" if value is None else f"{value:.1f}"


def fmt_pair_tenths(values: list[float]) -> str:
    if not values:
        return "-"
    return f"{fmt_tenths(median(values))} / {fmt_tenths(percentile(values, 0.9))}"


def segment_totals(samples: Iterable[InputSample | CaptureSample]) -> dict[str, float]:
    totals: dict[str, float] = defaultdict(float)
    for sample in samples:
        for key, value in sample.segments.items():
            totals[key] += value
    return dict(totals)


def largest_segment(totals: dict[str, float]) -> tuple[str, float] | None:
    ranked = sorted(totals.items(), key=lambda item: (-item[1], item[0]))
    return ranked[0] if ranked and ranked[0][1] > 0 else None


def win_numbers(samples: Iterable[InputSample | CaptureSample], key: str) -> list[float]:
    return [value for sample in samples if sample.win is not None
            for value in [_number(sample.win.get(key))] if value is not None]


def resolve_summary(samples: list[InputSample] | list[CaptureSample]) -> str:
    with_win = [sample for sample in samples if sample.win is not None and not sample.win.get("fixed")]
    if not with_win:
        return "没有找窗口细分（win 为 null 或固定句柄）"
    path_hits = sum(1 for sample in with_win if (_number(sample.win.get("pq")) or 0) >= 1)
    return (f"枚举窗口中位 {fmt_ms(median(win_numbers(with_win, 'n')))} 个，读进程名中位 "
            f"{fmt_ms(median(win_numbers(with_win, 'q')))} 次 / {fmt_tenths(median(win_numbers(with_win, 'name')))} ms；"
            f"读了进程路径（pq ≥ 1）的 {path_hits} / {len(with_win)} 次，进程路径中位 / p90 "
            f"{fmt_pair_tenths(win_numbers(with_win, 'path'))} ms；命中窗口那一项中位 / p90 "
            f"{fmt_pair_tenths(win_numbers(with_win, 'hit'))} ms")


def section_timing(data: Dataset, out: list[str]) -> None:
    out.append("## 9. 输入与抓帧耗时（in / cap）")
    out.append("")
    inputs = input_samples(data)
    frames = frame_capture_samples(data)
    polls = poll_capture_samples(data)
    if not inputs and not frames and not polls:
        out.append("没有 in / cap 字段（批次 W7 之前采集的数据），这一节没有内容。")
        out.append("")
        return
    out.append("**「可省」是估算，不是实测。** 数字是毫秒（中位 / p90），合计是秒。字段说明见 18-frame-branch-prediction.md。")
    out.append("")

    # ── 输入 ──
    out.append("### 9.1 输入（action 记录的 in）")
    out.append("")
    if not inputs:
        out.append("没有带 in 的 action 记录。")
        out.append("")
    else:
        kinds = Counter(sample.kind for sample in inputs)
        vias = Counter(sample.via or "-" for sample in inputs)
        with_sink = sum(1 for sample in inputs if sample.via)
        out.append(f"- 带 in 的 action：{len(inputs)} 条（" + "，".join(f"{kind} {count}" for kind, count in kinds.most_common())
                   + f"）；输入通道带细分的 {with_sink} 条；发出方式：" + "，".join(f"{via} {count}" for via, count in vias.most_common()) + "。")
        out.append(f"- 找窗口细分：{resolve_summary(inputs)}。")
        out.append("")
        out.append("| 种类 | 段 | 样本 | 中位 / p90 | 合计 | 占这种输入的合计 |")
        out.append("|---|---|---:|---|---:|---:|")
        for kind, _ in kinds.most_common():
            group = [sample for sample in inputs if sample.kind == kind]
            kind_total = sum(sample.total for sample in group)
            for key, label in INPUT_SEGMENTS:
                values = [sample.segments[key] for sample in group if key in sample.segments]
                if not values:
                    continue
                amount = sum(values)
                out.append(f"| {md(kind)} | {key}（{label}） | {len(values)} | {fmt_pair_tenths(values)} | {amount / 1000:.1f} s | "
                           f"{fmt_pct(amount / kind_total if kind_total else None)} |")
            out.append(f"| {md(kind)} | 合计 | {len(group)} | {fmt_pair_tenths([sample.total for sample in group])} | "
                       f"{kind_total / 1000:.1f} s | 100.0% |")
        out.append("")

    # ── 抓帧 ──
    out.append("### 9.2 抓帧（frame 记录的 cap、settle 轮询第 6 项）")
    out.append("")
    if not frames and not polls:
        out.append("没有带 cap 的帧。")
        out.append("")
    else:
        out.append("「决策帧」是 frame 记录（拿去做 OCR 和路由的帧），「轮询帧」是稳定模式自适应等待里主动抓的帧。"
                   "「抓之前空等」是抓帧循环在这次抓帧之前等了多久（唤醒：now = 被主动抓帧唤醒，interval = 有人等、按抓帧间隔，"
                   "idle = 没人等、按空闲间隔，first = 第一帧）。")
        out.append("")
        out.append("| 来源 | 后端 | 帧数 | 唤醒 | res（找窗口） | 其中读进程路径 | fb 次数 / 中位 | grab（抓取） | cvt（像素转换） | 其他 | tot | 抓之前空等 |")
        out.append("|---|---|---:|---|---|---|---|---|---|---|---|---|")
        for source, samples in (("决策帧", frames), ("轮询帧", polls)):
            backends = Counter(sample.backend for sample in samples)
            for backend, count in backends.most_common():
                group = [sample for sample in samples if sample.backend == backend]
                wakes = Counter(sample.wake for sample in group)

                def pair(key: str) -> str:
                    return fmt_pair_tenths([sample.segments[key] for sample in group if key in sample.segments])

                fallbacks = [sample.segments["fb"] for sample in group if "fb" in sample.segments]
                out.append(
                    f"| {source} | {md(backend)} | {count} | " + "，".join(f"{wake} {n}" for wake, n in wakes.most_common())
                    + f" | {pair('res')} | {fmt_pair_tenths(win_numbers(group, 'path'))} | "
                    f"{len(fallbacks)} / {fmt_tenths(median(fallbacks))} | {pair('grab')} | {pair('cvt')} | {pair('rest')} | "
                    f"{fmt_pair_tenths([sample.total for sample in group])} | "
                    f"{fmt_pair_tenths([sample.wait for sample in group if sample.wait is not None])} |")
        out.append("")
        out.append(f"- 决策帧找窗口细分：{resolve_summary(frames)}。")
        out.append("")

    # ── 去掉最大的一段 ──
    out.append("### 9.3 去掉最大的一段能省多少（估算）")
    out.append("")
    out.append("- 输入：这次输入在处理器里花的时间，去掉一段就整段省下（处理器串行，省下的时间直接缩短这一轮）。")
    out.append("- 决策帧：消费者等这一帧的时间（frame.wait）里最多能省 min(wait, 这一段)：抓帧开始得比消费者要帧早时，这一段有一部分本来就没被等。")
    out.append("- 轮询帧：每次轮询的抓帧耗时少这一段，自适应等待能在设定值之内多看几张（不直接等于少等的时间）。")
    out.append("")
    groups = [("输入", inputs, INPUT_LABELS), ("决策帧抓帧", frames, CAPTURE_LABELS), ("轮询帧抓帧", polls, CAPTURE_LABELS)]
    out.append("| 对象 | 段 | 合计 | 占这一类合计 |")
    out.append("|---|---|---:|---:|")
    for name, samples, labels in groups:
        totals = segment_totals(samples)
        overall = sum(totals.values())
        for key, amount in sorted(totals.items(), key=lambda item: (-item[1], item[0]))[:4]:
            out.append(f"| {name} | {key}（{labels.get(key, key)}） | {amount / 1000:.1f} s | "
                       f"{fmt_pct(amount / overall if overall else None)} |")
    out.append("")
    saved_total = 0.0
    if inputs:
        totals = segment_totals(inputs)
        overall = sum(totals.values())
        top = largest_segment(totals)
        if top is not None:
            key, amount = top
            saved_total += amount
            path = sum(win_numbers(inputs, "path"))
            extra = f"（其中读进程路径 {path / 1000:.1f} s）" if key == "res" and path > 0 else ""
            out.append(f"- 输入：最大的一段是 {key}（{INPUT_LABELS.get(key, key)}），{len(inputs)} 次合计 {amount / 1000:.1f} s{extra}，"
                       f"占输入总耗时 {overall / 1000:.1f} s 的 {fmt_pct(amount / overall if overall else None)}；去掉可省约 {amount / 1000:.1f} s。")
    if frames:
        top = largest_segment(segment_totals(frames))
        if top is not None:
            key, amount = top
            bounded = sum(min(sample.frame_wait, sample.segments.get(key, 0.0)) for sample in frames
                          if sample.frame_wait is not None)
            saved_total += bounded
            all_waits = sum(numbers(data.frames, "wait"))
            out.append(f"- 决策帧：抓帧里最大的一段是 {key}（{CAPTURE_LABELS.get(key, key)}），{len(frames)} 帧合计 {amount / 1000:.1f} s；"
                       f"按 min(帧等待, 这一段) 估算帧等待可省约 {bounded / 1000:.1f} s"
                       + (f"（全部帧等待 {all_waits / 1000:.1f} s 的 {fmt_pct(bounded / all_waits)}）" if all_waits > 0 else "")
                       + "。")
    if polls:
        top = largest_segment(segment_totals(polls))
        if top is not None:
            key, amount = top
            out.append(f"- 轮询帧：最大的一段是 {key}（{CAPTURE_LABELS.get(key, key)}），{len(polls)} 张合计 {amount / 1000:.1f} s，"
                       f"每张中位 {fmt_tenths(median([sample.segments[key] for sample in polls if key in sample.segments]))} ms。")
    if inputs or frames:
        out.append(f"- 合计估算：输入 + 决策帧等待约可省 {saved_total / 1000:.1f} s（估算）。")
    out.append("")


# ───────────────────────────── 入口 ─────────────────────────────

def build_report(data: Dataset, args: argparse.Namespace) -> str:
    out = ["# 分支预测采集数据报告", ""]
    if not data.frames and not data.actions:
        out.append("没有找到 collect 记录（k = frame / action / run / settle，v = 1 或 2）。")
        return "\n".join(out) + "\n"
    section_overview(data, out)
    section_routes(data, out)
    jumps = build_jumps(data, args.keep_key_digits)
    section_jumps(jumps, args, out)
    anchors = build_anchors(data, args)
    section_anchors(anchors, args, out)
    section_savings(data, jumps, anchors, args, out)
    section_time_split(data, out)
    section_routed_jumps(build_routed_jumps(data, args.keep_key_digits), jumps, args, out)
    section_settles(data, args, out)
    section_timing(data, out)
    return "\n".join(out)


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="分支预测采集数据分析，输出 Markdown 报告。")
    parser.add_argument("inputs", nargs="+", help="导出的 zip、解压后的目录，或 collect-*.jsonl(.gz) 文件")
    parser.add_argument("-o", "--output", help="报告写到这个文件（默认打印）")
    parser.add_argument("--min-samples", type=int, default=30, help="可信跳转的最少样本数（默认 30）")
    parser.add_argument("--min-share", type=float, default=0.98, help="可信跳转的最多目标占比下限（默认 0.98）")
    parser.add_argument("--max-rows", type=int, default=80, help="跳转表最多列出的行数（默认 80）")
    parser.add_argument("--keep-key-digits", action="store_true", help="动作键里的数字不归一化")
    parser.add_argument("--anchor-presence", type=float, default=0.95, help="锚点文字在路由帧里的最低出现率（默认 0.95）")
    parser.add_argument("--anchor-distance", type=float, default=0.03, help="同一位置附近的中心距离阈值（默认 0.03）")
    parser.add_argument("--anchor-min-frames", type=int, default=10, help="计算锚点的路由最少帧数（默认 10）")
    parser.add_argument("--anchors-per-route", type=int, default=5, help="每个路由最多列出的锚点（默认 5）")
    parser.add_argument("--region-anchors", type=int, default=1, help="估算区域用误判风险最低的几个锚点（默认 1）")
    parser.add_argument("--region-pad", type=float, default=0.02, help="区域四周扩展（相对坐标，默认 0.02）")
    parser.add_argument("--det-scale", type=float, default=1.0, help="区域 det 耗时 = 整屏 det × 面积 × 这个系数（默认 1.0）")
    parser.add_argument("--det-fixed-ms", type=float, default=5.0, help="区域 det 的固定开销 ms（默认 5）")
    parser.add_argument("--region-overhead-ms", type=float, default=5.0, help="区域 OCR 的其他固定开销 ms（默认 5）")
    parser.add_argument("--change-threshold", type=float, default=8.0,
                        help="第 8 节：与决策帧差异大于它算「画面开始变化」（默认 8，同自适应等待）")
    parser.add_argument("--still-threshold", type=float, default=2.5,
                        help="第 8 节：与上一张观测帧差异小于它算「停稳」（默认 2.5，同自适应等待）")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    try:
        data = load(args.inputs)
    except FileNotFoundError as error:
        print(f"找不到输入：{error}", file=sys.stderr)
        return 2
    report = build_report(data, args)
    if args.output:
        Path(args.output).write_text(report, encoding="utf-8")
        print(f"报告已写入 {args.output}（frame {len(data.frames)} 条，action {len(data.actions)} 条）", file=sys.stderr)
    else:
        if hasattr(sys.stdout, "reconfigure"):
            sys.stdout.reconfigure(encoding="utf-8")
        sys.stdout.write(report)
    return 0


if __name__ == "__main__":
    sys.exit(main())
