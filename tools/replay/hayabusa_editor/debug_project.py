"""Local Boss debugger projects and reviewed-frame YOLO dataset export."""
from __future__ import annotations

from copy import deepcopy
import hashlib
import json
import math
import os
from pathlib import Path
import re
import tempfile
import uuid

import cv2

SCHEMA = "boss-debugger-project-v1"
ROLES = ("boss", "player", "onset", "attack")
ATTACK_CLASSES = ("fire", "blackfire", "shuriken", "slash", "flash")
ACTIONS = ("Jump", "FlipUp", "FlipDown", "Drop", "Roll", "Wait", "Weapon", "Ninjutsu", "DodgeFlash")
SPLITS = ("train", "val", "test")


def new_project(name="Boss调试工程"):
    return dict(schema=SCHEMA, name=name, bosses=[], moves=[], sources=[], frames=[], annotations=[],
                target_classes=[], model={}, settings={})


def _id(prefix):
    return prefix + "_" + uuid.uuid4().hex[:12]


def _find(rows, identifier, kind):
    found = next((row for row in rows if row.get("id") == identifier), None)
    if found is None:
        raise ValueError(f"找不到{kind}：{identifier}")
    return found


def add_boss(doc, name, boss_id=None):
    identifier = boss_id or _id("boss")
    if not isinstance(identifier, str) or not identifier.strip() or not str(name).strip() or any(row["id"] == identifier for row in doc["bosses"]):
        raise ValueError("Boss 名称不能为空，ID 不能重复。")
    doc["bosses"].append(dict(id=identifier, name=str(name).strip()))
    return identifier


def add_move(doc, boss_id, name, move_id=None, class_name=None):
    _find(doc["bosses"], boss_id, "Boss")
    identifier = move_id or _id("move")
    label = class_name or identifier + "_start"
    if not isinstance(identifier, str) or not identifier.strip() or not str(name).strip() or any(row["id"] == identifier for row in doc["moves"]):
        raise ValueError("招式名称不能为空，ID 不能重复。")
    if (label in ("boss", "player", "attack", *ATTACK_CLASSES) or
            any(row["class_name"] == label for row in doc["moves"])):
        raise ValueError("起手检测类别不能重复或占用 boss/player/attack 及攻击细分类别。")
    candidate = deepcopy(doc)
    candidate["moves"].append(dict(id=identifier, boss_id=boss_id, name=str(name).strip(),
                                   class_name=str(label), steps=[]))
    promoted = label in candidate.get("target_classes", [])
    if promoted:
        candidate["target_classes"].remove(label)
        for box in candidate["annotations"]:
            if box.get("role") == "attack" and box.get("class_name") == label:
                box.update(role="onset", boss_id=boss_id, move_id=identifier)
                box.pop("class_name")
    errors = validate_project(candidate)
    if errors:
        raise ValueError("\n".join(errors))
    for key in (("moves", "target_classes", "annotations") if promoted else ("moves",)):
        doc[key][:] = candidate[key]
    return identifier


def add_target_class(doc, name):
    if not isinstance(name, str) or not name.strip() or name.splitlines() != [name]:
        raise ValueError("攻击类别名称必须是非空单行文字。")
    label = name.strip()
    candidate = deepcopy(doc)
    candidate.setdefault("target_classes", []).append(label)
    errors = validate_project(candidate)
    if errors:
        raise ValueError("\n".join(errors))
    doc.setdefault("target_classes", []).append(label)
    return label


def add_video(doc, path, source_id=None, group_id=None, split="train", start_frame=0,
              end_frame_exclusive=None):
    path = Path(path).expanduser().resolve()
    capture = cv2.VideoCapture(str(path))
    try:
        if not capture.isOpened():
            raise ValueError(f"无法打开视频：{path}")
        width, height = int(capture.get(cv2.CAP_PROP_FRAME_WIDTH)), int(capture.get(cv2.CAP_PROP_FRAME_HEIGHT))
        count, fps = int(capture.get(cv2.CAP_PROP_FRAME_COUNT)), float(capture.get(cv2.CAP_PROP_FPS))
    finally:
        capture.release()
    identifier = source_id or _id("video")
    row = dict(id=identifier, path=str(path), width=width, height=height, fps=fps,
               frame_count=count, start_frame=start_frame,
               end_frame_exclusive=count if end_frame_exclusive is None else end_frame_exclusive,
               group_id=group_id or identifier, split=split)
    if any(source["id"] == identifier for source in doc["sources"]):
        raise ValueError("视频 ID 不能重复。")
    candidate = deepcopy(doc)
    candidate["sources"].append(row)
    errors = validate_project(candidate)
    if errors:
        raise ValueError("\n".join(errors))
    doc["sources"].append(row)
    return identifier


def split_annotation_source(doc, source_id, frame_index, split="train"):
    source = _find(doc["sources"], source_id, "视频")
    if type(frame_index) is not int or not source["start_frame"] < frame_index < source["end_frame_exclusive"]:
        raise ValueError("新攻击段须从当前视频片段内部的帧开始。")
    if "motion_plan" in source:
        raise ValueError("当前片段已有运动校准计划，请先移除计划再切分攻击段。")
    candidate = deepcopy(doc)
    previous = _find(candidate["sources"], source_id, "视频")
    identifier = _id("video")
    following = deepcopy(previous)
    following.update(id=identifier, group_id=identifier, split=split, start_frame=frame_index)
    previous["end_frame_exclusive"] = frame_index
    candidate["sources"].append(following)
    for row in candidate["frames"] + candidate["annotations"]:
        if row["source_id"] == source_id and row["frame_index"] >= frame_index:
            row["source_id"] = identifier
    errors = validate_project(candidate)
    if errors:
        raise ValueError("\n".join(errors))
    for key in ("sources", "frames", "annotations"):
        doc[key][:] = candidate[key]
    return identifier


def review_frame(doc, source_id, frame_index, reviewed=True):
    source = _find(doc["sources"], source_id, "视频")
    if type(frame_index) is not int or not source["start_frame"] <= frame_index < source["end_frame_exclusive"]:
        raise ValueError("标注帧超出视频片段。")
    row = next((r for r in doc["frames"] if r["source_id"] == source_id and r["frame_index"] == frame_index), None)
    if row is None:
        row = dict(source_id=source_id, frame_index=frame_index, reviewed=bool(reviewed))
        doc["frames"].append(row)
    else:
        row["reviewed"] = bool(reviewed)
    return row


def add_annotation(doc, source_id, frame_index, role, xyxy, boss_id=None, move_id=None, annotation_id=None,
                   class_name=None):
    identifier = annotation_id or _id("box")
    if any(row["id"] == identifier for row in doc["annotations"]):
        raise ValueError("标注 ID 不能重复。")
    row = dict(id=identifier, source_id=source_id, frame_index=frame_index,
               role=role, xyxy=list(xyxy), boss_id=boss_id, move_id=move_id)
    if class_name is not None:
        row["class_name"] = class_name
    candidate = deepcopy(doc)
    review_frame(candidate, source_id, frame_index, reviewed=False)
    candidate["annotations"].append(row)
    errors = validate_project(candidate)
    if errors:
        raise ValueError("\n".join(errors))
    review_frame(doc, source_id, frame_index, reviewed=False)
    doc["annotations"].append(row)
    return identifier


def annotation_class(doc, annotation):
    if annotation["role"] == "onset":
        return _find(doc["moves"], annotation["move_id"], "招式")["class_name"]
    if annotation["role"] == "attack":
        return annotation.get("class_name") or "attack"
    return annotation["role"]


def remove_annotation(doc, annotation_id):
    annotation = _find(doc["annotations"], annotation_id, "标注")
    doc["annotations"][:] = [row for row in doc["annotations"] if row["id"] != annotation_id]
    review_frame(doc, annotation["source_id"], annotation["frame_index"], reviewed=False)


def validate_project(doc):
    """Return actionable validation errors; missing local video files are checked at export."""
    errors = []
    if not isinstance(doc, dict) or doc.get("schema") != SCHEMA:
        return ["不是 Boss 调试工程；旧离线工程请从历史编辑器打开。"]
    for key in ("bosses", "moves", "sources", "frames", "annotations"):
        if not isinstance(doc.get(key), list) or any(not isinstance(row, dict) for row in doc[key]):
            errors.append(f"{key} 必须是对象列表。")
    if errors:
        return errors
    maps = {}
    for kind in ("bosses", "moves", "sources", "annotations"):
        maps[kind] = {}
        for row in doc[kind]:
            identifier = row.get("id")
            if not isinstance(identifier, str) or not identifier.strip() or identifier in maps[kind]:
                errors.append(f"{kind} ID 为空或重复。")
            else:
                maps[kind][identifier] = row
    for row in doc["bosses"] + doc["moves"]:
        if not isinstance(row.get("name"), str) or not row["name"].strip():
            errors.append("Boss/招式名称不能为空。")
    target_classes = doc.get("target_classes", [])
    if not isinstance(target_classes, list):
        errors.append("target_classes 必须是类别名称列表。")
        target_classes = []
    registered_classes = set()
    for label in target_classes:
        if (not isinstance(label, str) or not label or label != label.strip() or
                label.splitlines() != [label]):
            errors.append("攻击类别名称必须是已去除首尾空白的非空单行文字。")
        elif label in ("boss", "player", "attack") or label in registered_classes:
            errors.append("攻击类别名称不能重复或占用 boss/player/attack。")
        else:
            registered_classes.add(label)
    class_names = {"boss", "player", "attack", *ATTACK_CLASSES, *registered_classes}
    for move in doc["moves"]:
        if not isinstance(move.get("boss_id"), str) or move["boss_id"] not in maps["bosses"]:
            errors.append("招式引用了不存在的 Boss。")
        label = move.get("class_name")
        if not isinstance(label, str) or not label.strip() or label in class_names:
            errors.append("起手检测类别为空、重复或占用保留类别。")
        else:
            class_names.add(label)
        if "flash_geometry" in move:
            geometry = move["flash_geometry"]
            if not isinstance(geometry, dict) or set(geometry) != {"offset_y", "half_height"}:
                errors.append("一闪几何必须包含且仅包含 offset_y 和 half_height。")
            elif (any(type(geometry[key]) not in (int, float) or not math.isfinite(geometry[key])
                      for key in ("offset_y", "half_height")) or
                    abs(geometry["offset_y"]) > 4096 or not 0 < geometry["half_height"] <= 4096):
                errors.append("一闪几何须为有限像素数值：offset_y 在±4096内，half_height 大于0且不超过4096。")
        steps = move.get("steps", [])
        if not isinstance(steps, list):
            errors.append("招式 steps 必须是列表。")
            continue
        lanes = {}
        last = -1
        for step in steps:
            if not isinstance(step, dict):
                errors.append("躲避指令必须是对象。")
                continue
            at, hold, action = step.get("offset_ms"), step.get("hold_ms"), step.get("action")
            if (type(at) is not int or not 0 <= at <= 60000 or type(hold) is not int or
                    not 1 <= hold <= 2000 or action not in ACTIONS):
                errors.append("躲避指令动作或时间无效（offset_ms 0–60000，hold_ms 1–2000）。")
                continue
            if at < last:
                errors.append("躲避指令须按 offset_ms 递增排列。")
            last = at
            lane = "right" if action in ("Jump", "FlipUp") else "left" if action in ("FlipDown", "Drop", "Roll") else action
            if action != "Wait" and lanes.get(lane, -1) > at:
                errors.append("躲避指令在同一控制区重叠。")
            lanes[lane] = at + hold
    groups = {}
    for source in doc["sources"]:
        for key in ("width", "height", "frame_count"):
            if type(source.get(key)) is not int or source[key] <= 0:
                errors.append(f"视频 {key} 无效。")
        fps = source.get("fps")
        if type(fps) not in (int, float) or not math.isfinite(fps) or fps <= 0:
            errors.append("视频 fps 无效。")
        start, end, count = source.get("start_frame"), source.get("end_frame_exclusive"), source.get("frame_count")
        if type(start) is not int or type(end) is not int or type(count) is not int or not 0 <= start < end <= count:
            errors.append("视频片段范围无效。")
        if not isinstance(source.get("path"), str) or not source["path"]:
            errors.append("视频路径不能为空。")
        group, split = source.get("group_id"), source.get("split")
        if not isinstance(group, str) or not group.strip() or split not in SPLITS:
            errors.append("视频必须指定有效的 episode group_id 和 train/val/test split。")
        elif group in groups and groups[group] != split:
            errors.append(f"同一源事件组 {group} 不能跨训练/验证/测试集。")
        else:
            groups[group] = split
    if errors:
        return errors
    for index, left in enumerate(doc["sources"]):
        for right in doc["sources"][index + 1:]:
            same_path = os.path.normcase(str(Path(left["path"]).expanduser().resolve())) == os.path.normcase(str(Path(right["path"]).expanduser().resolve()))
            overlap = left["start_frame"] < right["end_frame_exclusive"] and right["start_frame"] < left["end_frame_exclusive"]
            if same_path and overlap and left["split"] != right["split"]:
                errors.append("同一视频重叠片段不能跨训练/验证/测试集；请先划分不重叠的独立事件。")
    from .motion_preview import validate_plan
    for source in doc["sources"]:
        if "motion_plan" in source:
            errors.extend(validate_plan(source["motion_plan"], source, doc["moves"]))
            plan = source["motion_plan"]
            if isinstance(plan, dict) and "observations" in plan:
                observations = plan["observations"]
                if not isinstance(observations, list):
                    errors.append("运动校准观测必须是列表。")
                    continue
                observed_frames = set()
                for observation in observations:
                    frame = observation.get("frame_index") if isinstance(observation, dict) else None
                    anchor = plan.get("anchor_frame")
                    if (type(frame) is not int or type(anchor) is not int or
                            not anchor <= frame < source["end_frame_exclusive"]):
                        errors.append("运动校准观测帧须从起手开始且位于视频片段内。")
                    elif frame in observed_frames:
                        errors.append("运动校准每帧只能保留一个角色中心观测。")
                    else:
                        observed_frames.add(frame)
                    if (not isinstance(observation, dict) or not all(
                            type(observation.get(key)) in (int, float) and math.isfinite(observation[key])
                            for key in ("x", "y")) or
                            not 0 <= observation["x"] <= source["width"] or
                            not 0 <= observation["y"] <= source["height"]):
                        errors.append("运动校准观测坐标须为原图范围内的有限 x/y。")
    frame_keys = set()
    for frame in doc["frames"]:
        source_id = frame.get("source_id")
        source = maps["sources"].get(source_id) if isinstance(source_id, str) else None
        index = frame.get("frame_index")
        if source is None or type(index) is not int or not isinstance(frame.get("reviewed"), bool):
            errors.append("复核帧引用或 reviewed 标志无效。")
            continue
        if not source.get("start_frame", 0) <= index < source.get("end_frame_exclusive", 0):
            errors.append("复核帧超出视频片段。")
        key = (frame["source_id"], index)
        if key in frame_keys:
            errors.append("同一帧不能重复登记。")
        frame_keys.add(key)
    for box in doc["annotations"]:
        source_id = box.get("source_id")
        source = maps["sources"].get(source_id) if isinstance(source_id, str) else None
        index, role, coords = box.get("frame_index"), box.get("role"), box.get("xyxy")
        if source is None or type(index) is not int or (box.get("source_id"), index) not in frame_keys:
            errors.append("标注须引用已经登记的视频帧。")
            continue
        if role not in ROLES:
            errors.append("标注 role 必须是 boss/player/onset/attack。")
        if "class_name" in box and (role != "attack" or not isinstance(box["class_name"], str) or
                box["class_name"] not in (*ATTACK_CLASSES, *registered_classes)):
            errors.append("仅 attack 标注可指定 class_name，且必须为已登记攻击类别或旧模型类别。")
        valid = isinstance(coords, (list, tuple)) and len(coords) == 4 and all(
            type(v) in (int, float) and math.isfinite(v) for v in coords)
        if not valid or not (0 <= coords[0] < coords[2] <= source.get("width", 0) and
                             0 <= coords[1] < coords[3] <= source.get("height", 0)):
            errors.append("标注框必须位于原始视频范围内且面积大于零。")
        boss_id, move_id = box.get("boss_id"), box.get("move_id")
        if boss_id is not None and (not isinstance(boss_id, str) or boss_id not in maps["bosses"]):
            errors.append("标注引用了不存在的 Boss。")
        if move_id is not None:
            move = maps["moves"].get(move_id) if isinstance(move_id, str) else None
            if move is None or (boss_id is not None and move.get("boss_id") != boss_id):
                errors.append("标注招式与 Boss 不匹配。")
        if role == "onset" and (not isinstance(move_id, str) or move_id not in maps["moves"]):
            errors.append("起手标注必须选择具体招式。")
    return errors


def save_project(path, doc):
    errors = validate_project(doc)
    if errors:
        raise ValueError("\n".join(errors))
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    handle, temporary = tempfile.mkstemp(prefix="." + path.name + ".", suffix=".tmp", dir=path.parent)
    try:
        with os.fdopen(handle, "w", encoding="utf-8") as stream:
            json.dump(doc, stream, ensure_ascii=False, indent=2)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def load_project(path):
    doc = json.loads(Path(path).read_text(encoding="utf-8-sig"))
    errors = validate_project(doc)
    if errors:
        raise ValueError("\n".join(errors))
    return doc


def export_yolo(doc, output):
    """Export only explicitly reviewed native frames, retaining episode-level splits."""
    errors = validate_project(doc)
    if errors:
        raise ValueError("\n".join(errors))
    frames = [frame for frame in doc["frames"] if frame["reviewed"]]
    if not frames:
        raise ValueError("至少先复核一帧；没有框的已复核帧将作为负例。")
    output = Path(output).expanduser().resolve()
    if output.exists() and any(output.iterdir()):
        raise FileExistsError(f"导出目录非空，保留已有内容：{output}")
    sources = {row["id"]: row for row in doc["sources"]}
    labels = sorted({annotation_class(doc, box)
                     for box in doc["annotations"] if any(frame["source_id"] == box["source_id"] and
                     frame["frame_index"] == box["frame_index"] for frame in frames)})
    if not labels:
        raise ValueError("负例可导出，但整个训练集至少需要一个已标注类别。")
    class_ids = {label: index for index, label in enumerate(labels)}
    rows, pixel_splits, physical_frames = [], {}, {}
    output.mkdir(parents=True, exist_ok=True)
    incomplete = output / "export-incomplete.json"
    incomplete.write_text(json.dumps(dict(status="incomplete", source_project_sha256=hashlib.sha256(
        json.dumps(doc, sort_keys=True, ensure_ascii=False).encode()).hexdigest())), encoding="utf-8")
    captures = {}
    try:
        for frame in sorted(frames, key=lambda row: (row["source_id"], row["frame_index"])):
            source = sources[frame["source_id"]]
            split, index = source["split"], frame["frame_index"]
            path = str(Path(source["path"]).expanduser().resolve())
            physical_key = (os.path.normcase(path), index)
            if physical_key in physical_frames:
                raise ValueError("相同原始视频帧被重复登记为不同 source，不能导出重复样本。")
            physical_frames[physical_key] = source["group_id"]
            if path not in captures:
                captures[path] = cv2.VideoCapture(path)
            capture = captures[path]
            capture.set(cv2.CAP_PROP_POS_FRAMES, index)
            okay, image = capture.read()
            if not okay:
                raise ValueError(f"无法读取原始视频帧：{path}#{index}")
            height, width = image.shape[:2]
            if (width, height) != (source["width"], source["height"]):
                raise ValueError("当前视频尺寸与工程记录不一致，请重新导入核对。")
            pixel_sha = hashlib.sha256(image.tobytes()).hexdigest()
            if pixel_sha in pixel_splits and pixel_splits[pixel_sha] != split:
                raise ValueError("不同 split 发现完全相同画面，阻止训练/验证泄漏。")
            pixel_splits[pixel_sha] = split
            stem = re.sub(r"[^A-Za-z0-9_-]", "_", source["id"])[:48] + "-" + hashlib.sha256(
                source["id"].encode()).hexdigest()[:8] + f"-{index:08d}"
            image_path = output / "images" / split / (stem + ".png")
            label_path = output / "labels" / split / (stem + ".txt")
            image_path.parent.mkdir(parents=True, exist_ok=True)
            label_path.parent.mkdir(parents=True, exist_ok=True)
            okay, encoded = cv2.imencode(".png", image)
            if not okay:
                raise ValueError("原始帧 PNG 编码失败。")
            image_path.write_bytes(encoded.tobytes())
            boxes = [box for box in doc["annotations"] if box["source_id"] == source["id"] and box["frame_index"] == index]
            lines = []
            for box in boxes:
                label = annotation_class(doc, box)
                left, top, right, bottom = box["xyxy"]
                values = [(left + right) / 2 / width, (top + bottom) / 2 / height,
                          (right - left) / width, (bottom - top) / height]
                lines.append(str(class_ids[label]) + " " + " ".join(f"{v:.9f}" for v in values))
            label_path.write_text("\n".join(lines) + ("\n" if lines else ""), encoding="utf-8")
            rows.append(dict(source_id=source["id"], group_id=source["group_id"], split=split,
                frame_index=index, source_path=path, width=width, height=height,
                image=image_path.relative_to(output).as_posix(), label=label_path.relative_to(output).as_posix(),
                pixel_sha256=pixel_sha, boxes=len(boxes)))
        for split in SPLITS:
            (output / "images" / split).mkdir(parents=True, exist_ok=True)
            (output / "labels" / split).mkdir(parents=True, exist_ok=True)
        yaml = ["path: " + json.dumps(output.as_posix(), ensure_ascii=False),
                "train: images/train", "val: images/val", "test: images/test",
                "names: " + json.dumps(labels, ensure_ascii=False)]
        (output / "dataset.yaml").write_text("\n".join(yaml) + "\n", encoding="utf-8")
        manifest = dict(schema="boss-debugger-yolo-dataset-v1", class_names=labels,
                        classes=class_ids, frames=rows, split_policy="explicit episode group; exact image and original-frame leakage rejected",
                        dataset_yaml=str(output / "dataset.yaml"))
        (output / "manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8")
        incomplete.unlink()
        return manifest
    finally:
        for capture in captures.values():
            capture.release()
