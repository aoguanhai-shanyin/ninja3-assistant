"""Save reviewed target annotations and hand their dataset to the existing trainer."""
from __future__ import annotations

from copy import deepcopy
from pathlib import Path

from . import debug_project as project_data


def validate_target_training(project):
    """Validate explicit episode splits and return limits of the validation set."""
    errors = project_data.validate_project(project)
    if errors:
        raise ValueError("\n".join(errors))
    sources = {source["id"]: source for source in project["sources"]}
    reviewed = {(frame["source_id"], frame["frame_index"])
                for frame in project["frames"] if frame["reviewed"]}
    splits = {split: {key for key in reviewed if sources[key[0]]["split"] == split}
              for split in ("train", "val")}
    if not splits["train"]:
        raise ValueError("训练集没有已审核帧；请在训练片段标注目标并确认本帧。")
    if not splits["val"]:
        raise ValueError("验证集没有已审核帧；请在另一独立攻击段或录像中标注，并将该片段设为验证集后确认本帧。"
                         "不能把同一事件的相邻帧随机拆分，也不会用训练帧代替验证帧。")
    boxes = {split: [box for box in project["annotations"]
                     if (box["source_id"], box["frame_index"]) in keys]
             for split, keys in splits.items()}
    if not any(box["role"] == "attack" and box.get("class_name") for box in boxes["train"]):
        raise ValueError("训练集至少需要一个已审核、已命名的攻击目标正例；"
                         "仅有 Boss、玩家、起手或未分类攻击框不能训练目标模型。")
    classes = {split: {project_data.annotation_class(project, box) for box in rows}
               for split, rows in boxes.items()}
    missing_train = classes["val"] - classes["train"]
    if missing_train:
        raise ValueError("验证集类别在训练集中没有正例：" + "、".join(sorted(missing_train)) +
                         "。请补充独立训练片段中的已审核标注。")
    missing_val = classes["train"] - classes["val"]
    if missing_val:
        return ["验证集缺少这些类别的正例：" + "、".join(sorted(missing_val)) +
                "；本轮仅做基础验证，无法评估这些类别的召回。"]
    return []


class TargetTrainingWorkflow:
    @property
    def target_training_busy(self):
        return getattr(self, "_target_training_pending", None) is not None

    def _target_training_message(self, text):
        self.target_status.set(text)
        self.job_status.set(text)
        self._append_log(text + "\n")

    def _target_training_config(self):
        config = self._model_config()
        config.update(epochs=int(self.model_epochs.get()), batch=int(self.model_batch.get()))
        if config["epochs"] <= 0 or config["batch"] <= 0:
            raise ValueError("训练轮数和批次大小必须为正整数。")
        return config

    def save_and_train_targets(self):
        """One UI action: save, validate, export in background, then start training."""
        if self.job is not None or self.target_training_busy or getattr(self, "dataset_export_busy", False):
            self._target_training_message("已有模型任务或数据集导出进行中；请等待完成或停止模型任务。")
            return False
        try:
            if not self.save_project():
                self._target_training_message("工程尚未保存，未启动训练。")
                return False
            warnings = validate_target_training(self.project)
            config = self._target_training_config()
            snapshot = deepcopy(self.project)
            destination = self._new_job_dir("target-dataset")
            pending = dict(project=self.project, snapshot=snapshot, generation=self.project_generation,
                           config=config, python=self.python_path.get().strip(), warnings=warnings)
            self._target_training_pending = pending
            self._target_training_message("标注工程已保存，正在导出已审核帧…" + " ".join(warnings))

            def export():
                # _background routes exceptions away from its callback; return this error so
                # the callback always clears our pending state on the UI thread.
                try:
                    return project_data.export_yolo(snapshot, destination), None
                except Exception as error:
                    return None, str(error)

            self._background(export, lambda outcome: self._target_dataset_ready(pending, outcome))
            return True
        except (OSError, ValueError, KeyError, RuntimeError) as error:
            self._target_training_pending = None
            self._target_training_message("未启动训练：" + str(error))
            return False

    def _target_dataset_ready(self, pending, outcome):
        if getattr(self, "_target_training_pending", None) is not pending:
            return
        self._target_training_pending = None
        if (self.project_generation != pending["generation"] or self.project is not pending["project"]):
            self._append_log("上一工程的目标数据集导出已结束，未启动训练。\n")
            return
        manifest, error = outcome
        if error:
            self._target_training_message("目标数据集导出失败：" + error)
            return
        try:
            # Check before setting dataset_path, which writes dirty/settings state.
            if (self.project != pending["snapshot"] or self._target_training_config() != pending["config"] or
                    self.python_path.get().strip() != pending["python"]):
                self._target_training_message("导出期间工程标注、片段或训练设置已改变；未启动旧快照训练，请重新保存并训练。")
                return
            if self.job is not None or getattr(self, "dataset_export_busy", False):
                self._target_training_message("数据集已导出，但已有模型任务或其他导出进行中；未启动训练。")
                return
            self.last_dataset = Path(manifest["dataset_yaml"])
            self.dataset_path.set(str(self.last_dataset))
            self._changed()
            self._start_job("train", dict(pending["config"], dataset=str(self.last_dataset)))
            self._target_training_active_job = self.job
            self._target_training_generation = pending["generation"]
            self._target_training_warnings = pending["warnings"]
            self._target_training_message("目标训练已启动。" + " ".join(pending["warnings"]))
        except (OSError, ValueError, KeyError, RuntimeError) as error:
            self._target_training_message("目标训练启动失败：" + str(error))

    def _target_training_job_status(self, status):
        """Called by the existing model-job poller before it releases a finished job."""
        active = getattr(self, "_target_training_active_job", None)
        if active is None or self.job is not active:
            return
        state = status["state"]
        if state in ("running", "starting"):
            return
        self._target_training_active_job = None
        if self.project_generation != self._target_training_generation:
            return
        result = status.get("result") or {}
        if state == "cancelled":
            text = "目标训练已停止；已保存的标注和导出数据集可继续使用。"
        elif state == "failed" or status.get("returncode") != 0 or result.get("ok") is False:
            text = "目标训练失败：" + str(result.get("error") or f'退出码 {status.get("returncode")}；请查看模型日志。')
        else:
            text = "目标训练已完成；可点击回放检测核对目标框，再修正标注并继续训练。" + " ".join(self._target_training_warnings)
        self._target_training_message(text)
