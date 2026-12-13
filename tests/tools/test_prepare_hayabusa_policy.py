import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

import numpy as np

from tools.datasets.prepare_hayabusa_policy import prepare


class PrepareHayabusaPolicyTests(unittest.TestCase):
    def test_training_reads_reviewed_next_bin_not_heldout_predictions(self):
        with TemporaryDirectory() as scratch:
            root = Path(scratch)
            obs, labels, dest = (
                root / "obs.jsonl",
                root / "labels.csv",
                root / "out.npz",
            )
            obs.write_text(json.dumps(["fire", 300, 400, [380, 350, 30, 60], []]))
            labels.write_text(
                "board,target_video_frame,label,prediction\nfire,302,left,right\nfire,302,left,wait\n"
            )
            self.assertEqual(prepare(obs, labels, dest)["keys"], [0, 1, 0])
            with np.load(dest, allow_pickle=False) as data:
                np.testing.assert_array_equal(data["actions"], [1])
                np.testing.assert_allclose(data["features"][0, :3], [1, -50 / 160, 0])
            labels.write_text(
                "board,target_video_frame,label\nfire,302,left\nfire,302,right\n"
            )
            with self.assertRaisesRegex(ValueError, "Conflicting"):
                prepare(obs, labels, dest)
