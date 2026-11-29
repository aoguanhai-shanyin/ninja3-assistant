from copy import deepcopy
import json
from pathlib import Path
import tempfile
import unittest

import cv2
import numpy as np

from tools.replay.hayabusa_editor import debug_project as project


class DebugProjectTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.video = self.root / "实际录像.avi"
        writer = cv2.VideoWriter(str(self.video), cv2.VideoWriter_fourcc(*"MJPG"), 10, (96, 64))
        self.assertTrue(writer.isOpened())
        for color in [(20, 50, 180), (70, 160, 20), (160, 20, 60), (110, 180, 210)]:
            image = np.full((64, 96, 3), color, np.uint8)
            writer.write(image)
        writer.release()
        self.doc = project.new_project("本地调试")
        self.boss = project.add_boss(self.doc, "隼白", "hayabusa")
        self.move = project.add_move(self.doc, self.boss, "手里剑四式", "s4", "s4_start")
        self.source = project.add_video(self.doc, self.video, "clip", "episode-a", "train")

    def test_roundtrip_atomic_preserves_settings_and_other_bosses(self):
        second = project.add_boss(self.doc, "其他Boss")
        project.add_move(self.doc, second, "冲刺", class_name="dash_start")
        self.doc["model"] = dict(python="python", weights="yolo26s.pt", imgsz=960, epochs=40)
        self.doc["settings"] = dict(endpoint="http://127.0.0.1:8765", capture_output="local")
        self.doc["moves"][0]["steps"] = [dict(offset_ms=1550, action="FlipDown", hold_ms=25)]
        project.add_annotation(self.doc, self.source, 0, "onset", [30, 4, 90, 58], self.boss, self.move)
        destination = self.root / "工程" / "boss.json"
        project.save_project(destination, self.doc)
        self.assertEqual(project.load_project(destination), self.doc)
        self.assertEqual(list(destination.parent.glob("*.tmp")), [])
        self.doc["name"] = "更新"
        project.save_project(destination, self.doc)
        self.assertEqual(project.load_project(destination)["name"], "更新")

    def test_invalid_box_does_not_mutate_project(self):
        before = deepcopy(self.doc)
        for coords in ([1, 1, 100, 20], [10, 10, 10, 30], [0, -1, 20, 10], [0, 0, float("nan"), 30]):
            with self.subTest(coords=coords), self.assertRaises(ValueError):
                project.add_annotation(self.doc, self.source, 0, "onset", coords, self.boss, self.move)
        self.assertEqual(self.doc, before)

    def test_annotation_class_resolves_attack_detail_and_legacy_roles(self):
        self.assertEqual(project.ATTACK_CLASSES, ("fire", "blackfire", "shuriken", "slash", "flash"))
        for label in project.ATTACK_CLASSES:
            with self.subTest(label=label):
                self.assertEqual(project.annotation_class(self.doc, dict(role="attack", class_name=label)), label)
        self.assertEqual(project.annotation_class(self.doc, dict(role="attack")), "attack")
        self.assertEqual(project.annotation_class(self.doc, dict(role="onset", move_id=self.move)), "s4_start")
        self.assertEqual(project.annotation_class(self.doc, dict(role="boss")), "boss")
        self.assertEqual(project.annotation_class(self.doc, dict(role="player")), "player")

    def test_attack_classes_roundtrip_without_boss_or_move(self):
        doc = project.new_project("攻击目标")
        source = project.add_video(doc, self.video)
        for label in project.ATTACK_CLASSES:
            project.add_annotation(doc, source, 0, "attack", [4, 8, 20, 32], class_name=label)
        self.assertEqual(project.validate_project(doc), [])
        self.assertEqual(doc["bosses"], [])
        self.assertEqual(doc["moves"], [])
        self.assertTrue(all(box["boss_id"] is None and box["move_id"] is None for box in doc["annotations"]))
        destination = self.root / "attacks.json"
        project.save_project(destination, doc)
        reopened = project.load_project(destination)
        self.assertEqual(reopened, doc)
        self.assertEqual([box["class_name"] for box in reopened["annotations"]], list(project.ATTACK_CLASSES))

    def test_user_named_attack_classes_roundtrip_and_export_unchanged(self):
        self.assertEqual(self.doc["target_classes"], [])
        label = project.add_target_class(self.doc, "  我命名的鬼火  ")
        self.assertEqual(label, "我命名的鬼火")
        second = project.add_target_class(self.doc, "红色飞镖 2")
        project.add_annotation(self.doc, self.source, 0, "attack", [24, 16, 72, 48], class_name=label)
        project.add_annotation(self.doc, self.source, 0, "attack", [0, 0, 24, 32], class_name=second)
        project.review_frame(self.doc, self.source, 0)
        destination = self.root / "user-classes.json"
        project.save_project(destination, self.doc)
        reopened = project.load_project(destination)
        self.assertEqual(reopened["target_classes"], ["我命名的鬼火", "红色飞镖 2"])
        self.assertEqual(project.annotation_class(reopened, reopened["annotations"][0]), label)
        output = self.root / "user-named-dataset"
        manifest = project.export_yolo(reopened, output)
        self.assertEqual(manifest["class_names"], ["我命名的鬼火", "红色飞镖 2"])
        self.assertEqual(manifest["classes"], {"我命名的鬼火": 0, "红色飞镖 2": 1})
        self.assertIn('names: ["我命名的鬼火", "红色飞镖 2"]', (output / "dataset.yaml").read_text(encoding="utf-8"))
        lines = (output / manifest["frames"][0]["label"]).read_text().splitlines()
        self.assertEqual([line.split()[0] for line in lines], ["0", "1"])

    def test_legacy_project_without_target_classes_keeps_old_labels(self):
        self.doc.pop("target_classes")
        for label in project.ATTACK_CLASSES:
            project.add_annotation(self.doc, self.source, 0, "attack", [4, 8, 20, 32], class_name=label)
        self.assertEqual(project.validate_project(self.doc), [])
        destination = self.root / "legacy-classes.json"
        project.save_project(destination, self.doc)
        self.assertEqual(project.load_project(destination), self.doc)
        self.assertNotIn("target_classes", self.doc)
        project.add_target_class(self.doc, "我命名的鬼火")
        self.assertEqual(self.doc["target_classes"], ["我命名的鬼火"])

    def test_invalid_target_class_names_and_conflicts_do_not_mutate(self):
        project.add_target_class(self.doc, "我命名的鬼火")
        before = deepcopy(self.doc)
        for label in ("", " \t", "第一行\n第二行", "行尾换行\n", None, 1,
                      "我命名的鬼火", "  我命名的鬼火  ", "boss", "player", "attack", "s4_start"):
            with self.subTest(label=label), self.assertRaises(ValueError):
                project.add_target_class(self.doc, label)
            self.assertEqual(self.doc, before)
        for labels in ("name", None, [None], [""], [" name "], ["一\n二"],
                       ["repeat", "repeat"], ["boss"], ["s4_start"]):
            with self.subTest(labels=labels):
                invalid = deepcopy(self.doc)
                invalid["target_classes"] = labels
                self.assertTrue(project.validate_project(invalid))

    def test_promoting_registered_classes_preserves_177_annotations_and_yolo_labels(self):
        labels = ["鬼火起手", "鬼火", "一闪", "剑气", "地板剑气", "忍币", "地板剑气起手", "手里剑", "暗灭天杀"]
        self.doc["target_classes"] = labels[:]
        self.doc["model"] = dict(weights="existing-best.pt", imgsz=960)
        self.doc["settings"] = dict(output_root="existing-output")
        for frame in range(4):
            project.review_frame(self.doc, self.source, frame, reviewed=frame != 3)
        self.doc["annotations"] = [dict(id=f"original-{index}", source_id=self.source,
            frame_index=index % 4, role="attack", xyxy=[4, 8, 20, 32], boss_id=None, move_id=None,
            class_name=labels[index % len(labels)], metadata=dict(original_index=index)) for index in range(177)]
        self.assertEqual(project.validate_project(self.doc), [])
        before = deepcopy(self.doc)
        original_export = project.export_yolo(before, self.root / "before-promotion")
        moves = {label: project.add_move(self.doc, self.boss, label, class_name=label)
                 for label in ("鬼火起手", "地板剑气起手")}
        self.assertEqual(project.validate_project(self.doc), [])
        self.assertEqual(len(self.doc["annotations"]), 177)
        self.assertEqual(self.doc["target_classes"], [label for label in labels if label not in moves])
        for previous, current in zip(before["annotations"], self.doc["annotations"]):
            expected = deepcopy(previous)
            if previous["class_name"] in moves:
                expected.update(role="onset", boss_id=self.boss, move_id=moves[previous["class_name"]])
                expected.pop("class_name")
            self.assertEqual(current, expected)
            self.assertEqual(project.annotation_class(self.doc, current), previous["class_name"])
        for key in ("schema", "sources", "frames", "model", "settings", "bosses"):
            self.assertEqual(self.doc[key], before[key])
        destination = self.root / "promoted.json"
        project.save_project(destination, self.doc)
        reopened = project.load_project(destination)
        self.assertEqual(reopened, self.doc)
        promoted_export = project.export_yolo(reopened, self.root / "after-promotion")
        self.assertEqual(promoted_export["class_names"], original_export["class_names"])
        for original, promoted in zip(original_export["frames"], promoted_export["frames"]):
            self.assertEqual((self.root / "before-promotion" / original["label"]).read_text(),
                             (self.root / "after-promotion" / promoted["label"]).read_text())

    def test_promoting_class_validates_entire_candidate_before_mutating(self):
        project.add_target_class(self.doc, "鬼火起手")
        project.add_annotation(self.doc, self.source, 0, "attack", [4, 8, 20, 32], class_name="鬼火起手")
        self.doc["sources"][0]["fps"] = 0
        before = deepcopy(self.doc)
        with self.assertRaisesRegex(ValueError, "fps"):
            project.add_move(self.doc, self.boss, "鬼火", class_name="鬼火起手")
        self.assertEqual(self.doc, before)

    def test_registered_reserved_attack_classes_cannot_be_promoted(self):
        for label in project.ATTACK_CLASSES:
            project.add_target_class(self.doc, label)
        before = deepcopy(self.doc)
        for label in ("boss", "player", "attack", *project.ATTACK_CLASSES, "s4_start"):
            with self.subTest(label=label), self.assertRaises(ValueError):
                project.add_move(self.doc, self.boss, "不可占用", class_name=label)
            self.assertEqual(self.doc, before)

    def test_dynamic_flash_action_is_valid_project_step(self):
        self.doc["moves"][0]["steps"] = [dict(offset_ms=900, action="DodgeFlash", hold_ms=60)]
        self.assertEqual(project.validate_project(self.doc), [])

    def test_flash_geometry_roundtrip_rejects_malformed_nonfinite_and_out_of_range_values(self):
        self.doc["moves"][0]["flash_geometry"] = dict(offset_y=20, half_height=45)
        self.assertEqual(project.validate_project(self.doc), [])
        destination = self.root / "flash-geometry.json"
        project.save_project(destination, self.doc)
        self.assertEqual(project.load_project(destination), self.doc)
        invalid = [None, [], {}, dict(offset_y=20), dict(offset_y=20, half_height=45, reference_height=720),
                   dict(offset_y=True, half_height=45), dict(offset_y=20, half_height=False),
                   dict(offset_y="20", half_height=45), dict(offset_y=float("nan"), half_height=45),
                   dict(offset_y=20, half_height=float("inf")), dict(offset_y=4097, half_height=45),
                   dict(offset_y=-4097, half_height=45), dict(offset_y=20, half_height=4097),
                   dict(offset_y=20, half_height=0), dict(offset_y=20, half_height=-1)]
        saved = destination.read_bytes()
        for geometry in invalid:
            with self.subTest(geometry=geometry):
                candidate = deepcopy(self.doc)
                candidate["moves"][0]["flash_geometry"] = geometry
                self.assertTrue(any("一闪几何" in error for error in project.validate_project(candidate)))
                with self.assertRaisesRegex(ValueError, "一闪几何"):
                    project.save_project(destination, candidate)
                self.assertEqual(destination.read_bytes(), saved)

    def test_invalid_attack_classes_do_not_mutate_project(self):
        project.review_frame(self.doc, self.source, 0)
        before = deepcopy(self.doc)
        for label in ("", "unknown", "attack", "s4_start", 1, ["fire"]):
            with self.subTest(label=label), self.assertRaisesRegex(ValueError, "class_name"):
                project.add_annotation(self.doc, self.source, 0, "attack", [4, 8, 20, 32], class_name=label)
            self.assertEqual(self.doc, before)
        for role in ("boss", "player", "onset"):
            with self.subTest(role=role), self.assertRaisesRegex(ValueError, "class_name"):
                project.add_annotation(self.doc, self.source, 0, role, [4, 8, 20, 32],
                                       self.boss, self.move, class_name="fire")
            self.assertEqual(self.doc, before)
        project.add_annotation(self.doc, self.source, 0, "attack", [4, 8, 20, 32])
        self.doc["annotations"][0]["class_name"] = None
        self.assertTrue(any("class_name" in error for error in project.validate_project(self.doc)))

    def test_attack_classes_are_reserved_from_onset_labels(self):
        before = deepcopy(self.doc)
        for label in project.ATTACK_CLASSES:
            with self.subTest(label=label), self.assertRaises(ValueError):
                project.add_move(self.doc, self.boss, "攻击名起手", class_name=label)
            self.assertEqual(self.doc, before)
            invalid = deepcopy(self.doc)
            invalid["moves"][0]["class_name"] = label
            self.assertTrue(any("保留类别" in error for error in project.validate_project(invalid)))

    def test_adding_attack_prediction_requires_frame_review(self):
        project.review_frame(self.doc, self.source, 0)
        project.review_frame(self.doc, self.source, 1)
        project.add_annotation(self.doc, self.source, 0, "attack", [4, 8, 20, 32], class_name="shuriken")
        self.assertEqual({row["frame_index"]: row["reviewed"] for row in self.doc["frames"]},
                         {0: False, 1: True})
        project.review_frame(self.doc, self.source, 0)
        project.add_annotation(self.doc, self.source, 0, "attack", [24, 8, 40, 32], class_name="flash")
        self.assertFalse(self.doc["frames"][0]["reviewed"])

    def test_frame_move_and_boss_references_are_checked(self):
        with self.assertRaises(ValueError):
            project.review_frame(self.doc, self.source, 4)
        with self.assertRaises(ValueError):
            project.add_annotation(self.doc, self.source, 0, "onset", [1, 2, 30, 40])
        other = project.add_boss(self.doc, "其他")
        with self.assertRaises(ValueError):
            project.add_annotation(self.doc, self.source, 0, "onset", [1, 2, 30, 40], other, self.move)
        with self.assertRaises(ValueError):
            project.add_move(self.doc, self.boss, "重复类别", class_name="s4_start")

    def test_groups_and_overlapping_video_ranges_cannot_leak(self):
        source = deepcopy(self.doc["sources"][0])
        source.update(id="another", split="val")
        self.doc["sources"].append(source)
        self.assertTrue(any("源事件组" in e for e in project.validate_project(self.doc)))
        source["group_id"] = "different-name-same-episode"
        self.assertTrue(any("重叠片段" in e for e in project.validate_project(self.doc)))
        self.doc["sources"][0]["end_frame_exclusive"] = 2
        source["start_frame"] = 2
        self.assertEqual(project.validate_project(self.doc), [])

    def test_split_annotation_source_preserves_metadata_and_migrates_later_frames(self):
        label = project.add_target_class(self.doc, "我命名的鬼火")
        self.doc["sources"][0].update(timestamps_path=str(self.root / "timestamps.csv"),
                                       capture_metadata=dict(codec="FFV1", index=1))
        original = deepcopy(self.doc["sources"][0])
        project.add_annotation(self.doc, self.source, 0, "attack", [4, 8, 20, 32], class_name=label)
        project.add_annotation(self.doc, self.source, 2, "attack", [8, 4, 32, 20], class_name=label)
        project.review_frame(self.doc, self.source, 0)
        project.review_frame(self.doc, self.source, 2)
        project.review_frame(self.doc, self.source, 3, reviewed=False)
        following_id = project.split_annotation_source(self.doc, self.source, 2, split="val")
        self.assertNotEqual(following_id, self.source)
        previous, following = self.doc["sources"]
        self.assertEqual(previous, dict(original, end_frame_exclusive=2))
        self.assertEqual(following, dict(original, id=following_id, group_id=following_id,
                                         start_frame=2, split="val"))
        self.assertIsNot(previous["capture_metadata"], following["capture_metadata"])
        self.assertEqual([(row["frame_index"], row["source_id"], row["reviewed"]) for row in self.doc["frames"]],
                         [(0, self.source, True), (2, following_id, True), (3, following_id, False)])
        self.assertEqual([(box["frame_index"], box["source_id"], box["class_name"]) for box in self.doc["annotations"]],
                         [(0, self.source, label), (2, following_id, label)])
        self.assertEqual(project.validate_project(self.doc), [])
        manifest = project.export_yolo(self.doc, self.root / "split-attack-dataset")
        self.assertEqual([(row["frame_index"], row["split"]) for row in manifest["frames"]],
                         [(0, "train"), (2, "val")])

    def test_split_annotation_source_rejects_invalid_boundaries_and_plans_atomically(self):
        project.add_annotation(self.doc, self.source, 2, "attack", [4, 8, 20, 32])
        before = deepcopy(self.doc)
        for frame in (-1, 0, 4, 5, 1.5, None, True):
            with self.subTest(frame=frame), self.assertRaises(ValueError):
                project.split_annotation_source(self.doc, self.source, frame)
            self.assertEqual(self.doc, before)
        with self.assertRaises(ValueError):
            project.split_annotation_source(self.doc, "missing-source", 2)
        self.assertEqual(self.doc, before)
        with self.assertRaises(ValueError):
            project.split_annotation_source(self.doc, self.source, 2, split="unknown")
        self.assertEqual(self.doc, before)
        self.doc["sources"][0]["motion_plan"] = {}
        before = deepcopy(self.doc)
        with self.assertRaisesRegex(ValueError, "运动校准计划"):
            project.split_annotation_source(self.doc, self.source, 2)
        self.assertEqual(self.doc, before)

    def test_dodge_actions_conflicts_and_old_project_schema(self):
        self.doc["moves"][0]["steps"] = [dict(offset_ms=0, action="Jump", hold_ms=100),
                                             dict(offset_ms=50, action="FlipUp", hold_ms=25)]
        self.assertTrue(any("重叠" in e for e in project.validate_project(self.doc)))
        self.doc["moves"][0]["steps"][1] = dict(offset_ms=50, action="FlipDown", hold_ms=25)
        self.assertEqual(project.validate_project(self.doc), [])
        legacy = self.root / "legacy.json"
        legacy.write_text(json.dumps(dict(schema="hayabusa-185-editor-session-v1")), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "旧离线工程"):
            project.load_project(legacy)

    def test_export_native_boxes_negatives_and_explicit_split(self):
        self.doc["sources"][0]["end_frame_exclusive"] = 2
        source_val = project.add_video(self.doc, self.video, "val-clip", "episode-b", "val", 2, 4)
        project.add_annotation(self.doc, self.source, 0, "onset", [24, 16, 72, 48], self.boss, self.move)
        project.add_annotation(self.doc, self.source, 0, "boss", [48, 0, 96, 64], self.boss)
        project.review_frame(self.doc, self.source, 0)
        project.review_frame(self.doc, self.source, 1)  # explicit empty negative
        project.add_annotation(self.doc, source_val, 2, "player", [0, 0, 24, 32])
        project.review_frame(self.doc, source_val, 2)
        project.review_frame(self.doc, source_val, 3, reviewed=False)  # not exported
        output = self.root / "dataset"
        manifest = project.export_yolo(self.doc, output)
        self.assertEqual(manifest["class_names"], ["boss", "player", "s4_start"])
        self.assertEqual(len(manifest["frames"]), 3)
        negative = next(row for row in manifest["frames"] if row["frame_index"] == 1)
        self.assertEqual((output / negative["label"]).read_text(), "")
        positive = next(row for row in manifest["frames"] if row["frame_index"] == 0)
        lines = (output / positive["label"]).read_text().splitlines()
        self.assertEqual(lines[0], "2 0.500000000 0.500000000 0.500000000 0.500000000")
        image = cv2.imread(str(output / positive["image"]))
        self.assertEqual(image.shape[:2], (64, 96))
        self.assertIn('names: ["boss", "player", "s4_start"]', (output / "dataset.yaml").read_text())
        self.assertEqual({row["group_id"]: row["split"] for row in manifest["frames"]},
                         {"episode-a": "train", "episode-b": "val"})
        self.assertFalse((output / "export-incomplete.json").exists())
        with self.assertRaises(FileExistsError):
            project.export_yolo(self.doc, output)

    def test_export_rejects_duplicate_images_across_different_videos(self):
        alias = self.root / "duplicate.avi"
        alias.write_bytes(self.video.read_bytes())
        second = project.add_video(self.doc, alias, "other-file", "episode-b", "val")
        project.add_annotation(self.doc, self.source, 0, "onset", [4, 4, 20, 20], self.boss, self.move)
        project.review_frame(self.doc, self.source, 0)
        project.review_frame(self.doc, second, 0)
        output = self.root / "leak"
        with self.assertRaisesRegex(ValueError, "相同画面"):
            project.export_yolo(self.doc, output)
        self.assertFalse((output / "dataset.yaml").exists())
        self.assertTrue((output / "export-incomplete.json").exists())

    def test_export_attack_classes_multiple_boxes_and_native_video_sizes(self):
        project.add_annotation(self.doc, self.source, 0, "attack", [24, 16, 72, 48], class_name="fire")
        project.add_annotation(self.doc, self.source, 0, "attack", [0, 0, 24, 32], class_name="shuriken")
        project.add_annotation(self.doc, self.source, 0, "attack", [48, 16, 96, 64], class_name="flash")
        project.review_frame(self.doc, self.source, 0)
        project.add_annotation(self.doc, self.source, 1, "attack", [4, 8, 20, 32], class_name="blackfire")
        wider_video = self.root / "wide.avi"
        writer = cv2.VideoWriter(str(wider_video), cv2.VideoWriter_fourcc(*"MJPG"), 10, (160, 80))
        self.assertTrue(writer.isOpened())
        writer.write(np.full((80, 160, 3), (20, 30, 40), np.uint8))
        writer.release()
        wider_source = project.add_video(self.doc, wider_video, "wide", "episode-wide")
        project.add_annotation(self.doc, wider_source, 0, "attack", [40, 20, 120, 60], class_name="shuriken")
        project.review_frame(self.doc, wider_source, 0)
        output = self.root / "attack-dataset"
        manifest = project.export_yolo(self.doc, output)
        self.assertEqual(manifest["class_names"], ["fire", "flash", "shuriken"])
        self.assertEqual(manifest["classes"], {"fire": 0, "flash": 1, "shuriken": 2})
        self.assertEqual(len(manifest["frames"]), 2)
        native = next(row for row in manifest["frames"] if row["source_id"] == self.source)
        self.assertEqual((output / native["label"]).read_text().splitlines(), [
            "0 0.500000000 0.500000000 0.500000000 0.500000000",
            "2 0.125000000 0.250000000 0.250000000 0.500000000",
            "1 0.750000000 0.625000000 0.500000000 0.750000000",
        ])
        wider = next(row for row in manifest["frames"] if row["source_id"] == wider_source)
        self.assertEqual((wider["width"], wider["height"]), (160, 80))
        self.assertEqual((output / wider["label"]).read_text().strip(),
                         "2 0.500000000 0.500000000 0.500000000 0.500000000")
        self.assertIn('names: ["fire", "flash", "shuriken"]', (output / "dataset.yaml").read_text())

    def test_export_legacy_attack_remains_generic(self):
        project.add_annotation(self.doc, self.source, 0, "attack", [24, 16, 72, 48])
        self.assertNotIn("class_name", self.doc["annotations"][0])
        project.review_frame(self.doc, self.source, 0)
        output = self.root / "legacy-attack-dataset"
        manifest = project.export_yolo(self.doc, output)
        self.assertEqual(manifest["class_names"], ["attack"])
        self.assertEqual(manifest["classes"], {"attack": 0})
        self.assertEqual((output / manifest["frames"][0]["label"]).read_text().strip(),
                         "0 0.500000000 0.500000000 0.500000000 0.500000000")


if __name__ == "__main__":
    unittest.main()
