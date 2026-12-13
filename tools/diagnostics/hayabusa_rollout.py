"""Run one MuMu training episode with a learned three-key policy; save the raw Worker evidence."""
import argparse
import base64
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import re
import subprocess
import threading
import time

import numpy as np
import onnxruntime as ort

from ninja3_assistant.combat.hayabusa.policy_features import ACTION_NAMES, OBSERVATION_SIZE, PolicyObservation
from ninja3_assistant.combat.hayabusa.policy_history import CausalPolicyHistory, HISTORY_SIZE, feature_version
from ninja3_assistant.paths import published_worker, resource_root
from tools.replay.evaluate_hayabusa_run import OUTCOMES
from tools.replay.verify_hayabusa_survival import Countdown, highest_settings, image


class Policy:
    def __init__(self, path, mode, seed, eval_action='greedy'):
        model = path.read_bytes()
        self.sha = hashlib.sha256(model).hexdigest()
        options = ort.SessionOptions()
        options.intra_op_num_threads = 1
        self.session = ort.InferenceSession(model, options, providers=['CPUExecutionProvider'])
        inputs = self.session.get_inputs()
        if (len(inputs) != 1 or inputs[0].name != 'observation' or len(inputs[0].shape) != 2
                or inputs[0].shape[1] not in (OBSERVATION_SIZE, HISTORY_SIZE)):
            raise ValueError('Expected a 15- or 48-feature observation input')
        self.size = inputs[0].shape[1]
        self.version = feature_version(self.size)
        meta = self.session.get_modelmeta().custom_metadata_map
        if (meta.get('feature_version', feature_version(OBSERVATION_SIZE)) != self.version
                or meta.get('actions', ','.join(ACTION_NAMES)) != ','.join(ACTION_NAMES)):
            raise ValueError('ONNX feature version or action order does not match the input contract')
        self.mode, self.rng = mode, np.random.default_rng(seed)
        self.action_rule = eval_action if mode == 'eval' else 'sample'
        self.logits(np.zeros(self.size, dtype=np.float32))

    def logits(self, obs):
        (output,) = self.session.run(['logits'], {'observation': obs[None]})
        if output.shape != (1, len(ACTION_NAMES)) or not np.isfinite(output).all():
            raise ValueError('Expected three finite action logits')
        return output[0].astype(np.float64)

    def act(self, obs):
        logits = self.logits(obs)
        probabilities = np.exp(logits - logits.max())
        probabilities /= probabilities.sum()
        action = int(logits.argmax() if self.action_rule == 'greedy' else self.rng.choice(3, p=probabilities))
        return action, float(np.log(max(probabilities[action], np.finfo(float).tiny)))


def box(body):
    return ((body['left'] + body['right']) / 2, (body['top'] + body['bottom']) / 2,
            body['right'] - body['left'], body['bottom'] - body['top'])


class LiveObservation:
    def __init__(self, size):
        self.size = size
        self.generation = None

    def read(self, screen, t):
        generation = screen['frame']['generation']
        if self.generation != generation:
            self.geometry, self.generation = PolicyObservation(), generation
            self.history = CausalPolicyHistory() if self.size == HISTORY_SIZE else None
        player = screen.get('player')
        objects = [(hit['kind'], *box(hit['body'])) for hit in screen.get('attacks') or ()]
        obs = self.geometry.read(t, screen.get('ropeHeight'), box(player) if player else None, objects)
        return self.history.read(t, obs) if self.history is not None else obs


def clock_region(text):
    pixels = base64.b64decode(text, validate=True)
    return np.frombuffer(pixels, np.uint8).reshape(48, 186)


def action_metrics(steps):
    counts = {}
    for action, name in enumerate(ACTION_NAMES):
        chosen = [s for s in steps if s['action'] == action]
        counts[name] = {'selected': len(chosen), 'delivered': sum(s['delivered'] is True for s in chosen),
                        'rejected': sum(s['delivered'] is False for s in chosen)}
    latency = [1000 * (s['down_s'] - s['t']) for s in steps if s['delivered'] is True and s['action'] != 0
               and s.get('down_s') is not None and s['down_s'] >= s['t']]
    inference = [s['inference_ms'] for s in steps if s.get('inference_ms') is not None]
    span = steps[-1]['t'] - steps[0]['t'] if len(steps) >= 2 else 0.
    return {'action_counts': counts, 'capture_to_down_ms': {
        'count': len(latency), 'p50': float(np.percentile(latency, 50)) if latency else None,
        'p95': float(np.percentile(latency, 95)) if latency else None},
        'policy_inference_hz': (len(steps)-1)/span if span > 0 else None,
        'inference_ms': {'p50': float(np.percentile(inference, 50)) if inference else None,
                         'p95': float(np.percentile(inference, 95)) if inference else None}}


def hit_event(value):
    point = value.get('hit') or {}
    return value['capturedAt'] / value['frequency'], point.get('x'), point.get('y')


def worker_hashes(host):
    hashes = {}
    for key, path in [('host_sha256', host), ('managed_dll_sha256', host.with_suffix('.dll'))]:
        with path.open('rb') as stream:
            hashes[key] = hashlib.file_digest(stream, 'sha256').hexdigest()
    return hashes


def finish_steps(steps, hits, outcome, failed, reward_mode='shaped', relay_end=None):
    # Each step's reward covers the interval *after* the selected action.
    # Allocate only measured game seconds, including no reward while the HUD clock is stopped.
    times = np.asarray([s['t'] for s in steps])
    last = None
    for step in steps:
        step['progress_known'] = False
        step['game_seconds'] = 0.
        step['life_lost'] = step['terminal_credit'] = step['after_confirmed_end'] = False
    for i, step in enumerate(steps):
        current = step['seconds_left']
        if current is None:
            continue
        if last is not None:
            elapsed = times[i] - times[last]
            delta = steps[last]['seconds_left'] - current
            if 0 < elapsed <= 8 and 0 <= delta <= elapsed + 1:
                for j in range(last, i):
                    steps[j]['game_seconds'] += float(delta * (times[j + 1] - times[j]) / elapsed)
                    steps[j]['progress_known'] = True
        last = i
    if hits is not None:
        for step in steps:
            step['hits'] = step['reward_hits'] = 0
        previous = None
        for t, x, y in hits:
            idx = int(times.searchsorted(t, side='right')) - 1
            if idx < 0:
                continue
            step = steps[idx]
            step['hits'] += 1
            life = (step.get('generation'), relay_end is not None and idx >= relay_end)
            # On 185, flashes at the same spot can retrigger 300–317 ms later.
            if previous is not None and x is not None and y is not None:
                pt, px, py, prev_life = previous
                if (life == prev_life and 0 <= t-pt <= .32 and px is not None and py is not None
                        and (x-px)**2 + (y-py)**2 <= 16**2):
                    continue
            step['reward_hits'] += 1
            previous = (t, x, y, life)
    if steps:
        steps[-1]['terminated'] = not failed and outcome in ('victory', 'defeat')
        steps[-1]['truncated'] = not steps[-1]['terminated']
        if steps[-1]['terminated'] and steps[-1]['seconds_left'] == 0:
            steps[-1]['progress_known'] = True
    for step in steps:
        step['reward'] = (step['game_seconds'] - (step['reward_hits'] if reward_mode == 'shaped' else 0)
                          if step['progress_known'] else None)
    if relay_end is not None and 0 < relay_end <= len(steps):
        steps[relay_end-1]['life_lost'] = True
    if not steps or failed or outcome not in ('defeat', 'victory'):
        return
    first = relay_end or 0
    readings = [(i, s['seconds_left']) for i, s in enumerate(steps[first:], first) if s['seconds_left'] is not None]
    if not readings:
        return
    last_idx, left = readings[-1]
    if times[-1] - times[last_idx] > 1.5:
        return  # Preserve the terminal event but do not guess which earlier input reached it.
    boundary = last_idx
    for idx, previous in reversed(readings[:-1]):
        if previous != left or times[boundary] - times[idx] > 2:
            break
        boundary = idx
    # At defeat the clock can remain visible and stationary through several seconds of animation.
    # Keep those inputs as evidence and terminate the last measured interval at the observed clock.
    frozen = times[last_idx] - times[boundary] >= .5
    if outcome == 'defeat' and left > times[-1] - times[last_idx] + 3:
        steps[boundary if frozen else -1]['life_lost'] = True
    if not frozen and left != 0:
        return
    credit = next((j for j in range(boundary - 1, first - 1, -1)
                   if steps[j]['delivered'] is True and steps[j]['progress_known']), None)
    # The HUD often disappears during the death animation before the frozen clock reappears.
    max_gap = 2. if frozen else .5
    if (credit is not None and times[boundary] - times[credit] <= max_gap
            and steps[credit]['generation'] == steps[boundary]['generation']):
        steps[credit]['terminal_credit'] = True
        for s in steps[credit+1:]:
            s['after_confirmed_end'] = True


def run_episode(command, output, policy, timer, *, seed=0, reward_mode=None, ninjutsu_probability=None):
    reward_mode = reward_mode or ('survival' if policy.mode == 'eval' else 'shaped')
    if policy.mode == 'eval' and reward_mode != 'survival':
        raise ValueError('Frozen evaluation requires survival reward')
    if ninjutsu_probability is not None and not 0 <= ninjutsu_probability <= 1:
        raise ValueError('Ninjutsu probability must be between zero and one')
    skill_rng = np.random.default_rng([seed, 1])
    last_ready, ready_generation, ready_point = None, None, None
    host = Path(command[0])
    require_settings = '--require-highest-training' in command
    settings_sha = None
    build = worker_hashes(host)
    output.mkdir(parents=True, exist_ok=False)
    metadata = {'policy_sha256': policy.sha, 'mode': policy.mode, 'action_rule': policy.action_rule,
                'worker_build': build,
                'seed': seed, 'actions': ACTION_NAMES,
                'features': policy.version, 'worker_command': list(map(str, command)), 'reward_mode': reward_mode}
    if ninjutsu_probability is not None:
        metadata['ninjutsu_probability'] = ninjutsu_probability
    (output / 'episode.json').write_text(json.dumps(metadata, indent=2), encoding='utf8')
    steps, by_key, hits, clocks = [], {}, [], []
    encoder = LiveObservation(policy.size)
    outcome, error, entered, relay_end, metrics = None, None, 0, None, {}
    running, closed, shot_pending, lock = threading.Event(), threading.Event(), threading.Event(), threading.Lock()
    start = time.monotonic()
    with ((output / 'worker.stderr').open('wb') as err,
          (output / 'worker.jsonl').open('x', encoding='utf8', buffering=1) as log,
          (output / 'commands.jsonl').open('x', encoding='utf8', buffering=1) as actions,
          ThreadPoolExecutor(max_workers=1) as clock_worker,
          subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=err, text=True,
                           encoding='utf8', bufsize=0, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0)) as process):
        def send(message):
            with lock:
                process.stdin.write(json.dumps(message) + '\n')
                process.stdin.flush()

        def stop():
            try:
                send({'command': 'stop'})
            except (OSError, ValueError):
                pass
            try:
                process.wait(timeout=8)
            except subprocess.TimeoutExpired:
                process.kill()

        def watch():
            next_shot = 0
            shot_interval = 8. if policy.mode == 'collect' else 2.
            while not closed.wait(.03) and process.poll() is None:
                now = time.monotonic()
                if (output / 'stop').exists() or now - start > 1200:
                    stop()
                    return
                latest = next((f.result() for _, f in reversed(clocks) if f.done() and not f.exception()
                               and f.result() is not None), None)
                if latest is not None and latest <= 8:
                    target = .03 if latest <= 3 else .12
                    if target < shot_interval:
                        shot_interval, next_shot = target, now
                if running.is_set() and not shot_pending.is_set() and now >= next_shot:
                    shot_pending.set()
                    try:
                        send({'command': 'screenshot'})
                    except (OSError, ValueError):
                        return
                    next_shot = now + shot_interval

        watcher = threading.Thread(target=watch, daemon=True)
        watcher.start()
        try:
            for line in process.stdout:
                event = json.loads(line)
                kind, value = event['event'], event['value']
                if kind == 'hayabusa_training_settings':
                    if settings_sha or entered:
                        raise ValueError('Expected one settings frame before the training entry')
                    png = base64.b64decode(value, validate=True)
                    (output / 'parameters.png').write_bytes(png)
                    if not highest_settings(image(output / 'parameters.png')):
                        raise ValueError('Training settings do not show maximum ATK, HP, double time and SS+6')
                    settings_sha = hashlib.sha256(png).hexdigest()
                    log.write(json.dumps({'event': kind, 'value': {'file': 'parameters.png', 'sha256': settings_sha}})+'\n')
                    continue
                if kind == 'screenshot':
                    name = f'frame-{time.monotonic()-start:010.3f}.png'
                    (output / name).write_bytes(base64.b64decode(value, validate=True))
                    shot_pending.clear()
                    continue
                log.write(line)
                if kind == 'hayabusa_observation':
                    screen, freq = value['screen'], value['frequency']
                    frame = screen['frame']
                    key = (frame['generation'], frame['sequence'])
                    if key in by_key:
                        continue
                    t = frame['capturedAt'] / freq
                    obs = encoder.read(screen, t)
                    started = time.perf_counter_ns()
                    action, logp = policy.act(obs)
                    inference_ms = (time.perf_counter_ns() - started) / 1e6
                    msg = {'command': 'hayabusa_action', 'generation': key[0], 'sequence': key[1], 'action': action}
                    skill_step = {}
                    if ninjutsu_probability is not None:
                        point = value['ninjutsu']
                        opportunity = point is not None and (ready_generation != key[0] or last_ready is None or point != ready_point)
                        if point is not None:
                            last_ready, ready_generation, ready_point = t, key[0], point
                        elif last_ready is not None and t - last_ready >= .5:
                            last_ready = None
                        if opportunity:
                            msg['ninjutsu'] = bool(skill_rng.random() < ninjutsu_probability)
                        skill_step = {'ninjutsu_point': point, 'ninjutsu_opportunity': opportunity,
                                      'ninjutsu_delivered': None, 'ninjutsu_down_s': None}
                    send(msg)
                    step = {**msg, **skill_step, 't': t, 'observation': obs.tolist(), 'logp': logp, 'inference_ms': inference_ms,
                            'delivered': None, 'down_s': None,
                            'seconds_left': None, 'hits': 0, 'game_seconds': 0., 'terminated': False, 'truncated': False}
                    actions.write(json.dumps(step) + '\n')
                    by_key[key] = len(steps)
                    steps.append(step)
                    if value.get('clock'):
                        clocks.append((len(steps)-1, clock_worker.submit(timer.read_region, clock_region(value['clock']))))
                elif kind == 'hayabusa_action':
                    idx = by_key.get((value['generation'], value['sequence']))
                    if idx is not None and steps[idx]['action'] == value['action']:
                        steps[idx]['delivered'] = value['delivered']
                        if value.get('startedQpc') and value.get('frequency'):
                            steps[idx]['down_s'] = value['startedQpc'] / value['frequency']
                elif kind == 'hayabusa_ninjutsu':
                    idx = by_key.get((value['generation'], value['sequence']))
                    if idx is not None and steps[idx].get('ninjutsu'):
                        steps[idx]['ninjutsu_delivered'] = value['delivered']
                        if value.get('startedQpc') and value.get('frequency'):
                            steps[idx]['ninjutsu_down_s'] = value['startedQpc'] / value['frequency']
                elif kind == 'hayabusa_hit':
                    hits.append(hit_event(value))
                elif kind == 'training' and value == 'training-entered':
                    entered += 1
                elif kind == 'status' and isinstance(value, str) and value in OUTCOMES:
                    outcome = OUTCOMES[value]
                elif kind == 'status' and value == '已识别单人训练免费接力。' and relay_end is None:
                    relay_end = len(steps)
                elif kind == 'error':
                    error = value
                elif kind == 'metrics':
                    metrics = value
                elif kind == 'command_error' and '截图' in str(value):
                    shot_pending.clear()
                elif kind == 'state':
                    if value == 'running':
                        running.set()
                    else:
                        running.clear()
        except (ValueError, OSError, KeyError, KeyboardInterrupt) as exc:
            error = f'{type(exc).__name__}: {exc}'
            stop()
        finally:
            closed.set()
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                stop()
            watcher.join(timeout=2)
        for idx, future in clocks:
            steps[idx]['seconds_left'] = future.result()
        code = process.wait()
    try:
        if worker_hashes(host) != build:
            error = 'Worker host or managed DLL changed during the fight'
    except FileNotFoundError:
        error = 'Worker host or managed DLL disappeared during the fight'
    if require_settings and not settings_sha and error is None:
        error = 'Missing highest settings for this training entry'
    failed = code != 0 or error is not None or entered != 1
    finish_steps(steps, hits, outcome, failed, reward_mode, relay_end)
    with (output / 'rollout.jsonl').open('x', encoding='utf8') as stream:
        for step in steps:
            stream.write(json.dumps(step) + '\n')
    remaining = next((s['seconds_left'] for s in reversed(steps) if s['seconds_left'] is not None), None)
    info = {**metadata, 'parameters_sha256': settings_sha, **action_metrics(steps), 'worker_capture_hz': metrics.get('captureHz'),
            'worker_recognition_hz': metrics.get('recognitionHz'),
            'worker_exit': code, 'worker_error': error, 'training_entries': entered, 'outcome': outcome,
            'relay_after_steps': relay_end, 'confirmed_life_losses': sum(s['life_lost'] for s in steps),
            'game_elapsed_since_600_at_last_reading': 600 - remaining if remaining is not None else None,
            'last_seconds_left': remaining,
            'steps': len(steps), 'delivered': sum(s['delivered'] is True for s in steps),
            'unacknowledged': sum(s['delivered'] is None for s in steps),
            'clock_readings': sum(s['seconds_left'] is not None for s in steps),
            'observed_game_seconds': sum(s['game_seconds'] for s in steps), 'hit_events': len(hits),
            'reward_hit_events': sum(s['reward_hits'] for s in steps),
            'steps_without_clock_progress_evidence': sum(not s['progress_known'] for s in steps),
            'reward': sum(s['reward'] for s in steps if s['reward'] is not None),
            'truncated': not steps or steps[-1]['truncated']}
    if ninjutsu_probability is not None:
        info['ninjutsu_opportunities'] = sum(s['ninjutsu_opportunity'] for s in steps)
        info['ninjutsu_requested'] = sum(s.get('ninjutsu') is True for s in steps)
        info['ninjutsu_delivered'] = sum(s['ninjutsu_delivered'] is True for s in steps)
    final = output / 'episode.final.tmp'
    final.write_text(json.dumps(info, indent=2, ensure_ascii=False), encoding='utf8')
    final.replace(output / 'episode.json')
    return info


def experiment_stop_file(output):
    stage = output.parent
    generation = stage.parent
    root = generation.parent
    if (stage.name in ('collect', 'eval') and re.fullmatch(r'gen-\d+', generation.name)
            and re.fullmatch(r'round-\d+(?:-retry-\d+)?', output.name)
            and (root / 'config.json').is_file()):
        return root / 'pause-after-round'
    return None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--worker', type=Path, default=published_worker())
    parser.add_argument('--folder', required=True, type=Path)
    parser.add_argument('--index', required=True, type=int)
    parser.add_argument('--hide-game-window', action='store_true')
    parser.add_argument('--record-policy-frames', action='store_true', help='record a 320x130 playfield JPEG with each decision')
    parser.add_argument('--require-highest-training', action='store_true', help='open and verify the settings panel before entering the fight')
    parser.add_argument('--assets', type=Path)
    parser.add_argument('--policy', required=True, type=Path)
    parser.add_argument('--output', required=True, type=Path, help='new directory for one episode')
    parser.add_argument('--mode', choices=['eval', 'collect'], default='eval')
    parser.add_argument('--eval-action', choices=('greedy', 'sample'), default='greedy',
                        help='frozen evaluation action rule; collect always samples')
    parser.add_argument('--ninjutsu-probability', type=float,
                        help='sample an independent cast once per visible ready period (0 for the matched control)')
    parser.add_argument('--seed', type=int, default=0)
    parser.add_argument('--reward', choices=['shaped', 'survival'],
                        help='collect defaults to clock progress minus hits; eval always uses clock progress only')
    parser.add_argument('--episodes', type=int, default=1, help='run independent episodes in round-001, round-002, ...')
    parser.add_argument('--stop-file', type=Path, help='finish the current episode; exit 75 before starting another')
    args = parser.parse_args()
    if args.episodes < 1:
        parser.error('--episodes must be positive')
    if args.ninjutsu_probability is not None and not 0 <= args.ninjutsu_probability <= 1:
        parser.error('--ninjutsu-probability must be between zero and one')
    if args.mode == 'eval' and args.reward == 'shaped':
        parser.error('frozen evaluation requires --reward survival')
    stop_file = args.stop_file or experiment_stop_file(args.output)
    if stop_file and stop_file.exists():
        return 75
    policy = Policy(args.policy, args.mode, args.seed, args.eval_action)
    timer = Countdown(resource_root() / 'assets/ocr/ppocrv6-small')
    command = [str(args.worker), '--folder', str(args.folder), '--index', str(args.index), '--assets',
               str(args.assets or args.worker.parent / 'assets'), '--mode', 'hayabusa', '--start-training',
               '--survival-training', '--learned-policy', '--debug-hit-log']
    if args.hide_game_window:
        command.append('--hide-game-window')
    if args.record_policy_frames:
        command.append('--record-policy-frames')
    if args.require_highest_training:
        command.append('--require-highest-training')
    if args.ninjutsu_probability is not None:
        command.append('--policy-ninjutsu')
    if args.episodes > 1:
        args.output.mkdir(parents=True, exist_ok=False)
    for index in range(args.episodes):
        if stop_file and stop_file.exists():
            return 75
        dest = args.output if args.episodes == 1 else args.output / f'round-{index+1:03d}'
        seed = args.seed + index
        policy.rng = np.random.default_rng(seed)
        info = run_episode(command, dest, policy, timer, seed=seed, reward_mode=args.reward,
                           ninjutsu_probability=args.ninjutsu_probability)
        print(json.dumps(info, indent=2, ensure_ascii=False), flush=True)
        if info['truncated'] or not info['delivered']:
            return 1
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
