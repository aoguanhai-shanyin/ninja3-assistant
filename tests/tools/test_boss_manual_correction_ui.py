"""Opt-in visible Tk pointer tests; synthetic coordinates, never game input.

Run: python -m tests.tools.test_boss_manual_correction_ui --run-ui -v
"""
from copy import deepcopy
import hashlib
import json
import os
import sys
import unittest
from unittest.mock import patch

from tests.tools import test_boss_video_commands_ui as video_ui
from tools.replay.hayabusa_editor.motion_preview import simulate


RUN_UI = "--run-ui" in sys.argv or os.environ.get("BOSS_DEBUGGER_UI_TESTS") == "1"


@unittest.skipUnless(RUN_UI, "Real Tk smoke is opt-in: run this module with --run-ui")
class BossManualCorrectionUiTests(unittest.TestCase):
    tearDown = video_ui.BossVideoCommandsUiTests.tearDown
    _pump = video_ui.BossVideoCommandsUiTests._pump
    _invoke = video_ui.BossVideoCommandsUiTests._invoke
    _unexpected_dialog = video_ui.BossVideoCommandsUiTests._unexpected_dialog
    _mount_and_add_move = video_ui.BossVideoCommandsUiTests._mount_and_add_move
    _plan = video_ui.BossVideoCommandsUiTests._plan
    _steps = video_ui.BossVideoCommandsUiTests._steps
    _anchor_and_origin = video_ui.BossVideoCommandsUiTests._anchor_and_origin
    _body_native_center = video_ui.BossVideoCommandsUiTests._body_native_center
    _evidence = video_ui.BossVideoCommandsUiTests._evidence

    def setUp(self):
        video_ui.BossVideoCommandsUiTests.setUp(self)
        for target in ("tools.replay.hayabusa_editor.model_jobs.start_job",
                       "tools.replay.hayabusa_editor.model_jobs.DetectionSession",
                       "tools.replay.hayabusa_editor.manual_correction.subprocess.run"):
            blocked = patch(target, side_effect=AssertionError("Correction smoke must not run models or a Worker"))
            blocked.start()
            self.addCleanup(blocked.stop)

    def _screen(self, native):
        left, top, width, height = self.app.video_bounds
        return round(left + native[0] * width / self.app.source.width), round(top + native[1] * height / self.app.source.height)

    def _center(self, tag):
        items = [item for item in self.app.canvas.find_withtag(tag) if self.app.canvas.type(item) == "oval"]
        self.assertEqual(len(items), 1, f"One visible {tag} point is required")
        x1, y1, x2, y2 = self.app.canvas.coords(items[0])
        return round((x1 + x2) / 2), round((y1 + y2) / 2)

    def _drag(self, start, end):
        self.app.canvas.event_generate("<ButtonPress-1>", x=start[0], y=start[1])
        self.app.canvas.event_generate("<B1-Motion>", x=end[0], y=end[1])
        self.app.canvas.event_generate("<ButtonRelease-1>", x=end[0], y=end[1])
        self._pump()

    def _mark(self, frame, native):
        self.app.seek(frame)
        self._invoke("标记当前角色")
        point = self._screen(native)
        self._drag(point, point)
        return next(row for row in self._plan()["observations"] if row["frame_index"] == frame)

    def test_pointer_drag_changes_origin_and_command_time_recomputes_motion_and_roundtrips(self):
        app = self.app
        _source, move = self._mount_and_add_move()
        self._anchor_and_origin(3)
        app.seek(5)
        self._invoke("跳跃")
        app.seek(10)
        self._invoke("下翻")
        app.seek(3)
        self.assertTrue(app.drag_corrections.get())
        self._drag(self._center("motion/body"), self._screen((65, 57)))
        for name, expected in (("x", 65), ("y", 57)):
            self.assertAlmostEqual(self._plan()["origin"][name], expected, delta=1.1)
        before_steps, before_parameters = deepcopy(self._steps(move)), deepcopy(self._plan()["parameters"])
        before_rows = deepcopy(app.motion_rows)
        node = self._center("motion:step:0")
        app.canvas.event_generate("<ButtonPress-1>", x=node[0], y=node[1])
        app.canvas.event_generate("<B1-Motion>", x=node[0]+20, y=node[1]+20)
        self._pump()
        app.canvas.focus_force()
        self.root.event_generate("<Escape>")
        self._pump()
        app.canvas.event_generate("<ButtonRelease-1>", x=node[0]+20, y=node[1]+20)
        self._pump()
        self.assertIsNone(app.correction_drag)
        self.assertEqual(self._steps(move), before_steps)
        projection = deepcopy(app.motion_projection)
        target_x = round(projection["start_x"] + projection["direction"] * projection["spread"] * 400 / projection["end_ms"])
        expected = round((target_x - projection["start_x"]) / (projection["direction"] * projection["spread"]) * projection["end_ms"])
        self._drag(self._center("motion:step:0"), (target_x, node[1]+35))
        self.assertEqual(self._steps(move)[0]["offset_ms"], expected)
        self.assertEqual(self._steps(move)[1], before_steps[1])
        self.assertEqual(self._plan()["parameters"], before_parameters, "Dragging a command must not invent a height or physics value")
        self.assertNotEqual(app.motion_rows, before_rows)
        after_300 = next(row for row in app.motion_rows if row["ms"] == 300)
        before_300 = next(row for row in before_rows if row["ms"] == 300)
        self.assertNotEqual(after_300["y"], before_300["y"])
        app.project_path = self.folder / "manual-correction.json"
        self._invoke("保存工程")
        saved = deepcopy(app.project)
        app.load_project_path(app.project_path)
        self._pump()
        self.assertEqual(app.project, saved)
        self.assertEqual(self._steps(move)[0]["offset_ms"], expected)
        self._evidence("manual-drag", origin=self._plan()["origin"], offset_ms=expected,
                       checked=["mapped Tk", "real blue/yellow point drag", "Esc cancellation", "canonical steps and simulation changed", "save/reload"])

    def test_real_observation_clicks_and_body_drag_fit_known_motion_and_invalid_fit_preserves_parameters(self):
        app = self.app
        _source, move = self._mount_and_add_move()
        self._anchor_and_origin(2)
        app.seek(3)
        self._invoke("跳跃")
        original = deepcopy(self._plan())
        truth = deepcopy(original)
        truth["parameters"].update(jump_speed=145, gravity=320)
        for frame in (4, 5, 6, 7, 8):
            ms = app.source.ts[frame] - app.source.ts[2]
            point = simulate(truth, self._steps(move), [ms], 160, 100)[0]
            observed = self._mark(frame, (point["x"], point["y"]))
            self.assertEqual(observed["frame_index"], frame)
            self.assertAlmostEqual(observed["y"], point["y"], delta=1.1)
        self.assertEqual(len(self._plan()["observations"]), 5)
        app.seek(6)
        actual = next(row for row in self._plan()["observations"] if row["frame_index"] == 6)
        self._drag(self._center("motion/body"), self._screen((actual["x"], actual["y"])))
        self.assertEqual(len(self._plan()["observations"]), 5, "Dragging updates this frame instead of duplicating it")
        app.fit_choice.set("跳速与重力")
        self._invoke("拟合并应用")
        fitted = self._plan()
        self.assertAlmostEqual(fitted["parameters"]["jump_speed"], 145, delta=4)
        self.assertAlmostEqual(fitted["parameters"]["gravity"], 320, delta=15)
        self.assertLess(fitted["calibration"]["rmse_after"], fitted["calibration"]["rmse_before"])
        self.assertEqual(self._steps(move), [dict(offset_ms=100, action="Jump", hold_ms=25)])
        held_out = app.source.ts[9] - app.source.ts[2]
        self.assertAlmostEqual(simulate(fitted, self._steps(move), [held_out], 160, 100)[0]["y"],
                               simulate(truth, self._steps(move), [held_out], 160, 100)[0]["y"], delta=1.5)
        before = deepcopy(fitted["parameters"])
        app.project_path = self.folder / "fitted-observations.json"
        self._invoke("保存工程")
        saved = deepcopy(app.project)
        app.load_project_path(app.project_path)
        self._pump()
        self.assertEqual(app.project, saved)
        self.assertEqual(len(self._plan()["observations"]), 5)
        app.seek(5)
        self._invoke("此帧为招式起手")
        self.assertEqual(self._plan().get("observations", []), [])
        app.fit_choice.set("跳跃初速")
        with patch("tools.replay.hayabusa_editor.debugger.messagebox.showerror") as error:
            self._invoke("拟合并应用")
        error.assert_called_once()
        self.assertEqual(self._plan()["parameters"], before)
        self._evidence("manual-fit", parameters=before, calibration=fitted["calibration"],
                       checked=["real current-frame observation clicks", "real body drag", "five distinct native samples", "known synthetic fit and held-out frame", "anchor clears stale samples", "invalid fit preserves parameters"])

    def test_drag_frame_source_isolation_and_export_freezes_current_corrections(self):
        app = self.app
        source, move = self._mount_and_add_move()
        self._anchor_and_origin(2)
        app.seek(5)
        self._invoke("跳跃")
        app.seek(4)
        self._invoke("标记当前角色")
        start = self._screen((80, 40))
        app.canvas.event_generate("<ButtonPress-1>", x=start[0], y=start[1])
        self._pump()
        self.assertIsNotNone(app.correction_drag)
        app.seek(5)
        app.canvas.event_generate("<ButtonRelease-1>", x=start[0], y=start[1])
        self._pump()
        self.assertEqual(self._plan().get("observations", []), [], "A pointer released on another frame cannot annotate the previous frame")
        app.seek(4)
        self._invoke("标记当前角色")
        app.canvas.event_generate("<ButtonPress-1>", x=start[0], y=start[1])
        self._pump()
        first_plan = deepcopy(self._plan())
        second_video = self.folder / "second-source.avi"
        second_video.write_bytes(self.video.read_bytes())
        app.mount(dict(kind="video", path=str(second_video), timestamps_path=str(self.timestamps)))
        self._pump()
        app.canvas.event_generate("<ButtonRelease-1>", x=start[0], y=start[1])
        self._pump()
        self.assertIsNone(self._plan())
        self.assertEqual(app._item("sources", source)["motion_plan"], first_plan)
        app.mount_project_source(source)
        self._pump()
        model = self.folder / "synthetic-detector.onnx"
        model.write_bytes(b"export-only fixture, never loaded as a model")
        self.assertEqual(app.weights_path.get(), "")
        with patch("tools.replay.hayabusa_editor.manual_correction.filedialog.askopenfilename", return_value=str(model)) as choose:
            self._invoke("导出本招规则")
        choose.assert_called_once()
        exported = app._require_runtime_profile()
        profile = json.loads(exported.read_text(encoding="utf-8"))
        self.assertEqual(profile["moves"][0]["steps"], self._steps(move))
        self.assertEqual(profile["moves"][0]["motion"]["parameters"], self._plan()["parameters"])
        self.assertEqual(profile["model"]["sha256"], hashlib.sha256(model.read_bytes()).hexdigest())
        self._plan()["parameters"]["jump_speed"] += 1
        app._changed()
        with self.assertRaisesRegex(ValueError, "已改变"):
            app._require_runtime_profile()
        self.assertEqual(json.loads(exported.read_text(encoding="utf-8")), profile)
        self._evidence("manual-export-isolation", profile_steps=profile["moves"][0]["steps"],
                       checked=["cross-frame drag rejected", "cross-source drag rejected", "file picker export", "frozen current correction snapshot", "stale profile rejected"])


if __name__ == "__main__":
    if "--run-ui" in sys.argv:
        sys.argv.remove("--run-ui")
    unittest.main()
