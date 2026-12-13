"""Export chronological, geometry-only rope clips from the 16 archived 185 fights."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory

import cv2
import numpy as np

from ninja3_assistant.combat.hayabusa.detector import ATTACK_CLASSES
from tools.replay.verify_hayabusa_survival import highest_settings, image


def sources():
    for split, stage, count in (("train", "gen-000/collect", 6), ("dev", "initial/eval", 3),
                                ("test", "gen-000/eval", 3)):
        for number in range(1, count + 1):
            yield split, f"online-skill-six/{stage}/round-{number:03}"
    for pair in (1, 2):
        for arm in ("baseline", "candidate"):
            yield "test", f"paired-movement/pair-{pair:02}/{arm}/attempt-001"


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def rows(path):
    with path.open(encoding="utf-8-sig") as stream:
        for line in stream:
            yield json.loads(line)


def playfield_rope(jpeg):
    """Recover a dark horizontal rope from this capture only, excluding the left HUD."""
    gray = cv2.imdecode(np.frombuffer(base64.b64decode(jpeg), np.uint8), cv2.IMREAD_GRAYSCALE)
    if gray is None or gray.shape != (130, 320):
        raise ValueError("Expected a 320 x 130 playfield crop")
    pixels = gray[:, 45:-15].astype(np.int16)
    center = pixels[53:116]
    background = np.minimum(pixels[50:113], pixels[56:119])
    support = ((center < 55) & (background - center > 12)).mean(axis=1)
    row = int(support.argmax())
    # Capture crop starts at y=60. Each stored row covers four full-resolution rows.
    return 60 + 4 * (53 + row) + 2 if support[row] >= .22 else None


def worker_events(path, steps, *, recover_rope=False):
    screens, receipts, hits, relays = [], [], [], []
    for row in rows(path):
        event, value = row["event"], row.get("value")
        if event == "hayabusa_observation":
            screen = value["screen"]
            if recover_rope and screen.get("ropeHeight") is None and value.get("playfield"):
                rope = playfield_rope(value["playfield"])
                if rope is not None:
                    screen = dict(screen, ropeHeight=rope, recoveredRope=True)
            frame = screen["frame"]
            screens.append((frame["generation"], frame["sequence"], frame["capturedAt"]/value["frequency"], screen))
        elif event == "hayabusa_action":
            down = value["startedQpc"]/value["frequency"] if value.get("startedQpc") else None
            receipts.append((value["generation"], value["sequence"], value["action"], value["delivered"], down))
        elif event == "hayabusa_hit":
            hits.append((value["capturedAt"]/value["frequency"], value["hit"]["x"], value["hit"]["y"]))
        elif event == "status" and value == "已识别单人训练免费接力。":
            relays.append(len(screens))
    for step, frame, receipt in zip(steps, screens, receipts, strict=True):
        key = step["generation"], step["sequence"]
        if frame[:3] != (*key, step["t"]) or receipt != (*key, step["action"], True, step["down_s"]):
            raise ValueError(f"{path}: observation or action receipt mismatch at {key}")
        if not step["delivered"] or step["action"] not in (0, 1, 2):
            raise ValueError(f"{path}: invalid movement at {key}")
        if step["action"] and (step["down_s"] is None or step["down_s"] < step["t"]):
            raise ValueError(f"{path}: missing or early movement at {key}")
    return [r[-1] for r in screens], hits, relays


def hit_times(steps, hits, relay):
    # Deduplicate only nearby repeated flashes within one life and observation generation.
    times = np.array([r["t"] for r in steps])
    previous = None
    kept = []
    for time, x, y in sorted(hits):
        index = int(times.searchsorted(time, side="right")) - 1
        life = (steps[index]["generation"] if index >= 0 else None, index >= relay)
        if previous is not None:
            prior, px, py, group = previous
            if life == group and time-prior <= .32 and (x-px)**2 + (y-py)**2 <= 16**2:
                continue
        kept.append(time)
        previous = time, x, y, life
    return np.asarray(kept, dtype=np.float64)


def geometry(screen, player_x):
    rope = screen["ropeHeight"]
    sign = 1 if player_x < 640 else -1
    candidates = []
    for obj in screen.get("attacks") or ():
        b = obj["body"]
        x, y = (b["left"]+b["right"])/2, (b["top"]+b["bottom"])/2
        if (x < 145 and y < 255) or y > rope + 160:
            continue
        candidates.append((obj["kind"], b, x, y))
    # A weak, isolated detection centered on the recorded body often traces the
    # player's own effect. Apply this at extraction, never using a simulated pose.
    distant = any(kind == "shuriken" and abs(x-player_x) >= 150 for kind, _, x, _ in candidates)
    player = screen.get("player")
    for kind, b, x, y in candidates:
        width = b["right"]-b["left"]
        if (kind == "shuriken" and player and not distant and b.get("confidence", 1.) < .5
                and abs(x-player_x) < min(40., max(5., .4*width)+12.)
                and abs(y-(player["top"]+player["bottom"])/2) < 32):
            continue
        yield (ATTACK_CLASSES.index(kind), (x-player_x)*sign, y-rope, width, b["bottom"]-b["top"])


def clips(steps, screens, relay):
    segment, player_x = [], None
    for i, (step, screen) in enumerate(zip(steps, screens, strict=True)):
        prev = steps[i-1] if i else None
        if prev and step["t"] <= prev["t"]:
            raise ValueError("SDK observations must be strictly chronological")
        reset = not prev or step["generation"] != prev["generation"] or i == relay or prev["life_lost"]
        if reset:
            player_x = None
        body, rope = screen.get("player"), screen.get("ropeHeight")
        controls = screen.get("dodgeControls")
        old_x = player_x
        if rope is None:
            player_x = None
        elif body:
            player_x = (body["left"]+body["right"])/2
        flipped = old_x is not None and player_x is not None and (old_x < 640) != (player_x < 640)
        valid = player_x is not None and controls is not None
        # game_seconds belongs to the interval following its row. Keep its closing endpoint.
        if (reset or not valid or flipped or step["t"]-prev["t"] > .25
                or not prev["progress_known"] or prev["game_seconds"] <= 0 or prev["after_confirmed_end"]):
            if len(segment) >= 2:
                yield segment
            segment = []
        if valid:
            height = (body["top"]+body["bottom"])/2 - rope if body else np.nan
            direct = bool(body and body["confidence"] >= .4 and body["confidence"] != .5)
            segment.append((i, height, direct, controls["rightUp"], list(geometry(screen, player_x))))
    if len(segment) >= 2:
        yield segment


def prepare_fight(folder, run, dest, *, recover_rope=False):
    meta = json.loads((folder/"episode.json").read_text(encoding="utf8"))
    params = folder/"parameters.png"
    if digest(params) != meta["parameters_sha256"] or not highest_settings(image(params)):
        raise ValueError(f"{run}: missing maximum settings evidence")
    if (meta["truncated"] or meta["training_entries"] != 1 or meta["worker_exit"] != 0
            or meta["worker_error"] or meta["outcome"] != "defeat"):
        raise ValueError(f"{run}: incomplete archived fight")
    steps = list(rows(folder/"rollout.jsonl"))
    screens, hits, relays = worker_events(folder/"worker.jsonl", steps, recover_rope=recover_rope)
    relay = meta["relay_after_steps"]
    if (relays != [relay] or not 0 < relay < len(steps) or not steps[relay-1]["life_lost"]
            or sum(r["life_lost"] for r in steps) != 2 or len(hits) != meta["hit_events"]):
        raise ValueError(f"{run}: incomplete life or hit evidence")
    segments = list(clips(steps, screens, relay))
    if not segments:
        raise ValueError(f"{run}: no consecutive advancing frames")
    indices, heights, direct, below, objects = zip(*(row for part in segments for row in part))
    times = np.asarray([s["t"] for s in steps])
    actions = np.asarray([s["action"] for s in steps], dtype=np.int8)
    downs = np.asarray([s["down_s"] for s in steps], dtype=np.float64)
    kept = hit_times(steps, hits, relay)
    starts = np.cumsum([0, *map(len, segments)], dtype=np.int32)
    rows_used = np.asarray(indices)
    recorded = [s["seconds_left"] for s in steps if s["seconds_left"] is not None]
    if not recorded or recorded[-1] != meta["last_seconds_left"] or len(kept) != meta["reward_hit_events"]:
        raise ValueError(f"{run}: clock or flash count differs from archived summary")
    provenance = dict(run=run, worker_sha256=digest(folder/"worker.jsonl"),
                      rollout_sha256=digest(folder/"rollout.jsonl"))
    np.savez_compressed(dest, **provenance, starts=starts, times=times[rows_used],
                        actions=actions[rows_used], downs=downs[rows_used], body_y=np.asarray(heights),
                        direct=np.asarray(direct), below=np.asarray(below),
                        counts=np.asarray(list(map(len, objects)), dtype=np.int32),
                        boxes=np.asarray([b for frame in objects for b in frame], dtype=np.float32).reshape(-1, 5),
                        hit_times=kept, all_times=times, all_actions=actions, all_downs=downs)
    return dict(**provenance, params_sha256=meta["parameters_sha256"], file=dest.name, sha256=digest(dest),
                elapsed_game_seconds=round(600-recorded[-1], 1), observed_game_seconds=meta["observed_game_seconds"],
                clip_game_seconds=sum(steps[r[0]]["game_seconds"] for part in segments for r in part[:-1]),
                recovered_rope_frames=sum(bool(screens[i].get("recoveredRope")) for i in indices),
                clips=len(segments), frames=len(indices), raw_frames=len(steps), raw_hits=len(hits), hits=len(kept))


def prepare(evidence, output, *, recover_rope=False):
    output.parent.mkdir(parents=True, exist_ok=True)
    manifest, seen = [], set()
    with TemporaryDirectory(dir=output.parent) as scratch:
        stage = Path(scratch)/"reference"
        for split, run in sources():
            dest = stage/split/(run.replace("/", "-")+".npz")
            dest.parent.mkdir(parents=True, exist_ok=True)
            record = prepare_fight(evidence/run, run, dest, recover_rope=recover_rope)
            if record["worker_sha256"] in seen:
                raise ValueError(f"{run}: repeated fight evidence")
            seen.add(record["worker_sha256"])
            manifest.append(dict(split=split, **record))
        (stage/"manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf8")
        stage.rename(output)
    return manifest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True, help="New reference directory")
    parser.add_argument("--recover-rope", action="store_true",
                        help="Diagnostic only: recover missing rope heights from a visible line in the same capture")
    args = parser.parse_args()
    if args.output.exists():
        parser.error("choose a new output directory")
    records = prepare(args.evidence, args.output, recover_rope=args.recover_rope)
    print(f"Saved {len(records)} fights and {sum(r['clips'] for r in records)} clips in {args.output}")


if __name__ == "__main__":
    main()
