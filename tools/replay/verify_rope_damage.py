"""Compare an experimental contact model to independently reviewed HP intervals, offline."""
import argparse
from copy import copy
import json
from pathlib import Path

import cv2
import numpy as np

from ninja3_assistant.combat.hayabusa.detector import ATTACK_CLASSES
from ninja3_assistant.combat.hayabusa.rope_reference import Recording, ReferenceArena, swept_contact


_STAR = ATTACK_CLASSES.index("shuriken")
_FIRE = ATTACK_CLASSES.index("fire")
_FLASH = ATTACK_CLASSES.index("flash")


def fire_rows(frame, player_x, rope):
    """Find luminous horizontal trails 48–168 px beside the player in a 320x130 BGR crop."""
    if frame.shape != (130, 320, 3):
        raise ValueError("Expected a 320 x 130 playfield crop")
    b, g, r = cv2.split(frame.astype(np.int16))
    levels = []
    for side in (1, -1):
        cols = round(player_x/4) + side*np.arange(12, 43)
        if cols.min() < 0 or cols.max() >= frame.shape[1]:
            continue
        core = ((r[:, cols] > 205) & (g[:, cols] > 180) & (r[:, cols] >= b[:, cols]-15)).sum(1)
        warm = ((r[:, cols] > 205) & (g[:, cols] > 140) & (r[:, cols] > b[:, cols]+24)).sum(1)
        edge = np.lib.stride_tricks.sliding_window_view(np.pad(warm, 2), 5).max(axis=1)
        ys = np.flatnonzero((core >= 19) & (edge >= 6))
        for group in np.split(ys, np.flatnonzero(np.diff(ys) > 1)+1):
            if len(group) >= 2:
                y = 62 + 4*np.mean(group)
                if 115 <= y <= 535:
                    levels.append(round(y-rope))
    return levels


def compact_crossing(objects, dt, y0, y1, *, previous=None):
    """Check both axes during the same part of a crossing, including corner overlaps."""
    travel = 960*dt
    for kind, x, y, w, h in objects:
        if kind != _STAR or x < min(40., travel*.65):
            continue
        # The central half-height is capped to avoid merged detection boxes.
        rx, ry = .6*(.4*w+12), min(.5*h, 32)+24
        t0 = max(0., (x-rx)/travel)
        t1 = min(1., (x+rx)/travel)
        if t0 <= t1:
            drift = 0.
            if previous is not None:
                # The repeated frames have zero apparent velocity. Estimate slope
                # from the last distinct approach, never from the post-gap box.
                candidates = [((px-x)**2 + (py-y)**2, px, py) for k, px, py, _, _ in previous
                              if k == kind and px > x+12 and abs(py-y) <= 100]
                if not candidates or h < .5*w:
                    continue
                _, px, py = min(candidates)
                drift = travel*(y-py)/(px-x)
            a, b = y0+t0*(y1-y0-drift), y0+t1*(y1-y0-drift)
            if min(a, b)-ry <= y <= max(a, b)+ry:
                return True
    return False


def resumed_crossing(rec, first, i, poses):
    """On the first changed sample, bridge at most 250 ms of repeated geometry."""
    boxes = rec.frames[i]
    if not boxes or boxes == rec.frames[i+1]:
        return False
    j = i
    while j > first and rec.frames[j-1] == boxes:
        j -= 1
    dt = rec.times[i+1] - rec.times[j]
    if j == first or i-j < 2 or dt > .25:
        return False
    # Only infer the path for a stationary simulated player. The wait control
    # must not depend on the keys in the original recording.
    y = poses[-1][1]
    if any(h != y for _, h, _ in poses[-(i-j+2):]):
        return False
    return compact_crossing(boxes, dt, y, y, previous=rec.frames[j-1])


def supported_obstacles(rec, bands):
    """A new box on the player can be a friendly effect. Require an earlier approach."""
    frames, trails = [], []
    for first, last in rec.spans:
        for i in range(first, last+1):
            prior = [obj for j in range(max(first, i-3), i) if rec.times[i]-rec.times[j] <= .25
                     for obj in rec.frames[j]]
            frame = []
            for obj in rec.frames[i]:
                kind, x, y, w, h = obj
                if kind == _STAR and h < .5*w:
                    continue
                if any(k == kind and abs(py-y) <= 100 and
                       (px > x+12 or (kind == _FLASH and abs(pw-w) > 12))
                       for k, px, py, pw, _ in prior):
                    frame.append(obj)
            frames.append(frame)
            # Fire may cross from either side of the camera. A bright horizontal
            # strip alone cannot distinguish an incoming trail from the player's cast.
            trails.append([y for y in bands[i] if any(
                k == _FIRE and 128 <= abs(x) <= 500 and abs(py-y) <= 64
                for k, x, py, _, _ in prior + rec.frames[i])])
    return frames, trails


class DamageReplay(ReferenceArena):
    """Keep this candidate out of practice and policy optimization until independently verified."""
    def __init__(self, recording, bands, stopped=()):
        if len(bands) != len(recording.times):
            raise ValueError("Fire rows must align with the archived samples")
        self.raw = recording
        rec = copy(recording)
        rec.frames, self.bands = supported_obstacles(recording, bands)
        super().__init__(rec)
        self.stopped = stopped

    def step(self, action):
        self.start_y = self.height
        return super().step(action)

    def _touching(self):
        rec, i = self.recording, self.index-1
        if rec.times[self.index] in self.stopped:
            return False
        first = rec.spans[self.segment][0]
        return (swept_contact(rec, i, first, self.start_y, self.height)
                or compact_crossing(rec.frames[i], rec.times[i+1]-rec.times[i], self.start_y, self.height)
                or resumed_crossing(self.raw, first, i, self.poses)
                or any(abs(y-self.start_y) <= 32 for y in self.bands[i]))


def predict(rec, bands, action, stopped=()):
    replay = DamageReplay(rec, bands, stopped)
    replay.reset()
    while not replay.done:
        replay.step(action)
    return replay.contacts


def check_intervals(rec, intervals, contacts, tolerance=.1):
    """Pair once, within a continuous segment. Unmarked contacts stay unverified."""
    times = sorted(contacts)
    # A nearest-first choice may consume the only feasible contact for the
    # next drop. Maximize chronological pairs, then minimize total error.
    states = [(0., []) for _ in range(len(times)+1)]
    rows = []
    for start, end in sorted(intervals):
        if end < start:
            raise ValueError("Reversed health measurement interval")
        bounds = next(((rec.times[a], rec.times[b]) for a, b in rec.spans
                       if rec.times[a] <= start <= end <= rec.times[b]), None)
        prev, states = states, [(0., [])]
        for j, t in enumerate(times):
            choices = [states[-1], prev[j+1]]
            if bounds and bounds[0] <= t <= bounds[1] and start-tolerance <= t <= end+tolerance:
                delta = t - max(start, min(end, t))
                cost, pairs = prev[j]
                choices.append((cost+abs(delta), [*pairs, (len(rows), j, delta)]))
            states.append(min(choices, key=lambda v: (-len(v[1]), v[0])))
        rows.append(dict(start=start, end=end, covered=bool(bounds), contact=None, error_ms=None))
    used = set()
    for i, j, delta in states[-1][1]:
        rows[i].update(contact=times[j], error_ms=round(delta*1000, 3))
        used.add(j)
    return dict(checks=rows, contacts=len(times), matched=len(used),
                unverified=[t for j, t in enumerate(times) if j not in used])


def evaluate(directory, labels):
    reports = []
    seen = set()
    for source in labels:
        name = Path(source["source"]).parent.name
        rec = Recording(directory/(name+".npz"))
        if rec.digest != source["worker_sha256"] or rec.digest in seen:
            raise ValueError(f"Wrong or duplicate worker source for {name}")
        seen.add(rec.digest)
        bands = json.loads((directory/(name+"-bands.json")).read_text(encoding="utf8"))
        clock = json.loads((directory/(name+"-clock.json")).read_text(encoding="utf8"))
        # Third column counts bright pixels in the countdown digit region. The
        # second is seconds since a visible change, using past frames only.
        stopped = {t for t, age, pixels in clock if age >= .32 and pixels >= 300}
        if not set(rec.times).issubset({t for t, _, _ in clock}):
            raise ValueError(f"Missing frame timestamps in {name}")
        swapped = copy(rec)
        swapped.actions = np.where(rec.actions == 0, 0, 3-rec.actions)
        predictions = {"original": predict(rec, bands, "original", stopped), "wait": predict(rec, bands, 0, stopped),
                       "swapped": predict(swapped, bands, "original", stopped)}
        # Scoring is separate from step(). Do not use post-hit pixels or corrected
        # body positions as motion inputs, including when the same key was pressed.
        intervals = [(a/1e9, b/1e9) for a, b in (event["qpc_ns"] for event in source["intervals"])]
        reports.append(dict(run=name, worker_sha256=rec.digest, moves=int(np.count_nonzero(rec.actions)),
                            **{mode: check_intervals(rec, intervals, times) for mode, times in predictions.items()}))
    if not reports:
        raise ValueError("No damage evidence")
    return reports


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--recordings", required=True, type=Path)
    parser.add_argument("--intervals", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    results = evaluate(args.recordings, json.loads(args.intervals.read_text(encoding="utf8")))
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(results, indent=2, allow_nan=False), encoding="utf8")
    for row in results:
        for mode in ("original", "wait", "swapped"):
            result = row[mode]
            print(row["run"], mode, result["matched"], "/", len(result["checks"]),
                  "reviewed drops matched,", len(result["unverified"]), "other contacts unverified")


if __name__ == "__main__":
    main()
