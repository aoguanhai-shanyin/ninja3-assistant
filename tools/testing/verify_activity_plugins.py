"""Compile two real activity DLL versions and verify replacement in one Worker process."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import uuid
from xml.etree import ElementTree as ET

from tools.build.build_activity import ActivityStore, worker_layout, write_project
from tools.testing.worker_replay import select_runner


PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
</Project>
"""
SOURCE = """using System;
using System.Reflection;
[assembly: AssemblyMetadata("Ninja3WorkerMvid", "{host}")]
[assembly: AssemblyMetadata("Ninja3Activity", "test-activity")]
namespace Ninja3Worker;
public static class ActivityPluginReplay {{
    public static Func<object> Create() {{
        int calls = 0;
        return () => new {{ version = ++calls == 1 ? {version} : AfterResume() }};
    }}
    private static int AfterResume() =>
        int.Parse(System.Text.RegularExpressions.Regex.Match("v{version}", "[0-9]+").Value);
}}
"""


def verify_boss_replacement(worker, dotnet, project, host_id, layout):
    root = project.parent
    write_project(project, worker, 'boss-profile', host_id)
    output = root / 'boss-build'
    installed = root / 'activities'
    installed.mkdir()
    dll = installed / 'boss-profile.dll'
    verify = [worker, '--mode', 'verify-boss-profile', '--activity-directory', installed]

    def build():
        subprocess.run([dotnet, 'build', project, '-c', 'Release', '-o', output,
                        '-p:NuGetAudit=false', '--nologo'], check=True)
        shutil.copyfile(output / 'Ninja3.Activity.dll', dll)

    def rejection(command, reason):
        result = subprocess.run(command, capture_output=True, encoding='utf-8')
        if result.returncode != 1 or not any(event['event'] == 'error' and reason in event['value']
                for event in map(json.loads, result.stdout.splitlines())):
            raise AssertionError(f'Expected {reason!r}, got {result.returncode}: {result.stdout} {result.stderr}')

    build()
    events = map(json.loads, subprocess.check_output(verify, encoding='utf-8').splitlines())
    receipt = next(event['value'] for event in events if event['event'] == 'verification')
    version = f'{host_id}:sha256:{hashlib.sha256(dll.read_bytes()).hexdigest().upper()}'
    if receipt.get('strategyVersion') != version or not receipt.get('passed'):
        raise AssertionError(f'Boss replay did not verify installed DLL {version}')
    original = dll.read_bytes()

    # Compile the same policy with stale-frame rejection removed just for the 250 ms replay sample.
    xml = ET.parse(project)
    compile_item = xml.find('.//Compile')
    source = Path(compile_item.get('Include')).read_text(encoding='utf-8')
    old = 'now - frame.CapturedAt > Qpc.Milliseconds(200)'
    if source.count(old) != 1:
        raise AssertionError('Adjust the stale-frame regression fixture to the current policy')
    broken = root / 'BrokenBossDodgePolicy.cs'
    broken.write_text(source.replace(old, 'now - frame.CapturedAt > Qpc.Milliseconds(500)'), encoding='utf-8')
    compile_item.set('Include', str(broken))
    xml.write(project, encoding='utf-8')
    build()
    rejection([*verify, '--boss-strategy-version', version], '策略版本已改变')
    rejection(verify, 'a stale frame triggered input')
    if layout == 'mvid-v1':
        # The replacement binds correctly but its behaviour is intentionally wrong.
        # Verify rollback and scoped opt-out against the actual resolver on restart.
        store = ActivityStore(worker, 'boss-profile', host_id, layout, installed)
        dll.write_bytes(original)
        store.update(output / 'Ninja3.Activity.dll')
        rejection(verify, 'a stale frame triggered input')
        store.update(rollback=True)
        for expected in (version, f'{host_id}:builtin'):
            if expected.endswith(':builtin'):
                store.update(builtin=True)
            if store.versions()['strategyVersion'] != expected or dll.read_bytes() != original:
                raise AssertionError('Activity store receipt or legacy override changed unexpectedly')
            result = subprocess.run([*verify, '--boss-strategy-version', expected], capture_output=True, encoding='utf-8')
            receipt = next((event['value'] for event in map(json.loads, result.stdout.splitlines())
                            if event['event'] == 'verification'), {})
            if result.returncode or not receipt.get('passed') or receipt.get('strategyVersion') != expected:
                raise AssertionError(f'Boss replay expected {expected}, got {result.stdout} {result.stderr}')
    # Even a direct live invocation must reject a stale receipt before opening the profile or device.
    rejection([worker, '--mode', 'boss-profile', '--folder', root / 'missing-emulator', '--index', '0',
               '--boss-profile', root / 'missing-profile.json', '--boss-strategy-version', version + '-old'],
              '策略版本已改变')
    print('Boss profile DLL replay, changed-version rejection and stale-frame regression passed.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--worker', required=True, type=Path)
    parser.add_argument('--runner', type=Path, help='Published Ninja3Worker.Tests executable for this Worker')
    parser.add_argument('--dotnet', default='dotnet')
    args = parser.parse_args()
    worker = args.worker.resolve(strict=True)
    runner = select_runner(worker, args.runner)
    host_id, layout = worker_layout(worker)
    with tempfile.TemporaryDirectory(prefix='ninja-plugin-test-') as temp:
        root = Path(temp)
        project = root / 'TestActivity.csproj'
        project.write_text(PROJECT, encoding='utf-8')
        versions = []
        for version, mvid in enumerate([host_id, host_id, uuid.UUID(int=0)], start=1):
            (root / 'TestActivity.cs').write_text(SOURCE.format(host=mvid, version=version), encoding='utf-8')
            subprocess.run([args.dotnet, 'build', str(project), '-c', 'Release', '--nologo',
                            '-p:NuGetAudit=false'], check=True)
            target = root / f'v{version}.dll'
            shutil.copyfile(root / 'bin/Release/net11.0/TestActivity.dll', target)
            versions.append(target)
        # Compile the replacement using the production activity ABI and references.
        write_project(project, worker, 'mail', host_id)
        xml = ET.parse(project)
        xml.find('.//Compile').set('Include', str(Path(__file__).with_name('fixtures') / 'MailboxRewards.cs'))
        xml.write(project, encoding='utf-8')
        output = root / 'mail'
        subprocess.run([args.dotnet, 'build', str(project), '-c', 'Release', '-o', str(output),
                        '-p:NuGetAudit=false', '--nologo'], check=True)
        subprocess.run([runner, '--mode', 'verify-activity-plugins', '--first', versions[0],
                        '--second', versions[1], '--incompatible', versions[2],
                        '--mail', output / 'Ninja3.Activity.dll'], check=True)
        verify_boss_replacement(worker, args.dotnet, project, host_id, layout)


if __name__ == '__main__':
    main()
