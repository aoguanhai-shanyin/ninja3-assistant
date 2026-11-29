"""Pure heuristic motion preview; no capture, model, game input or calibrated physics.

Initial constants follow HayabusaPolicy (650px/s jump,1400px/s² gravity,
180ms flip,1200px/s drop,60ms reaction at720px height). Rope-side centers
are approximated by rope±34px. Under-rope free motion is mirrored around
the rope; this does not resolve the game's logical button mode. Roll is
only a continuous35px visual dip over300ms, not a measured displacement.
"""
from __future__ import annotations

import math


ACTIONS = ("Jump", "FlipUp", "FlipDown", "Drop", "Roll", "Wait", "DodgeFlash", "Weapon", "Ninjutsu")
PARAMETERS = ("rope_y", "jump_speed", "gravity", "flip_ms", "drop_speed",
              "horizontal_speed", "initial_vy", "reaction_ms")


def default_parameters(width, height, rope_y=None):
    if type(width) is not int or type(height) is not int or min(width, height) <= 0:
        raise ValueError("预览画面宽高必须为正整数。")
    if rope_y is not None and (not _number(rope_y) or not 0 <= rope_y <= height):
        raise ValueError("绳线坐标必须是原视频范围内的有限数值。")
    scale = height / 720
    return dict(rope_y=height * .6 if rope_y is None else rope_y, jump_speed=650 * scale,
                gravity=1400 * scale, flip_ms=180, drop_speed=1200 * scale,
                horizontal_speed=0., initial_vy=0., reaction_ms=60)


def _number(value):
    return type(value) in (int, float) and math.isfinite(value)


def _parameter_errors(parameters, width, height):
    if not isinstance(parameters, dict):
        return ["运动参数必须是对象。"]
    errors = []
    for key in PARAMETERS:
        value = parameters.get(key)
        if not _number(value):
            errors.append(f"运动参数 {key} 必须是有限数值。")
    if errors:
        return errors
    if not 0 <= parameters["rope_y"] <= height:
        errors.append("绳线坐标超出原视频高度。")
    for key in ("jump_speed", "gravity", "flip_ms", "drop_speed"):
        if parameters[key] <= 0:
            errors.append(f"运动参数 {key} 必须大于零。")
    if parameters["reaction_ms"] < 0:
        errors.append("反应时间不能为负数。")
    return errors


def _origin_errors(origin, width, height):
    if origin is None:
        return []
    if not isinstance(origin, dict) or not all(_number(origin.get(key)) for key in ("x", "y")):
        return ["初始角色坐标必须包含有限 x/y，或保持未选择状态。"]
    if not 0 <= origin["x"] <= width or not 0 <= origin["y"] <= height:
        return ["初始角色坐标超出原视频范围。"]
    return []


def validate_plan(plan, source, moves):
    """Validate a source's optional preview settings without copying move.steps."""
    if not isinstance(plan, dict):
        return ["运动预览配置必须是对象。"]
    errors = []
    move_id = plan.get("move_id")
    move_rows = moves.values() if isinstance(moves, dict) else moves
    if not isinstance(move_id, str) or not any(move.get("id") == move_id for move in move_rows):
        errors.append("运动预览引用了不存在的招式。")
    frame = plan.get("anchor_frame")
    if type(frame) is not int or not source["start_frame"] <= frame < source["end_frame_exclusive"]:
        errors.append("起手锚点帧超出所选视频片段。")
    if "origin" not in plan:
        errors.append("运动预览缺少初始角色坐标字段。")
    errors.extend(_origin_errors(plan.get("origin"), source["width"], source["height"]))
    errors.extend(_parameter_errors(plan.get("parameters"), source["width"], source["height"]))
    return errors


def _validated_steps(steps, reaction_ms):
    if not isinstance(steps, list):
        raise ValueError("动作序列必须为列表。")
    events, previous = [], -1
    for order, step in enumerate(steps):
        if not isinstance(step, dict):
            raise ValueError("动作必须为对象。")
        at, action, hold = step.get("offset_ms"), step.get("action"), step.get("hold_ms")
        if type(at) is not int or not 0 <= at <= 60000 or at < previous or action not in ACTIONS:
            raise ValueError("动作需要有效 action 和递增的非负 offset_ms。")
        if type(hold) is not int or not 1 <= hold <= 2000:
            raise ValueError("hold_ms 必须在1–2000之间；它不是飞行持续时间。")
        previous = at
        events.append((float(at) + reaction_ms, order, action))
    return events


class _Motion:
    def __init__(self, origin, parameters, width, height):
        self.x, self.y = float(origin["x"]), float(origin["y"])
        self.p, self.width, self.height = parameters, width, height
        self.at, self.vy = 0., float(parameters["initial_vy"])
        self.side = 1 if self.y <= parameters["rope_y"] else -1
        self.support = self._support(self.side)
        # A hand-picked body center between the heuristic center and rope is
        # supported at its actual origin instead of snapping on the first frame.
        if (self.y - self.support) * self.side > 0:
            self.support = self.y
        self.mode = "ballistic" if self.vy or (self.y - self.support) * self.side < 0 else "rest"
        self.flip = None
        self.roll_at = None
        self.roll_initial = 0.

    def _support(self, side):
        return max(0., min(self.height, self.p["rope_y"] - side * 34 * self.height / 720))

    def _roll_offset(self, at):
        if self.roll_at is None:
            return 0.
        elapsed = at - self.roll_at
        if elapsed < 0 or elapsed >= 300:
            return 0.
        peak = 35 * self.height / 720
        return self.roll_initial + (peak - self.roll_initial) * elapsed / 120 if elapsed <= 120 else peak * (300 - elapsed) / 180

    def visible_y(self):
        return self.y + self._roll_offset(self.at)

    def advance(self, target):
        """Analytic advancement across flip/drop/landing boundaries."""
        if target <= self.at:
            return
        self.x = max(0., min(self.width, self.x + self.p["horizontal_speed"] * (target - self.at) / 1000))
        while self.at < target:
            dt = (target - self.at) / 1000
            if self.mode == "flip":
                end = self.flip["end"]
                reached = min(target, end)
                fraction = (reached - self.flip["start"]) / (end - self.flip["start"])
                self.y = self.flip["y"] + (self.flip["target"] - self.flip["y"]) * fraction
                self.at = reached
                if reached >= end:
                    self.side = self.flip["side"]
                    self.support = self.flip["target"]
                    self.vy, self.mode, self.flip = 0., "rest", None
                continue
            if self.mode == "drop":
                distance = (self.support - self.y) * self.side
                arrival = max(0., distance / self.p["drop_speed"])
                if arrival <= dt:
                    self.y, self.vy, self.mode = self.support, 0., "rest"
                    self.at += arrival * 1000
                    continue
                self.y += self.side * self.p["drop_speed"] * dt
            elif self.mode == "ballistic":
                z = (self.y - self.support) * self.side
                velocity = self.vy * self.side
                gravity = self.p["gravity"]
                discriminant = velocity * velocity - 2 * gravity * z
                landing = (-velocity + math.sqrt(discriminant)) / gravity if discriminant >= 0 else math.inf
                if 0 <= landing <= dt and velocity + gravity * landing >= 0:
                    self.y, self.vy, self.mode = self.support, 0., "rest"
                    self.at += landing * 1000
                    continue
                self.y += self.vy * dt + .5 * self.side * gravity * dt * dt
                self.vy += self.side * gravity * dt
            self.at = target

    def apply(self, action):
        if action in ("Wait", "Weapon", "Ninjutsu"):
            return
        if action == "Roll":
            self.roll_initial = self._roll_offset(self.at)
            self.roll_at = self.at
            return
        # Carry any active roll displacement into the next action so that its
        # trajectory starts at exactly the previous visual position.
        self.y = self.visible_y()
        self.roll_at = None
        if action in ("FlipUp", "FlipDown"):
            side = 1 if action == "FlipUp" else -1
            self.flip = dict(start=self.at, end=self.at + self.p["flip_ms"],
                             y=self.y, target=self._support(side), side=side)
            self.vy, self.mode = 0., "flip"
            return
        self.flip = None
        self.side = 1 if self.y <= self.p["rope_y"] else -1
        self.support = self._support(self.side)
        if action == "Jump":
            self.vy, self.mode = -self.side * self.p["jump_speed"], "ballistic"
        elif action == "Drop":
            if (self.support - self.y) * self.side < 0:
                self.support = self.y
            self.vy, self.mode = self.side * self.p["drop_speed"], "drop"


def simulate(plan, steps, times_ms, width, height):
    """Sample pure motion at requested times relative to the actual onset anchor.

    Commands occur at offset_ms+reaction_ms, independent of sampling density.
    Simultaneous commands are applied in stored order; the last vertical-motion
    command wins. hold_ms never defines jump/flip duration. A missing selected
    origin returns no invented trajectory. This routine does not validate a
    fabricated source, move ID or anchor frame: those belong to validate_plan.
    """
    if type(width) is not int or type(height) is not int or min(width, height) <= 0:
        raise ValueError("预览画面宽高必须为正整数。")
    if not isinstance(plan, dict) or "origin" not in plan:
        raise ValueError("先设置运动预览及初始角色坐标。")
    errors = _parameter_errors(plan.get("parameters"), width, height) + _origin_errors(plan["origin"], width, height)
    if errors:
        raise ValueError("\n".join(errors))
    previous = -1.
    times = []
    for at in times_ms:
        if not _number(at) or at < 0 or at <= previous:
            raise ValueError("采样时间须为严格递增的非负有限毫秒。")
        times.append(float(at))
        previous = at
    events = _validated_steps(steps, plan["parameters"]["reaction_ms"])
    if plan["origin"] is None:
        return []
    motion = _Motion(plan["origin"], plan["parameters"], width, height)
    rows, index = [], 0
    for at in times:
        while index < len(events) and events[index][0] <= at:
            when, _order, action = events[index]
            # A live position/threat decision has no single offline trajectory.
            if action == "DodgeFlash":
                return rows
            motion.advance(when)
            motion.apply(action)
            index += 1
        motion.advance(at)
        rows.append(dict(ms=at, x=motion.x, y=max(0., min(height, motion.visible_y()))))
    return rows
