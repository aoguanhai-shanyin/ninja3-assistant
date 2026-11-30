"""Hash the exact self-contained distribution and its build inputs before promotion."""
import hashlib
import json
from pathlib import Path
import struct
import sys


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def verify_native_aot(executable):
    binary = executable.read_bytes()
    pe = struct.unpack_from('<I', binary, 0x3c)[0]
    if binary[:2] != b'MZ' or binary[pe:pe + 6] != b'PE\0\0\x64\x86':
        raise ValueError(f'{executable.name} requires a Windows x64 executable')
    # The .NET 11 Native AOT runtime and target framework are linked into the executable.
    if b'DotNetRuntimeContractDescriptor\0' not in binary or b'.NETCoreApp,Version=v11.0' not in binary:
        raise ValueError(f'{executable.name} requires the .NET 11 Native AOT runtime')
    for companion in (executable.with_suffix('.dll'), executable.parent / 'coreclr.dll',
                      executable.parent / 'clrjit.dll', executable.parent / 'hostfxr.dll'):
        if companion.exists():
            raise ValueError(f'Unexpected managed runtime file in Native AOT release: {companion.name}')


def source_hashes(root):
    sources = set()
    for pattern in ('worker/*.cs', 'worker/*.csproj', 'worker/*.xml', 'worker/*.LICENSE', 'winui/*.cs', 'winui/*.xaml', 'winui/*.csproj',
                    'winui/*.manifest', 'winui/Assets/*', 'native_touch/*.cpp', 'native_touch/*.h',
                    'native_touch/build.cmd', 'assets/asset-manifest.json', 'assets/template-match.onnx',
                    'tools/build/build*.ps1', 'tools/build/frame_release_manifest.py',
                    'tools/build/build_intelligence_portrait_batch.py', 'src/ninja3_assistant/vision/template_match.py',
                    'tools/models/stage_*.py', 'tools/models/batch_rank_model.py', 'tools/models/weekend_templates.json'):
        sources.update(path for path in root.glob(pattern) if path.is_file())
    return {p.relative_to(root).as_posix(): digest(p) for p in sorted(sources)}


def main():
    sources = source_hashes(Path(__file__).resolve().parents[2])
    source_id = hashlib.sha256(json.dumps(sources, sort_keys=True).encode()).hexdigest()
    if sys.argv[1:] == ['--source-id']:
        print(source_id)
        return
    if '--built-from' in sys.argv and source_id != sys.argv[sys.argv.index('--built-from') + 1]:
        raise ValueError('Build inputs changed during compilation. Rebuild the candidate.')
    stage = Path(sys.argv[1]).resolve()
    for relative in ('Ninja3Assistant.exe', 'Ninja3Assistant.pri', 'MainWindow.xbf', 'App.xbf',
                     'worker/Ninja3Worker.exe', 'NinjaTouch.exe',
                     'worker/assets/hayabusa-boards.json', 'worker/assets/rank-s-board.onnx',
                     'worker/assets/ocr/ppocrv6-small/det.onnx', 'worker/assets/ocr/ppocrv6-small/rec.onnx',
                     'worker/assets/ocr/ppocrv6-small/characters.txt', 'worker/assets/ocr/ppocrv6-small/LICENSE',
                     'worker/assets/ocr/ppocrv6-small/source-manifest.json'):
        if not (stage / relative).is_file():
            raise FileNotFoundError(relative)
    for component in ('Ninja3Assistant.exe', 'worker/Ninja3Worker.exe'):
        verify_native_aot(stage / component)
    files = sorted(path for path in stage.rglob('*') if path.is_file() and path.name != 'build-manifest.json')
    manifest = {'release': 'dist/Ninja3Assistant', 'framework': 'net11.0', 'runtime': 'win-x64',
                'compilation': 'native-aot',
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
