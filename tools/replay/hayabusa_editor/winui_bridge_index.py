"""Owned full-video detection scans and a prediction-only in-memory frame index."""
from copy import deepcopy
import json
import os
from pathlib import Path

from . import model_jobs


class DetectionIndexBridge:
    def _index_init(self):
        self._index_job = None
        self._index_signature = None
        self._index_predictions_path = None
        self._index_offset = 0
        self._index_buffer = b''
        self._index_boxes = {}
        self._index_state = 'idle'
        self._index_total = 0
        self._index_error = ''
        self._index_revision = 0
        self._cache_detection = False

    @staticmethod
    def _file_identity(value):
        path = Path(value).expanduser().resolve()
        stamp = path.stat()
        if not path.is_file():
            raise ValueError('扫描需要本地录像和检测权重文件。')
        return os.path.normcase(str(path)), stamp.st_size, stamp.st_mtime_ns

    def _index_fingerprint(self):
        if self.source_id is None or self.source is None:
            return None
        try:
            model = self.project['model']
            return (self._file_identity(self._row()['path']), self.source.count,
                    self._file_identity(model['weights']),
                    os.path.normcase(str(Path(model['python']).expanduser().resolve())),
                    model['device'], model['imgsz'], model['conf'])
        except (OSError, ValueError, KeyError, TypeError):
            return None

    def _clear_detection_index(self):
        if self._index_job is not None:
            self._index_job.cancel()
        self._index_job = None
        self._index_signature = None
        self._index_predictions_path = None
        self._index_offset = 0
        self._index_buffer = b''
        self._index_boxes = {}
        self._index_state = 'idle'
        self._index_total = 0
        self._index_error = ''
        self._index_revision += 1
        if self._cache_detection:
            self._cache_detection = False
            self.predictions = []
            self._predicted = None

    def _validate_detection_index(self):
        if self._index_signature is not None and self._index_fingerprint() != self._index_signature:
            self._stop_detection()
            self._clear_detection_index()

    def _start_detection_index(self):
        self._row()
        if self.job is not None or self._index_job is not None:
            raise ValueError('已有训练或整段扫描进行中，请先等待或停止。')
        # Reuse the live/recording exclusion that also protects streaming replay.
        self._require_offline('detect', dict(enabled=True))
        signature = self._index_fingerprint()
        if signature is None:
            raise ValueError('请先选择存在的录像和本地检测权重。')
        self._stop_detection()
        self._clear_detection_index()
        directory = self._job_dir('detection-index')
        source = self._row()
        spec = dict(kind='detect', **self._config(), source=source['path'],
                    start_frame=0, end_frame_exclusive=self.source.count, stride=1,
                    source_id='physical-video-scan')
        timestamps = Path(source.get('timestamps_path') or Path(source['path']).with_name('timestamps.csv'))
        if timestamps.is_file():
            spec['timestamps_csv'] = str(timestamps)
        try:
            job = model_jobs.start_job(self.project['model']['python'], spec, directory)
        except Exception as error:
            self._index_state, self._index_error = 'failed', str(error)
            self._index_revision += 1
            raise
        self._index_job = job
        self._index_signature = signature
        self._index_predictions_path = directory / 'predictions.jsonl'
        self._index_state, self._index_total = 'running', self.source.count
        self._cache_detection = True
        self._index_revision += 1

    def _read_detection_rows(self):
        path = self._index_predictions_path
        if path is None or not path.is_file():
            return
        with path.open('rb') as stream:
            stream.seek(self._index_offset)
            chunk = stream.read()
            self._index_offset = stream.tell()
        if not chunk:
            return
        lines = (self._index_buffer + chunk).split(b'\n')
        self._index_buffer = lines.pop()
        changed = False
        for line in lines:
            if not line.strip():
                continue
            row = json.loads(line.decode('utf-8'))
            index, boxes = row.get('frame_index'), row.get('boxes')
            if type(index) is not int or not 0 <= index < self._index_total or not isinstance(boxes, list):
                raise ValueError('扫描结果的帧号或检测框无效。')
            # The scanner's source_id is deliberately ignored: a physical frame can
            # belong to another train/val segment when the user navigates to it.
            self._index_boxes[index] = boxes
            changed = True
        if changed:
            self._index_revision += 1

    def _cancel_detection_index(self):
        if self._index_job is None:
            return
        job = self._index_job
        job.cancel()
        try:
            self._read_detection_rows()
        except (OSError, ValueError, UnicodeError):
            pass
        self._index_job = None
        self._index_state = 'cancelled'
        self._index_revision += 1

    def _poll_detection_index(self):
        self._validate_detection_index()
        if self._index_job is not None:
            try:
                self._read_detection_rows()
                status = self._index_job.poll()
                if status['state'] not in ('running', 'starting'):
                    self._read_detection_rows()
                    result = status.get('result') or {}
                    state = status['state']
                    if state == 'completed' and (result.get('ok') is False or
                            len(self._index_boxes) != self._index_total or self._index_buffer.strip()):
                        state = 'failed'
                    self._index_state = state
                    self._index_error = (str(result.get('error') or '整段扫描未完整结束。')
                                         if state == 'failed' else '')
                    self._index_job = None
                    self._index_revision += 1
            except (OSError, ValueError, UnicodeError) as error:
                self._index_job.cancel()
                self._index_job = None
                self._index_state, self._index_error = 'failed', str(error)
                self._index_revision += 1
        if self.frame_index in self._index_boxes:
            self.predictions = deepcopy(self._index_boxes[self.frame_index])
            self._predicted = self.source_id, self.frame_index

    def _detection_index_state(self):
        self._validate_detection_index()
        return dict(state=self._index_state, processed=len(self._index_boxes), total=self._index_total,
                    hit_frames=sorted(index for index, boxes in self._index_boxes.items() if boxes),
                    revision=self._index_revision, error=self._index_error)
