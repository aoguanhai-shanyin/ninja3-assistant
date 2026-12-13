import tempfile
import unittest
from pathlib import Path

import numpy as np

from ninja3_assistant.combat.hayabusa.replay_env import HayabusaReplayEnv, load_episodes


class ReplayEnvTests(unittest.TestCase):
    @staticmethod
    def write_clip(folder, name, sign=1, visible=True):
        times = np.arange(51) * .04
        x = 360 if sign == 1 else 920
        boxes = [(2, x + sign * (300 - 750 * t), -50, 16, 16) for t in times]
        np.savez(Path(folder) / f"{name}.npz", run=name, times=times,
                 centers=np.tile((x, -50), (len(times), 1)), visible=np.full(len(times), visible),
                 counts=np.ones(len(times), np.int16), boxes=np.asarray(boxes))

    def test_physical_action_changes_outcome_in_the_same_recorded_projectiles(self):
        with tempfile.TemporaryDirectory() as folder:
            self.write_clip(folder, "left")
            self.write_clip(folder, "right", -1)
            episodes = load_episodes(folder)
            np.testing.assert_allclose(episodes[0].observations, episodes[1].observations)
            env = HayabusaReplayEnv(episodes, seed=4)
            results = []
            for action in (0, 2):
                obs, _ = env.reset(options={"episode_index": 0})
                self.assertEqual(obs.shape, (15,))
                obs, _, _, _, info = env.step(action)
                self.assertEqual(info["accepted"], action == 2)
                while True:
                    obs, _, terminated, truncated, info = env.step(0)
                    if terminated or truncated:
                        break
                self.assertTrue(truncated)
                self.assertAlmostEqual(info["survival_seconds"], 2.)
                results.append(info["hits"])
                with self.assertRaises(RuntimeError):
                    env.step(0)
            self.assertEqual(results, [1, 0])

    def test_unknown_body_hides_geometry_and_cannot_disable_collisions(self):
        with tempfile.TemporaryDirectory() as folder:
            self.write_clip(folder, "hidden", visible=False)
            env = HayabusaReplayEnv(load_episodes(folder))
            obs, _ = env.reset(options={"start_index": 4})
            np.testing.assert_equal(obs[:3], (0, 0, 0))
            while True:
                _, _, terminated, truncated, info = env.step(0)
                if terminated or truncated:
                    break
            self.assertEqual(info["hits"], 1)
            self.assertAlmostEqual(info["survival_seconds"], 1.84)

    def test_sparse_sdk_samples_each_offer_one_action(self):
        with tempfile.TemporaryDirectory() as folder:
            self.write_clip(folder, "sdk")
            episodes = load_episodes(folder)
            episodes[0].times[:] *= 3
            env = HayabusaReplayEnv(episodes)
            env.reset()
            self.assertAlmostEqual(env.step(0)[4]["survival_seconds"], .12)

    def test_delayed_jump_starts_at_down_in_the_following_decision(self):
        with tempfile.TemporaryDirectory() as folder:
            self.write_clip(folder, "delayed")
            episode = load_episodes(folder)[0]
            episode.centers[0, 1] = -130
            env = HayabusaReplayEnv([episode], press_delays=[.13])
            env.reset()
            self.assertFalse(env.step(2)[4]["accepted"])
            self.assertAlmostEqual(env.height, -130 + 1500 * .08**2)
            self.assertTrue(env.step(0)[4]["accepted"])
            height_at_down = -130 + 1500 * .13**2
            self.assertAlmostEqual(env.height, height_at_down)
            self.assertAlmostEqual(env.velocity, (height_at_down - (-130 + 1500 * .12**2)) / .04)
            env.step(0)
            self.assertAlmostEqual(env.height, height_at_down - 49 * (.11 - .065) / (.15 - .065))

    def test_reset_discards_a_pending_key(self):
        with tempfile.TemporaryDirectory() as folder:
            self.write_clip(folder, "delayed")
            env = HayabusaReplayEnv(load_episodes(folder), press_delays=[.15])
            for start in (0, 49):
                env.reset(options={"start_index": start})
                _, _, _, truncated, info = env.step(2)
                self.assertFalse(info["accepted"])
                self.assertEqual(truncated, start == 49)
                env.reset(options={"start_index": 0})
                for _ in range(4):
                    self.assertFalse(env.step(0)[4]["accepted"])
                self.assertEqual(env.height, -50)
