"""Device-free, fixed-clock rope arena with generated or recorded obstacle geometry."""
from dataclasses import dataclass
from pathlib import Path
import random

import numpy as np

from ninja3_assistant.combat.hayabusa.policy_features import PolicyObservation
from ninja3_assistant.combat.hayabusa.policy_history import CausalPolicyHistory
from ninja3_assistant.combat.hayabusa.replay_env import RopeMotion


TICK = .02
TICKS_PER_STEP = 6
LIMIT = 30000
CONTACTS_PER_LIFE = 3
MAX_CONTACTS = 2 * CONTACTS_PER_LIFE


@dataclass(frozen=True)
class Clip:
    run: str
    times: tuple
    frames: tuple
    visible: tuple


def load_clips(folder):
    """Discard the recorded vertical player path, hit times and outcome labels."""
    clips = []
    for path in sorted(Path(folder).glob("*.npz")):
        with np.load(path, allow_pickle=False) as data:
            times, centers, counts = data["times"], data["centers"], data["counts"]
            boxes, visible = data["boxes"], data["visible"]
            if (len(times) < 2 or times[0] != 0 or not np.all(np.diff(times) > 0)
                    or len(times) != len(counts) or centers.shape != (len(times), 2)
                    or len(visible) != len(times) or np.any(counts < 0) or sum(counts) != len(boxes)
                    or not all(np.isfinite(v).all() for v in (times, centers, boxes))):
                raise ValueError(f"Invalid obstacle recording: {path}")
            frames = []
            offset = 0
            for center, count in zip(centers[:, 0], counts):
                sign = 1 if center < 640 else -1
                frames.append(tuple((int(kind), (x-float(center))*sign, y, w, h)
                                    for kind, x, y, w, h in boxes[offset:offset+count].tolist()))
                offset += count
            clips.append(Clip(str(data["run"]), tuple(times.tolist()), tuple(frames), tuple(visible.tolist())))
    if not clips:
        raise ValueError(f"No obstacle recordings in {folder}")
    return tuple(clips)


class RecordedCourse:
    """Advance the source clock without inventing motion between sparse detections."""

    def __init__(self, clips, rng):
        self.clips, self.rng = clips, rng
        self.queue = []
        self.end = -1.

    def frame(self, now):
        if now > self.end:
            if not self.queue:
                self.queue = list(self.clips)
                self.rng.shuffle(self.queue)
            self.clip = self.queue.pop()
            self.start = now
            self.end = now + self.clip.times[-1]
            self.index = 0
        while self.index + 1 < len(self.clip.times) and self.clip.times[self.index+1] <= now-self.start + 1e-9:
            self.index += 1
        return self.clip.frames[self.index], self.clip.visible[self.index]


class WaveCourse:
    """Generate independent waves. Each wave covers one side, both rope lanes, or the air."""

    def __init__(self, rng):
        self.rng = rng
        self.arrival = 1.2
        self.waves = []

    def frame(self, now):
        while self.arrival < now + 2.2:
            kind = self.rng.randrange(4)
            y, height = ((-64, 66), (52, 60), (8, 154), (-245, 410))[kind]
            self.waves.append((self.arrival, self.rng.uniform(490, 850), kind,
                               y + self.rng.uniform(-9, 9), self.rng.uniform(42, 82), height))
            self.arrival += self.rng.uniform(.84, 1.55)
        while self.waves[0][0] < now - .65:
            self.waves.pop(0)
        return tuple((kind, (at-now)*speed, y, w, h) for at, speed, kind, y, w, h in self.waves
                     if -300 <= (at-now)*speed <= 980), True


class RopeArena(RopeMotion):
    """One decision every 120 ms, six collision checks, a single relay and a 600 s limit."""

    def __init__(self, clips=(), *, shaped=False):
        self.clips = clips
        self.shaped = shaped
        self.done = True
        self.rng = random.Random()

    def reset(self, *, seed=None, options=None):
        if seed is not None:
            self.rng.seed(int(seed))
        course_rng = random.Random(self.rng.getrandbits(64))
        self.delay_rng = random.Random(self.rng.getrandbits(64))
        self.course = RecordedCourse(self.clips, course_rng) if self.clips else WaveCourse(course_rng)
        self.tick = self.hits = 0
        self.last_hit = -1.
        self.done = False
        self.objects, self.visible = self.course.frame(0.)
        self._spawn()
        return self._observe(), self._info(False)

    def _spawn(self):
        self._reset_motion(-50., self.elapsed)
        self.encoder = PolicyObservation()
        self.history = CausalPolicyHistory()

    @property
    def elapsed(self):
        return self.tick * TICK

    @property
    def invulnerable(self):
        return self.elapsed - self.last_hit < .45

    def _press(self, action, now):
        # The button icon changes before the body finishes crossing. A reversal is
        # accepted as soon as the opposite side is available, including mid-motion.
        if (action == 2 and self.below) or (action == 1 and not self.below):
            self.motion = "up" if action == 2 else "down"
            self.origin, self.motion_at, self.next_press = self.height, now, now + .16
            return True
        return super()._press(action, now)

    def _advance(self, now):
        if self.motion not in ("up", "down"):
            return super()._advance(now)
        age = now - self.motion_at
        lower = self.motion == "down"
        if age >= .04 - 1e-9:
            self.below = lower
        target = 52. if lower else -50.
        travel = max(.03, .08 * abs(target-self.origin) / 102.)
        fraction = max(0., min(1., (age - .08) / travel))
        if fraction >= 1:
            self.motion, self.jumps = "idle", 0
        return self.origin + (target-self.origin) * fraction

    def _observe(self):
        # Recenter each recording on a fixed virtual camera. Only decision frames
        # reach the tracker. Intervening frames are used exclusively for physics.
        body = (380., 440. + self.height, 24., 32.) if self.visible else None
        boxes = ((kind, 380. + x, 440. + y, w, h) for kind, x, y, w, h in self.objects)
        obs = self.encoder.read(self.elapsed, 440., body, boxes)
        return self.history.read(self.elapsed, obs)

    def _info(self, accepted):
        return dict(episode="recorded" if self.clips else "procedural",
                    simulated_seconds=self.elapsed, hits=self.hits, accepted=accepted,
                    time_limit_reached=self.tick == LIMIT and self.hits < MAX_CONTACTS)

    def obstacles(self):
        # Same core radii as the short-clip replay, before expanding for the body.
        return [(x, y, max(10., .80*w), max(10., .72*h)) for _, x, y, w, h in self.objects]

    def _touching(self):
        for _, x, y, w, h in self.objects:
            rx = max(5., .40*w) + 12.
            if abs(x) <= rx and (x/rx)**2 + ((self.height-y)/(max(5., .36*h)+16.))**2 <= 1:
                return True
        return False

    def step(self, action):
        if self.done:
            raise RuntimeError("Reset the arena before stepping")
        if action not in (0, 1, 2):
            raise ValueError("Action must be Wait, Left or Right")
        start, previous_hits = self.elapsed, self.hits
        # Independent from the obstacle RNG so different decisions see the same waves.
        down = start + self.delay_rng.triangular(.022, .080, .032)
        accepted = False
        pending = bool(action)
        for _ in range(TICKS_PER_STEP):
            self.tick += 1
            now = self.elapsed
            if pending and now >= down:
                self.height = self._advance(down)
                accepted = self._press(action, down)
                pending = False
            self.height = self._advance(now)
            self.objects, self.visible = self.course.frame(now)
            if not self.invulnerable and self._touching():
                self.hits += 1
                self.last_hit = now
                if self.hits == CONTACTS_PER_LIFE:
                    pending = False
                    self._spawn()
                if self.hits == MAX_CONTACTS:
                    break
        self.done = self.hits == MAX_CONTACTS or self.tick == LIMIT
        reward = self.elapsed - start
        if self.shaped:
            reward -= 2. * (self.hits - previous_hits) + .006 * accepted
        info = self._info(accepted)
        return self._observe(), reward, self.hits == MAX_CONTACTS, info["time_limit_reached"], info
