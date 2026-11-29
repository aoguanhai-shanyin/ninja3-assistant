"""Video replay cursor and cache correctness without a UI or model process."""
from pathlib import Path
import tempfile
import unittest
from unittest.mock import DEFAULT, MagicMock

import cv2
import numpy as np

from tools.replay.hayabusa_editor.editor import Source


class ReplaySourceTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        path = Path(temporary.name) / 'screen.avi'
        writer = cv2.VideoWriter(str(path), cv2.VideoWriter_fourcc(*'MJPG'), 10, (32, 24))
        self.assertTrue(writer.isOpened())
        for index in range(8):
            image = np.full((24, 32, 3), index * 25, np.uint8)
            image[:, index:index + 4] = [20, 200, 50]
            writer.write(image)
        writer.release()
        capture = cv2.VideoCapture(str(path))
        self.expected = []
        for _index in range(8):
            okay, image = capture.read()
            self.assertTrue(okay)
            self.expected.append(cv2.cvtColor(image, cv2.COLOR_BGR2RGB))
        capture.release()
        self.source = Source(dict(kind='video', path=str(path)))
        self.addCleanup(self.source.close)
        self.capture = MagicMock(wraps=self.source.cap)
        self.source.cap = self.capture

    def assert_frame(self, index):
        image = self.source.frame(index)
        np.testing.assert_array_equal(np.asarray(image), self.expected[index])
        return image

    def test_sequential_reads_repeated_frame_cache_and_seeks_preserve_exact_pixels(self):
        for index in (0, 1, 2, 2, 5, 6, 3, 4):
            self.assert_frame(index)
        self.assertEqual([call.args[1] for call in self.capture.set.call_args_list], [5, 3])
        self.assertEqual(self.capture.read.call_count, 7)
        image = self.assert_frame(4)
        image.putpixel((0, 0), (255, 0, 255))
        self.assert_frame(4)
        self.assertEqual(self.capture.read.call_count, 7)

    def test_read_failure_clears_cursor_and_cache_before_next_seek(self):
        self.assert_frame(0)
        self.capture.read.side_effect = [(False, None), DEFAULT]
        with self.assertRaisesRegex(ValueError, '无法解码'):
            self.source.frame(5)
        self.assertIsNone(self.source._next_video_frame)
        self.assertIsNone(self.source._cached_video_frame)
        self.assert_frame(6)
        self.assertEqual([call.args[1] for call in self.capture.set.call_args_list], [5, 6])

    def test_seek_failure_does_not_reuse_a_stale_cursor(self):
        self.assert_frame(0)
        self.capture.set.side_effect = [False, DEFAULT]
        with self.assertRaisesRegex(ValueError, '无法定位'):
            self.source.frame(5)
        self.assertIsNone(self.source._next_video_frame)
        self.assert_frame(1)
        self.assertEqual([call.args[1] for call in self.capture.set.call_args_list], [5, 1])


if __name__ == '__main__':
    unittest.main()
