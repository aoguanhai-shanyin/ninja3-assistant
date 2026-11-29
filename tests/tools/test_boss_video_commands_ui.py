"""Visible Tk tests for video-timed command editing; no model/game connection.

Run explicitly: python -m tests.tools.test_boss_video_commands_ui --run-ui -v
Optional evidence folder: BOSS_DEBUGGER_UI_ARTIFACTS.
"""
from copy import deepcopy
import json
import math
import os
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

from tests.tools import test_boss_debugger_ui as base_ui


RUN_UI = "--run-ui" in sys.argv or os.environ.get("BOSS_DEBUGGER_UI_TESTS") == "1"


@unittest.skipUnless(RUN_UI, "Real Tk smoke is opt-in: run this module with --run-ui")
class BossVideoCommandsUiTests(unittest.TestCase):
    # Reuse only fixtures/helpers, not the former test class's test methods.
    tearDown = base_ui.BossDebuggerUiTests.tearDown
    _pump = base_ui.BossDebuggerUiTests._pump
    _invoke = base_ui.BossDebuggerUiTests._invoke
    _unexpected_dialog = base_ui.BossDebuggerUiTests._unexpected_dialog

    def setUp(self):
        self.no_live = patch("tools.replay.hayabusa_editor.live_session.ControlClient",
                             side_effect=AssertionError("Video command smoke must never connect to a game"))
        self.no_live.start()
        self.addCleanup(self.no_live.stop)
        base_ui.BossDebuggerUiTests.setUp(self)

    def _mount_and_add_move(self):
        app = self.app
        app.mount(dict(kind="video", path=str(self.video), timestamps_path=str(self.timestamps)))
        self._pump()
        app.tabs.select(1)
        app.boss_name.set("合成运动测试 Boss")
        self._invoke("新增 Boss")
        app.move_name.set("合成四式，非实战参数")
        app.move_class.set("s4_start")
        self._invoke("新增招式")
        move = app.project["moves"][0]
        app.video_move_choice.set(f'{move["id"]} · {move["name"]}')
        app.video_move_picker.event_generate("<<ComboboxSelected>>")
        self._pump()
        app.tabs.select(app.annotation_page)
        return app.current_source_id, move["id"]

    def _plan(self):
        return self.app._item("sources", self.app.current_source_id).get("motion_plan")

    def _steps(self, move_id):
        return self.app._item("moves", move_id)["steps"]

    def _anchor_and_origin(self, frame, native=(75, 60)):
        app = self.app
        app.seek(frame)
        self._invoke("此帧为招式起手")
        self._invoke("点选起始角色")
        self.assertEqual(app.index, frame)
        left, top, width, height = app.video_bounds
        x = round(left + native[0] * width / app.source.width)
        y = round(top + native[1] * height / app.source.height)
        app.canvas.event_generate("<ButtonPress-1>", x=x, y=y)
        app.canvas.event_generate("<ButtonRelease-1>", x=x, y=y)
        self._pump()
        self.assertFalse(app.motion_origin_armed)
        for key, expected in zip(("x", "y"), native):
            self.assertAlmostEqual(self._plan()["origin"][key], expected, delta=1.1)
        # Explicit synthetic simulation parameters, never a claim of game physics.
        self._plan()["parameters"].update(rope_y=60, jump_speed=120, gravity=300, flip_ms=200,
                                          drop_speed=180, horizontal_speed=0, initial_vy=0, reaction_ms=0)
        app._redraw_motion()
        self._pump()

    def _body_native_center(self):
        app = self.app
        bodies = app.canvas.find_withtag("motion/body")
        self.assertEqual(len(bodies), 1)
        x1, y1, x2, y2 = app.canvas.coords(bodies[0])
        left, top, width, height = app.video_bounds
        return (((x1 + x2) / 2 - left) * app.source.width / width,
                ((y1 + y2) / 2 - top) * app.source.height / height)

    def _command_rectangle(self, index):
        app = self.app
        items = [item for item in app.timeline.find_withtag(f"command:{index}")
                 if app.timeline.type(item) == "rectangle"]
        self.assertEqual(len(items), 1)
        return app.timeline.coords(items[0])

    def _click_marker(self, index):
        left, top, right, bottom = self._command_rectangle(index)
        x, y = round((left + right) / 2), round((top + bottom) / 2)
        self.app.timeline.event_generate("<ButtonPress-1>", x=x, y=y)
        self.app.timeline.event_generate("<ButtonRelease-1>", x=x, y=y)
        self._pump()

    def _evidence(self, name, **payload):
        payload.update(window_mapped=bool(self.root.winfo_ismapped()), actual_game_inputs=0,
                       fixture_warning="Synthetic video and physics parameters, not game recommendations.")
        if os.environ.get("BOSS_DEBUGGER_UI_ARTIFACTS"):
            directory = Path(os.environ["BOSS_DEBUGGER_UI_ARTIFACTS"])
            directory.mkdir(parents=True, exist_ok=True)
            (directory / f"boss-video-commands-{name}.json").write_text(
                json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
        print(json.dumps(payload, ensure_ascii=False))

    def test_time_spread_reveals_motion_without_inventing_horizontal_displacement(self):
        app = self.app
        self._mount_and_add_move()
        self._anchor_and_origin(3)
        for frame, title in ((5, "跳跃"), (8, "下翻")):
            app.seek(frame)
            self._invoke(title)
        app.seek(6)
        self._pump()
        original_project, original_rows = deepcopy(app.project), deepcopy(app.motion_rows)
        self.assertEqual(len({row["x"] for row in original_rows}), 1, "The simulated character remains horizontally fixed")
        path = app.canvas.coords(app.canvas.find_withtag("motion/path")[0])
        self.assertGreater(max(path[::2])-min(path[::2]), 20, "Default display must spread successive actions over time")
        self.assertGreater(max(path[1::2])-min(path[1::2]), 2)
        caption = app.canvas.itemcget(app.canvas.find_withtag("motion/caption")[0], "text")
        self.assertIn("时间 →", caption)
        self.assertIn("非横向位移", caption)
        actual_body = self._body_native_center()
        self.assertAlmostEqual(actual_body[0], 75, delta=1.1)
        app.motion_time_spread.set(False)
        app._redraw_motion()
        self._pump()
        spatial_path = app.canvas.coords(app.canvas.find_withtag("motion/path")[0])
        self.assertAlmostEqual(max(spatial_path[::2])-min(spatial_path[::2]), 0)
        self.assertEqual(app.project, original_project)
        self.assertEqual(app.motion_rows, original_rows)
        self.assertEqual(self._body_native_center(), actual_body)
        app.motion_time_spread.set(True)
        self._plan()["origin"]["x"] = 140
        app._redraw_motion()
        self._pump()
        leftward = app.canvas.coords(app.canvas.find_withtag("motion/path")[0])
        self.assertLess(leftward[-2], leftward[0], "Use the available left side when the origin is near the right edge")
        caption = app.canvas.itemcget(app.canvas.find_withtag("motion/caption")[0], "text")
        self.assertIn("← 时间", caption)
        self._evidence("time-spread", unchanged_horizontal_speed=0, spread_pixels=max(path[::2])-min(path[::2]),
                       checked=["time projection reveals fixed-x motion", "physical body/rows unchanged", "spatial toggle", "leftward time direction"])

    def test_nonzero_anchor_real_clock_continuous_motion_shift_and_save(self):
        app = self.app
        source_id, move_id = self._mount_and_add_move()
        self._anchor_and_origin(3)
        self.assertEqual(self._plan()["anchor_frame"], 3)
        self.assertEqual(self._plan()["anchor_basis"], "manual")
        body_at_anchor = self._body_native_center()
        for actual, expected in zip(body_at_anchor, (75, 60)):
            self.assertAlmostEqual(actual, expected, delta=1.1)
        for frame, title in ((5, "跳跃"), (8, "下翻")):
            app.seek(frame)
            self._invoke(title)
        expected_offsets = [round(app.source.ts[frame] - app.source.ts[3]) for frame in (5, 8)]
        self.assertEqual(expected_offsets, [240, 580])
        self.assertEqual([s["offset_ms"] for s in self._steps(move_id)], expected_offsets)
        self.assertNotEqual(expected_offsets, [(5 - 3) * 100, (8 - 3) * 100], "Irregular source clock must drive command timing")
        before_rows = deepcopy(app.motion_rows)
        self.assertGreater(len(before_rows), 10)
        self.assertTrue(all(a["ms"] < b["ms"] for a, b in zip(before_rows, before_rows[1:])))
        self.assertTrue(all(math.isfinite(row[key]) for row in before_rows for key in ("ms", "x", "y")))
        self.assertGreater(max(row["y"] for row in before_rows) - min(row["y"] for row in before_rows), 2)
        self.assertLess(max(math.hypot(b["x"]-a["x"], b["y"]-a["y"]) for a, b in zip(before_rows, before_rows[1:])), 15,
                        "The synthetic multi-action path must remain continuous, without a new teleport at every command")
        self.assertEqual(len(app.canvas.find_withtag("motion/path")), 1)
        self.assertEqual(len(app.canvas.find_withtag("motion/node")), 2)
        old_step_x = self._command_rectangle(0)[0]
        old_height_curve = app.timeline.coords(app.timeline.find_withtag("motion/height")[0])

        app.seek(4)
        self._invoke("此帧为招式起手")
        self.assertEqual(self._plan()["anchor_frame"], 4)
        self.assertEqual([s["offset_ms"] for s in self._steps(move_id)], expected_offsets)
        delta_ms = app.source.ts[4] - app.source.ts[3]
        start, end = app._timeline_span()
        delta_x = delta_ms * (app.timeline.winfo_width() - 24) / (end - start)
        self.assertAlmostEqual(self._command_rectangle(0)[0] - old_step_x, delta_x, places=5)
        shifted_height_curve = app.timeline.coords(app.timeline.find_withtag("motion/height")[0])
        self.assertAlmostEqual(shifted_height_curve[0] - old_height_curve[0], delta_x, places=5)
        self.assertAlmostEqual(shifted_height_curve[1], old_height_curve[1], places=5)
        original_by_ms = {row["ms"]: row for row in before_rows}
        for row in app.motion_rows:
            if row["ms"] in original_by_ms:
                self.assertAlmostEqual(row["x"], original_by_ms[row["ms"]]["x"], places=5)
                self.assertAlmostEqual(row["y"], original_by_ms[row["ms"]]["y"], places=5)

        # The shifted marker now lies between saved frames; merely selecting it
        # must not quantize/rewrite its existing delay to the next saved frame.
        before_click = deepcopy(self._steps(move_id))
        self._click_marker(0)
        self.assertEqual(self._steps(move_id), before_click)
        app.seek(4)
        app._on_prediction(dict(type="prediction", source_id=source_id, frame_index=4,
            boxes=[dict(class_name="s4_start", confidence=.91, xyxy=[40, 20, 120, 80])]))
        self._pump()
        self.assertEqual(len(app.canvas.find_withtag("yolo/box")), 1)
        cached_prediction = deepcopy(app.inference_rows)
        cached_motion = deepcopy(app.motion_rows)
        app.show_yolo.set(False)
        app.draw()
        self._pump()
        self.assertEqual(app.canvas.find_withtag("yolo/box"), ())
        self.assertEqual(app.inference_rows, cached_prediction)
        self.assertEqual(app.motion_rows, cached_motion)
        app.show_yolo.set(True)
        app.draw()
        self._pump()
        self.assertEqual(len(app.canvas.find_withtag("yolo/box")), 1)
        app.show_motion.set(False)
        app._redraw_motion()
        self._pump()
        self.assertEqual(app.canvas.find_withtag("motion/path"), ())
        self.assertEqual(app.canvas.find_withtag("motion/body"), ())
        self.assertEqual(app.motion_rows, cached_motion)
        app.show_motion.set(True)
        app._redraw_motion()
        self._pump()

        app.project_path = self.folder / "video-command-project.json"
        self._invoke("保存工程")
        saved = deepcopy(app.project)
        app.load_project_path(app.project_path)
        self._pump()
        self.assertEqual(app.project, saved)
        self.assertEqual(self._plan()["anchor_frame"], 4)
        self.assertEqual([s["offset_ms"] for s in self._steps(move_id)], expected_offsets)
        app.seek(4)
        self._pump()
        for actual, expected in zip(self._body_native_center(), body_at_anchor):
            self.assertAlmostEqual(actual, expected, delta=1.1)
        self._evidence("clock-shift-save", anchor_frame=4, offsets=expected_offsets,
                       shifted_by_ms=delta_ms, continuous_samples=len(app.motion_rows),
                       body_at_anchor=body_at_anchor, checked=["mapped window", "nonuniform clock", "native origin click",
                       "multiple actions continuous path", "anchor translation", "marker click does not retime",
                       "YOLO/motion toggle leaves data unchanged", "save/reload"])

    def test_timeline_drag_delete_and_source_isolation(self):
        app = self.app
        first_source, move_id = self._mount_and_add_move()
        self._anchor_and_origin(2)
        for frame, title in ((4, "跳跃"), (8, "下翻")):
            app.seek(frame)
            self._invoke(title)
        original_second = deepcopy(self._steps(move_id)[1])
        left, top, right, bottom = self._command_rectangle(0)
        app.timeline.event_generate("<ButtonPress-1>", x=round((left + right) / 2), y=round((top + bottom) / 2))
        self._pump()
        target = round(app._time_x(app.source.ts[6]))
        app.timeline.event_generate("<B1-Motion>", x=target, y=26)
        app.timeline.event_generate("<ButtonRelease-1>", x=target, y=26)
        self._pump()
        expected = round(app.source.ts[6] - app.source.ts[2])
        self.assertEqual(self._steps(move_id)[0]["offset_ms"], expected)
        self.assertEqual(self._steps(move_id)[1], original_second)
        self.assertEqual(app.video_step_index, 0)
        self._invoke("删除指令")
        self.assertEqual(self._steps(move_id), [original_second])
        self.assertEqual(app.timeline.find_withtag("command:1"), ())
        old_plan = deepcopy(self._plan())

        second_video = self.folder / "second-independent-synthetic.avi"
        second_video.write_bytes(self.video.read_bytes())
        app.mount(dict(kind="video", path=str(second_video), timestamps_path=str(self.timestamps)))
        self._pump()
        second_source = app.current_source_id
        self.assertNotEqual(second_source, first_source)
        self.assertIsNone(self._plan())
        self.assertEqual(app.motion_rows, [])
        self.assertEqual(app.canvas.find_withtag("motion/path"), ())
        self.assertEqual(app.timeline.find_withtag("onset/anchor"), ())
        self._anchor_and_origin(1, native=(105, 60))
        self.assertEqual(self._plan()["anchor_frame"], 1)
        second_plan = deepcopy(self._plan())
        app.mount_project_source(first_source)
        self._pump()
        self.assertEqual(self._plan(), old_plan)
        app.mount_project_source(second_source)
        self._pump()
        self.assertEqual(self._plan(), second_plan)
        self._evidence("drag-delete-source", first_source=first_source, second_source=second_source,
                       retimed_offset_ms=expected, remaining_actions=len(self._steps(move_id)),
                       first_anchor=old_plan["anchor_frame"], second_anchor=second_plan["anchor_frame"],
                       checked=["real timeline pointer drag", "delete marker", "source-specific anchor and origin", "no stale path on new source"])

    def test_exact_yolo_anchor_does_not_move_playhead_or_leak_across_moves(self):
        app = self.app
        self.assertIsNone(app.source)
        app._refresh_video_commands()
        self._pump()
        self.assertEqual(app.motion_rows, [])
        with self.assertRaisesRegex(ValueError, "打开录像"):
            app.set_motion_anchor()
        source_id, first_move = self._mount_and_add_move()
        source = app._item("sources", source_id)
        source.update(start_frame=4, end_frame_exclusive=12)
        app.seek(5)
        original_index = app.index
        box = dict(class_name="s4_start", confidence=.93, xyxy=[40, 20, 120, 80])
        app._on_prediction(dict(type="prediction", source_id="another-source", frame_index=4, boxes=[box]))
        app._on_prediction(dict(type="prediction", source_id=source_id, frame_index=3, boxes=[box]))
        app._on_prediction(dict(type="prediction", source_id=source_id, frame_index=5,
                               boxes=[dict(box, class_name="shuriken")]))
        self._pump()
        self.assertIsNone(self._plan())
        app._on_prediction(dict(type="prediction", source_id=source_id, frame_index=6, boxes=[box]))
        self._pump()
        self.assertEqual(self._plan()["anchor_frame"], 6)
        self.assertEqual(self._plan()["anchor_basis"], "yolo")
        self.assertEqual(self._plan()["move_id"], first_move)
        self.assertEqual(app.index, original_index, "Automatic onset assignment must not interrupt the displayed playback frame")

        app.tabs.select(1)
        app.move_name.set("合成三式，非实战参数")
        app.move_class.set("s3_start")
        self._invoke("新增招式")
        second_move = app.project["moves"][-1]
        app.video_move_choice.set(f'{second_move["id"]} · {second_move["name"]}')
        app.video_move_picker.event_generate("<<ComboboxSelected>>")
        self._pump()
        self.assertIsNone(self._plan(), "A previous move's exact YOLO anchor must not become another move's onset")
        self.assertEqual(app.motion_rows, [])
        with self.assertRaisesRegex(ValueError, "尚未检测"):
            app.detect_motion_anchor()
        app._on_prediction(dict(type="prediction", source_id=source_id, frame_index=10,
            boxes=[dict(box, class_name="s3_start")]))
        self._pump()
        self.assertEqual(self._plan()["move_id"], second_move["id"])
        self.assertEqual(self._plan()["anchor_frame"], 10)
        self.assertEqual(app.index, original_index)
        self._evidence("exact-onset", source_id=source_id, first_move=first_move,
                       second_move=second_move["id"], automatic_anchor_frame=10, playhead_unchanged=original_index,
                       checked=["initial empty source", "source/clip/class gating", "same-frame YOLO onset assignment",
                                "no playhead jump", "switch move clears obsolete onset"])


if __name__ == "__main__":
    if "--run-ui" in sys.argv:
        sys.argv.remove("--run-ui")
    unittest.main()
