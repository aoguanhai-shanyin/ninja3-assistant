"""Measure causal policy visibility before independently logged 185 health flashes."""
import argparse
from collections import Counter
import json
from pathlib import Path

import numpy as np

from ninja3_assistant.combat.hayabusa.policy_features import OBSERVATION_SIZE, PolicyObservation


def read_rows(path):
    with path.open(encoding="utf-8-sig") as stream:
        return [json.loads(line) for line in stream if line.strip()]


def observation_records(folder):
    rows = read_rows(folder / "worker.jsonl")
    exact = {}
    if (folder / "rollout.jsonl").exists():
        exact = {(r["generation"], r["sequence"]): r for r in read_rows(folder / "rollout.jsonl")
                 if "observation" in r}
    event = "hayabusa_observation" if exact else "status"
    encoder, generation, last = PolicyObservation(), None, -1
    records, hits, keys = [], [], []
    for row in rows:
        v = row["value"]
        if row["event"] == "hayabusa_hit":
            hits.append(v["capturedAt"] / v["frequency"])
        if row["event"] == "hayabusa_timing" and v.get("delivered") and v.get("startedQpc"):
            if v.get("move") in ("FlipUp", "FlipDown", "Jump", "Drop", "Roll"):
                keys.append((v["startedQpc"] / 1e7, v["move"]))
        if row["event"] != event or not isinstance(v, dict) or not (screen := v.get("screen")):
            continue
        frame = screen["frame"]
        t = frame["capturedAt"] / 1e7
        if t <= last:
            continue
        if generation != frame["generation"]:
            encoder, generation = PolicyObservation(), frame["generation"]
        last = t
        player, rope = screen.get("player"), screen.get("ropeHeight")
        def box(body):
            return ((body["left"] + body["right"]) / 2, (body["top"] + body["bottom"]) / 2,
                    body["width"], body["height"])
        objects = [(a["kind"], *box(a["body"])) for a in screen.get("attacks") or ()]
        raw = exact.get((generation, frame["sequence"]))
        if raw:
            obs = np.asarray(raw["observation"])
        elif exact:
            continue
        else:
            obs = encoder.read(t, rope, box(player) if player else None, objects)
        controls = screen.get("dodgeControls")
        h = box(player)[1] - rope if player and rope is not None else None
        records.append((t, generation, obs, h, controls["rightUp"] if controls else None,
                        screen.get("advice") is not None))
    # A repeated flash within 300 ms can come from one damaging contact.
    independent = []
    for t in sorted(hits):
        if not independent or t - independent[-1] > .30001:
            independent.append(t)
    return records, independent, keys


def visibility(records, hits, lookback):
    result = Counter()
    for hit in hits:
        window = [row for row in records if hit - lookback <= row[0] < hit]
        result["hits"] += 1
        result["sampled"] += bool(window)
        usable = [r for r in window if r[5]]
        result["controllable"] += bool(usable)
        for name, predicate in (
            ("body", lambda o: o[0] > 0),
            ("threat", lambda o: min(o[3:OBSERVATION_SIZE]) < 2.49),
            ("both", lambda o: o[0] > 0 and min(o[3:OBSERVATION_SIZE]) < 2.49),
            ("both_close", lambda o: o[0] > 0 and min(o[3:OBSERVATION_SIZE]) < 1.2),
        ):
            result[name] += any(predicate(r[2]) for r in usable)
    return result


def movement_feedback(records, keys):
    result = {}
    for index, (press, kind) in enumerate(sorted(keys)):
        if kind not in ("Jump", "FlipDown", "FlipUp"):
            continue
        before = [r for r in records if r[5] and r[3] is not None and press - .18 <= r[0] <= press]
        if not before:
            continue
        _, generation, _, h, up, _ = before[-1]
        if kind == "FlipUp" and (up is not True or h < 15):
            continue
        if kind != "FlipUp" and (up is not False or not -68 <= h <= -10):
            continue
        end = min(press + .55, keys[index + 1][0] if index + 1 < len(keys) else press + .55)
        observed = result.setdefault(kind, {"eligible": 0, "intervals": []})
        observed["eligible"] += 1
        earliest = 0.
        for t, gen, _, y, right_up, active in records:
            if gen != generation or not active or not press < t < end:
                continue
            if kind == "Jump":
                if y is None:
                    continue
                moved = y < h - 24
            elif right_up is None:
                continue
            else:
                moved = right_up == (kind == "FlipDown")
            if moved:
                observed["intervals"].append((earliest, (t - press) * 1000))
                break
            earliest = (t - press) * 1000
    return result


def movement_keys(folder, states, touches):
    # Early collectors only recorded the originating observation time.
    keys = list(touches)
    if (folder / "rollout.jsonl").exists():
        actions = {r["t"]: r for r in read_rows(folder / "rollout.jsonl") if "observation" in r}
        for t, _, _, height, up, _ in states:
            action = actions.get(t)
            if not action or not action.get("delivered") or not action.get("action") or up is None:
                continue
            if action["action"] == 2:
                move = "FlipUp" if up else "Jump"
            else:
                move = "Roll" if up else "Drop" if height is not None and height < -70 else "FlipDown"
            keys.append((action.get("down_s") or t, move))
    return sorted(keys)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folders", nargs="+", type=Path)
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    report = {}
    for folder in args.folders:
        states, hits, touches = observation_records(folder)
        sdk_down = {t for t, _ in touches}
        source = folder / "rollout.jsonl"
        origin = "sdk-down"
        if source.exists():
            physical = [r for r in read_rows(source) if r.get("delivered") and r.get("action")]
            sdk_down.update(r["down_s"] for r in physical if r.get("down_s") is not None)
            if physical and any(r.get("down_s") is None for r in physical):
                origin = "includes-acknowledged-observation"
        touches = movement_keys(folder, states, touches)
        name = str(folder) if sum(f.name == folder.name for f in args.folders) > 1 else folder.name
        report[name] = {"states": len(states), "sdk_movement_receipts": len(sdk_down),
                               "feedback_origin": origin, "feedback": movement_feedback(states, touches),
                               **{str(ms): visibility(states, hits, ms / 1000) for ms in (300, 600)}}
    text = json.dumps(report, ensure_ascii=False, indent=2)
    if args.output:
        args.output.write_text(text, encoding="utf-8")
    print(text)


if __name__ == "__main__":
    main()
