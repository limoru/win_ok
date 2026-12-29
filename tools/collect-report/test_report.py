# -*- coding: utf-8 -*-
"""report.py 的自检（标准库 unittest）：python test_report.py

用 sample/ 下的合成数据（make_sample.py 生成）核对各节的关键数字。
"""
from __future__ import annotations

import io
import json
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import report  # noqa: E402

SAMPLE = HERE / "sample"


class ReportTests(unittest.TestCase):
    def setUp(self) -> None:
        self.args = report.parse_args([str(SAMPLE)])
        self.data = report.load([str(SAMPLE)])

    def test_reads_plain_and_gzip_files(self) -> None:
        self.assertEqual(2, len(self.data.files))
        self.assertEqual(2, len(self.data.runs))
        self.assertEqual(138, len(self.data.frames))
        self.assertEqual(132, len(self.data.actions))
        self.assertEqual(0, self.data.skipped)
        self.assertEqual(0, self.data.unresolved_same)

    def test_same_records_are_resolved_to_the_previous_lines(self) -> None:
        reused = [frame for frame in self.data.frames if frame.get("src") == "reuse"]
        self.assertEqual(3, len(reused))
        for frame in reused:
            self.assertIn("same", frame)
            self.assertEqual(5, len(frame["lines"]))
            self.assertEqual("事件", frame["lines"][0][0])

    def test_jump_table_marks_only_stable_jumps_as_trusted(self) -> None:
        jumps = {jump.source: jump for jump in report.build_jumps(self.data, keep_key_digits=False)}
        skip = jumps[("skip", "skip", "检测到跳过按钮")]
        self.assertEqual(33, skip.samples)
        self.assertEqual("shared-confirmation", skip.ranked()[0][0])
        self.assertTrue(report.is_trusted(skip, self.args))
        event = jumps[("event-task", "event-task-#", "选择事件选项<value>")]
        self.assertEqual(33, event.samples)
        self.assertEqual([("continue", 30), ("event-task", 3)], event.ranked())
        self.assertFalse(report.is_trusted(event, self.args))
        # 阈值可调：放宽到 0.9 后事件跳转也可信。
        self.assertTrue(report.is_trusted(event, report.parse_args([str(SAMPLE), "--min-share", "0.9"])))
        # 动作键数字不归一化时，event-task-0 / event-task-1 … 各自成组。
        raw = report.build_jumps(self.data, keep_key_digits=True)
        self.assertTrue(any(jump.source[1] == "event-task-0" for jump in raw))

    def test_anchor_candidates_and_risk(self) -> None:
        anchors = report.build_anchors(self.data, self.args)
        skip = {anchor.text: anchor for anchor in anchors["skip"]}
        self.assertEqual({"战斗结束", "第3层", "跳过"}, set(skip))
        self.assertAlmostEqual(0.947, skip["跳过"].center[0], places=3)
        self.assertAlmostEqual(0.9167, skip["跳过"].center[1], places=3)
        self.assertEqual(0, skip["跳过"].other_hits)
        # 事件页的锚点在 3 个复用识别的无路由帧里也出现在同一位置：误判风险 3 / (3 + 36)。
        event = {anchor.text: anchor for anchor in anchors["event-task"]}
        self.assertEqual(3, event["事件"].other_hits)
        self.assertEqual(36, event["事件"].own_hits)
        self.assertAlmostEqual(3 / 39, event["事件"].risk)
        self.assertNotIn(report.NO_ROUTE, anchors)

    def test_full_report_from_zip_has_every_section(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            archive_path = Path(temp) / "collect-export-20261228-140305.zip"
            with zipfile.ZipFile(archive_path, "w") as archive:
                for path in SAMPLE.iterdir():
                    archive.write(path, f"logs/collect/{path.name}")
                # 导出 zip 里的其他 jsonl（旧格式，带会话前缀）不参与分析。
                archive.writestr("logs/route-samples.jsonl", "WIN-01 · {\"route\":\"skip\"}\n")
            output = Path(temp) / "report.md"
            self.assertEqual(0, report.main([str(archive_path), "-o", str(output)]))
            text = output.read_text(encoding="utf-8")
        for heading in ("## 1. 数据概况", "## 2. 每个路由的 OCR 耗时", "## 3. 跳转表", "## 4. 每个路由的锚点文字候选", "## 5. 预估收益（估算）",
                        "## 6. 帧循环时间拆分", "## 7. 跳转表（动作 → 动作后第一个有路由的帧）", "## 8. 点击后等待（settle 记录）",
                        "## 9. 输入与抓帧耗时（in / cap）"):
            self.assertIn(heading, text)
        self.assertIn("frame 记录：138 条；action 记录：132 条", text)
        self.assertIn("| skip | skip | 检测到跳过按钮 | 33 | shared-confirmation | 100.0% | - | 可信 |", text)
        self.assertIn("这是估算，不是实测", text)
        self.assertIn("目标路由没有整屏 OCR 帧", text)

    def test_reads_v1_and_v2_records_together(self) -> None:
        # 第 1 天是 v2（带 settle），第 2 天是 v1。
        self.assertEqual({1: 25, 2: 367}, dict(self.data.versions))
        self.assertEqual(120, len(self.data.settles))
        self.assertTrue(all(settle["v"] == 2 for settle in self.data.settles))

    def test_time_split_totals_and_first_frame_wait(self) -> None:
        split = report.build_time_split(self.data)
        self.assertEqual(138 * 812, split.wait)
        self.assertEqual(130, split.first_frames)
        self.assertEqual(130 * 812, split.first_wait)
        self.assertEqual(8, split.other_frames)
        self.assertEqual(138 * 74, split.route)
        self.assertAlmostEqual(sum(frame["ocr"] for frame in self.data.frames), split.ocr)

    def test_routed_jump_table_skips_frames_without_route(self) -> None:
        jumps = {jump.source: jump for jump in report.build_routed_jumps(self.data, keep_key_digits=False)}
        skip = jumps[("skip", "skip", "检测到跳过按钮")]
        self.assertEqual(33, skip.samples)
        self.assertEqual([("shared-confirmation", 33)], skip.ranked())
        self.assertEqual(1, report.median(skip.frame_index))
        event = jumps[("event-task", "event-task-#", "选择事件选项<value>")]
        self.assertEqual([("continue", 30), ("event-task", 3)], event.ranked())
        self.assertTrue(report.is_trusted_routed(skip, self.args))
        self.assertFalse(report.is_trusted_routed(event, self.args))

    def test_routed_jump_uses_a_later_frame_when_the_first_one_has_no_route(self) -> None:
        frames = [
            {"sid": "s", "run": "r", "seq": 2, "route": None, "prev": {"route": "a", "key": None, "action": "x", "seq": 1, "ms": 900, "n": 1}},
            {"sid": "s", "run": "r", "seq": 3, "route": "b", "prev": {"route": "a", "key": None, "action": "x", "seq": 1, "ms": 1800, "n": 2}},
            {"sid": "s", "run": "r", "seq": 5, "route": None, "prev": {"route": "b", "key": None, "action": "y", "seq": 3, "ms": 700, "n": 1}},
        ]
        data = report.Dataset(frames=frames)
        jumps = {jump.source: jump for jump in report.build_routed_jumps(data, keep_key_digits=False)}
        self.assertEqual([("b", 1)], jumps[("a", "-", "x")].ranked())
        self.assertEqual([2], jumps[("a", "-", "x")].frame_index)
        self.assertEqual([1800], jumps[("a", "-", "x")].milliseconds)
        self.assertEqual([(report.NO_ROUTED_FRAME, 1)], jumps[("b", "-", "y")].ranked())

    def test_settle_timeline_change_settle_and_end(self) -> None:
        # 提前结束：最后那一帧就是最后一张轮询帧；第 2 张已经和最后那一帧一样（第 5 项 < 2.5）。
        early = {"ams": 5, "waitMs": 515, "fms": 460, "fchg": [30.2, 1.4], "fcap": 60,
                 "polls": [[280, 3.1, None, 60, 30.0], [370, 28.0, 25.1, 60, 2.0], [460, 30.2, 1.4, 60, 0.0]]}
        timeline = report.settle_timeline(early, 8.0, 2.5)
        self.assertEqual((370, 430, 370, 430, 520, 460, 3), (
            timeline.change_ms, timeline.change_ready_ms, timeline.settled_ms, timeline.settled_ready_ms,
            timeline.end_ms, timeline.final_ms, timeline.polls))
        self.assertEqual(90, report.saving(timeline.end_ms, timeline.settled_ready_ms))
        # 等满、没有轮询（设定值太短）：最后那一帧变化了就算停稳，不省时间。
        short = {"ams": 3, "waitMs": 1865, "fms": 1068, "fchg": [37.7, None], "fcap": 800, "polls": []}
        timeline = report.settle_timeline(short, 8.0, 2.5)
        self.assertEqual((1068, 1068, 1868), (timeline.change_ms, timeline.settled_ms, timeline.end_ms))
        self.assertEqual(0, report.saving(timeline.end_ms, timeline.settled_ready_ms))
        # 第一张轮询帧已经变化，但没有第 5 项（另一来源的记录）、也没有上一张可比：只算开始变化。
        one_poll = {"ams": 3, "waitMs": 1865, "fms": 1068, "fchg": [5.0, 3.0], "fcap": 800, "polls": [[205, 37.7, None, 850]]}
        timeline = report.settle_timeline(one_poll, 8.0, 2.5)
        self.assertEqual(205, timeline.change_ms)
        self.assertIsNone(timeline.settled_ms)
        self.assertEqual(1868 - 1055, report.saving(timeline.end_ms, timeline.change_ready_ms))
        # 超时：没有最后那一帧，也没有 ams / waitMs 以外的东西。
        timeout = {"ams": None, "waitMs": 1200, "fms": None, "fchg": [None, None], "fcap": None, "polls": []}
        timeline = report.settle_timeline(timeout, 8.0, 2.5)
        self.assertIsNone(timeline.end_ms)
        self.assertEqual(0, report.saving(timeline.end_ms, timeline.change_ready_ms))

    def test_settle_section_numbers(self) -> None:
        text = report.build_report(self.data, self.args)
        self.assertIn("- 共 120 条；结果：early 60，full 57，passed 3；轮询结束原因：settled 60，deadline 60。", text)
        self.assertIn("- 等待过程截图：12 次等待存了截图，共 63 张；没存的原因：quota 108。", text)
        self.assertIn("停稳就结束可省 14.5 秒", text)
        self.assertIn("开始变化就结束可省 27.2 秒", text)
        self.assertIn("| skip | skip | 检测到跳过按钮 | 30 | 30 / 0 / 0 / 0 | 3 | 370 / 370 | 460 / 460（30） | 520 / 520 | 0.0 s | 2.7 s |", text)
        self.assertIn("| event-task | event-task-# | 选择事件选项<value> | 30 | 0 / 30 / 0 / 0 | 5 | 550 / 550 | 640 / 640（30） | 865 / 865 | 5.0 s | 7.7 s |", text)

    def test_v1_only_data_has_no_settle_section_rows(self) -> None:
        day2 = report.load([str(SAMPLE / "collect-20261227.jsonl")])
        self.assertEqual(0, len(day2.settles))
        text = report.build_report(day2, self.args)
        self.assertIn("## 8. 点击后等待（settle 记录）", text)
        self.assertIn("没有 settle 记录", text)

    def test_input_samples_split_the_click_into_segments(self) -> None:
        # 批次 W7：第 1 天（v2）的 120 次点击带 in；第 2 天（v1）的 action 没有 in。
        samples = report.input_samples(self.data)
        self.assertEqual(120, len(samples))
        self.assertEqual({"click"}, {sample.kind for sample in samples})
        first = samples[0]
        # 找窗口 801.1（读进程路径 797）；rest = call − sink = 801.4 − 801.3。
        self.assertEqual(801.1, first.segments["res"])
        self.assertAlmostEqual(0.1, first.segments["rest"], places=6)
        self.assertNotIn("fg", first.segments)  # fg 为 null（没走前台）：不算一段。
        self.assertAlmostEqual(0.1 + 0.0 + 801.1 + 0.2 + 0.1 + 0.0 + 0.1 + 0.2, first.total, places=6)
        self.assertEqual(797.0, first.win["path"])
        # 每 10 次有 1 次读进程路径只要 101 ms。
        self.assertEqual(12, sum(1 for sample in samples if sample.segments["res"] == 105.1))

    def test_capture_samples_per_source_and_backend(self) -> None:
        frames = report.frame_capture_samples(self.data)
        polls = report.poll_capture_samples(self.data)
        self.assertEqual(126, len(frames))
        self.assertEqual(435, len(polls))
        black = [sample for sample in frames if sample.backend == "BitBlt"]
        self.assertEqual(6, len(black))
        # BitBlt 帧：rest = tot − res − fb − grab − cvt = 158.6 − 109.2 − 41.5 − 4.0 − 3.5 = 0.4。
        self.assertAlmostEqual(0.4, black[0].segments["rest"], places=6)
        self.assertEqual(41.5, black[0].segments["fb"])
        self.assertEqual("first", frames[0].wake)
        self.assertEqual(812, frames[0].frame_wait)
        # 轮询帧的 wait 是抓帧循环空等，frame_wait 只有 frame 记录有。
        self.assertEqual(2.0, polls[0].wait)
        self.assertIsNone(polls[0].frame_wait)
        self.assertEqual({"res": 2.0, "grab": 45.0, "cvt": 9.0, "rest": 4.0}, polls[0].segments)

    def test_capture_sample_tolerates_missing_and_null_fields(self) -> None:
        self.assertIsNone(report.capture_sample(None))
        self.assertIsNone(report.capture_sample([1, 2]))
        sample = report.capture_sample({"be": "WindowsGraphicsCapture", "res": 1.0, "grab": None, "tot": 3.5})
        self.assertEqual({"res": 1.0, "rest": 2.5}, sample.segments)
        self.assertEqual("?", sample.wake)
        self.assertIsNone(sample.win)
        # 输入通道不提供细分（测试替身）：没有 sink，rest = 整个 call。
        data = report.Dataset(actions=[{"in": {"kind": "scroll", "via": None, "call": 12.5, "sink": None, "mark": 0.1,
                                               "win": None}}, {"in": None}])
        samples = report.input_samples(data)
        self.assertEqual(1, len(samples))
        self.assertEqual({"rest": 12.5, "mark": 0.1}, samples[0].segments)
        self.assertIsNone(samples[0].via)

    def test_timing_section_numbers(self) -> None:
        text = report.build_report(self.data, self.args)
        self.assertIn("- 带 in 的 action：120 条（click 120）；输入通道带细分的 120 条；发出方式：post 120。", text)
        self.assertIn("读了进程路径（pq ≥ 1）的 120 / 120 次，进程路径中位 / p90 797.0 / 797.0 ms", text)
        self.assertIn("| click | res（找窗口） | 120 | 801.1 / 801.1 | 87.8 s | 99.9% |", text)
        self.assertIn("| click | 合计 | 120 | 801.8 / 801.8 | 87.9 s | 100.0% |", text)
        self.assertIn("| 决策帧 | PrintWindow | 120 | now 119，first 1 | 805.2 / 805.2 | 797.0 / 797.0 | 0 / - | 38.5 / 38.5 | "
                      "9.1 / 9.1 | 0.4 / 0.4 | 853.2 / 853.2 | 3.0 / 3.0 |", text)
        self.assertIn("| 决策帧 | BitBlt | 6 | now 6 | 109.2 / 109.2 | 101.0 / 101.0 | 6 / 41.5 |", text)
        self.assertIn("| 轮询帧 | PrintWindow | 435 | now 435 | 2.0 / 2.0 | 0.0 / 0.0 | 0 / - | 45.0 / 45.0 | 9.0 / 9.0 | "
                      "4.0 / 4.0 | 60.0 / 60.0 | 2.0 / 2.0 |", text)
        self.assertIn("- 输入：最大的一段是 res（找窗口），120 次合计 87.8 s（其中读进程路径 87.3 s），占输入总耗时 87.9 s 的 99.9%；"
                      "去掉可省约 87.8 s。", text)
        # 决策帧：每帧按 min(帧等待 812, 找窗口) 算；样例里帧等待都比找窗口长，整段都算。
        self.assertIn("- 决策帧：抓帧里最大的一段是 res（找窗口），126 帧合计 93.1 s；按 min(帧等待, 这一段) 估算帧等待可省约 93.1 s"
                      "（全部帧等待 112.1 s 的 83.1%）。", text)
        self.assertIn("- 轮询帧：最大的一段是 grab（抓取），435 张合计 19.6 s，每张中位 45.0 ms。", text)
        self.assertIn("- 合计估算：输入 + 决策帧等待约可省 180.9 s（估算）。", text)

    def test_largest_segment_saving_is_bounded_by_the_frame_wait(self) -> None:
        # 抓帧开始得比消费者要帧早：找窗口 800 ms，但消费者只等了 300 ms，最多省 300 ms。
        data = report.Dataset(frames=[{"wait": 300, "cap": {"be": "PrintWindow", "wake": "idle", "res": 800.0, "grab": 40.0,
                                                            "cvt": 9.0, "tot": 850.0}}])
        text = report.build_report(data, self.args)
        self.assertIn("按 min(帧等待, 这一段) 估算帧等待可省约 0.3 s", text)

    def test_data_without_timing_fields_has_only_a_note(self) -> None:
        day2 = report.load([str(SAMPLE / "collect-20261227.jsonl")])
        text = report.build_report(day2, self.args)
        self.assertIn("## 9. 输入与抓帧耗时（in / cap）", text)
        self.assertIn("没有 in / cap 字段（批次 W7 之前采集的数据），这一节没有内容。", text)

    def test_region_estimate_model(self) -> None:
        args = report.parse_args([str(SAMPLE), "--det-fixed-ms", "0", "--region-overhead-ms", "0"])
        self.assertAlmostEqual(200 * 0.1 + 2 * 25, report.estimate_region_ms(200, 0.1, 2, 25, args))

    def test_missing_input_exits_with_2(self) -> None:
        stderr = io.StringIO()
        old = sys.stderr
        sys.stderr = stderr
        try:
            self.assertEqual(2, report.main([str(HERE / "does-not-exist.zip")]))
        finally:
            sys.stderr = old


if __name__ == "__main__":
    unittest.main()
