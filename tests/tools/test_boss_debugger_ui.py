"""Real, visible Tk integration smoke. Explicitly opt in; never connects to a game.

Run: python -m tests.tools.test_boss_debugger_ui --run-ui -v
Optional evidence directory: BOSS_DEBUGGER_UI_ARTIFACTS.
"""
from copy import deepcopy
import csv
import json
import os
from pathlib import Path
import sys
import tempfile
import threading
import time
import tkinter as tk
import unittest
from unittest.mock import patch

import cv2
import numpy as np

from tools.replay.hayabusa_editor import debugger
from tools.replay.hayabusa_editor.editor import Source

RUN_UI = "--run-ui" in sys.argv or os.environ.get("BOSS_DEBUGGER_UI_TESTS") == "1"


@unittest.skipUnless(RUN_UI, "Real Tk smoke is opt-in: run this module with --run-ui")
class BossDebuggerUiTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="boss-debugger-ui-")
        self.folder = Path(self.temporary.name)
        self.video = self.folder / "synthetic-not-for-game.avi"
        writer = cv2.VideoWriter(str(self.video), cv2.VideoWriter_fourcc(*"MJPG"), 10, (160, 100))
        self.assertTrue(writer.isOpened(), "MJPEG encoder required for the real video smoke")
        for index in range(16):
            image = np.full((100, 160, 3), (index * 13, 50 + index * 5, 150 - index * 7), np.uint8)
            cv2.rectangle(image, (40, 20), (120, 80), (220, 230, 245), 2)
            cv2.putText(image, str(index), (4, 14), cv2.FONT_HERSHEY_SIMPLEX, .4, (255, 255, 255), 1)
            writer.write(image)
        writer.release()
        self.timestamps = self.folder / "timestamps.csv"
        self.recorded_times = [1000 + index * .1 + (index // 4) * .04 for index in range(16)]
        with self.timestamps.open("w", encoding="utf-8", newline="") as stream:
            rows = csv.writer(stream)
            rows.writerow(["index", "monotonicSeconds"])
            rows.writerows(enumerate(self.recorded_times))
        self.state_patch = patch.object(debugger, "STATE", self.folder / "last-project.json")
        self.state_patch.start()
        self.addCleanup(self.state_patch.stop)
        self.error_patch = patch.object(debugger.messagebox, "showerror", side_effect=self._unexpected_dialog)
        self.error_patch.start()
        self.addCleanup(self.error_patch.stop)
        self.callback_errors = []
        self.root = tk.Tk()  # Deliberately visible, not a mocked/withdrawn root.
        self.root.report_callback_exception = lambda kind, value, _tb: self.callback_errors.append(f"{kind.__name__}: {value}")
        self.app = debugger.BossDebugger(self.root)
        self.app.output_root.set(str(self.folder / "exports"))
        self._pump()
        self.assertTrue(self.root.winfo_ismapped(), "The integration test must exercise an actual mapped Tk window")

    def tearDown(self):
        if hasattr(self, "app"):
            self.app.dirty = False
            self.app.shutdown()
        elif hasattr(self, "root"):
            self.root.destroy()
        self.temporary.cleanup()

    def _unexpected_dialog(self, *args, **kwargs):
        raise AssertionError(f"Unexpected error dialog: {args!r}")

    def _pump(self, until=None, timeout=5):
        deadline = time.monotonic() + timeout
        while True:
            self.root.update_idletasks()
            self.root.update()
            self.assertEqual(self.callback_errors, [], "Tk callback errors must fail the smoke")
            if until is None or until():
                return
            if time.monotonic() >= deadline:
                self.fail("Timed out waiting for the UI operation")
            time.sleep(.01)

    def _invoke(self, text):
        pending = [self.root]
        found = []
        while pending:
            widget = pending.pop()
            pending.extend(widget.winfo_children())
            if widget.winfo_class() == "TButton" and widget.cget("text") == text:
                found.append(widget)
        self.assertEqual(len(found), 1, f"Expected one real UI button {text!r}")
        found[0].invoke()
        self._pump()

    def _draw_native_box(self):
        self._invoke("拖框标注")
        left, top, width, height = self.app.video_bounds
        x1, y1 = round(left + width * .25), round(top + height * .2)
        x2, y2 = round(left + width * .75), round(top + height * .8)
        self.app.canvas.event_generate("<ButtonPress-1>", x=x1, y=y1)
        self.app.canvas.event_generate("<B1-Motion>", x=x2, y=y2)
        self.app.canvas.event_generate("<ButtonRelease-1>", x=x2, y=y2)
        self._pump()
        box = self.app.current_annotations()[-1]
        for actual, expected in zip(box["xyxy"], [40, 20, 120, 80]):
            self.assertAlmostEqual(actual, expected, delta=1.1)
        self.assertIn("未审核", self.app.annotation_info.get())
        self._invoke("确认本帧标注")
        return box

    def _prediction_texts(self):
        return [self.app.canvas.itemcget(item, "text") for item in self.app.canvas.find_all()
                if self.app.canvas.type(item) == "text" and "s4_start " in self.app.canvas.itemcget(item, "text")]

    def test_visible_annotation_save_reload_export_and_detection_frame_identity(self):
        app = self.app
        app.mount(dict(kind="video", path=str(self.video), timestamps_path=str(self.timestamps)))
        self._pump()
        self.assertEqual((app.source.width, app.source.height, app.source.count), (160, 100, 16))
        train_id = app.current_source_id
        self.assertAlmostEqual(app.source.ts[4], 440, places=5)
        self.assertEqual(app._item("sources", train_id)["timestamps_path"], str(self.timestamps.resolve()))

        app.tabs.select(1)
        app.boss_name.set("测试 Boss")
        self._invoke("新增 Boss")
        app.move_name.set("测试起手，非实战规则")
        app.move_class.set("s4_start")
        self._invoke("新增招式")
        move_id = app.project["moves"][0]["id"]
        for delay, action in [(100, "FlipDown"), (250, "FlipUp")]:
            app.move_delay.set(str(delay))
            app.move_action.set(action)
            app.move_hold.set("25")
            self._invoke("新增步骤")
        self.assertEqual(len(app.project["moves"][0]["steps"]), 2)

        app.tabs.select(app.annotation_page)
        app.group_name.set("independent-episode-train")
        app.source_split.set("train")
        app.range_start.set("0")
        app.range_end.set("8")
        self._invoke("更新片段")
        app.seek(0)
        self._pump()
        first_box = self._draw_native_box()
        self.assertEqual(first_box["move_id"], move_id)
        app.seeker.set(1)
        self._pump()
        self.assertEqual(app.index, 1)
        self.assertEqual(app.current_annotations(), [])
        self.assertEqual(app.annotation_list.get_children(), ())
        self._invoke("确认本帧标注")  # Explicit empty negative.
        app.seek(0)
        self._pump()
        self.assertEqual(len(app.annotation_list.get_children()), 1)

        app.group_name.set("independent-episode-val")
        app.source_split.set("val")
        app.range_start.set("8")
        app.range_end.set("16")
        self._invoke("另建片段")
        val_id = app.current_source_id
        self.assertNotEqual(val_id, train_id)
        self.assertEqual(app.index, 8)
        self.assertEqual(app._item("sources", val_id)["timestamps_path"], str(self.timestamps.resolve()))
        self.assertAlmostEqual(app.source.ts[8], 880, places=5)
        self._draw_native_box()
        app.seek(9)
        self._pump()
        self._invoke("确认本帧标注")

        app.project_path = self.folder / "saved-project.json"
        self._invoke("保存工程")
        expected = deepcopy(app.project)
        app.project["bosses"][0]["name"] = "unsaved mutation"
        app.load_project_path(app.project_path)
        self._pump()
        self.assertEqual(app.project, expected)
        self.assertTrue(all(source["timestamps_path"] == str(self.timestamps.resolve()) for source in app.project["sources"]))
        self.assertAlmostEqual(app.source.ts[4], 440, places=5)
        app.mount_project_source(val_id)
        self._pump()
        self.assertAlmostEqual(app.source.ts[8], 880, places=5)
        app.mount_project_source(train_id)
        self._pump()
        self.assertEqual((app.index, len(app.current_annotations())), (0, 1))

        app.tabs.select(app.model_page)
        self._invoke("导出标注数据集")
        self._pump(until=lambda: app.last_dataset is not None and app.last_dataset.is_file())
        manifest = json.loads((app.last_dataset.parent / "manifest.json").read_text(encoding="utf-8"))
        self.assertEqual(manifest["class_names"], ["s4_start"])
        self.assertEqual(len(manifest["frames"]), 4)
        self.assertEqual({r["split"] for r in manifest["frames"]}, {"train", "val"})
        self.assertEqual(sum(r["boxes"] == 0 for r in manifest["frames"]), 2)
        positive = next(row for row in manifest["frames"] if row["source_id"] == train_id and row["frame_index"] == 0)
        values = (app.last_dataset.parent / positive["label"]).read_text().split()
        self.assertEqual(values[0], "0")
        for actual, expected_value in zip(map(float, values[1:]), [.5, .5, .5, .6]):
            self.assertAlmostEqual(actual, expected_value, delta=.015)
        exported_image = cv2.imread(str(app.last_dataset.parent / positive["image"]))
        self.assertEqual(exported_image.shape[:2], (100, 160))

        app.tabs.select(app.model_page)
        wrong_source = dict(type="prediction", source_id=val_id, frame_index=0,
                            boxes=[dict(class_name="s4_start", confidence=.93, xyxy=[40, 20, 120, 80])])
        app._on_prediction(wrong_source)
        app._on_prediction(dict(wrong_source, source_id=train_id, frame_index=1))
        app.draw()
        self._pump()
        self.assertEqual(app._current_boxes(), [])
        self.assertEqual(self._prediction_texts(), [])
        self.assertEqual(app.detected_boxes.get_children(), ())
        app._on_prediction(dict(wrong_source, source_id=train_id, frame_index=0))
        self._pump()
        self.assertEqual(len(app._current_boxes()), 1)
        self.assertEqual(len(self._prediction_texts()), 1)
        self.assertEqual(len(app.detected_boxes.get_children()), 1)
        self.assertIn("FlipDown", app.plan_text.get("1.0", "end"))
        app.seek(2)
        self._pump()
        self.assertEqual(app._current_boxes(), [])
        self.assertEqual(self._prediction_texts(), [])
        self.assertEqual(app.detected_boxes.get_children(), ())

        app.seek(0)
        app._on_prediction(dict(wrong_source, source_id=train_id, frame_index=0,
                                boxes=[dict(class_name="shuriken", confidence=.94, xyxy=[40, 20, 120, 80])]))
        self._pump()
        app.detected_boxes.selection_set("0")
        before_unbound = deepcopy(app.project)
        with self.assertRaisesRegex(ValueError, "绑定|类别|映射"):
            app.accept_detection()
        self.assertEqual(app.project, before_unbound, "An unbound generic attack must not silently become the selected move's onset label")

        evidence = dict(window_mapped=bool(self.root.winfo_ismapped()), native_size=[160, 100],
                        synthetic_video_frames=16, bosses=len(app.project["bosses"]), moves=len(app.project["moves"]),
                        configured_steps=len(app.project["moves"][0]["steps"]), annotations=len(app.project["annotations"]),
                        exported_frames=4, exported_negatives=2, actual_game_inputs=0,
                        recorded_clock_ms_at_frame8=app.source.ts[8], nominal_clock_ms_at_frame8=800,
                        checked=["canvas drag", "explicit frame review", "train-val episode split", "save-reload",
                                 "native YOLO normalized boxes", "slider annotation frame", "prediction source-and-frame isolation",
                                 "nonuniform recorded timestamp inheritance across episode and save-reload"],
                        fixture_warning="Synthetic smoke only; offsets are not game recommendations.")
        if os.environ.get("BOSS_DEBUGGER_UI_ARTIFACTS"):
            destination = Path(os.environ["BOSS_DEBUGGER_UI_ARTIFACTS"])
            destination.mkdir(parents=True, exist_ok=True)
            (destination / "boss-debugger-ui-smoke.json").write_text(json.dumps(evidence, ensure_ascii=False, indent=2), encoding="utf-8")
        print(json.dumps(evidence, ensure_ascii=False))

    def test_late_dataset_export_cannot_change_replaced_project_settings(self):
        app = self.app
        app.weights_path.set("old-project-only.pt")
        app.dataset_path.set(str(self.folder / "old-dataset.yaml"))
        app.model_size.set("640")
        app.model_epochs.set("7")
        app.endpoint.set("http://127.0.0.1:19999")
        app.inference_rows[("old-source", 1)] = dict(boxes=[])
        entered, release, callback_finished = threading.Event(), threading.Event(), threading.Event()
        self.addCleanup(release.set)
        original_callback = app._dataset_exported

        def track_callback(*args, **kwargs):
            try:
                return original_callback(*args, **kwargs)
            finally:
                callback_finished.set()

        def delayed_export(_snapshot, destination):
            entered.set()
            if not release.wait(5):
                raise RuntimeError("Controlled export was not released by the smoke")
            return dict(dataset_yaml=str(Path(destination) / "dataset.yaml"), class_names=["old_start"], frames=[])

        replacement = self.folder / "empty-new-project.json"
        debugger.project_data.save_project(replacement, debugger.project_data.new_project("Fresh project"))
        with patch.object(debugger.project_data, "export_yolo", side_effect=delayed_export), \
                patch.object(app, "_dataset_exported", side_effect=track_callback):
            self._invoke("导出标注数据集")
            self._pump(until=entered.is_set)
            previous_generation = app.project_generation
            app.load_project_path(replacement)
            self._pump()
            self.assertGreater(app.project_generation, previous_generation)
            self.assertEqual(app.weights_path.get(), "")
            self.assertEqual(app.dataset_path.get(), "")
            self.assertEqual(app.model_size.get(), "960")
            self.assertEqual(app.model_epochs.get(), "40")
            self.assertEqual(app.endpoint.get(), "http://127.0.0.1:17863")
            self.assertEqual(app.inference_rows, {})
            self.assertFalse(app.dirty, "Default-setting reset on load must not introduce dirty state")
            app.dataset_path.set(str(self.folder / "new-project-dataset.yaml"))
            app.weights_path.set("new-project-model.pt")
            app._write_settings()
            expected_project = deepcopy(app.project)
            expected_dataset = app.dataset_path.get()
            expected_weights = app.weights_path.get()
            release.set()
            self._pump(until=callback_finished.is_set)
            self.assertEqual(app.project, expected_project)
            self.assertEqual(app.dataset_path.get(), expected_dataset)
            self.assertEqual(app.weights_path.get(), expected_weights)
            self.assertTrue(app.dirty, "A previous project's completion must not clear current edits")


class RecordedTimestampSourceTests(unittest.TestCase):
    def test_invalid_timestamps_reject_source_and_close_video_handle(self):
        with tempfile.TemporaryDirectory(prefix="boss-source-clock-") as directory:
            folder = Path(directory)
            video = folder / "clock-fixture.avi"
            writer = cv2.VideoWriter(str(video), cv2.VideoWriter_fourcc(*"MJPG"), 10, (80, 60))
            self.assertTrue(writer.isOpened())
            for color in [30, 90, 150]:
                writer.write(np.full((60, 80, 3), color, np.uint8))
            writer.release()
            timestamps = folder / "invalid.csv"
            for name, values in [("count mismatch", [10, 10.1]),
                                 ("duplicate timestamp", [10, 10, 10.2]),
                                 ("nonfinite timestamp", [10, float("nan"), 10.2])]:
                with self.subTest(name=name):
                    with timestamps.open("w", encoding="utf-8", newline="") as stream:
                        rows = csv.writer(stream)
                        rows.writerow(["monotonicSeconds"])
                        rows.writerows([[value] for value in values])
                    capture = cv2.VideoCapture(str(video))
                    self.assertTrue(capture.isOpened())
                    try:
                        with patch("tools.replay.hayabusa_editor.editor.cv2.VideoCapture", return_value=capture):
                            with self.assertRaisesRegex(ValueError, "时标"):
                                Source(dict(kind="video", path=str(video), timestamps_path=str(timestamps)))
                        self.assertFalse(capture.isOpened(), "A failed source constructor must release its native video handle")
                    finally:
                        capture.release()


if __name__ == "__main__":
    if "--run-ui" in sys.argv:
        sys.argv.remove("--run-ui")
    unittest.main()
