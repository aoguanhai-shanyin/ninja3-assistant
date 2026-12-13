"""Export causal replay segments from indexed geometry, 320x130 strips and actual press times."""
from collections import Counter
import json
from pathlib import Path

import cv2
import numpy as np

from tools.datasets.prepare_rope_reference import geometry


def _strip_rope(gray):
    # A thin dark line must have lighter neighbours above and below, across the stage.
    image = gray[:, 36:286].astype(np.int16)
    center = image[57:113]
    edge = np.minimum(image[54:110], image[60:116]) - center
    mask = (center < 55) & (edge > 12)
    support = mask.sum(axis=1)
    row = int(support.argmax())
    if support[row] >= 80 and np.count_nonzero(mask[row].reshape(10, 25).sum(axis=1) >= 4) >= 4:
        return 290 + 4*row  # strip begins at y=60, each sample spans four original rows
    return None


def _ring_kernel():
    y, x = np.mgrid[-17:18, -17:18]
    radius = np.hypot(y, x)

    def band(low, high):
        mask = ((radius >= low) & (radius < high)).astype(np.float32)
        return mask / mask.sum()

    return band(12, 14.5) - .35*band(9, 11.5) - .65*band(15.5, 17.5)


_RING = _ring_kernel()


def _shield(gray):
    # A bright circular outline can still locate the player when the box detector
    # loses the body inside the shield. This grants no simulated immunity.
    score = cv2.filter2D(gray, cv2.CV_32F, _RING)[17:-17, 50:280]
    y, x = np.unravel_index(score.argmax(), score.shape)
    if score[y, x] < 55:
        return None
    x, y = int(x)+50, int(y)+17
    angles = np.arange(48) * (np.pi/24)

    def sample(r):
        return gray[y+np.rint(r*np.sin(angles)).astype(int), x+np.rint(r*np.cos(angles)).astype(int)].astype(np.int16)

    rim = np.maximum(sample(13), sample(14))
    if np.count_nonzero((rim > 95) & (rim > sample(16)+20) & (rim > sample(10)+8)) >= 25:
        return 4*x+2, 4*y+62
    return None


def _box(confidence, left, top, right, bottom):
    return dict(confidence=confidence, left=left, top=top, right=right, bottom=bottom)


def _segments(frames, strips, hidden_indices=()):
    parts, part, missing = [], [], {}
    prev = px = rope = None
    hidden = set(hidden_indices)

    def end_part():
        nonlocal part, px
        if len(part) > 1:
            parts.append(part)
        part, px = [], None

    for f in frames:
        t, i = f["t"], f["index"]
        if prev and (t <= prev["t"] or i <= prev["index"]):
            raise ValueError("Non-monotonic capture")
        if prev and (t-prev["t"] > .25 or i != prev["index"]+1):
            end_part()
            rope = None
        prev = f
        if i in hidden:
            end_part()
            rope = None
            missing[t] = "hidden"
            continue
        crop = strips[str(i)]
        if crop.shape != (130, 320, 3):
            raise ValueError("Expected a 320x130 BGR strip")
        gray = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY)
        measured = f["rope"]
        source = "frame"
        if measured is None:
            measured, source = _strip_rope(gray), "strip"
        if measured is not None and 290 <= measured <= 510:
            rope, rope_at = measured, t
        elif rope is not None and t-rope_at <= .24:
            source = "held"
        else:
            end_part()
            rope = None
            missing[t] = "rope"
            continue

        body = None
        marker = _shield(gray)
        if marker is None:
            boxes = [b for b in f["players"] if b[0] >= .4 and 160 < (b[1]+b[3])/2 < 1130 and (b[2]+b[4])/2 > 115]
            if len(boxes) == 1:
                c, l, top, r, b = boxes[0]
                marker, body = ((l+r)/2, (top+b)/2), _box(c, l, top, r, b)
        if marker is not None:
            x, y = marker
            if px is not None and (x < 640) != (px < 640):
                end_part()
            height = y-rope
            if not part and abs(abs(height)-51) > 24:
                missing[t] = "airborne_start"
                continue
            px, px_at = x, t
            position = "box" if body else "shield"
        elif px is not None and t-px_at <= 2.:
            # Carry only the horizontal camera anchor. Height must still come from replayed movement.
            height, position = np.nan, "held"
        else:
            end_part()
            missing[t] = "player"
            continue
        attacks = [dict(kind=k, body=_box(*box)) for k, *box in f["objects"]]
        objects = list(geometry(dict(player=body, ropeHeight=rope, attacks=attacks), px))
        part.append((i, t, height, px, rope, source, position, t-px_at, t-rope_at, objects))
    end_part()
    return parts, missing


def export_segments(folder, dest, *, hidden_indices=()):
    """Write a new Recording NPZ. Hidden video indices break the segment and require reacquisition."""
    folder, dest = Path(folder), Path(dest)
    index = json.loads((folder/"index.json").read_text(encoding="utf8"))
    run = Path(index["worker"].replace("\\", "/")).parents[1].name
    capture = json.loads((folder/(run+".json")).read_text(encoding="utf8"))
    if capture["run"] != run or sorted((round(t*1e9), k) for t, k in capture["moves"]) != [
            (p["down_ns"], p["move"]) for p in index["presses"]]:
        raise ValueError("Geometry and press index disagree")
    frames = capture["frames"]
    with np.load(folder/"strips.npz", allow_pickle=False) as strips:
        parts, missing = _segments(frames, strips, hidden_indices)
    if not parts:
        raise ValueError("No continuous replay segments")
    indices, times, body, px, rope, source, position, px_age, rope_age, objects = zip(*(
        row for part in parts for row in part))
    times, body = np.asarray(times), np.asarray(body)
    starts = np.cumsum([0, *map(len, parts)])
    moves = [p for p in index["presses"] if p["movement_key"]]
    actions = np.zeros(len(times), dtype=np.int8)
    downs = np.full(len(times), np.nan)
    lost = Counter()
    stamps = np.asarray([r["t"] for r in frames])
    for press in moves:
        t = press["down_ns"]/1e9
        i = int(np.searchsorted(times, t, side="right"))-1
        if i < 0 or i+1 in starts:
            j = int(np.searchsorted(stamps, t, side="right"))-1
            lost[missing.get(stamps[j], "endpoint") if j >= 0 else "outside"] += 1
            continue
        if actions[i]:
            raise ValueError("Two movement presses in one capture interval")
        actions[i], downs[i] = press["movement_key"], t
    dest.parent.mkdir(parents=True, exist_ok=True)
    with dest.open("xb") as output:
        np.savez_compressed(output, run=run, worker_sha256=index["worker_sha256"], starts=starts, times=times,
                            actions=actions, downs=downs, body_y=body, below=body > 0,
                            direct=np.asarray(position) == "box", hit_times=[], counts=list(map(len, objects)),
                            boxes=np.asarray([b for frame in objects for b in frame], dtype=np.float32).reshape(-1, 5),
                            indices=indices, px=px, rope=rope, rope_source=source, position_source=position,
                            px_age=px_age, rope_age=rope_age)
    duration = float(np.sum(times[starts[1:]-1] - times[starts[:-1]]))
    return dict(run=run, total_moves=len(moves), included_moves=int(np.count_nonzero(actions)),
                frames=len(times), segments=len(parts), duration=duration, missing=dict(lost))
