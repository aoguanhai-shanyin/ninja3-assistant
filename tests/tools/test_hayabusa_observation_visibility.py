import unittest

from ninja3_assistant.combat.hayabusa.policy_features import encode_observation
from ninja3_assistant.combat.hayabusa.policy_history import CausalPolicyHistory
from tools.replay.evaluate_hayabusa_observations import visibility


class HayabusaObservationVisibilityTests(unittest.TestCase):
    def test_previous_threat_does_not_count_as_visible_in_current_frame(self):
        encoder = CausalPolicyHistory()
        close = encode_observation(True, -50, 0, [(0, 0, -72, 0, 0, 20, 20)])
        empty = encode_observation(True, -50, 0, [])
        encoder.read(0, close)
        current = encoder.read(.25, empty)
        counts = visibility([(.25, 1, current, -50, False, True)], [.3], .15)
        self.assertEqual(counts['body'], 1)
        self.assertEqual(counts['threat'], 0)
        current = encoder.read(.32, close)
        counts = visibility([(.32, 1, current, -50, False, True)], [.4], .15)
        self.assertEqual(counts['both_close'], 1)
