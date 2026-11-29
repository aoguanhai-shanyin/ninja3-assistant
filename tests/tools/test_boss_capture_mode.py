"""Generic capture reaches a real mock subprocess, never MuMu or game inputs."""
from contextlib import redirect_stdout
from io import BytesIO, StringIO
import json
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from tools.diagnostics.assistant_control import ROOT, AssistantController, main


class BossCaptureModeTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.worker = self.root / "capture_mock_worker.py"
        self.worker.write_text('''import json, sys
print(json.dumps({'event':'arguments','value':sys.argv[1:]}),flush=True)
print(json.dumps({'event':'state','value':'running'}),flush=True)
for line in sys.stdin:
    command=json.loads(line)['command']
    if command=='stop': break
    print(json.dumps({'event':'state','value':{'pause':'paused','resume':'running'}[command]}),flush=True)
print(json.dumps({'event':'finished','value':''}),flush=True)
''', encoding="utf-8")
        self.controller = AssistantController(self.root, 1, python=sys.executable, worker=self.worker)
        self.addCleanup(self.controller.stop)

    def wait_state(self, expected):
        with self.controller.lock:
            self.assertTrue(self.controller.lock.wait_for(lambda: self.controller.state == expected, timeout=5),
                            self.controller.status())

    def arguments(self):
        return next(e["value"] for e in self.controller.status()["recent_events"] if e["event"] == "arguments")

    def test_capture_is_generic_observation_and_remains_until_stopped(self):
        with patch.object(self.controller, "_prepare") as prepare:
            self.controller.command({"command": "start", "mode": "capture"})
            self.wait_state("running")
            self.assertEqual(self.arguments(), ["--mode", "observe", "--folder", str(self.root.resolve()),
                                               "--index", "1", "--assets", str(ROOT / "assets")])
            self.assertEqual(self.controller.status()["mode"], "capture")
            for flag in ("activity_enabled", "weekend_enabled", "xumi_enabled", "abyss_enabled"):
                self.assertFalse(self.controller.status()[flag])
            self.assertEqual(self.controller.status()["daily_tasks"], [])
            self.assertEqual(self.controller.pause()["state"], "paused")
            self.assertEqual(self.controller.resume()["state"], "running")
            self.assertEqual(self.controller.stop()["state"], "stopped")
            self.assertIsNotNone(self.controller.process.poll())
            self.controller.thread.join(timeout=3)
            prepare.assert_not_called()

    def test_candidate_capture_uses_workspace_assets_without_preparation_or_input_tasks(self):
        self.controller.worker = self.root / "candidate" / "Ninja3Worker.exe"
        process = SimpleNamespace(pid=123, poll=lambda: 0, wait=lambda **kwargs: 0,
                                  stdin=StringIO(), stdout=StringIO(), stderr=StringIO())
        with patch.object(self.controller, "_prepare") as prepare, \
                patch("tools.diagnostics.assistant_control.subprocess.Popen", return_value=process) as launch:
            self.controller.start("capture")
            self.wait_state("stopped")
            self.controller.thread.join(timeout=3)
        self.assertEqual(launch.call_args.args[0], [str(self.controller.worker), "--mode", "observe",
            "--folder", str(self.root.resolve()), "--index", "1", "--assets", str(ROOT / "assets")])
        prepare.assert_not_called()
        state = self.controller.status()
        self.assertEqual(state["daily_tasks"], [])
        self.assertFalse(any(state[name] for name in
            ("activity_enabled", "weekend_enabled", "xumi_enabled", "abyss_enabled")))

    def test_existing_observe_mode_keeps_hayabusa_observe_only_arguments(self):
        with patch.object(self.controller, "_prepare"):
            self.controller.start("observe")
            self.wait_state("running")
            self.assertEqual(self.arguments(), ["--mode", "hayabusa", "--folder", str(self.root.resolve()),
                                               "--index", "1", "--observe-only"])
            self.controller.stop()
            self.controller.thread.join(timeout=3)

    def test_capture_rejects_business_tasks_before_starting_any_process(self):
        invalid = [dict(activity_enabled=True), dict(weekend_enabled=True), dict(xumi_enabled=True),
                   dict(abyss_enabled=True), dict(daily_tasks=["rank"]), dict(bounty_grade="A"),
                   dict(bounty_squad=1), dict(pet_feed_reward="exp"), dict(bounty_passive_invite=False)]
        with patch.object(self.controller, "_prepare") as prepare, \
                patch("tools.diagnostics.assistant_control.subprocess.Popen") as launch:
            for values in invalid:
                with self.subTest(values=values), self.assertRaises(ValueError):
                    self.controller.start("capture", **values)
            prepare.assert_not_called()
            launch.assert_not_called()

    def test_cli_accepts_capture_without_enabling_business_tasks(self):
        with patch.object(sys, "argv", ["assistant_control.py", "--command", "start", "--mode", "capture"]), \
                patch("tools.diagnostics.assistant_control.urlopen", return_value=BytesIO(b'{"ok":true}')) as request, \
                redirect_stdout(StringIO()):
            self.assertEqual(main(), 0)
        self.assertEqual(json.loads(request.call_args.args[0].data),
                         dict(command="start", mode="capture", activity_enabled=False, activity_mode="daily"))

    def test_cli_capture_rejects_business_flags_without_sending_requests(self):
        for extra in (["--daily-tasks", "rank"], ["--abyss-enabled"], ["--activity-enabled"],
                      ["--weekend-enabled"], ["--xumi-enabled"], ["--bounty-squad", "1"]):
            with self.subTest(extra=extra), \
                    patch.object(sys, "argv", ["assistant_control.py", "--command", "start", "--mode", "capture", *extra]), \
                    patch("tools.diagnostics.assistant_control.urlopen") as request, \
                    patch("sys.stderr", StringIO()), self.assertRaises(SystemExit) as error:
                main()
            self.assertEqual(error.exception.code, 2)
            request.assert_not_called()


if __name__ == "__main__":
    unittest.main()
