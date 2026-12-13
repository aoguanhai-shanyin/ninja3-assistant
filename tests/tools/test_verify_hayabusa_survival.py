import contextlib
import io
import json
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import Mock, patch

import cv2
import numpy as np

from tools.replay import verify_hayabusa_survival as verifier
from tools.replay.verify_hayabusa_survival import assess


class HayabusaSurvivalTests(unittest.TestCase):
    def test_required_panel_evidence_is_bound_to_this_round(self):
        with TemporaryDirectory() as tmp:
            folder = Path(tmp)
            events = [{'event': 'training', 'value': 'training-entered'},
                      {'event': 'status', 'value': '已识别隼白战斗。'}]
            (folder / 'worker.jsonl').write_text('\n'.join(map(json.dumps, events)), encoding='utf8')
            meta = {'worker_command': ['--require-highest-training'], 'parameters_sha256': 'wrong'}
            (folder / 'episode.json').write_text(json.dumps(meta), encoding='utf8')
            (folder / 'parameters.png').write_bytes(b'copied or changed frame')
            result = verifier.verify_round(folder, Mock())
            self.assertIn('highest settings', result['problem'])

    def test_ten_minute_countdown_allows_brief_hud_occlusion(self):
        samples = [(600 - left, left, Path('frame.png')) for left in range(582, 1, -20)]
        self.assertIn('pending', assess(samples))
        self.assertIn('pending', assess(samples + [(598.1, 1.9, 'last-alive')]))
        self.assertIsNone(assess(samples + [(600, 0, 'zero')]))
        self.assertIn('pending', assess(samples + [(638, 0, 'late-zero')]))
        self.assertIsNotNone(assess(samples + [(600, 0, 'zero'), (601, .2, 'timer-resumed')]))

    def test_waiting_and_a_second_battle_cannot_extend_the_first(self):
        still_running = [(0, 581, 'a'), (35, 548, 'b')]
        self.assertIsNotNone(assess(still_running))
        self.assertIsNotNone(assess(still_running + [(635, 1, 'c')]))
        self.assertIsNotNone(assess(still_running + [(36, 580, 'c')]))
        self.assertIsNotNone(assess(still_running + [(36, 1, 'c')]))
        self.assertIsNotNone(assess([(0, 5, 'a'), (4, 1, 'b')]))

    def test_zero_without_the_combat_clock_is_unreadable(self):
        frame = np.zeros((720, 1280, 3), np.uint8)
        cv2.putText(frame, '0:0', (620, 42), cv2.FONT_HERSHEY_SIMPLEX, .8, (255, 255, 255), 2)
        self.assertIsNone(verifier.Countdown.__new__(verifier.Countdown).read(frame))

    def test_worker_error_and_reused_terminal_capture_cannot_count(self):
        with TemporaryDirectory() as temp:
            root = Path(temp)
            folders = [root / name for name in ('error', 'original', 'copy', 'another-build', 'archived')]
            values = list(range(600, 0, -20)) + [2, 0]
            for i, folder in enumerate(folders):
                folder.mkdir()
                if folder.name != 'archived':
                    build = {'host_sha256': 'a'*64, 'managed_dll_sha256': ('c' if i == 3 else 'b')*64}
                    (folder/'episode.json').write_text(json.dumps({'worker_build': build}), encoding='utf8')
                events = [{'event': 'training', 'value': 'training-entered'},
                          {'event': 'status', 'value': '已识别隼白战斗。'},
                          {'event': 'status', 'value': str(i)}]
                if i == 0:
                    events.append({'event': 'error', 'value': 'capture failed'})
                (folder / 'worker.jsonl').write_text('\n'.join(map(json.dumps, events)), encoding='utf-8')
                for left in values:
                    (folder / f'frame-{600-left}.png').write_bytes(bytes([i]))
            timer = Mock()
            timer.read.side_effect = values * len(folders)
            with (patch.object(verifier, 'Countdown', return_value=timer),
                  patch.object(verifier, 'highest_settings', return_value=True),
                  patch.object(verifier, 'image', return_value=np.zeros((2, 2, 3), np.uint8)),
                  patch('sys.argv', ['verify', '--parameters', 'params.png', '--required', '3', *map(str, folders)]),
                  contextlib.redirect_stdout(io.StringIO()) as output):
                self.assertEqual(verifier.main(), 1)
            result = json.loads(output.getvalue())
            self.assertEqual(result['count'], 1)
            self.assertIn('Worker error', result['rounds'][0]['problem'])
            self.assertEqual(result['rounds'][2]['problem'], 'duplicate fight')
            self.assertIn('differs across', result['rounds'][3]['problem'])
            self.assertIn('hashes unconfirmed', result['rounds'][4]['problem'])
