import base64
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

import cv2
import numpy as np

from tools.datasets.prepare_rope_reference import clips, geometry, hit_times, playfield_rope, sources, worker_events


def step(t, generation=1, dt=.1):
    return dict(t=t, generation=generation, progress_known=True, game_seconds=dt, life_lost=False,
                after_confirmed_end=False, sequence=int(10*t), action=0, delivered=True, down_s=None)


def screen(x=380, confidence=.8):
    player = None if x is None else dict(left=x-10, right=x+10, top=330, bottom=370, confidence=confidence)
    attacks = [dict(kind="fire", body=dict(left=cx-10, right=cx+10, top=cy-6, bottom=cy+6))
               for cx, cy in [(100, 120), (700, 400), (700, 600)]]
    return dict(ropeHeight=400, player=player, dodgeControls={"rightUp": False}, attacks=attacks)


class RopeReferenceTests(unittest.TestCase):
    def test_rope_recovery_needs_a_horizontal_dark_line_in_this_frame(self):
        image = np.full((130, 320), 100, dtype=np.uint8)

        def detect():
            return playfield_rope(base64.b64encode(cv2.imencode(".jpg", image)[1]))

        image[80, :45] = 10  # HUD edge alone must not fill a gap.
        self.assertIsNone(detect())
        image[80, 49:270] = 10
        self.assertEqual(detect(), 382)
        image[75:87, :] = 10
        self.assertIsNone(detect())

    def test_weak_player_effect_keeps_independent_or_supported_detections(self):
        scene = screen()
        center = dict(kind="shuriken", body=dict(left=340, right=420, top=320, bottom=380, confidence=.32))
        scene["attacks"] = [center]
        self.assertEqual(list(geometry(scene, 380)), [])
        scene["attacks"].append(dict(kind="shuriken", body=dict(left=640, right=720, top=320, bottom=380)))
        self.assertEqual(len(list(geometry(scene, 380))), 2)
        scene["attacks"].pop()
        center["body"]["confidence"] = .8
        self.assertEqual(len(list(geometry(scene, 380))), 1)
        center["body"]["confidence"] = .32
        scene["player"] = None
        self.assertEqual(len(list(geometry(scene, 380))), 1)

    def test_split_by_run_not_basename(self):
        pairs = list(sources())
        self.assertEqual(len({run for _, run in pairs}), 16)
        self.assertEqual([sum(s == split for s, _ in pairs) for split in ("train", "dev", "test")], [6, 3, 7])

    def test_requires_a_known_side_and_mirrors_only_after_the_cut(self):
        steps = [step(i/10) for i in range(8)]
        screens = [screen(None), screen(), screen(None), screen(950, .5), screen(None),
                   screen(None), screen(350), screen()]
        segments = list(clips(steps, screens, relay=5))
        self.assertEqual([[r[0] for r in part] for part in segments], [[1, 2], [3, 4], [6, 7]])
        self.assertTrue(segments[0][0][2])
        self.assertTrue(np.isnan(segments[0][1][1]))
        self.assertFalse(segments[1][0][2])
        self.assertEqual(segments[1][0][1], -50)
        self.assertEqual(segments[0][1][-1], [(0, 320, 0, 20, 12)])
        self.assertEqual(segments[1][1][-1], [(0, 250, 0, 20, 12)])

    def test_stops_and_gaps_do_not_create_advancing_intervals(self):
        steps = [step(t/10, generation=1 if t < 11 else 2) for t in (0, 1, 2, 3, 6, 7, 8, 9, 10, 11, 12, 13)]
        steps[1]["game_seconds"] = 0
        steps[5]["progress_known"] = False
        screens = [screen() for _ in steps]
        screens[8]["ropeHeight"] = None
        screens[9] = screen(None)
        segments = list(clips(steps, screens, relay=100))
        self.assertEqual([[r[0] for r in part] for part in segments], [[0, 1], [2, 3], [4, 5], [6, 7], [10, 11]])

    def test_flash_after_last_decision_is_retained_and_life_change_resets_dedup(self):
        steps = [step(i/10) for i in range(4)]
        hits = [(.01, 380, 420), (.11, 384, 420), (.215, 380, 420), (.25, 400, 420), (.7, 400, 420)]
        np.testing.assert_allclose(hit_times(steps, hits, relay=2), [.01, .215, .25, .7])

    def test_receipt_requires_actual_down_time_matching_logged_action(self):
        with TemporaryDirectory() as folder:
            path = Path(folder)/"worker.jsonl"
            frame = dict(generation=1, sequence=10, capturedAt=1000)
            observation = dict(event="hayabusa_observation", value=dict(frequency=1000, screen=dict(frame=frame)))
            action = dict(event="hayabusa_action", value=dict(generation=1, sequence=10, frequency=1000,
                                                              startedQpc=1040, action=1, delivered=True))
            path.write_text(json.dumps(observation)+"\n"+json.dumps(action), encoding="utf8")
            move = dict(step(1), action=1, down_s=1.04)
            self.assertEqual(worker_events(path, [move])[0][0]["frame"], frame)
            with self.assertRaisesRegex(ValueError, "receipt mismatch"):
                worker_events(path, [dict(move, down_s=1.0)])
