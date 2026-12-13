"""Compare original key timing, measured poses and simulated contacts on whole held-out fights."""
import argparse
import hashlib
import json
from pathlib import Path

import numpy as np

from ninja3_assistant.combat.hayabusa.rope_reference import Recording, ReferenceArena
from tools.replay.rope_arena import choose, load_actor


def matched_events(recording, contacts):
    """Maximum one-to-one chronological matches, never borrowing a flash across gaps."""
    matches = 0
    for first, last in recording.spans:
        start, end = recording.times[first], recording.times[last]
        flashes = [t for t in recording.flashes if start <= t <= end]
        index = 0
        for t in contacts:
            if not start <= t <= end:
                continue
            while index < len(flashes) and flashes[index] < t - .25:
                index += 1
            if index < len(flashes) and flashes[index] <= t + .25:
                matches += 1
                index += 1
    return matches


def reproduce(recording, policy, seed):
    env = ReferenceArena(recording)
    obs, _ = env.reset(seed=seed)
    actions = [0, 0, 0]
    while not env.done:
        if env.index == env.end:
            obs, *_ = env.step(0)
            continue
        if policy == "original":
            action = int(recording.actions[env.index])
        elif isinstance(policy, int):
            action = policy
        else:
            action, _ = choose(policy, obs)
        actions[action] += 1
        obs, *_ = env.step("original" if policy == "original" else action)
    result = dict(contacts=env.hits, actions=actions)
    # Waiting is a negative control. Both runs use the same segment starts and
    # timestamps. A flash near a contact is not proof the collision caused it.
    if policy == "original" or policy == 0:
        errors = [abs(y-recording.body[i]) for i, y, _ in env.poses if recording.direct[i]]
        result.update(covered_flashes=env.flash_count, matches=matched_events(recording, env.contacts),
                      measured_poses=len(errors), absolute_error_px=float(sum(errors)))
    return result


def audit(reference, actors, seeds):
    policies = {"original": "original", "wait": 0, "left": 1, "right": 2}
    policies.update({name: load_actor(path) for name, path in actors.items()})
    rows = []
    seen = set()
    for path in sorted(reference.glob("*.npz")):
        rec = Recording(path)
        if rec.digest in seen:
            raise ValueError(f"Repeated source in {reference}: {rec.run}")
        seen.add(rec.digest)
        results = {}
        for name, policy in policies.items():
            results[name] = [reproduce(rec, policy, seed) for seed in (seeds[:1] if name == "original" else seeds)]
        rows.append(dict(run=rec.run, worker_sha256=rec.digest, archive_sha256=hashlib.sha256(path.read_bytes()).hexdigest(),
                         segments=len(rec.spans), captured_seconds=rec.duration, longest_seconds=rec.longest,
                         flashes=len(rec.flashes), results=results))
    if not rows:
        raise ValueError("No archived reference fights")
    actual = [r["results"]["original"][0] for r in rows]
    stationary = [r["results"]["wait"][0] for r in rows]
    count = sum(r["measured_poses"] for r in actual)
    totals = {name: [sum(r["results"][name][i]["contacts"] for r in rows)
                     for i in range(len(rows[0]["results"][name]))] for name in policies}
    return dict(kind="single-fight-geometry-replay", seeds=seeds, contact_totals=totals, fights=rows,
                actors={name:policies[name].sha for name in actors}, measured_poses=count,
                mean_absolute_error_px=sum(r["absolute_error_px"] for r in actual)/count if count else None,
                all_flashes=sum(r["flashes"] for r in rows),
                covered_flashes=sum(r["covered_flashes"] for r in actual),
                coincident_contacts=sum(r["matches"] for r in actual),
                wait_control=dict(coincident_contacts=sum(r["matches"] for r in stationary),
                                  mean_absolute_error_px=sum(r["absolute_error_px"] for r in stationary)/count
                                  if count else None))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--reference", required=True, type=Path)
    parser.add_argument("--policy", type=Path, required=True)
    parser.add_argument("--prior", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    actors = {"ppo": args.policy}
    if args.prior:
        actors["prior"] = args.prior
    report = audit(args.reference, actors, list(range(8)))
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, indent=2, allow_nan=False), encoding="utf8")
    print(json.dumps({k:v for k, v in report.items() if k != "fights"}, indent=2))


if __name__ == "__main__":
    main()
