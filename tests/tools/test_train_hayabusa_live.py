import contextlib
import io
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from tools.diagnostics import train_hayabusa_live as live


class LiveTrainingTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.checkpoint = self.root / 'policy.zip'
        self.frozen = self.model(self.checkpoint, b'initial')
        self.args = SimpleNamespace(output=self.root, checkpoint=self.checkpoint, worker=self.root / 'worker',
                                    folder=self.root / 'mumu', index=1, assets=self.root / 'assets', seed=185,
                                    evaluate_initial=False, parameters=self.root / 'params.png', hide_game_window=True,
                                    record_policy_frames=True, shaped_generations=0, eval_action='greedy')
        self.args.parameters.write_bytes(b'settings')
        self.args.worker.write_bytes(b'apphost')
        self.args.worker.with_suffix('.dll').write_bytes(b'worker')
        self.args.worker_build = live.worker_hashes(self.args.worker)
        self.launch = self.enterContext(patch.object(live.subprocess, 'run', side_effect=AssertionError('unexpected Worker')))

    def model(self, file, contents):
        file.parent.mkdir(exist_ok=True, parents=True)
        file.write_bytes(b'zip-' + contents)
        file.with_suffix('.onnx').write_bytes(b'onnx-' + contents)
        pair = live.digest(file), live.digest(file.with_suffix('.onnx'))
        live.record(file.with_suffix('.manifest.json'), dict(zip_sha256=pair[0], sha256=pair[1]))
        return pair

    def episode(self, folder, seed, mode='eval'):
        folder.mkdir(exist_ok=True, parents=True)
        live.record(folder / 'episode.json', dict(policy_sha256=self.frozen[1], mode=mode, seed=seed, truncated=False,
                                                  worker_build=self.args.worker_build,
                                                  delivered=4, training_entries=1, clock_readings=3, observed_game_seconds=2))
        (folder / 'worker.jsonl').write_text('worker-' + str(seed))
        (folder / 'rollout.jsonl').write_text('steps-' + str(seed))

    def test_three_independent_complete_rounds_can_have_gaps_and_duplicates_do_not_count(self):
        stage = self.root / 'gen-000'
        for n in range(1, 6):
            self.episode(stage / 'eval' / f'round-{n:03}', 100+n)

        def verify(folder, _timer):
            n = int(folder.name.split('-')[1])
            return {'problem': 'gap in the combat evidence' if n == 2 else None,
                    'first_frame_sha256': f'first{n}', 'log_sha256': f'log{n}',
                    'zero_frame_sha256': f'zero{1 if n == 3 else n}',
                    'checkpoints': [{'seconds_left': 530.4 if n == 2 else 0}]}

        with patch.object(live, 'verify_round', side_effect=verify), contextlib.redirect_stdout(io.StringIO()):
            self.assertTrue(live.evaluate(self.args, self.checkpoint, stage, 100, 0, 20, None, self.frozen))
        result = live.read(self.root / 'progress.json')
        self.assertEqual((result['passed'], result['attempts'], len(result['evaluations'])), (3, 5, 5))
        gap, duplicate = result['evaluations'][1:3]
        self.assertEqual(gap['elapsed_game_seconds'], 69.6)
        self.assertFalse(gap['continuous_from_start'])
        self.assertIn('duplicate', duplicate['problem'])
        self.assertEqual(result['checkpoint_sha256'], self.frozen[0])
        self.launch.assert_not_called()

    def test_first_failure_allows_remaining_independent_seed_trials(self):
        self.args.min_eval_episodes = 3
        stage = self.root / 'gen-000'
        for n in range(1, 8):
            self.episode(stage / 'eval' / f'round-{n:03}', 200+n)

        def verify(folder, _timer):
            n = int(folder.name.split('-')[1])
            passed = n in (3, 5, 7)
            return dict(problem=None if passed else 'battle ended before zero', first_frame_sha256=f'f{n}',
                        log_sha256=f'l{n}', zero_frame_sha256=f'z{n}' if passed else None,
                        checkpoints=[{'seconds_left': 0 if passed else 530}])

        with patch.object(live, 'verify_round', side_effect=verify), contextlib.redirect_stdout(io.StringIO()):
            self.assertTrue(live.evaluate(self.args, self.checkpoint, stage, 200, 0, 0, None, self.frozen))
        result = live.read(stage/'progress.json')
        self.assertEqual((result['passed'], len(result['evaluations'])), (3, 7))

    def test_crashed_attempts_get_new_retry_budget_and_existing_success_is_reused(self):
        stage = self.root / 'collect'
        for name in ('round-001', 'round-001-retry-2', 'round-001-retry-3'):
            folder = stage / name
            folder.mkdir(parents=True)
            (folder / 'episode.json').write_text('{')  # interrupted legacy write
        def run(command, check):
            folder = Path(command[command.index('--output') + 1])
            self.episode(folder, 185, 'collect')
            return SimpleNamespace(returncode=0)
        self.launch.side_effect = run
        args = (self.args, self.checkpoint, stage, 'collect', 1, 185, self.frozen)
        fourth = live.fight(*args)
        self.assertEqual(fourth.name, 'round-001-retry-4')
        self.assertEqual(live.fight(*args), fourth)
        self.launch.assert_called_once()
        self.assertEqual((stage / 'round-001' / 'episode.json').read_text(), '{')

    def test_loading_an_existing_retry_does_not_fill_a_missing_earlier_directory(self):
        stage = self.root / 'eval'
        existing = stage / 'round-001-retry-2'
        self.episode(existing, 10)
        self.assertEqual(live.fight(self.args, self.checkpoint, stage, 'eval', 1, 10, self.frozen), existing)
        self.launch.assert_not_called()

    def test_wall_timeout_requires_independent_clock_evidence_at_zero(self):
        stage = self.root/'eval'
        folder = stage/'round-001'
        self.episode(folder, 5)
        live.record(folder/'episode.json', dict(live.read(folder/'episode.json'), truncated=True,
                    outcome='timeout', worker_exit=0, worker_error=None))
        with patch.object(live, 'verify_round', return_value={'problem': None}):
            self.assertEqual(live.fight(self.args, self.checkpoint, stage, 'eval', 1, 5, self.frozen, timer=Mock()), folder)
        self.launch.assert_not_called()
        self.launch.side_effect = RuntimeError('retry required')
        with patch.object(live, 'verify_round', return_value={'problem': 'no readable combat countdown'}):
            with self.assertRaisesRegex(RuntimeError, 'retry required'):
                live.fight(self.args, self.checkpoint, stage, 'eval', 1, 5, self.frozen, timer=Mock())

    def test_worker_dll_replacement_blocks_launch_even_with_same_host(self):
        self.args.worker.with_suffix('.dll').write_bytes(b'new recognition')
        with self.assertRaisesRegex(ValueError, 'changed before'):
            live.fight(self.args, self.checkpoint, self.root/'eval', 'eval', 1, 10, self.frozen)
        self.launch.assert_not_called()

    def test_collection_and_evaluation_pin_the_same_skill_rule(self):
        self.args.ninjutsu_probability = 1.
        def run(command, check):
            self.assertEqual(command[command.index('--ninjutsu-probability') + 1], '1.0')
            folder = Path(command[command.index('--output') + 1])
            mode = command[command.index('--mode') + 1]
            self.episode(folder, 10, mode)
            live.record(folder/'episode.json', dict(live.read(folder/'episode.json'), ninjutsu_probability=1.))
            return SimpleNamespace(returncode=0)
        self.launch.side_effect = run
        for mode in ('collect', 'eval'):
            live.fight(self.args, self.checkpoint, self.root/mode, mode, 1, 10, self.frozen)
        self.args.ninjutsu_probability = 0.
        with self.assertRaisesRegex(ValueError, 'ninjutsu rule'):
            live.fight(self.args, self.checkpoint, self.root/'eval', 'eval', 1, 10, self.frozen)
        self.assertEqual(self.launch.call_count, 2)

    def test_new_generation_uses_retained_weights_after_a_lucky_outlier(self):
        self.args.evaluate_initial = self.args.retain_best = True
        self.args.min_eval_episodes = 3
        self.args.collect_episodes = 1
        for name in ('image', 'highest_settings', 'Countdown'):
            self.enterContext(patch.object(live, name, return_value=True))
        sources = []

        def collect(args, checkpoint, stage, mode, number, seed, frozen, reward):
            sources.append(checkpoint)
            folder = stage/'round-001'
            self.episode(folder, seed, mode)
            return folder

        def update(command, check):
            folder = Path(command[command.index('--output') + 1])
            checkpoint = Path(command[command.index('--checkpoint') + 1])
            episode = Path(command[-1])
            hashes = self.model(folder/'policy.zip', folder.parent.name.encode())
            weights, actor = live.checkpoint_hashes(checkpoint)
            live.record(folder/'update.json', dict(source_zip_sha256=weights, source_onnx_sha256=actor,
                        checkpoint=dict(zip_sha256=hashes[0], sha256=hashes[1]), training_transitions=3,
                        episodes=[dict(sha256=live.digest(episode/'rollout.jsonl'))]))

        def evaluate(args, checkpoint, stage, seed, generation, transitions, timer, hashes):
            if generation == 2:
                return True
            stage.mkdir(exist_ok=True)
            times = {'initial': (60, 61, 62), 0: (40, 45, 120), 1: (62, 63, 65)}[generation]
            live.record(stage/'progress.json', dict(passed=0, evaluations=[
                dict(continuous_from_start=True, elapsed_game_seconds=t) for t in times]))
            return False
        self.launch.side_effect = update
        with patch.object(live, 'fight', side_effect=collect), patch.object(live, 'evaluate', side_effect=evaluate):
            live.train(self.args)
        self.assertEqual(sources, [self.checkpoint, self.checkpoint, self.root/'gen-001/updated/policy.zip'])
        self.assertEqual(live.read(self.root/'gen-000/selection.json')['selected_score'], [0, 61])

    def test_new_config_pins_both_files_and_legacy_config_stays_unattributed(self):
        self.args.evaluate_initial = True
        for name in ('image', 'highest_settings', 'Countdown', 'evaluate'):
            self.enterContext(patch.object(live, name, return_value=True))
        live.train(self.args)
        path = self.root/'config.json'
        config = live.read(path)
        self.assertEqual(config['worker_build'], self.args.worker_build)
        self.args.worker.with_suffix('.dll').write_bytes(b'later-build')
        with self.assertRaisesRegex(ValueError, 'different settings'):
            live.train(self.args)
        del config['worker_build']
        live.record(path, config)
        live.train(self.args)
        self.assertNotIn('worker_build', live.read(path))

    def test_legacy_evaluation_keeps_unknown_build_and_distinct_last_clock_sources(self):
        stage = self.root/'initial'
        folder = stage/'eval'/'round-001'
        self.episode(folder, 11)
        episode = live.read(folder/'episode.json')
        del episode['worker_build']
        episode['last_seconds_left'] = 1.5
        live.record(folder/'episode.json', episode)
        result = {'problem': None, 'first_frame_sha256': 'a', 'zero_frame_sha256': 'z',
                  'log_sha256': 'l', 'checkpoints': [{'seconds_left': 0}]}
        with patch.object(live, 'verify_round', return_value=result), contextlib.redirect_stdout(io.StringIO()):
            self.assertFalse(live.evaluate(self.args, self.checkpoint, stage, 10, 'initial', 0, None, self.frozen))
        summary = live.read(stage/'progress.json')
        self.assertEqual(summary['passed'], 0)
        item = summary['evaluations'][0]
        self.assertIsNone(item['worker_build'])
        self.assertIn('hashes unconfirmed', item['problem'])
        self.assertEqual((item['live_last_seconds_left'], item['last_seconds_left'], item['live_minus_screenshot_seconds']),
                         (1.5, 0, 1.5))

    def test_sampled_eval_is_pinned_by_rule_seed_mode_and_survival_reward(self):
        self.args.eval_action = 'sample'
        stage = self.root / 'eval'
        def run(command, check):
            for name, expected in [('--eval-action', 'sample'), ('--mode', 'eval'), ('--reward', 'survival'), ('--seed', '196')]:
                self.assertEqual(command[command.index(name) + 1], expected)
            path = Path(command[command.index('--output') + 1])
            self.episode(path, 196)
            live.record(path / 'episode.json', dict(live.read(path / 'episode.json'), action_rule='sample'))
            return SimpleNamespace(returncode=0)
        self.launch.side_effect = run
        self.assertEqual(live.fight(self.args, self.checkpoint, stage, 'eval', 1, 196, self.frozen).name, 'round-001')
        self.args.eval_action = 'greedy'
        with self.assertRaisesRegex(ValueError, 'action rule'):
            live.fight(self.args, self.checkpoint, stage, 'eval', 1, 196, self.frozen)
        self.launch.assert_called_once()

    def test_shaped_schedule_and_raw_hash_are_checked_at_resume(self):
        self.args.shaped_generations = 1
        self.args.eval_action = 'sample'
        reward_modes = []
        def run(command, check):
            option = lambda name: command[command.index(name) + 1]
            folder, reward = Path(option('--output')), option('--reward')
            actor_path = self.checkpoint.with_suffix('.onnx')
            if command[2].endswith('rollout'):
                self.assertEqual(option('--mode'), 'collect')
                self.episode(folder, int(option('--seed')), 'collect')
                live.record(folder/'episode.json', dict(live.read(folder/'episode.json'), reward_mode=reward,
                            policy_sha256=live.digest(Path(option('--policy')))))
            else:
                src = Path(option('--checkpoint'))
                actor_path = src.with_suffix('.onnx')
                hashes = self.model(folder / 'policy.zip', folder.parent.name.encode())
                live.record(folder / 'update.json', {'source_zip_sha256': live.digest(src),
                    'source_onnx_sha256': live.digest(actor_path), 'reward_mode': reward,
                    'checkpoint': dict(zip_sha256=hashes[0], sha256=hashes[1]), 'training_transitions': 12,
                    'episodes': [dict(sha256=live.digest(Path(f)/'rollout.jsonl'),
                                      worker_sha256=live.digest(Path(f)/'worker.jsonl')) for f in command[-2:]]})
            reward_modes.append(reward)
            return SimpleNamespace(returncode=0)
        self.launch.side_effect = run
        for name in ('image', 'highest_settings', 'Countdown'):
            self.enterContext(patch.object(live, name, return_value=True))
        with patch.object(live, 'evaluate', side_effect=[False, True]):
            live.train(self.args)
        self.assertEqual(reward_modes, ['shaped'] * 3 + ['survival'] * 3)
        config = live.read(self.root / 'config.json')
        self.assertEqual((config['shaped_generations'], config['eval_action']), (1, 'sample'))
        (self.root/'gen-000/collect/round-001/worker.jsonl').write_text('changed')
        with self.assertRaisesRegex(ValueError, 'episodes do not match'):
            live.train(self.args)
        self.args.shaped_generations = 2
        with self.assertRaisesRegex(ValueError, 'different settings'):
            live.train(self.args)

    def test_checkpoint_replacement_during_fight_is_detected_even_with_a_matching_new_manifest(self):
        def swap(command, check):
            self.episode(Path(command[command.index('--output') + 1]), 1)
            self.model(self.checkpoint, b'replacement')
            return SimpleNamespace(returncode=0)
        self.launch.side_effect = swap
        with self.assertRaisesRegex(ValueError, 'changed during'):
            live.fight(self.args, self.checkpoint, self.root / 'eval', 'eval', 1, 1, self.frozen)
        self.launch.assert_called_once()

    def test_pause_before_start_and_race_while_starting_do_not_retry(self):
        marker = self.root / 'pause-after-round'
        marker.touch()
        with contextlib.redirect_stdout(io.StringIO()), self.assertRaises(SystemExit) as paused:
            live.train(self.args)
        self.assertEqual(paused.exception.code, 0)
        self.launch.assert_not_called()
        marker.unlink()
        self.launch.side_effect = None
        self.launch.return_value = SimpleNamespace(returncode=75)
        with self.assertRaises(SystemExit):
            live.fight(self.args, self.checkpoint, self.root / 'eval', 'eval', 1, 1, self.frozen)
        self.launch.assert_called_once()

    def test_resuming_checks_the_updated_actor_against_the_saved_training_result(self):
        stage = self.root / 'gen-000'
        episodes = [stage / 'collect' / f'round-{i+1:03}' for i in range(2)]
        for i, folder in enumerate(episodes):
            self.episode(folder, self.args.seed+i, 'collect')
        updated = stage / 'updated'
        hashes = self.model(updated / 'policy.zip', b'updated')
        live.record(updated / 'update.json', {'source_zip_sha256': self.frozen[0], 'source_onnx_sha256': self.frozen[1],
                    'episodes': [{'sha256': live.digest(f / 'rollout.jsonl')} for f in episodes],
                    'checkpoint': {'zip_sha256': hashes[0], 'sha256': 'different'}, 'training_transitions': 12})
        with (patch.object(live, 'image'), patch.object(live, 'highest_settings', return_value=True),
              patch.object(live, 'Countdown', return_value=Mock()), self.assertRaisesRegex(ValueError, 'saved candidate')):
            live.train(self.args)
        self.launch.assert_not_called()
