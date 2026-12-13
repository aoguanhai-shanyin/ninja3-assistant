import unittest

import numpy as np

from tools.replay.rope_controls import controls_visible, hidden_controls


class HiddenControlsTests(unittest.TestCase):
    def test_blank_screen_and_flash_are_not_arrows(self):
        im = np.zeros((720, 1280, 3), np.uint8)
        self.assertFalse(controls_visible(im))
        im[601:652, 180:200] = 255
        self.assertTrue(controls_visible(im))
        im.fill(255)
        self.assertFalse(controls_visible(im))

    def test_loss_requires_active_slots_and_two_frames_without_controls(self):
        def measure(rows):
            return list(hidden_controls((i, i*.04, visible, {"clock": True, "slots": slots})
                                        for i, visible, slots in rows))
        first = (0, True, [380, 522])
        self.assertEqual(measure([first, (1, False, []), (2, False, []), (3, True, []),
                                  (4, False, []), (5, True, [380])]), [2, 3, 4])
        self.assertEqual(measure([first, (1, False, []), (3, False, []), (4, False, [])]), [])
        self.assertEqual(measure([(0, True, []), (1, False, []), (2, False, [])]), [])
        self.assertEqual(measure([first, (1, False, [380]), (2, False, [])]), [])
        with self.assertRaises(ValueError):
            measure([first, first])
