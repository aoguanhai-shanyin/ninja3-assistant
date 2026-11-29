"""Offline Boss annotation service for WinUI. One JSON request/response per line."""
from __future__ import annotations

from copy import deepcopy
import contextlib
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import uuid

from . import debug_project as data
from . import model_jobs
from .iteration_training import METRICS_SCOPE, TRAINING_MODE, export_iteration_dataset, validate_iteration_training
from .winui_bridge_attack import AttackBridge
from .winui_bridge_index import DetectionIndexBridge

REPO = Path(__file__).resolve().parents[3]
STATE = REPO / 'data/runtime/boss-debugger/last-project.json'
FRAME_WRITE_COMMANDS = frozenset((
    'add_box', 'edit_box', 'delete_box', 'accept_prediction', 'review', 'split', 'anchor',
    'set_origin', 'observe_point', 'delete_observation', 'add_step', 'edit_step', 'delete_step',
    'set_motion', 'fit_motion', 'set_flash_geometry',
))


class WinUiBridge(AttackBridge, DetectionIndexBridge):
    def __init__(self, *, runtime_root=None, state_path=STATE):
        root = Path(runtime_root or REPO / 'data/runtime/boss-debugger-winui').resolve()
        root.mkdir(parents=True, exist_ok=True)
        self.session_dir = Path(tempfile.mkdtemp(prefix='session-', dir=root))
        self.project = data.new_project()
        self.project['model'] = dict(python=os.environ.get('MUMU_TRAIN_PYTHON', sys.executable),
            weights='', device='0', imgsz=960, epochs=40, batch=2, conf=.25)
        try:
            previous = json.loads(Path(state_path).read_text(encoding='utf-8-sig'))
            defaults = data.load_project(previous['project'])
            self.project['model'].update(deepcopy(defaults.get('model', {})))
            self.project['settings'] = deepcopy(defaults.get('settings', {}))
        except (OSError, ValueError, KeyError, TypeError):
            pass
        self.defaults = deepcopy(self.project['model'])
        self.path = None
        self.dirty = False
        self.source = None
        self.source_id = None
        self.frame_index = 0
        self.frame_path = None
        self._frame_serial = 0
        self._image_cache = []
        self.detection = None
        self.predictions = []
        self._inflight = self._predicted = None
        self._inflight_path = None
        self.prediction_error = ''
        self.job = None
        self.job_status = dict(state='idle', log='', result=None)
        self._job_offset = 0
        self._job_project = None
        self.outputs_log = ''
        self.exiting = False
        self._closed = False
        self._attack_init()
        self._index_init()

    def _row(self):
        if self.source_id is None:
            raise ValueError('请先打开录像。')
        return next(row for row in self.project['sources'] if row['id'] == self.source_id)

    @staticmethod
    def _open_source(row):
        # Source also serves the historical editor; importing it creates no Tk window.
        from .editor import Source
        spec = dict(kind='video', path=row['path'])
        timestamps = Path(row.get('timestamps_path') or Path(row['path']).with_name('timestamps.csv'))
        if timestamps.is_file():
            spec['timestamps_path'] = str(timestamps)
        return Source(spec)

    def _frame_in_source(self):
        if self.source_id is None:
            return False
        row = self._row()
        return row['start_frame'] <= self.frame_index < row['end_frame_exclusive']

    def _require_frame_identity(self, command, request):
        if 'expected_source_id' in request or 'expected_frame_index' in request:
            if (request.get('expected_source_id') != self.source_id or
                    type(request.get('expected_frame_index')) is not int or
                    request['expected_frame_index'] != self.frame_index or
                    'expected_source_id' not in request):
                raise ValueError('画面已改变或缺少完整帧身份，请重新选择当前帧后重试。')
        if command in FRAME_WRITE_COMMANDS and not self._frame_in_source():
            raise ValueError('当前帧不在所选片段内，只能预览；请选择覆盖此帧的片段后再编辑。')

    def _set_frame(self, index, *, force=False, allow_outside=False):
        row = self._row()
        start, end = (0, self.source.count) if allow_outside else (row['start_frame'], row['end_frame_exclusive'])
        if type(index) is not int or not start <= index < end:
            raise ValueError('帧号超出当前片段。')
        if force or index != self.frame_index or self.frame_path is None:
            image = self.source.frame(index)
            self._frame_serial += 1
            path = self.session_dir / f'frame-{self._frame_serial:08d}.png'
            image.save(path, compress_level=1)
            self.frame_index, self.frame_path = index, path
            self._remember_image(path)
            self.predictions = []
            self._predicted = None
            self.prediction_error = ''

    def _navigate_frame(self, index):
        row = self._row()
        if type(index) is not int or not 0 <= index < self.source.count:
            raise ValueError('帧号超出录像范围。')
        target = row if row['start_frame'] <= index < row['end_frame_exclusive'] else None
        if target is None:
            path = os.path.normcase(str(Path(row['path']).expanduser().resolve()))
            candidates = [source for source in self.project['sources']
                          if os.path.normcase(str(Path(source['path']).expanduser().resolve())) == path
                          and source['start_frame'] <= index < source['end_frame_exclusive']]
            if len(candidates) > 1:
                raise ValueError('多个片段覆盖当前帧，请先明确选择要编辑的片段。')
            target = candidates[0] if candidates else None
        self._set_frame(index, allow_outside=True)
        if target is not None and target['id'] != self.source_id:
            self.source_id = target['id']
            self.predictions = []
            self._predicted = None
            self.prediction_error = ''

    def _select(self, source_id):
        row = next((row for row in self.project['sources'] if row['id'] == source_id), None)
        if row is None:
            raise ValueError('找不到视频片段。')
        source = self._open_source(row)
        old = self.source
        previous_id = self.source_id
        self.source, self.source_id = source, source_id
        try:
            self._set_frame(row['start_frame'], force=True)
        except Exception:
            self.source, self.source_id = old, previous_id
            source.close()
            raise
        if old:
            old.close()

    def _stop_detection(self):
        if self.detection:
            self.detection.close()
        self.detection = None
        self.predictions = []
        self._inflight = self._predicted = None
        self._inflight_path = None
        self._cache_detection = False

    def _remember_image(self, path):
        self._image_cache.append(Path(path))
        self._prune_images()

    def _prune_images(self):
        # Retain a generous window for asynchronous native reads plus the detector's
        # immutable in-flight image, even when inference lags far behind playback.
        protected = {self.frame_path, self._inflight_path}
        preview = getattr(self, '_live_preview', {}).get('frame_path')
        if preview:
            protected.add(Path(preview))
        for path in self._image_cache[:]:
            if len(self._image_cache) <= 64:
                break
            if path in protected:
                continue
            try:
                path.unlink(missing_ok=True)
            except OSError:
                # Windows readers may temporarily deny deletion; retry next poll.
                continue
            self._image_cache.remove(path)

    def _config(self):
        config = {key: self.project['model'][key]
                  for key in ('weights', 'device', 'imgsz', 'epochs', 'batch', 'conf')}
        config['move_map'] = {move['class_name']: move['id'] for move in self.project['moves']}
        return config

    def _job_dir(self, kind):
        root = Path(self.project.get('settings', {}).get('output_root') or
                    REPO / 'data/experiments/boss-debugger-winui').expanduser().resolve()
        root.mkdir(parents=True, exist_ok=True)
        return root / f'{kind}-{uuid.uuid4().hex}'

    def _poll(self):
        if self.job:
            status = self.job.poll()
            log, self._job_offset = self.job.read_log(self._job_offset)
            self.outputs_log = (self.outputs_log + log)[-32000:]
            self.job_status = {**status, 'log': self.outputs_log}
            if status['state'] not in ('running', 'starting'):
                result = status.get('result') or {}
                if (status['state'] == 'completed' and result.get('ok') is not False and
                        self.project is self._job_project and result.get('weights')):
                    weights = Path(result['weights']).resolve()
                    if weights.is_file():
                        self.project['model']['weights'] = str(weights)
                        self.dirty = True
                self.job = None
        self._poll_detection_index()
        if self.detection:
            for event in self.detection.poll():
                kind = event.get('type')
                if kind in ('prediction', 'error'):
                    key = event.get('source_id'), event.get('frame_index')
                    if kind == 'error' and event.get('source_id') is None:
                        self.prediction_error = event.get('error', '检测失败。')
                    if key == self._inflight:
                        self._inflight = None
                        self._inflight_path = None
                    if key == (self.source_id, self.frame_index):
                        self._predicted = key
                        if kind == 'prediction':
                            self.predictions = event.get('boxes', [])
                        else:
                            self.prediction_error = event.get('error', '检测失败。')
                elif kind == 'exit':
                    self.prediction_error = str((event.get('result') or {}).get('error') or '检测进程已退出。')
                    self._stop_detection()
                    break
            key = self.source_id, self.frame_index
            if (self.detection and self.frame_path and self._inflight is None and self._predicted != key
                    and self.detection.submit(self.frame_path, self.frame_index, self.source_id,
                                              source_ms=self.source.ts[self.frame_index])):
                self._inflight = key
                self._inflight_path = self.frame_path
        self._prune_images()

    def _class(self, name):
        if not isinstance(name, str) or not name.strip() or len(name.splitlines()) != 1:
            raise ValueError('类别名称必须是非空单行文字。')
        name = name.strip()
        if name not in ('boss', 'player', 'attack', *data.ATTACK_CLASSES,
                        *self.project.get('target_classes', []),
                        *(move['class_name'] for move in self.project['moves'])):
            data.add_target_class(self.project, name)
        return name

    def _box(self, name, xyxy):
        name = self._class(name)
        move = next((move for move in self.project['moves'] if move['class_name'] == name), None)
        if move:
            return dict(role='onset', xyxy=xyxy, boss_id=move['boss_id'], move_id=move['id'])
        return dict(role=name if name in ('boss', 'player', 'attack') else 'attack', xyxy=xyxy,
                    **({'class_name': name} if name not in ('boss', 'player', 'attack') else {}))

    def _current_annotation(self, identifier):
        annotation = next((box for box in self.project['annotations'] if box['id'] == identifier), None)
        if annotation is None or (annotation['source_id'], annotation['frame_index']) != (self.source_id, self.frame_index):
            raise ValueError('只能修改当前片段当前帧的标注。')
        return annotation

    def _save(self, path=None):
        destination = Path(path).expanduser().resolve() if path else self.path
        if destination is None:
            raise ValueError('请先保存工程并选择工程文件路径。')
        data.save_project(destination, self.project)
        self.path, self.dirty = destination, False

    def _train(self):
        if self.job:
            raise ValueError('已有模型任务进行中，请等待完成或停止。')
        self._cancel_detection_index()
        for source_id, index in {(box['source_id'], box['frame_index']) for box in self.project['annotations']}:
            frame = next((row for row in self.project['frames'] if
                          (row['source_id'], row['frame_index']) == (source_id, index)), None)
            if frame is None or not frame['reviewed']:
                data.review_frame(self.project, source_id, index)
                self.dirty = True
        self._save()
        warnings = validate_iteration_training(self.project)
        snapshot, config = deepcopy(self.project), self._config()
        python = self.project['model']['python']
        manifest = export_iteration_dataset(snapshot, self._job_dir('dataset'))
        if self.project != snapshot or self._config() != config:
            raise ValueError('导出期间工程或设置已改变；请重新保存并训练。')
        self._stop_detection()
        job = model_jobs.start_job(python, dict(kind='train', dataset=manifest['dataset_yaml'],
                                   training_mode=TRAINING_MODE, metrics_scope=METRICS_SCOPE,
                                   independent_validation=False, **config),
                                   self._job_dir('train'))
        self.job, self._job_project = job, self.project
        self._job_offset = 0
        self.outputs_log = '\n'.join(warnings) + ('\n' if warnings else '')
        self.job_status = dict(state='running', log=self.outputs_log, result=None)

    def _settings(self, request):
        model = request.get('model', request.get('config', {key: request[key] for key in
            ('python', 'weights', 'device', 'imgsz', 'epochs', 'batch', 'conf') if key in request}))
        if not isinstance(model, dict):
            raise ValueError('model 必须是设置对象。')
        if 'settings' in request and not isinstance(request['settings'], dict):
            raise ValueError('settings 必须是设置对象。')
        updated = {**self.project['model'], **model}
        for key in ('imgsz', 'epochs', 'batch'):
            value = updated[key]
            if isinstance(value, bool) or (isinstance(value, float) and not value.is_integer()):
                raise ValueError(f'{key} 必须为正整数。')
            updated[key] = int(value)
            if updated[key] <= 0:
                raise ValueError(f'{key} 必须为正整数。')
        if updated['imgsz'] % 32:
            raise ValueError('imgsz 必须是32的整数倍。')
        updated['conf'] = float(updated['conf'])
        if not 0 < updated['conf'] <= 1:
            raise ValueError('conf 必须大于0且不超过1。')
        updated['device'] = str(updated['device']).strip()
        if updated['device'] != 'cpu' and not all(part.isdigit() for part in updated['device'].split(',')):
            raise ValueError('device 使用 cpu 或 CUDA 编号，例如0。')
        for key in ('python', 'weights'):
            if not isinstance(updated[key], str):
                raise ValueError(f'{key} 必须是文件路径。')
        self._stop_detection()
        self.project['model'] = updated
        if 'settings' in request:
            self.project['settings'].update(request['settings'])
        self.dirty = True

    def dispatch(self, request):
        command = request.get('command')
        self._require_offline(command, request)
        self._require_frame_identity(command, request)
        self._poll()
        if command == 'status':
            self._attack_poll()
        if command in ('init', 'status', 'timeline_info'):
            pass
        elif command == 'open_video':
            snapshot = deepcopy(self.project)
            identifier = data.add_video(self.project, request['path'])
            try:
                self._select(identifier)
            except Exception:
                self.project.clear()
                self.project.update(snapshot)
                raise
            self.dirty = True
        elif command == 'open_project':
            path = Path(request['path']).expanduser().resolve()
            project = data.load_project(path)
            project['model'] = {**self.defaults, **project.get('model', {})}
            previous = self.project
            self.project = project
            try:
                if project['sources']:
                    self._select(project['sources'][0]['id'])
                else:
                    if self.source:
                        self.source.close()
                    self.source, self.source_id, self.frame_path = None, None, None
            except Exception:
                self.project = previous
                raise
            self._stop_detection()
            self._clear_detection_index()
            self.path, self.dirty = path, False
        elif command == 'save':
            self._save(request.get('path'))
        elif command == 'select_source':
            self._select(request['source_id'])
        elif command == 'frame':
            self._navigate_frame(request['index'])
        elif command == 'add_class':
            self._class(request['name'])
            self.dirty = True
        elif command in ('add_box', 'accept_prediction'):
            self._row()
            if command == 'accept_prediction':
                index = request['index']
                if type(index) is not int or not 0 <= index < len(self.predictions):
                    raise ValueError('请选择当前帧的检测框。')
                prediction = self.predictions[index]
                name, xyxy = request.get('name', prediction['class_name']), prediction['xyxy']
            else:
                name, xyxy = request['name'], request['xyxy']
            snapshot = deepcopy(self.project)
            try:
                if command == 'accept_prediction':
                    name = self._class(name)
                    correct = request.get('correct_prediction', False)
                    if type(correct) is not bool:
                        raise ValueError('correct_prediction 必须是布尔值。')
                    matches = [box for box in self.project['annotations']
                               if (box['source_id'], box['frame_index']) == (self.source_id, self.frame_index)
                               and len(box['xyxy']) == len(xyxy) == 4
                               and all(abs(left - right) <= .001 for left, right in zip(box['xyxy'], xyxy))]
                    existing = next((box for box in matches if data.annotation_class(self.project, box) == name), None)
                    if existing is None and correct and len(matches) > 1:
                        raise ValueError('相同位置有多个人工框，请先选择具体人工框再改名。')
                    if existing is None and correct and len(matches) == 1:
                        existing = matches[0]
                        data.remove_annotation(self.project, existing['id'])
                        data.add_annotation(self.project, self.source_id, self.frame_index,
                                            annotation_id=existing['id'], **self._box(name, existing['xyxy']))
                    elif existing is None:
                        data.add_annotation(self.project, self.source_id, self.frame_index, **self._box(name, xyxy))
                else:
                    data.add_annotation(self.project, self.source_id, self.frame_index, **self._box(name, xyxy))
                data.review_frame(self.project, self.source_id, self.frame_index)
            except Exception:
                self.project.clear()
                self.project.update(snapshot)
                raise
            self.dirty = self.dirty or self.project != snapshot
        elif command == 'edit_box':
            old = self._current_annotation(request['annotation_id'])
            snapshot = deepcopy(self.project)
            try:
                box = self._box(request.get('name', data.annotation_class(self.project, old)),
                                request.get('xyxy', old['xyxy']))
                data.remove_annotation(self.project, old['id'])
                data.add_annotation(self.project, self.source_id, self.frame_index, annotation_id=old['id'], **box)
                data.review_frame(self.project, self.source_id, self.frame_index)
            except Exception:
                self.project.clear()
                self.project.update(snapshot)
                raise
            self.dirty = True
        elif command == 'delete_box':
            self._current_annotation(request['annotation_id'])
            data.remove_annotation(self.project, request['annotation_id'])
            if any((box['source_id'], box['frame_index']) == (self.source_id, self.frame_index)
                   for box in self.project['annotations']):
                data.review_frame(self.project, self.source_id, self.frame_index)
            self.dirty = True
        elif command == 'review':
            self._row()
            data.review_frame(self.project, self.source_id, self.frame_index)
            self.dirty = True
        elif command == 'split':
            self._row()
            snapshot = deepcopy(self.project)
            try:
                identifier = data.split_annotation_source(self.project, self.source_id, request['frame'], request.get('split', 'train'))
                self._select(identifier)
            except Exception:
                self.project.clear()
                self.project.update(snapshot)
                raise
            self.dirty = True
        elif command == 'set_split':
            row = self._row()
            candidate = deepcopy(self.project)
            for source in candidate['sources']:
                if source['group_id'] == row['group_id']:
                    source['split'] = request['split']
            errors = data.validate_project(candidate)
            if errors:
                raise ValueError('\n'.join(errors))
            self.project['sources'][:] = candidate['sources']
            self.dirty = True
        elif command == 'settings':
            self._settings(request)
        elif command == 'train':
            self._train()
        elif command == 'detect':
            if type(request['enabled']) is not bool:
                raise ValueError('enabled 必须是布尔值。')
            self._stop_detection()
            self.prediction_error = ''
            if request['enabled']:
                self._row()
                if self.job:
                    raise ValueError('训练进行中，请等待完成或停止。')
                if self._index_state == 'completed' or self._index_job is not None:
                    self._cache_detection = True
                else:
                    self.detection = model_jobs.DetectionSession(self.project['model']['python'], self._config(), self.session_dir / uuid.uuid4().hex)
        elif command == 'scan_detection_index':
            self._start_detection_index()
        elif command == 'cancel_detection_index':
            self._cancel_detection_index()
        elif command in ('cancel', 'exit'):
            self._stop_detection()
            self._cancel_detection_index()
            if self.job:
                self.job.cancel()
            self.exiting = command == 'exit'
            if self.exiting:
                self._attack_close()
        elif self._attack_dispatch(command, request):
            pass
        else:
            raise ValueError(f'未知命令：{command}')
        self._poll()
        state = self.state()
        if command == 'timeline_info':
            times = list(self.source.ts) if self.source else []
            state['timeline_info'] = dict(source_path=str(Path(self._row()['path']).expanduser().resolve()) if self.source else '',
                                          frame_times_ms=times, duration_ms=times[-1] if times else 0)
        return state

    def state(self):
        detection_index = self._detection_index_state()
        sources = {source['id']: source for source in self.project['sources']}
        reviewed = [frame for frame in self.project['frames'] if frame['reviewed']]
        positive_frames = {(box['source_id'], box['frame_index']) for box in self.project['annotations']}
        reviewed_frames = {(frame['source_id'], frame['frame_index']) for frame in reviewed}
        current = self.source_id, self.frame_index
        classes = list(self.project.get('target_classes', []))
        for box in self.project['annotations']:
            name = data.annotation_class(self.project, box)
            if name not in classes:
                classes.append(name)
        return dict(name=self.project['name'], path=str(self.path) if self.path else '', dirty=self.dirty,
            classes=classes, sources=[dict(id=row['id'], name=Path(row['path']).name, path=row['path'],
                start_frame=row['start_frame'], end_frame_exclusive=row['end_frame_exclusive'], split=row['split'], group_id=row['group_id'])
                for row in self.project['sources']], source_id=self.source_id, frame_index=self.frame_index,
            frame_in_source=self._frame_in_source(),
            frame_count=self.source.count if self.source else 0, time_ms=self.source.ts[self.frame_index] if self.source else 0,
            width=self.source.width if self.source else 0, height=self.source.height if self.source else 0,
            frame_path=str(self.frame_path) if self.frame_path else '',
            annotations=[dict(id=box['id'], class_name=data.annotation_class(self.project, box), xyxy=box['xyxy'])
                         for box in self.project['annotations'] if (box['source_id'], box['frame_index']) == current],
            predictions=self.predictions, reviewed=any((frame['source_id'], frame['frame_index']) == current for frame in reviewed),
            stats=dict(reviewed_train=sum(sources[frame['source_id']]['split'] == 'train' for frame in reviewed),
                       reviewed_val=sum(sources[frame['source_id']]['split'] == 'val' for frame in reviewed),
                       reviewed_frames=len(reviewed_frames), annotated_frames=len(positive_frames),
                       positive_frames=len(positive_frames), negative_frames=len(reviewed_frames - positive_frames),
                       total_boxes=len(self.project['annotations'])), model=deepcopy(self.project['model']),
            settings=deepcopy(self.project['settings']),
            job=self.job_status, outputs_log=self.outputs_log,
            detecting=self.detection is not None or self._cache_detection,
            prediction_pending=((self.detection is not None and self._predicted != current) or
                                (self._cache_detection and self._index_job is not None and self.frame_index not in self._index_boxes)),
            prediction_error=self.prediction_error, detection_index=detection_index,
            **self._attack_state())

    def handle(self, request):
        identifier = request.get('id') if isinstance(request, dict) else None
        try:
            if not isinstance(request, dict):
                raise ValueError('请求必须是 JSON 对象。')
            return dict(id=identifier, ok=True, state=self.dispatch(request))
        except Exception as error:
            return dict(id=identifier, ok=False, error=str(error))

    def close(self):
        if self._closed:
            return
        self._closed = True
        try:
            self._stop_detection()
            if self.job:
                self.job.cancel()
        finally:
            try:
                self._cancel_detection_index()
            finally:
                try:
                    self._attack_close()
                finally:
                    if self.source:
                        self.source.close()
                    shutil.rmtree(self.session_dir)


def main():
    # Imported libraries and exporters may print diagnostics; reserve stdout for JSON.
    output = sys.stdout
    with contextlib.redirect_stdout(sys.stderr):
        bridge = WinUiBridge()
        try:
            for line in sys.stdin:
                try:
                    response = bridge.handle(json.loads(line))
                except (ValueError, TypeError) as error:
                    response = dict(id=None, ok=False, error=str(error))
                output.write(json.dumps(response, ensure_ascii=False) + '\n')
                output.flush()
                if bridge.exiting:
                    break
        finally:
            bridge.close()
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
