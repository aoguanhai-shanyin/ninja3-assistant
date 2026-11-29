"""Export the current corrected move for the explicit Worker profile mode."""
from copy import deepcopy
import hashlib
import math
from pathlib import Path

from .debug_project import save_project, validate_project
from .editor import atomic


EXECUTABLE_ACTIONS = ("Jump", "FlipUp", "FlipDown", "Drop", "Roll", "Wait", "DodgeFlash")
GENERIC_CLASSES = ("boss", "player", "attack", "fire", "blackfire", "shuriken", "slash", "flash")


def export_profile(project, source_id, onnx_path, output):
    errors = validate_project(project)
    if errors:
        raise ValueError("；".join(errors))
    source = next((row for row in project["sources"] if row["id"] == source_id), None)
    plan = source.get("motion_plan") if source else None
    if not plan or plan["origin"] is None:
        raise ValueError("先定位当前招式起手并设置初始角色位置。")
    move = next(row for row in project["moves"] if row["id"] == plan["move_id"])
    boss = next(row for row in project["bosses"] if row["id"] == move["boss_id"])
    if move["class_name"].lower() in GENERIC_CLASSES:
        raise ValueError("运行配置需要具体招式的起手类别，普通玩家、Boss或攻击物体类别不能代替起手。")
    if not any(step["action"] != "Wait" for step in move["steps"]):
        raise ValueError("当前招式至少需要一个移动躲避步骤。")
    previous, release = -1, -1
    for step in move["steps"]:
        if step["action"] not in EXECUTABLE_ACTIONS:
            raise ValueError("当前执行器只支持跳跃、翻转、下落、翻滚、按位置躲闪和等待；不能丢弃其他动作。")
        at, hold = step["offset_ms"], step["hold_ms"]
        if at <= previous or not 1 <= hold <= 500:
            raise ValueError("运行指令时间须严格递增，按住时长须在1–500ms内。")
        if step["action"] != "Wait":
            if at < release:
                raise ValueError("相邻躲避动作间隔须覆盖上次按住时间及35ms执行窗口。")
            release = at + hold + 35
        previous = at
    if str(onnx_path).startswith(("//", "\\\\")):
        raise ValueError("请选择本机ONNX文件。")
    model = Path(onnx_path).expanduser().resolve()
    if not model.is_file() or model.suffix.lower() != ".onnx":
        raise ValueError("请选择本地已导出的YOLO检测ONNX模型。")
    settings = project.get("model", {})
    if not isinstance(settings, dict):
        raise ValueError("模型设置必须是对象。")
    size, confidence = settings.get("imgsz", 960), settings.get("conf", .5)
    if type(size) is not int or not 32 <= size <= 4096 or size % 32 or type(confidence) not in (int, float) or not math.isfinite(confidence) or not 0 < confidence <= 1:
        raise ValueError("模型尺寸须为32的正整数倍，置信度须大于0且不超过1。")
    origin, parameters = plan["origin"], plan["parameters"]
    side = "above" if origin["y"] < parameters["rope_y"] else "below"
    if any(step["action"] == "DodgeFlash" for step in move["steps"]):
        side = "either"
    profile = dict(schema="boss-dodge-profile-v1", boss_id=boss["id"], name=boss["name"],
        model=dict(path=str(model), imgsz=size, confidence=confidence,
                   sha256=hashlib.sha256(model.read_bytes()).hexdigest()),
        moves=[dict(id=move["id"], name=move["name"], onset_class=move["class_name"], start_side=side,
                    steps=deepcopy(move["steps"]), motion=dict(width=source["width"], height=source["height"],
                        origin=deepcopy(origin), parameters=deepcopy(parameters)))])
    if any(step["action"] == "DodgeFlash" for step in move["steps"]) and "flash_geometry" in move:
        geometry = move["flash_geometry"]
        if abs(geometry["offset_y"]) > source["height"] or geometry["half_height"] > source["height"]:
            raise ValueError("一闪几何的偏移和半高不能超过当前视频高度。")
        profile["moves"][0]["flash_geometry"] = dict(deepcopy(geometry), reference_height=source["height"])
    output = Path(output).expanduser().resolve()
    sidecar = output.with_name("source-project.json")
    if output.exists() or sidecar.exists():
        raise FileExistsError("运行配置已存在，请使用新的导出目录。")
    output.parent.mkdir(parents=True, exist_ok=True)
    # Keep the full human corrections beside the frozen executable subset.
    save_project(sidecar, project)
    atomic(output, profile)
    return profile
