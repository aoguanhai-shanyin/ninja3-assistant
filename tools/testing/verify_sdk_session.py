"""Check direct capture and touch calls against a temporary recording MuMu SDK."""
import argparse
import base64
from collections import Counter
import json
import os
from pathlib import Path
import subprocess
import tempfile

import cv2
import numpy as np

from tools.testing.worker_replay import select_runner


FIXTURES = Path(__file__).with_name('fixtures').resolve()


def verify_calls(log, *, capture, down=0, up=0, pending=0):
    lines = [line.split() for line in log.read_text().splitlines()]
    operations = [op for _, op, _ in lines]
    counts = Counter(operations)
    expected_start = ['connect', *(['display-pending'] * pending), 'display', 'dimensions']
    if (len(set(pid for pid, _, _ in lines)) != 1 or
            len(set(handle for _, _, handle in lines)) != 1 or
            operations[:len(expected_start)] != expected_start or
            operations[-1:] != ['disconnect'] or
            counts['connect'] != 1 or counts['disconnect'] != 1 or counts['invalid-disconnect'] or
            bool(counts['capture']) != capture or counts['down'] != down or counts['up'] != up):
        raise AssertionError(f'Unexpected SDK traffic: {lines[:15]} ... {lines[-4:]}')
    if down and operations[operations.index('capture') + 1] != 'display':
        raise AssertionError('The game display was not rechecked on the capture connection.')
    if up and not operations.index('capture') < operations.index('down') < operations.index('up'):
        raise AssertionError(f'Unexpected touch order: {operations}')
    print(dict(counts), flush=True)


def verify_screenshot(command, root, env):
    expected = np.zeros((720, 1280, 3), dtype=np.uint8)
    expected[:120, :200] = (50, 100, 220)
    expected[-60:, -100:] = (230, 10, 40)
    pixels = root / 'synthetic.rgba'
    pixels.write_bytes(cv2.cvtColor(expected, cv2.COLOR_BGR2RGBA)[::-1].tobytes())
    output = subprocess.check_output([*command, '--mode', 'screenshot'], cwd=root,
                                     env={**env, 'NINJA_TEST_SDK_FRAME': str(pixels)}, timeout=20)
    events = [json.loads(line) for line in output.splitlines()]
    image = next(event['value'] for event in events if event['event'] == 'screenshot')
    png = np.frombuffer(base64.b64decode(image, validate=True), dtype=np.uint8)
    if not np.array_equal(cv2.imdecode(png, cv2.IMREAD_COLOR), expected):
        raise AssertionError('Worker screenshot did not match the simulated SDK frame.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--worker', required=True, type=Path)
    parser.add_argument('--runner', type=Path, help='Replay executable built against the selected Worker')
    parser.add_argument('--dotnet', help=argparse.SUPPRESS)  # Accepted by older callers.
    parser.add_argument('--preset-image', type=Path, help='Optional local preset screenshot for the production OCR flow')
    args = parser.parse_args()
    worker = args.worker.resolve(strict=True)
    runner = select_runner(worker, args.runner)
    with tempfile.TemporaryDirectory(prefix='ninja-sdk-') as temp:
        root = Path(temp)
        sdk = root / 'nx_main' / 'sdk'
        sdk.mkdir(parents=True)
        # MSVC background processes can retain the compiler's working directory after linking.
        subprocess.run(['cmd.exe', '/d', '/c', 'build_mumu_sdk.cmd', str(sdk)], cwd=FIXTURES, check=True)
        log = root / 'calls.log'
        env = {**os.environ, 'NINJA_TEST_SDK_LOG': str(log)}
        device = ['--folder', str(root), '--index', '1']
        command = [worker, *device]
        sdk_check = [runner, *device, '--mode', 'verify-sdk-session']
        subprocess.run(sdk_check, cwd=root, env=env, timeout=120, check=True)
        verify_calls(log, capture=True, down=2, up=2)
        log.unlink()
        starting = {**env, 'NINJA_TEST_SDK_STARTING': '1'}
        subprocess.run([*sdk_check, '--starting'], cwd=root, env=starting, timeout=120, check=True)
        verify_calls(log, capture=True, down=2, up=2, pending=2)
        log.unlink()
        subprocess.run([*sdk_check, '--cancel-start'], cwd=root, env=starting, timeout=120, check=True)
        stopped = [line.split() for line in log.read_text().splitlines()]
        if [op for _, op, _ in stopped] != ['connect', 'display-pending', 'disconnect'] or len({h for _, _, h in stopped}) != 1:
            raise AssertionError(f'Stopped startup retained a connection or attempted input: {stopped}')
        log.unlink()
        for suffix in ('mi', 'm4399', 'testchannel'):
            verify_screenshot(command, root, {**env, 'NINJA_TEST_SDK_PACKAGE': f'com.pandadastudio.ninjamustdie3.{suffix}'})
            verify_calls(log, capture=True)
            log.unlink()
        failure = subprocess.run([*command, '--mode', 'screenshot'], cwd=root, capture_output=True,
                                 env={**env, 'NINJA_TEST_SDK_FAIL_CAPTURE': '1'}, timeout=20)
        if failure.returncode == 0 or not any(json.loads(line)['event'] == 'error' for line in failure.stdout.splitlines()):
            raise AssertionError(f'Capture failure was not reported: {failure.stdout!r}')
        verify_calls(log, capture=False)
        for operation, status in (('DOWN', -2), ('UP', -3)):
            log.unlink()
            failure = subprocess.run(sdk_check, cwd=root, capture_output=True,
                                     env={**env, f'NINJA_TEST_SDK_FAIL_{operation}': '1'}, timeout=20)
            events = [json.loads(line) for line in failure.stdout.splitlines()]
            if failure.returncode == 0 or not any(
                    event['event'] == 'error' and f'状态 {status}' in event['value'] for event in events):
                raise AssertionError(f'Touch failure was not reported: {events!r}')
            verify_calls(log, capture=True, down=1, up=int(operation == 'UP'))
        if args.preset_image:
            image = cv2.imread(str(args.preset_image))
            if image is None or image.shape != (720, 1280, 3):
                raise ValueError('Preset fixture must be a 1280x720 image.')
            pixels = root / 'preset.rgba'
            pixels.write_bytes(cv2.cvtColor(image, cv2.COLOR_BGR2RGBA)[::-1].tobytes())
            log.unlink()
            with subprocess.Popen([*command, '--mode', 'confirm-preset'], cwd=root,
                                  env={**env, 'NINJA_TEST_SDK_FRAME': str(pixels)}, stdin=subprocess.PIPE,
                                  stdout=subprocess.PIPE, stderr=subprocess.PIPE) as process:
                try:
                    process.wait(timeout=20)  # Keep stdin open while the dialog is recognized.
                finally:
                    if process.poll() is None:
                        process.kill()
                output, error = process.communicate()
            events = [json.loads(line) for line in output.splitlines()]
            if process.returncode or {'event': 'preset', 'value': {'confirmed': True}} not in events:
                raise AssertionError(f'Preset confirmation failed: {events!r} {error!r}')
            verify_calls(log, capture=True, down=1, up=1)


if __name__ == '__main__':
    main()
