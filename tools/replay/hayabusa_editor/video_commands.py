"""Video command editing; trajectories are a configurable offline simulation."""
from __future__ import annotations

import bisect
import copy
import tkinter as tk
from tkinter import ttk

from . import debug_project as project_data
from . import motion_preview
from .manual_correction import ManualCorrectionEditor


ACTION_LABELS = {"Jump": "跳跃", "FlipUp": "上翻", "FlipDown": "下翻", "Drop": "下落",
                 "Roll": "翻滚", "Wait": "等待", "Weapon": "武器", "Ninjutsu": "忍术"}


class VideoCommandEditor(ManualCorrectionEditor):
    def _init_video_commands(self):
        self.video_step_index = None
        self.motion_origin_armed = False
        self.motion_rope_armed = False
        self.motion_rows = []
        self.command_drag = None
        self.command_drag_moved = False
        self.video_commands_source_id = None
        self.show_yolo = tk.BooleanVar(value=True)
        self.show_motion = tk.BooleanVar(value=True)
        self.motion_time_spread = tk.BooleanVar(value=True)
        self.video_marks.pack_forget()
        self.video_cue_row.pack_forget()
        panel = ttk.Frame(self.canvas.master)
        panel.pack(fill="x", pady=3)
        self.video_commands = panel
        row = ttk.Frame(panel)
        row.pack(fill="x", pady=2)
        ttk.Label(row, text="当前招式").pack(side="left")
        self.video_move_choice = tk.StringVar()
        self.video_move_picker = ttk.Combobox(row, textvariable=self.video_move_choice, state="readonly", width=22)
        self.video_move_picker.pack(side="left", padx=3, fill="x", expand=True)
        self.video_move_picker.bind("<<ComboboxSelected>>", self._video_move_selected)
        for title, fn in [("此帧为招式起手", self.set_motion_anchor), ("定位YOLO起手", self.detect_motion_anchor)]:
            ttk.Button(row, text=title, command=lambda callback=fn: self.guard(callback)).pack(side="left", padx=2)
        row = ttk.Frame(panel)
        row.pack(fill="x", pady=2)
        ttk.Label(row, text="当前帧插入").pack(side="left")
        for action in ("Jump", "FlipUp", "FlipDown", "Drop", "Roll", "Wait"):
            ttk.Button(row, text=ACTION_LABELS[action], width=5,
                       command=lambda value=action: self.guard(lambda: self.insert_video_command(value))).pack(side="left", padx=1)
        ttk.Label(row, text="按住 ms").pack(side="left", padx=(8, 2))
        self.command_hold = tk.StringVar(value="25")
        ttk.Entry(row, textvariable=self.command_hold, width=5).pack(side="left")
        row = ttk.Frame(panel)
        row.pack(fill="x", pady=2)
        for title, fn in [("点选起始角色", self.arm_motion_origin), ("运动参数…", self.motion_parameters),
                          ("更新按住", self.update_video_hold), ("删除指令", self.remove_video_command)]:
            ttk.Button(row, text=title, command=lambda callback=fn: self.guard(callback)).pack(side="left", padx=1)
        ttk.Checkbutton(row, text="YOLO 框", variable=self.show_yolo, command=self.draw).pack(side="left", padx=(8, 1))
        ttk.Checkbutton(row, text="预测轨迹", variable=self.show_motion, command=self._redraw_motion).pack(side="left")
        ttk.Checkbutton(row, text="时间展开", variable=self.motion_time_spread, command=self._redraw_motion).pack(side="left")
        self._init_manual_correction(panel)
        self.motion_info = tk.StringVar(value="先选择招式并定位起手，再在视频当前帧插入指令。")
        ttk.Label(panel, textvariable=self.motion_info, foreground=self.accent, wraplength=760).pack(anchor="w", pady=2)
        self.timeline.configure(height=104)
        self.timeline.bind("<ButtonPress-1>", self._command_down)
        self.timeline.bind("<B1-Motion>", self._command_drag)
        self.timeline.bind("<ButtonRelease-1>", self._command_up)
        self.timeline.bind("<Button-3>", self._video_command_menu)
        self.canvas.bind("<Button-3>", self._video_command_menu)

    def _motion_source(self):
        if self.live_view or getattr(self, "motion_mounting", False) or not self.current_source_id:
            return None
        return self._item("sources", self.current_source_id)

    def _motion_plan(self):
        source = self._motion_source()
        return source.get("motion_plan") if source else None

    def _video_move(self):
        return self._item("moves", self._id(self.video_move_choice.get()))

    def _refresh_video_commands(self):
        if not hasattr(self, "video_move_picker"):
            return
        choices = [f'{move["id"]} · {move["name"]}' for move in self.project["moves"]]
        self.video_move_picker.configure(values=choices)
        plan = self._motion_plan()
        wanted = plan["move_id"] if plan else self._id(self.video_move_choice.get())
        if self.video_commands_source_id != self.current_source_id and not plan:
            onset = next((row for row in self.project["annotations"]
                          if row["source_id"] == self.current_source_id and row["role"] == "onset"), None)
            wanted = onset["move_id"] if onset else wanted
        self.video_commands_source_id = self.current_source_id
        choice = next((item for item in choices if self._id(item) == wanted), choices[0] if choices else "")
        self.video_move_choice.set(choice)
        self.video_step_index = None
        self.motion_origin_armed = False
        self.motion_rope_armed = False
        self._redraw_motion()
        self.observation_armed = False
        self.correction_drag = None
        self.canvas.delete("correction/ghost")

    def _video_move_selected(self, _event=None):
        plan = self._motion_plan()
        move = self._video_move()
        if plan and move and plan["move_id"] != move["id"]:
            self._motion_source().pop("motion_plan")
            self._changed()
            self.tell("招式已切换，请重新定位这招的起手，不能沿用另一招的识别零点。")
        self.video_step_index = None
        self._redraw_motion()

    def _require_motion(self):
        source, move = self._motion_source(), self._video_move()
        if not source or not self.source:
            raise ValueError("先打开录像；录制完成后可打开录像调试。")
        if not move:
            raise ValueError("先在 Boss 与躲避页新增招式，再从视频下方选择。")
        return source, move

    def _origin_at(self, frame):
        boxes = [row["xyxy"] for row in self.project["annotations"]
                 if row["source_id"] == self.current_source_id and row["frame_index"] == frame and row["role"] == "player"]
        if not boxes:
            prediction = self.inference_rows.get((self.current_source_id, frame), {})
            players = sorted((row for row in prediction.get("boxes", []) if row["class_name"] == "player"),
                             key=lambda row: row["confidence"], reverse=True)
            boxes = [row["xyxy"] for row in players]
        if boxes:
            left, top, right, bottom = boxes[0]
            return dict(x=(left + right) / 2, y=(top + bottom) / 2)
        return None

    def set_motion_anchor(self, basis="manual", frame=None, seek=True):
        source, move = self._require_motion()
        frame = self.index if frame is None else frame
        if not source["start_frame"] <= frame < source["end_frame_exclusive"]:
            raise ValueError("招式起手必须在当前录像片段内。")
        previous = source.get("motion_plan", {})
        self.cancel_box()
        origin = self._origin_at(frame) or previous.get("origin")
        parameters = previous.get("parameters") or motion_preview.default_parameters(source["width"], source["height"])
        source["motion_plan"] = dict(move_id=move["id"], anchor_frame=frame, origin=origin,
                                     parameters=parameters, anchor_basis=basis)
        if previous.get("anchor_frame") == frame and "observations" in previous:
            source["motion_plan"]["observations"] = previous["observations"]
        self.video_step_index = None
        self._changed()
        if seek:
            self.pause()
            self.seek(frame)
        self._redraw_motion()
        self.tell("招式起手为指令零点；已有指令延迟保持不变，整组计划随起手平移。")

    def _adopt_detected_onset(self, result):
        source, move = self._motion_source(), self._video_move()
        if (source and move and not self._motion_plan() and result["source_id"] == source["id"]
                and source["start_frame"] <= result["frame_index"] < source["end_frame_exclusive"]
                and any(box["class_name"] == move["class_name"] for box in result.get("boxes", []))):
            self.set_motion_anchor(basis="yolo", frame=result["frame_index"], seek=False)

    def detect_motion_anchor(self):
        source, move = self._require_motion()
        matches = [frame for (identifier, frame), result in self.inference_rows.items()
                   if identifier == source["id"] and source["start_frame"] <= frame < source["end_frame_exclusive"]
                   and any(box["class_name"] == move["class_name"] for box in result.get("boxes", []))]
        if not matches:
            raise ValueError("尚未检测到所选招式的起手类别。先运行录像检测，或在确认起手的当前帧点“此帧为招式起手”。")
        self.set_motion_anchor(basis="yolo", frame=min(matches))

    def arm_motion_origin(self):
        if not self._motion_plan():
            raise ValueError("先定位招式起手。")
        self.cancel_box()
        self.pending_role = False
        self.pause()
        self.seek(self._motion_plan()["anchor_frame"])
        self.motion_origin_armed = True
        self.tell("在起手帧点击角色中心，作为模拟初始位置；Esc 取消。")

    def _place_motion_origin(self, event):
        if not (getattr(self, "motion_origin_armed", False) or getattr(self, "motion_rope_armed", False)):
            return False
        point = self._pixel_point(event.x, event.y)
        if point:
            plan = self._motion_plan()
            if plan:
                if self.motion_rope_armed:
                    plan["parameters"]["rope_y"] = point[1]
                else:
                    plan["origin"] = dict(x=point[0], y=point[1])
                self._changed()
            self.motion_origin_armed = False
            self.motion_rope_armed = False
            self._redraw_motion()
        return True

    def _commit_video_steps(self, steps, selected=None):
        move = self._video_move()
        updated = copy.deepcopy(self.project)
        next(row for row in updated["moves"] if row["id"] == move["id"])["steps"] = sorted(steps, key=lambda row: row["offset_ms"])
        errors = project_data.validate_project(updated)
        if errors:
            raise ValueError("；".join(errors))
        self.project = updated
        self._changed()
        if self.selected_move() and self.selected_move()["id"] == move["id"]:
            self.pick_move()
        self.video_step_index = selected
        self._redraw_motion()

    def insert_video_command(self, action):
        source, move = self._require_motion()
        plan = self._motion_plan()
        if not plan:
            raise ValueError("先定位招式起手，它是所有指令的时间零点。")
        if not plan["anchor_frame"] <= self.index < source["end_frame_exclusive"]:
            raise ValueError("指令必须从招式起手开始，且位于当前片段内。")
        self.pause()
        offset = round(self.source.ts[self.index] - self.source.ts[plan["anchor_frame"]])
        step = dict(offset_ms=offset, action=action, hold_ms=int(self.command_hold.get()))
        steps = copy.deepcopy(move["steps"]) + [step]
        selected = sorted(steps, key=lambda row: row["offset_ms"]).index(step)
        self._commit_video_steps(steps, selected)
        self.tell(f'已在起手后 {offset}ms 插入{ACTION_LABELS[action]}；拖动时间轴指令块可改时机。')

    def remove_video_command(self):
        move = self._video_move()
        if move and self.video_step_index is not None and self.video_step_index < len(move["steps"]):
            steps = copy.deepcopy(move["steps"])
            steps.pop(self.video_step_index)
            self._commit_video_steps(steps)

    def update_video_hold(self):
        move = self._video_move()
        if move and self.video_step_index is not None and self.video_step_index < len(move["steps"]):
            steps = copy.deepcopy(move["steps"])
            steps[self.video_step_index]["hold_ms"] = int(self.command_hold.get())
            self._commit_video_steps(steps, self.video_step_index)

    def _motion_status(self):
        plan, move = self._motion_plan(), self._video_move()
        if not plan or not self.source or not move:
            self.motion_info.set("选择招式 → 定位起手 → 点选起始角色 → 在当前帧点动作按钮；右键画面也可插入。")
            return
        basis = "YOLO识别" if plan.get("anchor_basis") == "yolo" else "人工确认"
        offset = self.source.ts[self.index] - self.source.ts[plan["anchor_frame"]]
        text = f'{move["name"]} · {basis}起手帧 {plan["anchor_frame"]} = 0ms · 当前 {offset:+.0f}ms · {len(move["steps"])} 条指令'
        if plan["origin"] is None:
            text += " · 请点选起始角色后预览轨迹"
        else:
            text += " · 模拟预览（运动参数可校准）"
        self.motion_info.set(text)

    def _redraw_motion(self):
        self._motion_status()
        self.draw_timeline()
        self.draw()

    def _simulate_motion(self):
        plan, move, source = self._motion_plan(), self._video_move(), self._motion_source()
        if not plan or not move or not self.source or plan["origin"] is None:
            self.motion_rows = []
            return []
        duration = self.source.ts[source["end_frame_exclusive"] - 1] - self.source.ts[plan["anchor_frame"]]
        last = max((step["offset_ms"] for step in move["steps"]), default=0)
        end = min(duration, max(2000, last + 2000))
        times = list(range(0, max(1, int(end)), 20))
        if times[-1] < end:
            times.append(end)
        self.motion_rows = motion_preview.simulate(plan, move["steps"], times, source["width"], source["height"])
        return self.motion_rows

    def _draw_motion(self):
        if not hasattr(self, "show_motion") or self.live_view or not self._motion_plan():
            self.motion_rows = []
            return
        rows = self._simulate_motion()
        if not self.show_motion.get() or not rows:
            return
        left, top, width, height = self.video_bounds
        sx, sy = width / self.source.width, height / self.source.height
        xy = lambda point: (left + point["x"] * sx, top + point["y"] * sy)
        plan = self._motion_plan()
        start_x = left + plan["origin"]["x"] * sx
        margin = min(18, width * .03)
        forward = left + width - margin - start_x
        backward = start_x - left - margin
        direction = 1 if forward >= backward else -1
        spread = max(forward, backward, 0) * .9
        expanded = self.motion_time_spread.get()
        duration = self._timeline_span()[1] - self.source.ts[plan["anchor_frame"]]
        self.motion_projection = dict(start_x=start_x, direction=direction, spread=spread, end_ms=max(1, duration))

        def project(point):
            x, y = xy(point)
            if expanded:
                x = start_x + direction * spread * point["ms"] / self.motion_projection["end_ms"]
            return x, y

        dots = [coordinate for point in rows for coordinate in project(point)]
        if len(dots) > 3:
            self.canvas.create_line(*dots, fill="#69e1be", width=3, tags=("motion/path",))
        rope = top + plan["parameters"]["rope_y"] * sy
        self.canvas.create_line(left, rope, left + width, rope, fill="#69e1be", dash=(3, 6), tags=("motion/rope",))
        current = self.source.ts[self.index] - self.source.ts[plan["anchor_frame"]]
        if current >= 0:
            move = self._video_move()
            marker = motion_preview.simulate(plan, move["steps"], [current], self.source.width, self.source.height)[0]
            x, y = xy(marker)
            self.canvas.create_oval(x-8, y-8, x+8, y+8, outline="#70d6ff", width=3, tags=("motion/body",))
            self.canvas.create_text(x-12, y-14, anchor="se", fill="#70d6ff", text="屏幕预测位置", tags=("motion/body-label",))
            if expanded and current <= rows[-1]["ms"]:
                px, py = project(marker)
                self.canvas.create_oval(px-4, py-4, px+4, py+4, fill="#69e1be", outline="", tags=("motion/progress",))
        for i, step in enumerate(self._video_move()["steps"]):
            if step["offset_ms"] > rows[-1]["ms"]:
                continue
            point = rows[min(bisect.bisect_left([row["ms"] for row in rows], step["offset_ms"]), len(rows)-1)]
            x, y = project(point)
            self.canvas.create_oval(x-4, y-4, x+4, y+4, fill="#edbd60", outline="", tags=("motion/node", f"motion:step:{i}"))
            self.canvas.create_text(x+10+(i % 2)*60, y-12-(i % 3)*14, anchor="w", fill="#edbd60",
                text=f'{i+1}.{ACTION_LABELS[step["action"]]} +{step["offset_ms"]}ms', tags=("motion/label", f"motion:step:{i}"))
        if expanded:
            arrow = "时间 →" if direction > 0 else "← 时间"
            caption = f"时间展开 · {arrow} · 横向为时间，非横向位移"
            for point, label in ((rows[0], "起手 0ms"), (rows[-1], f'+{rows[-1]["ms"]:.0f}ms')):
                x, y = project(point)
                self.canvas.create_text(x, y+16, anchor="n", text=label, fill="#69e1be", tags=("motion/time-label",))
        else:
            caption = "屏幕坐标轨迹 · 横向位置固定时会重叠为竖线"
        self.canvas.create_text(left+10, top+12, anchor="nw", text=caption, fill="#69e1be", tags=("motion/caption",))

    def _timeline_span(self):
        source = self._motion_source()
        if not source or not self.source:
            return 0, 1
        return self.source.ts[source["start_frame"]], self.source.ts[source["end_frame_exclusive"]-1]

    def _time_x(self, ms):
        start, end = self._timeline_span()
        return 12 + (self.timeline.winfo_width()-24) * (ms-start) / max(1, end-start)

    def _timeline_frame(self, x):
        start, end = self._timeline_span()
        ms = start + min(1, max(0, (x-12)/max(1, self.timeline.winfo_width()-24))) * (end-start)
        i = bisect.bisect_left(self.source.ts, ms)
        return min((min(i, self.source.count-1), max(0, i-1)), key=lambda index: abs(self.source.ts[index]-ms))

    def draw_timeline(self):
        if not hasattr(self, "video_move_picker"):
            return super().draw_timeline()
        cv = self.timeline
        cv.delete("all")
        if not self.source or self.live_view or getattr(self, "motion_mounting", False):
            return
        width = max(24, cv.winfo_width())
        cv.create_line(12, 34, width-12, 34, fill="#35586c")
        cv.create_text(12, 92, anchor="w", text="拖动指令块调整时机 · 下方曲线为预测高度", fill="#9ab2c5")
        plan, move = self._motion_plan(), self._video_move()
        if plan and move:
            at = self.source.ts[plan["anchor_frame"]]
            x = self._time_x(at)
            cv.create_line(x, 0, x, 83, fill="#edbd60", width=2, tags=("onset/anchor",))
            cv.create_text(x+4, 43, anchor="w", text="起手 0ms", fill="#edbd60", tags=("onset/anchor",))
            rows = self._simulate_motion()
            if self.show_motion.get() and len(rows) > 1:
                dots = [coordinate for row in rows for coordinate in
                        (self._time_x(at+row["ms"]), 48+32*row["y"]/self.source.height)]
                cv.create_line(*dots, fill="#69e1be", width=2, tags=("motion/height",))
            for i, step in enumerate(move["steps"]):
                x = self._time_x(at+step["offset_ms"])
                right = max(x+4, self._time_x(at+step["offset_ms"]+step["hold_ms"]))
                color = "#69e1be" if i == self.video_step_index else "#7da5ce"
                tag = f"command:{i}"
                cv.create_rectangle(x-3, 18, right, 35, fill=color, outline="", tags=(tag, "command"))
                cv.create_text(x+2, 8 if i % 2 == 0 else 43, text=f'{i+1} {ACTION_LABELS[step["action"]]}',
                               fill=color, anchor="w", tags=(tag, "command"))
                if at+step["offset_ms"] > self._timeline_span()[1]:
                    cv.create_text(width-12, 92, anchor="e", text="部分指令超出片段", fill="#f78377")
        x = self._time_x(self.source.ts[self.index])
        cv.create_line(x, 0, x, 82, fill="#dce8f0", tags=("playhead",))

    def _command_down(self, event):
        if not self.source or self.live_view:
            return
        hit = self.timeline.find_overlapping(event.x-3, event.y-3, event.x+3, event.y+3)
        indices = [int(tag.split(":")[1]) for item in hit for tag in self.timeline.gettags(item) if tag.startswith("command:")]
        self.pause()
        if indices and self._motion_plan():
            self.video_step_index = indices[-1]
            step = self._video_move()["steps"][self.video_step_index]
            self.command_hold.set(str(step["hold_ms"]))
            self.command_drag = self.video_step_index
            self.command_drag_start_x = event.x
            self.command_drag_moved = False
            ms = self.source.ts[self._motion_plan()["anchor_frame"]] + step["offset_ms"]
            self.seek(min(self.source.count-1, bisect.bisect_left(self.source.ts, ms)))
        else:
            self.command_drag = None
            self.video_step_index = None
            self.seek(self._timeline_frame(event.x))
        self.draw_timeline()

    def _command_drag(self, event):
        if self.command_drag is None:
            return
        if abs(event.x-self.command_drag_start_x) < 3 and not self.command_drag_moved:
            return
        self.command_drag_moved = True
        self.seek(self._timeline_frame(event.x))

    def _command_up(self, _event):
        if self.command_drag is None:
            return
        index, self.command_drag = self.command_drag, None
        if not self.command_drag_moved:
            return
        plan, move = self._motion_plan(), self._video_move()
        if self.index < plan["anchor_frame"]:
            self.tell("指令不能早于招式起手；原指令时间保持不变。")
            return
        steps = copy.deepcopy(move["steps"])
        step = steps[index]
        step["offset_ms"] = round(self.source.ts[self.index]-self.source.ts[plan["anchor_frame"]])
        selected = sorted(steps, key=lambda row: row["offset_ms"]).index(step)
        self.guard(lambda: self._commit_video_steps(steps, selected))

    def _video_command_menu(self, event):
        if not self.source or self.live_view:
            return
        self.pause()
        if event.widget is self.timeline:
            self.seek(self._timeline_frame(event.x))
        menu = tk.Menu(self.root, tearoff=False)
        menu.add_command(label="此帧为招式起手（时间零点）", command=lambda: self.guard(self.set_motion_anchor))
        menu.add_command(label="点选模拟绳线", command=lambda: self.guard(self.arm_motion_rope))
        menu.add_separator()
        for action, label in ACTION_LABELS.items():
            menu.add_command(label=f"在当前帧插入{label}", command=lambda value=action: self.guard(lambda: self.insert_video_command(value)))
        menu.add_separator()
        menu.add_command(label="删除选中指令", command=self.remove_video_command)
        menu.tk_popup(event.x_root, event.y_root)
        menu.grab_release()

    def arm_motion_rope(self):
        if not self._motion_plan():
            raise ValueError("先定位招式起手。")
        self.cancel_box()
        self.pending_role = False
        self.pause()
        self.seek(self._motion_plan()["anchor_frame"])
        self.motion_rope_armed = True
        self.tell("点击画面中的绳线，设置模拟的落点基准；Esc 取消。")

    def motion_parameters(self):
        plan = self._motion_plan()
        if not plan:
            raise ValueError("先定位招式起手。")
        window = tk.Toplevel(self.root)
        window.title("轨迹运动参数 · 模拟预览")
        window.transient(self.root)
        values = {}
        labels = {"rope_y": "绳线 Y（原图像素）", "jump_speed": "跳跃初速（像素/秒）", "gravity": "重力（像素/秒²）",
                  "flip_ms": "翻转耗时（毫秒）", "drop_speed": "下落速度（像素/秒）", "horizontal_speed": "水平速度（像素/秒）",
                  "initial_vy": "起始纵向速度（像素/秒）", "reaction_ms": "动作反应延迟（毫秒）"}
        for row, (key, value) in enumerate(plan["parameters"].items()):
            ttk.Label(window, text=labels.get(key, key)).grid(row=row, column=0, padx=10, pady=4, sticky="w")
            values[key] = tk.StringVar(value=str(value))
            ttk.Entry(window, textvariable=values[key], width=14).grid(row=row, column=1, padx=10, pady=4)
        note = "参数初值来自既有运动估计，尚未实机校准。用录像对照调整绳线、跳跃高度和翻转耗时；按住时长不等于飞行时长。"
        ttk.Label(window, text=note, wraplength=440).grid(row=len(values), column=0, columnspan=2, padx=10, pady=8)
        generation, source_id = self.project_generation, self.current_source_id

        def apply():
            if generation != self.project_generation or source_id != self.current_source_id:
                window.destroy()
                return
            candidate = copy.deepcopy(self._motion_plan())
            candidate["parameters"] = {key: float(value.get()) for key, value in values.items()}
            errors = motion_preview.validate_plan(candidate, self._motion_source(), self.project["moves"])
            if errors:
                raise ValueError("；".join(errors))
            self._motion_source()["motion_plan"] = candidate
            self._changed()
            self._redraw_motion()
            window.destroy()
        ttk.Button(window, text="应用并预览", command=lambda: self.guard(apply)).grid(row=len(values)+1, column=0, columnspan=2, pady=10)
        ttk.Button(window, text="回到画面点选绳线", command=lambda: (window.destroy(), self.arm_motion_rope())).grid(
            row=len(values)+2, column=0, columnspan=2, pady=(0, 10))
