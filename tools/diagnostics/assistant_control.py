"""Headless JSON-lines control of the existing assistant worker and MuMu SDK.

Run with --folder and --index, then send {"id":1,"command":"status"} on stdin.
Use --serve for a 127.0.0.1 endpoint and --command for separate CLI requests.
start modes are hayabusa (inputs), observe (Hayabusa observation), capture
(continuous generic observation, no inputs), and run (normal assistant).
For long run-mode sessions, --include-timed-dailies keeps the server instance's
selected house, pet_feed and village tasks. Explicit reward options take priority.
"""
import argparse
import base64
from collections import deque
from concurrent.futures import Future
from dataclasses import asdict
from datetime import date
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import subprocess
import struct
import sys
import threading
import time
from urllib.request import Request, urlopen

from ninja3_assistant.activities.daily import CHORES, DEFAULT_PET_FEED_REWARD, PET_FEED_REWARDS
from ninja3_assistant.paths import project_root, published_worker


ROOT = project_root()
BOUNTY_TASKS = {'bounty', 'bounty_s', 'bounty_order'}
WORKER_DAILY_CHOICES = (*CHORES, 'arena_gale', 'budo', 'bounty_order', 'warm_snow', 'warm_snow_multi')
TIMED_DAILIES = ('house', 'pet_feed', 'village')
WEEKEND_MODES = ('daily', 'silver', 'unlimited', *(str(n) for n in range(4, 26)))
WEEKEND_ACTIVITIES = ('multiplayer', 'samescreen', 'oni', 'brawl')
ABYSS_DEFAULTS = dict(abyss_squad=0, abyss_first_relay=0, abyss_second_relay=0,
                      abyss_card_floor=1, abyss_percent_mode='remaining', abyss_percent_value=2,
                      abyss_paid_relay_date=None)
CAPTURE_FPS_DEFAULTS = dict(work_fps=1, regional_watch_fps=20, combat_fps=60)


def weekend_rotation_option(value):
    seen = set()
    for option in value.split(',') if isinstance(value, str) else ('',):
        activity, _, goal = option.partition('=')
        if (activity not in WEEKEND_ACTIVITIES or activity in seen or goal not in WEEKEND_MODES or
                activity == 'oni' and goal != 'daily' or goal == 'silver' and activity != 'brawl'):
            raise ValueError('weekend_rotation needs distinct activity=goal pairs')
        seen.add(activity)
    return value


def read_timed_dailies(folder, index: int) -> tuple[list[str], str | None]:
    """Read only the timed chores selected for this WinUI instance, never global defaults."""
    if type(index) is not int or index < 0:
        raise ValueError('invalid instance index for timed dailies')
    local = os.environ.get('LOCALAPPDATA')
    if not local:
        raise ValueError('LOCALAPPDATA is required to locate settings-v2.json')
    path = Path(local) / 'Ninja3Assistant' / 'settings-v2.json'
    try:
        document = json.loads(path.read_text(encoding='utf-8-sig'))
    except (OSError, ValueError) as error:
        raise ValueError('cannot read timed dailies from settings-v2.json') from error
    if not isinstance(document, dict) or document.get('Version') != 2:
        raise ValueError('unsupported settings-v2.json version')
    settings = document.get('Settings')
    profiles = settings.get('InstanceProfiles') if isinstance(settings, dict) else None
    if not isinstance(profiles, dict):
        raise ValueError('missing instance profiles in settings-v2.json')
    # Match WinUI's full path (without its trailing separator) + "|" + index, case-insensitively.
    target = os.path.abspath(folder).lower()
    key = f'{target}|{index}'
    matches = [name for name in profiles if name.lower() == key]
    if len(matches) != 1:
        raise ValueError(f'missing or ambiguous timed daily profile for instance {index}')
    profile = profiles[matches[0]]
    if (not isinstance(profile, dict) or type(profile.get('Index')) is not int or profile['Index'] != index or
            not isinstance(profile.get('Folder'), str) or not profile['Folder'] or
            os.path.abspath(profile['Folder']).lower() != target):
        raise ValueError(f'timed daily profile does not match instance {index}')
    if type(profile.get('DailyEnabled')) is not bool:
        raise ValueError('invalid DailyEnabled in instance profile')
    if not profile['DailyEnabled']:
        return [], None
    tasks = profile.get('DailyTasks')
    if not isinstance(tasks, list) or not all(isinstance(task, str) for task in tasks):
        raise ValueError('invalid DailyTasks in instance profile')
    selected = [task for task in TIMED_DAILIES if task in tasks]
    if 'pet_feed' not in selected:
        return selected, None
    reward = profile.get('PetFeedReward', DEFAULT_PET_FEED_REWARD)
    if not isinstance(reward, str) or reward not in PET_FEED_REWARDS:
        raise ValueError('invalid PetFeedReward in instance profile')
    return selected, reward


class AssistantController:
    def __init__(self, folder, index, *, python=None, worker=None, emit=None):
        if index < 0:
            raise ValueError('instance index must not be negative')
        self.folder, self.index = Path(folder).resolve(), index
        self.python = python or sys.executable
        self.worker = Path(worker).resolve() if worker is not None else published_worker()
        self.emit = emit or (lambda value: None)
        self.lock = threading.Condition(threading.RLock())
        self.process = self.thread = self.preparing = None
        self.stop_requested = threading.Event()
        self.paused = False
        self.state, self.mode = 'idle', None
        self.boss_profile, self.observe_only, self.boss_strategy_version = None, False, None
        self.start_training = False
        self.survival_training = False
        self.activity_enabled, self.activity_mode = False, 'daily'
        self.weekend_enabled, self.weekend_mode, self.weekend_activity = False, 'daily', 'multiplayer'
        self.weekend_rotation = None
        self.weekend_squad = 0
        self.xumi_enabled = False
        self.reverse_bounty_enabled = False
        self.join_interval_ms = 30
        self.abyss_enabled = False
        self.family_abyss_enabled = False
        self.family_war_enabled = self.family_war_autofill = self.family_boss_help = False
        self.family_abyss_settings = ABYSS_DEFAULTS.copy()
        self.auto_reconnect = True
        self.capture_fps = CAPTURE_FPS_DEFAULTS.copy()
        self.daily_tasks, self.bounty_grade = [], None
        self.include_timed_dailies = False
        self.bounty_squad = 0
        self.bounty_active_invite = self.bounty_passive_invite = True
        self.bounty_alt_name = None
        self.pet_feed_reward = None
        self.hide_game_window = False
        self.last_status = self.backend = self.error = None
        self.metrics, self.events = {}, deque(maxlen=30)
        self.navigation = None
        self.snapshot = None

    def status(self):
        with self.lock:
            return {'state': self.state, 'mode': self.mode, 'folder': str(self.folder), 'index': self.index,
                    'worker': str(self.worker), 'boss_profile': self.boss_profile, 'observe_only': self.observe_only,
                    'boss_strategy_version': self.boss_strategy_version, 'start_training': self.start_training,
                    'survival_training': self.survival_training,
                    'activity_enabled': self.activity_enabled, 'activity_mode': self.activity_mode,
                    'weekend_enabled': self.weekend_enabled, 'weekend_mode': self.weekend_mode,
                    'weekend_activity': self.weekend_activity,
                    'weekend_rotation': self.weekend_rotation,
                    'weekend_squad': self.weekend_squad,
                    'xumi_enabled': self.xumi_enabled,
                    'reverse_bounty_enabled': self.reverse_bounty_enabled,
                    'join_interval_ms': self.join_interval_ms,
                    'abyss_enabled': self.abyss_enabled,
                    'family_abyss_enabled': self.family_abyss_enabled, **self.family_abyss_settings,
                    'family_war_enabled': self.family_war_enabled, 'family_war_autofill': self.family_war_autofill,
                    'family_boss_help': self.family_boss_help,
                    'auto_reconnect': self.auto_reconnect,
                    **self.capture_fps,
                    'daily_tasks':list(self.daily_tasks), 'bounty_grade':self.bounty_grade,
                    'include_timed_dailies': self.include_timed_dailies,
                    'bounty_squad':self.bounty_squad,
                    'bounty_active_invite':self.bounty_active_invite,
                    'bounty_alt_name':self.bounty_alt_name,
                    'bounty_passive_invite':self.bounty_passive_invite,
                    'pet_feed_reward':self.pet_feed_reward,
                    'hide_game_window':self.hide_game_window,
                    'worker_pid': self.process.pid if self.process is not None and self.process.poll() is None else None,
                    'status': self.last_status, 'backend': self.backend, 'metrics': dict(self.metrics),
                    'error': self.error, 'recent_events': list(self.events),
                    'navigation': dict(self.navigation) if self.navigation is not None else None}

    def _event(self, event):
        with self.lock:
            kind, value = event.get('event'), event.get('value')
            if self.snapshot is not None and kind in ('screenshot', 'command_error'):
                if kind == 'screenshot':
                    self.snapshot.set_result(value)
                else:
                    self.snapshot.set_exception(RuntimeError(str(value)))
                self.snapshot = None
                return
            self.events.append(event)
            if kind == 'state' and self.state != 'stopping':
                self.state = value
            elif kind == 'status':
                self.last_status = value
            elif kind == 'backend':
                self.backend = value
            elif kind == 'metrics':
                self.metrics = value
            elif kind == 'error':
                self.error = str(value)
            self.lock.notify_all()
        self.emit({'event': 'worker', 'value': event})

    def _manager(self, *arguments, timeout=10):
        result = subprocess.run([str(self.folder/'nx_main/MuMuManager.exe'), *arguments],
            capture_output=True, encoding='utf-8-sig', errors='replace', timeout=timeout,
            creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        payload = json.loads(result.stdout)
        if result.returncode or payload.get('errcode', 0) or payload.get('error_code', 0):
            raise RuntimeError('MuMu command failed: '+str(payload))
        return payload

    def hide(self):
        return self._manager('control', '--vmindex', str(self.index), 'hide_window')

    def launch(self,hide_game_window=False):
        deadline = time.monotonic()+60
        info = {}

        def remaining():
            seconds = deadline-time.monotonic()
            if seconds <= 0:
                raise RuntimeError('MuMu launch timed out after 60 seconds: '+json.dumps({
                    'is_process_started': info.get('is_process_started', False),
                    'is_android_started': info.get('is_android_started', False)}))
            return seconds

        def call(*arguments):
            return self._manager(*arguments, timeout=min(10, remaining()))

        info = call('info', '--vmindex', str(self.index))
        if not info.get('is_process_started'):
            call('control', '--vmindex', str(self.index), 'launch')
        while not (info.get('is_process_started') and info.get('is_android_started')):
            if hide_game_window:
                try:
                    call('control', '--vmindex', str(self.index), 'hide_window')
                except RuntimeError:
                    pass
            time.sleep(min(.5, remaining()))
            info = call('info', '--vmindex', str(self.index))
        call('control', '--vmindex', str(self.index), 'hide_window' if hide_game_window else 'show_window')
        return info

    def start(self, mode='hayabusa', *, activity_enabled=False, activity_mode='daily',hide_game_window=False,
              weekend_enabled=False, weekend_mode='daily', weekend_activity='multiplayer', weekend_rotation=None, weekend_squad=0,
              xumi_enabled=False, reverse_bounty_enabled=False, daily_tasks=(), include_timed_dailies=False,
              join_interval_ms=30, auto_reconnect=True,
              bounty_grade=None, bounty_squad=0, pet_feed_reward=None,
              bounty_active_invite=True, bounty_passive_invite=True, bounty_alt_name=None,
              abyss_enabled=False,
              family_abyss_enabled=False, family_abyss_settings=None, family_war_enabled=False,
              family_war_autofill=False, family_boss_help=False, boss_profile=None, observe_only=False, boss_strategy_version=None,
              start_training=False, survival_training=False, work_fps=CAPTURE_FPS_DEFAULTS['work_fps'],
              regional_watch_fps=CAPTURE_FPS_DEFAULTS['regional_watch_fps'],
              combat_fps=CAPTURE_FPS_DEFAULTS['combat_fps']):
        if mode not in ('hayabusa', 'observe', 'capture', 'run', 'boss-profile'):
            raise ValueError('mode must be hayabusa, observe, capture, run, or boss-profile')
        if type(start_training) is not bool or (start_training and (mode not in ('hayabusa', 'boss-profile') or observe_only)):
            raise ValueError('start_training requires hayabusa or active boss-profile mode')
        if type(survival_training) is not bool or survival_training and (mode != 'hayabusa' or not start_training):
            raise ValueError('survival_training requires hayabusa mode and start_training')
        capture_fps = dict(work_fps=work_fps, regional_watch_fps=regional_watch_fps, combat_fps=combat_fps)
        for key, value in capture_fps.items():
            if type(value) is not int or not 1 <= value <= 60:
                raise ValueError(f'{key} requires an integer from 1 to 60')
        if mode != 'run' and capture_fps != CAPTURE_FPS_DEFAULTS:
            raise ValueError('capture FPS options require run mode')
        if type(auto_reconnect) is not bool or (not auto_reconnect and mode != 'run'):
            raise ValueError('auto_reconnect must be a boolean and can only be disabled in run mode')
        if type(observe_only) is not bool or (observe_only and mode != 'boss-profile'):
            raise ValueError('observe_only is available only in boss-profile mode')
        if boss_strategy_version is not None and (mode != 'boss-profile' or
                not isinstance(boss_strategy_version, str) or not boss_strategy_version):
            raise ValueError('boss_strategy_version requires boss-profile mode and a nonempty version')
        if mode == 'boss-profile':
            if not isinstance(boss_profile, str) or not Path(boss_profile).is_file():
                raise ValueError('boss-profile requires an existing boss_profile JSON file')
            boss_profile = str(Path(boss_profile).resolve())
        elif boss_profile is not None:
            raise ValueError('boss_profile is available only in boss-profile mode')
        if not isinstance(activity_enabled, bool):
            raise ValueError('activity_enabled must be a boolean')
        if not isinstance(hide_game_window,bool):
            raise ValueError('hide_game_window must be a boolean')
        if activity_mode not in ('daily', 'continuous'):
            raise ValueError('activity_mode must be daily or continuous')
        if activity_enabled and mode != 'run':
            raise ValueError('activity is available only in run mode')
        if not isinstance(weekend_enabled,bool):
            raise ValueError('weekend_enabled must be a boolean')
        if weekend_rotation is not None:
            weekend_rotation_option(weekend_rotation)
            if (weekend_mode, weekend_activity) != ('daily', 'multiplayer'):
                raise ValueError('weekend_rotation cannot be combined with a fixed activity or goal')
            weekend_enabled = True
        if weekend_mode not in WEEKEND_MODES or weekend_mode == 'silver' and weekend_activity != 'brawl':
            raise ValueError('weekend_mode must be a match count 4..25, unlimited, daily, or silver for brawl')
        if weekend_activity not in WEEKEND_ACTIVITIES:
            raise ValueError('weekend_activity must be multiplayer, samescreen, oni, or brawl')
        if weekend_enabled and weekend_activity == 'oni' and weekend_mode != 'daily':
            raise ValueError('oni requires weekend_mode daily')
        if weekend_enabled and mode != 'run':
            raise ValueError('weekend is available only in run mode')
        if (type(weekend_squad) is not int or not 0 <= weekend_squad <= 20 or
                weekend_squad and (mode != 'run' or not weekend_enabled)):
            raise ValueError('weekend_squad must be an integer from 0 to 20 and requires a weekend activity in run mode')
        if not isinstance(xumi_enabled, bool):
            raise ValueError('xumi_enabled must be a boolean')
        if xumi_enabled and mode != 'run':
            raise ValueError('xumi is available only in run mode')
        if type(reverse_bounty_enabled) is not bool or (reverse_bounty_enabled and mode != 'run'):
            raise ValueError('reverse_bounty_enabled must be a boolean and is available only in run mode')
        if (type(join_interval_ms) is not int or not 20 <= join_interval_ms <= 1000 or
                (join_interval_ms != 30 and mode != 'run')):
            raise ValueError('join_interval_ms must be an integer from 20 to 1000 and is available only in run mode')
        if not isinstance(abyss_enabled, bool):
            raise ValueError('abyss_enabled must be a boolean')
        if abyss_enabled and mode != 'run':
            raise ValueError('abyss is available only in run mode')
        if type(family_abyss_enabled) is not bool or (family_abyss_enabled and mode != 'run'):
            raise ValueError('family_abyss_enabled requires run mode')
        if any(type(value) is not bool or (value and mode != 'run')
               for value in (family_war_enabled, family_war_autofill, family_boss_help)):
            raise ValueError('family war switches must be booleans and require run mode')
        abyss = {**ABYSS_DEFAULTS, **(family_abyss_settings or {})}
        if abyss.keys() != ABYSS_DEFAULTS.keys() or (not family_abyss_enabled and family_abyss_settings):
            raise ValueError('invalid or inactive family abyss settings')
        for key, minimum, maximum in (('abyss_squad', 0, 20), ('abyss_first_relay', 0, 3),
                                      ('abyss_second_relay', 0, 3), ('abyss_card_floor', 1, 2**31-1),
                                      ('abyss_percent_value', 1, 2**31-1)):
            if type(abyss[key]) is not int or not minimum <= abyss[key] <= maximum:
                raise ValueError(f'{key} requires an integer from {minimum} to {maximum}')
        if abyss['abyss_first_relay'] and abyss['abyss_first_relay'] == abyss['abyss_second_relay']:
            raise ValueError('family abyss relay slots must be distinct')
        if not abyss['abyss_first_relay'] and abyss['abyss_second_relay']:
            raise ValueError('the second relay requires a first relay')
        if abyss['abyss_percent_mode'] not in ('floor', 'completed', 'remaining'):
            raise ValueError('unknown family abyss percent card condition')
        if (paid := abyss['abyss_paid_relay_date']) is not None:
            day = date.fromisoformat(paid) if isinstance(paid, str) else None
            if day is None or day.isoformat() != paid or day.weekday() != 4:
                raise ValueError('paid relays require a Friday in YYYY-MM-DD format')
        if not isinstance(daily_tasks,(list,tuple)) or any(
                not isinstance(kind,str) or kind not in WORKER_DAILY_CHOICES for kind in daily_tasks):
            raise ValueError('daily_tasks must be a list of known daily chores')
        if daily_tasks and mode != 'run':
            raise ValueError('daily chores are available only in run mode')
        if type(include_timed_dailies) is not bool or include_timed_dailies and mode != 'run':
            raise ValueError('include_timed_dailies must be a boolean and requires run mode')
        if include_timed_dailies:
            selected, reward = read_timed_dailies(self.folder, self.index)
            daily_tasks = [*daily_tasks, *selected]
            if pet_feed_reward is None:
                pet_feed_reward = reward
        if bounty_grade is not None and (bounty_grade not in ('D','C','B','A') or
                                        mode != 'run' or 'bounty' not in daily_tasks):
            raise ValueError('bounty_grade must be D, C, B, or A and requires the bounty daily task')
        if type(bounty_squad) is not int or not 0 <= bounty_squad <= 20:
            raise ValueError('bounty_squad must be an integer from 0 to 20')
        if mode in ('capture', 'boss-profile') and bounty_squad:
            raise ValueError('bounty_squad is unavailable in capture or boss-profile mode')
        if not isinstance(bounty_active_invite,bool) or not isinstance(bounty_passive_invite,bool):
            raise ValueError('bounty invitation options must be booleans')
        if not (bounty_active_invite and bounty_passive_invite) and not (
                mode == 'run' and BOUNTY_TASKS.intersection(daily_tasks)):
            raise ValueError('bounty invitation options require a bounty daily task in run mode')
        if bounty_alt_name is not None:
            if (not isinstance(bounty_alt_name, str) or not bounty_alt_name.strip() or '\x00' in bounty_alt_name or
                    mode != 'run' or not bounty_active_invite or not BOUNTY_TASKS.intersection(daily_tasks)):
                raise ValueError('bounty_alt_name requires active invitations and a bounty daily task in run mode')
            bounty_alt_name = bounty_alt_name.strip()
        if pet_feed_reward is not None and (not isinstance(pet_feed_reward,str) or
                                           pet_feed_reward not in PET_FEED_REWARDS or
                                           mode != 'run' or 'pet_feed' not in daily_tasks):
            raise ValueError('pet_feed_reward must be a known reward and requires the pet_feed daily task')
        with self.lock:
            if self.thread is not None and self.thread.is_alive():
                raise RuntimeError('an assistant worker is already active')
            self.stop_requested = threading.Event()
            self.process = self.preparing = None
            self.paused = False
            self.state, self.mode = 'starting', mode
            self.boss_profile, self.observe_only = boss_profile, observe_only
            self.boss_strategy_version = boss_strategy_version
            self.start_training = start_training
            self.survival_training = survival_training
            self.navigation = None
            self.activity_enabled, self.activity_mode = activity_enabled, activity_mode
            self.weekend_enabled, self.weekend_mode = weekend_enabled, weekend_mode
            self.weekend_activity = weekend_activity
            self.weekend_rotation = weekend_rotation
            self.weekend_squad = weekend_squad
            self.xumi_enabled = xumi_enabled
            self.reverse_bounty_enabled = reverse_bounty_enabled
            self.join_interval_ms = join_interval_ms
            self.abyss_enabled = abyss_enabled
            self.family_abyss_enabled, self.family_abyss_settings = family_abyss_enabled, abyss
            self.family_war_enabled, self.family_war_autofill = family_war_enabled, family_war_autofill
            self.family_boss_help = family_boss_help
            self.auto_reconnect = auto_reconnect
            self.capture_fps = capture_fps
            self.daily_tasks = list(dict.fromkeys(daily_tasks))
            self.include_timed_dailies = include_timed_dailies
            self.bounty_grade = bounty_grade or ('D' if 'bounty' in self.daily_tasks else None)
            self.bounty_squad = bounty_squad
            self.bounty_active_invite = bounty_active_invite
            self.bounty_alt_name = bounty_alt_name
            self.bounty_passive_invite = bounty_passive_invite
            self.pet_feed_reward = ((pet_feed_reward or DEFAULT_PET_FEED_REWARD)
                                    if 'pet_feed' in self.daily_tasks else None)
            self.hide_game_window = hide_game_window
            self.last_status = self.backend = self.error = None
            self.metrics, self.events = {}, deque(maxlen=30)
            self.thread = threading.Thread(target=self._run, daemon=True)
            self.thread.start()
        return self.status()

    def _prepare(self):
        from ninja3_assistant.device.mumu import prepare_game
        from ninja3_assistant.runtime.runner import RunControl
        control = RunControl(stop=self.stop_requested,hide_game_window=self.hide_game_window)
        with self.lock:
            self.preparing = control
            if self.paused:
                control.pause()

        def status(message):
            self._event({'event': 'status', 'value': message})
        prepare_game(str(self.folder), self.index, control, status)

    def _run(self):
        process = None
        try:
            if self.mode not in ('capture', 'boss-profile') and self.worker.suffix.lower() != '.exe':
                self._prepare()
            with self.lock:
                if self.stop_requested.is_set():
                    return
                command = ([str(self.worker)] if self.worker.suffix.lower() == '.exe'
                           else [self.python, '-u', str(self.worker)])
                command += ['--mode',
                           ('boss-profile' if self.mode == 'boss-profile' else
                            'run' if self.mode == 'run' else 'observe' if self.mode == 'capture' else 'hayabusa'),
                           '--folder', str(self.folder), '--index', str(self.index)]
                if self.mode == 'observe':
                    command.append('--observe-only')
                if self.start_training:
                    command.append('--start-training')
                if self.survival_training:
                    command.append('--survival-training')
                if self.mode == 'capture':
                    command += ['--assets', str(ROOT / 'assets')]
                if self.mode == 'boss-profile':
                    command += ['--boss-profile', self.boss_profile, '--assets', str(ROOT / 'assets')]
                    if self.boss_strategy_version is not None:
                        command += ['--boss-strategy-version', self.boss_strategy_version]
                    if self.observe_only:
                        command.append('--observe-only')
                if self.activity_enabled:
                    command += ['--activity-enabled', '--activity-mode', self.activity_mode]
                if self.weekend_rotation is not None:
                    command += ['--weekend-rotation', self.weekend_rotation]
                elif self.weekend_enabled:
                    command += ['--weekend-enabled', '--weekend-mode', self.weekend_mode,
                                '--weekend-activity', self.weekend_activity]
                if self.weekend_squad:
                    command += ['--weekend-squad', str(self.weekend_squad)]
                if self.xumi_enabled:
                    command.append('--xumi-enabled')
                if self.reverse_bounty_enabled:
                    command.append('--reverse-bounty-enabled')
                if self.join_interval_ms != 30:
                    command.extend(('--join-interval-ms', str(self.join_interval_ms)))
                if self.abyss_enabled:
                    command.append('--abyss-enabled')
                if self.family_war_enabled:
                    command.append('--family-war-enabled')
                if self.family_war_autofill:
                    command.append('--family-war-autofill')
                if self.family_boss_help:
                    command.append('--family-boss-help')
                if self.family_abyss_enabled:
                    command.append('--family-abyss-enabled')
                    for key, value in self.family_abyss_settings.items():
                        if value is not None:
                            command.extend(('--' + key.replace('_', '-'), str(value)))
                if self.mode == 'run':
                    if not self.auto_reconnect:
                        command.append('--no-auto-reconnect')
                    for key, value in self.capture_fps.items():
                        if value != CAPTURE_FPS_DEFAULTS[key]:
                            command.extend(('--' + key.replace('_', '-'), str(value)))
                if self.daily_tasks:
                    command += ['--daily-tasks',*self.daily_tasks]
                if self.bounty_grade is not None:
                    command += ['--bounty-grade',self.bounty_grade]
                if self.bounty_squad:
                    command += ['--bounty-squad',str(self.bounty_squad)]
                if not self.bounty_active_invite:
                    command.append('--no-bounty-active-invite')
                if self.bounty_alt_name:
                    command += ['--bounty-alt-name', self.bounty_alt_name]
                if not self.bounty_passive_invite:
                    command.append('--no-bounty-passive-invite')
                if self.pet_feed_reward is not None:
                    command += ['--pet-feed-reward',self.pet_feed_reward]
                if self.hide_game_window:
                    command.append('--hide-game-window')
                process = self.process = subprocess.Popen(command, cwd=ROOT, stdin=subprocess.PIPE,
                    stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8',
                    errors='replace', bufsize=1, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
                if self.paused:
                    self._send('pause')
            stderr = threading.Thread(target=self._read_errors, args=(process,), daemon=True)
            stderr.start()
            for line in process.stdout:
                try:
                    event = json.loads(line)
                except ValueError:
                    self._event({'event': 'output', 'value': line.rstrip()})
                    continue
                if not isinstance(event, dict):
                    self._event({'event': 'output', 'value': line.rstrip()})
                    continue
                self._event(event)
            code = process.wait()
            stderr.join(timeout=1)
            if code:
                raise RuntimeError(f'assistant worker exited with code {code}')
        except Exception as error:
            with self.lock:
                self.error = str(error)
            self.emit({'event': 'error', 'value': str(error)})
        finally:
            if process is not None:
                self._finish_process(process)
                for stream in (process.stdin, process.stdout, process.stderr):
                    stream.close()
            with self.lock:
                self.preparing = None
                if self.snapshot is not None:
                    self.snapshot.set_exception(RuntimeError('Worker exited during screenshot'))
                    self.snapshot = None
                self.state = 'error' if self.error else 'stopped'
                self.lock.notify_all()
            self.emit({'event': 'controller_state', 'value': self.state})

    def _read_errors(self, process):
        for line in process.stderr:
            self._event({'event': 'stderr', 'value': line.rstrip()})

    def _send(self, command):
        if self.process is not None and self.process.poll() is None:
            try:
                self.process.stdin.write(json.dumps({'command': command})+'\n')
                self.process.stdin.flush()
            except (BrokenPipeError, ValueError):
                if self.process.poll() is None:
                    raise

    def pause(self):
        with self.lock:
            if self.mode == 'navigate':
                raise RuntimeError('navigation can be stopped with stop')
            if self.state not in ('starting', 'running'):
                raise RuntimeError('pause requires a starting or running worker')
            self.paused = True
            if self.preparing is not None:
                self.preparing.pause()
            if self.process is None:
                self.state = 'paused'
            else:
                self._send('pause')
                if not self.lock.wait_for(lambda: self.state in ('paused', 'stopped', 'stopping', 'error'), timeout=3):
                    raise RuntimeError('worker has not acknowledged pause')
        return self.status()

    def resume(self):
        with self.lock:
            if self.state != 'paused':
                raise RuntimeError('resume requires a paused worker')
            self.paused = False
            if self.preparing is not None:
                self.preparing.resume()
            if self.process is None:
                self.state = 'starting'
            else:
                self._send('resume')
                if not self.lock.wait_for(lambda: self.state != 'paused', timeout=3):
                    raise RuntimeError('worker has not acknowledged resume')
        return self.status()

    @staticmethod
    def _finish_process(process):
        if process.poll() is not None:
            return
        try:
            process.wait(timeout=8)
        except subprocess.TimeoutExpired:
            process.terminate()
            try:
                process.wait(timeout=2)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait(timeout=2)

    def stop(self):
        with self.lock:
            thread, process = self.thread, self.process
            if thread is None or not thread.is_alive():
                return self.status()
            self.state = 'stopping'
            self.stop_requested.set()
            self._send('stop')
        if process is not None:
            self._finish_process(process)
        thread.join(timeout=12)
        if thread.is_alive():
            raise RuntimeError('assistant worker has not stopped yet')
        return self.status()

    def screenshot(self, output=None):
        path = Path(output).resolve() if output else ROOT/'data/runtime/assistant-control'/f'frame-{time.time_ns()}.png'
        if path.exists():
            raise FileExistsError('screenshot output already exists')
        pending = None
        with self.lock:
            if self.worker.suffix.lower() == '.exe' and self.process is not None and self.process.poll() is None and self.state == 'running':
                if self.snapshot is not None:
                    raise RuntimeError('Worker screenshot is already pending')
                pending = self.snapshot = Future()
                try:
                    self._send('screenshot')
                except Exception:
                    self.snapshot = None
                    raise
        if pending is None:
            executable = self.worker if self.worker.suffix.lower() == '.exe' else published_worker()
            result = subprocess.run([str(executable), '--mode', 'screenshot', '--folder', str(self.folder),
                                     '--index', str(self.index)], capture_output=True, text=True, encoding='utf-8',
                                    timeout=10, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
            events = [json.loads(line) for line in result.stdout.splitlines() if line.strip()]
            if result.returncode:
                error = next((item['value'] for item in events if item.get('event') == 'error'), result.stderr.strip())
                raise RuntimeError(str(error) or f'Worker exited with code {result.returncode}')
            image = next((item['value'] for item in events if item.get('event') == 'screenshot'), None)
        else:
            image = pending.result(timeout=5)
        if not isinstance(image, str):
            raise ValueError('Worker did not return a screenshot')
        png = base64.b64decode(image, validate=True)
        if len(png) < 24 or png[:8] != b'\x89PNG\r\n\x1a\n' or png[12:16] != b'IHDR':
            raise ValueError('Worker returned an invalid PNG')
        width, height = struct.unpack('>II', png[16:24])
        path.parent.mkdir(parents=True, exist_ok=True)
        with path.open('xb') as stream:
            stream.write(png)
        return {'path': str(path), 'width': width, 'height': height}

    def page(self):
        from ninja3_assistant.game_ui.live import observe_game
        from ninja3_assistant.runtime.runner import RunControl

        observed = observe_game(str(self.folder), self.index, RunControl())
        return {'page': observed.page, 'controls': sorted(observed.controls), 'blocking': observed.blocking}

    def navigate(self, target):
        from ninja3_assistant.game_ui.pages import NAVIGABLE_PAGES

        if not isinstance(target, str) or target not in NAVIGABLE_PAGES:
            raise ValueError('unknown navigation page: '+str(target))
        with self.lock:
            if self.thread is not None and self.thread.is_alive():
                raise RuntimeError('an assistant worker or navigation is already active')
            self.stop_requested = threading.Event()
            self.process = self.preparing = None
            self.paused = False
            self.state, self.mode = 'running', 'navigate'
            self.error = self.last_status = self.backend = None
            self.metrics, self.events = {}, deque(maxlen=30)
            self.navigation = {'target': target, 'status': 'running', 'page': None, 'steps': ()}
            self.thread = threading.Thread(target=self._navigate, args=(target,), daemon=True)
            self.thread.start()
        return self.status()

    def _navigate(self, target):
        try:
            from ninja3_assistant.game_ui.live import navigate_game
            from ninja3_assistant.runtime.runner import RunControl

            control = RunControl(stop=self.stop_requested)
            result = navigate_game(str(self.folder), self.index, control, target)
            with self.lock:
                self.navigation.update(asdict(result))
                self.state = 'stopped'
                self.lock.notify_all()
        except Exception as error:
            with self.lock:
                self.navigation['status'] = 'error'
                self.error = str(error)
                self.state = 'error'
                self.lock.notify_all()

    def command(self, message):
        command = message.get('command')
        if command == 'start':
            return self.start(message.get('mode', 'hayabusa'),
                              activity_enabled=message.get('activity_enabled', False),
                              activity_mode=message.get('activity_mode', 'daily'),
                              hide_game_window=message.get('hide_game_window',False),
                              weekend_enabled=message.get('weekend_enabled',False),
                              weekend_mode=message.get('weekend_mode','daily'),
                              weekend_activity=message.get('weekend_activity','multiplayer'),
                              weekend_rotation=message.get('weekend_rotation'),
                              weekend_squad=message.get('weekend_squad', 0),
                              xumi_enabled=message.get('xumi_enabled', False),
                              reverse_bounty_enabled=message.get('reverse_bounty_enabled', False),
                              join_interval_ms=message.get('join_interval_ms', 30),
                              auto_reconnect=message.get('auto_reconnect', True),
                              abyss_enabled=message.get('abyss_enabled', False),
                              family_abyss_enabled=message.get('family_abyss_enabled', False),
                              family_abyss_settings={k: message[k] for k in ABYSS_DEFAULTS if k in message},
                              family_war_enabled=message.get('family_war_enabled', False),
                              family_war_autofill=message.get('family_war_autofill', False),
                              family_boss_help=message.get('family_boss_help', False),
                              daily_tasks=message.get('daily_tasks',()),
                              include_timed_dailies=message.get('include_timed_dailies', False),
                              bounty_grade=message.get('bounty_grade'),
                              bounty_squad=message.get('bounty_squad',0),
                              bounty_active_invite=message.get('bounty_active_invite',True),
                              bounty_alt_name=message.get('bounty_alt_name'),
                              bounty_passive_invite=message.get('bounty_passive_invite',True),
                              pet_feed_reward=message.get('pet_feed_reward'),
                              boss_strategy_version=message.get('boss_strategy_version'),
                              start_training=message.get('start_training', False),
                              survival_training=message.get('survival_training', False),
                              boss_profile=message.get('boss_profile'), observe_only=message.get('observe_only', False),
                              **{k: message[k] for k in CAPTURE_FPS_DEFAULTS if k in message})
        if command == 'launch':
            return self.launch(hide_game_window=message.get('hide_game_window',False))
        if command == 'screenshot':
            return self.screenshot(message.get('output'))
        if command == 'page':
            return self.page()
        if command == 'navigate':
            return self.navigate(message.get('page'))
        if command in ('status', 'pause', 'resume', 'stop', 'hide', 'launch'):
            return getattr(self, command)()
        if command == 'exit':
            return self.stop()
        raise ValueError('unknown command')


class ControlServer(ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, controller, port):
        self.controller = controller
        self.closing = False
        super().__init__(('127.0.0.1', port), ControlHandler)

    def command(self, message):
        command = message.get('command')
        if command in ('start', 'navigate', 'exit'):
            with self.controller.lock:
                if command == 'exit':
                    self.closing = True
                elif self.closing:
                    raise RuntimeError('control server is shutting down')
                else:
                    return self.controller.command(message)
        return self.controller.command(message)


class ControlHandler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        message = {}
        try:
            if (self.path != '/command' or self.headers.get('Origin') is not None or
                    self.headers.get('Host') != f'127.0.0.1:{self.server.server_port}' or
                    self.headers.get('Content-Type', '').split(';')[0] != 'application/json'):
                raise ValueError('only local JSON control requests are accepted')
            length = int(self.headers.get('Content-Length', 0))
            if not 0 < length <= 65536:
                raise ValueError('invalid request length')
            message = json.loads(self.rfile.read(length))
            if not isinstance(message, dict):
                raise ValueError('command must be a JSON object')
            result = self.server.command(message)
            response = {'id': message.get('id'), 'ok': True, 'result': result}
            code = 200
        except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
            response = {'id': message.get('id') if isinstance(message, dict) else None,
                        'ok': False, 'error': str(error)}
            code = 400
        payload = json.dumps(response, ensure_ascii=False).encode('utf-8')
        self.send_response(code)
        self.send_header('Content-Type', 'application/json; charset=utf-8')
        self.send_header('Content-Length', str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)
        if response['ok'] and message.get('command') == 'exit':
            threading.Thread(target=self.server.shutdown, daemon=True).start()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--folder')
    parser.add_argument('--index', type=int)
    parser.add_argument('--python', default=sys.executable)
    parser.add_argument('--worker', help='Worker path, defaults to dist/Ninja3Assistant/worker/Ninja3Worker.exe')
    parser.add_argument('--serve', action='store_true', help='serve control requests on 127.0.0.1')
    parser.add_argument('--port', type=int, default=17863)
    parser.add_argument('--command', choices=('start', 'pause', 'resume', 'stop', 'status',
                                             'screenshot', 'page', 'navigate', 'hide', 'launch', 'exit'))
    parser.add_argument('--mode', choices=('hayabusa', 'observe', 'capture', 'run', 'boss-profile'), default='hayabusa')
    parser.add_argument('--boss-profile')
    parser.add_argument('--boss-strategy-version')
    parser.add_argument('--observe-only', action='store_true')
    parser.add_argument('--start-training', action='store_true')
    parser.add_argument('--survival-training', action='store_true')
    parser.add_argument('--activity-enabled', action='store_true')
    parser.add_argument('--activity-mode', choices=('daily', 'continuous'), default='daily')
    parser.add_argument('--weekend-enabled',action='store_true')
    parser.add_argument('--weekend-mode',choices=WEEKEND_MODES)
    parser.add_argument('--weekend-activity',choices=WEEKEND_ACTIVITIES)
    parser.add_argument('--weekend-rotation', type=weekend_rotation_option)
    parser.add_argument('--weekend-squad', type=int, choices=range(21), metavar='0..20')
    parser.add_argument('--xumi-enabled', action='store_true')
    parser.add_argument('--reverse-bounty-enabled', action='store_true')
    parser.add_argument('--join-interval-ms', type=int)
    parser.add_argument('--no-auto-reconnect', dest='auto_reconnect', action='store_false')
    parser.add_argument('--abyss-enabled', action='store_true')
    parser.add_argument('--family-abyss-enabled', action='store_true')
    parser.add_argument('--family-war-enabled', action='store_true')
    parser.add_argument('--family-war-autofill', action='store_true')
    parser.add_argument('--family-boss-help', action='store_true')
    for key, default in ABYSS_DEFAULTS.items():
        parser.add_argument('--' + key.replace('_', '-'), type=str if default is None else type(default))
    for key, default in CAPTURE_FPS_DEFAULTS.items():
        parser.add_argument('--' + key.replace('_', '-'), type=int, choices=range(1, 61), metavar='1..60',
                            help=f'capture FPS in run mode (default {default})')
    parser.add_argument('--daily-tasks',nargs='+',choices=WORKER_DAILY_CHOICES,default=[])
    parser.add_argument('--include-timed-dailies', action='store_true',
                        help='also run house, pet_feed and village if selected for the server instance in WinUI')
    parser.add_argument('--bounty-grade',choices=('D','C','B','A'))
    parser.add_argument('--bounty-squad',type=int,choices=range(21),default=0,
                        help='bounty squad 1..20; 0 keeps the current squad')
    parser.add_argument('--no-bounty-active-invite',dest='bounty_active_invite',action='store_false')
    parser.add_argument('--bounty-alt-name', help='exact in-game name for active bounty invitations')
    parser.add_argument('--no-bounty-passive-invite',dest='bounty_passive_invite',action='store_false')
    parser.add_argument('--pet-feed-reward',choices=tuple(PET_FEED_REWARDS))
    parser.add_argument('--hide-game-window',action='store_true')
    parser.add_argument('--output')
    parser.add_argument('--page', help='destination page ID for --command navigate')
    args = parser.parse_args()
    abyss_settings = {k: getattr(args, k) for k in ABYSS_DEFAULTS if getattr(args, k) is not None}
    capture_fps = {k: getattr(args, k) for k in CAPTURE_FPS_DEFAULTS if getattr(args, k) is not None}
    if capture_fps and (args.command != 'start' or args.mode != 'run'):
        parser.error('capture FPS options require --command start --mode run')
    if not args.auto_reconnect and (args.command != 'start' or args.mode != 'run'):
        parser.error('--no-auto-reconnect requires --command start --mode run')
    if args.family_abyss_enabled and (args.command != 'start' or args.mode != 'run'):
        parser.error('--family-abyss-enabled requires --command start --mode run')
    if (args.family_war_enabled or args.family_war_autofill) and (args.command != 'start' or args.mode != 'run'):
        parser.error('family war switches require --command start --mode run')
    if args.family_boss_help and (args.command != 'start' or args.mode != 'run'):
        parser.error('--family-boss-help requires --command start --mode run')
    if abyss_settings and not args.family_abyss_enabled:
        parser.error('family abyss settings require --family-abyss-enabled')
    if (args.mode == 'boss-profile' and args.command == 'start') != (args.boss_profile is not None):
        parser.error('--boss-profile is required and only accepted for --command start --mode boss-profile')
    if args.boss_strategy_version is not None and (not args.boss_strategy_version or args.boss_profile is None):
        parser.error('--boss-strategy-version requires --boss-profile and a nonempty version')
    if args.boss_profile is not None and not Path(args.boss_profile).is_file():
        parser.error('--boss-profile must name an existing local JSON file')
    if args.observe_only and (args.command != 'start' or args.mode != 'boss-profile'):
        parser.error('--observe-only requires --command start --mode boss-profile')
    if args.start_training and (args.command != 'start' or args.mode not in ('hayabusa', 'boss-profile') or args.observe_only):
        parser.error('--start-training requires --command start and an active hayabusa or boss-profile mode')
    if args.survival_training and (args.mode != 'hayabusa' or not args.start_training):
        parser.error('--survival-training requires --mode hayabusa --start-training')
    if args.index is not None and args.index < 0:
        parser.error('index must not be negative')
    if args.command and args.serve:
        parser.error('--command and --serve cannot be combined')
    if (args.page is not None) != (args.command == 'navigate'):
        parser.error('--page is required and only accepted for --command navigate')
    if not args.command and (args.folder is None or args.index is None):
        parser.error('--folder and --index are required for the controller')
    if args.activity_enabled and (args.command != 'start' or args.mode != 'run'):
        parser.error('activity requires --command start --mode run')
    if (args.weekend_enabled or args.weekend_rotation is not None) and (args.command != 'start' or args.mode != 'run'):
        parser.error('weekend requires --command start --mode run')
    if args.weekend_rotation is not None and (args.weekend_mode is not None or args.weekend_activity is not None):
        parser.error('weekend rotation cannot be combined with a fixed activity or goal')
    if args.weekend_squad is not None and (args.command != 'start' or args.mode != 'run' or
                                          not (args.weekend_enabled or args.weekend_rotation is not None)):
        parser.error('--weekend-squad requires a weekend activity in run mode')
    if args.weekend_enabled and args.weekend_activity == 'oni' and args.weekend_mode not in (None, 'daily'):
        parser.error('oni requires --weekend-mode daily')
    if args.weekend_mode == 'silver' and args.weekend_activity != 'brawl':
        parser.error('--weekend-mode silver requires --weekend-activity brawl')
    if args.xumi_enabled and (args.command != 'start' or args.mode != 'run'):
        parser.error('xumi requires --command start --mode run')
    if (args.reverse_bounty_enabled or args.join_interval_ms is not None) and (args.command != 'start' or args.mode != 'run'):
        parser.error('reverse bounty and join interval options require --command start --mode run')
    if args.join_interval_ms is not None and not 20 <= args.join_interval_ms <= 1000:
        parser.error('join-interval-ms requires an integer from 20 to 1000')
    if args.abyss_enabled and (args.command != 'start' or args.mode != 'run'):
        parser.error('abyss requires --command start --mode run')
    if args.daily_tasks and (args.command != 'start' or args.mode != 'run'):
        parser.error('daily chores require --command start --mode run')
    if args.include_timed_dailies and (args.command != 'start' or args.mode != 'run'):
        parser.error('--include-timed-dailies requires --command start --mode run')
    if args.bounty_grade is not None and (args.command != 'start' or args.mode != 'run' or
                                         'bounty' not in args.daily_tasks):
        parser.error('bounty-grade requires the bounty daily task in run mode')
    if args.bounty_squad and args.command != 'start':
        parser.error('bounty-squad requires --command start')
    if args.bounty_squad and args.mode in ('capture', 'boss-profile'):
        parser.error('bounty-squad is unavailable in capture or boss-profile mode')
    if not (args.bounty_active_invite and args.bounty_passive_invite) and not (
            args.command == 'start' and args.mode == 'run' and
            BOUNTY_TASKS.intersection(args.daily_tasks)):
        parser.error('bounty invitation options require a bounty daily task in run mode')
    if args.pet_feed_reward is not None and (args.command != 'start' or args.mode != 'run' or
                                             'pet_feed' not in args.daily_tasks and not args.include_timed_dailies):
        parser.error('pet-feed-reward requires the pet_feed daily task in run mode')
    if args.hide_game_window and args.command not in ('start','launch'):
        parser.error('hide-game-window requires --command start or launch')
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8')
        sys.stdin.reconfigure(encoding='utf-8')
    output_lock = threading.Lock()

    def emit(value):
        with output_lock:
            print(json.dumps(value, ensure_ascii=False), flush=True)
    if args.command:
        message = {'command': args.command, 'mode': args.mode}
        if args.command == 'start':
            message.update(activity_enabled=args.activity_enabled, activity_mode=args.activity_mode, **capture_fps)
            if not args.auto_reconnect:
                message['auto_reconnect'] = False
            if args.start_training:
                message['start_training'] = True
            if args.survival_training:
                message['survival_training'] = True
            if args.mode == 'boss-profile':
                message.update(boss_profile=args.boss_profile, observe_only=args.observe_only)
                if args.boss_strategy_version is not None:
                    message['boss_strategy_version'] = args.boss_strategy_version
            if args.weekend_rotation is not None:
                message['weekend_rotation'] = args.weekend_rotation
            elif args.weekend_enabled:
                message.update(weekend_enabled=True,weekend_mode=args.weekend_mode or 'daily',
                               weekend_activity=args.weekend_activity or 'multiplayer')
            if args.weekend_squad:
                message['weekend_squad'] = args.weekend_squad
            if args.xumi_enabled:
                message['xumi_enabled'] = True
            if args.reverse_bounty_enabled:
                message['reverse_bounty_enabled'] = True
            if args.join_interval_ms is not None:
                message['join_interval_ms'] = args.join_interval_ms
            if args.abyss_enabled:
                message['abyss_enabled'] = True
            if args.family_abyss_enabled:
                message.update(family_abyss_enabled=True, **abyss_settings)
            if args.family_war_enabled:
                message['family_war_enabled'] = True
            if args.family_war_autofill:
                message['family_war_autofill'] = True
            if args.family_boss_help:
                message['family_boss_help'] = True
            if args.daily_tasks:
                message['daily_tasks'] = args.daily_tasks
            if args.include_timed_dailies:
                message['include_timed_dailies'] = True
            if args.bounty_grade is not None:
                message['bounty_grade'] = args.bounty_grade
            if args.bounty_squad:
                message['bounty_squad'] = args.bounty_squad
            if not args.bounty_active_invite:
                message['bounty_active_invite'] = False
            if args.bounty_alt_name is not None:
                message['bounty_alt_name'] = args.bounty_alt_name
            if not args.bounty_passive_invite:
                message['bounty_passive_invite'] = False
            if args.pet_feed_reward is not None:
                message['pet_feed_reward'] = args.pet_feed_reward
        if args.command in ('start','launch') and args.hide_game_window:
            message['hide_game_window'] = True
        if args.output:
            message['output'] = args.output
        if args.command == 'navigate':
            message['page'] = args.page
        request = Request(f'http://127.0.0.1:{args.port}/command',
                          data=json.dumps(message).encode('utf-8'), headers={'Content-Type': 'application/json'})
        try:
            with urlopen(request, timeout=75 if args.command == 'launch' else 30) as response:
                emit(json.load(response))
        except OSError as error:
            if hasattr(error, 'read'):
                emit(json.loads(error.read()))
            else:
                emit({'ok': False, 'error': str(error)})
            return 1
        return 0
    controller = AssistantController(args.folder, args.index, python=args.python, worker=args.worker, emit=emit)
    emit({'event': 'ready', 'value': controller.status()})
    if args.serve:
        server = ControlServer(controller, args.port)
        emit({'event': 'listening', 'value': f'http://127.0.0.1:{server.server_port}'})
        try:
            server.serve_forever(poll_interval=.1)
        finally:
            server.server_close()
            controller.stop()
        return 0
    try:
        for line in sys.stdin:
            message = {}
            try:
                message = json.loads(line)
                if not isinstance(message, dict):
                    raise ValueError('command must be a JSON object')
                result = controller.command(message)
                emit({'id': message.get('id'), 'ok': True, 'result': result})
                if message.get('command') == 'exit':
                    break
            except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
                emit({'id': message.get('id') if isinstance(message, dict) else None,
                      'ok': False, 'error': str(error)})
    finally:
        controller.stop()


if __name__ == '__main__':
    raise SystemExit(main())
