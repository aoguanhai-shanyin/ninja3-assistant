"""Full-video scan, cache identity and owned cancellation without ML processes."""
from copy import deepcopy
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import cv2
import numpy as np

from tools.replay.hayabusa_editor import winui_bridge as bridge_module
from tests.tools.test_boss_winui_bridge import FakeDetection, FakeJob


class DetectionIndexTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.video = self.root / 'screen.avi'
        writer = cv2.VideoWriter(str(self.video), cv2.VideoWriter_fourcc(*'MJPG'), 10, (32, 24))
        self.assertTrue(writer.isOpened())
        for index in range(6):
            writer.write(np.full((24, 32, 3), index * 35, np.uint8))
        writer.release()
        self.weights = self.root / 'model.pt'
        self.weights.write_bytes(b'local weights, never loaded')
        self.bridge = bridge_module.WinUiBridge(runtime_root=self.root / 'runtime', state_path=self.root / 'no-state')
        self.addCleanup(self.bridge.close)
        initial = self.send('open_video', path=str(self.video))
        self.train_source = initial['source_id']
        self.val_source = self.send('split', frame=3, split='val')['source_id']
        self.send('settings', python=sys.executable, weights=str(self.weights), device='cpu', imgsz=640,
                  settings=dict(output_root=str(self.root / 'jobs')))
        self.project_path = self.root / 'project.json'
        self.send('save', path=str(self.project_path))
        self.scan_jobs = []
        self.launched = []

    def send(self, command, **arguments):
        result = self.bridge.handle(dict(id=command, command=command, **arguments))
        self.assertTrue(result['ok'], result.get('error'))
        return result['state']

    def fail(self, command, message, **arguments):
        result = self.bridge.handle(dict(command=command, **arguments))
        self.assertFalse(result['ok'])
        self.assertIn(message, result['error'])

    def launch(self, python, spec, directory):
        directory = Path(directory)
        directory.mkdir(parents=True)
        job = FakeJob()
        job.predictions = directory / 'predictions.jsonl'
        self.scan_jobs.append(job)
        self.launched.append((python, spec, directory))
        return job

    def scan(self):
        with patch.object(bridge_module.model_jobs, 'start_job', side_effect=self.launch):
            state = self.send('scan_detection_index')
        return self.scan_jobs[-1], state

    @staticmethod
    def row(index, hit=True):
        return dict(frame_index=index, source_id='do-not-trust-scanner-source',
                    boxes=[dict(class_name='飞镖', confidence=.9, xyxy=[1, 2, 14, 18])] if hit else [])

    def emit(self, job, indices, hits=None):
        with job.predictions.open('ab') as stream:
            for index in indices:
                row = self.row(index, hits is None or index in hits)
                stream.write((json.dumps(row, ensure_ascii=False) + '\n').encode('utf-8'))

    def complete(self, job):
        job.status = dict(state='completed', returncode=0, result=dict(ok=True, weights=str(self.weights)))
        return self.send('status')

    def test_scan_uses_full_physical_range_stops_stream_and_never_changes_annotations(self):
        self.send('add_box', name='人工鬼火', xyxy=[2, 3, 15, 19])
        self.send('save')
        snapshot, saved = deepcopy(self.bridge.project), self.project_path.read_bytes()
        with patch.object(bridge_module.model_jobs, 'DetectionSession', FakeDetection):
            self.send('detect', enabled=True)
        stream = self.bridge.detection
        job, state = self.scan()
        self.assertTrue(stream.closed)
        spec = self.launched[-1][1]
        self.assertEqual((spec['kind'], spec['start_frame'], spec['end_frame_exclusive'], spec['stride']), ('detect', 0, 6, 1))
        self.assertEqual(spec['source'], str(self.video.resolve()))
        self.assertEqual((state['detection_index']['processed'], state['detection_index']['total']), (0, 6))
        self.emit(job, range(6), hits={0, 3, 5})
        state = self.complete(job)
        self.assertEqual(state['detection_index']['hit_frames'], [0, 3, 5])
        self.assertEqual(self.bridge.project, snapshot)
        self.assertFalse(state['dirty'])
        self.assertEqual(self.project_path.read_bytes(), saved)

    def test_partial_utf8_line_progress_revision_and_cancel_keep_only_complete_results(self):
        job, initial = self.scan()
        payload = (json.dumps(self.row(0), ensure_ascii=False) + '\n').encode('utf-8')
        cut = payload.index('飞'.encode('utf-8')) + 1
        job.predictions.write_bytes(payload[:cut])
        partial = self.send('status')['detection_index']
        self.assertEqual(partial['processed'], 0)
        self.assertEqual(partial['hit_frames'], [])
        with job.predictions.open('ab') as stream:
            stream.write(payload[cut:])
        self.emit(job, [1], hits=set())
        state = self.send('status')['detection_index']
        self.assertEqual((state['processed'], state['hit_frames']), (2, [0]))
        self.assertGreater(state['revision'], initial['detection_index']['revision'])
        self.assertEqual(self.send('status')['detection_index']['revision'], state['revision'])
        with job.predictions.open('ab') as stream:
            stream.write(b'{"frame_index":2')
        cancelled = self.send('cancel_detection_index')['detection_index']
        self.assertTrue(job.cancelled)
        self.assertEqual((cancelled['state'], cancelled['processed'], cancelled['hit_frames']), ('cancelled', 2, [0]))
        self.assertEqual(self.bridge.project['frames'], [])

    def test_complete_cache_replay_crosses_segments_without_a_second_model(self):
        job, _state = self.scan()
        self.emit(job, range(6), hits={0, 3, 5})
        self.complete(job)
        with patch.object(bridge_module.model_jobs, 'DetectionSession') as stream:
            self.send('detect', enabled=True)
            state = self.send('frame', index=0)
            self.assertEqual(state['source_id'], self.train_source)
            self.assertEqual(len(state['predictions']), 1)
            self.assertFalse(state['prediction_pending'])
            state = self.send('frame', index=2)
            self.assertEqual(state['predictions'], [])
            self.assertFalse(state['prediction_pending'])
            state = self.send('frame', index=3)
            self.assertEqual(state['source_id'], self.val_source)
            self.assertEqual(state['predictions'][0]['class_name'], '飞镖')
            stream.assert_not_called()
        self.assertEqual(self.bridge.project['annotations'], [])
        state = self.send('accept_prediction', index=0)
        self.assertEqual(state['annotations'][0]['class_name'], '飞镖')
        self.assertEqual(self.bridge.project['annotations'][0]['source_id'], self.val_source)

    def test_replay_during_scan_uses_partial_cache_and_does_not_spawn_another_model(self):
        job, _state = self.scan()
        with patch.object(bridge_module.model_jobs, 'DetectionSession') as stream:
            state = self.send('detect', enabled=True)
            self.assertTrue(state['prediction_pending'])
            self.emit(job, [3])
            state = self.send('status')
            self.assertFalse(state['prediction_pending'])
            self.assertEqual(len(state['predictions']), 1)
            stream.assert_not_called()

    def test_cached_hit_remains_visible_after_training_settings_or_gpu_detection_are_stopped(self):
        job, _state = self.scan()
        self.emit(job, range(6), hits={0, 3})
        self.complete(job)
        with patch.object(bridge_module.model_jobs, 'DetectionSession') as stream:
            self.send('settings', epochs=5, batch=3)
            self.send('save')
            self.send('detect', enabled=False)
            state = self.send('frame', index=0)
            self.assertEqual(state['detection_index']['hit_frames'], [0, 3])
            self.assertEqual(state['predictions'][0]['class_name'], '飞镖')
            self.assertFalse(state['detecting'])
            self.assertFalse(state['prediction_pending'])
            stream.assert_not_called()

    def test_inference_settings_invalidate_but_training_only_settings_keep_the_index(self):
        job, _state = self.scan()
        self.emit(job, range(6), hits={0, 3})
        complete = self.complete(job)['detection_index']
        kept = self.send('settings', epochs=3, batch=4)['detection_index']
        self.assertEqual(kept, complete)
        variants = [dict(conf=.4), dict(imgsz=960), dict(device='0'), dict(python=str(self.root / 'other-python.exe'))]
        alternate = self.root / 'other-model.pt'
        alternate.write_bytes(b'other')
        variants.append(dict(weights=str(alternate)))
        for model in variants:
            with self.subTest(model=model):
                if self.bridge._index_signature is None:
                    self.send('settings', python=sys.executable, weights=str(self.weights), device='cpu', imgsz=640, conf=.25)
                    job, _state = self.scan()
                    self.emit(job, range(6))
                    self.complete(job)
                before = self.send('status')['detection_index']['revision']
                state = self.send('settings', **model)['detection_index']
                self.assertEqual((state['state'], state['processed'], state['hit_frames']), ('idle', 0, []))
                self.assertGreater(state['revision'], before)

    def test_weight_file_metadata_change_cancels_scan_and_clears_predictions(self):
        job, _state = self.scan()
        self.emit(job, [3])
        self.assertEqual(len(self.send('status')['predictions']), 1)
        stamp = self.weights.stat()
        os.utime(self.weights, ns=(stamp.st_atime_ns, stamp.st_mtime_ns + 1_000_000))
        state = self.send('status')
        self.assertTrue(job.cancelled)
        self.assertEqual(state['detection_index']['state'], 'idle')
        self.assertEqual(state['detection_index']['hit_frames'], [])
        self.assertEqual(state['predictions'], [])
        self.assertFalse(state['detecting'])

    def test_project_or_video_change_invalidates_and_cancels_owned_scan(self):
        job, _state = self.scan()
        self.emit(job, [0])
        self.send('open_project', path=str(self.project_path))
        self.assertTrue(job.cancelled)
        self.assertEqual(self.send('status')['detection_index']['hit_frames'], [])
        job, _state = self.scan()
        other = self.root / 'other.avi'
        shutil.copy2(self.video, other)
        state = self.send('open_video', path=str(other))
        self.assertTrue(job.cancelled)
        self.assertEqual(state['detection_index']['state'], 'idle')

    def test_training_cancels_scan_and_new_best_invalidates_completed_cache(self):
        self.send('frame', index=0)
        self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18])
        self.send('frame', index=3)
        self.send('add_box', name='飞镖', xyxy=[2, 3, 15, 19])
        self.send('save')
        scan, _state = self.scan()
        self.emit(scan, range(6))
        training = FakeJob()
        with patch.object(bridge_module.model_jobs, 'start_job', return_value=training):
            self.send('train')
        self.assertTrue(scan.cancelled)
        self.assertIs(self.bridge.job, training)
        with patch.object(bridge_module.model_jobs, 'start_job') as start:
            self.fail('scan_detection_index', '已有训练')
            start.assert_not_called()
        self.send('cancel')
        scan, _state = self.scan()
        self.emit(scan, range(6))
        self.complete(scan)
        best = self.root / 'best.pt'
        best.write_bytes(b'trained best')
        training = FakeJob()
        training.status = dict(state='completed', returncode=0, result=dict(ok=True, weights=str(best)))
        self.bridge.job, self.bridge._job_project = training, self.bridge.project
        state = self.send('status')
        self.assertEqual(state['model']['weights'], str(best.resolve()))
        self.assertEqual(state['detection_index']['state'], 'idle')

    def test_scan_and_live_operations_are_mutually_exclusive(self):
        self.bridge._recorder = SimpleNamespace(status=lambda: dict(running=True), stop=lambda: None, latest_frame=lambda: None)
        with patch.object(bridge_module.model_jobs, 'start_job') as start:
            self.fail('scan_detection_index', '先结束录像')
            start.assert_not_called()
        self.bridge._recorder = None
        self.bridge._client = SimpleNamespace(status=lambda: dict(state='running', mode='capture'))
        self.fail('scan_detection_index', 'Worker')
        self.bridge._client = None
        job, _state = self.scan()
        for command, arguments in [('record_start', {}), ('live_control', dict(action='start_observe')),
                                   ('run_profile', dict(profile_path='unused.json'))]:
            with self.subTest(command=command):
                self.fail(command, '先停止模型任务', **arguments)
        self.assertFalse(job.cancelled)

    def test_failed_or_incomplete_results_do_not_claim_a_complete_negative_index(self):
        job, _state = self.scan()
        self.emit(job, [0])
        state = self.complete(job)['detection_index']
        self.assertEqual((state['state'], state['processed'], state['hit_frames']), ('failed', 1, [0]))
        self.assertTrue(state['error'])
        job, _state = self.scan()
        job.predictions.write_bytes(b'not json\n')
        state = self.send('status')['detection_index']
        self.assertTrue(job.cancelled)
        self.assertEqual(state['state'], 'failed')
        self.assertEqual(state['processed'], 0)
        self.assertEqual(self.bridge.project['frames'], [])

    def test_ordinary_cancel_and_close_stop_only_the_owned_scan(self):
        job, _state = self.scan()
        self.emit(job, [3])
        state = self.send('cancel')
        self.assertTrue(job.cancelled)
        self.assertEqual(state['detection_index']['state'], 'cancelled')
        self.assertFalse(state['detecting'])
        newer, _state = self.scan()
        self.bridge.close()
        self.assertTrue(newer.cancelled)
        self.assertFalse(self.bridge.session_dir.exists())


if __name__ == '__main__':
    unittest.main()
