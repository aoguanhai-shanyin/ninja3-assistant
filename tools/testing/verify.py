"""Build and run the asset-free Windows verification checks."""
import argparse
import subprocess
import sys

from ninja3_assistant.paths import project_root
from tools.build.build_activity import worker_abi


def main():
    if sys.platform != 'win32':
        sys.exit('verify requires Windows. Run python -m tools.testing.run_portable_tests for the Python-only suite.')

    root = project_root()
    parser = argparse.ArgumentParser()
    parser.add_argument('--dotnet', default='dotnet', help='Path to the .NET 11 SDK executable')
    args = parser.parse_args()
    worker = root / 'build/core-worker/Ninja3Worker.exe'
    runner = root / 'build/worker-tests/Ninja3Worker.Tests.exe'
    test_project = 'tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj'
    targets = ['--worker', worker, '--runner', runner]
    replay = [sys.executable, '-m', 'tools.testing.worker_replay', *targets]

    def activity_command():
        # The ABI is available only after publishing the Worker in this run.
        output = root / 'build' / 'core-activities' / worker_abi(worker)
        return [sys.executable, '-m', 'tools.build.build_activity', '--all', '--output-dir', output,
                '--worker', worker, '--dotnet', args.dotnet]

    steps = (
        ('Compile NinjaTouch', ['cmd.exe', '/d', '/c', r'native_touch\build.cmd']),
        ('Publish frame Worker', [args.dotnet, 'publish', 'worker/Ninja3Worker.csproj', '-c', 'Release',
                                  '-o', worker.parent]),
        ('Publish C# replay runner', [args.dotnet, 'publish', test_project, '-c', 'Release', '-o', runner.parent]),
        ('C# Worker tests', [args.dotnet, 'test', test_project, '-c', 'Release', '--no-build']),
        ('Frame-loop and SDK timing regression', [*replay, '--mode', 'verify']),
        ('Replace, reject and unload activity DLLs', [sys.executable, '-m', 'tools.testing.verify_activity_plugins',
                                                     *targets, '--dotnet', args.dotnet]),
        ('Build and bind every registered activity', activity_command),
        ('Slow control reader regression', [*replay, '--mode', 'verify-output']),
        ('Family abyss schedule, settings and progress', [*replay, '--mode', 'verify-family-abyss-schedule']),
        ('Shared SDK capture and touch connection', [sys.executable, '-m', 'tools.testing.verify_sdk_session',
                                                   *targets]),
        ('Portable regression', [sys.executable, '-m', 'tools.testing.run_portable_tests']),
        ('Native mock regression', [
            sys.executable, '-m', 'unittest',
            'tests.device.test_native_touch_protocol', 'tests.device.test_native_plans',
        ]),
    )
    for name, command in steps:
        print(f'== {name} ==', flush=True)
        result = subprocess.run(command() if callable(command) else command, cwd=root, check=False)
        if result.returncode:
            return result.returncode
    return 0


if __name__ == '__main__':
    sys.exit(main())
