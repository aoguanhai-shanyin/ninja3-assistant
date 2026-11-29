"""Fit measured player centers through the existing motion simulator.

Observations are native video coordinates at known times, never editable
trajectory vertices. Commands and all unselected parameters remain fixed.
"""
from __future__ import annotations

import math

import numpy as np

from .motion_preview import simulate


def fit_parameters(plan, steps, samples, width, height,
                   parameter_names=("jump_speed", "gravity")):
    """Return a fitted parameter copy and pixel RMSE without mutating inputs.

Fit one jump_speed/gravity/flip_ms, or jump_speed and gravity together.
At least one more distinct observation time than fitted parameters is needed.
The bounded local search keeps each positive parameter within 1/100--100
times its starting value. Flat or indistinguishable motion is rejected.
"""
    try:
        names = tuple(parameter_names)
    except TypeError as error:
        raise ValueError("请选择跳跃初速、重力、翻转耗时，或跳跃初速与重力。") from error
    if (not names or not all(isinstance(name, str) for name in names) or len(names) != len(set(names)) or
            not (len(names) == 1 and names[0] in ("jump_speed", "gravity", "flip_ms") or
                 len(names) == 2 and set(names) == {"jump_speed", "gravity"})):
        raise ValueError("请选择单个跳跃初速、重力、翻转耗时，或跳跃初速与重力。")
    # Validate the same geometry, parameters and command contract as preview.
    if not simulate(plan, steps, [0], width, height):
        raise ValueError("先设置初始角色坐标，再用真实角色观测校准。")
    if not isinstance(samples, list) or len(samples) < len(names) + 1:
        raise ValueError(f"至少需要 {len(names) + 1} 个不同时间的真实角色观测。")
    for sample in samples:
        if (not isinstance(sample, dict) or not all(
                type(sample.get(key)) in (int, float) and math.isfinite(sample[key])
                for key in ("ms", "x", "y")) or sample["ms"] < 0 or
                not 0 <= sample["x"] <= width or not 0 <= sample["y"] <= height):
            raise ValueError("校准观测须包含非负有限 ms 和原图范围内的有限 x/y。")
    observations = sorted(samples, key=lambda sample: sample["ms"])
    times = [sample["ms"] for sample in observations]
    if len(set(times)) != len(times):
        raise ValueError("校准观测时间不能重复；每帧只保留一个真实角色中心。")
    target = np.array([[sample["x"], sample["y"]] for sample in observations], dtype=float)
    initial = np.log([plan["parameters"][name] for name in names])
    lower, upper = initial - math.log(100), initial + math.log(100)

    def predicted(values):
        parameters = dict(plan["parameters"])
        parameters.update((name, float(value)) for name, value in zip(names, np.exp(values)))
        rows = simulate(dict(plan, parameters=parameters), steps, times, width, height)
        return np.array([[row["x"], row["y"]] for row in rows], dtype=float)

    def jacobian(values):
        columns = []
        for index in range(len(names)):
            left, right = values.copy(), values.copy()
            left[index] = max(lower[index], left[index] - .0001)
            right[index] = min(upper[index], right[index] + .0001)
            columns.append((predicted(right)[:, 1] - predicted(left)[:, 1]) /
                           (right[index] - left[index]))
        matrix = np.column_stack(columns)
        singular = np.linalg.svd(matrix, compute_uv=False)
        if singular[-1] <= max(.000001, singular[0] * .000001):
            raise ValueError("观测无法区分所选运动参数；请选动作进行中的不同帧，固定时机与其他参数。")
        return matrix

    values = initial.copy()
    before = predicted(values) - target
    residual = before.copy()
    loss = float(np.sum(residual ** 2))
    for _iteration in range(60):
        matrix = jacobian(values)
        direction = np.linalg.lstsq(matrix, -residual[:, 1], rcond=.000001)[0]
        direction /= max(1., float(np.max(np.abs(direction))))
        if np.max(np.abs(direction)) < .00000001:
            break
        for attempt in range(12):
            candidate = np.clip(values + direction * .5 ** attempt, lower, upper)
            next_residual = predicted(candidate) - target
            next_loss = float(np.sum(next_residual ** 2))
            if next_loss < loss - max(1., loss) * .000000000001:
                values, residual, loss = candidate, next_residual, next_loss
                break
        else:
            break
    jacobian(values)
    rmse_before = float(np.sqrt(np.mean(np.sum(before ** 2, axis=1))))
    rmse_after = float(np.sqrt(loss / len(observations)))
    if rmse_before - rmse_after <= max(.000001, rmse_before * .00000001):
        raise ValueError("校准未降低观测误差，保留原运动参数。")
    parameters = dict(plan["parameters"])
    parameters.update((name, float(value)) for name, value in zip(names, np.exp(values)))
    return dict(parameters=parameters, rmse_before=rmse_before, rmse_after=rmse_after,
                observations=len(observations))
