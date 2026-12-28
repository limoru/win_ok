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
        for heading in ("## 1. 数据概况", "## 2. 每个路由的 OCR 耗时", "## 3. 跳转表", "## 4. 每个路由的锚点文字候选", "## 5. 预估收益（估算）"):
            self.assertIn(heading, text)
        self.assertIn("frame 记录：138 条；action 记录：132 条", text)
        self.assertIn("| skip | skip | 检测到跳过按钮 | 33 | shared-confirmation | 100.0% | - | 可信 |", text)
        self.assertIn("这是估算，不是实测", text)
        self.assertIn("目标路由没有整屏 OCR 帧", text)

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
