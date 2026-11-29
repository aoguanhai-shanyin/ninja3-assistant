"""Boss annotation, model and live-recording workspace built on the existing editor."""
from __future__ import annotations

import argparse
import copy
import json
import os
from pathlib import Path
import queue
import sys
import tempfile
import threading
import time
import tkinter as tk
from tkinter import filedialog, messagebox, simpledialog, ttk

import cv2
from PIL import Image, ImageTk

from .editor import COMMANDS, Editor, REPO, atomic
from . import debug_project as project_data
from .video_commands import VideoCommandEditor

ROLE_NAMES = {"Boss": "boss", "玩家": "player", "招式起手": "onset", "攻击特效": "attack"}
ROLE_COLORS = {"boss": "#edbd60", "player": "#70d6ff", "onset": "#69e1be", "attack": "#ea9df4"}
STATE = REPO / "data/runtime/boss-debugger/last-project.json"


class BossDebugger(VideoCommandEditor, Editor):
    def __init__(self, root):
        self.project = project_data.new_project()
        self.project_path = None
        self.current_source_id = None
        self.dirty = False
        self.box_armed = False
        self.box_start = None
        self.drag_box = None
        self.inference_rows = {}
        self.inference_source = None
        self.detection_session = None
        self.pending_detection = None
        self.job = None
        self.job_kind = None
        self.ui_events = queue.Queue()
        self.live_recorder = None
        self.live_client = None
        self.live_service = None
        self.live_image = None
        self.live_sequence = -1
        self.live_latest_image = None
        self.live_latest_sequence = -1
        self.live_view = False
        self.closing = False
        self.last_dataset = None
        self.latest_recording = None
        self.recording_folder = None
        self.live_source_id = None
        self.control_busy = False
        self.job_log_offset = 0
        self.job_source_id = None
        self.project_generation = 0
        self.job_generation = None
        self.loaded_model_path = ""
        self.preview_temp = tempfile.TemporaryDirectory(prefix="boss-debugger-preview-")
        self.preview_last_key = None
        super().__init__(root)
        self.clock_widget.pack_forget()
        self.clock_widget.pack(side="bottom", fill="x", pady=(4, 0), before=self.clock_widget.master.winfo_children()[0])
        root.title("Boss 训练与战斗调试器")
        root.geometry("1540x940")
        root.minsize(1120, 760)
        style = ttk.Style()
        style.configure("TNotebook", background=self.bg, borderwidth=0)
        style.configure("TNotebook.Tab", background="#24374a", foreground=self.ink, padding=(9, 7))
        style.map("TNotebook.Tab", background=[("selected", "#35586c")], foreground=[("selected", self.accent)])
        style.map("TCombobox", fieldbackground=[("readonly", self.top)], foreground=[("readonly", self.ink)])
        style.configure("TProgressbar", background=self.accent, troughcolor=self.top)
        self._toolbar()
        self._annotation_tab()
        self._boss_tab()
        self._model_tab()
        self._live_tab()
        self._init_video_commands()
        self._loading_settings = False
        for variable in (self.python_path, self.weights_path, self.model_device, self.model_size, self.model_epochs,
                         self.model_batch, self.model_conf, self.dataset_path, self.output_root, self.endpoint,
                         self.mumu_folder, self.mumu_index, self.worker_path, self.record_root, self.record_fps, self.record_codec):
            variable.trace_add("write", lambda *_args: self._settings_changed())
        self.tabs.select(self.annotation_page)
        self.canvas.bind("<ButtonPress-1>", self._box_down)
        self.canvas.bind("<B1-Motion>", self._box_drag)
        self.canvas.bind("<ButtonRelease-1>", self._box_up)
        root.bind("<Control-s>", lambda _e: self.save_project())
        root.bind("<Escape>", lambda _e: self.cancel_box())
        self.refresh_project()
        self.tell("导入录像 → 配置 Boss / 招式 → 框选起手 → 导出数据集 → 训练与检测")
        self.poll_after = root.after(100, self._poll)

    def _toolbar(self):
        for child in self.toolbar.winfo_children():
            child.destroy()
        ttk.Label(self.toolbar, text="Boss 调试器", foreground=self.accent,
                  font=("Microsoft YaHei UI", 17, "bold")).pack(side="left", padx=(0, 16))
        for title, callback in [("新建工程", self.new_project), ("打开调试工程…", self.open_project),
                                ("保存工程", self.save_project), ("导入录像…", self.import_video)]:
            ttk.Button(self.toolbar, text=title, command=callback).pack(side="left", padx=3)
        history = ttk.Menubutton(self.toolbar, text="历史编辑功能")
        menu = tk.Menu(history, tearoff=False)
        for label, callback in [("#09 已确认实战", self.known09), ("原生 185 回放", self.native),
                                ("打开旧编辑工程…", self.load), ("保存旧片段工程…", self.save),
                                ("导出旧确认指令…", self.export), ("隔离 Worker 只读校验…", self.worker_verify)]:
            menu.add_command(label=label, command=callback)
        history.configure(menu=menu)
        history.pack(side="left", padx=6)
        self.project_caption = tk.StringVar(value="未保存的新工程")
        ttk.Label(self.toolbar, textvariable=self.project_caption, foreground=self.accent).pack(side="left", padx=8)

    def _entry(self, parent, label, value="", width=30, row=None):
        variable = tk.StringVar(value=str(value))
        if row is None:
            line = ttk.Frame(parent)
            line.pack(fill="x", pady=3)
            ttk.Label(line, text=label, width=12).pack(side="left")
            ttk.Entry(line, textvariable=variable, width=width).pack(side="left", fill="x", expand=True)
        else:
            ttk.Label(parent, text=label).grid(row=row, column=0, sticky="w", padx=3, pady=3)
            ttk.Entry(parent, textvariable=variable, width=width).grid(row=row, column=1, sticky="ew", padx=3, pady=3)
        return variable

    def _annotation_tab(self):
        page = ttk.Frame(self.tabs, padding=8)
        self.annotation_page = page
        self.tabs.insert(0, page, text="录像标注")
        self.source_choice = tk.StringVar()
        self.source_picker = ttk.Combobox(page, textvariable=self.source_choice, state="readonly")
        self.source_picker.pack(fill="x", pady=3)
        self.source_picker.bind("<<ComboboxSelected>>", self.select_source)
        row = ttk.Frame(page)
        row.pack(fill="x", pady=3)
        ttk.Label(row, text="片段组").pack(side="left")
        self.group_name = tk.StringVar()
        ttk.Entry(row, textvariable=self.group_name, width=18).pack(side="left", padx=3, fill="x", expand=True)
        self.source_split = tk.StringVar(value="train")
        ttk.Combobox(row, textvariable=self.source_split, values=("train", "val", "test"),
                     width=7, state="readonly").pack(side="left", padx=3)
        ttk.Button(row, text="更新片段", command=lambda: self.guard(self.update_source)).pack(side="left")
        span = ttk.Frame(page)
        span.pack(fill="x", pady=3)
        self.range_start = tk.StringVar(value="0")
        self.range_end = tk.StringVar(value="0")
        for label, var in [("起帧", self.range_start), ("止帧(不含)", self.range_end)]:
            ttk.Label(span, text=label).pack(side="left")
            ttk.Entry(span, textvariable=var, width=7).pack(side="left", padx=3)
        ttk.Button(span, text="另建片段", command=lambda: self.guard(self.add_episode)).pack(side="left", padx=3)
        label = ttk.Frame(page)
        label.pack(fill="x", pady=4)
        self.role = tk.StringVar(value="招式起手")
        ttk.Combobox(label, textvariable=self.role, values=tuple(ROLE_NAMES), state="readonly", width=10).pack(side="left")
        self.annotation_boss = tk.StringVar()
        self.annotation_move = tk.StringVar()
        self.annotation_boss_picker = ttk.Combobox(page, textvariable=self.annotation_boss, state="readonly")
        self.annotation_boss_picker.pack(fill="x", pady=2)
        self.annotation_boss_picker.bind("<<ComboboxSelected>>", lambda _e: self.refresh_move_choices())
        self.annotation_move_picker = ttk.Combobox(page, textvariable=self.annotation_move, state="readonly")
        self.annotation_move_picker.pack(fill="x", pady=2)
        buttons = ttk.Frame(page)
        buttons.pack(fill="x", pady=5)
        for title, callback in [("拖框标注", self.arm_box), ("确认本帧标注", self.review_current),
                                ("删除所选框", self.delete_annotation)]:
            ttk.Button(buttons, text=title, command=lambda fn=callback: self.guard(fn)).pack(side="left", padx=2)
        self.annotation_info = tk.StringVar(value="拖框使用原始视频坐标；无目标帧也需点击确认后才能导出。")
        ttk.Label(page, textvariable=self.annotation_info, wraplength=460).pack(anchor="w", pady=3)
        self.annotation_list = self.tree(page, ("对象", "招式 / 类别", "原图坐标"), (65, 130, 200), 7)
        self.annotation_list.bind("<<TreeviewSelect>>", lambda _e: self.draw())
        ttk.Label(page, text="同一事件使用同一片段组，不能跨训练/验证集。检测框需要人工接纳并确认，才成为训练标注。",
                  wraplength=460).pack(anchor="w", pady=5)

    def _boss_tab(self):
        page = ttk.Frame(self.tabs, padding=8)
        self.tabs.insert(1, page, text="Boss 与躲避")
        self.boss_name = self._entry(page, "Boss 名称", "隼白")
        row = ttk.Frame(page)
        row.pack(fill="x", pady=3)
        ttk.Button(row, text="新增 Boss", command=lambda: self.guard(self.add_boss)).pack(side="left")
        ttk.Button(row, text="修改名称", command=lambda: self.guard(self.rename_boss)).pack(side="left", padx=3)
        self.boss_choice = tk.StringVar()
        self.boss_picker = ttk.Combobox(page, textvariable=self.boss_choice, state="readonly")
        self.boss_picker.pack(fill="x", pady=3)
        self.boss_picker.bind("<<ComboboxSelected>>", self.select_boss)
        self.move_name = self._entry(page, "招式名称", "手里剑四式")
        self.move_class = self._entry(page, "模型类别", "p1_shuriken_4_start")
        row = ttk.Frame(page)
        row.pack(fill="x", pady=3)
        for title, callback in [("新增招式", self.add_move), ("更新招式", self.update_move)]:
            ttk.Button(row, text=title, command=lambda fn=callback: self.guard(fn)).pack(side="left", padx=2)
        self.move_list = self.tree(page, ("招式", "检测类别"), (150, 250), 3)
        self.move_list.bind("<<TreeviewSelect>>", self.pick_move)
        self.move_steps = self.tree(page, ("延迟 ms", "动作", "按住 ms"), (90, 120, 90), 5)
        self.move_steps.bind("<<TreeviewSelect>>", self.pick_move_step)
        row = ttk.Frame(page)
        row.pack(fill="x", pady=4)
        self.move_delay = tk.StringVar(value="0")
        self.move_hold = tk.StringVar(value="25")
        self.move_action = tk.StringVar(value="Jump")
        for title, variable in [("延迟", self.move_delay), ("按住", self.move_hold)]:
            ttk.Label(row, text=title).pack(side="left")
            ttk.Entry(row, textvariable=variable, width=6).pack(side="left", padx=2)
        ttk.Combobox(row, textvariable=self.move_action, values=COMMANDS, state="readonly", width=10).pack(side="left", padx=3)
        row = ttk.Frame(page)
        row.pack(fill="x", pady=3)
        for title, callback in [("新增步骤", self.add_move_step), ("更新步骤", self.update_move_step),
                                ("删除步骤", self.delete_move_step), ("导入片段已确认指令", self.import_steps)]:
            ttk.Button(row, text=title, command=lambda fn=callback: self.guard(fn)).pack(side="left", padx=1)
        ttk.Label(page, text="延迟从招式起手算起。当前配置用于调试计划预览；实机按键由现有 Worker 独占控制。",
                  wraplength=460).pack(anchor="w", pady=4)

    @staticmethod
    def _id(choice):
        return choice.split(" · ", 1)[0] if choice else None

    def _item(self, key, identifier):
        return next((row for row in self.project[key] if row["id"] == identifier), None)

    def _changed(self):
        self.dirty = True
        self.project_caption.set((self.project_path.name if self.project_path else "未保存的新工程") + " *")

    def _allow_replace(self):
        if not self.dirty:
            return True
        answer = messagebox.askyesnocancel("保存修改", "当前调试工程有未保存修改，是否保存？", parent=self.root)
        if answer is None:
            return False
        return self.save_project() if answer else True

    def new_project(self):
        if not self._allow_replace():
            return
        name = simpledialog.askstring("新建调试工程", "工程名称", initialvalue="Boss 调试工程", parent=self.root)
        if name is None:
            return
        self._clear_source()
        self.project_generation += 1
        self.inference_rows.clear()
        self.project = project_data.new_project(name)
        self.project_path = None
        self.current_source_id = None
        self.dirty = False
        self.refresh_project()
        self._load_settings()
        self.tell("新工程已创建；导入录像或开始实机录制。")

    def open_project(self):
        if not self._allow_replace():
            return
        path = filedialog.askopenfilename(filetypes=[("Boss 调试工程", "*.json")], parent=self.root)
        if path:
            self.guard(lambda: self.load_project_path(path))

    def load_project_path(self, path):
        prepared = project_data.load_project(path)
        self._clear_source()
        self.project_generation += 1
        self.inference_rows.clear()
        self.project = prepared
        self.project_path = Path(path).resolve()
        self.current_source_id = None
        self.dirty = False
        self.refresh_project()
        self._load_settings()
        if self.project["sources"]:
            self.mount_project_source(self.project["sources"][0]["id"])
        STATE.parent.mkdir(parents=True, exist_ok=True)
        atomic(STATE, {"project": str(self.project_path)})
        self.tell("已打开调试工程 " + str(self.project_path))

    def save_project(self):
        try:
            self._write_settings()
            path = self.project_path
            if path is None:
                choice = filedialog.asksaveasfilename(defaultextension=".json", initialfile="boss-debugger.json", parent=self.root)
                if not choice:
                    return False
                path = Path(choice).resolve()
            project_data.save_project(path, self.project)
            self.project_path = path
            self.dirty = False
            self.project_caption.set(path.name)
            STATE.parent.mkdir(parents=True, exist_ok=True)
            atomic(STATE, {"project": str(path)})
            self.tell("调试工程已保存 " + str(path))
            return True
        except (OSError, ValueError, KeyError) as exc:
            messagebox.showerror("保存失败", str(exc), parent=self.root)
            return False

    def refresh_project(self):
        self.project_caption.set((self.project_path.name if self.project_path else "未保存的新工程") + (" *" if self.dirty else ""))
        bosses = [f'{b["id"]} · {b["name"]}' for b in self.project["bosses"]]
        for picker in (self.boss_picker, self.annotation_boss_picker):
            picker.configure(values=bosses)
        for variable in (self.boss_choice, self.annotation_boss):
            if variable.get() not in bosses:
                variable.set(bosses[0] if bosses else "")
        sources = [f'{s["id"]} · {Path(s["path"]).name} [{s["start_frame"]}:{s["end_frame_exclusive"]}]' for s in self.project["sources"]]
        self.source_picker.configure(values=sources)
        selected = next((s for s in sources if self._id(s) == self.current_source_id), "")
        self.source_choice.set(selected)
        self.refresh_move_choices()
        self.refresh_move_list()
        self.refresh_annotations()
        self._refresh_video_commands()

    def refresh_move_choices(self):
        boss_id = self._id(self.annotation_boss.get())
        values = [f'{m["id"]} · {m["name"]}' for m in self.project["moves"] if m["boss_id"] == boss_id]
        self.annotation_move_picker.configure(values=values)
        if self.annotation_move.get() not in values:
            self.annotation_move.set(values[0] if values else "")

    def refresh_move_list(self):
        self.move_list.delete(*self.move_list.get_children())
        boss_id = self._id(self.boss_choice.get())
        for move in self.project["moves"]:
            if move["boss_id"] == boss_id:
                self.move_list.insert("", "end", iid=move["id"], values=(move["name"], move["class_name"]))
        self.move_steps.delete(*self.move_steps.get_children())

    def select_boss(self, _event=None):
        boss = self._item("bosses", self._id(self.boss_choice.get()))
        if boss:
            self.boss_name.set(boss["name"])
        self.refresh_move_list()

    def add_boss(self):
        identifier = project_data.add_boss(self.project, self.boss_name.get().strip())
        self._changed()
        self.refresh_project()
        boss = self._item("bosses", identifier)
        self.boss_choice.set(f'{identifier} · {boss["name"]}')
        self.annotation_boss.set(self.boss_choice.get())
        self.refresh_move_choices()
        self.refresh_move_list()

    def rename_boss(self):
        boss = self._item("bosses", self._id(self.boss_choice.get()))
        if not boss or not self.boss_name.get().strip():
            raise ValueError("先选择 Boss 并填写名称。")
        boss["name"] = self.boss_name.get().strip()
        self._changed()
        self.refresh_project()

    def add_move(self):
        identifier = project_data.add_move(self.project, self._id(self.boss_choice.get()), self.move_name.get().strip(), class_name=self.move_class.get().strip())
        self._changed()
        self.refresh_project()
        self.move_list.selection_set(identifier)
        self.pick_move()

    def selected_move(self):
        selected = self.move_list.selection()
        return self._item("moves", selected[0]) if selected else None

    def update_move(self):
        move = self.selected_move()
        if not move:
            raise ValueError("先选择招式。")
        updated = copy.deepcopy(self.project)
        target = next(m for m in updated["moves"] if m["id"] == move["id"])
        target.update(name=self.move_name.get().strip(), class_name=self.move_class.get().strip())
        errors = project_data.validate_project(updated)
        if errors:
            raise ValueError("；".join(errors))
        self.project = updated
        self._changed()
        self.refresh_project()
        self.move_list.selection_set(move["id"])
        self.pick_move()

    def pick_move(self, _event=None):
        move = self.selected_move()
        self.move_steps.delete(*self.move_steps.get_children())
        if not move:
            return
        self.move_name.set(move["name"])
        self.move_class.set(move["class_name"])
        for i, step in enumerate(move["steps"]):
            self.move_steps.insert("", "end", iid=str(i), values=(step["offset_ms"], step["action"], step["hold_ms"]))
        if hasattr(self, "video_move_choice"):
            self._refresh_video_commands()
            self.draw()

    def pick_move_step(self, _event=None):
        move = self.selected_move()
        if move and self.move_steps.selection():
            step = move["steps"][int(self.move_steps.selection()[0])]
            self.move_delay.set(step["offset_ms"])
            self.move_action.set(step["action"])
            self.move_hold.set(step["hold_ms"])

    def _edit_move_step(self, index=None):
        move = self.selected_move()
        if not move:
            raise ValueError("先选择招式。")
        step = dict(offset_ms=int(self.move_delay.get()), action=self.move_action.get(), hold_ms=int(self.move_hold.get()))
        updated = copy.deepcopy(self.project)
        target = next(m for m in updated["moves"] if m["id"] == move["id"])
        if index is None:
            target["steps"].append(step)
        else:
            target["steps"][index] = step
        target["steps"].sort(key=lambda s: s["offset_ms"])
        errors = project_data.validate_project(updated)
        if errors:
            raise ValueError("；".join(errors))
        self.project = updated
        self._changed()
        self.pick_move()

    def add_move_step(self):
        self._edit_move_step()

    def update_move_step(self):
        if self.move_steps.selection():
            self._edit_move_step(int(self.move_steps.selection()[0]))

    def delete_move_step(self):
        move = self.selected_move()
        if move and self.move_steps.selection():
            move["steps"].pop(int(self.move_steps.selection()[0]))
            self._changed()
            self.pick_move()

    def import_steps(self):
        move = self.selected_move()
        if not move:
            raise ValueError("先选择目标招式。")
        steps = [s for s in self.doc["steps"] if s.get("confirmed")]
        if not steps:
            raise ValueError("当前片段没有已确认的指令；在原指令编辑页确认后再导入。")
        prepared = [dict(offset_ms=s["delayMs"], action=s["action"], hold_ms=s["holdMs"]) for s in steps]
        updated = copy.deepcopy(self.project)
        next(m for m in updated["moves"] if m["id"] == move["id"])["steps"] = sorted(prepared, key=lambda s: s["offset_ms"])
        errors = project_data.validate_project(updated)
        if errors:
            raise ValueError("；".join(errors))
        self.project = updated
        self._changed()
        self.pick_move()

    def mount(self, spec, keep=False):
        if spec["kind"] == "video" and not spec.get("timestamps_path"):
            path = Path(spec["path"])
            sidecar = path.with_name("timestamps.csv")
            if path.name.lower() == "screen.avi" and sidecar.is_file():
                spec = dict(spec, timestamps_path=str(sidecar.resolve()))
        self.live_view = False
        self.stop_detection()
        self.motion_mounting = True
        try:
            super().mount(spec, keep=keep)
        finally:
            self.motion_mounting = False
        if spec["kind"] == "video":
            path = str(Path(spec["path"]).resolve())
            current = self._item("sources", self.current_source_id)
            if not current or str(Path(current["path"]).resolve()) != path:
                found = next((s for s in self.project["sources"] if str(Path(s["path"]).resolve()) == path), None)
                self.current_source_id = found["id"] if found else project_data.add_video(self.project, path)
                if found is None:
                    self._changed()
            if spec.get("timestamps_path"):
                self._item("sources", self.current_source_id)["timestamps_path"] = str(Path(spec["timestamps_path"]).resolve())
        else:
            self.current_source_id = None
        self.refresh_project()
        self._source_fields()

    def _clear_source(self):
        self.pause()
        self.stop_detection()
        if self.source:
            self.source.close()
        self.source = None
        self.current_source_id = None
        self.live_view = False
        self.cached_frame = None
        self.cache_index = -1
        self.video_bounds = None
        self.canvas.delete("all")
        self.draw_timeline()
        self.source_info.set("导入录像或开始实机录制")

    def mount_project_source(self, source_id):
        source = self._item("sources", source_id)
        if not source:
            raise ValueError("录像片段不存在。")
        self.current_source_id = source_id
        spec = dict(kind="video", path=source["path"])
        if source.get("timestamps_path"):
            spec["timestamps_path"] = source["timestamps_path"]
        self.mount(spec)
        self.seek(source["start_frame"])

    def select_source(self, _event=None):
        identifier = self._id(self.source_choice.get())
        if identifier:
            self.guard(lambda: self.mount_project_source(identifier))

    def _source_fields(self):
        source = self._item("sources", self.current_source_id)
        if source:
            self.group_name.set(source["group_id"])
            self.source_split.set(source["split"])
            self.range_start.set(source["start_frame"])
            self.range_end.set(source["end_frame_exclusive"])

    def update_source(self):
        source = self._item("sources", self.current_source_id)
        if not source:
            raise ValueError("先导入视频。")
        updated = copy.deepcopy(self.project)
        target = next(s for s in updated["sources"] if s["id"] == source["id"])
        target.update(group_id=self.group_name.get().strip(), split=self.source_split.get(),
                      start_frame=int(self.range_start.get()), end_frame_exclusive=int(self.range_end.get()))
        errors = project_data.validate_project(updated)
        if errors:
            raise ValueError("；".join(errors))
        self.project = updated
        self._changed()
        self.refresh_project()

    def add_episode(self):
        if not self.source or self.source.spec["kind"] != "video":
            raise ValueError("先导入视频。")
        previous = self._item("sources", self.current_source_id)
        identifier = project_data.add_video(self.project, self.source.spec["path"], group_id=self.group_name.get().strip(),
            split=self.source_split.get(), start_frame=int(self.range_start.get()), end_frame_exclusive=int(self.range_end.get()))
        if previous and previous.get("timestamps_path"):
            self._item("sources", identifier)["timestamps_path"] = previous["timestamps_path"]
        self._changed()
        self.mount_project_source(identifier)

    def current_annotations(self):
        return [a for a in self.project["annotations"] if a["source_id"] == self.current_source_id and a["frame_index"] == self.index]

    def refresh_annotations(self):
        self.annotation_list.delete(*self.annotation_list.get_children())
        for annotation in self.current_annotations():
            move = self._item("moves", annotation.get("move_id"))
            self.annotation_list.insert("", "end", iid=annotation["id"], values=(annotation["role"],
                move["name"] if move else annotation["role"], ", ".join(f"{v:.0f}" for v in annotation["xyxy"])))
        reviewed = next((r for r in self.project["frames"] if r["source_id"] == self.current_source_id and r["frame_index"] == self.index), None)
        self.annotation_info.set(f'当前帧 {self.index} · {len(self.current_annotations())} 个框 · ' +
            ("已审核，可用于数据导出" if reviewed and reviewed["reviewed"] else "未审核；空目标帧也请确认"))

    def seek(self, index):
        super().seek(index)
        if self.source and not self.live_view:
            self.clock_label.set(f"帧 {self.index} / {self.source.count - 1}（从0计） · {self.source.ts[self.index] / 1000:.3f}s")
        if hasattr(self, "annotation_list"):
            self.refresh_annotations()
        if hasattr(self, "detection_status"):
            self._refresh_detection_table()
        if hasattr(self, "motion_info"):
            self._motion_status()

    def arm_box(self):
        if not self.source or not self.current_source_id or self.live_view:
            raise ValueError("在已导入的录像帧上标注；实机录制完成后可直接打开。")
        if self.role.get() == "招式起手" and not self._id(self.annotation_move.get()):
            raise ValueError("先在 Boss 与躲避页新增 Boss、招式和模型类别。")
        self.cancel_box()
        self.pause()
        self.pending_role = False
        self.box_armed = True
        self.tell("在画面中按住鼠标拖框；Esc 取消。")

    def cancel_box(self):
        self.observation_armed = False
        self.correction_drag = None
        self.canvas.delete("correction/ghost")
        self.motion_origin_armed = False
        self.motion_rope_armed = False
        self.box_armed = False
        self.box_start = None
        if self.drag_box:
            self.canvas.delete(self.drag_box)
        self.drag_box = None

    def _pixel_point(self, x, y):
        if not self.video_bounds or not self.source:
            return None
        left, top, width, height = self.video_bounds
        if not (left <= x <= left + width and top <= y <= top + height):
            return None
        return ((x - left) * self.source.width / width, (y - top) * self.source.height / height)

    def _box_down(self, event):
        if self._place_motion_origin(event):
            return
        if self._correction_down(event):
            return
        if not self.box_armed:
            self.mark_role(event)
            return
        point = self._pixel_point(event.x, event.y)
        if point:
            self.box_start = (point, event.x, event.y)
            self.drag_box = self.canvas.create_rectangle(event.x, event.y, event.x, event.y, outline=self.accent, width=2)

    def _box_drag(self, event):
        if self._correction_motion(event):
            return
        if self.box_start and self.drag_box:
            self.canvas.coords(self.drag_box, self.box_start[1], self.box_start[2], event.x, event.y)

    def _box_up(self, event):
        if self._correction_up(event):
            return
        if not self.box_start:
            return
        end = self._pixel_point(event.x, event.y)
        start = self.box_start[0]
        self.cancel_box()
        if end:
            box = [min(start[0], end[0]), min(start[1], end[1]), max(start[0], end[0]), max(start[1], end[1])]
            self.guard(lambda: self.add_box(box))
        self.draw()

    def add_box(self, box):
        if min(box[2] - box[0], box[3] - box[1]) < 2:
            raise ValueError("标注框太小。")
        role = ROLE_NAMES[self.role.get()]
        project_data.add_annotation(self.project, self.current_source_id, self.index, role, box,
            boss_id=self._id(self.annotation_boss.get()) if role != "player" else None,
            move_id=self._id(self.annotation_move.get()) if role == "onset" else None)
        project_data.review_frame(self.project, self.current_source_id, self.index, reviewed=False)
        self._changed()
        self.refresh_annotations()
        self.draw()
        self.tell("标注框已保存；完成这一帧全部目标后点击确认本帧标注。")

    def review_current(self):
        if not self.current_source_id:
            raise ValueError("先选择视频片段。")
        project_data.review_frame(self.project, self.current_source_id, self.index, reviewed=True)
        self._changed()
        self.refresh_annotations()

    def delete_annotation(self):
        if self.annotation_list.selection():
            identifier = self.annotation_list.selection()[0]
            self.project["annotations"] = [a for a in self.project["annotations"] if a["id"] != identifier]
            project_data.review_frame(self.project, self.current_source_id, self.index, reviewed=False)
            self._changed()
            self.refresh_annotations()
            self.draw()

    def draw(self):
        if self.live_view and self.live_image is not None:
            image = self.live_image.copy()
            image.thumbnail((max(1, self.canvas.winfo_width()), max(1, self.canvas.winfo_height())), Image.Resampling.LANCZOS)
            x = (self.canvas.winfo_width() - image.width) // 2
            y = (self.canvas.winfo_height() - image.height) // 2
            self.video_bounds = (x, y, image.width, image.height)
            self.photo = ImageTk.PhotoImage(image)
            self.canvas.delete("all")
            self.canvas.create_image(x, y, image=self.photo, anchor="nw")
        else:
            super().draw()
        if not self.video_bounds:
            return
        x, y, width, height = self.video_bounds
        original = self.live_image.size if self.live_view and self.live_image else ((self.source.width, self.source.height) if self.source else None)
        if original is None:
            return
        sx, sy = width / original[0], height / original[1]
        if not self.live_view:
            for annotation in self.current_annotations():
                left, top, right, bottom = annotation["xyxy"]
                color = ROLE_COLORS[annotation["role"]]
                self.canvas.create_rectangle(x + left * sx, y + top * sy, x + right * sx, y + bottom * sy, outline=color, width=2)
                move = self._item("moves", annotation.get("move_id"))
                self.canvas.create_text(x + left * sx + 2, y + top * sy - 3, anchor="sw", fill=color,
                    text=move["name"] if move else annotation["role"])
        for box in self._current_boxes() if self.show_yolo.get() else ():
            left, top, right, bottom = box["xyxy"]
            self.canvas.create_rectangle(x + left * sx, y + top * sy, x + right * sx, y + bottom * sy, outline="#f78377", width=2, dash=(5, 3), tags=("yolo/box",))
            self.canvas.create_text(x + left * sx + 2, y + top * sy - 3, anchor="sw", fill="#f78377",
                text=f'{box["class_name"]} {box["confidence"]:.2f}', tags=("yolo/label",))
        self._draw_motion()
        self._draw_corrections()

    # Model and live controls are kept below the annotation/editing operations.

    def _model_tab(self):
        page = ttk.Frame(self.tabs, padding=8)
        self.model_page = page
        self.tabs.insert(2, page, text="训练与检测")
        self.python_path = self._entry(page, "训练 Python", os.environ.get("MUMU_TRAIN_PYTHON", sys.executable))
        self.weights_path = self._entry(page, "检测权重")
        row = ttk.Frame(page)
        row.pack(fill="x", pady=3)
        ttk.Button(row, text="选择 Python…", command=lambda: self._choose_file(self.python_path, "Python", "*.exe")).pack(side="left")
        ttk.Button(row, text="选择权重…", command=lambda: self._choose_file(self.weights_path, "模型", "*.pt *.onnx")).pack(side="left", padx=3)
        ttk.Label(row, text="选择本地 YOLO26s/m 检测权重").pack(side="left", padx=3)
        settings = ttk.Frame(page)
        settings.pack(fill="x", pady=4)
        self.model_device = tk.StringVar(value="0")
        self.model_size = tk.StringVar(value="960")
        self.model_epochs = tk.StringVar(value="40")
        self.model_batch = tk.StringVar(value="2")
        self.model_conf = tk.StringVar(value="0.25")
        for label, var in [("设备", self.model_device), ("尺寸", self.model_size), ("轮次", self.model_epochs),
                           ("批量", self.model_batch), ("阈值", self.model_conf)]:
            ttk.Label(settings, text=label).pack(side="left", padx=(3, 1))
            ttk.Entry(settings, textvariable=var, width=5).pack(side="left", padx=(0, 3))
        self.dataset_path = self._entry(page, "数据集 YAML")
        self.output_root = self._entry(page, "任务输出", str(REPO / "data/experiments/boss-debugger"))
        row = ttk.Frame(page)
        row.pack(fill="x", pady=3)
        for label, callback in [("导出标注数据集", self.export_dataset), ("开始训练", self.start_training),
                                ("导出 ONNX", self.export_model), ("停止任务", self.cancel_job)]:
            ttk.Button(row, text=label, command=lambda fn=callback: self.guard(fn)).pack(side="left", padx=2)
        row = ttk.Frame(page)
        row.pack(fill="x", pady=3)
        for label, callback in [("当前画面连续检测", self.start_detection), ("检测整段录像", self.detect_video),
                                ("停止检测", self.stop_detection), ("接纳所选框", self.accept_detection)]:
            ttk.Button(row, text=label, command=lambda fn=callback: self.guard(fn)).pack(side="left", padx=2)
        self.detection_status = tk.StringVar(value="PyTorch 调试检测；设备 0 为 CUDA，cpu 为 CPU。ONNX 导出供运行时使用。")
        ttk.Label(page, textvariable=self.detection_status, wraplength=470).pack(anchor="w", pady=3)
        self.detected_boxes = self.tree(page, ("类别", "置信度", "对应招式"), (145, 70, 140), 4)
        self.plan_text = tk.Text(page, height=4, wrap="word", bg=self.top, fg=self.ink,
                                 insertbackground=self.ink, relief="flat", font=("Microsoft YaHei UI", 9))
        self.plan_text.pack(fill="x", pady=3)
        self.plan_text.insert("end", "选择具体起手类别对应的招式后，显示其躲避计划；这里不向游戏发送按键。")
        self.plan_text.configure(state="disabled")
        self.job_progress = ttk.Progressbar(page, mode="indeterminate")
        self.job_progress.pack(fill="x", pady=3)
        self.job_status = tk.StringVar(value="任务未运行")
        ttk.Label(page, textvariable=self.job_status, wraplength=470).pack(anchor="w")
        self.job_log = tk.Text(page, height=6, wrap="word", bg="#0c1520", fg=self.ink,
                                insertbackground=self.ink, relief="flat", font=("Consolas", 9))
        self.job_log.pack(fill="both", expand=True, pady=3)
        self.job_log.configure(state="disabled")

    def _live_tab(self):
        page = ttk.Frame(self.tabs, padding=8)
        self.tabs.insert(3, page, text="实机录制")
        self.endpoint = self._entry(page, "控制地址", "http://127.0.0.1:17863")
        self.mumu_folder = self._entry(page, "MuMu 目录")
        self.mumu_index = self._entry(page, "模拟器序号", "1")
        self.worker_path = self._entry(page, "Worker", str(REPO / "dist/Ninja3Assistant/worker/Ninja3Worker.exe"))
        row = ttk.Frame(page)
        row.pack(fill="x", pady=3)
        ttk.Button(row, text="选择 MuMu 目录…", command=lambda: self._choose_folder(self.mumu_folder)).pack(side="left")
        ttk.Button(row, text="选择 Worker…", command=lambda: self._choose_file(self.worker_path, "Worker", "*.exe")).pack(side="left", padx=3)
        row = ttk.Frame(page)
        row.pack(fill="x", pady=4)
        for label, callback in [("启动控制服务", self.start_control_service), ("读取状态", lambda: self.control_action("status")),
                                ("启动游戏", lambda: self.control_action("launch"))]:
            ttk.Button(row, text=label, command=lambda fn=callback: self.guard(fn)).pack(side="left", padx=2)
        row = ttk.Frame(page)
        row.pack(fill="x", pady=3)
        for label, action in [("开始观察", "start_observe"), ("暂停", "pause"), ("继续", "resume"), ("停止观察", "stop")]:
            ttk.Button(row, text=label, command=lambda operation=action: self.guard(lambda: self.control_action(operation))).pack(side="left", padx=2)
        self.record_root = self._entry(page, "录像目录", str(Path("D:/CodexArtifacts") / "boss-debugger") if Path("D:/").exists() else str(REPO / "data/experiments/boss-debugger/recordings"))
        self.record_fps = self._entry(page, "请求采样 fps", "5")
        codec_row = ttk.Frame(page)
        codec_row.pack(fill="x", pady=3)
        ttk.Label(codec_row, text="录像编码", width=12).pack(side="left")
        self.record_codec = tk.StringVar(value="FFV1")
        ttk.Combobox(codec_row, textvariable=self.record_codec, values=("FFV1", "MJPG"), state="readonly", width=8).pack(side="left")
        ttk.Label(codec_row, text="FFV1 无损训练素材 / MJPG 有损预览").pack(side="left", padx=5)
        row = ttk.Frame(page)
        row.pack(fill="x", pady=4)
        for label, callback in [("开始持续录制", self.start_recording), ("停止录制", self.stop_recording),
                                ("打开录像调试", self.open_recording), ("刷新实机画面", self.refresh_live)]:
            ttk.Button(row, text=label, command=lambda fn=callback: self.guard(fn)).pack(side="left", padx=2)
        self.live_status = tk.StringVar(value="未连接；按需启动 MuMu 和观察 Worker。")
        ttk.Label(page, textvariable=self.live_status, wraplength=470).pack(anchor="w", pady=5)
        ttk.Label(page, text="画面来自 Worker 的 MuMu SDK 接口。观察模式不发送按键；若已有其他战斗 Worker，先在原控制端停止它。录制中可切到训练与检测页叠加模型结果。",
                  wraplength=470).pack(anchor="w", pady=6)
        ttk.Label(page, text="FFV1 保留原像素，MJPG 是有损预览。AVI 标称帧率不代表真实时序，采样时间保存在 timestamps.csv。",
                  wraplength=470).pack(anchor="w", pady=6)

    def _choose_file(self, variable, label, pattern):
        path = filedialog.askopenfilename(filetypes=[(label, pattern), ("全部文件", "*.*")], parent=self.root)
        if path:
            if variable is self.weights_path:
                self.stop_detection()
            variable.set(path)
            self._changed()

    def _choose_folder(self, variable):
        path = filedialog.askdirectory(parent=self.root)
        if path:
            variable.set(path)
            self._changed()

    def _write_settings(self):
        self.project["model"].update(python=self.python_path.get().strip(), weights=self.weights_path.get().strip(),
            device=self.model_device.get().strip(), imgsz=int(self.model_size.get()), epochs=int(self.model_epochs.get()),
            batch=int(self.model_batch.get()), conf=float(self.model_conf.get()))
        self.project.setdefault("settings", {}).update(output_root=self.output_root.get().strip(),
            dataset=self.dataset_path.get().strip(), endpoint=self.endpoint.get().strip(),
            mumu_folder=self.mumu_folder.get().strip(), mumu_index=self.mumu_index.get().strip(),
            worker=self.worker_path.get().strip(), record_root=self.record_root.get().strip(), record_fps=self.record_fps.get().strip())
        self.project["settings"]["record_codec"] = self.record_codec.get()

    def _settings_changed(self):
        if not self._loading_settings:
            self._changed()

    def _load_settings(self):
        model = self.project.get("model", {})
        settings = self.project.get("settings", {})
        pairs = [(self.python_path, model, "python", os.environ.get("MUMU_TRAIN_PYTHON", sys.executable)),
                 (self.weights_path, model, "weights", ""), (self.model_device, model, "device", "0"),
                 (self.model_size, model, "imgsz", 960), (self.model_epochs, model, "epochs", 40),
                 (self.model_batch, model, "batch", 2), (self.model_conf, model, "conf", .25),
                 (self.output_root, settings, "output_root", str(REPO / "data/experiments/boss-debugger")),
                 (self.dataset_path, settings, "dataset", ""), (self.endpoint, settings, "endpoint", "http://127.0.0.1:17863"),
                 (self.mumu_folder, settings, "mumu_folder", ""), (self.mumu_index, settings, "mumu_index", "1"),
                 (self.worker_path, settings, "worker", str(REPO / "dist/Ninja3Assistant/worker/Ninja3Worker.exe")),
                 (self.record_root, settings, "record_root", str(Path("D:/CodexArtifacts/boss-debugger")) if Path("D:/").exists() else str(REPO / "data/experiments/boss-debugger/recordings")),
                 (self.record_fps, settings, "record_fps", "5")]
        pairs.append((self.record_codec, settings, "record_codec", "FFV1"))
        self._loading_settings = True
        try:
            for variable, payload, key, default in pairs:
                variable.set(str(payload.get(key, default)))
        finally:
            self._loading_settings = False

    def _new_job_dir(self, kind):
        value = self.output_root.get().strip()
        if not value:
            raise ValueError("请设置任务输出目录。")
        base = Path(value).expanduser().resolve()
        base.mkdir(parents=True, exist_ok=True)
        return base / f'{time.strftime("%Y%m%d-%H%M%S")}-{kind}-{time.time_ns() % 1000000:06d}'

    def _model_config(self):
        return dict(weights=self.weights_path.get().strip(), device=self.model_device.get().strip(),
            imgsz=int(self.model_size.get()), conf=float(self.model_conf.get()),
            move_map={m["class_name"]: m["id"] for m in self.project["moves"]})

    def _background(self, fn, callback):
        def run():
            try:
                self.ui_events.put((callback, fn(), None))
            except Exception as exc:
                self.ui_events.put((callback, None, exc))
        threading.Thread(target=run, daemon=True).start()

    def export_dataset(self):
        self._write_settings()
        snapshot = copy.deepcopy(self.project)
        destination = self._new_job_dir("dataset")
        generation = self.project_generation
        self.job_status.set("正在导出已审核帧…")
        self._background(lambda: project_data.export_yolo(snapshot, destination),
            lambda result: self._dataset_exported(destination, result, generation))

    def _dataset_exported(self, destination, result, generation):
        if generation != self.project_generation:
            self._append_log("上一工程的数据集已导出：" + str(destination) + "\n")
            return
        self.last_dataset = destination / "dataset.yaml"
        self.dataset_path.set(str(self.last_dataset))
        self._changed()
        self.job_status.set("数据集已导出：" + str(self.last_dataset))
        self._append_log(json.dumps(dict(dataset_yaml=result["dataset_yaml"], classes=result["class_names"],
            frames=len(result["frames"])), ensure_ascii=False) + "\n")

    def _start_job(self, kind, spec):
        from .model_jobs import start_job
        if self.job is not None:
            raise ValueError("已有模型任务运行中；先等待或停止任务。")
        self.stop_detection()
        self._write_settings()
        folder = self._new_job_dir(kind)
        self.job = start_job(self.python_path.get().strip(), dict(kind=kind, **spec), folder)
        self.job_kind = kind
        self.job_source_id = self.current_source_id
        self.job_generation = self.project_generation
        if kind == "detect":
            self.loaded_model_path = spec["weights"]
            self.inference_rows = {k: v for k, v in self.inference_rows.items() if k[0] != self.current_source_id}
        self.job_log_offset = 0
        self.job_progress.start(15)
        self.job_status.set(f"{kind} 任务已启动：{folder}")

    def start_training(self):
        config = self._model_config()
        config.update(dataset=self.dataset_path.get().strip(), epochs=int(self.model_epochs.get()), batch=int(self.model_batch.get()))
        self._start_job("train", config)

    def export_model(self):
        self._start_job("export", self._model_config())

    def detect_video(self):
        if not self.source or self.source.spec["kind"] != "video":
            raise ValueError("先导入录像。")
        source = self._item("sources", self.current_source_id)
        config = self._model_config()
        config.update(source=self.source.spec["path"], start_frame=source["start_frame"],
                      end_frame_exclusive=source["end_frame_exclusive"], source_id=self.current_source_id)
        self._start_job("detect", config)

    def cancel_job(self):
        if self.job:
            self.job.cancel()
            self.job_status.set("正在停止自己的模型任务…")

    def _append_log(self, text):
        if not text:
            return
        self.job_log.configure(state="normal")
        self.job_log.insert("end", text)
        if int(self.job_log.index("end-1c").split(".")[0]) > 600:
            self.job_log.delete("1.0", "200.0")
        self.job_log.see("end")
        self.job_log.configure(state="disabled")

    def start_detection(self):
        from .model_jobs import DetectionSession
        if self.job:
            raise ValueError("模型任务运行中，完成或停止后再启动连续检测。")
        if not self.source and self.live_image is None:
            raise ValueError("先打开录像或刷新实机画面。")
        self.stop_detection()
        self._write_settings()
        self.detection_session = DetectionSession(self.python_path.get().strip(), self._model_config(), self._new_job_dir("preview"))
        self.loaded_model_path = self.weights_path.get().strip()
        self.inference_rows = {k: v for k, v in self.inference_rows.items() if k[0] != self._display_key()[0]}
        self.preview_last_key = None
        self.detection_status.set("正在加载检测模型…")

    def stop_detection(self):
        if self.detection_session:
            self.detection_session.close()
            self.detection_session = None
        if self.pending_detection:
            self.pending_detection[0].unlink(missing_ok=True)
        self.pending_detection = None
        self.preview_last_key = None

    def _display_key(self):
        return (self.live_source_id, self.live_sequence) if self.live_view else (self.current_source_id, self.index)

    def _current_prediction(self):
        return self.inference_rows.get(self._display_key())

    def _current_boxes(self):
        result = self._current_prediction()
        return result.get("boxes", []) if result else []

    def _refresh_detection_table(self):
        self.detected_boxes.delete(*self.detected_boxes.get_children())
        plans = []
        for i, box in enumerate(self._current_boxes()):
            move = next((m for m in self.project["moves"] if m["class_name"] == box["class_name"]), None)
            self.detected_boxes.insert("", "end", iid=str(i), values=(box["class_name"], f'{box["confidence"]:.3f}', move["name"] if move else "未绑定"))
            if move:
                plans.append(move["name"] + ": " + (" → ".join(f'+{s["offset_ms"]}ms {s["action"]}' for s in move["steps"]) or "尚未配置躲避步骤"))
        self.plan_text.configure(state="normal")
        self.plan_text.delete("1.0", "end")
        self.plan_text.insert("end", "\n".join(plans) if plans else "当前帧没有绑定到具体招式的检测结果。")
        self.plan_text.configure(state="disabled")

    def accept_detection(self):
        if self.live_view:
            raise ValueError("先停止录制并打开录像，再把检测框接纳为标注。")
        if not self.detected_boxes.selection():
            raise ValueError("先选择检测列表中的一个框。")
        box = self._current_boxes()[int(self.detected_boxes.selection()[0])]
        move = next((m for m in self.project["moves"] if m["class_name"] == box["class_name"]), None)
        if move:
            self.role.set("招式起手")
            boss = self._item("bosses", move["boss_id"])
            self.annotation_boss.set(f'{boss["id"]} · {boss["name"]}')
            self.refresh_move_choices()
            self.annotation_move.set(f'{move["id"]} · {move["name"]}')
        elif box["class_name"] in ("boss", "player", "attack"):
            self.role.set(next(k for k, v in ROLE_NAMES.items() if v == box["class_name"]))
        else:
            raise ValueError("该检测类别尚未绑定招式或对象，不能沿用当前起手标签。请先配置准确类别，或手工框选攻击特效。")
        self.add_box(box["xyxy"])

    def _on_prediction(self, result):
        key = (result["source_id"], result["frame_index"])
        self.inference_rows[key] = result
        self._adopt_detected_onset(result)
        if str(key[0]).startswith("live:"):
            live_keys = [k for k in self.inference_rows if k[0] == key[0]]
            for previous in live_keys[:-200]:
                self.inference_rows.pop(previous)
        if self.live_view and self.pending_detection and key == self.pending_detection[1] and key[0] == self.live_source_id:
            with Image.open(self.pending_detection[0]) as image:
                self.live_image = image.convert("RGB")
            self.live_sequence = key[1]
            fps = self.live_recorder.status().get("measured_fps", 0) if self.live_recorder else 0
            self.clock_label.set(f"检测帧 {self.live_sequence} / 最新 {self.live_latest_sequence} · {fps:.2f} fps")
        if key == self._display_key():
            self._refresh_detection_table()
            self.draw()
            timing = result.get("timing_ms", {})
            duration = timing.get("total", 0)
            inference = timing.get("inference", 0)
            self.detection_status.set(f'{Path(self.loaded_model_path).name} · 帧 {key[1]} · {len(result["boxes"])} 个框 · 总耗时 {duration:.1f}ms / 推理 {inference:.1f}ms')

    def _poll_detection(self):
        if not self.detection_session:
            return
        for event in self.detection_session.poll():
            if event.get("type") == "ready":
                self.detection_status.set("模型已就绪；仅显示同一来源、同一帧的检测框。")
            elif event.get("type") == "prediction":
                self._on_prediction(event)
                if self.pending_detection:
                    self.pending_detection[0].unlink(missing_ok=True)
                    self.pending_detection = None
            elif event.get("type") in ("error", "exit"):
                self.detection_status.set(str(event))
                if self.pending_detection:
                    self.pending_detection[0].unlink(missing_ok=True)
                    self.pending_detection = None
                if event.get("type") == "exit":
                    self.detection_session = None
                    return
        key = (self.live_source_id, self.live_latest_sequence) if self.live_view else self._display_key()
        if not key[0] or self.pending_detection or key == self.preview_last_key:
            return
        image = self.live_latest_image if self.live_view else self.cached_frame
        if image is None:
            return
        path = Path(self.preview_temp.name) / f'{time.time_ns()}.png'
        image.save(path, compress_level=1)
        if self.detection_session.submit(path, key[1], key[0]):
            self.pending_detection = (path, key)
            self.preview_last_key = key
        else:
            path.unlink(missing_ok=True)

    def _client(self):
        from .live_session import ControlClient
        endpoint = self.endpoint.get().strip()
        if self.live_client is None or getattr(self.live_client, "endpoint", None) != endpoint:
            self.live_client = ControlClient(endpoint)
        return self.live_client

    def control_action(self, action):
        if self.control_busy:
            raise ValueError("控制请求尚未完成。")
        client = self._client()
        if action in ("pause", "stop") and self.live_recorder and self.live_recorder.status().get("running"):
            raise ValueError("先停止录制，完成文件后再暂停或停止观察 Worker。")
        operation = getattr(client, action)
        self.control_busy = True
        self.live_status.set("正在执行 " + action)
        self._background(operation, self._control_done)

    def _control_done(self, result):
        self.control_busy = False
        if result.get("owned"):
            self.live_status.set(f'控制服务已启动 · PID {result["pid"]} · {result["endpoint"]}')
        else:
            self.live_status.set(f'控制状态：{result.get("state", "已返回")} · 模式 {result.get("mode", "见日志")}')
        self._append_log("控制响应：" + json.dumps(result, ensure_ascii=False) + "\n")

    def start_control_service(self):
        from .live_session import ControlService
        if self.control_busy:
            raise ValueError("控制请求尚未完成。")
        if self.live_service is None:
            self.live_service = ControlService()
        folder, index, worker = self.mumu_folder.get().strip(), int(self.mumu_index.get()), self.worker_path.get().strip()
        service, endpoint = self.live_service, self.endpoint.get().strip()
        log = self._new_job_dir("control") / "service.log"
        self.control_busy = True
        self._background(lambda: service.start(sys.executable, folder, index, worker, endpoint=endpoint, log_path=log), self._control_done)

    def start_recording(self):
        from .live_session import ScreenshotRecorder
        if self.control_busy:
            raise ValueError("控制请求尚未完成。")
        if self.live_recorder and self.live_recorder.status().get("running"):
            raise ValueError("录制已在运行。")
        if not self.record_root.get().strip():
            raise ValueError("请设置录像输出目录。")
        folder = Path(self.record_root.get().strip()).resolve() / f'{time.strftime("%Y%m%d-%H%M%S")}-{time.time_ns() % 1000000:06d}'
        fps = float(self.record_fps.get())
        codec = self.record_codec.get()
        recorder = ScreenshotRecorder(self._client())
        self.control_busy = True

        def start():
            recorder.start(folder, fps=fps, codec=codec)
            return recorder

        def done(value):
            self.control_busy = False
            self.live_recorder = value
            self.recording_folder = folder
            self.live_source_id = "live:" + str(folder)
            self.inference_rows = {k: v for k, v in self.inference_rows.items() if not str(k[0]).startswith("live:")}
            self.live_sequence = -1
            self.live_latest_sequence = -1
            self.live_latest_image = None
            self.live_view = True
            self.pause()
            self.live_status.set("录制已开始：" + str(folder))
        self._background(start, done)

    def stop_recording(self):
        if self.control_busy:
            raise ValueError("控制请求尚未完成。")
        if not self.live_recorder:
            return
        recorder = self.live_recorder
        self.control_busy = True

        def done(result):
            self.control_busy = False
            self.latest_recording = self.recording_folder
            self.live_status.set(f'录制已停止 · {result.get("codec", "")} · {result.get("frames", 0)} 帧 · 实测 {result.get("measured_fps", 0):.2f} fps\n文件夹：{Path(result["output_dir"]).name}' +
                ("\n错误：" + str(result["error"]) if result.get("error") else ""))
            self.tell("录像已完成，可打开录像调试、标注并重新训练。")
        self._background(recorder.stop, done)

    def open_recording(self):
        if not self.latest_recording:
            raise ValueError("先停止一次录制。")
        self.mount(dict(kind="video", path=str(self.latest_recording / "screen.avi"),
                        timestamps_path=str(self.latest_recording / "timestamps.csv")))
        self.tabs.select(self.annotation_page)

    def refresh_live(self):
        if self.live_recorder and self.live_recorder.status().get("running"):
            self.live_view = True
            return
        if self.control_busy:
            raise ValueError("控制请求尚未完成。")
        client = self._client()
        path = Path(self.preview_temp.name) / f'live-{time.time_ns()}.png'
        self.control_busy = True

        def work():
            client.screenshot(path)
            with Image.open(path) as image:
                return image.convert("RGB")

        def done(image):
            path.unlink(missing_ok=True)
            self.control_busy = False
            self.live_view = True
            self.live_source_id = "snapshot:" + self.endpoint.get()
            self.live_sequence += 1
            self.live_image = image
            self.live_latest_sequence = self.live_sequence
            self.live_latest_image = image
            self.source_info.set("MuMu SDK 实机截图")
            self.pause()
            self.draw()
        self._background(work, done)

    def _poll(self):
        if self.closing:
            return
        try:
            while not self.ui_events.empty():
                callback, value, error = self.ui_events.get_nowait()
                if error:
                    self.control_busy = False
                    self.tell(str(error))
                    self.live_status.set(str(error))
                    self.job_status.set(str(error))
                    self.profile_info.set(str(error))
                else:
                    callback(value)
            if self.job:
                status = self.job.poll()
                text, self.job_log_offset = self.job.read_log(self.job_log_offset)
                self._append_log(text)
                self.job_status.set(f'{self.job_kind}: {status["state"]} · {status.get("pid", "")}')
                if status["state"] not in ("running", "starting"):
                    result = status.get("result") or {}
                    self._append_log(json.dumps(result, ensure_ascii=False) + "\n")
                    if status.get("returncode") == 0 and self.job_generation == self.project_generation:
                        if self.job_kind == "train" and result.get("weights"):
                            self.weights_path.set(result["weights"])
                            self._changed()
                        if result.get("predictions"):
                            with Path(result["predictions"]).open(encoding="utf-8") as stream:
                                for line in stream:
                                    row = json.loads(line)
                                    if row.get("type") == "prediction":
                                        row["source_id"] = self.job_source_id
                                        self._on_prediction(row)
                    self.job_progress.stop()
                    self.job = None
            if self.live_recorder:
                status = self.live_recorder.status()
                latest = self.live_recorder.latest_frame()
                if latest and latest["index"] != self.live_latest_sequence and status.get("running"):
                    self.live_latest_sequence = latest["index"]
                    self.live_latest_image = Image.fromarray(cv2.cvtColor(latest["image"], cv2.COLOR_BGR2RGB))
                    if self.detection_session is None:
                        self.live_sequence = self.live_latest_sequence
                        self.live_image = self.live_latest_image
                    if self.live_view:
                        self.source_info.set("MuMu SDK 实机录制 · " + self.recording_folder.name)
                        self.clock_label.set(f'显示帧 {self.live_sequence} / 最新 {self.live_latest_sequence} · {status.get("measured_fps", 0):.2f} fps')
                        self.draw()
                if status.get("running"):
                    self.live_status.set(f'{status.get("codec", "")} 录制 {status.get("frames", 0)} 帧 · 请求 {status.get("requested_fps", 0)} fps · 实测 {status.get("measured_fps", 0):.2f} fps')
                elif status.get("error"):
                    self.live_status.set(str(status["error"]))
            self._poll_detection()
        except (OSError, ValueError, KeyError, RuntimeError) as exc:
            self.tell(str(exc))
        self.poll_after = self.root.after(100, self._poll)

    def shutdown(self):
        if self.closing:
            return
        if self.control_busy:
            self.profile_launch_cancel.set()
            self.tell("正在取消或完成控制请求，随后关闭调试器…")
            self.root.after(100, self.shutdown)
            return
        if not self._allow_replace():
            return
        if self.poll_after:
            self.root.after_cancel(self.poll_after)
            self.poll_after = None
        service_active = self.live_service and self.live_service.process and self.live_service.process.poll() is None
        recorder_active = self.live_recorder and self.live_recorder.status().get("running")
        if not (self.job or self.detection_session or service_active or recorder_active):
            self.preview_temp.cleanup()
            super().shutdown()
            return
        self.closing = True
        self.pause()
        self.tell("正在停止本调试器的后台任务并完成录像…")
        self._shutdown_result = queue.Queue()

        def cleanup():
            errors = []
            for operation in [self.stop_detection,
                              self.job.cancel if self.job else None,
                              self.live_recorder.stop if self.live_recorder else None,
                              self.live_service.stop if self.live_service else None]:
                if operation:
                    try:
                        operation()
                    except (OSError, RuntimeError) as exc:
                        errors.append(str(exc))
            self._shutdown_result.put(errors)
        threading.Thread(target=cleanup, daemon=True).start()
        self.root.after(100, self._finish_shutdown)

    def _finish_shutdown(self):
        if self._shutdown_result.empty():
            self.root.after(100, self._finish_shutdown)
            return
        errors = self._shutdown_result.get_nowait()
        if errors:
            self.closing = False
            self.tell("停止未完成：" + "；".join(errors))
            self.poll_after = self.root.after(100, self._poll)
            return
        self.preview_temp.cleanup()
        super().shutdown()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--video")
    parser.add_argument("--project")
    parser.add_argument("--legacy", action="store_true")
    parser.add_argument("--smoke-ui", action="store_true")
    parser.add_argument("--smoke-rule", action="store_true")
    args = parser.parse_args()
    if args.legacy or args.smoke_ui or args.smoke_rule:
        from . import editor
        forwarded = [v for v in sys.argv[1:] if v != "--legacy"]
        sys.argv = [sys.argv[0], *forwarded]
        return editor.main()
    root = tk.Tk()
    app = BossDebugger(root)
    if args.project:
        app.guard(lambda: app.load_project_path(args.project))
    elif args.video:
        app.guard(lambda: app.mount(dict(kind="video", path=str(Path(args.video).resolve()))))
    elif STATE.exists():
        try:
            last = json.loads(STATE.read_text(encoding="utf-8"))["project"]
            if Path(last).is_file():
                app.guard(lambda: app.load_project_path(last))
        except (OSError, ValueError, KeyError):
            pass
    root.mainloop()


if __name__ == "__main__":
    main()
