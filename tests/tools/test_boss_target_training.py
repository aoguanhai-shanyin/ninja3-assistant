"""Reviewed target training checks and the asynchronous one-button handoff."""
from copy import deepcopy
from pathlib import Path
import unittest
from unittest.mock import patch

from tools.replay.hayabusa_editor import debug_project
from tools.replay.hayabusa_editor.target_training import TargetTrainingWorkflow, validate_target_training


def target_project(*, validation_class="blackfire"):
    project = debug_project.new_project()
    for split in ("train", "val"):
        project["sources"].append(dict(id=split, path=f"{split}.avi", width=160, height=100, fps=10,
                                       frame_count=12, start_frame=0, end_frame_exclusive=12,
                                       group_id=f"independent-{split}", split=split))
    debug_project.add_annotation(project, "train", 1, "attack", [10, 20, 30, 40], class_name="blackfire")
    debug_project.review_frame(project, "train", 1)
    if validation_class:
        debug_project.add_annotation(project, "val", 2, "attack", [40, 20, 60, 40], class_name=validation_class)
    debug_project.review_frame(project, "val", 2)
    return project


class Value:
    def __init__(self, value=""):
        self.value = value

    def get(self):
        return self.value

    def set(self, value):
        self.value = value


class TrainingUi(TargetTrainingWorkflow):
    """Controllable UI-thread callbacks; no Tk root, model subprocess or game input."""
    def __init__(self, project=None):
        self.project = project if project is not None else target_project()
        self.project_generation = 0
        self.current_source_id = "train"
        self.job = None
        self.dataset_export_busy = False
        self.target_status = Value()
        self.job_status = Value()
        self.dataset_path = Value("previous-dataset.yaml")
        self.python_path = Value("python.exe")
        self.model_epochs = Value("4")
        self.model_batch = Value("2")
        self.weights = "local-detection.pt"
        self.background = []
        self.started = []
        self.logs = []
        self.saved = []
        self.save_ok = True
        self.dirty = True
        self.start_error = None

    def _write_settings(self):
        self.project["model"].update(self._model_config())
        self.project["settings"]["dataset"] = self.dataset_path.get()

    def save_project(self):
        self._write_settings()
        if self.save_ok:
            self.saved.append(deepcopy(self.project))
            self.dirty = False
        return self.save_ok

    def _new_job_dir(self, kind):
        return Path("unused-test-output") / kind

    def _background(self, work, callback):
        self.background.append((work, callback))

    def complete_export(self):
        work, callback = self.background.pop(0)
        callback(work())

    def _model_config(self):
        return dict(weights=self.weights, device="cpu", imgsz=320, conf=.25, move_map={})

    def _changed(self):
        self.dirty = True

    def _append_log(self, text):
        self.logs.append(text)

    def _start_job(self, kind, config):
        if self.start_error:
            raise self.start_error
        self._write_settings()
        self.job = object()
        self.started.append((kind, config))


class TargetTrainingValidationTests(unittest.TestCase):
    def test_reviewed_independent_target_examples_validate_without_mutation(self):
        project = target_project()
        before = deepcopy(project)
        self.assertEqual(validate_target_training(project), [])
        self.assertEqual(project, before)

    def test_user_named_chinese_target_class_is_trainable(self):
        project = target_project()
        label = debug_project.add_target_class(project, "用户自定义目标甲")
        for box in project["annotations"]:
            box["class_name"] = label
        self.assertEqual(validate_target_training(project), [])

    def test_empty_reviewed_validation_frame_is_allowed_with_explicit_limit(self):
        warnings = validate_target_training(target_project(validation_class=None))
        self.assertEqual(len(warnings), 1)
        self.assertIn("blackfire", warnings[0])
        self.assertIn("基础验证", warnings[0])
        self.assertIn("召回", warnings[0])

    def test_no_validation_never_reuses_train_frames_or_randomizes_split(self):
        project = target_project()
        project["frames"] = [row for row in project["frames"] if row["source_id"] == "train"]
        project["annotations"] = [row for row in project["annotations"] if row["source_id"] == "train"]
        before = deepcopy(project)
        with self.assertRaisesRegex(ValueError, "另一独立攻击段或录像"):
            validate_target_training(project)
        self.assertEqual(project, before)

    def test_same_event_cannot_cross_train_validation(self):
        project = target_project()
        project["sources"][1]["group_id"] = project["sources"][0]["group_id"]
        with self.assertRaisesRegex(ValueError, "同一源事件组"):
            validate_target_training(project)

    def test_validation_category_requires_reviewed_training_positive(self):
        project = target_project(validation_class="shuriken")
        # An unreviewed training box cannot satisfy this requirement.
        debug_project.add_annotation(project, "train", 3, "attack", [10, 20, 30, 40], class_name="shuriken")
        with self.assertRaisesRegex(ValueError, "训练集中没有正例：shuriken"):
            validate_target_training(project)

    def test_generic_attack_and_player_boxes_do_not_replace_target_positives(self):
        for role in ("player", "attack"):
            with self.subTest(role=role):
                project = target_project(validation_class=None)
                project["annotations"][0].pop("class_name")
                project["annotations"][0]["role"] = role
                with self.assertRaisesRegex(ValueError, "攻击目标正例"):
                    validate_target_training(project)

    def test_unreviewed_training_positive_is_rejected(self):
        project = target_project()
        debug_project.review_frame(project, "train", 1, reviewed=False)
        debug_project.review_frame(project, "train", 3)  # A reviewed negative alone is insufficient.
        with self.assertRaisesRegex(ValueError, "攻击目标正例"):
            validate_target_training(project)


class TargetTrainingWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.ui = TrainingUi()
        self.manifest = dict(dataset_yaml="exported-targets/dataset.yaml",
                             class_names=["blackfire"], frames=[{}, {}])
        self.exporter = patch.object(debug_project, "export_yolo", return_value=self.manifest).start()
        self.addCleanup(patch.stopall)

    def test_one_action_saves_exports_then_starts_existing_training_job(self):
        self.assertTrue(self.ui.save_and_train_targets())
        self.assertEqual(len(self.ui.saved), 1)
        self.assertTrue(self.ui.target_training_busy)
        self.assertEqual(self.ui.started, [])
        self.ui.complete_export()
        self.assertFalse(self.ui.target_training_busy)
        exported_snapshot, destination = self.exporter.call_args.args
        self.assertEqual(exported_snapshot, self.ui.saved[0])
        self.assertEqual(destination.name, "target-dataset")
        self.assertEqual(self.ui.dataset_path.get(), str(Path(self.manifest["dataset_yaml"])))
        self.assertEqual(self.ui.started, [("train", dict(self.ui._model_config(), epochs=4, batch=2,
                                                        dataset=str(Path(self.manifest["dataset_yaml"]))))])
        self.assertIn("训练已启动", self.ui.target_status.get())

    def test_cancelled_save_or_invalid_validation_never_exports(self):
        self.ui.save_ok = False
        self.assertFalse(self.ui.save_and_train_targets())
        self.assertEqual(self.ui.background, [])
        self.assertIn("尚未保存", self.ui.target_status.get())
        self.ui.save_ok = True
        self.ui.project["frames"][1]["reviewed"] = False
        self.assertFalse(self.ui.save_and_train_targets())
        self.assertEqual(self.ui.background, [])
        self.assertIn("独立攻击段", self.ui.target_status.get())

    def test_repeated_click_and_other_export_or_job_do_not_start_second_chain(self):
        self.assertTrue(self.ui.save_and_train_targets())
        self.assertFalse(self.ui.save_and_train_targets())
        self.assertEqual(len(self.ui.background), 1)
        self.assertEqual(len(self.ui.saved), 1)
        self.ui.complete_export()
        self.assertFalse(self.ui.save_and_train_targets())
        self.assertEqual(len(self.ui.started), 1)
        other = TrainingUi()
        other.dataset_export_busy = True
        self.assertFalse(other.save_and_train_targets())
        self.assertEqual(other.background, [])

    def test_export_failure_clears_busy_and_reports_error_for_retry(self):
        self.exporter.side_effect = ValueError("原始视频帧解码失败")
        self.assertTrue(self.ui.save_and_train_targets())
        self.ui.complete_export()
        self.assertFalse(self.ui.target_training_busy)
        self.assertEqual(self.ui.started, [])
        self.assertIn("导出失败", self.ui.target_status.get())
        self.assertIn("解码失败", "".join(self.ui.logs))
        self.exporter.side_effect = None
        self.assertTrue(self.ui.save_and_train_targets())

    def test_replaced_project_completion_does_not_change_new_project(self):
        self.ui.save_and_train_targets()
        self.ui.project = target_project(validation_class=None)
        self.ui.project_generation += 1
        self.ui.target_status.set("新工程状态")
        self.ui.dataset_path.set("new-project.yaml")
        before = deepcopy(self.ui.project)
        self.ui.complete_export()
        self.assertEqual(self.ui.project, before)
        self.assertEqual(self.ui.target_status.get(), "新工程状态")
        self.assertEqual(self.ui.dataset_path.get(), "new-project.yaml")
        self.assertEqual(self.ui.started, [])
        self.assertFalse(self.ui.target_training_busy)

    def test_source_or_annotation_edit_during_export_prevents_stale_training(self):
        for edit in (lambda project: project["sources"][0].update(end_frame_exclusive=10),
                     lambda project: project["annotations"][0].update(xyxy=[12, 20, 30, 40])):
            with self.subTest(edit=edit):
                ui = TrainingUi()
                ui.save_and_train_targets()
                edit(ui.project)
                ui.complete_export()
                self.assertEqual(ui.started, [])
                self.assertEqual(ui.dataset_path.get(), "previous-dataset.yaml")
                self.assertIn("未启动旧快照训练", ui.target_status.get())

    def test_model_setting_change_during_export_prevents_stale_training(self):
        self.ui.save_and_train_targets()
        self.ui.model_epochs.set("8")
        self.ui.complete_export()
        self.assertEqual(self.ui.started, [])
        self.assertIn("训练设置已改变", self.ui.target_status.get())

    def test_start_failure_reports_error_and_can_retry(self):
        self.ui.start_error = ValueError("请选择本地 .pt 权重")
        self.ui.save_and_train_targets()
        self.ui.complete_export()
        self.assertEqual(self.ui.started, [])
        self.assertFalse(self.ui.target_training_busy)
        self.assertIn("训练启动失败", self.ui.target_status.get())
        self.assertIn(".pt", "".join(self.ui.logs))

    def test_job_started_while_exporting_is_not_replaced(self):
        self.ui.save_and_train_targets()
        other_job = self.ui.job = object()
        self.ui.complete_export()
        self.assertIs(self.ui.job, other_job)
        self.assertEqual(self.ui.started, [])
        self.assertEqual(self.ui.dataset_path.get(), "previous-dataset.yaml")

    def test_training_status_follows_same_job_across_source_selection(self):
        self.ui.save_and_train_targets()
        self.ui.complete_export()
        self.ui.current_source_id = "val"
        self.ui._target_training_job_status(dict(state="failed", returncode=1, result=dict(error="CUDA memory")))
        self.assertIn("目标训练失败：CUDA memory", self.ui.target_status.get())
        self.assertIn("CUDA memory", "".join(self.ui.logs))

    def test_training_completion_from_previous_project_does_not_change_status(self):
        self.ui.save_and_train_targets()
        self.ui.complete_export()
        self.ui.project_generation += 1
        self.ui.target_status.set("新工程状态")
        self.ui._target_training_job_status(dict(state="completed", returncode=0, result=dict(ok=True)))
        self.assertEqual(self.ui.target_status.get(), "新工程状态")

    def test_negative_only_validation_warning_survives_training_completion(self):
        self.ui.project = target_project(validation_class=None)
        self.ui.save_and_train_targets()
        self.ui.complete_export()
        self.assertIn("基础验证", self.ui.target_status.get())
        self.ui._target_training_job_status(dict(state="completed", returncode=0, result=dict(ok=True)))
        self.assertIn("训练已完成", self.ui.target_status.get())
        self.assertIn("基础验证", self.ui.target_status.get())


if __name__ == "__main__":
    unittest.main()
