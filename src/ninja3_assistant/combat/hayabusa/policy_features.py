"""Shared physical-key policy observations, in upright 1280 × 720 game coordinates."""
import math

import numpy as np


ACTION_NAMES = ("Wait", "Left", "Right")
FEATURE_VERSION = "hayabusa-rope-lanes-v1"
HORIZONS = (0.0, 0.16, 0.32)
LANES = (-165.0, -72.0, 0.0, 68.0)
OBSERVATION_SIZE = 3 + len(HORIZONS) * len(LANES)


def encode_observation(player_visible, height, vertical_velocity, tracks):
    """Tracks are (kind, x-from-player, y-from-rope, vx, vy, width, height).

    The positive x direction points toward the boss. Y increases downwards.
    Positions are in pixels, velocities in pixels/second, relative to the player
    horizontally and the rope vertically. Inputs must be causal observations.
    """
    height = max(-2.0, min(2.0, height / 160.0)) if player_visible else 0.0
    velocity = max(-2.0, min(2.0, vertical_velocity / 850.0)) if player_visible else 0.0
    lanes = [2.5] * (len(HORIZONS) * len(LANES))
    for _, x, y, vx, vy, width, box_height in tracks:
        for i, dt in enumerate(HORIZONS):
            dx = max(0.0, abs(x + vx * dt) - width / 2) / 140
            for j, lane in enumerate(LANES):
                dy = max(0.0, abs(y + vy * dt - lane) - box_height / 2) / 58
                pos = i * len(LANES) + j
                lanes[pos] = min(lanes[pos], math.hypot(dx, dy))
    return np.array([bool(player_visible), height, velocity, *lanes], dtype=np.float32)


class PolicyObservation:
    """Causal geometry shared by demonstration clips and the live SDK Worker."""

    def __init__(self):
        self.last_time = self.last_height = None
        self.held_x = 380
        self.previous = []

    def read(self, time_seconds, rope, body, objects):
        dt = time_seconds - self.last_time if self.last_time is not None else 0
        if self.last_time is not None and dt <= 0:
            raise ValueError("Observation times must increase within a clip")
        if rope is None:
            self.__init__()
            return encode_observation(False, 0, 0, ())
        if body:
            self.held_x = body[0]
        height = body[1] - rope if body else None
        vy = (height-self.last_height)/dt if height is not None and self.last_height is not None and 0 < dt <= .25 else 0
        sign = 1 if self.held_x < 640 else -1
        tracks = []
        for kind, x, y, width, box_height in objects:
            if x < 145 and y < 255 or y > rope + 160:
                continue
            x, y = (x-self.held_x)*sign, y-rope
            vx_obj = vy_obj = 0.0
            matches = [(math.hypot(x-a, y-b), j, a, b) for j, (k, a, b) in enumerate(self.previous) if k == kind]
            if matches and 0 < dt <= .25:
                distance, j, a, b = min(matches)
                if distance < 170:
                    vx_obj = max(-1900, min(1900, (x-a)/dt))
                    vy_obj = max(-1400, min(1400, (y-b)/dt))
                    self.previous.pop(j)
            tracks.append((kind, x, y, vx_obj, vy_obj, width, box_height))
        self.previous = [track[:3] for track in tracks]
        self.last_time, self.last_height = time_seconds, height
        return encode_observation(body is not None, height or 0, vy, tracks)


def demonstration_features(rows, fps=30):
    """Encode one clip of (source_frame, rope_y, body_xywh, detections), centers in xywh."""
    encoder = PolicyObservation()
    for frame, rope, body, objects in rows:
        yield frame, encoder.read(frame / fps, rope, body, objects)
