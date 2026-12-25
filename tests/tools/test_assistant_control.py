import json
import base64
from contextlib import redirect_stderr, redirect_stdout
from io import BytesIO, StringIO
import os
from pathlib import Path
import sys
import tempfile
import threading
import unittest
from types import SimpleNamespace
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.request import Request, urlopen

import cv2
import numpy as np

from tools.diagnostics.assistant_control import AssistantController, ControlServer, main, read_timed_dailies
from ninja3_assistant.activities.daily import CHORES
from ninja3_assistant.game_ui import NavigationResult, NavigationStep, PageAction, PageObservation


class AssistantControlTest(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.worker = self.root/'fake_worker.py'
        self.worker.write_text('''import json, sys
print(json.dumps({'event':'state','value':'running'}),flush=True)
for line in sys.stdin:
    command=json.loads(line)['command']
    if command=='stop': break
    state={'pause':'paused','resume':'running'}[command]
    print(json.dumps({'event':'state','value':state}),flush=True)
print(json.dumps({'event':'finished','value':''}),flush=True)
''', encoding='utf-8')
        self.events = []
        self.controller = AssistantController(self.root, 1, python=sys.executable,
                                              worker=self.worker, emit=self.events.append)
        self.addCleanup(self.controller.stop)

    def wait_state(self, expected):
        with self.controller.lock:
            self.assertTrue(self.controller.lock.wait_for(lambda: self.controller.state == expected, timeout=5),
                            self.controller.status())

    def test_worker_lifecycle_reuses_commands_and_rejects_duplicate_start(self):
        with patch.object(self.controller, '_prepare'):
            self.controller.start('observe')
            self.wait_state('running')
            pid = self.controller.status()['worker_pid']
            with self.assertRaisesRegex(RuntimeError, 'already active'):
                self.controller.start()
            self.assertEqual(self.controller.pause()['state'], 'paused')
            with self.assertRaisesRegex(RuntimeError, 'pause requires'):
                self.controller.pause()
            self.assertEqual(self.controller.resume()['state'], 'running')
            self.assertEqual(self.controller.status()['worker_pid'], pid)
            self.assertEqual(self.controller.stop()['state'], 'stopped')
            self.assertIsNone(self.controller.status()['worker_pid'])
            self.assertIsNotNone(self.controller.process.poll())

    def test_packaged_worker_executes_directly_with_the_existing_mode_arguments(self):
        self.controller.worker = self.root/'Ninja3Worker.EXE'
        process = SimpleNamespace(pid=123, poll=lambda: 0, wait=lambda **kwargs: 0,
                                  stdin=StringIO(), stdout=StringIO(), stderr=StringIO())
        with patch.object(self.controller, '_prepare') as prepare, \
                patch('tools.diagnostics.assistant_control.subprocess.Popen', return_value=process) as launch:
            self.controller.start('observe')
            self.wait_state('stopped')
        prepare.assert_not_called()
        command = launch.call_args.args[0]
        self.assertEqual(command, [str(self.controller.worker), '--mode', 'hayabusa',
                                   '--folder', str(self.root.resolve()), '--index', '1', '--observe-only'])
        self.assertNotIn(self.controller.python, command)

    def test_pause_resume_and_invalid_mode_cannot_start_an_idle_worker(self):
        with self.assertRaises(RuntimeError):
            self.controller.pause()
        with self.assertRaises(RuntimeError):
            self.controller.resume()
        with self.assertRaises(ValueError):
            self.controller.start('unsupported')
        with self.assertRaises(ValueError):
            self.controller.command({'command': 'tap'})
        self.assertEqual(self.controller.stop()['state'], 'idle')
        self.assertIsNone(self.controller.process)

    def test_hayabusa_start_training_is_opt_in_and_reaches_worker(self):
        self.controller.worker = self.root/'Ninja3Worker.exe'
        process = SimpleNamespace(pid=123, poll=lambda: 0, wait=lambda **kwargs: 0,
                                  stdin=StringIO(), stdout=StringIO(), stderr=StringIO())
        for mode in ('observe', 'capture', 'run'):
            with self.assertRaisesRegex(ValueError, 'start_training'):
                self.controller.command({'command': 'start', 'mode': mode, 'start_training': True})
        with patch('tools.diagnostics.assistant_control.subprocess.Popen', return_value=process) as launch:
            self.controller.command({'command': 'start', 'mode': 'hayabusa', 'start_training': True})
            self.wait_state('stopped')
        self.assertIn('--start-training', launch.call_args.args[0])
        self.assertNotIn('--survival-training', launch.call_args.args[0])

    def test_survival_training_requires_explicit_hayabusa_training(self):
        self.controller.worker = self.root/'Ninja3Worker.exe'
        for mode, start in [('hayabusa', False), ('boss-profile', True), ('run', False)]:
            with self.assertRaisesRegex(ValueError, 'survival_training'):
                self.controller.command({'command': 'start', 'mode': mode, 'start_training': start,
                                         'survival_training': True})
        process = SimpleNamespace(pid=123, poll=lambda: 0, wait=lambda **kwargs: 0,
                                  stdin=StringIO(), stdout=StringIO(), stderr=StringIO())
        with patch('tools.diagnostics.assistant_control.subprocess.Popen', return_value=process) as launch:
            self.controller.command({'command': 'start', 'mode': 'hayabusa', 'start_training': True,
                                     'survival_training': True})
            self.wait_state('stopped')
        self.assertIn('--survival-training', launch.call_args.args[0])
        self.assertTrue(self.controller.status()['survival_training'])

    def test_activity_options_reach_worker_and_status_and_default_off_on_next_start(self):
        self.controller.worker = self.root/'Ninja3Worker.EXE'
        for enabled, mode in ((True, 'daily'), (True, 'continuous'), (False, 'daily')):
            process = SimpleNamespace(pid=123, poll=lambda: 0, wait=lambda **kwargs: 0,
                                      stdin=StringIO(), stdout=StringIO(), stderr=StringIO())
            with self.subTest(enabled=enabled, mode=mode), \
                    patch.object(self.controller, '_prepare'), \
                    patch('tools.diagnostics.assistant_control.subprocess.Popen', return_value=process) as launch:
                self.controller.command({'command': 'start', 'mode': 'run',
                                         'activity_enabled': enabled, 'activity_mode': mode})
                self.wait_state('stopped')
                self.controller.thread.join(timeout=3)
            command = launch.call_args.args[0]
            expected = [str(self.controller.worker), '--mode', 'run',
                        '--folder', str(self.root.resolve()), '--index', '1']
            if enabled:
                expected += ['--activity-enabled', '--activity-mode', mode]
            self.assertEqual(command, expected)
            self.assertEqual(self.controller.status()['activity_enabled'], enabled)
            self.assertEqual(self.controller.status()['activity_mode'], mode)

    def test_activity_validation_cannot_prepare_or_launch_an_invalid_request(self):
        invalid = [dict(mode='observe', activity_enabled=True),
                   dict(mode='hayabusa', activity_enabled=True),
                   dict(mode='run', activity_enabled='false'),
                   dict(mode='run', activity_enabled=True, activity_mode='unknown')]
        with patch.object(self.controller, '_prepare') as prepare:
            for options in invalid:
                with self.subTest(options=options), self.assertRaises(ValueError):
                    self.controller.start(**options)
            prepare.assert_not_called()
        self.assertEqual(self.controller.status()['state'], 'idle')

    def test_reverse_and_owned_bounty_are_opt_in_and_use_the_configured_interval(self):
        self.controller.worker = self.root/'Ninja3Worker.EXE'
        for selected in (True, False):
            process = SimpleNamespace(pid=123, poll=lambda: 0, wait=lambda **kwargs: 0,
                                      stdin=StringIO(), stdout=StringIO(), stderr=StringIO())
            options = dict(reverse_bounty_enabled=True, daily_tasks=['bounty_order'], join_interval_ms=65) if selected else {}
            with (patch.object(self.controller, '_prepare'),
                  patch('tools.diagnostics.assistant_control.subprocess.Popen', return_value=process) as launch):
                self.controller.command({'command': 'start', 'mode': 'run', **options})
                self.wait_state('stopped')
                self.controller.thread.join(timeout=3)
            command = launch.call_args.args[0]
            expected = ['--reverse-bounty-enabled', '--join-interval-ms', '65', '--daily-tasks', 'bounty_order']
            self.assertEqual(command[7:], expected if selected else [])
            status = self.controller.status()
            self.assertIs(status['reverse_bounty_enabled'], selected)
            self.assertEqual(status['join_interval_ms'], 65 if selected else 30)

    def test_daily_only_run_forwards_all_chores_and_exact_bounty_grade(self):
        self.controller.worker = self.root/'Ninja3Worker.EXE'
        tasks = [*CHORES, 'arena_gale', 'budo']
        process = SimpleNamespace(pid=123,poll=lambda:0,wait=lambda **kwargs:0,
                                  stdin=StringIO(),stdout=StringIO(),stderr=StringIO())
        with patch.object(self.controller,'_prepare'), \
                patch('tools.diagnostics.assistant_control.subprocess.Popen',return_value=process) as launch:
            self.controller.command({'command':'start','mode':'run',
                                     'daily_tasks':tasks,'bounty_grade':'A'})
            self.wait_state('stopped')
            self.controller.thread.join(timeout=3)
        command=launch.call_args.args[0]
        self.assertEqual(command,[str(self.controller.worker),'--mode','run',
            '--folder',str(self.root.resolve()),'--index','1','--daily-tasks',*tasks,
            '--bounty-grade','A','--pet-feed-reward','exp'])
        state=self.controller.status()
        self.assertEqual(state['daily_tasks'],tasks)
        self.assertEqual(state['bounty_grade'],'A')
        self.assertTrue(state['bounty_active_invite'])
        self.assertTrue(state['bounty_passive_invite'])
        self.assertEqual(state['pet_feed_reward'],'exp')
        self.assertFalse(state['activity_enabled'])
        self.assertFalse(state['weekend_enabled'])
        self.assertFalse(state['xumi_enabled'])
        state['daily_tasks'].clear()
        self.assertEqual(self.controller.status()['daily_tasks'],tasks)

    def test_bounty_invitation_flags_are_forwarded_for_s_only(self):
        self.controller.worker = self.root/'Ninja3Worker.EXE'
        process = SimpleNamespace(pid=123,poll=lambda:0,wait=lambda **kwargs:0,
                                  stdin=StringIO(),stdout=StringIO(),stderr=StringIO())
        with patch.object(self.controller,'_prepare'), \
                patch('tools.diagnostics.assistant_control.subprocess.Popen',return_value=process) as launch:
            self.controller.command({'command':'start','mode':'run','daily_tasks':['bounty_s'],
                                     'bounty_active_invite':False,'bounty_passive_invite':False})
            self.wait_state('stopped')
        self.assertEqual(launch.call_args.args[0][-4:],['--daily-tasks','bounty_s',
                         '--no-bounty-active-invite','--no-bounty-passive-invite'])
        self.assertFalse(self.controller.status()['bounty_active_invite'])
        self.assertFalse(self.controller.status()['bounty_passive_invite'])

    def test_bounty_squad_reaches_mock_worker_and_resets_without_enabling_tasks(self):
        self.worker.write_text("import json, sys\nprint(json.dumps({'event':'arguments','value':sys.argv[1:]}),flush=True)\n",
                               encoding='utf-8')
        for tasks, squad in ((['bounty'], 1), (['bounty_s'], 20), ([], 7), ([], None), ([], 0)):
            options = {'bounty_squad': squad} if squad is not None else {}
            with self.subTest(tasks=tasks, squad=squad), patch.object(self.controller, '_prepare'):
                self.controller.command({'command':'start','mode':'run','daily_tasks':tasks, **options})
                self.wait_state('stopped')
                self.controller.thread.join(timeout=3)
            state = self.controller.status()
            command = next(event['value'] for event in state['recent_events'] if event['event'] == 'arguments')
            expected = ['--mode','run','--folder',str(self.root.resolve()),'--index','1']
            if tasks:
                expected += ['--daily-tasks',*tasks]
            if 'bounty' in tasks:
                expected += ['--bounty-grade','D']
            if squad:
                expected += ['--bounty-squad',str(squad)]
            self.assertEqual(command, expected)
            self.assertEqual(state['bounty_squad'], squad or 0)
            self.assertEqual(state['daily_tasks'], tasks)
            self.assertFalse(state['activity_enabled'])
            self.assertFalse(state['weekend_enabled'])
            self.assertFalse(state['xumi_enabled'])

    def test_oni_reaches_mock_worker_with_independent_weekend_squad(self):
        self.worker.write_text("import json, sys\nprint(json.dumps({'event':'arguments','value':sys.argv[1:]}),flush=True)\n",
                               encoding='utf-8')
        with patch.object(self.controller, '_prepare'):
            self.controller.command({'command': 'start', 'mode': 'run', 'weekend_enabled': True,
                                     'weekend_activity': 'oni', 'weekend_squad': 4, 'bounty_squad': 2})
            self.wait_state('stopped')
            self.controller.thread.join(timeout=3)
        state = self.controller.status()
        command = next(event['value'] for event in state['recent_events'] if event['event'] == 'arguments')
        self.assertEqual(command[-9:], ['--weekend-enabled', '--weekend-mode', 'daily', '--weekend-activity', 'oni',
                                        '--weekend-squad', '4', '--bounty-squad', '2'])
        self.assertEqual(state['weekend_activity'], 'oni')
        self.assertEqual((state['weekend_squad'], state['bounty_squad']), (4, 2))
        self.assertEqual(state['daily_tasks'], [])

    def test_weekend_rotation_reaches_worker_with_independent_goals(self):
        rotation = 'multiplayer=7,samescreen=5,oni=daily,brawl=silver'
        self.worker.write_text("import json, sys\nprint(json.dumps({'event':'arguments','value':sys.argv[1:]}),flush=True)\n",
                               encoding='utf-8')
        with patch.object(sys, 'argv', ['assistant_control.py', '--command', 'start', '--mode', 'run',
                                       '--weekend-rotation', rotation]), \
                patch('tools.diagnostics.assistant_control.urlopen', return_value=BytesIO(b'{"ok":true}')) as request, \
                redirect_stdout(StringIO()):
            self.assertEqual(main(), 0)
        with patch.object(self.controller, '_prepare'):
            self.controller.command(json.loads(request.call_args.args[0].data))
            self.wait_state('stopped')
            self.controller.thread.join(timeout=3)
        state = self.controller.status()
        command = next(event['value'] for event in state['recent_events'] if event['event'] == 'arguments')
        self.assertEqual(command[-2:], ['--weekend-rotation', rotation])
        self.assertEqual(state['weekend_rotation'], rotation)
        self.assertNotIn('--weekend-activity', command)

    def test_family_war_autofill_can_run_without_group_or_boxes(self):
        self.worker.write_text("import json, sys\nprint(json.dumps({'event':'arguments','value':sys.argv[1:]}),flush=True)\n",
                               encoding='utf-8')
        with patch.object(self.controller, '_prepare'):
            self.controller.command({'command': 'start', 'mode': 'run', 'family_war_autofill': True})
            self.wait_state('stopped')
            self.controller.thread.join(timeout=3)
        state = self.controller.status()
        self.assertTrue(state['family_war_autofill'])
        self.assertFalse(state['family_war_enabled'])
        args = next(event['value'] for event in state['recent_events'] if event['event'] == 'arguments')
        self.assertIn('--family-war-autofill', args)
        self.assertNotIn('--family-war-enabled', args)

    def test_family_boss_help_can_run_without_self_hosting(self):
        self.worker.write_text("import json,sys\nprint(json.dumps({'event':'arguments','value':sys.argv[1:]}),flush=True)\n",
                               encoding='utf-8')
        with patch.object(self.controller, '_prepare'):
            self.controller.command({'command':'start', 'mode':'run', 'family_boss_help':True})
            self.wait_state('stopped')
            self.controller.thread.join(timeout=3)
        state = self.controller.status()
        args = next(event['value'] for event in state['recent_events'] if event['event'] == 'arguments')
        self.assertTrue(state['family_boss_help'])
        self.assertIn('--family-boss-help', args)
        self.assertNotIn('--daily-tasks', args)

    def test_bounty_alt_name_reaches_worker_as_one_argument(self):
        self.worker.write_text("import json,sys\nprint(json.dumps({'event':'arguments','value':sys.argv[1:]}),flush=True)\n",
                               encoding='utf-8')
        with patch.object(self.controller, '_prepare'):
            self.controller.command({'command': 'start', 'mode': 'run', 'daily_tasks': ['bounty'],
                                     'bounty_alt_name': '  测试小号 A  '})
            self.wait_state('stopped')
            self.controller.thread.join(timeout=3)
        state = self.controller.status()
        args = next(event['value'] for event in state['recent_events'] if event['event'] == 'arguments')
        self.assertEqual(args[args.index('--bounty-alt-name') + 1], '测试小号 A')
        self.assertEqual(state['bounty_alt_name'], '测试小号 A')
        self.assertNotIn('--no-bounty-passive-invite', args)
        self.assertIs(state['bounty_passive_invite'], True)

    def test_invalid_bounty_squad_never_prepares_or_starts_a_worker(self):
        with patch.object(self.controller, '_prepare') as prepare, \
                patch('tools.diagnostics.assistant_control.subprocess.Popen') as launch:
            for squad in (-1, 21, 1.0, '1', None, True, False, [], {}):
                with self.subTest(squad=squad), self.assertRaisesRegex(ValueError, 'bounty_squad'):
                    self.controller.command({'command':'start','mode':'run','bounty_squad':squad})
            prepare.assert_not_called()
            launch.assert_not_called()
        self.assertEqual(self.controller.status()['bounty_squad'], 0)
        self.assertEqual(self.controller.status()['state'], 'idle')
        self.assertIsNone(self.controller.thread)

    def test_reconnect_and_capture_fps_cli_values_reach_worker_and_reset_on_next_start(self):
        defaults = dict(auto_reconnect=True, work_fps=1, regional_watch_fps=20, combat_fps=60)
        overrides = dict(auto_reconnect=False, work_fps=5, regional_watch_fps=60, combat_fps=1)
        options = ['--no-auto-reconnect', '--work-fps', '5', '--regional-watch-fps', '60', '--combat-fps', '1']
        with patch.object(sys, 'argv', ['assistant_control.py', '--command', 'start', '--mode', 'run', *options]), \
                patch('tools.diagnostics.assistant_control.urlopen', return_value=BytesIO(b'{"ok":true}')) as request, \
                redirect_stdout(StringIO()):
            self.assertEqual(main(), 0)
        self.worker.write_text("import json,sys\nprint(json.dumps({'event':'arguments','value':sys.argv[1:]}))\n",
                               encoding='utf-8')
        with patch.object(self.controller, '_prepare'):
            for message, expected, flags in (
                (json.loads(request.call_args.args[0].data), overrides, options),
                ({'command': 'start', 'mode': 'run'}, defaults, []),
            ):
                self.controller.command(message)
                self.wait_state('stopped')
                self.controller.thread.join(timeout=3)
                state = self.controller.status()
                args = next(event['value'] for event in state['recent_events'] if event['event'] == 'arguments')
                self.assertEqual(args, ['--mode', 'run', '--folder', str(self.root.resolve()), '--index', '1', *flags])
                self.assertEqual({key: state[key] for key in defaults}, expected)

    def test_reconnect_and_capture_fps_reject_invalid_values_and_non_run_overrides_before_launch(self):
        with patch.object(self.controller, '_prepare') as prepare, \
                patch('tools.diagnostics.assistant_control.subprocess.Popen') as launch:
            for key in ('work_fps', 'regional_watch_fps', 'combat_fps'):
                for value in (0, 61, True, 1.0, '1', None):
                    with self.subTest(key=key, value=value), self.assertRaisesRegex(ValueError, key):
                        self.controller.command({'command': 'start', 'mode': 'run', key: value})
            with self.assertRaisesRegex(ValueError, 'capture FPS options require run mode'):
                self.controller.command({'command': 'start', 'mode': 'capture', 'combat_fps': 24})
            for mode, value in (('capture', False), ('run', 0), ('run', 'false'), ('run', None)):
                with self.subTest(mode=mode, value=value), self.assertRaisesRegex(ValueError, 'auto_reconnect'):
                    self.controller.command({'command': 'start', 'mode': mode, 'auto_reconnect': value})
            prepare.assert_not_called()
            launch.assert_not_called()
        self.assertEqual(self.controller.status()['state'], 'idle')

    def test_family_abyss_cli_values_reach_worker_without_enabling_other_tasks(self):
        options = ['--family-abyss-enabled', '--abyss-squad', '17', '--abyss-first-relay', '3',
                   '--abyss-second-relay', '1', '--abyss-card-floor', '25',
                   '--abyss-percent-mode', 'completed', '--abyss-percent-value', '4',
                   '--abyss-paid-relay-date', '2026-11-27']
        with patch.object(sys, 'argv', ['assistant_control.py', '--command', 'start', '--mode', 'run', *options]), \
                patch('tools.diagnostics.assistant_control.urlopen', return_value=BytesIO(b'{"ok":true}')) as request, \
                redirect_stdout(StringIO()):
            self.assertEqual(main(), 0)
        self.worker.write_text("import json,sys\nprint(json.dumps({'event':'arguments','value':sys.argv[1:]}))\n",
                               encoding='utf-8')
        with patch.object(self.controller, '_prepare'):
            self.controller.command(json.loads(request.call_args.args[0].data))
            self.wait_state('stopped')
            self.controller.thread.join(timeout=3)
        state = self.controller.status()
        self.assertTrue(state['family_abyss_enabled'])
        args = next(event['value'] for event in state['recent_events'] if event['event'] == 'arguments')
        self.assertEqual(args, ['--mode', 'run', '--folder', str(self.root.resolve()), '--index', '1', *options])

    def test_invalid_family_abyss_json_never_launches(self):
        bad = [
            {'mode': 'observe', 'family_abyss_enabled': True},
            {'mode': 'run', 'abyss_enabled': True, 'abyss_card_floor': 1},
            {'mode': 'run', 'family_abyss_enabled': True, 'abyss_first_relay': 2, 'abyss_second_relay': 2},
            {'mode': 'run', 'family_abyss_enabled': True, 'abyss_second_relay': 1},
            {'mode': 'run', 'family_abyss_enabled': True, 'abyss_percent_value': True},
            {'mode': 'run', 'family_abyss_enabled': True, 'abyss_percent_mode': 'unknown'},
            {'mode': 'run', 'family_abyss_enabled': True, 'abyss_paid_relay_date': '2026-11-28'},
            {'mode': 'run', 'family_abyss_enabled': True, 'abyss_paid_relay_date': '20261127'},
        ]
        with patch.object(self.controller, '_prepare') as prepare, \
                patch('tools.diagnostics.assistant_control.subprocess.Popen') as launch:
            for values in bad:
                with self.subTest(values=values), self.assertRaises(ValueError):
                    self.controller.command({'command': 'start', **values})
            prepare.assert_not_called()
            launch.assert_not_called()

    def test_pet_feed_reward_reaches_worker_and_status(self):
        self.controller.worker = self.root/'Ninja3Worker.EXE'
        process = SimpleNamespace(pid=123, poll=lambda:0, wait=lambda **kwargs:0,
                                  stdin=StringIO(), stdout=StringIO(), stderr=StringIO())
        with patch.object(self.controller,'_prepare'), \
                patch('tools.diagnostics.assistant_control.subprocess.Popen',return_value=process) as launch:
            self.controller.command({'command':'start','mode':'run',
                                     'daily_tasks':['pet_feed'],'pet_feed_reward':'coins'})
            self.wait_state('stopped')
        self.assertEqual(launch.call_args.args[0][-4:],['--daily-tasks','pet_feed','--pet-feed-reward','coins'])
        self.assertEqual(self.controller.status()['pet_feed_reward'],'coins')

    def _timed_settings(self, **changes):
        folder = str(self.controller.folder)
        profile = dict(Folder=folder, Index=1, DailyEnabled=True,
                       DailyTasks=['village', 'mail', 'pet_feed', 'house', 'house'], PetFeedReward='coins')
        profile.update(changes)
        other = dict(Folder=folder, Index=0, DailyEnabled=True, DailyTasks=['pet_feed'], PetFeedReward='hammers')
        settings = dict(other, InstanceProfiles={folder + '|0': other, folder.upper() + '|1': profile})
        path = self.root / 'Ninja3Assistant' / 'settings-v2.json'
        path.parent.mkdir(exist_ok=True)
        path.write_text(json.dumps(dict(Version=2, Settings=settings)), encoding='utf-8-sig')
        return path

    def _mock_start(self, **options):
        self.controller.worker = self.root / 'Ninja3Worker.exe'
        process = SimpleNamespace(pid=123, poll=lambda: 0, wait=lambda **kwargs: 0,
                                  stdin=StringIO(), stdout=StringIO(), stderr=StringIO())
        with patch.object(self.controller, '_prepare') as prepare, \
                patch('tools.diagnostics.assistant_control.subprocess.Popen', return_value=process) as launch:
            self.controller.command({'command': 'start', 'mode': 'run', **options})
            self.wait_state('stopped')
            self.controller.thread.join(timeout=3)
        prepare.assert_not_called()
        return launch.call_args.args[0]

    def test_include_timed_dailies_uses_server_instance_and_preserves_weekend(self):
        rotation = 'multiplayer=unlimited,samescreen=25,oni=daily,brawl=unlimited'
        with patch.object(sys, 'argv', ['control', '--command', 'start', '--mode', 'run',
                                      '--weekend-rotation', rotation, '--weekend-squad', '10',
                                      '--include-timed-dailies']), \
                patch('tools.diagnostics.assistant_control.urlopen', return_value=BytesIO(b'{"ok":true}')) as request, \
                redirect_stdout(StringIO()), redirect_stderr(StringIO()):
            self.assertEqual(main(), 0)
        message = json.loads(request.call_args.args[0].data)
        self.assertIs(message['include_timed_dailies'], True)
        self.assertNotIn('daily_tasks', message)
        with patch.dict(os.environ, LOCALAPPDATA=str(self.root)):
            self._timed_settings()
            self.assertIs(self.controller.status()['include_timed_dailies'], False)
            argv = self._mock_start(**message, index=0, folder='other')
            self.assertEqual(argv[7:], ['--weekend-rotation', rotation, '--weekend-squad', '10',
                                        '--daily-tasks', 'house', 'pet_feed', 'village', '--pet-feed-reward', 'coins'])
            self.assertEqual(self.controller.status()['daily_tasks'], ['house', 'pet_feed', 'village'])
            self.assertEqual(self.controller.status()['pet_feed_reward'], 'coins')
            self.assertIs(self.controller.status()['include_timed_dailies'], True)
            self.assertNotIn('--daily-tasks', self._mock_start(weekend_rotation=rotation))
            self.assertIs(self.controller.status()['include_timed_dailies'], False)

    def test_read_timed_dailies_uses_path_and_index_without_global_fallback(self):
        with patch.dict(os.environ, LOCALAPPDATA=str(self.root)):
            path = self._timed_settings(DailyTasks=['house'])
            self.assertEqual(read_timed_dailies(self.root, 0), (['pet_feed'], 'hammers'))
            self.assertEqual(read_timed_dailies(str(self.root) + os.sep, 1), (['house'], None))
            with self.assertRaisesRegex(ValueError, 'profile'):
                read_timed_dailies(self.root / 'other', 1)
            path.write_text('{"Version":1}', encoding='utf-8')
            with self.assertRaisesRegex(ValueError, 'version'):
                read_timed_dailies(self.root, 1)

    def test_timed_dailies_merge_once_and_honor_disabled_or_unchecked_tasks(self):
        with patch.dict(os.environ, LOCALAPPDATA=str(self.root)):
            self._timed_settings()
            argv = self._mock_start(include_timed_dailies=True, daily_tasks=['rank', 'house', 'rank'],
                                    family_war_enabled=True)
            self.assertEqual(argv[7:], ['--family-war-enabled', '--daily-tasks', 'rank', 'house', 'pet_feed',
                                        'village', '--pet-feed-reward', 'coins'])
            argv = self._mock_start(include_timed_dailies=True, daily_tasks=['pet_feed'], pet_feed_reward='exp')
            self.assertEqual(argv[-2:], ['--pet-feed-reward', 'exp'])
            for enabled, selected, expected in [
                (False, ['house', 'pet_feed', 'village'], []),
                (True, ['mail'], []),
                (True, ['village'], ['--daily-tasks', 'village']),
                (True, ['house'], ['--daily-tasks', 'house']),
                (True, ['pet_feed'], ['--daily-tasks', 'pet_feed', '--pet-feed-reward', 'coins']),
            ]:
                with self.subTest(enabled=enabled, selected=selected):
                    self._timed_settings(DailyEnabled=enabled, DailyTasks=selected)
                    self.assertEqual(self._mock_start(include_timed_dailies=True, family_war_enabled=True)[7:],
                                     ['--family-war-enabled', *expected])

    def test_timed_dailies_reject_missing_or_mismatched_profiles_before_start(self):
        with patch.dict(os.environ, LOCALAPPDATA=str(self.root)), \
                patch.object(self.controller, '_prepare') as prepare, \
                patch('tools.diagnostics.assistant_control.subprocess.Popen') as launch:
            for mode, flag in [('capture', True), ('observe', True), ('run', 'false'), ('run', 1)]:
                with self.subTest(mode=mode, flag=flag), self.assertRaisesRegex(ValueError, 'include_timed_dailies'):
                    self.controller.command(dict(command='start', mode=mode, include_timed_dailies=flag))
            with self.assertRaisesRegex(ValueError, 'settings-v2'):
                self.controller.start('run', include_timed_dailies=True)
            for changes in [dict(Index=0), dict(Folder=str(self.root / 'other')), dict(DailyEnabled='false'),
                            dict(DailyTasks='house'), dict(PetFeedReward='invalid')]:
                self._timed_settings(**changes)
                with self.subTest(changes=changes), self.assertRaises(ValueError):
                    self.controller.start('run', include_timed_dailies=True)
            self.controller.index = 2
            with self.assertRaisesRegex(ValueError, 'profile'):
                self.controller.start('run', include_timed_dailies=True)
            prepare.assert_not_called()
            launch.assert_not_called()
            self.assertIsNone(self.controller.thread)

    def test_mixed_task_options_are_cleared_on_the_next_start(self):
        self.controller.worker = self.root/'Ninja3Worker.EXE'
        for enabled in (True,False):
            process = SimpleNamespace(pid=123,poll=lambda:0,wait=lambda **kwargs:0,
                                      stdin=StringIO(),stdout=StringIO(),stderr=StringIO())
            options=(dict(activity_enabled=True,activity_mode='continuous',weekend_enabled=True,
                          weekend_mode='25',xumi_enabled=True,daily_tasks=['rank','bounty','rank']) if enabled else {})
            with self.subTest(enabled=enabled),patch.object(self.controller,'_prepare'), \
                    patch('tools.diagnostics.assistant_control.subprocess.Popen',return_value=process) as launch:
                self.controller.start('run',**options)
                self.wait_state('stopped')
                self.controller.thread.join(timeout=3)
            state=self.controller.status()
            command=launch.call_args.args[0]
            self.assertEqual(state['weekend_enabled'],enabled)
            self.assertEqual(state['xumi_enabled'],enabled)
            self.assertEqual(state['daily_tasks'],['rank','bounty'] if enabled else [])
            self.assertEqual(state['bounty_grade'],'D' if enabled else None)
            if enabled:
                self.assertEqual(command[-11:],['--weekend-enabled','--weekend-mode','25',
                                              '--weekend-activity','multiplayer','--xumi-enabled',
                                              '--daily-tasks','rank','bounty','--bounty-grade','D'])
            else:
                self.assertNotIn('--daily-tasks',command)
                self.assertNotIn('--weekend-enabled',command)
                self.assertNotIn('--xumi-enabled',command)
                self.assertNotIn('--bounty-grade',command)

    def test_xumi_json_starts_without_daily_chores_and_rejects_invalid_modes(self):
        self.controller.worker = self.root/'Ninja3Worker.EXE'
        process = SimpleNamespace(pid=123,poll=lambda:0,wait=lambda **kwargs:0,
                                  stdin=StringIO(),stdout=StringIO(),stderr=StringIO())
        with patch.object(self.controller,'_prepare') as prepare, \
                patch('tools.diagnostics.assistant_control.subprocess.Popen',return_value=process) as launch:
            for mode, enabled in (('hayabusa',True),('observe',True),('run','false')):
                with self.subTest(mode=mode, enabled=enabled), self.assertRaises(ValueError):
                    self.controller.command({'command':'start','mode':mode,'xumi_enabled':enabled})
            prepare.assert_not_called()
            launch.assert_not_called()
            self.controller.command({'command':'start','mode':'run','xumi_enabled':True})
            self.wait_state('stopped')
        command = launch.call_args.args[0]
        self.assertEqual(command, [str(self.controller.worker),'--mode','run','--folder',
                                   str(self.root.resolve()),'--index','1','--xumi-enabled'])
        self.assertTrue(self.controller.status()['xumi_enabled'])
        self.assertEqual(self.controller.status()['daily_tasks'],[])

    def test_invalid_daily_or_weekend_requests_never_prepare_or_start(self):
        invalid=[dict(mode='run',daily_tasks='monthly'),dict(mode='run',daily_tasks=['unknown']),
                 dict(mode='run',daily_tasks=[[]]),dict(mode='run',daily_tasks=None),
                 dict(mode='observe',daily_tasks=['rank']),dict(mode='hayabusa',weekend_enabled=True),
                 dict(mode='run',weekend_enabled='false'),dict(mode='run',weekend_mode='continuous'),
                 dict(mode='run',weekend_enabled=True,weekend_activity='oni',weekend_mode='4'),
                 dict(mode='run',bounty_grade='A'),dict(mode='run',daily_tasks=['rank'],bounty_grade='A'),
                 dict(mode='run',daily_tasks=['bounty'],bounty_grade='S'),
                 dict(mode='run',daily_tasks=['bounty_s'],bounty_active_invite='false'),
                 dict(mode='run',daily_tasks=['rank'],bounty_passive_invite=False),
                 dict(mode='run',daily_tasks=['rank'],pet_feed_reward='coins'),
                 dict(mode='run',daily_tasks=['pet_feed'],pet_feed_reward='other')]
        with patch.object(self.controller,'_prepare') as prepare, \
                patch('tools.diagnostics.assistant_control.subprocess.Popen') as launch:
            for options in invalid:
                with self.subTest(options=options),self.assertRaises(ValueError):
                    self.controller.start(**options)
            prepare.assert_not_called()
            launch.assert_not_called()
        self.assertIsNone(self.controller.thread)
        self.assertEqual(self.controller.status()['state'],'idle')

    def test_exit_stops_only_the_owned_worker_and_can_restart_after_stop(self):
        with patch.object(self.controller, '_prepare'):
            self.controller.start()
            self.wait_state('running')
            first = self.controller.process
            self.controller.command({'command': 'exit'})
            self.assertIsNotNone(first.poll())
            self.controller.start('run')
            self.wait_state('running')
            self.assertNotEqual(self.controller.process.pid, first.pid)
            self.controller.stop()

    def test_idle_screenshot_runs_capture_only_worker_and_preserves_png(self):
        path = self.root/'capture.png'
        bgr = np.full((720, 1280, 3), (0, 128, 255), dtype=np.uint8)
        png = cv2.imencode('.png', bgr)[1].tobytes()
        event = {'event': 'screenshot', 'value': base64.b64encode(png).decode()}
        controller = AssistantController(self.root, 1)
        with patch('tools.diagnostics.assistant_control.subprocess.run',
                   return_value=SimpleNamespace(returncode=0, stdout=json.dumps(event))) as run:
            result = controller.screenshot(path)
        self.assertEqual(run.call_args.args[0], [str(controller.worker), '--mode', 'screenshot',
                                                '--folder', str(self.root), '--index', '1'])
        self.assertEqual(path.read_bytes(), png)
        self.assertEqual((result['width'], result['height']), (1280, 720))
        np.testing.assert_array_equal(cv2.imread(str(path))[0, 0], (0, 128, 255))
        with self.assertRaises(FileExistsError):
            self.controller.screenshot(path)

    def test_running_worker_returns_screenshot_over_its_existing_command_stream(self):
        self.controller.worker = self.root/'Ninja3Worker.exe'
        self.controller.process = SimpleNamespace(pid=123, poll=lambda: None)
        self.controller.state = 'running'
        png = cv2.imencode('.png', np.zeros((720, 1280, 3), np.uint8))[1].tobytes()
        with patch.object(self.controller, '_send', side_effect=lambda command: self.controller._event(
                {'event': command, 'value': base64.b64encode(png).decode()})) as send, \
                patch('tools.diagnostics.assistant_control.subprocess.run') as run:
            path = self.root/'active.png'
            self.controller.screenshot(path)
            send.assert_called_once_with('screenshot')
            run.assert_not_called()
        self.assertEqual(path.read_bytes(), png)
        self.assertEqual(self.controller.status()['recent_events'], [])

    def test_page_captures_and_reports_named_controls_without_acquiring_input(self):
        frame = np.zeros((720, 1280, 3), np.uint8)

        def observe(image, generation, captured_at):
            self.assertIs(image, frame)
            return PageObservation('game.home', image, generation, captured_at, {
                'open_rank': PageAction('open_rank', (100, 100)),
                'open_hall': PageAction('open_hall', (200, 200)),
            })

        with patch('ninja3_assistant.game_ui.live.MuMu') as sdk, \
                patch('ninja3_assistant.game_ui.live.MenuVision') as vision, \
                patch('ninja3_assistant.game_ui.live.input_owner') as owner, \
                patch('ninja3_assistant.game_ui.live.create_native_touch') as input_driver, \
                patch.object(self.controller, '_prepare') as prepare:
            sdk.return_value.capture.return_value = frame
            vision.return_value.side_effect = observe
            result = self.controller.command({'command': 'page'})
            sdk.assert_called_once_with(str(self.root.resolve()), 1)
            sdk.return_value.capture.assert_called_once_with()
            sdk.return_value.close.assert_called_once_with()
            sdk.return_value.tap.assert_not_called()
            owner.assert_not_called()
            input_driver.assert_not_called()
            prepare.assert_not_called()
        self.assertEqual(result, {'page': 'game.home', 'controls': ['open_hall', 'open_rank'], 'blocking': False})
        self.assertEqual(self.controller.status()['state'], 'idle')

    def test_navigation_rejects_an_active_or_paused_worker(self):
        with patch.object(self.controller, '_prepare'), \
                patch('ninja3_assistant.game_ui.live.navigate_game') as navigate:
            self.controller.start('observe')
            self.wait_state('running')
            with self.assertRaisesRegex(RuntimeError, 'already active'):
                self.controller.command({'command': 'navigate', 'page': 'game.home'})
            self.controller.pause()
            self.assertEqual(self.controller.status()['state'], 'paused')
            with self.assertRaisesRegex(RuntimeError, 'already active'):
                self.controller.command({'command': 'navigate', 'page': 'game.home'})
            navigate.assert_not_called()
            self.assertEqual(self.controller.stop()['state'], 'stopped')

    def test_navigation_owns_the_command_slot_and_reports_the_confirmed_route(self):
        entered, release = threading.Event(), threading.Event()

        def navigate(folder, index, control, target):
            entered.set()
            if not release.wait(3):
                raise RuntimeError('test navigation timed out')
            return NavigationResult('arrived', target, (NavigationStep('game.home', 'open_hall', target),))

        with patch('ninja3_assistant.game_ui.live.navigate_game', side_effect=navigate) as route:
            try:
                accepted = self.controller.command({'command': 'navigate', 'page': 'game.hall'})
                self.assertTrue(entered.wait(3))
                self.assertEqual((accepted['state'], accepted['navigation']['status']), ('running', 'running'))
                with self.assertRaisesRegex(RuntimeError, 'already active'):
                    self.controller.start()
                with self.assertRaisesRegex(RuntimeError, 'already active'):
                    self.controller.navigate('game.home')
                with self.assertRaisesRegex(RuntimeError, 'stopped with stop'):
                    self.controller.pause()
                self.assertIsNone(self.controller.status()['worker_pid'])
            finally:
                release.set()
            self.wait_state('stopped')
            self.controller.thread.join(3)
        folder, index, control, target = route.call_args.args
        self.assertEqual((folder, index, target), (str(self.root.resolve()), 1, 'game.hall'))
        self.assertFalse(control.stop.is_set())
        self.assertEqual(self.controller.status()['navigation'], {
            'target': 'game.hall', 'status': 'arrived', 'page': 'game.hall',
            'steps': ({'source': 'game.home', 'action': 'open_hall', 'expected': 'game.hall'},),
        })

    def test_stop_and_exit_cancel_navigation_and_join_the_owner(self):
        for command in ('stop', 'exit'):
            entered = threading.Event()

            def navigate(folder, index, control, target):
                entered.set()
                if not control.stop.wait(3):
                    raise RuntimeError('navigation cancellation was not received')
                return NavigationResult('stopped', 'game.home')

            with self.subTest(command=command), \
                    patch('ninja3_assistant.game_ui.live.navigate_game', side_effect=navigate):
                self.controller.navigate('game.hall')
                self.assertTrue(entered.wait(3))
                status = self.controller.command({'command': command})
                self.assertEqual((status['state'], status['navigation']['status']), ('stopped', 'stopped'))
                self.assertFalse(self.controller.thread.is_alive())

    def test_invalid_navigation_target_does_not_connect_or_acquire_input(self):
        with patch('ninja3_assistant.game_ui.live.navigate_game') as navigate, \
                patch('ninja3_assistant.game_ui.live.MuMu') as device, \
                patch('ninja3_assistant.game_ui.live.input_owner') as owner:
            for target in (None, [], '', 'missing.page'):
                with self.subTest(target=target), self.assertRaisesRegex(ValueError, 'unknown navigation page'):
                    self.controller.command({'command': 'navigate', 'page': target})
            navigate.assert_not_called()
            device.assert_not_called()
            owner.assert_not_called()
        self.assertIsNone(self.controller.thread)
        self.assertEqual(self.controller.status()['state'], 'idle')

    def test_hide_and_launch_target_only_the_selected_instance(self):
        with patch.object(self.controller, '_manager', return_value={}) as manager:
            self.controller.hide()
            manager.assert_called_once_with('control', '--vmindex', '1', 'hide_window')
        cold = {'is_process_started': False, 'is_android_started': False}
        booting = {'is_process_started': True, 'is_android_started': False}
        ready = {'is_process_started': True, 'is_android_started': True}
        with patch.object(self.controller, '_manager', side_effect=[cold, {}, RuntimeError('window pending'),
                                                                   booting, {}, ready, {}]) as manager, \
                patch('tools.diagnostics.assistant_control.time.sleep'):
            self.assertTrue(self.controller.launch(hide_game_window=True)['is_android_started'])
            self.assertEqual(manager.call_args_list[1].args, ('control', '--vmindex', '1', 'launch'))
            self.assertEqual(manager.call_args_list[2].args, ('control', '--vmindex', '1', 'hide_window'))
            self.assertEqual(manager.call_args_list[4].args, ('control', '--vmindex', '1', 'hide_window'))
            self.assertEqual(manager.call_args_list[-1].args, ('control', '--vmindex', '1', 'hide_window'))

    def test_launch_keeps_window_visible_by_default(self):
        ready = {'is_process_started':True,'is_android_started':True}
        with patch.object(self.controller,'_manager',side_effect=[ready,{}]) as manager:
            self.controller.launch()
        self.assertEqual(manager.call_args_list[-1].args,('control','--vmindex','1','show_window'))

    def test_window_preference_reaches_worker_and_is_reported(self):
        self.controller.worker = self.root/'Ninja3Worker.EXE'
        process = SimpleNamespace(pid=123,poll=lambda:0,wait=lambda **kw:0,
                                  stdin=StringIO(),stdout=StringIO(),stderr=StringIO())
        with patch.object(self.controller,'_prepare'),patch('tools.diagnostics.assistant_control.subprocess.Popen',return_value=process) as launch:
            self.controller.start('run',hide_game_window=True)
            self.wait_state('stopped')
        self.assertIn('--hide-game-window',launch.call_args.args[0])
        self.assertTrue(self.controller.status()['hide_game_window'])

    def test_cold_launch_timeout_is_bounded_and_reports_the_last_startup_state(self):
        clock = SimpleNamespace(value=0.)
        def manager(*arguments, **kwargs):
            return {'is_process_started': True, 'is_android_started': False} if arguments[0] == 'info' else {}
        def sleep(seconds):
            clock.value += seconds
        with patch.object(self.controller, '_manager', side_effect=manager), \
                patch('tools.diagnostics.assistant_control.time.monotonic', side_effect=lambda: clock.value), \
                patch('tools.diagnostics.assistant_control.time.sleep', side_effect=sleep):
            with self.assertRaisesRegex(RuntimeError, '60 seconds.*"is_android_started": false'):
                self.controller.launch()
        self.assertEqual(clock.value, 60.)

    def test_launch_client_timeout_covers_startup_wait_without_changing_other_commands(self):
        for command, timeout in (('launch', 75), ('status', 30)):
            with self.subTest(command=command), \
                    patch.object(sys, 'argv', ['assistant_control.py', '--command', command]), \
                    patch('tools.diagnostics.assistant_control.urlopen', return_value=BytesIO(b'{"ok":true}')) as request, \
                    redirect_stdout(StringIO()):
                self.assertEqual(main(), 0)
            self.assertEqual(request.call_args.kwargs['timeout'], timeout)

    def test_start_cli_serializes_activity_options_without_connecting_to_emulator(self):
        with patch.object(sys, 'argv', ['assistant_control.py', '--command', 'start', '--mode', 'run',
                                       '--activity-enabled', '--activity-mode', 'continuous']), \
                patch('tools.diagnostics.assistant_control.urlopen', return_value=BytesIO(b'{"ok":true}')) as request, \
                redirect_stdout(StringIO()):
            self.assertEqual(main(), 0)
        message = json.loads(request.call_args.args[0].data)
        self.assertEqual(message, {'command': 'start', 'mode': 'run',
                                  'activity_enabled': True, 'activity_mode': 'continuous'})

    def test_start_cli_serializes_daily_and_limited_event_selection(self):
        with patch.object(sys,'argv',['assistant_control.py','--command','start','--mode','run',
                     '--daily-tasks','monthly','bounty','rank','--bounty-grade','B',
                     '--no-bounty-passive-invite',
                     '--weekend-enabled','--weekend-mode','25','--xumi-enabled']), \
                patch('tools.diagnostics.assistant_control.urlopen',return_value=BytesIO(b'{"ok":true}')) as request, \
                redirect_stdout(StringIO()):
            self.assertEqual(main(),0)
        self.assertEqual(json.loads(request.call_args.args[0].data),{
            'command':'start','mode':'run','activity_enabled':False,'activity_mode':'daily',
            'daily_tasks':['monthly','bounty','rank'],'bounty_grade':'B',
            'bounty_passive_invite':False,
            'weekend_enabled':True,'weekend_mode':'25','weekend_activity':'multiplayer',
            'xumi_enabled':True})

    def test_bounty_squad_cli_serializes_only_the_requested_selection(self):
        for squad in (0, 1, 20):
            with self.subTest(squad=squad), \
                    patch.object(sys,'argv',['assistant_control.py','--command','start','--mode','run',
                                            '--bounty-squad',str(squad)]), \
                    patch('tools.diagnostics.assistant_control.urlopen',return_value=BytesIO(b'{"ok":true}')) as request, \
                    redirect_stdout(StringIO()):
                self.assertEqual(main(), 0)
            expected = {'command':'start','mode':'run','activity_enabled':False,'activity_mode':'daily'}
            if squad:
                expected['bounty_squad'] = squad
            self.assertEqual(json.loads(request.call_args.args[0].data), expected)

    def test_start_cli_serializes_brawl_and_independent_weekend_squad(self):
        with patch.object(sys, 'argv', ['assistant_control.py', '--command', 'start', '--mode', 'run',
                                       '--weekend-enabled', '--weekend-activity', 'brawl',
                                       '--weekend-mode', 'silver',
                                       '--weekend-squad', '4', '--bounty-squad', '2']), \
                patch('tools.diagnostics.assistant_control.urlopen', return_value=BytesIO(b'{"ok":true}')) as request, \
                redirect_stdout(StringIO()):
            self.assertEqual(main(), 0)
        self.assertEqual(json.loads(request.call_args.args[0].data), {
            'command': 'start', 'mode': 'run', 'activity_enabled': False, 'activity_mode': 'daily',
            'weekend_enabled': True, 'weekend_mode': 'silver', 'weekend_activity': 'brawl',
            'weekend_squad': 4, 'bounty_squad': 2})

    def test_invalid_bounty_squad_cli_does_not_issue_a_request(self):
        for arguments in (['--command','start','--mode','run','--bounty-squad','-1'],
                          ['--command','start','--mode','run','--bounty-squad','21'],
                          ['--command','start','--mode','run','--bounty-squad','1.0'],
                          ['--command','start','--mode','run','--bounty-squad','true'],
                          ['--command','status','--bounty-squad','1']):
            with self.subTest(arguments=arguments), patch.object(sys,'argv',['assistant_control.py',*arguments]), \
                    patch('tools.diagnostics.assistant_control.urlopen') as request, \
                    patch('sys.stderr',StringIO()), self.assertRaises(SystemExit) as error:
                main()
            self.assertEqual(error.exception.code, 2)
            request.assert_not_called()

    def test_daily_cli_validation_does_not_issue_a_request(self):
        for arguments in (['--command','start','--mode','observe','--daily-tasks','rank'],
                          ['--command','status','--daily-tasks','rank'],
                          ['--command','start','--mode','capture','--include-timed-dailies'],
                          ['--command','status','--include-timed-dailies'],
                          ['--command','start','--mode','run','--weekend-enabled','--weekend-activity','oni',
                           '--weekend-mode','unlimited'],
                          ['--command','start','--mode','observe','--xumi-enabled'],
                          ['--command','status','--xumi-enabled'],
                          ['--command','start','--mode','observe','--family-abyss-enabled'],
                          ['--command','start','--mode','run','--abyss-enabled','--abyss-card-floor','1'],
                          ['--command','status','--family-abyss-enabled'],
                          ['--command','start','--mode','run','--bounty-grade','A'],
                          ['--command','start','--mode','run','--no-bounty-active-invite'],
                          ['--command','start','--mode','run','--daily-tasks','unknown']):
            with self.subTest(arguments=arguments),patch.object(sys,'argv',['assistant_control.py',*arguments]), \
                    patch('tools.diagnostics.assistant_control.urlopen') as request, \
                    patch('sys.stderr',StringIO()),self.assertRaises(SystemExit) as error:
                main()
            self.assertEqual(error.exception.code,2)
            request.assert_not_called()

    def test_preparation_failure_is_visible_and_never_spawns_a_worker(self):
        with patch.object(self.controller, '_prepare', side_effect=RuntimeError('network unavailable')):
            self.controller.start()
            self.wait_state('error')
        self.assertEqual(self.controller.status()['error'], 'network unavailable')
        self.assertIsNone(self.controller.process)

    def test_local_http_commands_and_browser_origin_rejection(self):
        server = ControlServer(self.controller, 0)
        thread = threading.Thread(target=server.serve_forever, kwargs={'poll_interval': .01}, daemon=True)
        thread.start()
        try:
            def request(command, origin=None):
                headers = {'Content-Type': 'application/json'}
                if origin:
                    headers['Origin'] = origin
                return Request(f'http://127.0.0.1:{server.server_port}/command',
                               data=json.dumps({'id': 4, 'command': command}).encode(), headers=headers)
            with urlopen(request('status'), timeout=3) as response:
                payload = json.load(response)
            self.assertEqual(payload['id'], 4)
            self.assertEqual(payload['result']['state'], 'idle')
            with self.assertRaises(HTTPError) as error:
                urlopen(request('start', 'https://example.com'), timeout=3)
            self.assertEqual(error.exception.code, 400)
            self.assertIsNone(self.controller.process)
        finally:
            server.shutdown()
            thread.join(timeout=3)
            server.server_close()


if __name__ == '__main__':
    unittest.main()
