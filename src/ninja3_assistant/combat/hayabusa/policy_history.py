"""Time-based history for the physical-key policy, shared by all observation sources."""

from collections import deque

import numpy as np

from ninja3_assistant.combat.hayabusa.policy_features import (
    FEATURE_VERSION,
    OBSERVATION_SIZE,
    encode_observation,
)


HISTORY_VERSION = "hayabusa-rope-history-v2"
HISTORY_SIZE = 3 * OBSERVATION_SIZE + 3
_MISSING = encode_observation(False, 0, 0, ())


def feature_version(size):
    return {OBSERVATION_SIZE: FEATURE_VERSION, HISTORY_SIZE: HISTORY_VERSION}[size]


class CausalPolicyHistory:
    """Current V1 observation, two causal snapshots and the last visible pose.

    Look backwards from timestamps, so the input works at different sampling rates.
    History never crosses a reset or extends beyond 600 ms. No button or outcome
    label enters the observation.
    """

    def __init__(self):
        self.frames = deque()

    def read(self, time_seconds, observation):
        if self.frames and time_seconds <= self.frames[-1][0]:
            raise ValueError(
                "Observation timestamps must increase within a game segment"
            )
        while self.frames and time_seconds - self.frames[0][0] > 0.600001:
            self.frames.popleft()
        self.frames.append((time_seconds, observation.copy()))
        output = np.empty(HISTORY_SIZE, dtype=np.float32)
        output[:OBSERVATION_SIZE] = observation
        for index, lag in enumerate((0.24, 0.48), 1):
            past = next(
                (x for t, x in reversed(self.frames) if time_seconds - t >= lag - 1e-6),
                _MISSING,
            )
            output[index * OBSERVATION_SIZE : (index + 1) * OBSERVATION_SIZE] = past
        pose = next(
            (
                (x[1], x[2], min(1.0, (time_seconds - t) / 0.6))
                for t, x in reversed(self.frames)
                if x[0]
            ),
            (0.0, 0.0, 1.0),
        )
        output[-3:] = pose
        return output


class HistoryReplay:
    """Apply exactly the live history transform to a V1 simulator episode."""

    def __init__(self, simulator):
        self.simulator = simulator

    def reset(self, *, seed=None, options=None):
        self.history = CausalPolicyHistory()
        obs, info = self.simulator.reset(seed=seed, options=options)
        return self.history.read(info["survival_seconds"], obs), info

    def step(self, action):
        obs, reward, terminated, truncated, info = self.simulator.step(action)
        return (
            self.history.read(info["survival_seconds"], obs),
            reward,
            terminated,
            truncated,
            info,
        )
