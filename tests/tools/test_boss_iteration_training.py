"""WinUI learns all human GT while strict historical export remains unchanged."""
from copy import deepcopy
import hashlib
import json
from pathlib import Path
import tempfile
import unittest

import cv2
import numpy as np

from tools.replay.hayabusa_editor import debug_project as data
from tools.replay.hayabusa_editor.iteration_training import export_iteration_dataset, validate_iteration_training
from tools.replay.hayabusa_editor.target_training import validate_target_training


class IterationTrainingTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.video = self.root / 'screen.avi'
        writer = cv2.VideoWriter(str(self.video), cv2.VideoWriter_fourcc(*'MJPG'), 10, (32, 24))
        self.assertTrue(writer.isOpened())
        for index in range(8):
            writer.write(np.full((24, 32, 3), index * 30, np.uint8))
        writer.release()
        self.project = data.new_project()
        for sid, split, start, end in [('t', 'train', 0, 3), ('v', 'val', 3, 6), ('x', 'test', 6, 8)]:
            data.add_video(self.project, self.video, source_id=sid, split=split, start_frame=start, end_frame_exclusive=end)

    def add(self, source, frame, name):
        if name in ('boss', 'player'):
            return data.add_annotation(self.project, source, frame, name, [1, 2, 14, 18])
        data.add_target_class(self.project, name)
        return data.add_annotation(self.project, source, frame, 'attack', [1, 2, 14, 18], class_name=name)

    def test_all_original_splits_learn_with_explicit_negatives_and_full_provenance_without_mutating_gt(self):
        self.add('t', 0, '火')
        self.add('v', 3, '仅验证段新类')
        self.add('x', 6, 'player')
        data.review_frame(self.project, 't', 1)
        data.review_frame(self.project, 'v', 4)
        data.review_frame(self.project, 'x', 7, reviewed=False)
        original = deepcopy(self.project)
        output = self.root / 'iteration'
        manifest = export_iteration_dataset(self.project, output)
        self.assertEqual(self.project, original)
        self.assertEqual(manifest['metrics_scope'], 'training-replay')
        self.assertFalse(manifest['independent_validation'])
        self.assertEqual(manifest['original_source_splits'], dict(t='train', v='val', x='test'))
        self.assertEqual(manifest['source_project_sha256'], hashlib.sha256(
            json.dumps(original, sort_keys=True, ensure_ascii=False).encode()).hexdigest())
        self.assertEqual({(row['source_id'], row['frame_index']) for row in manifest['frames']},
                         {('t', 0), ('t', 1), ('v', 3), ('v', 4), ('x', 6)})
        self.assertTrue(all(row['split'] == 'train' for row in manifest['frames']))
        self.assertEqual({row['original_split'] for row in manifest['frames']}, {'train', 'val', 'test'})
        self.assertEqual(len(list((output / 'images/train').glob('*.png'))), 5)
        self.assertEqual(len(list((output / 'images/val').glob('*.png'))), 0)
        self.assertEqual(len(list((output / 'images/test').glob('*.png'))), 0)
        self.assertEqual(sum(row['boxes'] for row in manifest['frames']), 3)
        self.assertIn('val: images/train', (output / 'dataset.yaml').read_text(encoding='utf-8'))
        self.assertEqual(json.loads((output / 'manifest.json').read_text(encoding='utf-8')), manifest)

    def test_a_boss_or_player_positive_without_an_independent_validation_source_is_valid(self):
        self.project['sources'] = [self.project['sources'][-1]]
        self.add('x', 6, 'boss')
        original = deepcopy(self.project)
        self.assertTrue(validate_iteration_training(self.project))
        manifest = export_iteration_dataset(self.project, self.root / 'boss-only')
        self.assertEqual(manifest['class_names'], ['boss'])
        self.assertEqual(len(manifest['frames']), 1)
        self.assertEqual(manifest['frames'][0]['original_split'], 'test')
        self.assertEqual(self.project, original)

    def test_only_negatives_fail_and_deleting_the_final_box_does_not_export_a_negative(self):
        data.review_frame(self.project, 'v', 4)
        with self.assertRaisesRegex(ValueError, '至少需要一个人工目标框'):
            export_iteration_dataset(self.project, self.root / 'empty')
        self.assertFalse((self.root / 'empty').exists())
        self.add('t', 0, '保留正例')
        removed = self.add('v', 3, '删除正例')
        data.remove_annotation(self.project, removed)
        manifest = export_iteration_dataset(self.project, self.root / 'after-delete')
        keys = {(row['source_id'], row['frame_index']) for row in manifest['frames']}
        self.assertEqual(keys, {('t', 0), ('v', 4)})

    def test_legacy_strict_validation_and_export_still_preserve_original_splits(self):
        self.add('t', 0, '训练类')
        self.add('v', 3, '仅验证段新类')
        self.add('x', 6, 'player')
        for source, index in [('t', 0), ('v', 3), ('x', 6)]:
            data.review_frame(self.project, source, index)
        with self.assertRaisesRegex(ValueError, '没有正例'):
            validate_target_training(self.project)
        original = deepcopy(self.project)
        strict = data.export_yolo(self.project, self.root / 'strict')
        self.assertEqual({row['split'] for row in strict['frames']}, {'train', 'val', 'test'})
        self.assertNotIn('metrics_scope', strict)
        self.assertEqual(self.project, original)
        self.assertIn('val: images/val', (self.root / 'strict/dataset.yaml').read_text(encoding='utf-8'))


if __name__ == '__main__':
    unittest.main()
