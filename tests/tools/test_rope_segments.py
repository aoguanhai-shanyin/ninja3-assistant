import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

import numpy as np

from ninja3_assistant.combat.hayabusa.rope_reference import Recording
from tools.datasets.rope_segments import _segments, export_segments


def frame(i, rope=386, x=380):
    return dict(t=i/10, index=i, rope=rope, players=[[.9, x-20, 316, x+20, 356]] if x else [],
                objects=[["fire", .8, 600, 310, 620, 330]])


def strip(line=False, shield=False):
    crop = np.full((130, 320, 3), 90, dtype=np.uint8)
    if line:
        crop[81, 60:230] = 15
    if shield:
        y, x = np.mgrid[:130, :320]
        radius = np.hypot(y-69, x-94)
        crop[(radius >= 12) & (radius < 14.5)] = 220
    return crop


class RopeSegmentTests(unittest.TestCase):
    def test_visible_line_and_shield_can_start_without_future_boxes(self):
        frames = [frame(1, None, None), frame(2, None, None), frame(3, None, None), frame(4)]
        crops = {str(i): strip() for i in range(1, 5)}
        crops["2"] = strip(True, True)
        parts, missing = _segments(frames, crops)
        self.assertEqual(missing, {.1: "rope"})
        self.assertEqual(parts[0][0][:7], (2, .2, -48, 378, 386, "strip", "shield"))
        self.assertTrue(np.isnan(parts[0][1][2]))
        self.assertEqual(parts[0][1][3:7], (378, 386, "held", "held"))
        # Removing a future direct detection cannot change a past observation.
        partial, _ = _segments(frames[:3], crops)
        self.assertEqual(partial[0][0], parts[0][0])
        self.assertEqual(partial[0][1][3:], parts[0][1][3:])

    def test_stale_anchors_and_gaps_cannot_bridge_segments(self):
        frames = [frame(0)] + [frame(i, x=None) for i in range(1, 23)]
        frames += [frame(23), frame(24, None), frame(25, None), frame(26, None),
                   frame(27), frame(28), frame(29, x=950), frame(30, x=950), frame(34, x=None)]
        parts, missing = _segments(frames, {str(f["index"]):strip() for f in frames})
        self.assertEqual([(s[0][0], s[-1][0]) for s in parts], [(0, 20), (23, 25), (27, 28), (29, 30)])
        self.assertEqual(missing, {2.1:"player", 2.2:"player", 2.6:"rope", 3.4:"player"})

    def test_hidden_capture_clears_both_anchors_until_new_evidence(self):
        frames = [frame(1), frame(2), frame(3), frame(4, None), frame(5, x=None), frame(6), frame(7)]
        crops = {str(f["index"]):strip() for f in frames if f["index"] != 3}
        parts, missing = _segments(frames, crops, hidden_indices={3})
        self.assertEqual([[r[0] for r in part] for part in parts], [[1, 2], [6, 7]])
        self.assertEqual(missing, {.3:"hidden", .4:"rope", .5:"player"})

    def test_press_assignment_uses_the_original_interval_and_skips_gaps(self):
        with TemporaryDirectory() as temp:
            folder = Path(temp)
            frames = [frame(1), frame(2), frame(4), frame(5)]
            presses = [dict(move="Right", movement_key=2, down_ns=t) for t in (140000000, 300000000, 420000000)]
            index = dict(worker="run/trial/worker.jsonl", worker_sha256="source", presses=presses)
            capture = dict(run="run", frames=frames, moves=[[p["down_ns"]/1e9, p["move"]] for p in presses])
            (folder/"index.json").write_text(json.dumps(index), encoding="utf8")
            (folder/"run.json").write_text(json.dumps(capture), encoding="utf8")
            np.savez(folder/"strips.npz", **{str(f["index"]):strip() for f in frames})
            path = folder/"record.npz"
            summary = export_segments(folder, path)
            self.assertEqual(summary["included_moves"], 2)
            self.assertEqual(summary["missing"], {"endpoint":1})
            rec = Recording(path)
            self.assertEqual(rec.spans, [(0, 1), (2, 3)])
            np.testing.assert_array_equal(rec.actions, [2, 0, 2, 0])
            np.testing.assert_allclose(rec.downs, [.14, np.nan, .42, np.nan])
            self.assertTrue(rec.direct.all())
            self.assertEqual(rec.frames[0], [[0., 230., -66., 20., 20.]])
            with np.load(path, allow_pickle=False) as data:
                np.testing.assert_array_equal(data["indices"], [1, 2, 4, 5])
                np.testing.assert_array_equal(data["px"], [380]*4)
            with self.assertRaises(FileExistsError):
                export_segments(folder, path)
            filtered = folder/"filtered.npz"
            summary = export_segments(folder, filtered, hidden_indices={1})
            self.assertEqual(summary["missing"], {"hidden":1, "endpoint":1})
            np.testing.assert_array_equal(Recording(filtered).times, [.4, .5])
