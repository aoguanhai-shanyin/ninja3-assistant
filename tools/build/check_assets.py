"""Check source and local runtime assets without connecting to the emulator."""
from ninja3_assistant.paths import project_root
import argparse
import hashlib
import json
import sys


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--tracked-only', action='store_true', help='Check only assets distributed with the source')
    args = parser.parse_args(argv)
    root = project_root()/'assets'
    manifest = json.loads((root/'asset-manifest.json').read_text(encoding='utf-8'))
    tracked = [entry for entry in manifest['files'] if entry.get('tracked') is True]
    entries = tracked if args.tracked_only else manifest['files']
    missing = []
    changed = []
    for entry in entries:
        path = root/entry['path']
        if not path.is_file():
            missing.append(entry['path'])
        elif entry.get('tracked') is True:
            data = path.read_bytes()
            if len(data) != entry['bytes'] or hashlib.sha256(data).hexdigest() != entry['sha256']:
                changed.append(entry['path'])
    if missing:
        print(('Missing tracked assets: ' if args.tracked_only else 'Missing runtime assets: ') + str(len(missing)))
        for name in missing:
            print('  '+name)
    if changed:
        print('Tracked assets do not match the manifest: '+str(len(changed)))
        for name in changed:
            print('  '+name)
    if missing or changed:
        print('See assets/README.md.')
        return 1
    if args.tracked_only:
        print('Tracked assets verified: '+str(len(tracked)))
    else:
        print(f'Local runtime assets present: {len(entries)} ({len(tracked)} tracked assets verified)')
    return 0


if __name__ == '__main__':
    sys.exit(main())
