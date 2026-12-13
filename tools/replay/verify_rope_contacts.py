"""Offline predictions and action controls on a time-indexed camera recording."""
import argparse
from copy import copy
import hashlib
import json
from pathlib import Path

import numpy as np

from tools.replay.rope_camera import CameraReplay
from tools.replay.verify_rope_damage import Recording, _STAR, check_intervals, compact_crossing


def distinct_crossing(rec, first, i, last, y0, y1):
    """Require three approaching observations after the previous contact, in one segment."""
    if i-first < 2 or rec.times[i-2] <= last:
        return False
    for box in rec.frames[i]:
        kind, x, y, width, height = box
        if kind != _STAR or not compact_crossing([box], rec.times[i+1]-rec.times[i], y0, y1):
            continue
        for j in (i-1, i-2):
            dt = rec.times[j+1]-rec.times[j]
            matches = [((px-x-960*dt)**2+(py-y)**2, px, py) for k, px, py, _, _ in rec.frames[j]
                       if k == kind and 12 < px-x < 1920*dt and abs(py-y) < height/2]
            if not matches:
                break
            _, x, y = min(matches)
        else:
            if x-box[1] >= .8*width:
                return True
    return False


def distinct_front(rec, fronts, first, i, last, height):
    """A second trail must independently advance to the masked edge after the last contact."""
    if i-first < 2 or rec.times[i-2] <= last:
        return False
    for x, y in fronts[i]:
        if x != 48 or abs(height-y) > 40:
            continue
        for j in (i-1, i-2):
            dt = rec.times[j+1]-rec.times[j]
            candidates = [(abs(px-x-1500*dt)+abs(py-y), px, py) for px, py in fronts[j]
                          if max(12, abs(py-y)) < px-x < 2250*dt and abs(py-y) <= 40]
            if not candidates:
                break
            _, x, y = min(candidates)
        else:
            if x > 100:
                return True
    return False


class ContactReplay(CameraReplay):
    """Deduplicate repeated overlap, without interpreting every contact as guaranteed immunity."""

    def __init__(self, recording, bands, fronts, clock, cues):
        super().__init__(recording, bands, fronts, clock, cues)
        self.fronts = fronts

    @property
    def invulnerable(self):
        if not super().invulnerable or not self.contacts:
            return False
        first = self.recording.spans[self.segment][0]
        last = self.contacts[-1]
        # A falling character can still overlap a new object after the
        # countdown freezes. Require an advancing tick to rearm early.
        next_tick = np.searchsorted(self.ticks, last, side="right")
        if next_tick == len(self.ticks) or self.ticks[next_tick] > self.recording.times[self.index]:
            return True
        if self._front_contact() and distinct_front(
                self.recording, self.fronts, first, self.index, last, self.height):
            return False
        return not distinct_crossing(self.recording, first, self.index-1, last, self.start_y, self.height)


def controls(recording, bands, fronts, clock, cues):
    predictions = {}
    for mode in ("original", "wait", "swapped"):
        rec = copy(recording)
        if mode == "swapped":
            rec.actions = np.where(rec.actions == 0, 0, 3-rec.actions)
        replay = ContactReplay(rec, bands, fronts, clock, cues)
        replay.reset()
        while not replay.done:
            replay.step(0 if mode == "wait" else "original")
        errors = [abs(h-rec.body[i]) for i, h, _ in replay.poses if rec.direct[i]]
        predictions[mode] = dict(contacts=replay.contacts, poses=len(errors),
                                 height_mae_px=float(np.mean(errors)) if errors else None)
    return predictions


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--recording", type=Path, required=True)
    parser.add_argument("--cues", type=Path, required=True)
    parser.add_argument("--clock", type=Path, required=True)
    parser.add_argument("--intervals", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    rec = Recording(args.recording)
    rows = json.loads(args.cues.read_text(encoding="utf8"))
    if not np.array_equal(rec.times, [row["t"] for row in rows]):
        raise ValueError("Camera times do not match the recording")
    samples = json.loads(args.clock.read_text(encoding="utf8"))
    if not all(a[0] < b[0] for a, b in zip(samples, samples[1:])):
        raise ValueError("Expected strictly increasing camera clock times")
    clock = {t: (age, pixels) for t, age, pixels in samples}
    modes = controls(rec, [row["bands"] for row in rows], [row["fronts"] for row in rows], clock, rows)
    sources = {key: hashlib.sha256(path.read_bytes()).hexdigest()
               for key, path in vars(args).items() if path and key != "output"}
    report = dict(run=rec.run, worker_sha256=rec.digest, input_sha256=sources, moves=int(np.count_nonzero(rec.actions)),
                  captured_seconds=rec.duration, segments=len(rec.spans), predictions=modes)
    if args.intervals:
        evidence = json.loads(args.intervals.read_text(encoding="utf8"))
        cases = [source for source in evidence if source["worker_sha256"] == rec.digest]
        if len(cases) != 1:
            raise ValueError("Expected one set of reviewed intervals for this recording")
        times = [(a/1e9, b/1e9) for a, b in (ev["qpc_ns"] for ev in cases[0]["intervals"])]
        report["review"] = {k: check_intervals(rec, times, v["contacts"]) for k, v in modes.items()}
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("x", encoding="utf8") as output:
        output.write(json.dumps(report, indent=2, allow_nan=False))


if __name__ == "__main__":
    main()
