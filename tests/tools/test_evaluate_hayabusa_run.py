import json
from pathlib import Path
import tempfile
import unittest

from tools.replay.evaluate_hayabusa_run import summarize


class HayabusaRunEvaluationTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.log = Path(folder.name) / 'run.jsonl'

    def report(self, *events):
        self.log.write_text('\n'.join(map(json.dumps, events)), encoding='utf-8-sig')
        return summarize(self.log)

    def test_only_explicit_terminal_status_determines_result(self):
        for status, expected in [('隼白训练已确认胜利结算。', 'victory'),
                                 ('隼白训练已确认失败结算。', 'defeat'),
                                 ('隼白训练已到达十分钟时限。', 'timeout'),
                                 ('隼白生存训练已到达十八分钟保护时限。', 'timeout'),
                                 ('已识别隼白战斗。', 'no_settlement')]:
            with self.subTest(status=status):
                report = self.report({'event': 'status', 'value': status},
                                     {'event': 'finished', 'value': ''})
                self.assertEqual(report['outcome'], expected)
                self.assertTrue(report['worker_finished'])

    def test_wrapped_live_snapshots_are_cumulative(self):
        timing = {'count': 2, 'p95Ms': 7, 'p99Ms': 7, 'over1000Ms': 0}
        events = [('status', '已识别隼白战斗。'), ('hayabusa_actions', {'Jump': 1}),
                  ('hayabusa_hit', {'frame': 123}), ('hayabusa_actions', {'Jump': 2}),
                  ('metrics', {'captureHz': 30, 'recognitionHz': 25,
                               'touch': {'immediateLatency': timing}})]
        report = self.report({'id': 1, 'ok': True, 'result': {}},
                             *({'event': 'worker', 'value': {'event': kind, 'value': value}}
                               for kind, value in events))
        self.assertTrue(report['boss_seen'])
        self.assertFalse(report['worker_finished'])
        self.assertEqual(report['action_receipts'], {'Jump': 2})
        self.assertEqual(report['observed_hit_events'], 1)
        self.assertEqual((report['capture_hz'], report['recognition_hz']), (30, 25))
        self.assertEqual(report['immediate_latency'], timing)
        self.assertIsNone(report['scheduled_lateness'])

    def test_unsettled_worker_error_and_missing_metrics(self):
        report = self.report({'event': 'error', 'value': 'device unavailable'})
        self.assertEqual(report['outcome'], 'no_settlement')
        self.assertEqual(report['error'], 'device unavailable')
        self.assertIsNone(report['action_receipts'])
        self.assertIsNone(report['recognition_hz'])

    def test_rejects_malformed_and_concatenated_logs(self):
        self.log.write_text('{}\n', encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'run.jsonl:1:'):
            summarize(self.log)
        with self.assertRaisesRegex(ValueError, 'one run per file'):
            self.report(*[{'event': 'finished', 'value': ''}] * 2)
