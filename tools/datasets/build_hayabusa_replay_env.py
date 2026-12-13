"""Extract exogenous projectile tracks from QPC-aligned 185 training videos."""
import argparse
import bisect
import csv
import json
from pathlib import Path

import cv2
import numpy as np

from ninja3_assistant.combat.hayabusa.detector import ATTACK_CLASSES, HayabusaDetector
from ninja3_assistant.combat.hayabusa.player_detector import HayabusaPlayerDetector, PlayerBodyLocator
from ninja3_assistant.paths import resource_root


def samples(folder):
    screens = []
    hits = []
    for line in (folder / "worker.jsonl").read_text(encoding="utf-8").splitlines():
        row = json.loads(line)
        value = row["value"]
        if row["event"] == "hayabusa_hit":
            hits.append(value["capturedAt"] / value["frequency"])
        if row["event"] != "status" or not isinstance(value, dict):
            continue
        screen = value.get("screen")
        if not screen or not screen.get("ropeHeight") or not screen.get("player") or screen.get("advice") is None:
            continue
        body = screen["player"]
        px = (body["left"] + body["right"]) / 2
        height = (body["top"] + body["bottom"]) / 2 - screen["ropeHeight"]
        screens.append((screen["frame"]["capturedAt"] / 1e7, px, height, screen["ropeHeight"]))
    return screens, hits


def rope_height(image, previous):
    gray = cv2.cvtColor(image[190:555, 130:1150], cv2.COLOR_BGR2GRAY)
    dark = (gray < 32).mean(axis=1)
    smooth = np.convolve(dark, np.ones(5) / 5, mode="same")
    contrast = smooth - (np.roll(smooth, 10) + np.roll(smooth, -10)) / 2
    top = int(np.argmax(contrast[12:-12])) + 12
    return top + 190 if smooth[top] >= .6 and contrast[top] >= .38 else previous


def save_episode(folder, output, start, stamps, records, centers, ropes, visible, hits):
    counts = np.array([len(frame) for frame in records], dtype=np.int16)
    boxes = np.asarray([box for frame in records for box in frame], dtype=np.float32).reshape(-1, 5)
    local_hits = [h - stamps[0] for h in hits if stamps[0] <= h <= stamps[-1]]
    path = output / f"{folder.name}-{start:05d}.npz"
    partial = path.with_suffix(".tmp")
    with partial.open("wb") as archive:
        np.savez_compressed(archive, run=folder.name, first_qpc_seconds=stamps[0],
                            times=np.array(stamps) - stamps[0], centers=centers, rope=ropes,
                            visible=visible, counts=counts, boxes=boxes, hit_times=local_hits)
    partial.replace(path)
    print(f"{path.name}: {len(stamps)} captured frames, {len(boxes)} boxes", flush=True)
    return path


def extract_status(folder, output):
    rows = [json.loads(line) for line in (folder / "worker.jsonl").read_text(encoding="utf-8").splitlines()]
    event = "hayabusa_observation" if any(r["event"] == "hayabusa_observation" for r in rows) else "status"
    hits = [r["value"]["capturedAt"] / r["value"]["frequency"] for r in rows if r["event"] == "hayabusa_hit"]
    segments = []
    current = []
    for row in rows:
        value = row["value"]
        if row["event"] != event or not isinstance(value, dict) or not (s := value.get("screen")):
            continue
        if s.get("advice") is None:
            continue
        t = s["frame"]["capturedAt"] / 1e7
        if current and t <= current[-1][1]:
            continue
        if current and t - current[-1][1] > .65:
            segments.append(current)
            current = []
        body, rope = s.get("player"), s.get("ropeHeight")
        if not current and (not body or rope is None):
            continue
        valid = bool(body and rope is not None)
        pose = (((body["left"] + body["right"]) / 2, (body["top"] + body["bottom"]) / 2 - rope)
                if valid else current[-1][3])
        boxes = []
        if rope is not None:
            for a in s.get("attacks") or ():
                b = a["body"]
                x, y = (b["left"] + b["right"]) / 2, (b["top"] + b["bottom"]) / 2
                if x < 145 and y < 255 or x < 260 and y < 125 or y > rope + 160:
                    continue
                boxes.append((ATTACK_CLASSES.index(a["kind"]), x, y - rope, b["width"], b["height"]))
        current.append((s["frame"]["sequence"], t, boxes, pose, rope if rope is not None else current[-1][4], valid))
    segments.append(current)
    for segment in segments:
        if len(segment) < 8:
            continue
        frames, times, boxes, poses, ropes, valid = zip(*segment)
        save_episode(folder, output, frames[0], times, boxes, poses, ropes, valid, hits)


def extract(folder, output, model, player):
    movie = next(folder.glob("*.avi"))
    with movie.with_suffix(".csv").open(encoding="utf-8-sig") as handle:
        times = np.array([int(row["qpc_ns"]) / 1e9 for row in csv.DictReader(handle)])
    poses, hits = samples(folder)
    if not hits:
        return []
    sample_times = [p[0] for p in poses]
    spans = []
    for hit in sorted(hits):
        if not times[0] <= hit <= times[-1]:
            continue
        # Each run contributes its approach, successful pre-hit dodges and the aftermath.
        lo = max(0, int(np.searchsorted(times, hit - 5.0)))
        hi = min(len(times), int(np.searchsorted(times, hit + 2.2)))
        if spans and lo <= spans[-1][1]:
            spans[-1] = (spans[-1][0], max(hi, spans[-1][1]))
        else:
            spans.append((lo, hi))
    paths = []
    video = cv2.VideoCapture(str(movie))
    try:
        for start, end in spans:
            video.set(cv2.CAP_PROP_POS_FRAMES, start)
            records, centers, ropes, visible, stamps = [], [], [], [], []
            signature = None
            detections = []
            player.reset()
            body = last_pose = None
            last_rope = 443
            for index in range(start, end):
                ok, image = video.read()
                if not ok:
                    break
                t = times[index]
                pos = bisect.bisect_right(sample_times, t) - 1
                stamp = image[100:550:8, 120:1160:8].tobytes()
                if stamp != signature:
                    rgb = cv2.cvtColor(image, cv2.COLOR_BGR2RGB)
                    detections = model.predict(rgb)
                    body = player.locate(rgb, t)
                    signature = stamp
                rope = rope_height(image, poses[pos][3] if pos >= 0 and t - sample_times[pos] < .25 else last_rope)
                last_rope = rope
                valid = False
                if body is not None:
                    left, top, right, bottom = body
                    x, y = (left + right) / 2, (top + bottom) / 2
                    if x > 90 and y > 160 and (x > 260 or y > 240):
                        last_pose, valid = (x, y - rope), True
                if not valid and pos >= 0 and t - sample_times[pos] < .23:
                    last_pose, valid = poses[pos][1:3], True
                if last_pose is None:
                    continue
                x, height = last_pose
                frame = []
                for det in detections:
                    left, top, right, bottom = det.xyxy
                    cx, cy = (left + right) / 2, (top + bottom) / 2
                    if cx < 145 and cy < 255 or cx < 260 and cy < 125 or cy > rope + 160:
                        continue
                    # Store raw geometry and axis once. Relative velocities are reconstructed causally.
                    frame.append((ATTACK_CLASSES.index(det.kind), cx, cy - rope, right - left, bottom - top))
                records.append(frame)
                centers.append((x, height))
                visible.append(valid)
                ropes.append(rope)
                stamps.append(t)
            if len(stamps) < 25:
                continue
            paths.append(save_episode(folder, output, start, stamps, records, centers, ropes, visible, hits))
    finally:
        video.release()
    return paths


def calibration(evidence, archives):
    """Report actual body displacement after an SDK down, stopping at the next physical key."""
    measured = {}
    for path in archives:
        with np.load(path, allow_pickle=False) as data:
            folder = evidence / str(data["run"])
            rows = [json.loads(line) for line in (folder / "worker.jsonl").read_text(encoding="utf-8").splitlines()]
            moves = sorted((event["startedQpc"] / 1e7, event["move"]) for row in rows
                           if row["event"] == "hayabusa_timing" and (event := row["value"]).get("delivered")
                           and event.get("startedQpc") and event.get("move") in ("Jump", "FlipUp", "FlipDown", "Drop", "Roll"))
            if "first_qpc_seconds" in data:
                origin = float(data["first_qpc_seconds"])
            else:
                # Older caches stored offsets from the first visible frame rather than its QPC.
                with next(folder.glob("*.avi")).with_suffix(".csv").open(encoding="utf-8-sig") as f:
                    start = int(list(csv.DictReader(f))[int(path.stem.rsplit("-", 1)[1])]["qpc_ns"]) / 1e9
                hits = [r["value"]["capturedAt"] / 1e7 for r in rows if r["event"] == "hayabusa_hit"]
                if not len(data["hit_times"]) or not any(t >= start for t in hits):
                    continue
                origin = min(t for t in hits if t >= start) - data["hit_times"][0]
            times, poses, visible = origin + data["times"], data["centers"], data["visible"]
            for i, (press, move) in enumerate(moves):
                before = int(np.searchsorted(times, press, side="right")) - 1
                if before < 0 or not visible[before] or press - times[before] > .10:
                    continue
                x, y = poses[before]
                if move in ("Jump", "FlipDown") and not -70 <= y <= -15 or move == "FlipUp" and y < 20:
                    continue
                until = moves[i + 1][0] if i + 1 < len(moves) else press + 1.
                for seconds in (.08, .16, .24, .32, .40, .64, .80):
                    index = int(np.searchsorted(times, press + seconds))
                    if index >= len(times) or times[index] >= until or times[index] - press - seconds > .05:
                        continue
                    if visible[index] and abs(poses[index, 0] - x) < 50:
                        measured.setdefault(move, {}).setdefault(seconds, []).append(poses[index, 1] - y)
    return {move: {str(t): {"n": len(values), "median_delta_y": round(float(np.median(values)), 1)}
                   for t, values in sorted(bins.items())} for move, bins in measured.items()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--runs", nargs="+")
    parser.add_argument("--calibration-only", action="store_true")
    parser.add_argument("--status-only", action="store_true", help="Export full live observations at their native sampling rate")
    parser.add_argument("--model", type=Path, default=resource_root() / "assets" / "hayabusa-detector.onnx")
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    if args.status_only:
        if not args.runs:
            parser.error("--runs is required for status extraction")
        for run in args.runs:
            extract_status(args.evidence / run, args.output)
        return
    if not args.calibration_only:
        if not args.runs:
            parser.error("--runs is required for extraction")
        cv2.setNumThreads(1)
        model = HayabusaDetector(args.model, use_gpu=False)
        player = PlayerBodyLocator(HayabusaPlayerDetector(args.model.with_name("hayabusa-player.onnx"), use_gpu=False))
        for run in args.runs:
            extract(args.evidence / run, args.output, model, player)
    measured = calibration(args.evidence, sorted(args.output.glob("*.npz")))
    (args.output / "calibration.json").write_text(json.dumps(measured, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
