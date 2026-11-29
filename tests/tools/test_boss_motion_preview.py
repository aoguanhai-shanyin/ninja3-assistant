from copy import deepcopy
import math
from pathlib import Path
import tempfile
import unittest

from tools.replay.hayabusa_editor import debug_project
from tools.replay.hayabusa_editor.motion_preview import default_parameters, simulate, validate_plan


def step(at, action, hold=25):
    return dict(offset_ms=at, action=action, hold_ms=hold)


def plan(x=300, y=366):
    parameters = default_parameters(1280, 720, rope_y=400)
    parameters["reaction_ms"] = 0
    return dict(move_id="s4", anchor_frame=10, origin=dict(x=x, y=y), parameters=parameters)


class MotionPreviewTests(unittest.TestCase):
    def test_defaults_scale_pixels_but_not_time(self):
        full, half = default_parameters(1280, 720), default_parameters(640, 360)
        for key in ("rope_y", "jump_speed", "gravity", "drop_speed"):
            self.assertEqual(full[key] / 2, half[key])
        self.assertEqual((half["flip_ms"], half["reaction_ms"]), (180, 60))

    def test_jump_is_a_parabola_and_hold_is_not_flight_duration(self):
        p = plan()
        times = [0, 100, 200, 500, 1000]
        rows = simulate(p, [step(0, "Jump", 5)], times, 1280, 720)
        self.assertEqual(rows[0], dict(ms=0., x=300., y=366.))
        self.assertAlmostEqual(rows[2]["y"], 366 - 650 * .2 + .5 * 1400 * .2 ** 2)
        self.assertEqual(rows[-1]["y"], 366)
        self.assertEqual(rows, simulate(p, [step(0, "Jump", 1900)], times, 1280, 720))

    def test_irregular_sampling_matches_dense_samples_and_exact_command_time(self):
        p = plan()
        p["parameters"]["horizontal_speed"] = 45
        commands = [step(13, "Jump"), step(247, "FlipDown"), step(311, "Wait"), step(569, "FlipUp")]
        query = [0, 13, 37, 246, 247, 312, 428, 568, 569, 601, 800, 1300]
        dense_times = sorted(set(range(0, 1301)) | set(query))
        dense = {r["ms"]: r for r in simulate(p, commands, dense_times, 1280, 720)}
        for sparse in simulate(p, commands, query, 1280, 720):
            self.assertAlmostEqual(sparse["x"], dense[sparse["ms"]]["x"], places=7)
            self.assertAlmostEqual(sparse["y"], dense[sparse["ms"]]["y"], places=7)
        jump = next(r for r in simulate(p, commands, query, 1280, 720) if r["ms"] == 13)
        self.assertEqual(jump["y"], 366)

    def test_actions_continue_from_current_state_and_flip_can_be_interrupted(self):
        p = plan()
        before = simulate(p, [step(0, "Jump")], [100], 1280, 720)[0]
        commands = [step(0, "Jump"), step(100, "FlipDown"), step(150, "FlipUp")]
        rows = simulate(p, commands, [100, 150, 180, 330, 600], 1280, 720)
        self.assertAlmostEqual(rows[0]["y"], before["y"])
        expected_mid = before["y"] + (434 - before["y"]) * 50 / 180
        self.assertAlmostEqual(rows[1]["y"], expected_mid)
        self.assertEqual(rows[-1]["y"], 366)

    def test_gravity_lands_and_drop_moves_for_more_than_one_frame(self):
        falling = simulate(plan(y=200), [], [0, 100, 300, 1000, 2000], 1280, 720)
        self.assertGreater(falling[1]["y"], falling[0]["y"])
        self.assertEqual(falling[-1]["y"], 366)
        dropped = simulate(plan(y=200), [step(0, "Drop")], [0, 50, 100, 200, 500], 1280, 720)
        self.assertEqual([r["y"] for r in dropped], [200, 260, 320, 366, 366])

    def test_wait_weapon_ninjutsu_do_not_stop_existing_motion(self):
        p = plan()
        times = [0, 30, 60, 100, 150, 300, 600]
        reference = simulate(p, [step(0, "Jump")], times, 1280, 720)
        actual = simulate(p, [step(0, "Jump"), step(30, "Wait"), step(60, "Weapon"), step(150, "Ninjutsu")], times, 1280, 720)
        self.assertEqual(actual, reference)

    def test_dynamic_flash_does_not_invent_a_fixed_trajectory(self):
        p = plan()
        times = [0, 50, 100, 200, 1000]
        actual = simulate(p, [step(0, "Jump"), step(100, "DodgeFlash")], times, 1280, 720)
        self.assertEqual(actual, simulate(p, [step(0, "Jump")], [0, 50], 1280, 720))
        self.assertEqual(simulate(p, [step(0, "DodgeFlash")], times, 1280, 720), [])

    def test_roll_is_continuous_heuristic_and_repeated_roll_returns_to_baseline(self):
        p = plan(y=434)
        times = [0, 60, 120, 200, 300, 500]
        rows = simulate(p, [step(0, "Roll")], times, 1280, 720)
        self.assertEqual(rows[0]["y"], 434)
        self.assertEqual(rows[2]["y"], 469)
        self.assertEqual(rows[-1]["y"], 434)
        repeated = simulate(p, [step(0, "Roll"), step(60, "Roll")], [0, 60, 180, 360, 500], 1280, 720)
        self.assertEqual(repeated[1]["y"], rows[1]["y"])
        self.assertEqual(repeated[-1]["y"], 434)

    def test_reaction_delay_and_simultaneous_other_controls(self):
        p = plan()
        p["parameters"]["reaction_ms"] = 60
        rows = simulate(p, [step(0, "Weapon"), step(0, "Jump")], [0, 59, 60, 100], 1280, 720)
        self.assertEqual([r["y"] for r in rows[:3]], [366, 366, 366])
        self.assertLess(rows[-1]["y"], 366)

    def test_zero_length_preview_and_missing_origin_do_not_invent_position(self):
        p = plan()
        self.assertEqual(simulate(p, [], [0], 1280, 720), [dict(ms=0., x=300., y=366.)])
        p["origin"] = None
        self.assertEqual(simulate(p, [], [0, 100, 1000], 1280, 720), [])
        del p["origin"]
        with self.assertRaises(ValueError):
            simulate(p, [], [0], 1280, 720)

    def test_invalid_parameters_and_samples(self):
        for key, value in [("gravity", 0), ("flip_ms", -1), ("initial_vy", math.nan), ("reaction_ms", -1), ("rope_y", 721)]:
            with self.subTest(key=key):
                p = plan()
                p["parameters"][key] = value
                with self.assertRaises(ValueError):
                    simulate(p, [], [0, 100], 1280, 720)
        for times in ([0, 0], [20, 10], [-1], [0, math.inf], [False]):
            with self.subTest(times=times), self.assertRaises(ValueError):
                simulate(plan(), [], times, 1280, 720)

    def test_plan_reference_and_anchor_validation(self):
        source = dict(width=1280, height=720, start_frame=10, end_frame_exclusive=20)
        moves = [dict(id="s4")]
        self.assertEqual(validate_plan(plan(), source, moves), [])
        p = plan()
        p["origin"] = None
        self.assertEqual(validate_plan(p, source, moves), [])
        for update in [dict(move_id="missing"), dict(anchor_frame=20), dict(anchor_frame=True), dict(origin=dict(x=-1, y=5))]:
            with self.subTest(update=update):
                self.assertTrue(validate_plan(dict(p, **update), source, moves))

    def test_project_roundtrip_and_old_project_without_motion_plan(self):
        doc = debug_project.new_project("Motion fixture")
        boss = debug_project.add_boss(doc, "Boss", "boss")
        move = debug_project.add_move(doc, boss, "Move", "s4", "s4_start")
        doc["moves"][0]["steps"] = [step(0, "Jump"), step(200, "FlipDown")]
        source = dict(id="source", path="C:/fixture-not-required-for-load.avi", group_id="episode", split="train",
                      width=1280, height=720, fps=10., frame_count=30, start_frame=10, end_frame_exclusive=20)
        doc["sources"].append(source)
        with tempfile.TemporaryDirectory() as directory:
            destination = Path(directory) / "project.json"
            debug_project.save_project(destination, doc)
            self.assertNotIn("motion_plan", debug_project.load_project(destination)["sources"][0])
            source["motion_plan"] = dict(plan(), move_id=move, anchor_basis="manual", extra_metadata="allowed")
            snapshot = deepcopy(doc)
            debug_project.save_project(destination, doc)
            self.assertEqual(debug_project.load_project(destination), snapshot)
            source["motion_plan"]["anchor_frame"] = 9
            with self.assertRaisesRegex(ValueError, "起手锚点"):
                debug_project.save_project(destination, doc)
            self.assertEqual(debug_project.load_project(destination), snapshot)


if __name__ == "__main__":
    unittest.main()
