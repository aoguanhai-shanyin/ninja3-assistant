"""Compare open-loop replay motion with delivered 185 keys and independently observed body centers."""
import argparse
from bisect import bisect_right
from dataclasses import dataclass
import json
from pathlib import Path

import numpy as np

from ninja3_assistant.combat.hayabusa.replay_env import HayabusaReplayEnv, ReplayEpisode
from tools.models.fit_hayabusa_motion import estimate_height, fit


@dataclass
class Frame:
    time: float
    generation: int
    sequence: int
    height: float | None
    x: float | None
    below: bool | None
    advancing: bool


def read_run(folder):
    episode = json.loads((folder/'episode.json').read_text(encoding='utf8'))
    if episode.get('truncated') is not False:
        raise ValueError(f'{folder}: incomplete fight')
    with (folder/'rollout.jsonl').open(encoding='utf8') as stream:
        steps = {(s['generation'], s['sequence']): s for line in stream if (s := json.loads(line))}
    frames, presses, by_key = [], [], {}
    with (folder/'worker.jsonl').open(encoding='utf-8-sig') as stream:
        for line in stream:
            if '"hayabusa_observation"' not in line and '"hayabusa_action"' not in line:
                continue
            row = json.loads(line)
            v = row['value']
            if row['event'] == 'hayabusa_observation':
                screen = v['screen']
                stamp, hud, body = screen['frame'], screen.get('dodgeControls'), screen.get('player')
                time = stamp['capturedAt']/v['frequency']
                rope = screen.get('ropeHeight')
                # Appearance, health bar and hit-flash recovery all use exactly .5 confidence.
                # Use direct detector boxes for the endpoints and never use target body as an input.
                x = h = None
                if body and rope is not None and body['confidence'] >= .4 and body['confidence'] != .5:
                    x = (body['left']+body['right'])/2
                    h = (body['top']+body['bottom'])/2-rope
                    if not -350 <= h <= 140:
                        x = h = None
                key = (stamp['generation'], stamp['sequence'])
                step = steps[key]
                active = step.get('progress_known') and step['game_seconds'] > 0 and not (
                    step.get('after_confirmed_end') or step.get('life_lost'))
                f = Frame(time, *key, h, x, hud['rightUp'] if hud else None, bool(active))
                frames.append(f)
                by_key[key] = f
            elif row['event'] == 'hayabusa_action' and v['delivered'] and v['action']:
                if not v.get('startedQpc') or not v.get('frequency'):
                    raise ValueError(f'{folder}: missing SDK down time')
                f = by_key[(v['generation'], v['sequence'])]
                t, a = v['startedQpc']/v['frequency'], v['action']
                step = steps[(v['generation'], v['sequence'])]
                if step.get('down_s') != t or step['action'] != a or not step['delivered']:
                    raise ValueError(f'{folder}: action receipt and rollout disagree')
                move = None if f.below is None else (
                    ('FlipUp' if f.below else 'Jump') if a == 2 else
                    'Roll' if f.below else 'Drop' if f.height is not None and f.height < -70 else 'FlipDown')
                presses.append((t, f.generation, a, move))
    return frames, sorted(presses)


def replay(first, end, presses, history=None, history_presses=()):
    seed = history or first
    times = np.array([seed.time, end])
    centers = np.array([[0., seed.height], [0., seed.height]])
    clip = ReplayEpisode('window', '', times, centers, [True, True], np.zeros((2, 15)), [(), ()])
    env = HayabusaReplayEnv([clip])
    env.reset(options={'episode_index': 0})
    if history:
        for t, _, a, _ in history_presses:
            env.height = env._advance(t)
            env._press(a, t)
        env.origin += first.height-env._advance(first.time)
        env.height, env.below = first.height, first.below
    for t, _, a, _ in presses:
        env.height = env._advance(t)
        env._press(a, t)
    return env._advance(end)


def window_rows(folder, coefficients):
    frames, presses = read_run(folder)
    press_times = [p[0] for p in presses]
    for i, start in enumerate(frames):
        if start.height is None or start.below is None:
            continue
        prior = next((p for p in reversed(frames[max(0, i-3):i]) if p.generation == start.generation
                      and p.height is not None and abs(p.x-start.x) < 60 and .04 < start.time-p.time <= .32), None)
        velocity = np.clip((start.height-prior.height)/(start.time-prior.time), -1200, 1200) if prior else 0.
        past = []
        for k in range(i-1,-1,-1):
            p = frames[k]
            if (start.time-p.time > .8 or p.generation != start.generation or not p.advancing or p.below is None
                    or frames[k+1].time-p.time > .35):
                break
            if p.height is not None and abs(p.x-start.x) < 60 and start.time-p.time >= .16:
                past.append(p)
        history = min(past,key=lambda p: abs(start.time-p.time-.55)) if past else None
        first_press = bisect_right(press_times, start.time)
        history_presses = presses[bisect_right(press_times, history.time):first_press] if history else []
        for j in range(i+1, len(frames)):
            end = frames[j]
            dt = end.time - start.time
            if (dt > .6 or end.generation != start.generation or end.time-frames[j-1].time > .35
                    or end.below is None or not frames[j-1].advancing):
                break
            if dt < .2 or end.height is None or abs(end.x-start.x) >= 60:
                continue
            after = bisect_right(press_times, start.time)
            before_end = bisect_right(press_times, end.time)
            actions = presses[after:before_end]
            if any(p[1] != start.generation or p[3] is None for p in actions):
                continue
            kinds = set('jump' if p[3] == 'Jump' else 'roll' if p[3] == 'Roll' else 'flip' for p in actions)
            group = next(iter(kinds)) if len(kinds) == 1 else 'mixed' if kinds else 'wait'
            simulated = replay(start, end.time, actions)
            warm = replay(start, end.time, actions, history, history_presses)
            last = presses[before_end-1] if before_end else None
            if last and last[1] == start.generation and start.time-.42 <= last[0]:
                age, move = end.time-last[0], last[3]
            else:
                age, move = 1., ''
            learned = estimate_height(coefficients, height=start.height, velocity=velocity, elapsed=dt,
                                      previous_up=start.below, current_up=end.below, has_velocity=prior is not None,
                                      last_key_age=age, last_move=move)
            # Fit a correction to the replay, using starting pose and the received physical keys only.
            change = (simulated-start.height)/160
            row = [1, start.height/160, change, float(start.below), np.clip(velocity*dt/160, -2, 2)]
            for k in (1, 2):
                ages = [end.time-p[0] for p in actions if p[2] == k]
                age = ages[-1] if ages else 0.
                row.extend((int(bool(ages)), age, age**2, age*start.below, age*start.height/160))
            yield {'run': str(folder), 't': start.time, 'seconds': dt, 'group': group,
                   'generation': start.generation, 'first_sequence': start.sequence, 'last_sequence': end.sequence,
                   'actual': end.height,
                   'start': start.height, 'replay': simulated, 'warm_replay': warm,
                   'learned_with_end_hud': learned[0] if learned else None,
                   'row': row, 'down': [[p[0]-start.time,p[2]] for p in actions]}


def scores(rows):
    summary = {}
    for key in ('start', 'replay', 'warm_replay', 'candidate', 'learned_with_end_hud'):
        error = np.asarray([r[key]-r['actual'] for r in rows if r[key] is not None])
        if len(error):
            summary[key] = {'windows': len(error), 'mae_px': round(float(abs(error).mean()), 2),
                            'bias_px': round(float(error.mean()), 2), 'p80_px': round(float(np.percentile(abs(error), 80)), 2)}
    return summary


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--train', type=Path, nargs='+', required=True)
    parser.add_argument('--holdout', type=Path, nargs='+', required=True)
    parser.add_argument('--motion-model', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    if set(p.resolve() for p in args.train) & set(p.resolve() for p in args.holdout):
        parser.error('training and holdout must be disjoint complete runs')
    if args.output.exists():
        parser.error('use a new output directory')
    model = json.loads(args.motion_model.read_text(encoding='utf8'))
    train, held = [[r for p in paths for r in window_rows(p, model['coefficients'])]
                   for paths in (args.train, args.holdout)]
    coef = fit(np.array([r['row'] for r in train]), np.array([r['actual']-r['replay'] for r in train]))
    for r in held:
        r['candidate'] = float(np.clip(r['replay']+np.dot(r['row'], coef), -350, 140))
    cohorts = {'all': held, 'within_learned_domain': [r for r in held if r['learned_with_end_hud'] is not None]}
    cohorts.update({p.as_posix(): [r for r in held if r['run'] == str(p)] for p in args.holdout})
    cohorts.update({name: [r for r in held if r['group'] == name] for name in ('wait','flip','jump','roll','mixed')})
    cohorts.update({f'single_{name}': [r for r in held if r['group'] == name and len(r['down']) == 1]
                    for name in ('flip','jump','roll')})
    cohorts.update({f'horizon_{lo:g}_{hi:g}': [r for r in held if lo <= r['seconds'] < hi]
                    for lo, hi in ((.2,.33),(.33,.48),(.48,.601))})
    result = {'method': 'real SDK down; direct detected body endpoints; candidate uses no end HUD',
              'train': list(map(str,args.train)), 'holdout': list(map(str,args.holdout)), 'train_windows': len(train),
              'learned_model': str(args.motion_model), 'correction_coefficients': coef.tolist(),
              'results': {key:scores(rows) for key,rows in cohorts.items()}}
    args.output.mkdir(parents=True)
    (args.output/'results.json').write_text(json.dumps(result, indent=2), encoding='utf8')
    with (args.output/'holdout-windows.jsonl').open('w', encoding='utf8') as stream:
        for r in held:
            stream.write(json.dumps(r)+'\n')
    print(json.dumps(result['results']['all']))


if __name__ == '__main__':
    main()
