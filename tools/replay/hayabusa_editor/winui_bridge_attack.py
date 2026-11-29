"""Motion correction and explicitly requested live controls for the native debugger."""
from copy import deepcopy
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import time
import uuid

from . import debug_project as data
from . import live_session
from . import motion_preview
from .motion_calibration import fit_parameters

RECORDING_OFFLINE_COMMANDS = frozenset((
    'open_video', 'open_project', 'select_source', 'frame', 'add_class', 'add_box', 'edit_box',
    'delete_box', 'review', 'split', 'set_split', 'settings', 'train', 'detect', 'accept_prediction',
    'add_boss', 'add_move', 'anchor', 'set_origin', 'set_motion', 'add_step', 'edit_step',
    'delete_step', 'observe_point', 'delete_observation', 'fit_motion', 'export_profile', 'verify_profile',
    'scan_detection_index', 'set_flash_geometry',
))


class AttackBridge:
    def _attack_init(self):
        self.control = dict(connected=False, owned=False, endpoint='http://127.0.0.1:17863', status={})
        self._service = self._client = self._recorder = None
        self._live_index = None
        self._live_worker = None
        self._live_image_index = None
        self._live_image_serial = 0
        self._live_preview = dict(frame_path='', width=0, height=0, index=None, latest_index=None,
                                  receipt_ms=None, running=False)
        self._profile_snapshot = None
        self._profile_source = None
        self._verified_path = self._verified_identity = self._verified_project = self._verified_source = None

    def _plan(self):
        plan = self._row().get('motion_plan')
        if plan is None:
            raise ValueError('请先选择招式并定位起手。')
        return plan

    def _move(self):
        plan = self._plan()
        return next(move for move in self.project['moves'] if move['id'] == plan['move_id'])

    def _commit_attack(self, mutation):
        snapshot = deepcopy(self.project)
        try:
            mutation()
            errors = data.validate_project(self.project)
            if errors:
                raise ValueError('\n'.join(errors))
        except Exception:
            self.project.clear()
            self.project.update(snapshot)
            raise
        self.dirty = True

    def _candidate(self, path=None):
        from .winui_bridge import REPO
        worker = Path(path or REPO / 'build/boss-profile-worker/Ninja3Worker.exe').expanduser().resolve()
        if not worker.is_file():
            raise ValueError('缺少支持修正规则的 Worker，请先构建 build/boss-profile-worker。')
        return worker

    def _profile_project(self):
        snapshot = deepcopy(self.project)
        # Connection, recording and output directories do not affect frozen rules.
        snapshot.pop('settings', None)
        return snapshot

    def _verify(self, request):
        profile = Path(request['profile_path']).expanduser().resolve()
        if not profile.is_file():
            raise ValueError('请选择已导出的本地运行配置。')
        if (str(profile) == self.control.get('profile_path') and self._profile_snapshot is not None and
                (self._profile_project() != self._profile_snapshot or self.source_id != self._profile_source)):
            raise ValueError('工程或修正参数已改变，请重新导出本招规则。')
        worker = self._candidate(request.get('worker') or self._live_worker or
                                 self.project.get('settings', {}).get('worker'))
        identity = self._profile_identity(profile)
        project, source_id = self._profile_project(), self.source_id
        result = subprocess.run([str(worker), '--mode', 'verify-boss-profile', '--boss-profile', str(profile)],
            capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=120,
            creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        if result.returncode:
            raise ValueError((result.stderr or result.stdout)[-3000:])
        events = [json.loads(line) for line in result.stdout.splitlines() if line.startswith('{')]
        if not any(event.get('event') == 'verification' and event.get('value', {}).get('passed') for event in events):
            raise ValueError('Worker没有返回规则校验成功回执。')
        if identity != self._profile_identity(profile):
            raise ValueError('规则文件在校验期间已改变，请重新校验。')
        self._verified_path, self._verified_identity = str(profile), identity
        self._verified_project, self._verified_source = project, source_id
        self.control.update(profile_path=str(profile), verification=dict(passed=True, current=True, log=result.stdout[-16000:]))
        return profile, worker

    @staticmethod
    def _profile_identity(path):
        before = path.stat()
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        after = path.stat()
        if (before.st_mtime_ns, before.st_size) != (after.st_mtime_ns, after.st_size):
            raise ValueError('规则文件正在改变，请重新校验。')
        return after.st_mtime_ns, after.st_size, digest

    def _verification_current(self):
        if (not self.control.get('verification', {}).get('passed') or
                self.control.get('profile_path') != self._verified_path or
                self._profile_project() != self._verified_project or self.source_id != self._verified_source):
            return False
        try:
            return self._profile_identity(Path(self._verified_path)) == self._verified_identity
        except (OSError, ValueError):
            return False

    def _live_start(self, request):
        settings = self.project.setdefault('settings', {})
        index = request.get('index', int(settings.get('mumu_index', 1)))
        worker = self._candidate(request.get('worker'))
        folder = request.get('folder', settings.get('mumu_folder', ''))
        endpoint = request.get('endpoint', self.control['endpoint'])
        live_session.ensure_no_other_worker(index)
        service = self._service or live_session.ControlService()
        result = service.start(sys.executable, folder, index, worker, endpoint=endpoint,
                               log_path=self._job_dir('control') / 'service.log')
        self._service, self._client = service, service.client
        self._live_index, self._live_worker = index, worker
        self.control.update(result, connected=True, status=dict(state='starting'))
        settings.update(mumu_folder=str(folder), mumu_index=str(index))
        self.dirty = True
        for _attempt in range(40):
            try:
                self.control['status'] = self._client.status()
                self.control.pop('error', None)
                break
            except RuntimeError:
                time.sleep(.1)

    def _require_client(self):
        if self._client is None or self._service is None:
            raise ValueError('请先从本调试器启动控制服务。')
        return self._client

    def _attack_poll(self):
        if self._client is not None:
            try:
                self.control.update(connected=True, status=self._client.status())
                self.control.pop('error', None)
            except RuntimeError as error:
                self.control.update(connected=False, error=str(error))

    def _require_offline(self, command, request):
        if (command in RECORDING_OFFLINE_COMMANDS and self._recorder is not None and
                self._recorder.status().get('running')):
            raise ValueError('正在录制实时画面，请先结束录像再编辑或分析离线视频。')
        if command == 'train' or command == 'detect' and request.get('enabled') is True:
            if self._client is not None:
                status = self._client.status()
                self.control.update(connected=True, status=status)
                if status.get('state') in ('starting', 'running', 'paused', 'stopping'):
                    raise ValueError('当前 Worker 活动尚未停止，请先停止观察或实测，再训练或回放检测。')

    def _require_no_analysis(self):
        if self.job is not None or self.detection is not None or getattr(self, '_index_job', None) is not None:
            raise ValueError('离线训练或检测正在进行，请先停止模型任务再启动实时采集或实测。')

    def _attack_dispatch(self, command, request):
        if command == 'add_boss':
            data.add_boss(self.project, request['name'])
            self.dirty = True
        elif command == 'add_move':
            data.add_move(self.project, request['boss_id'], request['name'], class_name=request.get('class_name'))
            self.dirty = True
        elif command == 'anchor':
            row = self._row()
            frame = request.get('frame_index', self.frame_index)
            def anchor():
                old = row.get('motion_plan', {})
                row['motion_plan'] = dict(move_id=request['move_id'], anchor_frame=frame,
                    origin=None, parameters=deepcopy(old.get('parameters') or
                        motion_preview.default_parameters(row['width'], row['height'])), observations=[])
            self._commit_attack(anchor)
            self._set_frame(frame)
        elif command == 'set_origin':
            def origin():
                plan = self._plan()
                plan['origin'] = dict(x=request['x'], y=request['y'])
                plan.pop('calibration', None)
            self._commit_attack(origin)
        elif command == 'set_motion':
            parameters = request['parameters']
            if not isinstance(parameters, dict) or set(parameters) - set(motion_preview.PARAMETERS):
                raise ValueError('请选择有效的运动参数。')
            def motion():
                plan = self._plan()
                plan['parameters'].update(parameters)
                plan.pop('calibration', None)
            self._commit_attack(motion)
        elif command == 'set_flash_geometry':
            geometry = request['geometry'] if 'geometry' in request else {
                key: request[key] for key in ('offset_y', 'half_height')}
            def flash_geometry():
                self._move()['flash_geometry'] = deepcopy(geometry)
                self._plan().pop('calibration', None)
            self._commit_attack(flash_geometry)
        elif command in ('add_step', 'edit_step', 'delete_step'):
            def step():
                rows = self._move()['steps']
                if command == 'add_step':
                    rows.append({key: request[key] for key in ('action', 'offset_ms', 'hold_ms')})
                else:
                    index = request['index']
                    if type(index) is not int or not 0 <= index < len(rows):
                        raise ValueError('请选择当前招式的指令。')
                    if command == 'delete_step':
                        del rows[index]
                    else:
                        rows[index].update({key: request[key] for key in ('action', 'offset_ms', 'hold_ms') if key in request})
                rows.sort(key=lambda row: row['offset_ms'])
                self._plan().pop('calibration', None)
            self._commit_attack(step)
        elif command in ('observe_point', 'delete_observation'):
            def observation():
                plan = self._plan()
                frame = request.get('frame_index', self.frame_index)
                rows = [row for row in plan.get('observations', []) if row['frame_index'] != frame]
                if command == 'observe_point':
                    rows.append(dict(frame_index=frame, x=request['x'], y=request['y']))
                plan['observations'] = sorted(rows, key=lambda row: row['frame_index'])
                plan.pop('calibration', None)
            self._commit_attack(observation)
        elif command == 'fit_motion':
            plan, row, move = self._plan(), self._row(), self._move()
            names = request.get('parameter_names', ['jump_speed', 'gravity'])
            samples = [dict(ms=self.source.ts[point['frame_index']] - self.source.ts[plan['anchor_frame']],
                            x=point['x'], y=point['y']) for point in plan.get('observations', [])]
            result = fit_parameters(plan, move['steps'], samples, row['width'], row['height'], names)
            plan['parameters'] = result['parameters']
            plan['calibration'] = dict(fitted=list(names), **{key: result[key] for key in
                ('rmse_before', 'rmse_after', 'observations')})
            self.dirty = True
        elif command == 'export_profile':
            from .dodge_profile import export_profile
            output = Path(request['output']).expanduser().resolve()
            export_profile(self.project, self.source_id, request['onnx_path'], output)
            self.control['profile_path'] = str(output)
            self.control.pop('verification', None)
            self._profile_snapshot, self._profile_source = self._profile_project(), self.source_id
        elif command == 'verify_profile':
            self._verify(request)
        elif command == 'live_start':
            self._live_start(request)
        elif command == 'live_control':
            action = request['action']
            if action not in ('status', 'launch', 'start_observe', 'pause', 'resume', 'stop'):
                raise ValueError('不支持的控制动作。')
            if action == 'start_observe':
                self._require_no_analysis()
            client = self._require_client()
            self.control['status'] = getattr(client, action)()
            self.control.pop('error', None)
        elif command == 'record_start':
            self._require_no_analysis()
            client = self._require_client()
            if self._recorder is None:
                self._recorder = live_session.ScreenshotRecorder(client)
            from .winui_bridge import REPO
            root = Path(request.get('output_root') or self.project.get('settings', {}).get('record_root') or
                        ('D:/CodexArtifacts/boss-debugger' if Path('D:/').exists() else REPO / 'data/experiments/boss-debugger/recordings'))
            destination = root.expanduser().resolve() / (time.strftime('%Y%m%d-%H%M%S-') + uuid.uuid4().hex[:8])
            self._recorder.start(destination, request.get('fps', 5), request.get('codec', 'FFV1'))
            self._live_image_index = None
            self._live_preview = dict(frame_path='', width=0, height=0, index=None, latest_index=None,
                                      receipt_ms=None, running=True)
        elif command == 'record_stop':
            if self._recorder:
                self._recorder.stop()
        elif command == 'open_recording':
            status = self._recorder.status() if self._recorder else {}
            if status.get('running'):
                raise ValueError('请先停止录像再打开回放。')
            if not status.get('video'):
                raise ValueError('尚无本调试器录制的录像。')
            self.dispatch(dict(command='open_video', path=status['video']))
        elif command == 'run_profile':
            if type(request.get('observe_only', False)) is not bool:
                raise ValueError('observe_only 必须是布尔值。')
            self._require_no_analysis()
            profile, worker = self._verify(request)
            if self._client is None:
                self._live_start(dict(worker=str(worker)))
            client = self._require_client()
            if client.status().get('state') in ('starting', 'running', 'paused', 'stopping'):
                raise ValueError('已有 Worker 活动，请先停止后再运行修正规则。')
            live_session.ensure_no_other_worker(self._live_index)
            self.control['status'] = client.start_profile(profile, request.get('observe_only', False))
        else:
            return False
        return True

    def _attack_state(self):
        plan = self._row().get('motion_plan') if self.source_id else None
        rows = []
        flash_band = None
        if plan and self.source:
            start = self.source.ts[plan['anchor_frame']]
            duration = self.source.ts[self._row()['end_frame_exclusive'] - 1] - start
            last = max((step['offset_ms'] for step in self._move()['steps']), default=0)
            end = min(duration, max(2000, last + 2000))
            times = list(range(0, max(1, int(end)), 20))
            if times[-1] < end:
                times.append(end)
            rows = motion_preview.simulate(plan, self._move()['steps'], times, self.source.width, self.source.height)
            move = self._move()
            geometry = move.get('flash_geometry')
            boxes = [box for box in self.project['annotations'] if box['source_id'] == self.source_id and
                     box['frame_index'] == plan['anchor_frame'] and box['role'] == 'onset' and
                     box.get('move_id') == move['id']]
            if geometry and len(boxes) == 1:
                center = (boxes[0]['xyxy'][1] + boxes[0]['xyxy'][3]) / 2 + geometry['offset_y']
                flash_band = dict(center_y=center, top=center - geometry['half_height'],
                                  bottom=center + geometry['half_height'], anchor_frame=plan['anchor_frame'])
        recording = self._recorder.status() if self._recorder else dict(running=False, frames=0)
        self._live_preview['running'] = bool(recording.get('running'))
        if self._recorder:
            latest = self._recorder.latest_frame()
            if latest:
                self._live_preview['latest_index'] = latest['index']
            if latest and latest['index'] != self._live_image_index:
                import cv2
                self._live_image_serial += 1
                path = self.session_dir / f'live-{self._live_image_serial:08d}.png'
                if cv2.imwrite(str(path), latest['image']):
                    self.control['live_frame_path'] = str(path)
                    self._live_image_index = latest['index']
                    height, width = latest['image'].shape[:2]
                    received = latest.get('monotonic_seconds')
                    self._live_preview.update(frame_path=str(path), width=width, height=height,
                        index=latest['index'], receipt_ms=received * 1000 if received is not None else None)
                    self._remember_image(path)
        self.control.setdefault('verification', dict(passed=False))['current'] = self._verification_current()
        return dict(bosses=deepcopy(self.project['bosses']), moves=deepcopy(self.project['moves']),
                    motion_plan=deepcopy(plan), motion_rows=rows, flash_band=flash_band,
                    motion_time_ms=(self.source.ts[self.frame_index] - self.source.ts[plan['anchor_frame']]
                                    if plan and self.source else None),
                    control=deepcopy(self.control), recording=recording,
                    live_preview=deepcopy(self._live_preview))

    def _attack_close(self):
        try:
            if self._recorder:
                self._recorder.stop()
        finally:
            if self._service:
                self._service.stop()
                self._service = self._client = None
                self.control.update(connected=False, owned=False)
