"""Build the Windows C# solution with compiler and analyzer warnings as errors."""
import argparse
import subprocess
import sys

from ninja3_assistant.paths import project_root


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', default='dotnet', help='Path to the .NET 11 SDK executable')
    args = parser.parse_args()
    if sys.platform != 'win32':
        parser.error('C# lint requires Windows to build the WinUI project.')
    return subprocess.run(
        [args.dotnet, 'build', 'Ninja3Assistant.slnx', '-c', 'Release', '-p:Platform=x64', '-warnaserror'],
        cwd=project_root(), check=False,
    ).returncode


if __name__ == '__main__':
    sys.exit(main())
