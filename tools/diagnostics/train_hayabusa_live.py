"""Collect real SDK actions, update PPO, and verify frozen policies in independent training fights."""
import argparse
import hashlib
from itertools import count
import json
from pathlib import Path
import re
from statistics import median
import subprocess
import sys

from ninja3_assistant.paths import resource_root
from tools.diagnostics.hayabusa_rollout import worker_hashes
from tools.replay.verify_hayabusa_survival import Countdown, highest_settings, image, verify_round


def read(path):
    return json.loads(path.read_text(encoding='utf8'))


def record(path, value):
    temporary = path.with_suffix('.tmp')
    temporary.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding='utf8')
    temporary.replace(path)


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def checkpoint_hashes(checkpoint):
    weights, actor = digest(checkpoint), digest(checkpoint.with_suffix('.onnx'))
    manifest = read(checkpoint.with_suffix('.manifest.json'))
    if (manifest.get('zip_sha256'), manifest.get('sha256')) != (weights, actor):
        raise ValueError(f'{checkpoint}: checkpoint and actor differ from the export manifest')
    return weights, actor


def pause_if_requested(output):
    if (output / 'pause-after-round').exists():
        print('已在两局之间暂停，当前对局资料均已保存。', flush=True)
        raise SystemExit(0)


def evaluation_score(summary, minimum):
    elapsed = [r['elapsed_game_seconds'] for r in summary['evaluations']
               if r.get('continuous_from_start') and r.get('elapsed_game_seconds') is not None]
    if len(elapsed) < minimum:
        return None
    return summary['passed'], median(elapsed)


def fight(args, checkpoint, stage, mode, number, seed, frozen, reward_mode='survival', timer=None):
    actor = checkpoint.with_suffix('.onnx')
    if checkpoint_hashes(checkpoint) != frozen:
        raise ValueError(f'{checkpoint}: frozen checkpoint changed between episodes')
    base = f'round-{number:03}'
    existing = [1] if (stage / base).exists() else []
    existing.extend(sorted(int(match[1]) for path in stage.glob(base + '-retry-*')
                           if (match := re.fullmatch(base + r'-retry-(\d+)', path.name)) and int(match[1]) >= 2))
    next_attempt = max(existing, default=0) + 1
    for attempt in [*existing, *range(next_attempt, next_attempt + 3)]:
        folder = stage / (f'round-{number:03}' + (f'-retry-{attempt}' if attempt > 1 else ''))
        info_path = folder / 'episode.json'
        if not folder.exists():
            pause_if_requested(args.output)
            if worker_hashes(args.worker) != args.worker_build:
                raise ValueError(f'{args.worker}: Worker host or managed DLL changed before the fight')
            command = [sys.executable, '-m', 'tools.diagnostics.hayabusa_rollout',
                       '--worker', str(args.worker), '--folder', str(args.folder), '--index', str(args.index),
                       '--assets', str(args.assets), '--policy', str(actor), '--output', str(folder),
                       '--mode', mode, '--seed', str(seed), '--reward', reward_mode,
                       '--stop-file', str(args.output / 'pause-after-round')]
            if mode == 'eval':
                command.extend(['--eval-action', args.eval_action])
            if args.hide_game_window:
                command.append('--hide-game-window')
            if args.record_policy_frames:
                command.append('--record-policy-frames')
            if getattr(args, 'require_highest_training', False):
                command.append('--require-highest-training')
            if getattr(args, 'ninjutsu_probability', None) is not None:
                command.extend(['--ninjutsu-probability', str(args.ninjutsu_probability)])
            if subprocess.run(command, check=False).returncode == 75:
                raise SystemExit(0)
        if not info_path.exists():
            continue
        try:
            info = read(info_path)
        except json.JSONDecodeError:
            continue
        if info.get('policy_sha256') != frozen[1] or info.get('mode') != mode or info.get('seed') != seed:
            raise ValueError(f'{folder}: existing evidence belongs to another policy or seed')
        legacy_rule = 'greedy' if mode == 'eval' else 'sample'
        expected_rule = args.eval_action if mode == 'eval' else 'sample'
        if info.get('action_rule', legacy_rule) != expected_rule or info.get('reward_mode', 'survival') != reward_mode:
            raise ValueError(f'{folder}: action rule or reward differs from this experiment')
        if info.get('ninjutsu_probability') != getattr(args, 'ninjutsu_probability', None):
            raise ValueError(f'{folder}: ninjutsu rule differs from this experiment')
        complete = info.get('truncated') is False
        if (not complete and mode == 'eval' and timer is not None and info.get('outcome') == 'timeout'
                and info.get('worker_exit') == 0 and info.get('worker_error') is None and (folder/'worker.jsonl').is_file()):
            # A wall-clock safeguard can end the collector after the actual HUD reached zero.
            complete = verify_round(folder, timer)['problem'] is None
        if getattr(args, 'require_highest_training', False) and complete:
            params = folder / 'parameters.png'
            if not params.is_file() or digest(params) != info.get('parameters_sha256') or not highest_settings(image(params)):
                raise ValueError(f'{folder}: missing or invalid settings evidence for this round')
        evidence_present = (folder / 'worker.jsonl').is_file() and (mode == 'eval' or (folder / 'rollout.jsonl').is_file())
        if (evidence_present and complete and info.get('delivered') and info.get('training_entries') == 1
                and info.get('clock_readings', 0) >= 2 and info.get('observed_game_seconds', 0) > 0):
            if info.get('worker_build') is not None and info['worker_build'] != args.worker_build:
                raise ValueError(f'{folder}: Worker host or managed DLL differs from the pinned build')
            if checkpoint_hashes(checkpoint) != frozen:
                raise ValueError(f'{checkpoint}: frozen checkpoint changed during episode')
            return folder
    raise RuntimeError(f'{stage}: three attempts yielded no complete fight with measured game time')


def evaluate(args, checkpoint, stage, seed, generation, transitions, timer, frozen):
    summary = {'generation': generation, 'checkpoint': str(checkpoint), 'checkpoint_sha256': frozen[0], 'actor': frozen[1],
               'training_transitions': transitions, 'eval_action': args.eval_action, 'evaluations': [], 'passed': 0}
    seen = []
    for number in count(1):
        folder = fight(args, checkpoint, stage / 'eval', 'eval', number, seed+number, frozen, timer=timer)
        result_path = folder / 'verification.json'
        # Reuse early failures only while their inputs have not changed; always reconfirm a passing series.
        inputs = hashlib.sha256()
        for path in [folder / 'worker.jsonl', *sorted(folder.glob('frame-*.png'))]:
            stat = path.stat()
            inputs.update(f'{path.name}:{stat.st_size}:{stat.st_mtime_ns}\n'.encode())
        signature = inputs.hexdigest()
        result = read(result_path) if result_path.exists() else {}
        if result.get('problem') is None or result.get('input_signature') != signature:
            result = {**verify_round(folder, timer), 'input_signature': signature}
            record(result_path, result)
        hashes = (result['first_frame_sha256'], result['zero_frame_sha256'], result['log_sha256'])
        episode = read(folder / 'episode.json')
        build = episode.get('worker_build')
        problem = result['problem']
        if problem is None:
            if build != args.worker_build:
                problem = 'pending: Worker host and managed DLL hashes unconfirmed'
            elif not all(hashes) or any(any(a == b for a, b in zip(hashes, earlier)) for earlier in seen):
                problem = 'missing or duplicate fight evidence'
            else:
                seen.append(hashes)
        summary['passed'] = len(seen)
        summary['attempts'] = sum(p.is_dir() and bool(re.fullmatch(r'round-\d+(?:-retry-\d+)?', p.name))
                                  for p in (stage / 'eval').iterdir())
        checkpoints = result['checkpoints']
        left = checkpoints[-1]['seconds_left'] if checkpoints else None
        live_left = episode.get('last_seconds_left')
        if live_left is None and episode.get('game_elapsed_since_600_at_last_reading') is not None:
            live_left = round(600-episode['game_elapsed_since_600_at_last_reading'], 1)
        summary['evaluations'].append({'round': str(folder), 'seed': seed+number, 'problem': problem, 'last_seconds_left': left,
                                       'worker_build': build, 'live_last_seconds_left': live_left,
                                       'live_minus_screenshot_seconds': (round(live_left-left, 1)
                                                                         if None not in (live_left, left) else None),
                                       'elapsed_game_seconds': round(600-left, 1) if left is not None else None,
                                       'continuous_from_start': bool(checkpoints and (result['problem'] is None or
                                           result['problem'].startswith(('battle ended', 'pending: inspect the final frames'))))})
        record(stage / 'progress.json', summary)
        record(args.output / 'progress.json', summary)
        print(json.dumps(summary, ensure_ascii=False), flush=True)
        if len(seen) == 3:
            return True
        if not seen and number >= getattr(args, 'min_eval_episodes', 1):
            return False


def train(args):
    pause_if_requested(args.output)
    if args.shaped_generations < 0:
        raise ValueError('--shaped-generations must be nonnegative')
    collection_episodes = getattr(args, 'collect_episodes', 2)
    if collection_episodes < 1:
        raise ValueError('--collect-episodes must be positive')
    min_eval_episodes = getattr(args, 'min_eval_episodes', 1)
    if not 1 <= min_eval_episodes <= 6:
        raise ValueError('--min-eval-episodes must be between one and six')
    retain_best = getattr(args, 'retain_best', False)
    if retain_best and (not args.evaluate_initial or min_eval_episodes < 3):
        raise ValueError('--retain-best needs an initial evaluation and at least three frozen fights per candidate')
    if not highest_settings(image(args.parameters)):
        raise ValueError('Settings evidence must show 140% ATK, 300% HP, double time and SS+6')
    args.output.mkdir(exist_ok=True, parents=True)
    checkpoint = args.checkpoint
    frozen = checkpoint_hashes(checkpoint)
    timer = Countdown(args.assets / 'ocr/ppocrv6-small')
    args.worker_build = worker_hashes(args.worker)
    config = {'source': frozen[0], 'actor': frozen[1], 'parameters': digest(args.parameters), 'seed': args.seed,
              'worker': str(args.worker.resolve()), 'worker_build': args.worker_build,
              'folder': str(args.folder.resolve()), 'index': args.index,
              'shaped_generations': args.shaped_generations, 'eval_action': args.eval_action}
    config_path = args.output / 'config.json'
    config['require_highest_training'] = getattr(args, 'require_highest_training', False)
    config['collect_episodes'] = collection_episodes
    config['min_eval_episodes'] = min_eval_episodes
    config['retain_best'] = retain_best
    config['ninjutsu_probability'] = getattr(args, 'ninjutsu_probability', None)
    if config['ninjutsu_probability'] is not None and not 0 <= config['ninjutsu_probability'] <= 1:
        raise ValueError('--ninjutsu-probability must be between zero and one')
    if config_path.exists():
        previous = read(config_path)
        if 'worker_build' not in previous:
            # A pre-hash experiment can continue; only subsequently recorded episodes have a proven build.
            config.pop('worker_build')
        previous.setdefault('actor', frozen[1])  # Older configs pinned the matching .zip only.
        previous.setdefault('eval_action', 'greedy')
        previous.setdefault('shaped_generations', 0)
        previous.setdefault('require_highest_training', False)
        previous.setdefault('collect_episodes', 2)
        previous.setdefault('min_eval_episodes', 1)
        previous.setdefault('retain_best', False)
        previous.setdefault('ninjutsu_probability', None)
        if previous != config:
            raise ValueError('An existing experiment uses different settings, weights, device or reward/action rules')
    record(config_path, config)
    if args.evaluate_initial and evaluate(args, checkpoint, args.output / 'initial',
                                         args.seed-10, 'initial', 0, timer, frozen):
        return
    best_score = evaluation_score(read(args.output / 'initial/progress.json'), min_eval_episodes) if retain_best else None
    generation = 0
    while True:
        stage = args.output / f'gen-{generation:03}'
        stage.mkdir(exist_ok=True)
        seed = args.seed + generation * max(100, collection_episodes + 10)
        reward_mode = 'shaped' if generation < args.shaped_generations else 'survival'
        collected = [fight(args, checkpoint, stage / 'collect', 'collect', i+1, seed+i, frozen, reward_mode)
                     for i in range(collection_episodes)]
        destination = stage / 'updated'
        version = 1
        while destination.exists() and not (destination / 'update.json').is_file():
            version += 1
            destination = stage / f'updated-retry-{version}'
        if not destination.exists():
            pause_if_requested(args.output)
            subprocess.run([sys.executable, '-m', 'tools.models.update_hayabusa_policy',
                            '--checkpoint', str(checkpoint), '--output', str(destination),
                            '--reward', reward_mode, *map(str, collected)], check=True)
        update = read(destination / 'update.json')
        episodes = update['episodes']
        if (update['source_zip_sha256'] != frozen[0] or update['source_onnx_sha256'] != frozen[1]
                or update.get('reward_mode', 'survival') != reward_mode
                or [e['sha256'] for e in episodes] != [digest(f / 'rollout.jsonl') for f in collected]
                or any(e.get('worker_sha256') != digest(f / 'worker.jsonl') for e, f in zip(episodes, collected)
                       if 'worker_sha256' in e or reward_mode == 'shaped')):
            raise ValueError(f'{destination}: the update and collected episodes do not match')
        candidate = destination / 'policy.zip'
        candidate_hashes = checkpoint_hashes(candidate)
        if candidate_hashes != (update['checkpoint']['zip_sha256'], update['checkpoint']['sha256']):
            raise ValueError(f'{candidate}: saved candidate differs from its recorded update')
        if evaluate(args, candidate, stage, seed+max(10, collection_episodes),
                    generation, update['training_transitions'], timer, candidate_hashes):
            return
        if retain_best:
            score = evaluation_score(read(stage / 'progress.json'), min_eval_episodes)
            if score is not None and (best_score is None or score > best_score):
                checkpoint, frozen, best_score = candidate, candidate_hashes, score
            record(stage / 'selection.json', dict(next_checkpoint=str(checkpoint), checkpoint_sha256=frozen[0],
                                                  actor_sha256=frozen[1], selected_score=best_score, candidate_score=score))
        else:
            checkpoint, frozen = candidate, candidate_hashes
        generation += 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--checkpoint', required=True, type=Path)
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--parameters', required=True, type=Path)
    parser.add_argument('--worker', required=True, type=Path)
    parser.add_argument('--folder', required=True, type=Path)
    parser.add_argument('--index', required=True, type=int)
    parser.add_argument('--assets', type=Path, default=resource_root() / 'assets')
    parser.add_argument('--hide-game-window', action='store_true')
    parser.add_argument('--record-policy-frames', action='store_true')
    parser.add_argument('--require-highest-training', action='store_true', help='record maximum settings in every independent round')
    parser.add_argument('--evaluate-initial', action='store_true', help='evaluate the starting candidate before updating it')
    parser.add_argument('--collect-episodes', type=int, default=2, help='fresh independent training fights per PPO update')
    parser.add_argument('--min-eval-episodes', type=int, default=1, help='frozen fights before rejecting a candidate with zero passes')
    parser.add_argument('--retain-best', action='store_true',
                        help='collect each new batch with the checkpoint leading on verified finishes then median survival')
    parser.add_argument('--ninjutsu-probability', type=float,
                        help='use the same fixed cast probability per ready period in collection and evaluation')
    parser.add_argument('--seed', type=int, default=1850)
    parser.add_argument('--shaped-generations', type=int, default=0,
                        help='use clock progress minus observed hits for the first N updates')
    parser.add_argument('--eval-action', choices=('greedy', 'sample'), default='greedy')
    train(parser.parse_args())


if __name__ == '__main__':
    main()
