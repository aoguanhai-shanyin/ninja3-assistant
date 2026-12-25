"""Hash the exact self-contained distribution and its build inputs before promotion."""
import hashlib
import json
from pathlib import Path
import struct
import shutil
import sys


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def verify_native_aot(executable, *, require_framework_marker=True):
    binary = executable.read_bytes()
    pe = struct.unpack_from('<I', binary, 0x3c)[0]
    if binary[:2] != b'MZ' or binary[pe:pe + 6] != b'PE\0\0\x64\x86':
        raise ValueError(f'{executable.name} requires a Windows x64 executable')
    # The .NET 11 Native AOT runtime and target framework are linked into the executable.
    if b'DotNetRuntimeContractDescriptor\0' not in binary or (
            require_framework_marker and b'.NETCoreApp,Version=v11.0' not in binary):
        raise ValueError(f'{executable.name} requires the .NET 11 Native AOT runtime')
    for companion in (executable.with_suffix('.dll'), executable.parent / 'coreclr.dll',
                      executable.parent / 'clrjit.dll', executable.parent / 'hostfxr.dll'):
        if companion.exists():
            raise ValueError(f'Unexpected managed runtime file in Native AOT release: {companion.name}')


def source_hashes(root):
    sources = set()
    for pattern in ('worker/**/*.cs', 'worker/*.csproj', 'worker/*.xml', 'worker/**/*.LICENSE',
                    'Directory.Build.props', 'global.json', 'winui/*.cs', 'winui/*.xaml', 'winui/*.csproj',
                    'winui/*.manifest', 'winui/Assets/*', 'assistant_host/*.cs', 'assistant_host/*.csproj', 'assistant_host/*.manifest', 'native_touch/*.cpp', 'native_touch/*.h',
                    'native_touch/build.cmd', 'assets/asset-manifest.json', 'assets/template-match.onnx',
                    'tools/build/build*.ps1', 'tools/build/frame_release_manifest.py',
                    'tools/build/build_intelligence_portrait_batch.py', 'src/ninja3_assistant/vision/template_match.py',
                    'tools/models/stage_*.py', 'tools/models/weekend_templates.json',
                    'tools/models/weekend_activity_templates.json'):
        sources.update(path for path in root.glob(pattern) if path.is_file()
                       and not {'bin', 'obj'}.intersection(path.relative_to(root).parts))
    return {p.relative_to(root).as_posix(): digest(p) for p in sorted(sources)}


def stage_existing_worker(installed, stage, sources):
    manifest = json.loads((installed / 'build-manifest.json').read_text(encoding='utf-8'))

    def worker_input(name):
        return name.startswith(('worker/', 'native_touch/', 'assets/', 'tools/models/')) or name in (
            'Directory.Build.props', 'global.json',
            'tools/build/build_intelligence_portrait_batch.py', 'src/ninja3_assistant/vision/template_match.py')

    old = {name: value for name, value in manifest['sources'].items() if worker_input(name)}
    new = {name: value for name, value in sources.items() if worker_input(name)}
    if old != new:
        raise ValueError('Worker source changed; use the full release build instead.')
    expected = {name: value for name, value in manifest['components'].items()
                if name.startswith('worker/') or name == 'NinjaTouch.exe'}
    if 'worker/Ninja3Worker.exe' not in expected or 'NinjaTouch.exe' not in expected:
        raise ValueError('Installed package is missing verified Worker files.')
    for name, checksum in expected.items():
        source, target = installed / name, stage / name
        if not source.resolve().is_relative_to(installed) or not target.resolve().is_relative_to(stage):
            raise ValueError('Unexpected Worker path outside release.')
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, target)
        if digest(target) != checksum:
            raise ValueError(f'Installed file does not match its manifest: {name}')


def main():
    sources = source_hashes(Path(__file__).resolve().parents[2])
    source_id = hashlib.sha256(json.dumps(sources, sort_keys=True).encode()).hexdigest()
    if sys.argv[1:] == ['--source-id']:
        print(source_id)
        return
    if '--built-from' in sys.argv and source_id != sys.argv[sys.argv.index('--built-from') + 1]:
        raise ValueError('Build inputs changed during compilation. Rebuild the candidate.')
    if sys.argv[1:2] == ['--stage-existing-worker']:
        stage_existing_worker(Path(sys.argv[2]).resolve(), Path(sys.argv[3]).resolve(), sources)
        return
    stage = Path(sys.argv[1]).resolve()
    for profile in ('weekend-brawl-hud', 'weekend-matcher/racing'):
        for entry in ('template-match.onnx', 'weekend-matcher.json'):
            if not (stage / 'worker/assets' / profile / entry).is_file():
                raise FileNotFoundError(f'{profile}/{entry}')
    for relative in ('Ninja3Assistant.exe', 'Ninja3AssistantHost.exe', 'Ninja3Assistant.pri', 'MainWindow.xbf', 'App.xbf',
                     'worker/Ninja3Worker.exe', 'worker/Ninja3Worker.dll', 'worker/coreclr.dll',
                     'worker/clrjit.dll', 'worker/Ninja3Worker.runtimeconfig.json', 'NinjaTouch.exe',
                     'worker/assets/ninjutsu-purple-chain.png', 'worker/assets/ninjutsu-owl-expanded.png',
                     'worker/assets/weekend-obstacles/spike.png', 'worker/assets/weekend-brawl/jump-rabbit.png',
                     'worker/assets/weekend-rope/platform-grass.png', 'worker/assets/weekend-rope/platform-snow.png',
                     'worker/assets/hayabusa-boards.json', 'worker/assets/rank-s.png', 'worker/assets/warm-snow/multi-join-full.png',
                     'worker/assets/ocr/ppocrv6-small/det.onnx', 'worker/assets/ocr/ppocrv6-small/rec.onnx',
                     'worker/assets/ocr/ppocrv6-small/characters.txt', 'worker/assets/ocr/ppocrv6-small/LICENSE',
                     'worker/assets/daily-cleanup/friend-home-label.png',
                     'worker/assets/daily-cleanup/home-activities-caption.png',
                     'worker/assets/daily-cleanup/home-pet-caption.png',
                     'worker/assets/daily-cleanup/festival-free.png', 'worker/assets/daily-cleanup/festival-close.png',
                     'worker/assets/daily-cleanup/festival-sold.png',
                     'worker/assets/daily-cleanup/house-rice-shortage.png',
                     'worker/assets/daily-cleanup/house-cancel.png', 'worker/assets/daily-cleanup/house-confirm.png',
                     'worker/assets/daily-cleanup/house-idle.png', 'worker/assets/daily-cleanup/house-picker.png',
                     'worker/assets/daily-cleanup/house-start.png', 'worker/assets/daily-cleanup/house-fee.png',
                     'worker/assets/ocr/ppocrv6-small/source-manifest.json'):
        if not (stage / relative).is_file():
            raise FileNotFoundError(relative)
    options = json.loads((stage / 'worker/Ninja3Worker.runtimeconfig.json').read_text(encoding='utf-8'))['runtimeOptions']
    if options.get('tfm') != 'net11.0' or not any(
            item['name'] == 'Microsoft.NETCore.App' and item['version'].startswith('11.')
            for item in options.get('includedFrameworks', ())):
        raise ValueError('Worker requires the self-contained .NET 11 runtime.')
    for component in ('Ninja3Assistant.exe', 'Ninja3AssistantHost.exe'):
        # Size-optimized tray builds trim the optional assembly target-framework attribute.
        verify_native_aot(stage / component, require_framework_marker=component != 'Ninja3AssistantHost.exe')
    files = sorted(path for path in stage.rglob('*') if path.is_file() and path.name != 'build-manifest.json')
    manifest = {'release': 'dist/Ninja3Assistant', 'framework': 'net11.0', 'runtime': 'win-x64',
                'compilation': 'native-aot-ui-managed-worker',
                'components': {p.relative_to(stage).as_posix(): digest(p) for p in files},
                'sources': sources}
    manifest_file = stage / 'build-manifest.json'
    if '--check' in sys.argv[2:]:
        if json.loads(manifest_file.read_text(encoding='utf-8')) != manifest:
            raise ValueError('Staged files or their source have changed since verification')
    else:
        manifest_file.write_text(json.dumps(manifest, indent=2) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()
