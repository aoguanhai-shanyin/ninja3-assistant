from copy import deepcopy
import math
from pathlib import Path
import tempfile
import unittest

from tools.replay.hayabusa_editor import debug_project
from tools.replay.hayabusa_editor.motion_calibration import fit_parameters
from tools.replay.hayabusa_editor.motion_preview import default_parameters, simulate


def plan(**parameters):
    values = default_parameters(1280, 720, rope_y=400)
    values.update(parameters)
    return dict(move_id="jump", anchor_frame=2, origin=dict(x=300, y=366), parameters=values)


def command(action="Jump", hold=25):
    return [dict(offset_ms=120, action=action, hold_ms=hold)]


class MotionCalibrationTests(unittest.TestCase):
    def test_recovers_jump_parameters_and_improves_held_out_frame_without_mutation(self):
        original = plan()
        truth = plan(jump_speed=820, gravity=1900)
        steps = command()
        samples = simulate(truth, steps, [180, 240, 330, 440, 590], 1280, 720)
        snapshot = deepcopy((original, steps, samples))
        result = fit_parameters(original, steps, samples, 1280, 720)
        self.assertEqual((original, steps, samples), snapshot)
        for name in ("jump_speed", "gravity"):
            self.assertAlmostEqual(result["parameters"][name], truth["parameters"][name], places=4)
        self.assertEqual(result["observations"], 5)
        self.assertGreater(result["rmse_before"], 10)
        self.assertLess(result["rmse_after"], .00001)
        for name, value in original["parameters"].items():
            if name not in ("jump_speed", "gravity"):
                self.assertEqual(result["parameters"][name], value)
        fitted = dict(original, parameters=result["parameters"])
        self.assertAlmostEqual(simulate(fitted, steps, [370], 1280, 720)[0]["y"],
                               simulate(truth, steps, [370], 1280, 720)[0]["y"], places=5)

    def test_single_parameters_preserve_every_other_parameter(self):
        for name, value in (("jump_speed", 810), ("gravity", 1800), ("flip_ms", 300)):
            with self.subTest(name=name):
                original = plan()
                truth = plan(**{name: value})
                steps = command("FlipDown" if name == "flip_ms" else "Jump")
                samples = simulate(truth, steps, [220, 260, 320, 400, 550], 1280, 720)
                result = fit_parameters(original, steps, samples, 1280, 720, (name,))
                self.assertAlmostEqual(result["parameters"][name], value, places=4)
                self.assertLess(result["rmse_after"], .00001)
                for other, before in original["parameters"].items():
                    if other != name:
                        self.assertEqual(result["parameters"][other], before)

    def test_hold_does_not_calibrate_flight_duration_and_samples_can_be_unsorted(self):
        original, truth = plan(), plan(jump_speed=800, gravity=1800)
        samples = simulate(truth, command(), [220, 310, 420, 550], 1280, 720)
        short = fit_parameters(original, command(hold=5), samples, 1280, 720)
        long = fit_parameters(original, command(hold=1900), list(reversed(samples)), 1280, 720)
        self.assertEqual(short, long)

    def test_rejects_unidentifiable_flat_and_rank_deficient_samples(self):
        original = plan()
        scenarios = [
            (command("Wait"), [200, 300, 400], ("jump_speed",)),
            (command(), [0, 30, 60], ("jump_speed", "gravity")),
            (command(), [2000, 2200, 2400], ("jump_speed", "gravity")),
            (command(), [0, 240, 2000], ("jump_speed", "gravity")),
            (command("Jump"), [220, 300, 400], ("flip_ms",)),
        ]
        for steps, times, names in scenarios:
            with self.subTest(times=times, names=names):
                samples = simulate(original, steps, times, 1280, 720)
                with self.assertRaisesRegex(ValueError, "无法区分"):
                    fit_parameters(original, steps, samples, 1280, 720, names)

    def test_rejects_unchanged_fit_and_keeps_input(self):
        original, steps = plan(), command()
        samples = simulate(original, steps, [230, 350, 500], 1280, 720)
        snapshot = deepcopy(original)
        with self.assertRaisesRegex(ValueError, "未降低"):
            fit_parameters(original, steps, samples, 1280, 720)
        self.assertEqual(original, snapshot)

    def test_rmse_includes_observed_horizontal_error(self):
        samples = simulate(plan(jump_speed=800), command(), [230, 350, 500], 1280, 720)
        for sample in samples:
            sample["x"] += 3
        result = fit_parameters(plan(), command(), samples, 1280, 720, ("jump_speed",))
        self.assertAlmostEqual(result["rmse_after"], 3, places=5)

    def test_invalid_observations_and_parameter_choices(self):
        samples = simulate(plan(jump_speed=800), command(), [230, 350, 500], 1280, 720)
        for changes in ({"ms": -1}, {"ms": True}, {"x": math.nan}, {"y": 721}, {"x": -1}):
            with self.subTest(changes=changes):
                bad = deepcopy(samples)
                bad[0].update(changes)
                with self.assertRaises(ValueError):
                    fit_parameters(plan(), command(), bad, 1280, 720)
        for bad in ([], samples[:2], [samples[0], samples[0], samples[1]], [None] * 3):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                fit_parameters(plan(), command(), bad, 1280, 720)
        for names in ((), ("reaction_ms",), ("gravity", "flip_ms"), ("gravity", "gravity"), ([],), None):
            with self.subTest(names=names), self.assertRaises(ValueError):
                fit_parameters(plan(), command(), samples, 1280, 720, names)
        missing_origin = plan()
        missing_origin["origin"] = None
        with self.assertRaisesRegex(ValueError, "初始角色"):
            fit_parameters(missing_origin, command(), samples, 1280, 720)

    def _project(self):
        doc = debug_project.new_project()
        boss = debug_project.add_boss(doc, "Boss", "boss")
        debug_project.add_move(doc, boss, "Jump", "jump", "jump_start")
        doc["sources"].append(dict(id="video", path="C:/not-required-for-validation.avi", group_id="episode",
                                  split="train", width=1280, height=720, fps=10., frame_count=30,
                                  start_frame=1, end_frame_exclusive=20, motion_plan=plan()))
        return doc

    def test_project_observations_are_optional_and_roundtrip(self):
        doc = self._project()
        self.assertEqual(debug_project.validate_project(doc), [])
        observations = [dict(frame_index=2, x=300, y=366), dict(frame_index=5, x=300.5, y=240.25)]
        doc["sources"][0]["motion_plan"]["observations"] = observations
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "project.json"
            debug_project.save_project(path, doc)
            self.assertEqual(debug_project.load_project(path), doc)

    def test_project_rejects_invalid_observations(self):
        cases = (None, {}, [None], [dict(frame_index=1, x=300, y=300)],
                 [dict(frame_index=20, x=300, y=300)], [dict(frame_index=True, x=300, y=300)],
                 [dict(frame_index=3, x=1281, y=300)], [dict(frame_index=3, x=300, y=math.inf)],
                 [dict(frame_index=3, x=300, y=True)],
                 [dict(frame_index=3, x=300, y=300), dict(frame_index=3, x=300, y=301)])
        for observations in cases:
            with self.subTest(observations=observations):
                doc = self._project()
                doc["sources"][0]["motion_plan"]["observations"] = observations
                self.assertTrue(debug_project.validate_project(doc))


if __name__ == "__main__":
    unittest.main()
