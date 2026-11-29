"""Model-job process ownership and detector output contracts without a GPU."""
from contextlib import redirect_stdout
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import time
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import cv2
import numpy as np

from tools.replay.hayabusa_editor import model_jobs as jobs


class ModelJobTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.weights = self.root / 'selected.pt'
        self.weights.write_bytes(b'user selected weights')

    def spec(self, **extra):
        return jobs._spec(dict(kind='stream', weights=str(self.weights), **extra))

    def test_invalid_settings_fail_before_process_or_output_creation(self):
        with patch.object(jobs.subprocess, 'Popen') as launch:
            for settings in [dict(imgsz=641), dict(conf=0), dict(device='automatic'), dict(stride=0)]:
                with self.subTest(settings=settings), self.assertRaises(ValueError):
                    jobs.start_job(sys.executable, dict(kind='stream', weights=str(self.weights), **settings), self.root / 'not-created')
            launch.assert_not_called()
        self.assertFalse((self.root / 'not-created').exists())

    def test_predictions_keep_native_coordinates_and_only_map_explicit_classes(self):
        class Data:
            def cpu(self):
                return self

            def tolist(self):
                return [[-4, 10, 410, 220, .9, 0], [5, 20, 25, 45, .8, 1]]

        result = SimpleNamespace(boxes=SimpleNamespace(data=Data()), names={0: 'shuriken', 1: 'S4-start'}, speed={'inference': 4.5})
        model = SimpleNamespace(predict=lambda *args, **kwargs: calls.append(kwargs) or [result])
        calls = []
        spec = self.spec(move_map={'S4-start': 'move-four'})
        row = jobs._prediction(model, np.zeros((200, 400, 3), np.uint8), spec, frame_index=37, source_id='video-B')
        self.assertEqual((row['frame_index'], row['source_id'], row['width'], row['height']), (37, 'video-B', 400, 200))
        self.assertEqual(row['boxes'][0]['xyxy'], [0., 10, 400, 200])
        self.assertIsNone(row['boxes'][0]['move_id'])
        self.assertEqual(row['boxes'][1]['move_id'], 'move-four')
        self.assertIs(calls[0]['nms'], False)
        self.assertIs(calls[0]['rect'], False)

    def test_video_stride_preserves_source_indices_and_recorded_timestamps(self):
        video = self.root / 'screen.avi'
        writer = cv2.VideoWriter(str(video), cv2.VideoWriter_fourcc(*'MJPG'), 10, (32, 24))
        self.assertTrue(writer.isOpened())
        for value in [0, 50, 100, 150]:
            writer.write(np.full((24, 32, 3), value, np.uint8))
        writer.release()
        (self.root / 'timestamps.csv').write_text('index,monotonicSeconds\n0,100\n1,100.11\n2,100.2\n3,100.33\n', encoding='utf-8')
        output = self.root / 'detect-output'
        output.mkdir()
        spec = self.spec()
        spec.update(kind='detect', source=str(video), start_frame=1, end_frame_exclusive=4, stride=2, source_id='stable-id')
        def prediction(model, image, spec, **identity):
            return dict(type='prediction', **identity, width=image.shape[1], height=image.shape[0], boxes=[])
        with patch.object(jobs, '_model', return_value=SimpleNamespace(names={0: 'start'})), patch.object(jobs, '_prediction', side_effect=prediction), redirect_stdout(io.StringIO()):
            result = jobs._detect(spec, output)
        rows = [json.loads(line) for line in Path(result['predictions']).read_text().splitlines()]
        self.assertEqual([r['frame_index'] for r in rows], [1, 3])
        self.assertEqual([r['source_id'] for r in rows], ['stable-id', 'stable-id'])
        self.assertAlmostEqual(rows[0]['source_ms'], 110)
        self.assertAlmostEqual(rows[1]['source_ms'], 330)

    def test_training_selects_and_exports_the_same_nms_free_head(self):
        dataset = self.root / 'dataset.yaml'
        dataset.write_text('names: [S3-start, S4-start]\n', encoding='utf-8')
        output = self.root / 'training-job'
        output.mkdir()
        best = output / 'train' / 'weights' / 'best.pt'
        best.parent.mkdir(parents=True)
        best.write_bytes(b'new trained weight')
        calls = {}
        class Model:
            trainer = SimpleNamespace(best=best, metrics={'metrics/mAP50(B)': .75})
            def train(self, **kwargs):
                calls['train'] = kwargs

        class ExportModel:
            names = {0: 'S3-start', 1: 'S4-start'}
            def export(self, **kwargs):
                calls['export'] = kwargs
                artifact = best.with_suffix('.onnx')
                artifact.write_bytes(b'exported graph')
                return artifact

        spec = jobs._spec(dict(kind='train', weights=str(self.weights), dataset=str(dataset), device='cpu', epochs=1))
        with patch.object(jobs, '_model', return_value=Model()), patch.dict(sys.modules, {'ultralytics': SimpleNamespace(YOLO=lambda *a, **k: ExportModel())}):
            result = jobs._train_or_export(spec, output)
        self.assertIs(calls['train']['nms'], False)
        self.assertIs(calls['export']['nms'], False)
        self.assertEqual(calls['export']['opset'], 17)
        self.assertEqual(result['weights'], str(best))
        self.assertTrue(Path(result['onnx']).is_file())
        self.assertEqual(self.weights.read_bytes(), b'user selected weights')

    def test_export_copies_selected_weight_before_writing_outputs(self):
        output = self.root / 'export-job'
        output.mkdir()
        loaded = []
        class ExportModel:
            names = {0: 'start'}
            def __init__(self, path):
                self.path = Path(path)
            def export(self, **kwargs):
                artifact = self.path.with_suffix('.onnx')
                artifact.write_bytes(b'onnx')
                return artifact
        def load(path, **kwargs):
            loaded.append(path)
            return ExportModel(path)
        spec = self.spec()
        spec['kind'] = 'export'
        with patch.object(jobs, '_model', return_value=object()), patch.dict(sys.modules, {'ultralytics': SimpleNamespace(YOLO=load)}):
            result = jobs._train_or_export(spec, output)
        self.assertTrue(Path(result['weights']).is_relative_to(output))
        self.assertFalse(self.weights.with_suffix('.onnx').exists())
        self.assertEqual(self.weights.read_bytes(), b'user selected weights')

    def test_iteration_fit_keeps_best_and_onnx_but_marks_metrics_as_training_replay(self):
        dataset = self.root / 'iteration.yaml'
        dataset.write_text('train: images/train\nval: images/train\nnames: [boss]\n', encoding='utf-8')
        output = self.root / 'iteration-job'
        output.mkdir()
        best, onnx = output / 'best.pt', output / 'best.onnx'
        best.write_bytes(b'new best')
        onnx.write_bytes(b'new graph')
        calls = []
        model = SimpleNamespace(train=lambda **kwargs: calls.append(kwargs),
            trainer=SimpleNamespace(best=best, metrics={'metrics/mAP50(B)': .8}))
        exporter = SimpleNamespace(names={0: 'boss'}, export=lambda **kwargs: onnx)
        spec = jobs._spec(dict(kind='train', weights=str(self.weights), dataset=str(dataset),
            training_mode='iterative-fit', metrics_scope='training-replay', independent_validation=False))
        log = io.StringIO()
        with patch.object(jobs, '_model', return_value=model), \
                patch.dict(sys.modules, {'ultralytics': SimpleNamespace(YOLO=lambda *args, **kwargs: exporter)}), redirect_stdout(log):
            result = jobs._train_or_export(spec, output)
        self.assertEqual(result['weights'], str(best))
        self.assertEqual(result['onnx'], str(onnx))
        self.assertEqual(result['metrics_scope'], 'training-replay')
        self.assertFalse(result['independent_validation'])
        self.assertIn('training-replay', result['checkpoint_selection'])
        self.assertIn('training-replay', log.getvalue())
        self.assertIn('不是独立验证', log.getvalue())
        self.assertNotEqual(calls[0].get('val'), False)

    def training_worker_files(self, *, kind='train'):
        previous = self.root / 'previous-job'
        weights = previous / 'train' / 'weights' / 'best.pt'
        weights.parent.mkdir(parents=True)
        weights.write_bytes(b'previous trained weights')
        dataset = self.root / 'dataset.yaml'
        dataset.write_text('names: [player]\n', encoding='utf-8')
        output = self.root / 'next-job'
        output.mkdir()
        job_file = output / 'job.json'
        jobs._write(job_file, dict(kind=kind, weights=str(weights), dataset=str(dataset), output_dir=str(output)))
        return job_file, previous / 'ultralytics-settings' / 'Ultralytics', output / 'ultralytics-settings' / 'Ultralytics'

    def test_training_worker_reuses_previous_fonts_before_loading_model(self):
        job_file, previous, current = self.training_worker_files()
        previous.mkdir(parents=True)
        fonts = {'Arial.ttf': b'previous latin font', 'Arial.Unicode.ttf': b'previous unicode font'}
        for name, content in fonts.items():
            (previous / name).write_bytes(content)
        before = {name: (previous / name).stat().st_mtime_ns for name in fonts}

        def train(spec, directory):
            self.assertEqual(jobs.os.environ['YOLO_CONFIG_DIR'], str(directory / 'ultralytics-settings'))
            self.assertEqual({name: (current / name).read_bytes() for name in fonts}, fonts)
            return {}

        with patch.object(jobs, '_train_or_export', side_effect=train), patch.dict(jobs.os.environ), redirect_stdout(io.StringIO()):
            self.assertEqual(jobs.run_worker(job_file), 0)
        self.assertEqual({name: (previous / name).read_bytes() for name in fonts}, fonts)
        self.assertEqual({name: (previous / name).stat().st_mtime_ns for name in fonts}, before)

    def test_training_worker_preserves_current_font_and_copies_only_missing_font(self):
        job_file, previous, current = self.training_worker_files()
        previous.mkdir(parents=True)
        current.mkdir(parents=True)
        (previous / 'Arial.ttf').write_bytes(b'previous latin')
        (previous / 'Arial.Unicode.ttf').write_bytes(b'previous unicode')
        (current / 'Arial.ttf').write_bytes(b'current latin')
        with patch.object(jobs, '_train_or_export', return_value={}), patch.dict(jobs.os.environ), redirect_stdout(io.StringIO()):
            self.assertEqual(jobs.run_worker(job_file), 0)
        self.assertEqual((current / 'Arial.ttf').read_bytes(), b'current latin')
        self.assertEqual((current / 'Arial.Unicode.ttf').read_bytes(), b'previous unicode')

    def test_training_worker_without_previous_fonts_keeps_normal_training_path(self):
        job_file, _previous, current = self.training_worker_files()
        with patch.object(jobs, '_train_or_export', return_value={}) as train, patch.object(jobs.shutil, 'copy2') as copy, patch.dict(jobs.os.environ), redirect_stdout(io.StringIO()):
            self.assertEqual(jobs.run_worker(job_file), 0)
        train.assert_called_once()
        copy.assert_not_called()
        self.assertFalse(current.exists())

    def test_export_worker_does_not_reuse_training_fonts(self):
        job_file, previous, current = self.training_worker_files(kind='export')
        previous.mkdir(parents=True)
        (previous / 'Arial.Unicode.ttf').write_bytes(b'previous unicode')
        with patch.object(jobs, '_train_or_export', return_value={}), patch.object(jobs.shutil, 'copy2') as copy, patch.dict(jobs.os.environ), redirect_stdout(io.StringIO()):
            self.assertEqual(jobs.run_worker(job_file), 0)
        copy.assert_not_called()
        self.assertFalse(current.exists())

    def test_stream_ready_busy_identity_logs_and_owned_cancellation(self):
        worker = self.root / 'fake_model.py'
        worker.write_text('''import json, sys, time
print("fixture model loaded", file=sys.stderr, flush=True)
print(json.dumps({"type":"ready","classes":{"0":"start"}}), flush=True)
for line in sys.stdin:
    request=json.loads(line)
    time.sleep(.2)
    print(json.dumps({"type":"prediction", **request, "width":32,"height":24,"boxes":[]}), flush=True)
''', encoding='utf-8')
        image = self.root / 'immutable-frame.png'
        cv2.imwrite(str(image), np.zeros((24, 32, 3), np.uint8))
        original_popen = subprocess.Popen
        def launch(command, **kwargs):
            return original_popen([sys.executable, '-u', str(worker)], **kwargs)
        with patch.object(jobs.subprocess, 'Popen', side_effect=launch):
            session = jobs.DetectionSession(sys.executable, dict(weights=str(self.weights)), self.root / 'session')
        self.addCleanup(session.close)
        events = self.wait_events(session, 'ready')
        self.assertTrue(session.ready)
        self.assertTrue(session.submit(image, 91, 'recording-A', source_ms=1234.5))
        self.assertFalse(session.submit(image, 92, 'recording-A'))
        events += self.wait_events(session, 'prediction')
        row = next(e for e in events if e['type'] == 'prediction')
        self.assertEqual((row['frame_index'], row['source_id'], row['source_ms']), (91, 'recording-A', 1234.5))
        self.assertTrue(session.submit(image, 3, 'new-recording'))
        session.cancel()
        self.assertIsNotNone(session.job.process.poll())
        self.assertEqual(session.job.poll()['state'], 'cancelled')
        self.assertFalse(session.ready)
        text, offset = session.job.read_log()
        self.assertIn('fixture model loaded', text)
        self.assertGreater(offset, 0)

    def test_cancel_uses_owned_pid_and_preserves_completed_job(self):
        process = SimpleNamespace(pid=27391, poll=lambda: None, wait=lambda timeout: 0)
        with patch.object(jobs.os, 'name', 'nt'), patch.object(jobs.subprocess, 'run') as command:
            jobs._stop(process)
        self.assertEqual(command.call_args.args[0], ['taskkill', '/PID', '27391', '/T', '/F'])
        with patch.object(jobs.subprocess, 'run') as command:
            jobs._stop(SimpleNamespace(poll=lambda: 0))
        command.assert_not_called()

    def wait_events(self, session, kind):
        deadline = time.monotonic() + 8
        events = []
        while time.monotonic() < deadline:
            events += session.poll()
            if any(event.get('type') == kind for event in events):
                return events
            time.sleep(.01)
        self.fail(f'No {kind} event: {events}')


if __name__ == '__main__':
    unittest.main()
