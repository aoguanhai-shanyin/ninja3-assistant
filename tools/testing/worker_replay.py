"""Run an offline replay against the selected Worker's managed assembly."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess

from ninja3_assistant.paths import project_root, published_worker


def select_runner(worker, runner=None):
    worker = Path(worker).resolve(strict=True)
    worker_dll = worker.with_name('Ninja3Worker.dll')
    if runner is None:
        # Packages built before the test project was split contain their own replay code.
        output = subprocess.check_output([worker, '--help'], encoding='utf-8')
        if any(event['event'] == 'help' and 'verify' in event['value']
               for event in map(json.loads, output.splitlines())):
            return worker
        with worker_dll.open('rb') as stream:
            checksum = hashlib.file_digest(stream, 'sha256').hexdigest()
        release_runner = project_root() / 'build/ninja3-net11/replay' / checksum / 'Ninja3Worker.Tests.exe'
        runner = release_runner if release_runner.is_file() else project_root() / 'build/worker-tests/Ninja3Worker.Tests.exe'
    runner = Path(runner).resolve(strict=True)
    runner_dll = runner.with_name('Ninja3Worker.dll')
    with worker_dll.open('rb') as target, runner_dll.open('rb') as tested:
        if hashlib.file_digest(target, 'sha256').digest() != hashlib.file_digest(tested, 'sha256').digest():
            raise ValueError(f'{runner} was built against a different Ninja3Worker.dll than {worker}')
    return runner


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('--worker', type=Path, default=published_worker())
    parser.add_argument('--runner', type=Path, help='Published Ninja3Worker.Tests executable for this Worker')
    parser.add_argument('--mode', required=True)
    args, options = parser.parse_known_args()
    if args.mode != 'verify' and not args.mode.startswith('verify-'):
        parser.error('expected a verification mode')
    runner = select_runner(args.worker, args.runner)
    if '--assets' not in options:
        options += ['--assets', args.worker.resolve().parent / 'assets']
    return subprocess.run([runner, '--mode', args.mode, *options]).returncode


if __name__ == '__main__':
    raise SystemExit(main())
