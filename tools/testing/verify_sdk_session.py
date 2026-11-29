"""Check direct capture and touch calls against a temporary recording MuMu SDK."""
import argparse
from collections import Counter
import json
import os
from pathlib import Path
import subprocess
import tempfile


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
    if up and not operations.index('capture') < operations.index('down') < operations.index('up'):
        raise AssertionError(f'Unexpected touch order: {operations}')
    print(dict(counts), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--worker', required=True, type=Path)
    parser.add_argument('--dotnet', help=argparse.SUPPRESS)  # Accepted by older callers.
    parser.add_argument('--preset-image', type=Path, help='Optional local preset screenshot for the production OCR flow')
    args = parser.parse_args()
    worker = args.worker.resolve(strict=True)
    with tempfile.TemporaryDirectory(prefix='ninja-sdk-') as temp:
        root = Path(temp)
        sdk = root / 'nx_main' / 'sdk'
        sdk.mkdir(parents=True)
        # MSVC background processes can retain the compiler's working directory after linking.
        subprocess.run(['cmd.exe', '/d', '/c', 'build_mumu_sdk.cmd', str(sdk)], cwd=FIXTURES, check=True)
        log = root / 'calls.log'
        env = {**os.environ, 'NINJA_TEST_SDK_LOG': str(log)}
        command = [str(worker), '--folder', str(root), '--index', '1']
        sdk_check = [*command, '--mode', 'verify-sdk-session']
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
            import cv2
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
