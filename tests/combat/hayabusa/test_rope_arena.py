import json
from pathlib import Path
import tempfile
import unittest

import numpy as np

from ninja3_assistant.combat.hayabusa.rope_arena import Clip, RopeArena
from ninja3_assistant.combat.hayabusa.rope_reference import Recording, ReferenceArena
from tools.replay.audit_rope_arena import matched_events, reproduce
from tools.replay.calibrate_rope_arena import compare, evaluate, pair_events
from tools.replay.rope_approach import ApproachReplay, fire_fronts, projected_rows
from tools.replay.rope_arena import Viewer
from tools.replay.rope_camera import CameraReplay, field_cues, hidden_cast_frames
from tools.replay.verify_rope_contacts import ContactReplay, distinct_crossing
from tools.replay.verify_rope_damage import check_intervals, fire_rows, predict


class ArenaTests(unittest.TestCase):
    def test_fixed_waves_and_latency_streams_survive_action_changes(self):
        a, b = RopeArena(), RopeArena()
        a.reset(seed=50)
        b.reset(seed=50)
        for _ in range(25):
            a.step(0)
            b.step(2)
            self.assertEqual(a.objects, b.objects)
        self.assertNotEqual(a.height, b.height)
        first, _ = a.reset(seed=50)
        replay, _ = b.reset(seed=50)
        np.testing.assert_array_equal(first, replay)
        self.assertEqual(a.objects, b.objects)

    def test_invisible_player_still_collides_relay_does_not_reset_time(self):
        obstacle = ((1, 0, -50, 15, 15),)
        clip = Clip("test", (0., .12), (obstacle, obstacle), (False, False))
        arena = RopeArena([clip])
        obs, _ = arena.reset(seed=1)
        self.assertEqual(obs[0], 0)
        while arena.hits < 3:
            arena.step(0)
        self.assertFalse(arena.done)
        self.assertGreater(arena.elapsed, .9)
        while not arena.done:
            _, _, terminal, truncated, info = arena.step(0)
        self.assertTrue(terminal)
        self.assertFalse(truncated or info["time_limit_reached"])
        self.assertEqual(arena.hits, 6)
        with self.assertRaises(RuntimeError):
            arena.step(2)

    def test_synthetic_clock_counts_exactly_5000_decisions(self):
        empty = Clip("clock fixture", (0., .1), ((), ()), (True, True))
        arena = RopeArena([empty])
        arena.reset(seed=185)
        for _ in range(4999):
            arena.step(0)
        self.assertFalse(arena.done)
        _, _, terminal, truncated, info = arena.step(0)
        self.assertEqual(arena.elapsed, 600.)
        self.assertTrue(truncated and info["time_limit_reached"])
        self.assertFalse(terminal)
        self.assertNotIn("success", info)
        self.assertNotIn("survival_seconds", info)

    def test_control_changes_contacts_on_identical_geometry(self):
        objects = ((), ((2, 0, -50, 24, 24),), ())
        clip = Clip("test", (0., .36, .5), objects, (True,)*3)
        hits = []
        for action in (0, 2):
            arena = RopeArena([clip])
            arena.reset(seed=20)
            arena.step(action)
            for _ in range(3):
                arena.step(0)
            hits.append(arena.hits)
        self.assertEqual(hits, [1, 0])

    def test_reversal_before_finishing_the_first_crossing(self):
        arena = RopeArena()
        arena.reset(seed=185)
        self.assertTrue(arena.step(1)[4]["accepted"])
        self.assertTrue(arena.step(2)[4]["accepted"])
        arena.step(0)
        self.assertFalse(arena.below)
        self.assertAlmostEqual(arena.height, -50.)


class ReferenceTests(unittest.TestCase):
    def recording(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        path = Path(directory.name)/"fixture.npz"
        np.savez(path, run="test/eval/round-001", worker_sha256="a", times=[1., 1.12, 1.24, 7., 7.2],
                 starts=[0, 3, 5], actions=[2, 1, 0, 0, 0], downs=[1.05, 1.27, np.nan, np.nan, np.nan],
                 body_y=[-50., -50., -132., np.nan, 52.], direct=[True, True, True, False, True],
                 below=[False, False, False, True, True], counts=[0, 0, 0, 0, 1],
                 boxes=[[2, 0., 52., 20., 20.]], hit_times=[1.1, 1.11, 4., 7.2])
        return Recording(path)

    def test_ground_truth_is_excluded_and_segments_truncate(self):
        rec = self.recording()
        arena = ReferenceArena(rec)
        arena.reset()
        arena.step("original")
        self.assertLess(arena.height, -50.)
        arena.step("original")
        self.assertEqual(arena.index, 2)
        obs, _, _, _, _ = arena.step("original")
        self.assertEqual(arena.height, 52.)
        self.assertFalse(arena.pending)
        self.assertEqual(obs[0], 0)
        self.assertEqual(obs[-1], 1.)
        _, _, terminal, truncated, info = arena.step("original")
        self.assertTrue(truncated)
        self.assertFalse(terminal)
        self.assertNotIn("survival_seconds", info)
        self.assertAlmostEqual(info["captured_seconds"], .44)
        self.assertAlmostEqual(arena.elapsed, .44)
        self.assertEqual(arena.flash_count, 3)
        self.assertEqual(matched_events(rec, [1.15, 4.01]), 1)

    def test_original_does_not_correct_motion_using_later_detections(self):
        a, b = self.recording(), self.recording()
        b.body[1:3] += 150.
        b.flashes = np.array([])
        x, y = ReferenceArena(a), ReferenceArena(b)
        x.reset()
        y.reset()
        for _ in range(4):
            np.testing.assert_array_equal(x.step("original")[0], y.step("original")[0])
        self.assertEqual(x.poses, y.poses)
        self.assertEqual(x.contacts, y.contacts)

    def test_sweep_handles_crossing_between_samples_without_hit_labels(self):
        rec = self.recording()
        rec.frames[0] = [[2, 100., -50., 74., 60.]]
        self.assertEqual(compare(rec, "wait", False)["segments"][0]["contacts"], [])
        crossed = compare(rec, "wait", True)["segments"][0]["contacts"]
        self.assertEqual(crossed, [1.12])
        rec.flashes = np.array([])
        rec.body[1:3] = 180.
        self.assertEqual(compare(rec, "wait", True)["segments"][0]["contacts"], crossed)
        rec.frames[0][0][2] = 60.
        self.assertEqual(compare(rec, "wait", True)["segments"][0]["contacts"], [])

    def test_calibration_pairs_once_with_minimum_error_and_reports_unobserved_gaps(self):
        self.assertEqual(pair_events([1., 1.11], [1.1]), [(1.11, 1.1)])
        self.assertEqual(pair_events([1., 1.18], [1.14, 1.3]), [(1., 1.14), (1.18, 1.3)])
        rec = self.recording()
        report = evaluate(rec.path.parent)
        self.assertEqual(report["all_cues"], 4)
        self.assertEqual(report["uncovered_cues"], 1)
        self.assertEqual(report["summary"]["point_original"]["missed_cues"], 2)
        (rec.path.parent/"repeat.npz").write_bytes(rec.path.read_bytes())
        with self.assertRaisesRegex(ValueError, "Repeated fight"):
            evaluate(rec.path.parent)

    def test_health_measurements_cannot_cross_a_gap_or_share_a_contact(self):
        rec = self.recording()
        result = check_intervals(rec, [(1.09, 1.12), (1.13, 1.16), (1.24, 7.)], [1.12, 7.1])
        self.assertEqual(result["matched"], 1)
        self.assertFalse(result["checks"][2]["covered"])
        self.assertEqual(result["unverified"], [7.1])
        pairs = check_intervals(rec, [(1.08, 1.09), (1.19, 1.2)], [1., 1.12])
        self.assertEqual([c["contact"] for c in pairs["checks"]], [1., 1.12])

    def test_fire_rows_exclude_the_player_column_and_colorless_trails(self):
        frame = np.zeros((130, 320, 3), dtype=np.uint8)
        frame[75:80, 90:111] = (0, 165, 240)
        frame[80:85, 115:148] = 255
        self.assertEqual(fire_rows(frame, 400., 440.), [])
        frame[80:85, 120:130] = (80, 190, 230)
        self.assertEqual(fire_rows(frame, 400., 440.), [-50])

    def test_damage_candidate_does_not_read_later_pose_or_flash_labels(self):
        rec = self.recording()
        bands = [[-50], [], [], [], []]
        self.assertEqual(predict(rec, bands, "original"), [])
        rec.frames[0] = [[0, 160., -50., 120., 70.]]
        self.assertEqual(predict(rec, bands, "original"), [1.12])
        self.assertEqual(predict(rec, bands, "original", {1.12}), [])
        rec.body[1:3] = 120.
        rec.flashes = np.array([])
        self.assertEqual(predict(rec, bands, "original"), [1.12])
        with self.assertRaises(ValueError):
            predict(rec, bands[:-1], 0)

    def test_stalled_crossing_uses_previous_approach_once_on_resume(self):
        rec = self.recording()
        rec.times = np.arange(5)*.05
        rec.spans = [(0, 4)]
        rec.frames = [[[2, 150., 50., 80., 50.]]] + [[[2, 110., 30., 80., 50.]]]*3 + [[]]
        rows = [[] for _ in rec.times]
        self.assertEqual(predict(rec, rows, 0), [.2])
        self.assertEqual(predict(rec, rows, 0, {.2}), [])
        rec.body[0] = 52.
        self.assertEqual(predict(rec, rows, 0), [])
        rec.body[0] = -50.
        rec.times *= 2
        self.assertEqual(predict(rec, rows, 0), [])
        rec.times /= 2
        rec.frames[0][0][1] = 90.
        self.assertEqual(predict(rec, rows, 0), [])

    def test_fire_front_direction_and_player_column(self):
        frame = np.zeros((130, 320, 3), dtype=np.uint8)
        frame[80:85, 90:111] = (20, 200, 255)
        self.assertEqual(fire_fronts(frame, 400., 440.), [])
        frame[80:85, 125:150] = (20, 200, 255)
        self.assertEqual(fire_fronts(frame, 400., 440.), [(100, -50.)])
        self.assertEqual(fire_fronts(frame, 696., 440.), [(100, -50.), (256, -50.)])

    def test_project_from_prior_frames_and_do_not_cross_gaps(self):
        rec = self.recording()
        rec.frames = [[] for _ in rec.times]
        empty = [[] for _ in rec.times]
        # Wait on the rope. The trail vanishes before the predicted crossing.
        fronts = [[(230., -50.)], [(90., -50.)], [], [], []]
        arena = ApproachReplay(rec, empty, fronts)
        arena.reset()
        arena.step(0)
        self.assertEqual(arena.contacts, [])
        arena.step(0)
        self.assertEqual(arena.contacts, [1.24])
        self.assertEqual(projected_rows(rec, [fronts[1], fronts[0], [], [], []]), empty)
        self.assertEqual(projected_rows(rec, [[], *fronts[:2], [], []]), empty)
        self.assertEqual(projected_rows(rec, [fronts[0], [(48., -50.)], [], [], []]), empty)
        rec.times[:3] = [0., .04, .28]
        self.assertEqual(projected_rows(rec, [[(160., -50.)], [(100., -50.)], [], [], []]), empty)

    def test_wait_control_uses_same_samples_without_recorded_presses(self):
        rec = self.recording()
        original = reproduce(rec, "original", 185)
        wait = reproduce(rec, 0, 185)
        self.assertEqual(wait["measured_poses"], original["measured_poses"])
        self.assertEqual(wait["covered_flashes"], original["covered_flashes"])
        self.assertEqual(wait["actions"], [3, 0, 0])
        self.assertEqual(wait["matches"], 1)
        self.assertEqual(wait["absolute_error_px"], 82.)
        self.assertNotEqual(wait["absolute_error_px"], original["absolute_error_px"])

    def test_projection_skips_identical_renders_and_discards_broken_tracks(self):
        rec = self.recording()
        rec.times = np.arange(8)*.04
        rec.spans = [(0, 7)]
        fronts = [[(140., -50.)], [(88., -50.)], [], [], [(48., -50.)], [], [], []]
        still = [False, False, True, True, False, True, True, False]
        arrivals = projected_rows(rec, fronts, still)
        self.assertEqual([i for i, row in enumerate(arrivals) if row], [7])
        self.assertAlmostEqual(arrivals[7][0][1], 88/52-1)
        rec.times[4:] += .15
        self.assertFalse(any(projected_rows(rec, fronts, still)))
        rec.times = np.arange(8)*.04
        fronts[1], fronts[2] = [], fronts[1]
        self.assertFalse(any(projected_rows(rec, fronts)))

    def test_beam_expanding_outward_is_not_an_approaching_attack(self):
        rec = self.recording()
        blank = [[] for _ in rec.times]
        rec.frames = [[[4, 300., -50., 500., 90.]], [[4, 270., -50., 660., 90.]], [], [], []]
        self.assertFalse(ApproachReplay(rec, blank, blank).recording.frames[1])
        rec.frames[1][0][1] = 150.
        self.assertTrue(ApproachReplay(rec, blank, blank).recording.frames[1])

    def test_rapid_airborne_presses_hold_then_fall_and_never_survive_reset(self):
        rec = self.recording()
        rec.times = np.arange(5)*.04
        rec.spans = [(0, 4)]
        empty = [[] for _ in rec.times]
        cues = [dict(px=400, rope=440, rows=[], upper=None, repeated=False)]*5
        clock = {t: (0., 600) for t in rec.times}
        replay = CameraReplay(rec, empty, empty, clock, cues)
        replay.reset()
        for t in (0., .12, .37, .48):
            replay.height = replay._advance(t)
            replay._press(2, t)
        self.assertEqual(replay.motion, "glide")
        self.assertEqual(replay._advance(1.5), -380.)
        self.assertGreater(replay._advance(1.9), -380.)
        self.assertEqual(replay._advance(2.3), -50.)
        replay.reset()
        self.assertEqual(replay.rises, [])
        replay._press(2, 0.)
        self.assertEqual(replay.motion, "jump")

    def test_skill_receipt_alone_grants_no_hidden_interval(self):
        samples = [(0, 0., False), (1, .2, True), (2, .3, False), (3, 1., False),
                   (4, 1.5, True), (5, 1.6, False), (6, 2., True), (7, 2.9, False)]
        self.assertEqual(list(hidden_cast_frames(samples, [.1, 2.])), [2, 3])
        self.assertEqual(list(hidden_cast_frames(samples, [])), [])

    def test_high_front_crossing_waits_for_new_render_and_does_not_read_future_pose(self):
        rec = self.recording()
        rec.times = np.arange(5)*.04
        rec.spans = [(0, 4)]
        rec.frames = [[] for _ in rec.times]
        rec.body[0] = -380.
        blank = np.zeros((130, 320, 3), dtype=np.uint8)
        far, near = blank.copy(), blank.copy()
        far[6:11, 180:210] = (60, 195, 255)
        near[6:11, 192:240] = (60, 195, 255)
        strips = [far, near, near, blank, blank]
        cues = [field_cues(s, 1000., 440., strips[i-1] if i else None) for i, s in enumerate(strips)]
        self.assertEqual([q["upper"] for q in cues], [164, 48, 48, None, None])
        changed = near.copy()
        changed[40, 250] = 255
        self.assertTrue(field_cues(changed, 1000., 440., near)["repeated"])
        self.assertIsNone(field_cues(near, 100., 440.)["upper"])
        empty = [[] for _ in rec.times]
        clock = {t: (0., 600) for t in rec.times}
        arena = CameraReplay(rec, empty, empty, clock, cues)
        arena.reset()
        rec.body[1:] = 52.
        while not arena.done:
            arena.step(0)
        self.assertEqual(arena.contacts, [.12])
        rec.spans = [(0, 2), (3, 4)]
        self.assertFalse(CameraReplay(rec, empty, empty, clock, cues).upper)

    def test_multijump_uses_hud_ticks_without_advancing_input_clock(self):
        rec = self.recording()
        rec.times = np.arange(5)*.2
        rec.spans = [(0, 4)]
        rec.frames = [[] for _ in rec.times]
        empty = [[] for _ in rec.times]
        cues = [dict(px=400, rope=440, rows=[], upper=None, repeated=False)]*5
        clock = {t: (0., 600) for t in rec.times}
        arena = CameraReplay(rec, empty, empty, clock, cues)
        arena.reset()
        arena.motion, arena.origin = "jump", -315.
        while not arena.done:
            arena.step(0)
        self.assertAlmostEqual(arena.elapsed, .8)
        self.assertAlmostEqual(arena.height, -380.)
        rec.times = np.array([0., .19, .2, .4, .55])
        clock = {t: (0. if t in (0., .2, .55) else t, 600) for t in rec.times}
        arena = CameraReplay(rec, empty, empty, clock, cues)
        arena.reset()
        arena.motion, arena.origin = "jump", -185.
        ages = []
        while not arena.done:
            arena.step(0)
            ages.append(arena._jump_age(arena.elapsed))
        self.assertEqual(ages, sorted(ages))
        self.assertAlmostEqual(ages[1], .1)

    def test_separate_approach_inside_debounce_and_no_cross_segment_history(self):
        rec = self.recording()
        rec.times = np.arange(10)*.04
        rec.spans = [(0, 9)]
        rec.frames = [[[2, x, -50., 80., 60.]] for x in [180, 140, 100, 60, 100, 180, 140, 100, 60, 20]]
        rec.body = np.full(10, -50.)
        empty = [[] for _ in rec.times]
        cues = [dict(px=400, rope=440, rows=[], upper=None, repeated=False)]*10
        clock = {t: (0., 600) for t in rec.times}
        replay = ContactReplay(rec, empty, empty, clock, cues)
        replay.reset()
        while not replay.done:
            replay.step(0)
        np.testing.assert_allclose(replay.contacts, [.16, .36])
        stalled = {t: (max(0., t-.16), 600) for t in rec.times}
        replay = ContactReplay(rec, empty, empty, stalled, cues)
        replay.reset()
        while not replay.done:
            replay.step(0)
        np.testing.assert_allclose(replay.contacts, [.16])
        self.assertFalse(distinct_crossing(rec, 7, 8, .16, -50., -50.))
        self.assertFalse(distinct_crossing(rec, 0, 8, .24, -50., -50.))
        rec.frames[6:9] = [rec.frames[8]]*3
        self.assertFalse(distinct_crossing(rec, 0, 8, .16, -50., -50.))
        rec.frames[4:] = [[] for _ in rec.frames[4:]]
        fronts = [[] for _ in rec.times]
        fronts[5:9] = [[(200., -50.)], [(125., -50.)], [(105., -50.)], [(48., -50.)]]
        replay = ContactReplay(rec, empty, fronts, clock, cues)
        replay.reset()
        while not replay.done:
            replay.step(0)
        np.testing.assert_allclose(replay.contacts, [.16, .32])
        fronts[7] = fronts[8]
        replay = ContactReplay(rec, empty, fronts, clock, cues)
        replay.reset()
        while not replay.done:
            replay.step(0)
        np.testing.assert_allclose(replay.contacts, [.16])

    def test_viewer_separates_reference_and_practice(self):
        viewer = Viewer([self.recording()], (), None)
        start = viewer.request("/reset", {"seed": 185, "source": "auto"})
        event = viewer.request("/step", dict(id=start["id"], action="original", steps=1, until_event=True))
        self.assertEqual(event["sample"], 2)
        self.assertTrue(json.loads(json.dumps(event, allow_nan=False))["flash"])
        end = viewer.request("/step", dict(id=start["id"], action="original", steps=10))
        self.assertTrue(end["done"] and end["flash"])
        self.assertFalse(end["time_limit_reached"])
        self.assertAlmostEqual(end["longest"], .24)
        self.assertNotIn("success", end)
        self.assertEqual(end["flashes"], 3)
        self.assertIsNone(end["lives"])
        practice = viewer.request("/reset", dict(seed=185, source="procedural"))
        with self.assertRaises(ValueError):
            viewer.request("/step", dict(id=practice["id"], action="original", steps=1))
