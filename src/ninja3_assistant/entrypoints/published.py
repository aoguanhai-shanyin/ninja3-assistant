"""Pass the command line and standard streams to the published .NET Worker."""
import subprocess
import sys

from ninja3_assistant.paths import published_worker


def main():
    executable = published_worker()
    try:
        return subprocess.call([str(executable), *sys.argv[1:]])
    except FileNotFoundError:
        print(f'找不到已发布的 Worker {executable}，请先构建完整助手。', file=sys.stderr)
        return 127
