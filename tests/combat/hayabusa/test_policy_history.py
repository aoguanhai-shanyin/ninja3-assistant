import unittest

import numpy as np

from ninja3_assistant.combat.hayabusa.policy_features import encode_observation
from ninja3_assistant.combat.hayabusa.policy_history import (
    CausalPolicyHistory,
    HISTORY_SIZE,
)


class PolicyHistoryTests(unittest.TestCase):
    def test_elapsed_time_selects_only_earlier_observations(self):
        history = CausalPolicyHistory()
        missing = encode_observation(False, 0, 0, ())
        high = encode_observation(True, -100, 330, ())
        low = encode_observation(True, 60, 0, ())
        history.read(8.00, high)
        history.read(8.25, low)
        encoded = history.read(8.50, missing)
        self.assertEqual(encoded.shape, (HISTORY_SIZE,))
        np.testing.assert_array_equal(encoded[:15], missing)
        np.testing.assert_array_equal(encoded[15:30], low)
        np.testing.assert_array_equal(encoded[30:45], high)
        np.testing.assert_allclose(encoded[-3:], [*low[1:3], 0.25 / 0.6])
        with self.assertRaises(ValueError):
            history.read(8.49, high)

    def test_pose_and_projectiles_expire_after_scene_gap(self):
        history = CausalPolicyHistory()
        hit = encode_observation(True, 52, -300, [(0, 0, 0, 1, 1, 100, 100)])
        missing = encode_observation(False, 0, 0, ())
        history.read(1, hit)
        encoded = history.read(2, missing)
        np.testing.assert_equal(encoded[:-3], np.tile(missing, 3))
        np.testing.assert_equal(encoded[-3:], [0, 0, 1])
