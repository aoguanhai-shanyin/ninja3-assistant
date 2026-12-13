import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

import numpy as np

from ninja3_assistant.combat.hayabusa.policy_features import (
    FEATURE_VERSION, OBSERVATION_SIZE, PolicyObservation, demonstration_features,
)
from ninja3_assistant.combat.hayabusa.policy_history import CausalPolicyHistory, HISTORY_SIZE
from tools.diagnostics.hayabusa_rollout import LiveObservation, Policy, experiment_stop_file, finish_steps, run_episode
from tools.models.update_hayabusa_policy import gae


class HayabusaRolloutTests(unittest.TestCase):
    def test_frozen_sampling_is_reproducible_and_keeps_the_action_log_probability(self):
        def sample(rule, seed):
            policy = Policy.__new__(Policy)
            policy.mode, policy.action_rule = 'eval', rule
            policy.rng = np.random.default_rng(seed)
            policy.logits = lambda _: np.log([.5, .3, .2])
            return [policy.act(None) for _ in range(30)]
        samples = sample('sample', 188)
        self.assertEqual(samples, sample('sample', 188))
        self.assertNotEqual(samples, sample('sample', 189))
        self.assertEqual({a for a, _ in samples}, {0, 1, 2})
        self.assertEqual({a for a, _ in sample('greedy', 188)}, {0})
        for a, logp in samples:
            self.assertAlmostEqual(logp, np.log([.5, .3, .2][a]))

    def test_shaped_reward_debounces_same_spot_hit_and_preserves_raw_events(self):
        steps = [dict(t=i/10, seconds_left=600-i/10, generation=1) for i in range(11)]
        hits = [(.1,376,356), (.417,375,357), (.43,405,357), (.6,405,357), (.95,405,357)]
        finish_steps(steps, hits, None, True, 'shaped', relay_end=6)
        self.assertEqual(sum(s['hits'] for s in steps), 5)
        self.assertEqual(sum(s['reward_hits'] for s in steps), 4)
        self.assertAlmostEqual(sum(s['reward'] or 0 for s in steps), 1.-4.)
        finish_steps(steps, None, None, True, 'survival')
        self.assertAlmostEqual(sum(s['reward'] or 0 for s in steps), 1.)

    def test_v2_builds_history_from_live_v1_observations_and_resets_on_new_generation(self):
        first = {'frame': {'generation': 2}, 'ropeHeight': 413, 'attacks': [],
                 'player': {'left': 320, 'top': 300, 'right': 390, 'bottom': 371}}
        missing = dict(first, player=None)
        v1, v2 = LiveObservation(OBSERVATION_SIZE), LiveObservation(HISTORY_SIZE)
        reference = CausalPolicyHistory()
        for t, screen in [(3, first), (3.2, missing), (3.5, first)]:
            np.testing.assert_array_equal(v2.read(screen, t), reference.read(t, v1.read(screen, t)))
        fresh = dict(missing, frame={'generation': 3})
        np.testing.assert_array_equal(v2.read(fresh, 3.55), LiveObservation(HISTORY_SIZE).read(fresh, 3.55))

    def test_old_scheduler_finds_only_its_own_episode_boundary_stop(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            episode = root / 'gen-002' / 'eval' / 'round-003-retry-2'
            self.assertIsNone(experiment_stop_file(episode))
            (root / 'config.json').write_text('{}')
            self.assertEqual(experiment_stop_file(episode), root / 'pause-after-round')
            self.assertEqual(experiment_stop_file(root / 'gen-001' / 'collect' / 'round-001'),
                             root / 'pause-after-round')
            self.assertIsNone(experiment_stop_file(root / 'gen-002' / 'standalone' / 'round-003'))
            self.assertIsNone(experiment_stop_file(root / 'round-003'))

    def test_gae_stops_at_rejected_actions_and_bootstraps_the_last_observed_state(self):
        steps = [dict(delivered=ok, t=i/10, generation=1, terminated=False, truncated=False, reward=i+1)
                 for i, ok in enumerate((True, False, True, True, True))]
        steps[-1]['truncated'] = True
        values = np.asarray([1, 2, 3, 4, 5], np.float32)
        valid, adv = gae(steps, values, .5, 1)
        self.assertEqual(valid.tolist(), [True, False, True, True, False])
        np.testing.assert_allclose(adv, [1., 0, 3.25, 2.5, 0])
        steps[-1].update(terminated=True, truncated=False)
        valid, adv = gae(steps, values, .5, 1)
        self.assertTrue(valid[-1])
        self.assertEqual(adv[-1], 0)
        steps[-1]['generation'] = 2
        valid, adv = gae(steps, values, .5, 1)
        self.assertFalse(valid[-2])
        self.assertEqual(adv[-3], 2.)

    def test_online_observations_match_demonstrations_and_reset_on_scene_loss(self):
        rows = [(10, 440, (360, 400, 60, 80), [('fire', 600, 398, 50, 34)]),
                (13, 440, (370, 350, 60, 80), [('fire', 560, 395, 50, 34)]),
                (16, 440, None, [('fire', 510, 389, 50, 34)])]
        online = PolicyObservation()
        for row, (_, expected) in zip(rows, demonstration_features(rows)):
            np.testing.assert_array_equal(online.read(row[0] / 30, *row[1:]), expected)
        self.assertEqual(online.read(1, None, None, [])[0], 0)
        np.testing.assert_array_equal(online.read(1.1, *rows[0][1:]),
                                      PolicyObservation().read(1.1, *rows[0][1:]))

    def test_reward_uses_proven_clock_progress_and_labels_early_stop(self):
        steps = [dict(t=t, seconds_left=left, hits=0, game_seconds=0.) for t, left in
                 [(1, 570.), (1.5, None), (2, 569.2), (3, 569.2), (35, 547.0)]]
        finish_steps(steps, [(1.7, None, None)], 'timeout', False)
        self.assertAlmostEqual(sum(s['game_seconds'] for s in steps), .8)
        self.assertAlmostEqual(steps[1]['reward'], -.6)
        self.assertTrue(steps[-1]['truncated'])
        self.assertFalse(steps[-1]['terminated'])
        self.assertEqual(steps[2]['reward'], 0)
        self.assertIsNone(steps[3]['reward'])
        self.assertFalse(steps[3]['progress_known'])
        finish_steps(steps, [], 'timeout', False, 'survival')
        self.assertAlmostEqual(steps[1]['reward'], .4)
        self.assertIsNone(steps[-1]['reward'])

    def test_failed_battle_ends_value_before_frozen_hud_inputs(self):
        steps = [dict(t=i/4, generation=1, seconds_left=left, hits=0, delivered=True,
                      terminated=False, truncated=False) for i, left in enumerate(
            (560., None, 559.5, None, 559., None, None, None, 559., None))]
        finish_steps(steps, [], 'defeat', False, 'survival', relay_end=1)
        self.assertTrue(steps[0]['life_lost'])
        self.assertTrue(steps[4]['life_lost'])
        self.assertTrue(steps[3]['terminal_credit'])
        valid, advantage = gae(steps, np.full(10, 3.), .99, .95)
        self.assertTrue(valid[3])
        self.assertAlmostEqual(advantage[3], .25 - 3)
        self.assertFalse(valid[4:].any())
        self.assertTrue(steps[-1]['terminated'])
        self.assertIsNone(steps[-1]['reward'])

    def test_one_process_episode_preserves_wait_rejection_and_real_terminal(self):
        class FixedPolicy:
            sha, mode, action_rule = 'test', 'eval', 'sample'
            version, size = FEATURE_VERSION, OBSERVATION_SIZE

            def act(self, obs):
                return (2 if obs[0] else 0), -.25

        code = """
import json, sys
def emit(kind, value):
    print(json.dumps({'event':kind,'value':value}),flush=True)
emit('training', 'training-entered')
for seq in range(1,4):
    box = {'left':350,'right':390,'top':370,'bottom':425}
    screen = {'frame':{'sequence':seq, 'generation':2,'capturedAt':seq*100},'ropeHeight':443,
              'player':box if seq > 1 else None,'attacks':[]}
    emit('hayabusa_observation', {'screen':screen,'frequency':1000,'ninjutsu':{'x':74,'y':335}})
    action = json.loads(sys.stdin.readline())
    receipt = dict(action, delivered=seq!=2)
    if seq == 3:
        receipt.update(startedQpc=325, frequency=1000)
    emit('hayabusa_action', receipt)
    if action.get('ninjutsu'):
        emit('hayabusa_ninjutsu', dict(action, delivered=True, startedQpc=125, frequency=1000))
emit('hayabusa_hit', {'capturedAt':225,'frequency':1000})
emit('status','隼白训练已确认失败结算。')
"""
        with tempfile.TemporaryDirectory() as temp:
            dest = Path(temp) / 'one'
            build = {'host_sha256': 'a'*64, 'managed_dll_sha256': 'b'*64}
            with patch('tools.diagnostics.hayabusa_rollout.worker_hashes', return_value=build):
                report = run_episode([sys.executable, '-X', 'utf8', '-c', code], dest, FixedPolicy(), timer=None)
            self.assertEqual(report['worker_build'], build)
            steps = [json.loads(s) for s in io.StringIO((dest / 'rollout.jsonl').read_text())]
            self.assertEqual([(s['action'], s['delivered']) for s in steps], [(0, True), (2, False), (2, True)])
            self.assertEqual(steps[1]['hits'], 1)
            self.assertEqual((report['mode'], report['action_rule'], report['reward_hit_events']), ('eval', 'sample', 1))
            self.assertTrue(steps[-1]['terminated'])
            self.assertFalse(report['truncated'])
            self.assertEqual(report['delivered'], 2)
            self.assertEqual(steps[-1]['down_s'], .325)
            self.assertAlmostEqual(report['capture_to_down_ms']['p95'], 25.)
            self.assertEqual(report['action_counts']['Right'], {'selected': 2, 'delivered': 1, 'rejected': 1})
            self.assertAlmostEqual(report['policy_inference_hz'], 10.)
            for probability in (0., 1.):
                with patch('tools.diagnostics.hayabusa_rollout.worker_hashes', return_value=build):
                    paired = Path(temp) / str(probability)
                    report = run_episode([sys.executable, '-X', 'utf8', '-c', code], paired, FixedPolicy(),
                                         timer=None, ninjutsu_probability=probability)
                rows = [json.loads(s) for s in (paired / 'rollout.jsonl').read_text().splitlines()]
                self.assertEqual([s['action'] for s in rows], [0, 2, 2])
                self.assertEqual(report['ninjutsu_opportunities'], 1)
                self.assertEqual(report['ninjutsu_delivered'], int(probability))
                self.assertEqual(rows[0]['ninjutsu_down_s'], .125 if probability else None)
