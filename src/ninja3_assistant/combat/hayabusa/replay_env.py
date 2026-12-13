"""Counterfactual vertical movement against recorded, rope-relative 185 projectiles.

The camera and projectile emissions follow the recording. Actions change the simulated
body and its collisions, not the recorded boss AI. A surviving clip is truncated at
its last captured frame; it never counts as a 600-second training-ground finish.
"""
from collections import deque
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from ninja3_assistant.combat.hayabusa.policy_features import encode_observation


@dataclass(frozen=True)
class ReplayEpisode:
    name: str
    run: str
    times: np.ndarray
    centers: np.ndarray
    visible: np.ndarray
    observations: np.ndarray
    occupied: tuple


def load_episodes(directory):
    episodes = []
    for path in sorted(Path(directory).glob("*.npz")):
        with np.load(path, allow_pickle=False) as data:
            times, centers, visible = data["times"], data["centers"], data["visible"]
            counts, boxes = data["counts"], data["boxes"]
            if len(times) < 2 or not np.all(np.diff(times) > 0) or sum(counts) != len(boxes):
                raise ValueError(f"Invalid projectile frames in {path}")
            sign = 1 if np.median(centers[:, 0]) < 640 else -1
            observations, occupied = [], []
            at = 0
            previous = []
            prev_time = None
            prev_signature = None
            for i, count in enumerate(counts):
                frame = boxes[at:at + count]
                at += count
                signature = (frame.tobytes(), centers[i, 0])
                if signature != prev_signature:
                    dt = times[i] - prev_time if prev_time is not None else 0
                    tracks = []
                    remaining = list(previous)
                    for kind, cx, h, w, bh in frame.tolist():
                        x = (cx - centers[i, 0]) * sign
                        vx = vy = 0.
                        candidates = [(np.hypot(x - t[1], h - t[2]), j) for j, t in enumerate(remaining)
                                      if t[0] == kind]
                        if candidates and 0 < dt <= .25:
                            distance, j = min(candidates)
                            if distance < min(170, 35 + dt * 2600):
                                prior = remaining.pop(j)
                                vx = np.clip((x - prior[1]) / dt, -1900, 1900)
                                vy = np.clip((h - prior[2]) / dt, -1400, 1400)
                        tracks.append((kind, x, h, vx, vy, w, bh))
                    prev_signature, previous, prev_time = signature, tracks, times[i]
                observations.append(encode_observation(True, 0, 0, previous))
                # Approximate damaging cores inside the visual effects plus the player's hurtbox.
                zones = []
                for _, x, h, _, _, w, bh in previous:
                    radius_x = max(5., .40 * w) + 12.
                    if abs(x) < radius_x:
                        radius_y = (max(5., .36 * bh) + 16.) * np.sqrt(1 - (x / radius_x) ** 2)
                        zones.append((h - radius_y, h + radius_y))
                occupied.append(tuple(zones))
            episodes.append(ReplayEpisode(path.stem, str(data["run"]), times, centers, visible,
                                          np.asarray(observations, dtype=np.float32), tuple(occupied)))
    if not episodes:
        raise ValueError(f"No replay episodes in {directory}")
    return episodes


# Median changes in rope-relative body center after delivered SDK presses. Measurements
# use 185 status frames before the next touch. A left press in flight can reach the lower rope.
_JUMP_TIMES = (0., .065, .15, .25, .35, .43, .55, .65, .79)
_JUMP_DELTA = (0., 0., -49., -133., -170., -166., -134., -82., 0.)
_UPPER, _LOWER = -50., 52.


class RopeMotion:
    """Shared rope-relative vertical motion. Times are seconds on the simulation clock."""

    def _reset_motion(self, height, now):
        self.height = self.origin = height
        self.velocity = 0.
        self.motion = "fall" if height < _UPPER - 15 else "idle"
        self.below = height > 0
        self.motion_at = self.next_press = now
        self.jumps = 0

    def _press(self, action, now):
        if action == 0 or now < self.next_press or self.motion in ("down", "up", "drop"):
            return False
        if action == 1 and self.below:
            # A roll produced no reliable vertical displacement. No invulnerability bonus is assumed.
            self.next_press = now + .16
            return True
        if action == 2 and not self.below and self.jumps >= 4:
            return False
        if action == 2:
            self.motion = "up" if self.below else "jump"
            self.jumps += int(not self.below)
        else:
            self.motion = "drop" if self.height < _UPPER - 20 else "down"
        self.motion_at, self.origin, self.next_press = now, self.height, now + .16
        return True

    def _advance(self, now):
        t = now - self.motion_at
        if self.motion == "jump":
            offset = float(np.interp(t, _JUMP_TIMES, _JUMP_DELTA)) if t <= .79 else (t - .79) * 750
            h = max(-350., self.origin + offset)
            if t > .43 and h >= _UPPER:
                self.motion, self.jumps, h = "idle", 0, _UPPER
        elif self.motion == "fall":
            h = min(_UPPER, self.origin + 1500 * t * t)
            if h >= _UPPER:
                self.motion, self.jumps = "idle", 0
        elif self.motion in ("up", "down", "drop"):
            is_up = self.motion == "up"
            end = _UPPER if is_up else _LOWER
            delay = .09 if is_up or self.motion == "drop" else .16
            travel = abs(end - self.origin) / 1350 if self.motion == "drop" else .18
            phase = max(0., min(1., (t - delay) / max(.04, travel)))
            h = self.origin + phase * (end - self.origin)
            if phase >= 1:
                self.motion, self.below, self.jumps = "idle", not is_up, 0
        else:
            h = self.height
        return h


class HayabusaReplayEnv(RopeMotion):
    """Gym-style reset/step; one policy decision every approximately 80 ms."""

    def __init__(self, episodes, seed=None, *, press_delays=()):
        self.episodes = list(episodes)
        if not self.episodes:
            raise ValueError("At least one replay episode is required")
        self.rng = np.random.default_rng(seed)
        self.press_delays = np.asarray(press_delays, dtype=float)
        if (self.press_delays.ndim != 1 or not np.isfinite(self.press_delays).all()
                or np.any(self.press_delays < 0)):
            raise ValueError("Press delays must be finite nonnegative seconds")
        self.delay_rng = self.rng.spawn(1)[0]
        self.pending = deque()
        self.done = True

    def reset(self, seed=None, options=None):
        if seed is not None:
            self.rng = np.random.default_rng(seed)
            self.delay_rng = self.rng.spawn(1)[0]
        self.pending.clear()
        options = options or {}
        choice = options["episode_index"] if "episode_index" in options else self.rng.integers(len(self.episodes))
        self.episode = self.episodes[choice]
        self.index = int(options.get("start_index", 0))
        if not 0 <= self.index < len(self.episode.times) - 1:
            raise ValueError("start_index must precede the last recorded frame")
        self.start = self.episode.times[self.index]
        self._reset_motion(float(self.episode.centers[self.index, 1]), self.start)
        self.last_hit = -np.inf
        self.hits = 0
        self.done = False
        return self._observation(), self._info(False)

    def _observation(self):
        feature = self.episode.observations[self.index].copy()
        visible = self.episode.visible[self.index]
        feature[0] = float(visible)
        feature[1] = max(-2, min(2, self.height / 160)) if visible else 0
        feature[2] = max(-2, min(2, self.velocity / 850)) if visible else 0
        return feature

    def _info(self, accepted):
        return dict(episode=self.episode.name, run=self.episode.run, hits=self.hits, accepted=accepted,
                    survival_seconds=float(self.episode.times[self.index] - self.start))

    def step(self, action):
        if self.done:
            raise RuntimeError("Reset before stepping a completed replay")
        if action not in (0, 1, 2):
            raise ValueError("Unknown physical key")
        ep = self.episode
        start = ep.times[self.index]
        accepted = 0
        if self.press_delays.size:
            down = start + self.delay_rng.choice(self.press_delays)
            if action:
                # Both keys share one SDK finger; preserve the order of submitted presses.
                self.pending.append((max(down, self.pending[-1][0]) if self.pending else down, action))
        else:
            accepted = int(self._press(action, start))
        hits_before = self.hits
        # SDK status samples can each span a full decision interval. Dense video supplies two frames per action.
        end = self.index + 1
        if end < len(ep.times) - 1 and ep.times[end] - start < .075:
            end += 1
        while self.index < end:
            self.index += 1
            now = ep.times[self.index]
            previous_height = self.height
            while self.pending and self.pending[0][0] <= now:
                down, key = self.pending.popleft()
                self.height = self._advance(down)
                accepted += self._press(key, down)
            h = self._advance(now)
            self.velocity = (h - previous_height) / (now - ep.times[self.index - 1])
            self.height = h
            if now - self.last_hit >= .45 and any(lo <= h <= hi for lo, hi in ep.occupied[self.index]):
                self.hits += 1
                self.last_hit = now
                if self.hits >= 3:
                    break
        elapsed = ep.times[self.index] - start
        terminated = self.hits >= 3
        truncated = self.index == len(ep.times) - 1 and not terminated
        self.done = terminated or truncated
        if self.done:
            self.pending.clear()
        reward = float(elapsed - 1.5 * (self.hits - hits_before) - 2.0 * terminated - .006 * accepted)
        return self._observation(), reward, bool(terminated), bool(truncated), self._info(bool(accepted))
