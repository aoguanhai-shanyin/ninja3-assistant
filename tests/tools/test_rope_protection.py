"""Recorded protection cues with synthetic HUD pixels and capture times."""
from types import SimpleNamespace
import unittest

import cv2
import numpy as np

from tools.replay.resolve_rope_contacts import protection_states
from tools.replay.rope_protection import Protection, ProtectionTracker, screen_signals


def signal(*slots, clock=True, ring=None, badge=False, gold=0, ice=0):
    return dict(slots=slots, clock=clock, ring=ring, badge=badge, gold=gold, ice=ice)


class ProtectionTests(unittest.TestCase):
    def test_corner_charge_is_separate_from_center_countdowns(self):
        frame = np.zeros((720, 1280, 3), np.uint8)
        frame[650:666, 407:411] = 255
        corner = screen_signals(frame)
        self.assertTrue(corner["badge"])
        self.assertEqual(corner["slots"], [])
        for x, y in [(380, 628), (522, 618), (634, 618), (900, 628)]:
            frame[y-12:y+12, x-6:x+6] = 255
            frame[y-9:y+9, x-3:x+3] = 0
        self.assertEqual(screen_signals(frame)["slots"], [380, 522, 634, 900])
        with self.assertRaises(ValueError):
            screen_signals(frame[::2, ::2])

    def test_stage_cues_from_a_720p_frame(self):
        frame = np.zeros((720, 1280, 3), np.uint8)
        for x in (620, 640, 655, 678):
            frame[18:40, x:x+7] = 255
        cv2.circle(frame, (378, 418), 55, (255, 255, 255), 6)
        frame[200:300, 460:560] = (0, 195, 255)
        frame[200:300, 660:760] = (255, 195, 0)
        cues = screen_signals(frame)
        self.assertTrue(cues["clock"])
        np.testing.assert_allclose(cues["ring"], (378, 418), atol=4)
        self.assertGreater(cues["gold"], 300)
        self.assertGreater(cues["ice"], 120)

    def test_weapon_guard_needs_consecutive_ack_and_expires_from_press(self):
        for slot in (380, 522):
            with self.subTest(slot=slot):
                observe = ProtectionTracker().observe
                observe(0, 380, signal())
                first = observe(.125, 380, signal(slot), [(.125, slot)])
                self.assertFalse(first.short_guard)
                self.assertEqual(first.pending, (slot,))
                observe(.16, 380, signal())
                self.assertFalse(observe(.20, 380, signal(slot)).short_guard)
                confirmed = observe(.24, 380, signal(slot))
                self.assertTrue(confirmed.short_guard)
                self.assertEqual(confirmed.pending, ())
                self.assertTrue(observe(.45, 380, signal()).short_guard)
                self.assertFalse(observe(.625, 380, signal()).short_guard)

    def test_existing_countdown_or_badge_cannot_confirm_a_press(self):
        for before in (signal(380), signal(badge=True)):
            with self.subTest(before=before):
                observe = ProtectionTracker().observe
                observe(0, 380, before)
                observe(.05, 380, before, [(.03, 380)])
                self.assertFalse(observe(.09, 380, before).short_guard)

    def test_new_charge_and_cooldown_are_distinct_observations(self):
        observe = ProtectionTracker().observe
        observe(0, 380, signal())
        observe(.04, 380, signal(380), [(.02, 380)])
        self.assertFalse(observe(.08, 380, signal(badge=True)).short_guard)
        ack = observe(.12, 380, signal(badge=True, ice=150))
        self.assertEqual(ack.effect, "beam")
        self.assertTrue(ack.short_guard)
        self.assertEqual(ack.cooldown, ())

    def test_no_ack_times_out_even_if_effect_color_is_visible(self):
        observe = ProtectionTracker().observe
        observe(0, 380, signal())
        waiting = observe(.1, 380, signal(ice=500), [(.05, 380)])
        self.assertEqual(waiting, Protection(pending=(380,)))
        for t in (.3, .5, .7, .9, 1.1):
            state = observe(t, 380, signal(ice=500))
        self.assertEqual(state, Protection())

    def test_other_confirmed_slots_never_grant_weapon_guard(self):
        for slot, effect in [(634, ""), (900, "gold")]:
            with self.subTest(slot=slot):
                observe = ProtectionTracker().observe
                observe(0, 380, signal())
                observe(.04, 380, signal(slot), [(.02, slot)])
                ack = observe(.08, 380, signal(slot, gold=500, ice=500))
                self.assertEqual(ack, Protection(cooldown=(slot,), effect=effect))

    def test_ring_needs_two_recent_visible_samples_near_the_player(self):
        observe = ProtectionTracker().observe
        ring = signal(ring=(380, 400))
        observe(0, 380, signal(clock=False, ring=(380, 400)))
        self.assertFalse(observe(.04, 380, ring).shield)
        self.assertTrue(observe(.08, 380, ring).shield)
        self.assertTrue(observe(.20, 380, signal()).shield)
        self.assertFalse(observe(.24, 380, signal()).shield)
        self.assertFalse(observe(.28, 480, ring).shield)
        self.assertFalse(observe(.32, 480, ring).shield)
        self.assertFalse(observe(.36, 380, ring).shield)

    def test_cut_in_requires_clock_loss_then_resumption(self):
        observe = ProtectionTracker().observe
        self.assertFalse(observe(0, 380, signal(clock=False)).casting)
        self.assertFalse(observe(.04, 380, signal(), [(.03, "ninjutsu")]).casting)
        hidden = observe(.08, 380, signal(clock=False), [(.05, 380)])
        self.assertEqual(hidden, Protection(casting=True))
        self.assertEqual(observe(.125, 380, signal(gold=400)).effect, "cut_in")
        observe(.375, 380, signal())
        self.assertEqual(observe(.625, 380, signal(gold=400)), Protection())

    def test_relay_or_capture_gap_clears_prior_life(self):
        for t, presses in [(.16, [(.15, "relay")]), (.40, [])]:
            with self.subTest(t=t):
                observe = ProtectionTracker().observe
                ring = signal(380, ring=(380, 400))
                observe(0, 380, signal())
                observe(.04, 380, ring, [(.03, 380)])
                before = observe(.08, 380, ring, [(.07, 522)])
                self.assertEqual(before, Protection(shield=True, short_guard=True,
                                                    pending=(522,), cooldown=(380,)))
                self.assertEqual(observe(t, 380, signal(ice=500), presses), Protection())

    def test_future_press_and_repeated_timestamp_are_rejected(self):
        observe = ProtectionTracker().observe
        with self.assertRaises(ValueError):
            observe(.1, 380, signal(), [(.11, 380)])
        observe(.1, 380, signal())
        with self.assertRaises(ValueError):
            observe(.1, 380, signal())


class ProtectionAlignmentTests(unittest.TestCase):
    def setUp(self):
        self.rec = SimpleNamespace(digest="run-a", times=np.array([.1, .22]))
        self.cues = [dict(idx=10, t=.1, px=380), dict(idx=13, t=.22, px=380)]
        self.evidence = dict(worker_sha256="run-a", presses=[(.12, 380)], rows=[
            (10, .1, signal()), (11, .14, signal(380)), (12, .18, signal(380)),
            (13, .22, signal(ice=500)),
        ])

    def test_omitted_camera_samples_still_confirm_cast_without_backdating(self):
        before, after = protection_states(self.rec, self.cues, self.evidence)
        self.assertEqual(before, Protection())
        self.assertEqual(after, Protection(short_guard=True, effect="beam"))

    def test_rejects_wrong_fight_time_order_and_incomplete_coverage(self):
        rows = self.evidence["rows"]
        for change in [dict(worker_sha256="run-b"), dict(presses=[(.2, 522), (.1, 380)]),
                       dict(rows=rows[:-1]), dict(rows=rows[:-1]+[(13, .23, signal())]),
                       dict(rows=[rows[0], rows[2], rows[1], rows[3]])]:
            with self.subTest(change=change), self.assertRaises(ValueError):
                protection_states(self.rec, self.cues, self.evidence | change)
        self.rec.times[1] += .001
        with self.assertRaises(ValueError):
            protection_states(self.rec, self.cues, self.evidence)
