import contextlib
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from tools.models import fit_hayabusa_motion


class MotionSplitTests(unittest.TestCase):
    def test_nested_rounds_with_the_same_basename_stay_in_their_split(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            result = root / "motion.json"
            args = ["fit", "--evidence", temp, "--train", "collect/round-001", "--holdout",
                    "eval/round-001", "--output", str(result)]
            def sample(folder):
                target = 10. if folder.parent.name == "collect" else 55.
                yield True, 0., 0., target, [1.]
            with patch("sys.argv", args), patch.object(fit_hayabusa_motion, "samples", sample), contextlib.redirect_stdout(io.StringIO()):
                fit_hayabusa_motion.main()
            report = json.loads(result.read_text(encoding="utf8"))
            self.assertEqual(report["evaluation"]["holdout"]["n"], 1)
            self.assertEqual(report["evaluation"]["eval/round-001"]["carry"]["mean_absolute_px"], 55.)
