"""Replay the published daily policies against local recordings with mock input."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess

from ninja3_assistant.paths import project_root, published_worker
from tools.testing.worker_replay import select_runner


def bounty_s_115602(assets):
    manifest = json.loads((Path(__file__).parent/'fixtures/bounty_s_115602.json').read_text(encoding='utf-8'))
    directory = project_root()/'tests/fixtures'/manifest['directory']
    command = ['verify-daily-bounty', '--rapid', '--rank-board-model', assets/'rank-s-board.onnx',
               '--expected-taps', json.dumps(manifest['expectedTaps'])]
    errors = []
    for role, frame in manifest['frames'].items():
        path = directory/frame['file']
        if not path.is_file():
            errors.append(f'missing fixture: {path}')
            continue
        with path.open('rb') as stream:
            actual = hashlib.file_digest(stream, 'sha256').hexdigest()
        if actual != frame['sha256']:
            errors.append(f'SHA-256 mismatch: {path} (expected {frame["sha256"]}, got {actual})')
        command.extend([f'--{role}', path])
    if errors:
        raise ValueError('\n'.join(errors))
    return command


def cases(assets):
    fixtures = project_root() / 'tests/fixtures'
    daily = fixtures/'evidence/2026-11-16/daily-exploration'
    runs = fixtures/'runtime/daily-cleanup/runs'
    friends = runs/'20261123-101755-784400-friend_rice'
    pet = runs/'20261119-115110-740100-pet_feed'
    events = runs/'20261119-144753-036000-bounty-S'
    shop = runs/'20261123-101426-290900-daily_shop'
    orders = runs/'20261123-101313-561800-bounty_shop'
    arena = runs/'20261123-102014-795500-arena_reward'
    quiz = fixtures/'evidence/2026-11-18/daily-exploration'
    current_quiz = fixtures/'evidence/2026-11-23/daily-stability'
    yield 'monthly', ['verify-monthly', '--before', daily/'084337-login-check.png', '--after', daily/'085540-activities.png']
    signin = fixtures/'evidence/2026-12-10/season-update'
    yield 'limited', ['verify-limited', '--claimable', signin/'season-landing-185.png',
                      '--reward', signin/'signin-reward-185.png', '--claimed', signin/'signin-complete-calendar-185.png']
    for task, before, after in (
        ('blessing', '090013-family-blessing', '090104-blessing-done'),
        ('weapon', '084640-weapons-free', '084716-weapon-done'),
    ):
        yield task, ['verify-free', '--task', task, '--before', daily/(before+'.png'), '--after', daily/(after+'.png')]
    yield 'curse', ['verify-activity-settlement', '--activity', 'curse-entry', '--repository', project_root()]
    yield 'bounty_shop', ['verify-shop', '--scroll', orders/'0003-bounty_shop-swipe.png',
                          '--before', orders/'0004-bounty_shop-tap.png', '--prompt', orders/'0005-bounty_dialog-tap.png']
    yield 'daily_shop', ['verify-shop', '--before', shop/'0002-daily_shop-tap.png', '--prompt', shop/'0003-shop_dialog-tap.png']
    yield 'house', ['verify-house', '--before', daily/'095937-house-loaded.png', '--prompt', daily/'100018-house-reward-done.png',
                    '--after', daily/'100048-house-resumed.png']
    yield 'bounty_s', ['verify-daily-bounty', '--hub', events/'0002-bounty_hub-tap.png', '--tasks', events/'0004-bounty_tasks-tap.png',
                       '--board', events/'0017-bounty_order-tap.png', '--rank-board-model', assets/'rank-s-board.onnx']
    yield 'friend_rice', ['verify-friend-rice', '--inbox', friends/'0002-friend-rice-inbox-tap.png',
                          '--friends', friends/'0004-friend-list-tap.png']
    trial = fixtures/'evidence/2026-11-23/village-trial'
    yield 'village', ['verify-village', '--hall', trial/'152914.922-hall-entry.png',
                      '--before', trial/'154343.416-stage-46-highlighted.png', '--sweep',
                      '--locked-end', fixtures/'evidence/2026-11-23/instance-login/final-dual-release/village-152/190306.060.png']
    yield 'rank', ['verify-rank', '--daily', daily/'104338-hidden-state.png', '--daily-done', daily/'145556-rank-next-tier.png',
                   '--weekly', daily/'145537-rank-preview-settled.png', '--weekly-done', daily/'152918-rank-weekly-done.png']
    yield 'pet_feed', ['verify-pet', '--before', pet/'0003-pet-routes-tap.png', '--selected', pet/'0004-pet-routes-swipe.png',
                       '--after', runs/'20261123-102007-452500-pet_feed/0000-home-done.png']
    yield 'arena_reward', ['verify-arena', '--lobby', arena/'0003-arena-tap.png', '--menu', arena/'0004-arena-menu-tap.png',
                           '--home', arena/'0005-home-done.png']
    yield 'landlady_quiz', ['verify-quiz', '--before', quiz/'113408-landlady-question-one.png',
                            '--after', quiz/'113429-landlady-result-one.png',
                            '--numeric-question', current_quiz/'154434.428-quiz-number-options.png',
                            '--numeric-feedback', current_quiz/'155307.717-quiz-number-feedback.png',
                            '--short-question', current_quiz/'155349.758-quiz-short-option.png']
    yield 'bounty', ['verify-activity-settlement', '--activity', 'bounty', '--repository', project_root()]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--worker', type=Path, default=published_worker())
    parser.add_argument('--runner', type=Path, help='Published Ninja3Worker.Tests executable for this Worker')
    parser.add_argument('--assets', type=Path, help='Worker assets directory; defaults to the packaged sibling directory')
    parser.add_argument('--tasks', nargs='+', help='Run selected daily task IDs or the extra bounty_s_115602 recording')
    args = parser.parse_args()
    worker = args.worker.resolve()
    assets = (args.assets or worker.parent/'assets').resolve()
    checklist = dict(cases(assets))
    selected = args.tasks or checklist
    if missing := set(selected) - checklist.keys() - {'bounty_s_115602'}:
        parser.error(f'unknown tasks: {sorted(missing)}')
    runner = select_runner(worker, args.runner)
    passed = True
    for task in selected:
        try:
            options = bounty_s_115602(assets) if task == 'bounty_s_115602' else checklist[task]
        except ValueError as error:
            print(json.dumps({'task': task, 'passed': False, 'result': str(error)}, ensure_ascii=False), flush=True)
            passed = False
            continue
        command = [str(runner), '--mode', *map(str, options), '--assets', str(assets)]
        run = subprocess.run(command, cwd=project_root(), capture_output=True, encoding='utf-8', timeout=90)
        events = [json.loads(line) for line in run.stdout.splitlines() if line.strip()]
        result = next((event['value'] for event in events if event.get('event') == 'verification'), {})
        ok = run.returncode == 0 and result.get('verified') is True
        print(json.dumps({'task': task, 'passed': ok, 'result': result if ok else events or run.stderr},
                         ensure_ascii=False), flush=True)
        passed &= ok
    return 0 if passed else 1


if __name__ == '__main__':
    raise SystemExit(main())
