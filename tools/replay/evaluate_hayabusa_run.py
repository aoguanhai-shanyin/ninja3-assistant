"""Summarize one Hayabusa Worker run per JSONL file, including interrupted runs."""

import argparse
import json
from pathlib import Path


OUTCOMES = {
    '隼白训练已确认胜利结算。': 'victory',
    '隼白训练已确认失败结算。': 'defeat',
    '隼白训练已到达十分钟时限。': 'timeout',
    '隼白生存训练已到达十八分钟保护时限。': 'timeout',
}


def summarize(path):
    outcome = 'no_settlement'
    boss_seen = False
    training_entries = 0
    hit_events = 0
    actions = None
    metrics = {}
    error = None
    finished = False
    with path.open(encoding='utf-8-sig') as stream:
        for number, line in enumerate(stream, 1):
            if not line.strip():
                continue
            try:
                event = json.loads(line)
                if isinstance(event, dict) and 'ok' in event and 'event' not in event:
                    continue  # assistant_control command reply
                if event['event'] == 'worker':
                    event = event['value']
                kind, value = event['event'], event['value']
            except (ValueError, KeyError, TypeError) as exc:
                raise ValueError(f'{path}:{number}: invalid Worker JSONL event') from exc
            if kind == 'status' and isinstance(value, str):
                boss_seen |= value == '已识别隼白战斗。'
                if value in OUTCOMES:
                    if outcome != 'no_settlement':
                        raise ValueError(f'{path}:{number}: expected one run per file')
                    outcome = OUTCOMES[value]
            elif kind == 'finished':
                if finished:
                    raise ValueError(f'{path}:{number}: expected one run per file')
                finished = True
            elif kind == 'error':
                error = value
            elif kind == 'training' and value == 'training-entered':
                training_entries += 1
            elif kind == 'hayabusa_hit':
                hit_events += 1
            elif kind == 'hayabusa_actions':
                actions = value
            elif kind == 'metrics':
                metrics = value
    # Action counts and timing distributions are cumulative Worker snapshots.
    touch = metrics.get('touch', {})
    return {
        'log': str(path), 'outcome': outcome, 'boss_seen': boss_seen,
        'worker_finished': finished, 'error': error, 'action_receipts': actions,
        'training_entries': training_entries,
        'observed_hit_events': hit_events,
        'capture_hz': metrics.get('captureHz'), 'recognition_hz': metrics.get('recognitionHz'),
        'immediate_latency': touch.get('immediateLatency'),
        'scheduled_lateness': touch.get('scheduledLateness'),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('logs', type=Path, nargs='+', help='raw Worker or assistant_control JSONL')
    args = parser.parse_args()
    try:
        reports = [summarize(path) for path in args.logs]
    except (OSError, ValueError) as exc:
        parser.exit(1, f'{exc}\n')
    print(json.dumps(reports, ensure_ascii=False, indent=2))


if __name__ == '__main__':
    main()
