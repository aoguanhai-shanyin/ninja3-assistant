"""Owned offline model processes for the Boss debugger; no ML imports in the UI."""
from __future__ import annotations

import argparse
import contextlib
import csv
import hashlib
import json
import math
import os
from pathlib import Path
import queue
import shutil
import signal
import subprocess
import sys
import threading
import time
import traceback


def _write(path, value):
    path = Path(path)
    temporary = path.with_suffix(path.suffix + '.tmp')
    temporary.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding='utf-8')
    os.replace(temporary, path)


def _sha(path):
    digest = hashlib.sha256()
    with Path(path).open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            digest.update(block)
    return digest.hexdigest()


def _spec(value):
    spec = dict(value)
    spec['kind'] = {'infer': 'detect'}.get(spec.get('kind'), spec.get('kind'))
    if spec['kind'] not in {'train', 'detect', 'export', 'stream'}:
        raise ValueError('模型任务必须为 train、detect、export 或 stream')
    for name in ('weights',) + (('dataset',) if spec['kind'] == 'train' else ()) + (('source',) if spec['kind'] == 'detect' else ()):
        path = Path(spec.get(name, '')).expanduser().resolve()
        if not path.is_file():
            raise ValueError(f'{name} 文件不存在：{path}')
        spec[name] = str(path)
    if spec['kind'] in {'train', 'export'} and Path(spec['weights']).suffix.lower() != '.pt':
        raise ValueError('训练和 ONNX 导出需要本地 .pt 检测权重')
    for name, default in (('imgsz', 960), ('epochs', 40), ('batch', 2), ('stride', 1)):
        value = spec.get(name, default)
        if type(value) is not int or value <= 0:
            raise ValueError(f'{name} 必须为正整数')
        spec[name] = value
    if spec['imgsz'] % 32:
        raise ValueError('imgsz 必须是32的整数倍')
    confidence = spec.get('conf', spec.get('confidence', .25))
    if isinstance(confidence, bool) or not isinstance(confidence, (int, float)) or not 0 < confidence <= 1:
        raise ValueError('conf 必须大于0且不超过1')
    spec['conf'] = float(confidence)
    device = str(spec.get('device', 'cpu')).strip()
    if device != 'cpu' and not all(part.isdigit() for part in device.split(',')):
        raise ValueError('device 使用 cpu 或 CUDA 编号，例如0')
    spec['device'] = device
    spec['move_map'] = dict(spec.get('move_map', spec.get('class_map', {})))
    if not all(isinstance(k, str) and isinstance(v, str) and k and v for k, v in spec['move_map'].items()):
        raise ValueError('move_map 必须为模型类别名到招式ID的映射')
    start = spec.get('start_frame', 0)
    end = spec.get('end_frame_exclusive', spec.get('end_frame'))
    if type(start) is not int or start < 0 or (end is not None and (type(end) is not int or end <= start)):
        raise ValueError('帧范围必须为非负起始帧和更大的结束帧（不含）')
    spec['start_frame'], spec['end_frame_exclusive'] = start, end
    return spec


def _stop(process):
    """Stop only the process tree created and still owned by this instance."""
    if process.poll() is not None:
        return
    if os.name == 'nt':
        subprocess.run(['taskkill', '/PID', str(process.pid), '/T', '/F'], capture_output=True,
                       creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0), timeout=10)
    else:
        try:
            os.killpg(process.pid, signal.SIGTERM)
        except ProcessLookupError:
            return
    try:
        process.wait(timeout=3)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=3)


class ModelJob:
    def __init__(self, python, spec, job_dir, *, stream=False):
        self.spec = _spec(spec)
        executable = Path(python).expanduser().resolve()
        if not executable.is_file():
            raise ValueError('请选择有效的 Python 解释器文件')
        self.directory = Path(job_dir).expanduser().resolve()
        self.directory.mkdir(parents=True, exist_ok=False)
        self.spec['output_dir'] = str(self.directory)
        self.job_file = self.directory / 'job.json'
        self.log_path = self.directory / 'job.log'
        self.result_path = self.directory / 'result.json'
        _write(self.job_file, self.spec)
        self._log = self.log_path.open('ab', buffering=0)
        self.cancelled = False
        options = dict(stdin=subprocess.PIPE if stream else subprocess.DEVNULL,
                       stdout=subprocess.PIPE if stream else self._log, stderr=self._log,
                       text=stream, encoding='utf-8' if stream else None,
                       errors='replace' if stream else None, bufsize=1 if stream else 0,
                       cwd=str(Path(__file__).resolve().parents[3]),
                       env={**os.environ, 'PYTHONIOENCODING': 'utf-8', 'PYTHONUNBUFFERED': '1'})
        if os.name == 'nt':
            options['creationflags'] = subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP
        else:
            options['start_new_session'] = True
        try:
            self.process = subprocess.Popen([str(executable), '-u', str(Path(__file__).resolve()),
                                             '--job-json', str(self.job_file)], **options)
        except BaseException:
            self._log.close()
            raise

    def poll(self):
        code = self.process.poll()
        result = None
        if code is not None and self.result_path.is_file():
            result = json.loads(self.result_path.read_text(encoding='utf-8'))
        state = 'running' if code is None else 'cancelled' if self.cancelled else 'completed' if code == 0 else 'failed'
        if code is not None and not self._log.closed:
            self._log.close()
        return dict(state=state, pid=self.process.pid, returncode=code, log=str(self.log_path), result=result)

    def read_log(self, offset=0):
        with self.log_path.open('rb') as stream:
            stream.seek(offset)
            data = stream.read()
            return data.decode('utf-8', errors='replace'), stream.tell()

    def cancel(self):
        if self.process.poll() is None:
            self.cancelled = True
            _stop(self.process)
        return self.poll()


def start_job(python, spec, job_dir):
    return ModelJob(python, spec, job_dir)


class DetectionSession:
    """One loaded model and at most one pending image; events never touch Tk."""
    def __init__(self, python, config, job_dir):
        self.job = ModelJob(python, {**config, 'kind': 'stream'}, job_dir, stream=True)
        self._events = queue.Queue()
        self._lock = threading.Lock()
        self._busy, self._ready, self._closed = True, False, False
        self._counter = 0
        self._thread = threading.Thread(target=self._read, name='boss-detection-output', daemon=True)
        self._thread.start()

    def _read(self):
        try:
            for line in self.job.process.stdout:
                try:
                    event = json.loads(line)
                except json.JSONDecodeError:
                    self._events.put(dict(type='log', text=line.rstrip()))
                    continue
                with self._lock:
                    if event.get('type') == 'ready':
                        self._ready, self._busy = True, False
                    elif event.get('type') in {'prediction', 'error'}:
                        self._busy = False
                self._events.put(event)
        finally:
            self.job.process.wait()
            self.job.process.stdout.close()
            if not self.job.process.stdin.closed:
                self.job.process.stdin.close()
            with self._lock:
                self._closed = True
            self._events.put(dict(type='exit', **self.job.poll()))

    @property
    def ready(self):
        with self._lock:
            return self._ready and not self._closed

    def submit(self, image_path, frame_index, source_id, source_ms=None):
        path = Path(image_path).expanduser().resolve()
        if not path.is_file() or type(frame_index) is not int or frame_index < 0:
            raise ValueError('请求需要有效图片文件和非负整数帧号')
        with self._lock:
            if self._closed or self._busy or not self._ready:
                return False
            self._counter += 1
            request = dict(image_path=str(path), frame_index=frame_index, source_id=source_id,
                           source_ms=source_ms, request_id=self._counter)
            try:
                self.job.process.stdin.write(json.dumps(request, ensure_ascii=False) + '\n')
                self.job.process.stdin.flush()
            except (BrokenPipeError, OSError):
                return False
            self._busy = True
            return True

    def poll(self):
        events = []
        while True:
            try:
                events.append(self._events.get_nowait())
            except queue.Empty:
                return events

    def close(self):
        with self._lock:
            if not self._closed:
                self._closed = True
                try:
                    self.job.process.stdin.close()
                except (BrokenPipeError, OSError):
                    pass
        # Closing a GUI must not leave a CUDA child or its decoder running.
        self.job.cancel()
        self._thread.join(timeout=1)

    cancel = close


def _emit(value):
    print(json.dumps(value, ensure_ascii=False), flush=True)


def _model(spec):
    from ultralytics import YOLO
    import torch
    torch.set_num_threads(2)
    model = YOLO(spec['weights'], task='detect')
    if model.task != 'detect':
        raise ValueError('请选择 detect 检测模型；cls 不提供目标坐标')
    model.overrides.update(device=spec['device'], imgsz=spec['imgsz'], conf=spec['conf'], nms=False)
    return model


def _prediction(model, image, spec, **identity):
    started = time.perf_counter()
    with contextlib.redirect_stdout(sys.stderr):
        result = model.predict(image, imgsz=spec['imgsz'], conf=spec['conf'], device=spec['device'],
                               rect=False, nms=False, max_det=300, verbose=False)[0]
    if result.boxes is None:
        raise ValueError('模型没有输出检测框')
    height, width = image.shape[:2]
    boxes = []
    for x1, y1, x2, y2, confidence, class_id in result.boxes.data.cpu().tolist():
        values = [x1, y1, x2, y2, confidence, class_id]
        if not all(math.isfinite(v) for v in values):
            continue
        xyxy = [max(0., min(width, x1)), max(0., min(height, y1)),
                max(0., min(width, x2)), max(0., min(height, y2))]
        if xyxy[2] <= xyxy[0] or xyxy[3] <= xyxy[1]:
            continue
        name = result.names[int(class_id)]
        boxes.append(dict(class_name=name, class_id=int(class_id), confidence=confidence,
                          xyxy=xyxy, move_id=spec['move_map'].get(name)))
    return dict(type='prediction', **identity, width=width, height=height, boxes=boxes,
                timing_ms=dict(total=(time.perf_counter() - started) * 1000, **result.speed),
                backend='Ultralytics PyTorch/ONNX', device=spec['device'], nms=False,
                move_identity_policy='Only explicit move_map entries assign a move ID; generic attack classes are not confirmed moves.')


def _stream(spec, directory):
    import cv2
    cv2.setNumThreads(1)
    with contextlib.redirect_stdout(sys.stderr):
        model = _model(spec)
        names = model.names
    _emit(dict(type='ready', classes=names, device=spec['device'], nms=False))
    count = 0
    with (directory / 'predictions.jsonl').open('w', encoding='utf-8') as output:
        for line in sys.stdin:
            request = {}
            try:
                request = json.loads(line)
                image_path = Path(request['image_path'])
                image = cv2.imread(str(image_path))
                if image is None:
                    raise ValueError(f'图片无法解码：{image_path}')
                row = _prediction(model, image, spec, request_id=request['request_id'],
                    frame_index=request['frame_index'], source_id=request['source_id'],
                    source_ms=request.get('source_ms'), image_path=str(image_path), image_sha256=_sha(image_path))
                output.write(json.dumps(row, ensure_ascii=False) + '\n')
                output.flush()
                _emit(row)
                count += 1
            except Exception as error:
                _emit(dict(type='error', error=str(error), request_id=request.get('request_id'),
                           frame_index=request.get('frame_index'), source_id=request.get('source_id')))
    return dict(predictions=str(directory / 'predictions.jsonl'), frames=count)


def _detect(spec, directory):
    import cv2
    cv2.setNumThreads(1)
    model = _model(spec)
    source = Path(spec['source'])
    output_path = directory / 'predictions.jsonl'
    count = 0
    image = cv2.imread(str(source)) if source.suffix.lower() in {'.png', '.jpg', '.jpeg', '.bmp', '.webp', '.tif', '.tiff'} else None
    capture = None
    timestamps = None
    if image is None:
        capture = cv2.VideoCapture(str(source))
        if not capture.isOpened():
            raise ValueError(f'录像无法打开：{source}')
        fps = capture.get(cv2.CAP_PROP_FPS)
        total = int(capture.get(cv2.CAP_PROP_FRAME_COUNT))
        if fps <= 0 or spec['start_frame'] >= total:
            capture.release()
            raise ValueError('录像帧率或起始帧无效')
        csv_path = Path(spec.get('timestamps_csv', source.with_name('timestamps.csv')))
        if csv_path.is_file():
            with csv_path.open(encoding='utf-8-sig', newline='') as stream:
                entries = list(csv.DictReader(stream))
            if len(entries) >= total and entries and 'monotonicSeconds' in entries[0]:
                timestamps = [float(row['monotonicSeconds']) for row in entries]
        capture.set(cv2.CAP_PROP_POS_FRAMES, spec['start_frame'])
    try:
        with output_path.open('w', encoding='utf-8') as output:
            index = 0 if capture is None else spec['start_frame']
            end = 1 if capture is None else min(spec['end_frame_exclusive'] or total, total)
            while index < end:
                if capture is not None:
                    okay, image = capture.read()
                    if not okay:
                        raise ValueError(f'录像在帧{index}解码失败')
                if (index - spec['start_frame']) % spec['stride'] == 0 or capture is None:
                    source_ms = 0 if capture is None else (timestamps[index] - timestamps[0]) * 1000 if timestamps else index / fps * 1000
                    row = _prediction(model, image, spec, frame_index=index, source_id=spec.get('source_id', str(source)), source_ms=source_ms)
                    output.write(json.dumps(row, ensure_ascii=False) + '\n')
                    output.flush()
                    count += 1
                    _emit(dict(event='progress', frames=count, frame_index=index, source_ms=source_ms))
                index += 1
    finally:
        if capture is not None:
            capture.release()
    return dict(predictions=str(output_path), frames=count, classes=model.names,
                weights=spec['weights'], backend='Ultralytics PyTorch/ONNX', device=spec['device'], nms=False)


def _train_or_export(spec, directory):
    model = _model(spec)
    iterative = spec['kind'] == 'train' and spec.get('training_mode') == 'iterative-fit'
    if iterative:
        _emit(dict(event='training_policy', metrics_scope='training-replay', independent_validation=False,
                   message='本轮内部评估回放训练画面，不是独立验证，不能代表泛化效果。'))
    if spec['kind'] == 'train':
        model.train(data=spec['dataset'], project=str(directory), name='train', exist_ok=False,
                    epochs=spec['epochs'], imgsz=spec['imgsz'], batch=spec['batch'], device=spec['device'],
                    workers=0, amp=False, seed=26, deterministic=True, nms=False,
                    patience=12, plots=False, verbose=False)
        weights = Path(model.trainer.best)
    else:
        export_dir = directory / 'export'
        export_dir.mkdir()
        weights = export_dir / Path(spec['weights']).name
        shutil.copy2(spec['weights'], weights)
    result = dict(weights=str(weights), pretrained_sha256=_sha(spec['weights']), nms=False,
                  checkpoint_selection='one2one validation (nms=False)', dataset=spec.get('dataset'))
    if iterative:
        result.update(training_mode='iterative-fit', metrics_scope='training-replay', independent_validation=False,
                      checkpoint_selection='training-replay fit (one2one, nms=False)')
    if spec['kind'] == 'train':
        result['metrics'] = {str(k): float(v) for k, v in (model.trainer.metrics or {}).items()}
    if spec.get('export_onnx', True):
        from ultralytics import YOLO
        exported_model = YOLO(str(weights), task='detect')
        exported = Path(exported_model.export(format='onnx', imgsz=spec['imgsz'], batch=1,
            opset=17, dynamic=False, simplify=False, nms=False, device='cpu'))
        result.update(onnx=str(exported), onnx_sha256=_sha(exported), classes=exported_model.names)
    return result


def run_worker(job_file):
    spec = _spec(json.loads(Path(job_file).read_text(encoding='utf-8-sig')))
    directory = Path(spec['output_dir']).resolve()
    os.environ['YOLO_AUTOINSTALL'] = 'false'
    os.environ['YOLO_CONFIG_DIR'] = str(directory / 'ultralytics-settings')
    try:
        if spec['kind'] == 'train':
            previous = Path(spec['weights']).parent.parent.parent / 'ultralytics-settings' / 'Ultralytics'
            current = directory / 'ultralytics-settings' / 'Ultralytics'
            for name in ('Arial.ttf', 'Arial.Unicode.ttf'):
                source, target = previous / name, current / name
                if source.is_file() and not target.exists():
                    current.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(source, target)
        if spec['kind'] == 'stream':
            result = _stream(spec, directory)
        elif spec['kind'] == 'detect':
            result = _detect(spec, directory)
        else:
            result = _train_or_export(spec, directory)
        result.update(ok=True, kind=spec['kind'])
        _write(directory / 'result.json', result)
        if spec['kind'] != 'stream':
            _emit(dict(event='complete', **result))
        return 0
    except Exception as error:
        result = dict(ok=False, kind=spec['kind'], error=str(error))
        _write(directory / 'result.json', result)
        traceback.print_exc(file=sys.stderr)
        if spec['kind'] == 'stream':
            _emit(dict(type='error', error=str(error)))
        else:
            _emit(dict(event='error', **result))
        return 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--job-json', type=Path, required=True)
    args = parser.parse_args()
    return run_worker(args.job_json)


if __name__ == '__main__':
    raise SystemExit(main())
