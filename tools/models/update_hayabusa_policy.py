"""Fine-tune an SB3 PPO checkpoint on fresh stochastic MuMu episodes collected with its ONNX actor."""
import argparse
import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory

import numpy as np

from ninja3_assistant.combat.hayabusa.policy_features import ACTION_NAMES


def gae(steps, values, gamma, lam):
    """Use only delivered actions with an observed successor or an explicit terminal."""
    advantages = np.zeros(len(steps), np.float32)
    valid = np.zeros(len(steps), bool)
    for i in reversed(range(len(steps))):
        s = steps[i]
        if s['delivered'] is not True or s['reward'] is None or s.get('after_confirmed_end'):
            continue
        terminal = s['terminated'] or s.get('terminal_credit', False)
        if terminal:
            bootstrap = 0.
        elif i + 1 < len(steps):
            following = steps[i+1]
            if (s['truncated'] or following['generation'] != s['generation']
                    or not 0 < following['t'] - s['t'] <= .5):
                continue
            bootstrap = gamma * values[i+1]
        else:
            continue
        delta = s['reward'] + bootstrap - values[i]
        if not terminal and valid[i+1]:
            delta += gamma * lam * advantages[i+1]
        valid[i], advantages[i] = True, delta
    return valid, advantages


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def relay_boundary(folder, steps, meta):
    if 'relay_after_steps' in meta:
        return meta['relay_after_steps']
    # Old collector recorded the same free-choice event and observation keys in the raw Worker stream.
    positions = {(s['generation'], s['sequence']): i+1 for i, s in enumerate(steps)}
    boundary = 0
    with (folder / 'worker.jsonl').open(encoding='utf-8-sig') as stream:
        for line in stream:
            event = json.loads(line)
            if event['event'] == 'hayabusa_observation':
                frame = event['value']['screen']['frame']
                boundary = positions.get((frame['generation'], frame['sequence']), boundary)
            elif event['event'] == 'status' and event['value'] == '已识别单人训练免费接力。':
                return boundary
    return None


def update(checkpoint, folders, destination, reward_mode='survival'):
    import torch
    from stable_baselines3 import PPO
    from stable_baselines3.common.buffers import RolloutBuffer
    from stable_baselines3.common.logger import configure
    from tools.diagnostics.hayabusa_rollout import Policy, finish_steps, hit_event
    from tools.models.train_hayabusa_policy import actor_parameters, save_actor

    if destination.exists():
        raise FileExistsError(destination)
    manifest = json.loads(checkpoint.with_suffix('.manifest.json').read_text(encoding='utf8'))
    actor = Policy(checkpoint.with_suffix('.onnx'), 'eval', 0)
    policy_hash = actor.sha
    if (manifest['sha256'] != policy_hash or manifest['zip_sha256'] != sha(checkpoint)
            or manifest['feature_version'] != actor.version or tuple(manifest['actions']) != ACTION_NAMES):
        raise ValueError('Checkpoint, ONNX actor or feature contract does not match its export manifest')
    model = PPO.load(checkpoint, device='cpu')
    if model.observation_space.shape != (actor.size,):
        raise ValueError('SB3 observation space differs from the exported ONNX actor')
    model.set_logger(configure(None, []))
    torch.set_num_threads(1)
    episode_hashes = set()
    batches, reports = [], []
    for folder in folders:
        meta = json.loads((folder / 'episode.json').read_text(encoding='utf8'))
        if (meta.get('mode') != 'collect' or meta.get('action_rule', 'sample') != 'sample'
                or meta.get('policy_sha256') != policy_hash
                or meta.get('features') != actor.version or tuple(meta.get('actions', [])) != ACTION_NAMES
                or meta.get('training_entries') != 1 or meta.get('worker_error') is not None):
            raise ValueError(f'{folder}: requires one stochastic training episode from this exact frozen actor')
        if meta.get('clock_readings', 0) < 2 or meta.get('observed_game_seconds', 0) <= 0:
            raise ValueError(f'{folder}: no confirmed game-clock progress for survival reward')
        path = folder / 'rollout.jsonl'
        fingerprint = sha(path)
        if fingerprint in episode_hashes:
            raise ValueError(f'{folder}: duplicate rollout')
        episode_hashes.add(fingerprint)
        steps = [json.loads(line) for line in path.read_text(encoding='utf8').splitlines() if line.strip()]
        if (not steps or len(steps) != meta['steps'] or
                any(s['terminated'] or s['truncated'] for s in steps[:-1]) or
                steps[-1]['terminated'] == steps[-1]['truncated']):
            raise ValueError(f'{folder}: incomplete episode boundaries')
        x = np.asarray([s['observation'] for s in steps], np.float32)
        a = np.asarray([s['action'] for s in steps], np.int64)
        logp = np.asarray([s['logp'] for s in steps], np.float32)
        # Reconstruct observation coverage even for rollouts from the first live collector version.
        worker = folder / 'worker.jsonl'
        hits = None
        if reward_mode == 'shaped':
            with worker.open(encoding='utf-8-sig') as stream:
                hits = [hit_event(json.loads(line)['value']) for line in stream if '"hayabusa_hit"' in line]
        finish_steps(steps, hits, meta['outcome'], meta['truncated'], reward_mode, relay_boundary(folder, steps, meta))
        rewards = np.asarray([s['reward'] if s['reward'] is not None else 0. for s in steps], np.float32)
        if (x.shape != (len(steps), actor.size) or a.min() < 0 or a.max() >= len(ACTION_NAMES)
                or not all(np.isfinite(arr).all() for arr in (x, logp, rewards))):
            raise ValueError(f'{folder}: invalid rollout values')
        with torch.no_grad():
            old_values, old_logp, _ = model.policy.evaluate_actions(torch.from_numpy(x), torch.from_numpy(a))
        values = old_values.flatten().numpy()
        if not np.allclose(old_logp.numpy(), logp, atol=2e-5, rtol=2e-5):
            raise ValueError(f'{folder}: logged action probabilities disagree with the checkpoint')
        valid, advantages = gae(steps, values, model.gamma, model.gae_lambda)
        batches.append((x[valid], a[valid], rewards[valid], logp[valid], values[valid], advantages[valid]))
        reports.append({'folder': str(folder), 'sha256': fingerprint, 'worker_sha256': sha(worker),
                        'steps': len(steps), 'usable': int(valid.sum()),
                        'raw_hit_events': meta.get('hit_events'),
                        'reward_hit_events': sum(s['reward_hits'] for s in steps) if hits is not None else None})

    x, a, rewards, logp, values, advantages = [np.concatenate(parts) for parts in zip(*batches)]
    if len(x) < 2:
        raise ValueError('Need at least two delivered on-policy transitions with observed outcomes')
    buffer = RolloutBuffer(len(x), model.observation_space, model.action_space, device='cpu',
                           gamma=model.gamma, gae_lambda=model.gae_lambda)
    for i in range(len(x)):
        buffer.add(x[i], a[i:i+1], rewards[i:i+1], np.array([False]),
                   torch.from_numpy(values[i:i+1]), torch.from_numpy(logp[i:i+1]))
    buffer.advantages[:, 0] = advantages
    buffer.returns[:, 0] = advantages + values
    model.rollout_buffer = buffer
    model.batch_size = min(model.batch_size, len(x))
    before = actor_parameters(model.policy)
    model.train()
    model.num_timesteps += len(x)
    change = float(torch.linalg.vector_norm(actor_parameters(model.policy) - before))
    if not np.isfinite(change) or change == 0:
        raise ValueError('No finite update to the actor')
    destination.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(prefix='.ppo-', dir=destination.parent) as staging:
        ready = Path(staging) / 'candidate'
        ready.mkdir()
        exported = save_actor(model, ready / 'policy', x[::max(1, len(x)//160)])
        exported['onnx'] = str(destination / 'policy.onnx')
        (ready / 'policy.manifest.json').write_text(json.dumps(exported, indent=2), encoding='utf8')
        report = {'method': 'SB3 PPO on stochastic live Worker actions', 'source_checkpoint': str(checkpoint.resolve()),
                  'reward_mode': reward_mode,
                  'source_zip_sha256': manifest['zip_sha256'], 'source_onnx_sha256': policy_hash, 'episodes': reports,
                  'training_transitions': len(x), 'actor_change_l2': change, 'checkpoint': exported}
        (ready / 'update.json').write_text(json.dumps(report, indent=2), encoding='utf8')
        ready.rename(destination)
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--checkpoint', required=True, type=Path, help='source .zip next to its .onnx and .manifest.json')
    parser.add_argument('--output', required=True, type=Path, help='new output directory, leaving the source intact')
    parser.add_argument('--reward', choices=['shaped', 'survival'], default='survival')
    parser.add_argument('episodes', nargs='+', type=Path)
    args = parser.parse_args()
    print(json.dumps(update(args.checkpoint, args.episodes, args.output, args.reward), indent=2))


if __name__ == '__main__':
    main()
