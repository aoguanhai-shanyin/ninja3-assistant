"""Evaluate frozen policies against the same independently recorded replay segments."""

import argparse
import hashlib
import json
from pathlib import Path

import numpy as np
import torch
from stable_baselines3 import PPO

from ninja3_assistant.combat.hayabusa.policy_features import PolicyObservation
from ninja3_assistant.combat.hayabusa.policy_history import (
    CausalPolicyHistory,
    HISTORY_SIZE,
)
from ninja3_assistant.combat.hayabusa.replay_env import load_episodes
from tools.models.train_hayabusa_policy import evaluate_replays


def recorded_inputs(path):
    """Replay the recorded player position as observed, keeping hit labels separate."""
    visual, history = PolicyObservation(), CausalPolicyHistory()
    features, histories = [], []
    with np.load(path, allow_pickle=False) as data:
        times, hits = data["times"], data["hit_times"]
        hits = [h for i, h in enumerate(hits) if not i or h - hits[i - 1] >= 0.30]
        boxes = iter(data["boxes"])
        for t, center, rope, visible, count in zip(
            times, data["centers"], data["rope"], data["visible"], data["counts"]
        ):
            objects = []
            for _ in range(count):
                kind, x, y, w, h = next(boxes)
                objects.append((int(kind), x, y + rope, w, h))
            body = (center[0], center[1] + rope, 0, 0) if visible else None
            obs = visual.read(t, rope, body, objects)
            features.append(obs)
            histories.append(history.read(t, obs))
    return (
        np.stack(features),
        np.stack(histories),
        np.asarray([any(0 < h - t <= 0.6 for h in hits) for t in times]),
    )


def run(directory, policies):
    episodes = load_episodes(directory)
    observed = [recorded_inputs(directory / (ep.name + ".npz")) for ep in episodes]
    features, histories, pre_hit = (np.concatenate(arrays) for arrays in zip(*observed))
    models = {"wait": None}
    hashes = {}
    for name, path in policies.items():
        models[name] = PPO.load(path, device="cpu")
        hashes[name] = hashlib.sha256(path.read_bytes()).hexdigest()
    results = {}
    for name, model in models.items():
        evaluation = evaluate_replays(episodes, model, seed=185)
        inp = (
            histories
            if model is not None and model.observation_space.shape == (HISTORY_SIZE,)
            else features
        )
        predicted = (
            model.predict(inp, deterministic=True)[0]
            if model is not None
            else np.zeros(len(inp), dtype=int)
        )
        evaluation["recorded_action_counts"] = {
            label: np.bincount(predicted[mask], minlength=3).tolist()
            for label, mask in (
                ("all", np.ones(len(inp), dtype=bool)),
                ("before_logged_hit_600ms", pre_hit),
                ("upper", (features[:, 0] > 0) & (features[:, 1] < 0)),
                ("lower", (features[:, 0] > 0) & (features[:, 1] > 0)),
                ("player_missing", features[:, 0] == 0),
            )
        }
        groups = {}
        for start in evaluation["starts"]:
            groups.setdefault(start["run"], []).append(start)
        metrics = ("survival_seconds", "hits", "reward")
        evaluation["by_run"] = {
            run: {key: float(np.mean([x[key] for x in rows])) for key in metrics}
            for run, rows in groups.items()
        }
        evaluation["run_weighted"] = {
            k: float(np.mean([row[k] for row in evaluation["by_run"].values()]))
            for k in metrics
        }
        results[name] = evaluation
    return {
        "checkpoint_sha256": hashes,
        "episode_sha256": {
            ep.name: hashlib.sha256(
                (directory / (ep.name + ".npz")).read_bytes()
            ).hexdigest()
            for ep in episodes
        },
        "source": str(directory),
        "results": results,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--episodes", required=True, type=Path)
    parser.add_argument(
        "--actor",
        required=True,
        nargs=2,
        action="append",
        metavar=("NAME", "CHECKPOINT"),
    )
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    models = {name: Path(path) for name, path in args.actor}
    if len(models) != len(args.actor) or "wait" in models:
        parser.error("Choose distinct actor names other than wait")
    torch.set_num_threads(1)
    report = run(args.episodes, models)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(
        json.dumps(report, indent=2, allow_nan=False), encoding="utf-8"
    )
    print(
        json.dumps(
            {name: row["run_weighted"] for name, row in report["results"].items()}
        )
    )


if __name__ == "__main__":
    main()
