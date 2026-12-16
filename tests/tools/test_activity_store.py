from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from tools.build.build_activity import ActivityStore, worker_abi, worker_layout


class ActivityStoreTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.first = self.root / 'one.dll'
        self.second = self.root / 'two.dll'
        self.foreign = self.root / 'other.dll'
        self.first.write_bytes(b'1:first')
        self.second.write_bytes(b'1:second')
        self.foreign.write_bytes(b'2:other')
        self.store = self.make_store()

    def make_store(self, abi='1', layout='mvid-v1'):
        store = ActivityStore('worker.exe', 'regional_boss', abi, layout, self.root)
        store._valid = lambda path: path.read_bytes().startswith(abi.encode() + b':')
        return store

    def test_capability_is_optional_for_legacy_workers(self):
        abi = '5ad6bda8-0970-426f-8778-8ab9a6d5a143'
        output = json.dumps({'event': 'activity-abi', 'value': abi}) + '\n'
        with patch('tools.build.build_activity.subprocess.check_output', return_value=output) as read:
            self.assertEqual((abi, 'flat'), worker_layout('worker.exe'))
            read.return_value += json.dumps({'event': 'activity-layout', 'value': 'mvid-v1'})
            self.assertEqual(abi, worker_abi('worker.exe'))
            self.assertEqual((abi, 'mvid-v1'), worker_layout('worker.exe'))

    def test_legacy_override_is_preserved_and_builtin_is_local_to_one_worker(self):
        legacy = self.make_store(layout='flat')
        legacy.update(self.first)
        self.assertEqual('legacy', self.store.versions()['onRestart'])
        self.store.update(self.second)
        self.assertEqual('current', self.store.versions()['onRestart'])
        self.assertEqual(self.first.read_bytes(), self.store.previous.read_bytes())
        self.store.update(builtin=True)
        self.assertEqual('builtin', self.store.versions()['onRestart'])
        self.assertEqual('1:builtin', self.store.versions()['strategyVersion'])
        self.assertEqual('legacy', legacy.versions()['onRestart'])
        self.assertEqual(self.first.read_bytes(), legacy.target.read_bytes())
        self.store.update(rollback=True)
        self.assertEqual(self.second.read_bytes(), self.store.target.read_bytes())

    def test_installing_another_worker_never_overwrites_the_flat_file_or_the_first_worker(self):
        self.store.legacy.write_bytes(self.foreign.read_bytes())
        self.assertEqual('builtin', self.store.versions()['onRestart'])
        self.store.update(self.first)
        other = self.make_store('2')
        other.update(self.foreign)
        self.assertEqual(self.foreign.read_bytes(), self.store.legacy.read_bytes())
        self.assertEqual(self.first.read_bytes(), self.store.target.read_bytes())
        self.assertEqual(self.foreign.read_bytes(), other.target.read_bytes())

    def test_reinstall_does_not_displace_rollback_and_corrupt_images_are_not_promoted(self):
        self.store.update(self.first)
        self.store.update(self.second)
        self.store.update(self.second)
        self.assertEqual(self.first.read_bytes(), self.store.previous.read_bytes())
        with self.assertRaises(ValueError):
            self.store.update(self.foreign)
        self.store.update(rollback=True)
        self.assertEqual(self.first.read_bytes(), self.store.target.read_bytes())
        self.store.target.write_bytes(b'corrupt')
        self.assertEqual('previous', self.store.versions()['onRestart'])
        self.store.update(rollback=True)
        self.assertEqual(self.second.read_bytes(), self.store.target.read_bytes())
        self.store.previous.write_bytes(b'corrupt')
        with self.assertRaises(ValueError):
            self.store.update(rollback=True)
        self.assertEqual(self.second.read_bytes(), self.store.target.read_bytes())

    def test_concurrent_installers_keep_both_verified_versions(self):
        with ThreadPoolExecutor(max_workers=2) as pool:
            list(pool.map(self.store.update, (self.first, self.second)))
        self.assertEqual({self.first.read_bytes(), self.second.read_bytes()},
                         {self.store.target.read_bytes(), self.store.previous.read_bytes()})

    def test_failed_rollback_rename_preserves_current_and_previous(self):
        self.store.update(self.first)
        self.store.update(self.second)
        replace = os.replace

        def deny_current(source, target):
            if target == self.store.target:
                raise PermissionError(target)
            replace(source, target)

        with patch('tools.build.build_activity.os.replace', side_effect=deny_current):
            with self.assertRaises(PermissionError):
                self.store.update(rollback=True)
        self.assertEqual(self.second.read_bytes(), self.store.target.read_bytes())
        self.assertEqual(self.first.read_bytes(), self.store.previous.read_bytes())
