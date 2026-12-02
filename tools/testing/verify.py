"""Build and run the asset-free Windows verification checks."""
import argparse
import subprocess
import sys

from ninja3_assistant.paths import project_root


def main():
    if sys.platform != 'win32':
        sys.exit('verify requires Windows. Run python -m tools.testing.run_portable_tests for the Python-only suite.')

    root = project_root()
    parser = argparse.ArgumentParser()
    parser.add_argument('--dotnet', default='dotnet', help='Path to the .NET 11 SDK executable')
    args = parser.parse_args()
    worker = root / 'build' / 'core-worker'
    steps = (
        ('Compile NinjaTouch', ['cmd.exe', '/d', '/c', r'native_touch\build.cmd']),
        ('Publish frame Worker', [args.dotnet, 'publish', 'worker/Ninja3Worker.csproj', '-c', 'Release',
                                  '-o', str(worker)]),
        ('Frame-loop and SDK timing regression', [str(worker / 'Ninja3Worker.exe'), '--mode', 'verify']),
        ('Replace, reject and unload activity DLLs', [sys.executable, '-m', 'tools.testing.verify_activity_plugins',
                                                     '--worker', str(worker / 'Ninja3Worker.exe'), '--dotnet', args.dotnet]),
        ('Build and bind every registered activity', [sys.executable, '-m', 'tools.build.build_activity', '--all',
                                                     '--output-dir', str(root / 'build' / 'core-activities'),
                                                     '--worker', str(worker / 'Ninja3Worker.exe'), '--dotnet', args.dotnet]),
        ('Slow control reader regression', [str(worker / 'Ninja3Worker.exe'), '--mode', 'verify-output']),
        ('Family abyss schedule, settings and progress', [str(worker / 'Ninja3Worker.exe'),
                                                        '--mode', 'verify-family-abyss-schedule']),
        ('Shared SDK capture and touch connection', [sys.executable, '-m', 'tools.testing.verify_sdk_session',
                                                   '--worker', str(worker / 'Ninja3Worker.exe')]),
        ('Portable regression', [sys.executable, '-m', 'tools.testing.run_portable_tests']),
        ('Native mock regression', [
            sys.executable, '-m', 'unittest',
            'tests.device.test_native_touch_protocol', 'tests.device.test_native_plans',
        ]),
    )
    for name, command in steps:
        print(f'== {name} ==', flush=True)
        result = subprocess.run(command, cwd=root, check=False)
        if result.returncode:
            return result.returncode
    return 0


if __name__ == '__main__':
    sys.exit(main())
