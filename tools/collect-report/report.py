# -*- coding: utf-8 -*-
"""分支预测采集数据分析（只用 Python 标准库）。

输入：「开发测试 → 分支预测数据采集 → 导出采集数据」生成的 zip，或解压后的目录，或单个
collect-*.jsonl / collect-*.jsonl.gz 文件（可以给多个）。自动识别 .jsonl 和 .jsonl.gz。
输出：中文 Markdown 报告（默认打印到 stdout，-o 写文件）。

    python report.py collect-export-20261228-140305.zip -o report.md
    python report.py logs\\collect --min-samples 20 --min-share 0.95

报告内容：
  1. 数据概况：天数、运行次数、frame/action 条数、路由数、src 分布
  2. 每个路由的 OCR 耗时（占总耗时比例、ocr/det/rec 中位数与 p90、行数中位数）
  3. 跳转表：(上一动作的 route, key, action) → 动作后第一个决策帧（prev.n = 1）的路由分布
  4. 每个路由的锚点文字候选（位置、范围、误判风险）
  5. 区域 OCR 预估收益（估算，模型见报告第 5 节和 estimate_region_ms()）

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

FORMAT_VERSION = 1
NO_ROUTE = "(无路由)"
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
        if not isinstance(record, dict) or record.get("v") != FORMAT_VERSION:
            data.skipped += 1
            continue
        kind = record.get("k")
        if kind == "frame":
            data.frames.append(record)
        elif kind == "action":
            data.actions.append(record)
        elif kind == "run":
            data.runs.append(record)
        else:
            data.skipped += 1
            continue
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


# ───────────────────────────── 入口 ─────────────────────────────

def build_report(data: Dataset, args: argparse.Namespace) -> str:
    out = ["# 分支预测采集数据报告", ""]
    if not data.frames and not data.actions:
        out.append("没有找到 collect 记录（k = frame / action / run，v = 1）。")
        return "\n".join(out) + "\n"
    section_overview(data, out)
    section_routes(data, out)
    jumps = build_jumps(data, args.keep_key_digits)
    section_jumps(jumps, args, out)
    anchors = build_anchors(data, args)
    section_anchors(anchors, args, out)
    section_savings(data, jumps, anchors, args, out)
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
