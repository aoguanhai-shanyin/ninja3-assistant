"""Freeze corrected editor data for Worker; no game or model inference."""
from copy import deepcopy
import hashlib
import json
import math
from pathlib import Path
import tempfile
import unittest

from tools.replay.hayabusa_editor import debug_project
from tools.replay.hayabusa_editor.dodge_profile import export_profile
from tools.replay.hayabusa_editor.motion_preview import default_parameters


class BossDodgeProfileTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.model = self.root / "local detector.onnx"
        self.model.write_bytes(b"synthetic export fixture, never used for inference")
        self.doc = debug_project.new_project("Corrected fixture")
        boss = debug_project.add_boss(self.doc, "Boss", "boss")
        debug_project.add_move(self.doc, boss, "Corrected move", "move", "move_start")
        self.doc["moves"][0]["steps"] = [dict(offset_ms=150, action="Jump", hold_ms=80),
                                          dict(offset_ms=260, action="Wait", hold_ms=20),
                                          dict(offset_ms=290, action="FlipDown", hold_ms=30)]
        parameters = default_parameters(1280, 720, rope_y=400)
        parameters.update(jump_speed=805, gravity=1750, flip_ms=240, reaction_ms=35)
        self.doc["sources"].append(dict(id="source", path="C:/not-required-for-export.avi",
            group_id="episode", split="train", width=1280, height=720, fps=10., frame_count=50,
            start_frame=2, end_frame_exclusive=40,
            motion_plan=dict(move_id="move", anchor_frame=5, origin=dict(x=302.5, y=366.25),
                             parameters=parameters, observations=[dict(frame_index=8, x=302.5, y=250.5)])))
        self.doc["model"] = dict(imgsz=640, conf=.625)
        self.output = self.root / "export" / "boss-profile.json"

    def _export(self):
        return export_profile(self.doc, "source", self.model, self.output)

    def test_export_freezes_canonical_steps_model_hash_side_and_calibrated_geometry(self):
        snapshot = deepcopy(self.doc)
        profile = self._export()
        self.assertEqual(self.doc, snapshot)
        self.assertEqual(profile["schema"], "boss-dodge-profile-v1")
        self.assertEqual((profile["boss_id"], profile["name"]), ("boss", "Boss"))
        self.assertEqual(profile["model"], dict(path=str(self.model.resolve()), imgsz=640, confidence=.625,
            sha256=hashlib.sha256(self.model.read_bytes()).hexdigest()))
        self.assertEqual(len(profile["moves"]), 1)
        move = profile["moves"][0]
        self.assertEqual((move["id"], move["onset_class"], move["start_side"]), ("move", "move_start", "above"))
        self.assertEqual(move["steps"], snapshot["moves"][0]["steps"])
        plan = snapshot["sources"][0]["motion_plan"]
        self.assertEqual(move["motion"], dict(width=1280, height=720, origin=plan["origin"], parameters=plan["parameters"]))
        self.assertEqual(json.loads(self.output.read_text(encoding="utf-8")), profile)
        self.assertEqual(debug_project.load_project(self.output.with_name("source-project.json")), snapshot)
        move["steps"][0]["offset_ms"] = 999
        move["motion"]["origin"]["y"] = 1
        move["motion"]["parameters"]["gravity"] = 1
        self.assertEqual(self.doc, snapshot, "The frozen profile must not share mutable editor data")

    def test_below_rope_origin_and_default_model_settings(self):
        self.doc["sources"][0]["motion_plan"]["origin"]["y"] = 435
        self.doc["model"] = {}
        profile = self._export()
        self.assertEqual(profile["moves"][0]["start_side"], "below")
        self.assertEqual((profile["model"]["imgsz"], profile["model"]["confidence"]), (960, .5))

    def test_dynamic_flash_preserves_action_and_accepts_both_start_sides(self):
        self.doc["moves"][0]["steps"] = [dict(offset_ms=150, action="DodgeFlash", hold_ms=40)]
        profile = self._export()
        self.assertEqual(profile["moves"][0]["start_side"], "either")
        self.assertEqual(profile["moves"][0]["steps"], self.doc["moves"][0]["steps"])
        self.assertNotIn("flash_geometry", profile["moves"][0], "Legacy moves must not gain implicit geometry")

    def test_flash_geometry_exports_original_video_pixel_scale_without_mutating_training_data(self):
        self.doc["moves"][0]["steps"] = [dict(offset_ms=150, action="DodgeFlash", hold_ms=40)]
        self.doc["moves"][0]["flash_geometry"] = dict(offset_y=30, half_height=67.5)
        self.doc["sources"][0]["height"] = 1080
        snapshot = deepcopy(self.doc)
        profile = self._export()
        self.assertEqual(profile["moves"][0]["flash_geometry"], dict(offset_y=30, half_height=67.5, reference_height=1080))
        self.assertEqual(self.doc, snapshot)
        self.assertEqual(debug_project.load_project(self.output.with_name("source-project.json")), snapshot)
        profile["moves"][0]["flash_geometry"]["offset_y"] = 99
        self.assertEqual(self.doc, snapshot)

    def test_configured_flash_geometry_is_not_exported_for_fixed_actions(self):
        self.doc["moves"][0]["flash_geometry"] = dict(offset_y=20, half_height=45)
        self.assertNotIn("flash_geometry", self._export()["moves"][0])

    def test_flash_geometry_exceeding_current_video_height_never_writes_export(self):
        self.doc["moves"][0]["steps"] = [dict(offset_ms=150, action="DodgeFlash", hold_ms=40)]
        for geometry in (dict(offset_y=721, half_height=45), dict(offset_y=-721, half_height=45),
                         dict(offset_y=20, half_height=721)):
            with self.subTest(geometry=geometry):
                self.doc["moves"][0]["flash_geometry"] = geometry
                self.assertEqual(debug_project.validate_project(self.doc), [])
                with self.assertRaisesRegex(ValueError, "视频高度"):
                    self._export()
                self.assertFalse(self.output.exists())
                self.assertFalse(self.output.with_name("source-project.json").exists())

    def test_rejects_unsupported_actions_and_excessive_hold_without_export(self):
        for update in (dict(action="Weapon"), dict(action="Ninjutsu"), dict(hold_ms=501)):
            with self.subTest(update=update):
                doc = deepcopy(self.doc)
                doc["moves"][0]["steps"] = [dict(offset_ms=150, action="Jump", hold_ms=80)]
                doc["moves"][0]["steps"][0].update(update)
                with self.assertRaises(ValueError):
                    export_profile(doc, "source", self.model, self.output)
                self.assertFalse(self.output.exists())

    def test_requires_hold_plus_35ms_gap_across_control_sides(self):
        self.doc["moves"][0]["steps"] = [dict(offset_ms=150, action="Jump", hold_ms=80),
                                          dict(offset_ms=264, action="FlipDown", hold_ms=25)]
        self.assertEqual(debug_project.validate_project(self.doc), [])
        with self.assertRaisesRegex(ValueError, "35ms"):
            self._export()
        self.assertFalse(self.output.exists())
        self.doc["moves"][0]["steps"][1]["offset_ms"] = 265
        self.assertEqual(self._export()["moves"][0]["steps"], self.doc["moves"][0]["steps"])

    def test_rejects_empty_origin_steps_missing_plan_and_unknown_source(self):
        for change in ("origin", "steps", "wait", "plan", "source"):
            with self.subTest(change=change):
                doc, source = deepcopy(self.doc), "source"
                if change == "origin":
                    doc["sources"][0]["motion_plan"]["origin"] = None
                elif change == "steps":
                    doc["moves"][0]["steps"] = []
                elif change == "wait":
                    doc["moves"][0]["steps"] = [dict(offset_ms=100, action="Wait", hold_ms=25)]
                elif change == "plan":
                    doc["sources"][0].pop("motion_plan")
                else:
                    source = "unknown"
                with self.assertRaises(ValueError):
                    export_profile(doc, source, self.model, self.output)
                self.assertFalse(self.output.exists())

    def test_invalid_model_path_and_settings_never_write_profile(self):
        wrong_extension = self.root / "model.pt"
        wrong_extension.write_bytes(b"not an ONNX export")
        for model in (self.root / "missing.onnx", self.root, wrong_extension):
            with self.subTest(model=model), self.assertRaisesRegex(ValueError, "ONNX"):
                export_profile(self.doc, "source", model, self.output)
        for settings in (dict(imgsz=31), dict(imgsz=641), dict(imgsz=4128), dict(imgsz=True), dict(conf=0),
                         dict(conf=1.1), dict(conf=math.nan), dict(conf=True)):
            with self.subTest(settings=settings):
                doc = deepcopy(self.doc)
                doc["model"].update(settings)
                with self.assertRaisesRegex(ValueError, "模型尺寸"):
                    export_profile(doc, "source", self.model, self.output)
        self.assertFalse(self.output.exists())

    def test_malformed_model_settings_are_reported_without_writing_profile(self):
        for settings in (None, [], "invalid model settings"):
            with self.subTest(settings=settings):
                doc = deepcopy(self.doc)
                doc["model"] = settings
                with self.assertRaises(ValueError):
                    export_profile(doc, "source", self.model, self.output)
                self.assertFalse(self.output.exists())

    def test_existing_export_is_preserved(self):
        self.output.parent.mkdir()
        self.output.write_text("existing reviewed profile", encoding="utf-8")
        with self.assertRaises(FileExistsError):
            self._export()
        self.assertEqual(self.output.read_text(encoding="utf-8"), "existing reviewed profile")


if __name__ == "__main__":
    unittest.main()
