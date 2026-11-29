"""WinUI fitting loop: learn all human labels and replay the same training frames."""
from copy import deepcopy
import hashlib
import json
from pathlib import Path

from . import debug_project as data

TRAINING_MODE = 'iterative-fit'
METRICS_SCOPE = 'training-replay'
NOTICE = '本轮学习全部人工框和显式无目标帧；内部评估回放训练画面，不是独立验证，不能代表泛化效果。'


def validate_iteration_training(project):
    errors = data.validate_project(project)
    if errors:
        raise ValueError('\n'.join(errors))
    if not project['annotations']:
        raise ValueError('训练至少需要一个人工目标框；只有无目标帧不能训练检测模型。')
    return [NOTICE]


def export_iteration_dataset(project, output):
    """Keep original GT untouched; only the exported copy uses all frames for fitting."""
    validate_iteration_training(project)
    snapshot = deepcopy(project)
    original_splits = {source['id']: source['split'] for source in project['sources']}
    for source in snapshot['sources']:
        source['split'] = 'train'
    for source_id, frame in {(box['source_id'], box['frame_index']) for box in snapshot['annotations']}:
        data.review_frame(snapshot, source_id, frame)
    manifest = data.export_yolo(snapshot, output)
    output = Path(output)
    # Ultralytics still needs a val loader for final evaluation and best.pt. It is
    # deliberately a replay of training samples, without a fabricated holdout.
    yaml = ['path: ' + json.dumps(output.resolve().as_posix(), ensure_ascii=False),
            'train: images/train', 'val: images/train', 'test: images/test',
            'names: ' + json.dumps(manifest['class_names'], ensure_ascii=False)]
    Path(manifest['dataset_yaml']).write_text('\n'.join(yaml) + '\n', encoding='utf-8')
    for frame in manifest['frames']:
        frame['original_split'] = original_splits[frame['source_id']]
    manifest.update(training_mode=TRAINING_MODE, metrics_scope=METRICS_SCOPE,
        independent_validation=False, evaluation_policy=NOTICE,
        split_policy='all human boxes and explicitly reviewed negative frames used for training; replay is not independent evaluation',
        original_source_splits=original_splits,
        source_project_sha256=hashlib.sha256(json.dumps(project, sort_keys=True, ensure_ascii=False).encode()).hexdigest())
    (output / 'manifest.json').write_text(json.dumps(manifest, ensure_ascii=False, indent=2), encoding='utf-8')
    return manifest
