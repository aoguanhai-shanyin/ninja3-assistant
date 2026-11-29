"""Human corrections feed measured-parameter fitting and frozen Worker rules."""
from __future__ import annotations

import copy
import json
from pathlib import Path
import subprocess
import sys
import threading
import tkinter as tk
from tkinter import filedialog, ttk

from . import motion_calibration


FIT_NAMES = {"跳速与重力": ("jump_speed", "gravity"), "跳跃初速": ("jump_speed",),
             "重力": ("gravity",), "翻转耗时": ("flip_ms",)}


class ManualCorrectionEditor:
    def _init_manual_correction(self, panel):
        self.correction_drag = None
        self.observation_armed = False
        self.drag_corrections = tk.BooleanVar(value=True)
        self.fit_choice = tk.StringVar(value="跳速与重力")
        self.runtime_profile_path = None
        self.runtime_profile_project = None
        self.runtime_profile_source = None
        self.profile_launch_cancel = threading.Event()
        row = ttk.Frame(panel)
        row.pack(fill="x", pady=2)
        ttk.Checkbutton(row, text="拖点修正", variable=self.drag_corrections).pack(side="left")
        for label, callback in [("标记当前角色", self.arm_observation), ("删除本帧样本", self.delete_observation)]:
            ttk.Button(row, text=label, command=lambda fn=callback: self.guard(fn)).pack(side="left", padx=1)
        ttk.Combobox(row, textvariable=self.fit_choice, values=tuple(FIT_NAMES), state="readonly", width=10).pack(side="left", padx=3)
        ttk.Button(row, text="拟合并应用", command=lambda: self.guard(self.fit_motion)).pack(side="left")
        self.correction_info = tk.StringVar(value="拖黄色点改时机；逐帧修正角色位置，可拟合运动参数。")
        ttk.Label(panel, textvariable=self.correction_info, wraplength=760).pack(anchor="w", pady=2)
        row = ttk.Frame(panel)
        row.pack(fill="x", pady=2)
        for label, callback in [("导出本招规则", self.export_runtime_profile), ("校验规则", self.verify_runtime_profile),
                                ("按规则观察", lambda: self.start_corrected_dodge(True)),
                                ("运行本招躲避", self.start_corrected_dodge)]:
            ttk.Button(row, text=label, command=lambda fn=callback: self.guard(fn)).pack(side="left", padx=1)
        self.profile_info = tk.StringVar(value="修正后导出 → 校验模型类别 → 观察触发 → 在当前隼白战斗中运行。")
        ttk.Label(panel, textvariable=self.profile_info, wraplength=760).pack(anchor="w", pady=2)

    def arm_observation(self):
        source, _move = self._require_motion()
        plan = self._motion_plan()
        if not plan or not plan["anchor_frame"] <= self.index < source["end_frame_exclusive"]:
            raise ValueError("先定位起手，再选择起手之后的录像帧。")
        self.cancel_box()
        self.pending_role = False
        self.pause()
        self.observation_armed = True
        self.tell("点击或拖到本帧实际角色中心；拟合所用的指令时刻需与录像实际按键一致。")

    def _store_observation(self, frame, point):
        plan = self._motion_plan()
        rows = [row for row in plan.get("observations", []) if row["frame_index"] != frame]
        rows.append(dict(frame_index=frame, x=point[0], y=point[1]))
        plan["observations"] = sorted(rows, key=lambda row: row["frame_index"])
        plan.pop("calibration", None)
        self._changed()
        self.correction_info.set(f'已保存帧 {frame} 角色位置 · 共 {len(rows)} 个样本；选择动作进行中的不同帧再拟合。')

    def delete_observation(self):
        plan = self._motion_plan()
        if not plan:
            return
        plan["observations"] = [row for row in plan.get("observations", []) if row["frame_index"] != self.index]
        plan.pop("calibration", None)
        self._changed()
        self._redraw_motion()

    def fit_motion(self):
        source, move = self._require_motion()
        plan = self._motion_plan()
        if not plan:
            raise ValueError("先定位起手并标记实际角色位置。")
        samples = [dict(ms=self.source.ts[row["frame_index"]]-self.source.ts[plan["anchor_frame"]], x=row["x"], y=row["y"])
                   for row in plan.get("observations", [])]
        result = motion_calibration.fit_parameters(plan, move["steps"], samples, source["width"], source["height"], FIT_NAMES[self.fit_choice.get()])
        plan["parameters"] = result["parameters"]
        plan["calibration"] = dict(fitted=list(FIT_NAMES[self.fit_choice.get()]), rmse_before=result["rmse_before"],
                                   rmse_after=result["rmse_after"], observations=result["observations"])
        self._changed()
        self.correction_info.set(f'已应用 {self.fit_choice.get()} · {result["observations"]} 帧 · 误差 {result["rmse_before"]:.2f} → {result["rmse_after"]:.2f} 原图像素')
        self._redraw_motion()

    def _correction_down(self, event):
        if self.box_armed or self.pending_role or self.live_view or not self._motion_plan():
            return False
        kind, step = None, None
        if self.observation_armed:
            kind = "sample"
        elif self.drag_corrections.get():
            hit = self.canvas.find_overlapping(event.x-6, event.y-6, event.x+6, event.y+6)
            tags = [tag for item in hit for tag in self.canvas.gettags(item)]
            indices = [int(tag.rsplit(":", 1)[1]) for tag in tags if tag.startswith("motion:step:")]
            if indices:
                if not self.motion_time_spread.get():
                    self.tell("请勾选时间展开，再横向拖动黄色指令点调整时机。")
                    return True
                kind, step = "step", indices[-1]
            elif "correction/observation" in tags or "motion/body" in tags:
                kind = "origin" if self.index == self._motion_plan()["anchor_frame"] else "sample"
        if kind is None:
            return False
        self.pause()
        self.correction_drag = dict(kind=kind, step=step, frame=self.index, source=self.current_source_id,
                                    generation=self.project_generation, start=(event.x, event.y), point=(event.x, event.y),
                                    move=self._motion_plan()["move_id"], anchor=self._motion_plan()["anchor_frame"],
                                    projection=copy.copy(getattr(self, "motion_projection", {})))
        self.tell("横向拖动调整指令时机，高度由运动参数重算。" if kind == "step" else "拖到录像里实际角色中心，松开保存。")
        return True

    def _correction_motion(self, event):
        if not self.correction_drag:
            return False
        drag = self.correction_drag
        y = drag["start"][1] if drag["kind"] == "step" else event.y
        drag["point"] = (event.x, y)
        self.canvas.delete("correction/ghost")
        self.canvas.create_oval(event.x-7, y-7, event.x+7, y+7, outline="#ffbb72", width=3, tags=("correction/ghost",))
        return True

    def _correction_up(self, event):
        drag, self.correction_drag = self.correction_drag, None
        if not drag:
            return False
        self.observation_armed = False
        self.canvas.delete("correction/ghost")
        plan = self._motion_plan()
        if (drag["source"] != self.current_source_id or drag["generation"] != self.project_generation or drag["frame"] != self.index
                or not plan or drag["move"] != plan["move_id"] or drag["anchor"] != plan["anchor_frame"]):
            self.tell("录像帧或起手已改变，已取消这次拖动。")
            return True
        if drag["kind"] == "step":
            if abs(event.x-drag["start"][0]) >= 3:
                projection = drag["projection"]
                fraction = (event.x-projection["start_x"]) / (projection["direction"]*max(1, projection["spread"]))
                offset = round(max(0, min(1, fraction))*projection["end_ms"])
                steps = copy.deepcopy(self._video_move()["steps"])
                step = steps[drag["step"]]
                step["offset_ms"] = offset
                selected = sorted(steps, key=lambda row: row["offset_ms"]).index(step)
                self.guard(lambda: self._commit_video_steps(steps, selected))
        else:
            point = self._pixel_point(event.x, event.y)
            if point:
                if drag["kind"] == "origin":
                    self._motion_plan()["origin"] = dict(x=point[0], y=point[1])
                    self._motion_plan().pop("calibration", None)
                    self._changed()
                else:
                    self._store_observation(drag["frame"], point)
        self._redraw_motion()
        return True

    def _draw_corrections(self):
        plan = self._motion_plan()
        if not plan or not self.video_bounds or self.live_view:
            return
        left, top, width, height = self.video_bounds
        for row in plan.get("observations", []):
            if row["frame_index"] == self.index:
                x, y = left+row["x"]*width/self.source.width, top+row["y"]*height/self.source.height
                self.canvas.create_oval(x-7, y-7, x+7, y+7, outline="#ffbb72", width=3, tags=("correction/observation",))
                self.canvas.create_text(x+10, y-10, text="人工位置样本", anchor="sw", fill="#ffbb72", tags=("correction/observation",))

    def export_runtime_profile(self):
        from .dodge_profile import export_profile
        source, _move = self._require_motion()
        if not self._motion_plan() or self._motion_plan()["origin"] is None:
            raise ValueError("先定位招式起手并设置初始角色位置，再导出运行规则。")
        self._write_settings()
        weights = self.weights_path.get().strip()
        model = Path(weights).with_suffix(".onnx") if weights else None
        if model is None or not model.is_file():
            chosen = filedialog.askopenfilename(title="选择起手检测ONNX模型", filetypes=[("ONNX", "*.onnx")], parent=self.root)
            if not chosen:
                return
            model = Path(chosen)
        output = self._new_job_dir("boss-profile") / "boss-profile.json"
        export_profile(self.project, source["id"], model, output)
        self.runtime_profile_path = output
        self.runtime_profile_project = copy.deepcopy(self.project)
        self.runtime_profile_source = source["id"]
        self.profile_info.set("已导出本招修正规则：" + str(output))

    def _require_runtime_profile(self):
        if not self.runtime_profile_path or not self.runtime_profile_path.is_file():
            raise ValueError("先导出本招规则。")
        self._write_settings()
        if self.project != self.runtime_profile_project or self.current_source_id != self.runtime_profile_source:
            raise ValueError("工程或修正参数已改变，请重新导出本招规则。")
        return self.runtime_profile_path

    def _profile_worker(self):
        from .editor import REPO
        candidate = REPO / "build/boss-profile-worker/Ninja3Worker.exe"
        if not candidate.is_file():
            raise ValueError("缺少支持修正规则的 Worker，请先构建 build/boss-profile-worker。")
        return candidate

    def _verify_profile(self, profile, worker):
        result = subprocess.run([str(worker), "--mode", "verify-boss-profile", "--boss-profile", str(profile)],
            capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=120,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        if result.returncode:
            raise ValueError((result.stderr or result.stdout)[-3000:])
        events = [json.loads(line) for line in result.stdout.splitlines() if line.startswith("{")]
        if not any(event.get("event") == "verification" and event.get("value", {}).get("passed") for event in events):
            raise ValueError("Worker没有返回规则校验成功回执。")
        return result.stdout

    def verify_runtime_profile(self):
        if self.control_busy:
            raise ValueError("已有控制或校验请求未完成。")
        profile, worker = self._require_runtime_profile(), self._profile_worker()
        self.control_busy = True
        self.profile_info.set("正在离线校验模型、类别和修正时序…")

        def done(log):
            self.control_busy = False
            self.profile_info.set("修正规则及ONNX类别校验通过；未连接游戏。")
            self._append_log(log)
        self._background(lambda: self._verify_profile(profile, worker), done)

    def start_corrected_dodge(self, observe_only=False):
        if self.control_busy:
            raise ValueError("已有控制或校验请求未完成。")
        profile, worker = self._require_runtime_profile(), self._profile_worker()
        client = self._client()
        folder, index = self.mumu_folder.get().strip(), int(self.mumu_index.get())
        log = self._new_job_dir("profile-control") / "service.log"
        self.control_busy = True
        self.profile_launch_cancel.clear()
        self.profile_info.set("正在校验并启动修正规则" + ("观察…" if observe_only else "躲避…"))

        def start():
            from .live_session import ControlService, ensure_no_other_worker
            self._verify_profile(profile, worker)
            if self.profile_launch_cancel.is_set():
                raise ValueError("已取消修正规则启动。")
            try:
                status = client.status()
            except RuntimeError:
                status = None
            if status and status.get("state") in ("starting", "running", "paused", "stopping"):
                raise ValueError("已有Worker活动，请先停止后再运行修正规则。")
            ensure_no_other_worker(index)
            if self.profile_launch_cancel.is_set():
                raise ValueError("已取消修正规则启动。")
            if status and Path(status.get("worker", "")).resolve() != worker.resolve():
                if not self.live_service or not self.live_service.process or self.live_service.process.poll() is not None:
                    raise ValueError("已有控制服务使用另一版Worker，请在原端退出服务后重试。")
                self.live_service.stop()
                status = None
            if status is None:
                if self.live_service is None:
                    self.live_service = ControlService()
                self.live_service.start(sys.executable, folder, index, worker, endpoint=client.endpoint, log_path=log)
                # The service's ready event is asynchronous; wait briefly for its local listener.
                import time
                for _attempt in range(40):
                    try:
                        client.status()
                        break
                    except RuntimeError:
                        time.sleep(.1)
                else:
                    raise ValueError("控制服务尚未就绪，请查看服务日志。")
            if self.profile_launch_cancel.is_set():
                raise ValueError("已取消修正规则启动。")
            return client.start_profile(profile, observe_only=observe_only)

        def done(result):
            self.control_busy = False
            self.profile_info.set("修正规则已启动" + ("（仅观察，无输入）" if observe_only else "（当前隼白战斗）"))
            self._control_done(result)
        self._background(start, done)
