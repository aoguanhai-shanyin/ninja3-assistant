import unittest

import numpy as np

from ninja3_assistant.combat.hayabusa.policy_features import (
    ACTION_NAMES,
    demonstration_features,
    encode_observation,
)


class PolicyFeatureTests(unittest.TestCase):
    def test_crossing_enters_future_lane_without_changing_current_position(self):
        features = encode_observation(
            True, -80, 425, [("shuriken", 320, -72, -1000, 0, 20, 20)]
        )
        self.assertEqual(ACTION_NAMES, ("Wait", "Left", "Right"))
        self.assertEqual(features.shape, (15,))
        self.assertEqual(features.dtype, np.float32)
        np.testing.assert_allclose(features[:3], [1, -0.5, 0.5])
        self.assertGreater(features[4], 2)
        self.assertAlmostEqual(float(features[8]), 150 / 140, places=5)
        self.assertEqual(features[12], 0)

    def test_missing_player_and_horizontal_mirror_have_identical_semantics(self):
        def sequence(mirror):
            def x(value):
                return 1280 - value if mirror else value

            return [
                (1, 400, [x(380), 360, 60, 50], [["fire", x(760), 328, 40, 28]]),
                (3, 414, None, [["fire", x(708), 342, 40, 28]]),
            ]

        a = list(demonstration_features(sequence(False)))
        b = list(demonstration_features(sequence(True)))
        for (_, left), (_, right) in zip(a, b, strict=True):
            np.testing.assert_allclose(left, right)
        np.testing.assert_array_equal(a[-1][1][:3], [0, 0, 0])
