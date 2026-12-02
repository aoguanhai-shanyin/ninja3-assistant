"""Explicit profile control uses local JSON and a real mock Worker process."""
from contextlib import redirect_stdout
from io import BytesIO, StringIO
import json
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from tests.tools import test_boss_capture_mode as capture_fixture
from tests.tools import test_boss_live_session as live_fixture
from tools.diagnostics.assistant_control import ROOT, main
from tools.replay.hayabusa_editor.live_session import ensure_no_other_worker


class BossProfileControlTests(unittest.TestCase):
    wait_state = capture_fixture.BossCaptureModeTests.wait_state
    arguments = capture_fixture.BossCaptureModeTests.arguments

    def setUp(self):
        capture_fixture.BossCaptureModeTests.setUp(self)
        self.profile = self.root / "corrected profile.json"
        self.profile.write_text('{"schema":"boss-dodge-profile-v1"}', encoding="utf-8")

    def test_explicit_profile_reaches_mock_worker_without_preparing_or_enabling_other_tasks(self):
        for observe_only in (False, True):
            with self.subTest(observe_only=observe_only), patch.object(self.controller, "_prepare") as prepare:
                self.controller.command(dict(command="start", mode="boss-profile",
                    boss_profile=str(self.profile), observe_only=observe_only, boss_strategy_version="verified-dll"))
                self.wait_state("running")
                expected = ["--mode", "boss-profile", "--folder", str(self.root.resolve()), "--index", "1",
                            "--boss-profile", str(self.profile.resolve()), "--assets", str(ROOT / "assets"),
                            "--boss-strategy-version", "verified-dll"]
                if observe_only:
                    expected.append("--observe-only")
                self.assertEqual(self.arguments(), expected)
                state = self.controller.status()
                self.assertEqual((state["mode"], state["boss_profile"], state["observe_only"]),
                                 ("boss-profile", str(self.profile.resolve()), observe_only))
                for flag in ("activity_enabled", "weekend_enabled", "xumi_enabled", "abyss_enabled"):
                    self.assertFalse(state[flag])
                self.assertEqual(state["daily_tasks"], [])
                self.assertEqual(self.controller.pause()["state"], "paused")
                self.assertEqual(self.controller.resume()["state"], "running")
                self.controller.stop()
                self.controller.thread.join(timeout=3)
                self.assertIsNotNone(self.controller.process.poll())
                prepare.assert_not_called()

    def test_active_profile_is_not_replaced_and_next_capture_clears_profile_options(self):
        with patch.object(self.controller, "_prepare") as prepare:
            self.controller.start("boss-profile", boss_profile=str(self.profile), observe_only=True)
            self.wait_state("running")
            pid = self.controller.status()["worker_pid"]
            with self.assertRaisesRegex(RuntimeError, "already active"):
                self.controller.start("boss-profile", boss_profile=str(self.profile))
            self.assertEqual(self.controller.status()["worker_pid"], pid)
            self.controller.stop()
            self.controller.thread.join(timeout=3)
            self.controller.start("capture")
            self.wait_state("running")
            self.assertEqual(self.arguments(), ["--mode", "observe", "--folder", str(self.root.resolve()), "--index", "1",
                                                "--assets", str(ROOT / "assets")])
            self.assertIsNone(self.controller.status()["boss_profile"])
            self.assertFalse(self.controller.status()["observe_only"])
            self.controller.stop()
            self.controller.thread.join(timeout=3)
            prepare.assert_not_called()

    def test_invalid_profile_and_mode_combinations_never_prepare_or_spawn(self):
        invalid = [dict(mode="boss-profile"), dict(mode="boss-profile", boss_profile=str(self.root)),
                   dict(mode="boss-profile", boss_profile=str(self.root / "missing.json")),
                   dict(mode="boss-profile", boss_profile=str(self.profile), observe_only="false"),
                   dict(mode="capture", boss_profile=str(self.profile)), dict(mode="observe", observe_only=True)]
        for option in (dict(activity_enabled=True), dict(weekend_enabled=True), dict(xumi_enabled=True),
                       dict(abyss_enabled=True), dict(daily_tasks=["rank"]), dict(bounty_squad=1),
                       dict(bounty_grade="A"), dict(pet_feed_reward="exp"), dict(bounty_passive_invite=False)):
            invalid.append(dict(mode="boss-profile", boss_profile=str(self.profile), **option))
        with patch.object(self.controller, "_prepare") as prepare, \
                patch("tools.diagnostics.assistant_control.subprocess.Popen") as spawn:
            for options in invalid:
                with self.subTest(options=options), self.assertRaises(ValueError):
                    self.controller.start(**options)
            prepare.assert_not_called()
            spawn.assert_not_called()
        self.assertEqual(self.controller.status()["state"], "idle")

    def test_cli_serializes_only_explicit_profile_and_observation_options(self):
        for observe in ([], ["--observe-only"]):
            with self.subTest(observe=observe), \
                    patch.object(sys, "argv", ["assistant_control.py", "--command", "start", "--mode", "boss-profile",
                                               "--boss-profile", str(self.profile), *observe]), \
                    patch("tools.diagnostics.assistant_control.urlopen", return_value=BytesIO(b'{"ok":true}')) as request, \
                    redirect_stdout(StringIO()):
                self.assertEqual(main(), 0)
            self.assertEqual(json.loads(request.call_args.args[0].data), dict(command="start", mode="boss-profile",
                activity_enabled=False, activity_mode="daily", boss_profile=str(self.profile), observe_only=bool(observe)))

    def test_cli_invalid_combinations_do_not_send_requests(self):
        start = ["--command", "start", "--mode", "boss-profile", "--boss-profile", str(self.profile)]
        invalid = [["--command", "start", "--mode", "boss-profile"],
                   ["--command", "status", "--boss-profile", str(self.profile)],
                   ["--command", "start", "--mode", "capture", "--boss-profile", str(self.profile)],
                   ["--command", "start", "--mode", "observe", "--observe-only"],
                   ["--command", "status", "--observe-only"]]
        invalid.extend([*start, *extra] for extra in (["--daily-tasks", "rank"], ["--abyss-enabled"],
            ["--activity-enabled"], ["--weekend-enabled"], ["--xumi-enabled"], ["--bounty-squad", "1"],
            ["--bounty-grade", "A"], ["--no-bounty-passive-invite"]))
        for arguments in invalid:
            with self.subTest(arguments=arguments), patch.object(sys, "argv", ["assistant_control.py", *arguments]), \
                    patch("tools.diagnostics.assistant_control.urlopen") as request, \
                    patch("sys.stderr", StringIO()), self.assertRaises(SystemExit) as error:
                main()
            self.assertEqual(error.exception.code, 2)
            request.assert_not_called()


class BossProfileClientTests(unittest.TestCase):
    tearDown = live_fixture.LiveSessionTests.tearDown

    def setUp(self):
        live_fixture.LiveSessionTests.setUp(self)
        self.profile = self.root / "corrected profile.json"
        self.profile.write_text('{"schema":"boss-dodge-profile-v1"}', encoding="utf-8")

    def test_local_request_contains_absolute_profile_and_explicit_observe_only(self):
        # A path containing .. exercises normalization without changing process cwd.
        unnormalized = self.profile.parent / "unused" / ".." / self.profile.name
        for observe_only in (False, True):
            with self.subTest(observe_only=observe_only):
                self.server.state.update(state="stopped", mode=None, boss_strategy_version=None)
                self.assertEqual(self.client.start_profile(unnormalized, observe_only, "verified-dll")["mode"], "boss-profile")
                request = self.server.commands[-1]
                self.assertEqual({key: value for key, value in request.items() if key != "id"},
                    dict(command="start", mode="boss-profile", boss_profile=str(self.profile.resolve()),
                         observe_only=observe_only, boss_strategy_version="verified-dll"))

    def test_control_service_without_version_support_rejected_before_start(self):
        with self.assertRaisesRegex(RuntimeError, "策略版本"):
            self.client.start_profile(self.profile, strategy_version="verified-dll")
        self.assertEqual([request["command"] for request in self.server.commands], ["status"])

    def test_active_workers_are_never_stopped_or_replaced(self):
        for state in ("starting", "running", "paused", "stopping"):
            for mode in ("capture", "run", "boss-profile"):
                with self.subTest(state=state, mode=mode):
                    self.server.commands.clear()
                    self.server.state.update(state=state, mode=mode)
                    with self.assertRaisesRegex(RuntimeError, "已有 Worker"):
                        self.client.start_profile(self.profile)
                    self.assertEqual([request["command"] for request in self.server.commands], ["status"])
                    self.assertEqual((self.server.state["state"], self.server.state["mode"]), (state, mode))

    def test_missing_profile_and_invalid_observation_flag_fail_before_requests(self):
        for profile, observe in ((self.root, False), (self.root / "missing.json", False), (self.profile, "false")):
            with self.subTest(profile=profile, observe=observe), self.assertRaises(ValueError):
                self.client.start_profile(profile, observe)
        self.assertEqual(self.server.commands, [])


class BossProfilePreflightTests(unittest.TestCase):
    def test_empty_process_list_and_other_instances_are_allowed_by_read_only_query(self):
        payloads = ["", "[]", '\ufeff{"ProcessId":21,"CommandLine":"Worker --index \\\"2\\\""}',
                    json.dumps([dict(ProcessId=20, CommandLine="Worker --index 10"),
                                dict(ProcessId=21, CommandLine="Worker --index 20")])]
        for stdout in payloads:
            with self.subTest(stdout=stdout), patch("tools.replay.hayabusa_editor.live_session.os.name", "nt"), \
                    patch("tools.replay.hayabusa_editor.live_session.subprocess.run",
                          return_value=SimpleNamespace(returncode=0, stdout=stdout)) as query:
                self.assertIsNone(ensure_no_other_worker(1))
            command = query.call_args.args[0]
            self.assertEqual(command[:3], ["powershell.exe", "-NoProfile", "-NonInteractive"])
            self.assertIn("Get-CimInstance Win32_Process", command[-1])
            self.assertNotIn("Stop-Process", command[-1])
            self.assertNotIn("Start-Process", command[-1])

    def test_same_instance_or_unidentifiable_existing_worker_is_rejected(self):
        for command in ("Worker --index 1", 'Worker --index "1"', None, "Worker --mode hayabusa"):
            with self.subTest(command=command), patch("tools.replay.hayabusa_editor.live_session.os.name", "nt"), \
                    patch("tools.replay.hayabusa_editor.live_session.subprocess.run", return_value=SimpleNamespace(
                        returncode=0, stdout=json.dumps(dict(ProcessId=123, CommandLine=command)))), \
                    self.assertRaisesRegex(RuntimeError, "原控制端停止"):
                ensure_no_other_worker(1)

    def test_failed_process_query_and_invalid_index_do_not_start_any_process(self):
        with patch("tools.replay.hayabusa_editor.live_session.os.name", "nt"), \
                patch("tools.replay.hayabusa_editor.live_session.subprocess.run",
                      return_value=SimpleNamespace(returncode=1, stdout="")) as query, \
                patch("tools.replay.hayabusa_editor.live_session.subprocess.Popen") as launch:
            with self.assertRaisesRegex(RuntimeError, "无法核对"):
                ensure_no_other_worker(1)
            query.assert_called_once()
            query.reset_mock()
            for index in (-1, True, "1", None):
                with self.subTest(index=index), self.assertRaises(ValueError):
                    ensure_no_other_worker(index)
            query.assert_not_called()
            launch.assert_not_called()


if __name__ == "__main__":
    unittest.main()
