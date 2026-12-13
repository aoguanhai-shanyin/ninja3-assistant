"""Pair reviewed physical taps with the earlier visual observation from that clip."""

import argparse
import csv
import json
from collections import defaultdict
from pathlib import Path

import numpy as np

from ninja3_assistant.combat.hayabusa.policy_features import (
    ACTION_NAMES,
    FEATURE_VERSION,
    demonstration_features,
)
from ninja3_assistant.combat.hayabusa.policy_history import (
    HISTORY_VERSION,
    CausalPolicyHistory,
)


def prepare(observations, labels, output, history=False):
    clips = defaultdict(list)
    with observations.open(encoding="utf-8") as stream:
        for line in stream:
            board, *row = json.loads(line)
            clips[board].append(row)
    truth = {}
    key_ids = {key.lower(): i for i, key in enumerate(ACTION_NAMES)}
    with labels.open(encoding="utf-8-sig", newline="") as stream:
        for row in csv.DictReader(stream):
            target = row["board"], int(row["target_video_frame"])
            key = key_ids[row["label"].lower()]
            if truth.setdefault(target, key) != key:
                raise ValueError(f"Conflicting reviewed actions for {target}")
    features, actions, groups, target_frames = [], [], [], []
    for board, frames in clips.items():
        encoder = CausalPolicyHistory() if history else None
        for frame, observation in demonstration_features(frames):
            if encoder is not None:
                observation = encoder.read(frame / 30, observation)
            # The reviewed 30 fps timeline assigns each 15 Hz observation the next two-frame bin.
            target = board, frame + 2
            if target in truth:
                actions.append(truth.pop(target))
                features.append(observation)
                groups.append(board)
                target_frames.append(target[1])
    if truth or not actions:
        raise ValueError(
            f"Unpaired demonstration labels: {len(truth)}; paired: {len(actions)}"
        )
    output.parent.mkdir(parents=True, exist_ok=True)
    np.savez_compressed(
        output,
        features=np.stack(features),
        actions=np.asarray(actions, dtype=np.int64),
        groups=np.asarray(groups),
        target_frames=np.asarray(target_frames, dtype=np.int32),
        feature_version=HISTORY_VERSION if history else FEATURE_VERSION,
    )
    return {
        "examples": len(actions),
        "groups": len(set(groups)),
        "keys": np.bincount(actions, minlength=3).tolist(),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--observations", type=Path, required=True)
    parser.add_argument(
        "--labels",
        type=Path,
        required=True,
        help="CSV with board,target_video_frame,label",
    )
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument(
        "--history", action="store_true", help="Use the causal 600 ms history contract"
    )
    args = parser.parse_args()
    print(
        json.dumps(prepare(args.observations, args.labels, args.output, args.history))
    )


if __name__ == "__main__":
    main()
