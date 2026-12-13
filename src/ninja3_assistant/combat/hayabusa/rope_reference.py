"""Single-fight control benchmark. A missing interval ends the segment, never the fight."""
from collections import deque
from pathlib import Path
import math
import random

import numpy as np

from ninja3_assistant.combat.hayabusa.detector import ATTACK_CLASSES
from ninja3_assistant.combat.hayabusa.rope_arena import RopeArena


# Approximate approach speeds in rope-relative pixels per second, for recorded
# detections only. Generated waves have unrelated class numbers and dynamics.
_SPEED = {"fire": 1500., "shuriken": 960., "slash": 1100.}


def swept_contact(rec, i, first, start_y, end_y):
    """Check relative travel from sample i to i+1, even if a contact removes the object."""
    dt = rec.times[i+1] - rec.times[i]
    for kind, x, y, w, h in rec.frames[i]:
        speed = _SPEED.get(ATTACK_CLASSES[int(kind)])
        # Reject isolated effects already centered on the avatar. At 25 Hz the
        # previous sample can be closer to the axis than at the SDK decision rate.
        if speed is None or x < min(40., speed * dt * .65):
            continue
        vy = 0.
        if i > first:
            interval = rec.times[i] - rec.times[i-1]
            # Match by expected displacement. Never read across a segment boundary.
            candidates = [((px-x-speed*interval)**2 + (py-y)**2, px, py)
                          for k, px, py, _, _ in rec.frames[i-1] if k == kind and px-x > 25]
            if candidates:
                dist, px, py = min(candidates)
                if dist < (40 + .4*speed*interval)**2:
                    speed, vy = (px-x)/interval, (y-py)/interval
        rx, ry = .6*(.4*w + 12), .36*h + 16
        ax, ay = x/rx, (y-start_y)/ry
        dx, dy = -speed*dt/rx, (vy*dt+start_y-end_y)/ry
        fraction = max(0., min(1., -(ax*dx+ay*dy)/(dx*dx+dy*dy)))
        if (ax+fraction*dx)**2 + (ay+fraction*dy)**2 <= 1:
            return True
    # Broad fields do not have the flight pattern of the three moving classes.
    return any(ATTACK_CLASSES[int(k)] not in _SPEED and
               (x/(max(5., .5*w)+12))**2 + ((end_y-y)/(max(5., .36*h)+16))**2 <= 1
               for k, x, y, w, h in rec.frames[i+1])


class Recording:
    def __init__(self, path):
        self.path = Path(path)
        with np.load(path, allow_pickle=False) as data:
            self.run = str(data["run"])
            self.digest = str(data["worker_sha256"])
            self.times = data["times"]
            self.starts = data["starts"]
            self.actions = data["actions"]
            self.downs = data["downs"]
            self.body = data["body_y"]
            self.direct = data["direct"]
            self.below = data["below"]
            self.flashes = data["hit_times"]
            counts, boxes = data["counts"], data["boxes"]
        n = len(self.times)
        if (not n or any(len(a) != n for a in (self.actions, self.downs, self.body, self.direct,
                                               self.below, counts))
                or self.starts[0] != 0 or self.starts[-1] != n or np.any(np.diff(self.starts) < 2)
                or not np.all(np.isfinite(self.times)) or not np.all(np.isin(self.actions, [0, 1, 2]))
                or np.any(counts < 0) or sum(counts) != len(boxes) or not np.isfinite(boxes).all()):
            raise ValueError(f"Invalid recording: {path}")
        self.spans = list(zip(self.starts[:-1].tolist(), (self.starts[1:] - 1).tolist()))
        self.duration = self.longest = 0.
        for start, end in self.spans:
            delta = np.diff(self.times[start:end+1])
            if np.any(delta <= 0) or np.any(delta > .250001):
                raise ValueError(f"Gap inside a continuous segment: {path}")
            duration = float(self.times[end] - self.times[start])
            self.duration += duration
            self.longest = max(self.longest, duration)
        offsets = np.r_[0, np.cumsum(counts)]
        self.frames = [boxes[a:b].tolist() for a, b in zip(offsets, offsets[1:])]


class ReferenceArena(RopeArena):
    """Use original capture times, initializing motion only at observed segment boundaries."""

    def __init__(self, recording, *, sweep=False):
        super().__init__()
        self.recording = recording
        self.duration = recording.duration
        self.sweep = sweep

    @property
    def elapsed(self):
        return self.clock

    def reset(self, *, seed=185, options=None):
        self.delay_rng = random.Random(seed)
        self.clock = 0.
        self.hits = 0
        self.done = False
        self.contacts = []
        self.poses = []
        self.flash_count = 0
        self._begin(0)
        return self._observe(), self._info(False)

    def _begin(self, segment):
        self.segment = segment
        self.index, self.end = self.recording.spans[segment]
        self._spawn()
        self.pending = deque()
        self.last_hit = -1.
        self.flash_count += int(np.sum(self.recording.flashes == self.recording.times[self.index]))
        self._frame()
        height = float(self.recording.body[self.index]) if self.visible else (
            52. if self.recording.below[self.index] else -50.)
        self._reset_motion(height, self.clock)
        self.below = bool(self.recording.below[self.index])

    def _frame(self):
        self.objects = self.recording.frames[self.index]
        self.visible = math.isfinite(self.recording.body[self.index])

    def _info(self, accepted):
        return dict(captured_seconds=self.clock, hits=self.hits, accepted=accepted,
                    segment=self.segment + 1, segments=len(self.recording.spans))

    def step(self, action):
        if self.done:
            raise RuntimeError("Reset before replaying the recording")
        if self.index == self.end:
            # Present the previous endpoint before resetting. The unobserved gap
            # has no action, simulated collision or credited duration.
            self._begin(self.segment + 1)
            return self._observe(), 0., False, False, self._info(False)
        rec, i, start_y = self.recording, self.index, self.height
        delay = self.delay_rng.triangular(.022, .080, .032)
        if action == "original":
            action = int(rec.actions[i])
            delay = float(rec.downs[i] - rec.times[i])
        if action not in (0, 1, 2) or (action and (not math.isfinite(delay) or delay < 0)):
            raise ValueError("Invalid recorded action or press time")
        if action:
            self.pending.append((self.clock + delay, action))
        self.index += 1
        dt = float(rec.times[self.index] - rec.times[i])
        self.flash_count += int(np.sum((rec.flashes > rec.times[i]) & (rec.flashes <= rec.times[self.index])))
        self.clock += dt
        accepted = False
        while self.pending and self.pending[0][0] <= self.clock:
            down, key = self.pending.popleft()
            self.height = self._advance(down)
            accepted = self._press(key, down) or accepted
        self.height = self._advance(self.clock)
        self._frame()
        self.poses.append((self.index, self.height, self.below))
        contact = not self.invulnerable and (
            swept_contact(rec, i, rec.spans[self.segment][0], start_y, self.height)
            if self.sweep else self._touching())
        if contact:
            self.hits += 1
            self.last_hit = self.clock
            self.contacts.append(float(rec.times[self.index]))
        self.done = self.index == self.end and self.segment + 1 == len(rec.spans)
        # Fixed recording lengths cannot reward survival. Use contact loss only.
        return self._observe(), -float(contact), False, self.done, self._info(accepted)
