"""Fit and evaluate short-gap body-height estimates using disjoint live 185 runs."""
import argparse
import json
from pathlib import Path

import numpy as np

from tools.replay.evaluate_hayabusa_observations import movement_keys, observation_records


def features(height, velocity, elapsed, previous_up, current_up, has_velocity, age, move):
    if current_up:
        hud = 52.
    elif previous_up:
        hud = -50.
    else:
        hud = min(-30., height + np.clip(velocity, -850, 850) * min(.12, elapsed))
    values = [1., height / 160, elapsed, elapsed**2, velocity / 850, elapsed * velocity / 300,
              float(current_up), float(bool(previous_up)), hud / 160, float(height < -75),
              max(0., -height - 60) / 150, float(has_velocity), float(current_up) * height / 160,
              float(current_up) * elapsed, max(0., -velocity / 850) * elapsed, max(0., velocity / 850) * elapsed]
    age = np.clip(age, 0, .6)
    for kind in ("Jump", "FlipUp", "FlipDown", "Drop", "Roll"):
        match = int(move == kind)
        values.extend((match, match * age, match * age**2, match * height / 160,
                       match * elapsed, match * np.clip(age - .12, 0, .3)))
    return hud, values


def estimate_height(coefficients, *, height, velocity, elapsed, previous_up, current_up,
                    has_velocity, last_key_age, last_move):
    """Experimental gap estimate from same-generation observations. Returns (height, age) or None."""
    if current_up is None or not .075 <= elapsed <= .48:
        return None
    _, row = features(height, velocity, elapsed, previous_up, current_up,
                      has_velocity, last_key_age, last_move)
    return float(np.asarray(row) @ coefficients), elapsed


def samples(folder):
    states, _, sdk = observation_records(folder)
    keys = movement_keys(folder, states, sdk)
    for i, (t, generation, _, actual, up, active) in enumerate(states):
        if actual is None or up is None or not active or not -370 <= actual <= 140:
            continue
        previous = [(j, states[j]) for j in range(max(0, i - 6), i)
                    if states[j][1] == generation and states[j][3] is not None and states[j][5]]
        for j, last in previous:
            delta = t - last[0]
            if not .075 <= delta <= .48:
                continue
            earlier = [q for q in states[max(0, j - 3):j] if q[1] == generation and q[3] is not None and q[5]
                       and .04 <= last[0] - q[0] < .32]
            h = last[3]
            v = np.clip((h - earlier[-1][3]) / (last[0] - earlier[-1][0]), -1200, 1200) if earlier else 0.
            actions = [(t - pressed, kind) for pressed, kind in keys if last[0] - .42 <= pressed < t]
            age, move = actions[-1] if actions else (1., "")
            hud, vector = features(h, v, delta, last[4], up, bool(earlier), age, move)
            natural = j == previous[-1][0] and i - j >= 2
            yield natural, h, hud, actual, vector


def fit(x, y):
    scale = np.maximum(x.std(axis=0), .10)
    normalized = x / scale
    weight = np.ones(len(x))
    for _ in range(5):
        regularized = (normalized.T * weight) @ normalized + np.eye(x.shape[1]) * 10
        coeff = np.linalg.solve(regularized, (normalized.T * weight) @ y)
        weight = np.minimum(1., 25. / np.maximum(1., abs(normalized @ coeff - y)))
    return coeff / scale


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--train", nargs="+", required=True)
    parser.add_argument("--holdout", nargs="+", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    train_paths = {(args.evidence / name).resolve() for name in args.train}
    held_paths = {(args.evidence / name).resolve() for name in args.holdout}
    if train_paths & held_paths:
        parser.error("training and holdout runs must be disjoint")
    rows = [(run, *row) for run in args.train + args.holdout for row in samples(args.evidence / run)]
    if not rows:
        parser.error("both splits require observed player positions")
    names, natural, carry, hud, actual, features_rows = zip(*rows)
    runs, natural, target, x = np.array(names), np.array(natural), np.array(actual), np.asarray(features_rows)
    train = np.isin(runs, args.train)
    if not train.any() or train.all():
        parser.error("both splits require observed player positions")
    coefficients = fit(x[train], target[train])
    estimates = {"carry": np.asarray(carry), "hud_velocity": np.asarray(hud), "motion": x @ coefficients}
    report = {}
    groups = {"holdout": ~train, "holdout_after_missing": ~train & natural}
    groups.update({name: runs == name for name in args.holdout})
    for name, chosen in groups.items():
        if chosen.any():
            metrics = {"n": int(chosen.sum())}
            for key, estimate in estimates.items():
                error = abs(estimate[chosen] - target[chosen])
                metrics[key] = {"mean_absolute_px": round(float(np.mean(error)), 2),
                                "p80_px": round(float(np.percentile(error, 80)), 2)}
            report[name] = metrics
    result = {"version": "rope-height-gap-1", "train": args.train, "holdout_runs": args.holdout,
              "coefficients": coefficients.tolist(), "evaluation": report}
    args.output.write_text(json.dumps(result, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False))


if __name__ == "__main__":
    main()
