"""Native debugger protocol checks using tiny videos and owned model doubles."""
from copy import deepcopy
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import cv2
import numpy as np

from tools.replay.hayabusa_editor import debug_project as data
from tools.replay.hayabusa_editor import winui_bridge as bridge_module
from tools.replay.hayabusa_editor import winui_bridge_attack as attack_module


class FakeJob:
    def __init__(self):
        self.status = dict(state='running', result=None)
        self.cancelled = False

    def poll(self):
        return self.status

    def read_log(self, offset):
        text = 'epoch 1/2\n'
        return text[offset:], len(text)

    def cancel(self):
        self.cancelled = True
        self.status = dict(state='cancelled', result=None)
        return self.status


class FakeDetection:
    def __init__(self, *args):
        self.events = []
        self.requests = []
        self.busy = False
        self.closed = False

    def submit(self, path, frame_index, source_id, source_ms=None):
        if self.busy:
            return False
        self.requests.append(dict(path=path, frame_index=frame_index, source_id=source_id, source_ms=source_ms))
        self.busy = True
        return True

    def poll(self):
        events, self.events = self.events, []
        if events:
            self.busy = False
        return events

    def close(self):
        self.closed = True

    def prediction(self, request, name='飞镖'):
        self.events.append(dict(type='prediction', source_id=request['source_id'],
            frame_index=request['frame_index'], boxes=[dict(class_name=name, confidence=.9, xyxy=[1, 2, 14, 18])]))


class WinUiBridgeTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.video = self.root / 'screen.avi'
        writer = cv2.VideoWriter(str(self.video), cv2.VideoWriter_fourcc(*'MJPG'), 10, (32, 24))
        self.assertTrue(writer.isOpened())
        for index in range(6):
            image = np.full((24, 32, 3), index * 30, np.uint8)
            image[index: index + 5, 4:10] = [50, 240, 60]
            writer.write(image)
        writer.release()
        (self.root / 'timestamps.csv').write_text('index,monotonicSeconds\n0,100\n1,100.11\n2,100.21\n3,100.34\n4,100.49\n5,100.6\n', encoding='utf-8')
        self.bridge = bridge_module.WinUiBridge(runtime_root=self.root / 'runtime', state_path=self.root / 'no-state')
        self.addCleanup(self.bridge.close)
        self.weights = self.root / 'selected.pt'
        self.weights.write_bytes(b'local test weights, never run')

    def send(self, command, **kwargs):
        response = self.bridge.handle(dict(id=command, command=command, **kwargs))
        self.assertEqual(response['id'], command)
        self.assertTrue(response['ok'], response.get('error'))
        return response['state']

    def fail_command(self, command, text, **kwargs):
        response = self.bridge.handle(dict(id=31, command=command, **kwargs))
        self.assertEqual(response['id'], 31)
        self.assertFalse(response['ok'])
        self.assertIn(text, response['error'])

    def open_video(self):
        return self.send('open_video', path=str(self.video))

    def annotated_training_project(self):
        self.open_video()
        self.send('settings', python=sys.executable, weights=str(self.weights), device='cpu',
                  imgsz=640, epochs=2, batch=1, conf=.4,
                  settings={'output_root': str(self.root / 'jobs')})
        self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18])
        self.send('review')
        self.send('split', frame=3, split='val')
        self.send('add_box', name='飞镖', xyxy=[2, 3, 15, 19])
        self.send('review')
        self.send('save', path=str(self.root / 'project.json'))

    def test_new_project_copies_only_defaults_from_old_state(self):
        old = data.new_project('Old annotations')
        data.add_video(old, self.video)
        data.add_target_class(old, '旧类')
        old['model'] = dict(weights=str(self.weights), device='cpu')
        old['settings'] = dict(output_root=str(self.root / 'old-output'))
        path = self.root / 'old.json'
        data.save_project(path, old)
        before = path.read_bytes()
        state = self.root / 'last.json'
        state.write_text(json.dumps(dict(project=str(path))), encoding='utf-8')
        bridge = bridge_module.WinUiBridge(runtime_root=self.root / 'runtime', state_path=state)
        try:
            result = bridge.handle(dict(command='init'))['state']
            self.assertEqual(result['sources'], [])
            self.assertEqual(result['classes'], [])
            self.assertEqual(result['path'], '')
            self.assertEqual(result['model']['weights'], str(self.weights))
            self.assertEqual(result['model']['epochs'], 40)
            self.assertEqual(path.read_bytes(), before)
        finally:
            bridge.close()

    def test_frame_identity_real_csv_and_cache_changes_only_with_frame(self):
        initial = self.open_video()
        first = Path(initial['frame_path'])
        stamp = first.stat().st_mtime_ns
        self.assertTrue(first.is_relative_to(self.bridge.session_dir))
        self.assertEqual((initial['width'], initial['height'], initial['frame_count']), (32, 24, 6))
        self.send('status')
        self.send('review')
        self.send('frame', index=0)
        self.assertEqual(first.stat().st_mtime_ns, stamp)
        self.assertEqual(len(list(self.bridge.session_dir.glob('frame-*.png'))), 1)
        result = self.send('frame', index=3)
        self.assertAlmostEqual(result['time_ms'], 340)
        self.assertNotEqual(result['frame_path'], str(first))
        sibling = self.bridge.session_dir.parent / 'unowned-file.txt'
        sibling.write_text('preserve', encoding='utf-8')
        self.bridge.close()
        self.assertFalse(first.exists())
        self.assertTrue(sibling.exists())

    def test_chinese_boxes_auto_include_edit_delete_and_current_frame_guard(self):
        self.open_video()
        self.send('add_class', name='闪光 飞镖')
        state = self.send('add_box', name='闪光 飞镖', xyxy=[1, 2, 14, 18])
        self.assertTrue(state['reviewed'])
        identifier = state['annotations'][0]['id']
        self.assertEqual(state['annotations'][0]['class_name'], '闪光 飞镖')
        self.assertTrue(self.send('review')['reviewed'])
        state = self.send('edit_box', annotation_id=identifier, name='红斩击', xyxy=[2, 3, 15, 19])
        self.assertTrue(state['reviewed'])
        self.assertEqual(state['annotations'][0]['id'], identifier)
        self.assertEqual(state['annotations'][0]['class_name'], '红斩击')
        self.send('frame', index=1)
        self.fail_command('delete_box', '当前', annotation_id=identifier)
        self.fail_command('edit_box', '当前', annotation_id=identifier, xyxy=[1, 2, 4, 5])
        self.send('frame', index=0)
        self.send('review')
        state = self.send('delete_box', annotation_id=identifier)
        self.assertFalse(state['reviewed'])
        self.assertEqual(state['annotations'], [])
        before = deepcopy(self.bridge.project)
        self.fail_command('add_box', '范围', name='无效类别应撤回', xyxy=[-1, 2, 4, 5])
        self.assertEqual(self.bridge.project, before)

    def test_explicit_segment_split_moves_frames_and_prevents_cross_segment_edits(self):
        initial = self.open_video()
        self.send('frame', index=4)
        identifier = self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18])['annotations'][0]['id']
        self.send('review')
        split = self.send('split', frame=3, split='val')
        self.assertEqual(split['frame_index'], 3)
        self.assertEqual([(row['start_frame'], row['end_frame_exclusive'], row['split']) for row in split['sources']],
                         [(0, 3, 'train'), (3, 6, 'val')])
        self.assertNotEqual(split['sources'][0]['group_id'], split['sources'][1]['group_id'])
        self.assertEqual(self.bridge.project['annotations'][0]['source_id'], split['source_id'])
        self.assertEqual(self.send('frame', index=4)['annotations'][0]['id'], identifier)
        self.send('set_split', split='test')
        state = self.send('frame', index=2)
        self.assertEqual(state['source_id'], initial['source_id'])
        self.assertTrue(state['frame_in_source'])
        self.send('select_source', source_id=initial['source_id'])
        self.assertEqual(self.send('status')['frame_index'], 0)
        self.fail_command('delete_box', '当前', annotation_id=identifier)
        self.fail_command('set_split', 'split', split='automatic')

    def test_settings_and_save_round_trip_do_not_overwrite_another_project(self):
        self.annotated_training_project()
        original = self.root / 'project.json'
        self.assertFalse(self.send('status')['dirty'])
        self.send('settings', config=dict(epochs='4', batch='2', conf='.33'))
        second = self.root / 'other.json'
        self.send('save', path=str(second))
        self.assertEqual(data.load_project(original)['model']['epochs'], 2)
        state = self.send('open_project', path=str(second))
        self.assertEqual(state['stats'], dict(reviewed_train=1, reviewed_val=1, reviewed_frames=2,
            annotated_frames=2, positive_frames=2, negative_frames=0, total_boxes=2))
        self.assertEqual(state['model']['epochs'], 4)
        self.assertEqual(state['model']['conf'], .33)
        self.assertEqual(state['path'], str(second.resolve()))
        self.fail_command('settings', '32', imgsz=641)
        self.assertEqual(self.send('status')['model']['imgsz'], 640)

    def test_nested_live_settings_round_trip_and_state_does_not_alias_project(self):
        self.open_video()
        settings = dict(mumu_folder=str(self.root / 'MuMu folder'), mumu_index='2',
                        worker=str(self.root / 'Ninja3Worker.exe'), record_root=str(self.root / 'recordings'),
                        record_fps='8.5', record_codec='FFV1')
        state = self.send('settings', epochs=3, settings=settings)
        self.assertEqual(state['settings'], settings)
        self.assertEqual(state['model']['epochs'], 3)
        self.assertIsNot(state['settings'], self.bridge.project['settings'])
        state['settings']['mumu_folder'] = 'changed response only'
        self.assertEqual(self.bridge.project['settings']['mumu_folder'], settings['mumu_folder'])
        path = self.root / 'live-settings.json'
        self.send('save', path=str(path))
        self.send('settings', settings=dict(mumu_folder='temporary change', record_codec='MJPG'))
        restored = self.send('open_project', path=str(path))
        self.assertEqual(restored['settings'], settings)
        self.assertEqual(self.send('status')['settings'], settings)
        self.assertEqual(restored['model']['epochs'], 3)

    def test_training_requires_saved_project_but_not_independent_validation(self):
        self.open_video()
        self.send('settings', python=sys.executable, weights=str(self.weights), device='cpu',
                  settings={'output_root': str(self.root / 'jobs')})
        self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18])
        self.send('review')
        with patch.object(bridge_module.model_jobs, 'start_job', return_value=FakeJob()) as start:
            self.fail_command('train', '保存')
            start.assert_not_called()
            self.send('save', path=str(self.root / 'project.json'))
            state = self.send('train')
            self.assertEqual(state['job']['state'], 'running')
            self.assertEqual(start.call_args.args[1]['metrics_scope'], 'training-replay')
            self.assertFalse(start.call_args.args[1]['independent_validation'])

    def test_training_exports_reviewed_frames_then_uses_new_best_for_next_training(self):
        self.annotated_training_project()
        first, second = FakeJob(), FakeJob()
        with patch.object(bridge_module.model_jobs, 'start_job', side_effect=[first, second]) as start:
            state = self.send('train')
            self.assertEqual(state['job']['state'], 'running')
            self.assertIn('epoch 1/2', state['outputs_log'])
            spec = start.call_args.args[1]
            self.assertEqual((spec['weights'], spec['epochs'], spec['device']), (str(self.weights), 2, 'cpu'))
            manifest = json.loads(Path(spec['dataset']).with_name('manifest.json').read_text(encoding='utf-8'))
            self.assertEqual(len(manifest['frames']), 2)
            self.fail_command('train', '已有模型任务')
            self.assertEqual(start.call_count, 1)
            best = self.root / 'best.pt'
            best.write_bytes(b'trained')
            first.status = dict(state='completed', returncode=0, result=dict(ok=True, weights=str(best)))
            state = self.send('status')
            self.assertEqual(state['model']['weights'], str(best.resolve()))
            self.assertTrue(state['dirty'])
            self.send('train')
            self.assertEqual(start.call_args.args[1]['weights'], str(best.resolve()))
            self.send('cancel')
            self.assertTrue(second.cancelled)
            self.assertEqual(self.send('status')['job']['state'], 'cancelled')

    def test_stale_export_never_starts_a_model(self):
        self.annotated_training_project()
        original_export = data.export_yolo
        def export(snapshot, destination):
            manifest = original_export(snapshot, destination)
            self.bridge.project['model']['epochs'] += 1
            return manifest
        with patch.object(data, 'export_yolo', side_effect=export), patch.object(bridge_module.model_jobs, 'start_job') as start:
            self.fail_command('train', '已改变')
            start.assert_not_called()

    def test_detection_pending_stale_frames_and_accepting_named_prediction(self):
        initial = self.open_video()
        with patch.object(bridge_module.model_jobs, 'DetectionSession', FakeDetection):
            self.assertTrue(self.send('detect', enabled=True)['prediction_pending'])
            detector = self.bridge.detection
            old = detector.requests[-1]
            state = self.send('frame', index=2)
            self.assertEqual(state['predictions'], [])
            detector.prediction(old)
            state = self.send('status')
            self.assertEqual(state['predictions'], [])
            self.assertTrue(state['prediction_pending'])
            current = detector.requests[-1]
            self.assertEqual((current['frame_index'], current['source_id']), (2, initial['source_id']))
            self.assertAlmostEqual(current['source_ms'], 210)
            detector.prediction(current)
            state = self.send('status')
            self.assertFalse(state['prediction_pending'])
            self.assertEqual(state['predictions'][0]['class_name'], '飞镖')
            state = self.send('accept_prediction', index=0, name='红色飞镖')
            self.assertEqual(state['annotations'][0]['class_name'], '红色飞镖')
            self.assertTrue(state['reviewed'])
            self.assertIn('红色飞镖', state['classes'])
            self.send('frame', index=3)
            self.fail_command('accept_prediction', '当前帧', index=0)
            self.send('detect', enabled=False)
            self.assertTrue(detector.closed)
            self.assertFalse(self.send('status')['detecting'])

    def test_detection_same_frame_number_in_other_source_never_displays_old_boxes(self):
        initial = self.open_video()
        with patch.object(bridge_module.model_jobs, 'DetectionSession', FakeDetection):
            self.send('detect', enabled=True)
            detector = self.bridge.detection
            old = detector.requests[-1]
            new = self.open_video()
            self.assertNotEqual(new['source_id'], initial['source_id'])
            detector.prediction(old)
            state = self.send('status')
            self.assertEqual(state['frame_index'], 0)
            self.assertEqual(state['predictions'], [])
            self.assertEqual(detector.requests[-1]['source_id'], new['source_id'])
            self.send('settings', epochs=3)
            self.assertTrue(detector.closed)

    def test_exit_cancels_only_owned_jobs_and_cache_cleanup_is_idempotent(self):
        self.open_video()
        self.bridge.job = FakeJob()
        job = self.bridge.job
        with patch.object(bridge_module.model_jobs, 'DetectionSession', FakeDetection):
            self.bridge.detection = FakeDetection()
            detector = self.bridge.detection
            self.send('exit')
            self.assertTrue(self.bridge.exiting)
            self.assertTrue(job.cancelled)
            self.assertTrue(detector.closed)
        self.bridge.close()
        self.bridge.close()
        self.assertFalse(self.bridge.session_dir.exists())

    def test_module_stdout_has_one_json_response_per_request_and_no_window(self):
        result = subprocess.run([sys.executable, '-u', '-m', 'tools.replay.hayabusa_editor.winui_bridge'],
            input='{"id":1,"command":"init"}\nnot JSON\n{"id":2,"command":"unknown"}\n{"id":3,"command":"exit"}\n',
            capture_output=True, text=True, encoding='utf-8', timeout=15)
        self.assertEqual(result.returncode, 0, result.stderr)
        rows = [json.loads(line) for line in result.stdout.splitlines()]
        self.assertEqual([row['id'] for row in rows], [1, None, 2, 3])
        self.assertEqual([row['ok'] for row in rows], [True, False, False, True])
        self.assertEqual(rows[0]['state']['sources'], [])
        self.assertFalse(self.bridge.handle([])['ok'])

    def motion_project(self):
        self.open_video()
        boss = self.send('add_boss', name='隼白')['bosses'][0]['id']
        move = self.send('add_move', boss_id=boss, name='四连飞镖', class_name='隼白四连起手')['moves'][0]['id']
        self.send('anchor', move_id=move, frame_index=1)
        self.send('set_origin', x=10, y=12)
        return move

    def test_add_move_promotes_existing_training_class_without_relabelling_boxes(self):
        self.open_video()
        self.send('add_box', name='鬼火起手', xyxy=[1, 2, 14, 18])
        self.send('review')
        boss = self.send('add_boss', name='隼白')['bosses'][0]['id']
        before = deepcopy(self.bridge.project)
        state = self.send('add_move', boss_id=boss, name='鬼火', class_name='鬼火起手')
        move = state['moves'][0]['id']
        expected = deepcopy(before['annotations'][0])
        expected.update(role='onset', boss_id=boss, move_id=move)
        expected.pop('class_name')
        self.assertEqual(self.bridge.project['annotations'], [expected])
        self.assertEqual(self.bridge.project['frames'], before['frames'])
        self.assertNotIn('鬼火起手', self.bridge.project['target_classes'])
        self.assertIn('鬼火起手', state['classes'])
        self.assertEqual(state['annotations'][0]['class_name'], '鬼火起手')
        self.assertTrue(state['reviewed'])
        self.send('add_box', name='鬼火起手', xyxy=[15, 3, 24, 20])
        self.assertTrue(all(box['role'] == 'onset' and box['move_id'] == move
                            for box in self.bridge.project['annotations']))
        destination = self.root / 'promoted-project.json'
        self.send('save', path=str(destination))
        self.assertEqual(data.load_project(destination), self.bridge.project)
        before = deepcopy(self.bridge.project)
        saved = destination.read_bytes()
        self.fail_command('add_move', '不能重复', boss_id=boss, name='重复招式', class_name='鬼火起手')
        self.assertEqual(self.bridge.project, before)
        self.assertFalse(self.bridge.dirty)
        self.assertEqual(destination.read_bytes(), saved)

    def test_failed_move_promotion_leaves_bridge_project_and_saved_file_unchanged(self):
        self.open_video()
        self.send('add_box', name='地板剑气起手', xyxy=[1, 2, 14, 18])
        boss = self.send('add_boss', name='隼白')['bosses'][0]['id']
        destination = self.root / 'unchanged-project.json'
        self.send('save', path=str(destination))
        saved = destination.read_bytes()
        self.bridge.project['sources'][0]['fps'] = 0
        before = deepcopy(self.bridge.project)
        self.fail_command('add_move', 'fps', boss_id=boss, name='地板剑气', class_name='地板剑气起手')
        self.assertEqual(self.bridge.project, before)
        self.assertFalse(self.bridge.dirty)
        self.assertEqual(destination.read_bytes(), saved)

    def test_motion_anchor_parameters_steps_and_observations_are_transactional(self):
        move = self.motion_project()
        state = self.send('set_motion', parameters=dict(rope_y=18, jump_speed=30, gravity=60, reaction_ms=0))
        self.assertEqual(state['motion_plan']['move_id'], move)
        self.assertEqual(state['motion_plan']['anchor_frame'], 1)
        self.assertEqual(state['motion_time_ms'], 0)
        self.assertAlmostEqual(state['motion_rows'][-1]['ms'], 490)
        self.assertEqual(state['motion_rows'][0]['x'], 10)
        self.assertAlmostEqual(self.send('frame', index=3)['motion_time_ms'], 230)
        self.send('add_step', action='FlipDown', offset_ms=200, hold_ms=20)
        state = self.send('add_step', action='Jump', offset_ms=0, hold_ms=30)
        self.assertEqual([row['action'] for row in state['moves'][0]['steps']], ['Jump', 'FlipDown'])
        self.send('edit_step', index=1, offset_ms=250)
        self.send('observe_point', frame_index=2, x=11, y=10)
        state = self.send('observe_point', frame_index=2, x=12, y=11)
        self.assertEqual(state['motion_plan']['observations'], [dict(frame_index=2, x=12, y=11)])
        snapshot = deepcopy(self.bridge.project)
        for command, arguments in [('set_motion', dict(parameters={'gravity': -1})),
                                   ('observe_point', dict(frame_index=0, x=1, y=2)),
                                   ('set_origin', dict(x=40, y=2)),
                                   ('add_step', dict(action='Invalid', offset_ms=300, hold_ms=20)),
                                   ('edit_step', dict(index=-1, offset_ms=1)),
                                   ('anchor', dict(move_id='missing'))]:
            with self.subTest(command=command):
                self.assertFalse(self.bridge.handle(dict(command=command, **arguments))['ok'])
                self.assertEqual(self.bridge.project, snapshot)
        self.send('delete_observation', frame_index=2)
        state = self.send('delete_step', index=1)
        self.assertEqual(state['motion_plan']['observations'], [])
        self.assertEqual(len(state['moves'][0]['steps']), 1)

    def test_motion_fit_uses_recorded_time_relative_to_anchor(self):
        self.motion_project()
        self.send('add_step', action='Jump', offset_ms=0, hold_ms=20)
        self.send('observe_point', frame_index=2, x=10, y=8)
        self.send('observe_point', frame_index=3, x=10, y=6)
        parameters = dict(self.bridge._plan()['parameters'], jump_speed=44)
        with patch.object(attack_module, 'fit_parameters', return_value=dict(parameters=parameters,
                rmse_before=5, rmse_after=1, observations=2)) as fit:
            state = self.send('fit_motion', parameter_names=['jump_speed'])
        samples = fit.call_args.args[2]
        self.assertAlmostEqual(samples[0]['ms'], 100)
        self.assertAlmostEqual(samples[1]['ms'], 230)
        self.assertEqual(state['motion_plan']['parameters']['jump_speed'], 44)
        self.assertEqual(state['motion_plan']['calibration']['fitted'], ['jump_speed'])

    def test_flash_geometry_band_uses_anchor_box_and_preserves_training_labels(self):
        move = self.motion_project()
        self.assertIsNone(self.send('status')['flash_band'])
        self.send('set_flash_geometry', geometry=dict(offset_y=2, half_height=4))
        self.assertIsNone(self.send('status')['flash_band'], 'Geometry alone cannot invent an onset location')
        self.send('add_box', name='隼白四连起手', xyxy=[1, 2, 14, 18])
        self.send('review')
        before = deepcopy(self.bridge.project)
        before_export = data.export_yolo(before, self.root / 'before-geometry')
        self.bridge.project['sources'][0]['motion_plan']['calibration'] = dict(fitted=['jump_speed'])
        state = self.send('set_flash_geometry', geometry=dict(offset_y=3, half_height=5))
        self.assertEqual(state['flash_band'], dict(center_y=13, top=8, bottom=18, anchor_frame=1))
        self.assertNotIn('calibration', state['motion_plan'])
        self.assertTrue(state['dirty'])
        self.assertEqual(next(row for row in state['moves'] if row['id'] == move)['flash_geometry'],
                         dict(offset_y=3, half_height=5))
        for key in ('annotations', 'frames', 'target_classes'):
            self.assertEqual(self.bridge.project[key], before[key])
        after_export = data.export_yolo(self.bridge.project, self.root / 'after-geometry')
        self.assertEqual(before_export['class_names'], after_export['class_names'])
        self.assertEqual((self.root / 'before-geometry' / before_export['frames'][0]['label']).read_text(),
                         (self.root / 'after-geometry' / after_export['frames'][0]['label']).read_text())
        later = self.send('frame', index=3)
        self.assertEqual(later['flash_band'], state['flash_band'], 'The UI receives anchor identity and decides visibility')
        self.send('frame', index=1)
        self.send('add_box', name='隼白四连起手', xyxy=[16, 2, 28, 18])
        self.assertIsNone(self.send('status')['flash_band'], 'Multiple onset boxes must not select an arbitrary origin')

    def test_flash_geometry_command_is_transactional_and_requires_current_plan(self):
        self.open_video()
        self.fail_command('set_flash_geometry', '定位起手', geometry=dict(offset_y=2, half_height=4))
        self.motion_project()
        self.send('set_flash_geometry', offset_y=2, half_height=4)
        destination = self.root / 'flash-project.json'
        self.send('save', path=str(destination))
        before, saved = deepcopy(self.bridge.project), destination.read_bytes()
        for geometry in (None, {}, dict(offset_y=2, half_height=True), dict(offset_y=2, half_height=0),
                         dict(offset_y=float('inf'), half_height=4), dict(offset_y=2, half_height=4, unknown=1)):
            with self.subTest(geometry=geometry):
                self.fail_command('set_flash_geometry', '一闪几何', geometry=geometry)
                self.assertEqual(self.bridge.project, before)
                self.assertFalse(self.bridge.dirty)
                self.assertEqual(destination.read_bytes(), saved)

    def test_flash_geometry_export_and_edit_invalidate_verified_profile(self):
        self.motion_project()
        self.send('add_box', name='隼白四连起手', xyxy=[1, 2, 14, 18])
        self.send('add_step', action='DodgeFlash', offset_ms=150, hold_ms=20)
        self.send('set_flash_geometry', geometry=dict(offset_y=2, half_height=4))
        onnx = self.root / 'flash-model.onnx'
        onnx.write_bytes(b'owned fixture, no inference')
        output = self.root / 'flash-profile' / 'boss-profile.json'
        self.send('export_profile', onnx_path=str(onnx), output=str(output))
        self.assertEqual(json.loads(output.read_text())['moves'][0]['flash_geometry'],
                         dict(offset_y=2, half_height=4, reference_height=24))
        worker = self.root / 'flash-worker.exe'
        worker.write_bytes(b'owned worker, execution mocked')
        receipt = SimpleNamespace(returncode=0, stderr='', stdout='{"event":"verification","value":{"passed":true,"strategyVersion":"verified-dll"}}\n')
        with patch.object(attack_module.live_session.subprocess, 'run', return_value=receipt) as run:
            state = self.send('verify_profile', profile_path=str(output), worker=str(worker))
            self.assertTrue(state['control']['verification']['current'])
            state = self.send('set_flash_geometry', geometry=dict(offset_y=3, half_height=4))
            self.assertFalse(state['control']['verification']['current'])
            self.fail_command('verify_profile', '已改变', profile_path=str(output), worker=str(worker))
            self.assertEqual(run.call_count, 1)

    def profile_project(self):
        self.motion_project()
        self.send('add_step', action='Jump', offset_ms=0, hold_ms=20)
        onnx = self.root / 'model.onnx'
        onnx.write_bytes(b'fake ONNX, verification mocked')
        output = self.root / 'profile' / 'boss-profile.json'
        self.send('export_profile', onnx_path=str(onnx), output=str(output))
        worker = self.root / 'Ninja3Worker.exe'
        worker.write_bytes(b'fake worker, execution mocked')
        return output, worker

    def test_profile_export_and_offline_verification_reject_stale_corrections(self):
        output, worker = self.profile_project()
        self.assertTrue(output.is_file())
        self.assertTrue(output.with_name('source-project.json').is_file())
        receipt = SimpleNamespace(returncode=0, stderr='', stdout='{"event":"verification","value":{"passed":true,"strategyVersion":"verified-dll"}}\n')
        with patch.object(attack_module.live_session.subprocess, 'run', return_value=receipt) as run:
            state = self.send('verify_profile', profile_path=str(output), worker=str(worker))
            self.assertTrue(state['control']['verification']['passed'])
            self.assertEqual(run.call_args.args[0], [str(worker.resolve()), '--mode', 'verify-boss-profile', '--boss-profile', str(output.resolve())])
            self.send('set_origin', x=11, y=12)
            self.fail_command('verify_profile', '已改变', profile_path=str(output), worker=str(worker))
            self.assertEqual(run.call_count, 1)

    def test_profile_verification_worker_argv_prefers_request_live_saved_then_default(self):
        output, explicit = self.profile_project()
        live = self.root / 'live worker.exe'
        saved = self.root / 'saved dynamic worker.exe'
        default = self.root / 'build/boss-profile-worker/Ninja3Worker.exe'
        default.parent.mkdir(parents=True)
        for worker in (live, saved, default):
            worker.write_bytes(b'owned fake worker, execution mocked')
        self.send('settings', settings={'worker': str(saved)})
        project_path = self.root / 'saved-worker-project.json'
        self.send('save', path=str(project_path))
        self.assertEqual(data.load_project(project_path)['settings']['worker'], str(saved))
        receipt = SimpleNamespace(returncode=0, stderr='', stdout='{"event":"verification","value":{"passed":true,"strategyVersion":"verified-dll"}}\n')
        cases = [(str(explicit), live, str(saved), explicit),
                 (None, live, str(saved), live), (None, None, str(saved), saved),
                 (None, None, '', default)]
        with patch.object(bridge_module, 'REPO', self.root), \
                patch.object(attack_module.live_session.subprocess, 'run', return_value=receipt) as run:
            for requested, active, configured, expected in cases:
                with self.subTest(expected=expected.name):
                    self.bridge._live_worker = active
                    self.bridge.project['settings']['worker'] = configured
                    arguments = {'worker': requested} if requested is not None else {}
                    self.send('verify_profile', profile_path=str(output), **arguments)
                    self.assertEqual(run.call_args.args[0], [str(expected.resolve()), '--mode',
                        'verify-boss-profile', '--boss-profile', str(output.resolve())])

    def test_live_record_controls_are_explicit_and_shutdown_only_owned_service(self):
        worker = self.root / 'Ninja3Worker.exe'
        worker.write_bytes(b'fake worker')
        current = dict(state='stopped', worker=str(worker))
        calls = []
        class Client:
            def status(self):
                return dict(current)
            def launch(self):
                calls.append('launch')
                return dict(state='launched')
            def start_observe(self):
                current['state'] = 'running'
                calls.append('start_observe')
                return dict(current)
            def stop(self):
                calls.append('stop')
                current['state'] = 'stopped'
                return dict(current)
        class Service:
            def __init__(self):
                self.client = Client()
            def start(self, *args, **kwargs):
                calls.append('service_start')
                return dict(pid=123, owned=True, endpoint='http://127.0.0.1:17863')
            def stop(self):
                calls.append('service_stop')
        class Recorder:
            def __init__(self, client):
                self.client = client
                self.result = dict(running=False, frames=0, video=str(self_video))
            def start(self, destination, fps, codec):
                calls.append(('record', destination, fps, codec))
                self.result.update(running=True, frames=4)
                return self.status()
            def stop(self):
                calls.append('record_stop')
                self.result['running'] = False
                return self.status()
            def status(self):
                return dict(self.result)
            def latest_frame(self):
                return None
        self_video = self.video
        with patch.object(attack_module.live_session, 'ensure_no_other_worker') as preflight, \
                patch.object(attack_module.live_session, 'ControlService', Service), \
                patch.object(attack_module.live_session, 'ScreenshotRecorder', Recorder):
            self.fail_command('live_control', '先', action='launch')
            self.send('status')
            self.assertEqual(calls, [])
            state = self.send('live_start', folder=str(self.root), index=1, worker=str(worker))
            preflight.assert_called_once_with(1)
            self.assertTrue(state['control']['owned'])
            self.send('live_control', action='launch')
            self.send('live_control', action='start_observe')
            self.fail_command('live_control', '不支持', action='exit')
            state = self.send('record_start', output_root=str(self.root / 'recordings'), fps=8, codec='FFV1')
            self.assertTrue(state['recording']['running'])
            self.assertTrue(calls[-1][1].is_relative_to(self.root / 'recordings'))
            self.fail_command('open_recording', '停止')
            self.send('record_stop')
            state = self.send('open_recording')
            self.assertEqual(state['width'], 32)
            self.assertEqual(self.send('status')['control']['status']['state'], 'running')
            self.send('exit')
            self.bridge.close()
            self.assertEqual(calls.count('service_stop'), 1)

    def test_profile_model_verification_runs_before_any_live_operation(self):
        output, worker = self.profile_project()
        with patch.object(attack_module.live_session.subprocess, 'run', return_value=SimpleNamespace(returncode=1,
                stderr='wrong model classes', stdout='')), \
                patch.object(attack_module.live_session, 'ensure_no_other_worker') as preflight, \
                patch.object(attack_module.live_session, 'ControlService') as service:
            self.fail_command('run_profile', 'wrong model classes', profile_path=str(output), worker=str(worker))
            preflight.assert_not_called()
            service.assert_not_called()
        receipt = SimpleNamespace(returncode=0, stderr='', stdout='{"event":"verification","value":{"passed":true}}')
        with patch.object(attack_module.live_session.subprocess, 'run', return_value=receipt), \
                patch.object(attack_module.live_session, 'ensure_no_other_worker') as preflight:
            self.fail_command('run_profile', '策略版本', profile_path=str(output), worker=str(worker))
            preflight.assert_not_called()

    def test_run_profile_uses_verified_own_service_and_rejects_active_worker(self):
        output, worker = self.profile_project()
        calls = []
        current = {'state': 'stopped', 'worker': str(worker)}
        class Client:
            def status(self):
                return dict(current)
            def start_profile(self, profile, observe_only, version):
                calls.append((profile, observe_only, version))
                return dict(state='running', mode='boss-profile', observe_only=observe_only)
        self.bridge._client = Client()
        self.bridge._service = SimpleNamespace(stop=lambda: None)
        self.bridge._live_index = 1
        receipt = SimpleNamespace(returncode=0, stderr='', stdout='{"event":"verification","value":{"passed":true,"strategyVersion":"verified-dll"}}\n')
        with patch.object(attack_module.live_session.subprocess, 'run', return_value=receipt) as verify, \
                patch.object(attack_module.live_session, 'ensure_no_other_worker') as preflight:
            state = self.send('run_profile', profile_path=str(output), worker=str(worker), observe_only=True)
            self.assertEqual(calls, [(output.resolve(), True, 'verified-dll')])
            self.assertTrue(state['control']['status']['observe_only'])
            preflight.assert_called_once_with(1)
            current['state'] = 'running'
            self.fail_command('run_profile', '已有 Worker', profile_path=str(output), worker=str(worker))
            current.update(state='stopped', worker=str(self.root / 'another-worker.exe'))
            self.fail_command('run_profile', 'Worker 与本次校验不一致', profile_path=str(output), worker=str(worker))
            self.assertEqual(verify.call_count, 3)
            self.assertEqual(preflight.call_count, 1)
            self.assertEqual(len(calls), 1)

    def install_raw_recorder(self):
        recording = dict(running=True, frames=1)
        latest = dict(index=0, monotonic_seconds=100.1, image=np.zeros((48, 64, 3), np.uint8))
        def stop():
            recording['running'] = False
            return dict(recording)
        self.bridge._recorder = SimpleNamespace(status=lambda: dict(recording), latest_frame=lambda: dict(latest), stop=stop)
        return recording, latest

    def test_raw_recording_preview_is_separate_and_each_new_frame_has_an_immutable_path(self):
        offline = self.open_video()
        offline = self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18])
        recording, latest = self.install_raw_recorder()
        state = self.send('status')
        preview = state['live_preview']
        self.assertEqual((preview['width'], preview['height'], preview['index'], preview['latest_index']), (64, 48, 0, 0))
        self.assertEqual(preview['receipt_ms'], 100100)
        self.assertTrue(preview['running'])
        self.assertEqual((state['frame_path'], state['source_id'], state['annotations']),
                         (offline['frame_path'], offline['source_id'], offline['annotations']))
        first = Path(preview['frame_path'])
        first_pixels = first.read_bytes()
        self.assertEqual(self.send('status')['live_preview']['frame_path'], str(first))
        latest.update(index=1, monotonic_seconds=100.25, image=np.full((48, 64, 3), 220, np.uint8))
        recording['frames'] = 2
        second = self.send('status')['live_preview']
        self.assertNotEqual(second['frame_path'], str(first))
        self.assertEqual(second['latest_index'], 1)
        self.assertEqual(first.read_bytes(), first_pixels)
        self.send('record_stop')
        restored = self.send('status')
        self.assertFalse(restored['live_preview']['running'])
        self.assertEqual(restored['frame_path'], offline['frame_path'])
        self.bridge.close()
        self.assertFalse(first.exists())
        self.assertFalse(Path(second['frame_path']).exists())

    def test_recording_rejects_all_offline_edits_before_mutation_and_stop_restores_them(self):
        self.open_video()
        self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18])
        self.install_raw_recorder()
        snapshot = deepcopy(self.bridge.project)
        frame = self.bridge.frame_index
        for command in attack_module.RECORDING_OFFLINE_COMMANDS:
            with self.subTest(command=command):
                self.fail_command(command, '先结束录像')
                self.assertEqual(self.bridge.project, snapshot)
                self.assertEqual(self.bridge.frame_index, frame)
        self.send('record_stop')
        state = self.send('frame', index=1)
        self.assertEqual(state['frame_index'], 1)
        state = self.send('add_box', name='红斩击', xyxy=[2, 3, 15, 19])
        self.assertEqual(state['annotations'][0]['class_name'], '红斩击')

    def test_worker_observation_and_offline_models_are_mutually_exclusive_without_game_calls(self):
        self.open_video()
        current = dict(state='running', mode='capture')
        observe = unittest.mock.Mock(return_value=dict(current))
        self.bridge._client = SimpleNamespace(status=lambda: dict(current), start_observe=observe)
        self.bridge._service = SimpleNamespace(stop=lambda: None)
        with patch.object(bridge_module.model_jobs, 'DetectionSession', FakeDetection), \
                patch.object(bridge_module.model_jobs, 'start_job') as training:
            self.fail_command('detect', 'Worker', enabled=True)
            self.fail_command('train', 'Worker')
            training.assert_not_called()
            self.assertIsNone(self.bridge.detection)
            self.send('detect', enabled=False)
            current['state'] = 'stopped'
            self.send('detect', enabled=True)
            self.fail_command('live_control', '先停止模型任务', action='start_observe')
            self.fail_command('record_start', '先停止模型任务')
            observe.assert_not_called()
            self.send('detect', enabled=False)
            self.send('live_control', action='start_observe')
            observe.assert_called_once_with()

    def test_invalid_box_during_training_preserves_job_identity_and_automatic_best_weight(self):
        self.annotated_training_project()
        job = FakeJob()
        with patch.object(bridge_module.model_jobs, 'start_job', return_value=job):
            self.send('train')
        project = self.bridge.project
        self.fail_command('add_box', '范围', name='无效类别', xyxy=[-1, 2, 14, 18])
        self.assertIs(self.bridge.project, project)
        identifier = self.send('status')['annotations'][0]['id']
        self.fail_command('edit_box', '范围', annotation_id=identifier, xyxy=[-1, 2, 14, 18])
        self.assertIs(self.bridge.project, project)
        best = self.root / 'best.pt'
        best.write_bytes(b'trained')
        job.status = dict(state='completed', returncode=0, result=dict(ok=True, weights=str(best)))
        self.assertEqual(self.send('status')['model']['weights'], str(best.resolve()))

    def test_split_reopen_failure_restores_saved_document_source_and_dirty_flag(self):
        self.open_video()
        self.send('frame', index=4)
        self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18])
        self.send('review')
        self.send('save', path=str(self.root / 'project.json'))
        project, snapshot = self.bridge.project, deepcopy(self.bridge.project)
        source, frame = self.bridge.source_id, self.bridge.frame_index
        with patch.object(self.bridge, '_open_source', side_effect=ValueError('CSV reopen failed')):
            self.fail_command('split', 'CSV reopen failed', frame=3, split='val')
        self.assertIs(self.bridge.project, project)
        self.assertEqual(self.bridge.project, snapshot)
        state = self.send('status')
        self.assertEqual((state['source_id'], state['frame_index'], state['dirty']), (source, frame, False))

    def test_image_cache_is_bounded_and_keeps_the_detector_inflight_frame_readable(self):
        self.open_video()
        with patch.object(bridge_module.model_jobs, 'DetectionSession', FakeDetection):
            self.send('detect', enabled=True)
            detector = self.bridge.detection
            request = detector.requests[-1]
            protected = Path(request['path'])
            for index in range(1, 100):
                self.send('frame', index=index % 6)
            self.assertTrue(protected.is_file())
            self.assertLessEqual(len(list(self.bridge.session_dir.glob('*.png'))), 64)
            detector.prediction(request)
            self.send('status')
            self.send('frame', index=5)
            self.assertFalse(protected.exists())
            self.assertLessEqual(len(list(self.bridge.session_dir.glob('*.png'))), 64)
        self.send('detect', enabled=False)
        recording, latest = self.install_raw_recorder()
        for index in range(100):
            latest['index'] = index
            recording['frames'] = index + 1
            self.send('status')
        self.assertLessEqual(len(list(self.bridge.session_dir.glob('*.png'))), 64)
        self.assertTrue(self.bridge.frame_path.exists())
        self.assertTrue(Path(self.send('status')['live_preview']['frame_path']).exists())

    def test_profile_verification_current_tracks_content_timestamp_path_and_relevant_project_changes(self):
        output, worker = self.profile_project()
        receipt = SimpleNamespace(returncode=0, stderr='', stdout='{"event":"verification","value":{"passed":true,"strategyVersion":"verified-dll"}}\n')
        with patch.object(attack_module.live_session.subprocess, 'run', return_value=receipt):
            state = self.send('verify_profile', profile_path=str(output), worker=str(worker))
            self.assertTrue(state['control']['verification']['current'])
            contents, stamp = output.read_bytes(), output.stat()
            output.write_bytes(contents.replace(b'Jump', b'Drop'))
            os.utime(output, ns=(stamp.st_atime_ns, stamp.st_mtime_ns))
            self.assertFalse(self.send('status')['control']['verification']['current'], 'same-size, same-mtime edits require the content hash')
            output.write_bytes(contents)
            os.utime(output, ns=(stamp.st_atime_ns, stamp.st_mtime_ns + 1_000_000))
            self.assertFalse(self.send('status')['control']['verification']['current'])
            self.send('verify_profile', profile_path=str(output), worker=str(worker))
            self.bridge.project['settings'].update(mumu_folder='new install', record_root='new recordings')
            self.assertTrue(self.send('status')['control']['verification']['current'])
            self.bridge.control['profile_path'] = str(self.root / 'another-profile.json')
            self.assertFalse(self.send('status')['control']['verification']['current'])
            self.bridge.control['profile_path'] = str(output.resolve())
            self.send('set_origin', x=11, y=12)
            self.assertFalse(self.send('status')['control']['verification']['current'])

    def test_named_boxes_can_train_without_explicit_frame_review(self):
        self.open_video()
        self.send('settings', python=sys.executable, weights=str(self.weights), device='cpu',
                  settings={'output_root': str(self.root / 'jobs')})
        self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18])
        self.send('split', frame=3, split='val')
        state = self.send('add_box', name='飞镖', xyxy=[2, 3, 15, 19])
        self.assertEqual(state['stats']['reviewed_train'], 1)
        self.assertEqual(state['stats']['reviewed_val'], 1)
        self.send('save', path=str(self.root / 'auto-include.json'))
        with patch.object(bridge_module.model_jobs, 'start_job', return_value=FakeJob()) as start:
            self.send('train')
        manifest = json.loads(Path(start.call_args.args[1]['dataset']).with_name('manifest.json').read_text(encoding='utf-8'))
        self.assertEqual(len(manifest['frames']), 2)

    def test_training_includes_historical_box_frames_and_only_explicit_empty_negatives(self):
        self.annotated_training_project()
        for frame in self.bridge.project['frames']:
            frame['reviewed'] = False
        training_source = self.bridge.project['sources'][0]['id']
        data.review_frame(self.bridge.project, training_source, 1, reviewed=True)
        data.review_frame(self.bridge.project, training_source, 2, reviewed=False)
        with patch.object(bridge_module.model_jobs, 'start_job', return_value=FakeJob()) as start:
            self.send('train')
        saved = data.load_project(self.root / 'project.json')
        reviewed = {(frame['source_id'], frame['frame_index']) for frame in saved['frames'] if frame['reviewed']}
        self.assertIn((training_source, 0), reviewed)
        self.assertIn((training_source, 1), reviewed)
        self.assertNotIn((training_source, 2), reviewed)
        manifest = json.loads(Path(start.call_args.args[1]['dataset']).with_name('manifest.json').read_text(encoding='utf-8'))
        self.assertEqual(len(manifest['frames']), 3)

    def test_deleting_final_box_revokes_inclusion_until_empty_frame_is_explicitly_marked(self):
        self.open_video()
        self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18])
        state = self.send('add_box', name='飞镖', xyxy=[2, 3, 15, 19])
        first, last = [box['id'] for box in state['annotations']]
        self.assertTrue(self.send('delete_box', annotation_id=first)['reviewed'])
        state = self.send('delete_box', annotation_id=last)
        self.assertFalse(state['reviewed'])
        self.assertEqual(state['stats']['reviewed_train'], 0)
        self.assertTrue(self.send('review')['reviewed'])

    def test_full_video_navigation_crosses_560_without_changing_dataset_assignment(self):
        video = self.root / 'long-video.avi'
        writer = cv2.VideoWriter(str(video), cv2.VideoWriter_fourcc(*'MJPG'), 10, (32, 24))
        self.assertTrue(writer.isOpened())
        for index in range(600):
            writer.write(np.full((24, 32, 3), index % 256, np.uint8))
        writer.release()
        # The short fixture's timestamps.csv belongs only to its screen.avi.
        (self.root / 'timestamps.csv').unlink()
        initial = self.send('open_video', path=str(video))
        split = self.send('split', frame=560, split='val')
        assignments = deepcopy(self.bridge.project['sources'])
        decoder = self.bridge.source
        state = self.send('frame', index=559)
        self.assertEqual((state['source_id'], state['frame_index'], state['frame_in_source']),
                         (initial['source_id'], 559, True))
        self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18])
        state = self.send('frame', index=560)
        self.assertEqual((state['source_id'], state['frame_index'], state['frame_in_source']),
                         (split['source_id'], 560, True))
        self.assertIs(self.bridge.source, decoder)
        self.assertEqual(self.bridge.project['sources'], assignments)
        self.send('add_box', name='飞镖', xyxy=[2, 3, 15, 19])
        self.assertEqual([box['source_id'] for box in self.bridge.project['annotations']],
                         [initial['source_id'], split['source_id']])
        state = self.send('frame', index=599)
        self.assertEqual(state['frame_count'], 600)
        self.assertEqual(state['source_id'], split['source_id'])

    def test_stale_or_partial_expected_identity_rejects_writes_without_mutating_project(self):
        initial = self.open_video()
        split = self.send('split', frame=3, split='val')
        snapshot = deepcopy(self.bridge.project)
        for identity in (dict(expected_source_id=initial['source_id'], expected_frame_index=2),
                         dict(expected_source_id=split['source_id']), dict(expected_frame_index=3),
                         dict(expected_source_id=split['source_id'], expected_frame_index=True)):
            with self.subTest(identity=identity):
                self.fail_command('add_box', '身份', name='不得注册', xyxy=[1, 2, 14, 18], **identity)
                self.assertEqual(self.bridge.project, snapshot)
        state = self.send('add_box', name='飞镖', xyxy=[1, 2, 14, 18],
                          expected_source_id=split['source_id'], expected_frame_index=3)
        self.assertEqual(len(state['annotations']), 1)

    def test_unassigned_video_frames_are_preview_only_while_strict_set_frame_stays_strict(self):
        initial = self.open_video()
        self.bridge.project['sources'][0].update(start_frame=1, end_frame_exclusive=4)
        self.send('frame', index=2)
        snapshot = deepcopy(self.bridge.project)
        state = self.send('frame', index=5)
        self.assertFalse(state['frame_in_source'])
        self.assertEqual(state['source_id'], initial['source_id'])
        with self.assertRaises(ValueError):
            self.bridge._set_frame(5)
        for command in bridge_module.FRAME_WRITE_COMMANDS:
            with self.subTest(command=command):
                self.fail_command(command, '只能预览')
                self.assertEqual(self.bridge.project, snapshot)
        self.send('add_class', name='类别管理仍可用')
        self.send('settings', epochs=3)
        state = self.send('frame', index=2)
        self.assertTrue(state['frame_in_source'])
        self.assertEqual(state['source_id'], initial['source_id'])

    def test_ambiguous_cross_segment_navigation_is_atomic_and_current_source_has_priority(self):
        initial = self.open_video()
        source = self.bridge.project['sources'][0]
        source['end_frame_exclusive'] = 2
        second = deepcopy(source)
        second.update(id='second', group_id='second', start_frame=2, end_frame_exclusive=6)
        third = deepcopy(second)
        third.update(id='third', group_id='third')
        self.bridge.project['sources'].extend([second, third])
        original_path = self.bridge.frame_path
        self.fail_command('frame', '多个片段', index=3)
        self.assertEqual((self.bridge.source_id, self.bridge.frame_index, self.bridge.frame_path),
                         (initial['source_id'], 0, original_path))
        self.send('select_source', source_id='second')
        state = self.send('frame', index=3)
        self.assertEqual(state['source_id'], 'second')
        self.assertTrue(state['frame_in_source'])

    def test_sequential_and_seek_bridge_pngs_keep_native_frame_pixels(self):
        self.open_video()
        capture = cv2.VideoCapture(str(self.video))
        try:
            expected = []
            for _index in range(6):
                okay, image = capture.read()
                self.assertTrue(okay)
                expected.append(image)
        finally:
            capture.release()
        for index in (0, 1, 2, 5, 3, 4):
            with self.subTest(index=index):
                state = self.send('frame', index=index)
                np.testing.assert_array_equal(cv2.imread(state['frame_path']), expected[index])

    def test_timeline_info_returns_full_recorded_csv_times_only_on_explicit_request(self):
        empty = self.send('timeline_info')
        self.assertEqual(empty['timeline_info'], dict(source_path='', frame_times_ms=[], duration_ms=0))
        self.open_video()
        self.send('split', frame=3, split='val')
        self.send('frame', index=4)
        project = deepcopy(self.bridge.project)
        before = self.send('status')
        state = self.send('timeline_info')
        info = state['timeline_info']
        self.assertEqual(info['source_path'], str(self.video.resolve()))
        self.assertEqual(len(info['frame_times_ms']), state['frame_count'])
        np.testing.assert_allclose(info['frame_times_ms'], [0, 110, 210, 340, 490, 600])
        self.assertAlmostEqual(info['duration_ms'], 600)
        self.assertEqual((state['source_id'], state['frame_index'], state['dirty']),
                         (before['source_id'], before['frame_index'], before['dirty']))
        self.assertEqual(state['detection_index'], before['detection_index'])
        self.assertEqual(self.bridge.project, project)
        self.assertNotIn('timeline_info', self.send('status'))
        info['frame_times_ms'][0] = -100
        self.assertEqual(self.bridge.source.ts[0], 0)

    def test_accept_prediction_with_existing_same_name_and_geometry_is_idempotent(self):
        self.open_video()
        state = self.send('add_box', name='鬼火', xyxy=[1, 2, 14, 18])
        annotation = deepcopy(state['annotations'][0])
        self.send('save', path=str(self.root / 'idempotent.json'))
        self.bridge.predictions = [dict(class_name='鬼火起手', confidence=.9, xyxy=[1.0005, 2, 14, 18])]
        for _ in range(2):
            state = self.send('accept_prediction', index=0, name='鬼火')
            self.assertEqual(state['annotations'], [annotation])
            self.assertTrue(state['reviewed'])
            self.assertFalse(state['dirty'])
        data.review_frame(self.bridge.project, self.bridge.source_id, self.bridge.frame_index, reviewed=False)
        state = self.send('accept_prediction', index=0, name='鬼火')
        self.assertTrue(state['reviewed'])
        self.assertTrue(state['dirty'])
        self.assertEqual(state['annotations'], [annotation])

    def test_correct_prediction_renames_a_single_manual_box_preserving_id_and_manual_coordinates(self):
        self.open_video()
        original = self.send('add_box', name='鬼火起手', xyxy=[1, 2, 14, 18])['annotations'][0]
        self.bridge.predictions = [dict(class_name='鬼火起手', confidence=.9, xyxy=[1.0005, 2.0005, 14, 18])]
        state = self.send('accept_prediction', index=0, name='鬼火', correct_prediction=True)
        self.assertEqual(state['annotations'], [dict(original, class_name='鬼火')])
        self.assertTrue(state['reviewed'])
        self.assertEqual(self.send('accept_prediction', index=0, name='鬼火', correct_prediction=True)['annotations'],
                         [dict(original, class_name='鬼火')])
        state = self.send('accept_prediction', index=0, name='剑气')
        self.assertEqual(len(state['annotations']), 2, 'ordinary accept with another name still adds a box')
        self.assertEqual(state['annotations'][0], dict(original, class_name='鬼火'))

    def test_correct_prediction_ambiguous_manual_geometry_rolls_back_without_registering_a_class(self):
        self.open_video()
        self.send('add_box', name='鬼火起手', xyxy=[1, 2, 14, 18])
        self.send('add_box', name='剑气', xyxy=[1, 2, 14, 18])
        self.send('save', path=str(self.root / 'ambiguous.json'))
        project, snapshot = self.bridge.project, deepcopy(self.bridge.project)
        self.bridge.predictions = [dict(class_name='鬼火起手', confidence=.9, xyxy=[1, 2, 14, 18])]
        self.fail_command('accept_prediction', '具体人工框', index=0, name='鬼火', correct_prediction=True)
        self.assertIs(self.bridge.project, project)
        self.assertEqual(self.bridge.project, snapshot)
        self.assertFalse(self.send('status')['dirty'])
        state = self.send('accept_prediction', index=0, name='剑气', correct_prediction=True)
        self.assertEqual(len(state['annotations']), 2)
        self.assertEqual(self.bridge.project, snapshot)

    def test_iteration_stats_include_positive_and_explicit_negative_frames_from_test_sources(self):
        self.open_video()
        self.send('add_box', name='火', xyxy=[1, 2, 14, 18])
        self.send('split', frame=3, split='test')
        self.send('add_box', name='player', xyxy=[2, 3, 15, 19])
        self.send('frame', index=4)
        self.send('review')
        state = self.send('status')
        self.assertEqual(state['stats']['annotated_frames'], 2)
        self.assertEqual(state['stats']['positive_frames'], 2)
        self.assertEqual(state['stats']['negative_frames'], 1)
        self.assertEqual(state['stats']['reviewed_frames'], 3)
        self.assertEqual(state['stats']['reviewed_train'], 1)
        self.assertEqual(state['stats']['reviewed_val'], 0)


if __name__ == '__main__':
    unittest.main()
