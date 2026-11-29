import csv
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import subprocess
import tempfile
import threading
import time
import unittest
from unittest.mock import Mock, patch

import cv2
import numpy as np

from tools.replay.hayabusa_editor.live_session import ControlClient, ControlService, ScreenshotRecorder


class FakeControlHandler(BaseHTTPRequestHandler):
    def log_message(self, *_args):
        pass

    def do_POST(self):
        data = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        self.server.commands.append(data)
        command = data["command"]
        if self.server.fail or (command == "screenshot" and self.server.fail_at == self.server.frame):
            payload, code = {"ok": False, "error": "mock SDK disconnected"}, 400
        else:
            if command == "start":
                self.server.state.update(state="running", mode=data["mode"], worker_pid=123)
            elif command == "pause":
                self.server.state["state"] = "paused"
            elif command == "resume":
                self.server.state["state"] = "running"
            elif command == "stop":
                self.server.state.update(state="stopped", worker_pid=None)
            result = dict(self.server.state)
            if command == "screenshot":
                time.sleep(.012)
                size = (24, 32) if self.server.resize_at == self.server.frame else (48, 64)
                image = np.full((*size, 3), (self.server.frame * 20) % 255, np.uint8)
                if self.server.colored:
                    yy, xx, cc = np.indices((*size, 3))
                    image = ((xx * 3 + yy * 7 + cc * 31 + self.server.frame * 19) % 256).astype(np.uint8)
                path = Path(data["output"])
                path.parent.mkdir(parents=True, exist_ok=True)
                if path.exists():
                    raise AssertionError("Screenshot path must never be reused")
                cv2.imwrite(str(path), image)
                self.server.frame += 1
                result = dict(path=str(path), width=size[1], height=size[0])
            payload, code = dict(id=data["id"], ok=True, result=result), 200
        raw = json.dumps(payload).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)


class LiveSessionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), FakeControlHandler)
        self.server.commands = []
        self.server.state = dict(state="idle", mode=None, worker_pid=None)
        self.server.frame = 0
        self.server.fail = False
        self.server.fail_at = None
        self.server.resize_at = None
        self.server.colored = False
        self.thread = threading.Thread(target=self.server.serve_forever, kwargs={"poll_interval": .01}, daemon=True)
        self.thread.start()
        self.client = ControlClient(f"http://127.0.0.1:{self.server.server_port}", timeout=1)
        self.recorder = ScreenshotRecorder(self.client)

    def tearDown(self):
        self.recorder.stop(timeout=3)
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=2)
        self.temp.cleanup()

    def wait_frames(self, count):
        until = time.monotonic() + 3
        while self.recorder.status()["frames"] < count:
            if self.recorder.status()["error"]:
                self.fail(self.recorder.status()["error"])
            if time.monotonic() > until:
                self.fail("Recorder did not receive expected test frames")
            time.sleep(.01)

    def test_client_uses_observe_only_and_preserves_existing_worker(self):
        self.assertEqual(self.client.status()["state"], "idle")
        self.assertEqual(self.client.start_observe()["mode"], "capture")
        self.assertEqual(self.client.pause()["state"], "paused")
        self.assertEqual(self.client.resume()["state"], "running")
        self.client.start_observe()
        starts = [c for c in self.server.commands if c["command"] == "start"]
        self.assertEqual(len(starts), 1)
        self.assertEqual(starts[0]["mode"], "capture")
        self.server.state.update(mode="observe", state="running")
        with self.assertRaisesRegex(RuntimeError, "先停止.*capture"):
            self.client.start_observe()
        self.assertEqual(self.server.state["mode"], "observe", "A legacy observe Worker must not be stopped or replaced")
        self.server.state.update(mode="hayabusa", state="running")
        with self.assertRaisesRegex(RuntimeError, "已有其他"):
            self.client.start_observe()
        self.assertEqual(len([c for c in self.server.commands if c["command"] == "start"]), 1)

    def test_only_loopback_control_endpoints_are_accepted(self):
        for endpoint in ("https://127.0.0.1:1234", "http://example.com:1234", "http://localhost:1234",
                         "http://user@127.0.0.1:1234", "http://127.0.0.1:1234/other", "http://127.0.0.1:1234?q=1"):
            with self.subTest(endpoint=endpoint), self.assertRaises(ValueError):
                ControlClient(endpoint)

    def test_screenshot_and_disconnect_are_explicit(self):
        path = self.root / "one.png"
        self.assertEqual(self.client.screenshot(path)["width"], 64)
        self.assertEqual(cv2.imread(str(path)).shape, (48, 64, 3))
        self.server.fail = True
        with self.assertRaisesRegex(RuntimeError, "SDK disconnected"):
            self.client.status()

    def test_recording_keeps_real_timestamps_and_received_frame_count(self):
        self.client.start_observe()
        output = self.root / "recording"
        self.recorder.start(output, fps=30, codec="MJPG")
        self.wait_frames(4)
        state = self.recorder.stop()
        self.assertFalse(state["running"])
        self.assertIsNone(state["error"])
        self.assertGreaterEqual(state["frames"], 4)
        self.assertEqual(state["requested_fps"], 30)
        self.assertEqual(state["codec"], "MJPG")
        self.assertFalse(state["lossless"])
        self.assertGreater(state["measured_fps"], 0)
        with Path(state["timestamps"]).open(encoding="utf-8", newline="") as stream:
            rows = list(csv.DictReader(stream))
        self.assertEqual([int(r["index"]) for r in rows], list(range(state["frames"])))
        moments = [float(r["monotonicSeconds"]) for r in rows]
        self.assertTrue(all(a < b for a, b in zip(moments, moments[1:])))
        self.assertTrue(all(float(r["requestStart"]) <= float(r["received"]) for r in rows))
        video = cv2.VideoCapture(state["video"])
        count = 0
        while True:
            ok, image = video.read()
            if not ok:
                break
            self.assertEqual(image.shape, (48, 64, 3))
            count += 1
        video.release()
        self.assertEqual(count, state["frames"])
        self.assertEqual(json.loads((output / "recording.json").read_text())["frames"], count)
        self.assertEqual(list((output / "captures").glob("*.png")), [])
        latest = self.recorder.latest_frame()
        latest["image"][:] = 255
        self.assertFalse(np.array_equal(latest["image"], self.recorder.latest_frame()["image"]))
        self.assertEqual(self.client.status()["state"], "running", "Stopping recording must not stop an attached Worker")
        self.assertFalse(any(c["command"] not in {"status", "start", "screenshot"} for c in self.server.commands))

    def test_recorder_refuses_idle_existing_directory_and_invalid_rate(self):
        with self.assertRaisesRegex(RuntimeError, "运行状态"):
            self.recorder.start(self.root / "idle")
        self.client.start_observe()
        with self.assertRaises(FileExistsError):
            self.recorder.start(self.root)
        for fps in (0, -1, float("nan"), 61):
            with self.subTest(fps=fps), self.assertRaises(ValueError):
                self.recorder.start(self.root / "bad", fps=fps)
        with self.assertRaisesRegex(ValueError, "FFV1"):
            self.recorder.start(self.root / "unsupported", codec="h264")

    def test_default_ffv1_roundtrips_each_colored_frame_losslessly(self):
        self.client.start_observe()
        self.server.colored = True
        output = self.root / "lossless"
        self.recorder.start(output, fps=30)
        self.wait_frames(4)
        state = self.recorder.stop()
        self.assertEqual(state["codec"], "FFV1")
        self.assertTrue(state["lossless"])
        self.assertIsNone(state["error"])
        with Path(state["timestamps"]).open(encoding="utf-8", newline="") as stream:
            rows = list(csv.DictReader(stream))
        video = cv2.VideoCapture(state["video"])
        decoded = []
        while True:
            ok, image = video.read()
            if not ok:
                break
            decoded.append(hashlib.sha256(image.tobytes()).hexdigest())
        video.release()
        self.assertEqual(decoded, [row["image_sha256"] for row in rows])
        self.assertEqual(len(decoded), state["frames"])
        metadata = json.loads((output / "recording.json").read_text())
        self.assertEqual(metadata["codec"], "FFV1")
        self.assertTrue(metadata["lossless"])

    def test_unavailable_encoder_fails_without_silent_fallback(self):
        self.client.start_observe()
        unavailable = Mock()
        unavailable.isOpened.return_value = False
        with patch("tools.replay.hayabusa_editor.live_session.cv2.VideoWriter", return_value=unavailable) as encode:
            self.recorder.start(self.root / "codec-unavailable", codec="FFV1")
            until = time.monotonic() + 3
            while self.recorder.status()["running"] and time.monotonic() < until:
                time.sleep(.01)
            state = self.recorder.stop()
        self.assertEqual(state["frames"], 0)
        self.assertIn("未降级", state["error"])
        self.assertEqual(encode.call_count, 1)
        self.assertEqual(encode.call_args.args[1], cv2.VideoWriter_fourcc(*"FFV1"))

    def test_resolution_change_stops_without_counting_unencoded_frame(self):
        self.client.start_observe()
        self.server.resize_at = 2
        output = self.root / "resized"
        self.recorder.start(output, fps=60)
        until = time.monotonic() + 3
        while self.recorder.status()["running"] and time.monotonic() < until:
            time.sleep(.01)
        state = self.recorder.stop()
        self.assertEqual(state["frames"], 2)
        self.assertIn("尺寸", state["error"])
        self.assertTrue((output / "recording.json").is_file())
        self.assertTrue((output / "captures" / "frame-00000002.png").is_file())

    def test_mid_record_disconnect_keeps_partial_recording_and_error(self):
        self.client.start_observe()
        self.server.fail_at = 2
        output = self.root / "disconnected"
        self.recorder.start(output, fps=60)
        until = time.monotonic() + 3
        while self.recorder.status()["running"] and time.monotonic() < until:
            time.sleep(.01)
        state = self.recorder.stop()
        self.assertEqual(state["frames"], 2)
        self.assertIn("SDK disconnected", state["error"])
        with Path(state["timestamps"]).open(encoding="utf-8", newline="") as stream:
            self.assertEqual(len(list(csv.DictReader(stream))), 2)
        video = cv2.VideoCapture(state["video"])
        self.assertEqual(int(video.get(cv2.CAP_PROP_FRAME_COUNT)), 2)
        video.release()
        self.assertEqual(json.loads((output / "recording.json").read_text())["error"], state["error"])


class OwnedServiceTests(unittest.TestCase):
    def test_launch_is_hidden_and_stop_targets_only_owned_service(self):
        service = ControlService()
        process = Mock(pid=999)
        process.poll.return_value = None
        with tempfile.TemporaryDirectory() as temp, \
                patch("tools.replay.hayabusa_editor.live_session.socket.create_connection", side_effect=OSError), \
                patch("tools.replay.hayabusa_editor.live_session.subprocess.Popen", return_value=process) as launch:
            (Path(temp) / "Worker.exe").write_bytes(b"test executable placeholder")
            result = service.start("python.exe", temp, 1, Path(temp) / "Worker.exe",
                                   endpoint="http://127.0.0.1:17863", log_path=Path(temp) / "service.log")
            self.assertTrue(result["owned"])
            command = launch.call_args.args[0]
            self.assertIn("tools.diagnostics.assistant_control", command)
            self.assertNotIn("--mode", command)
            self.assertEqual(launch.call_args.kwargs["stdin"], subprocess.DEVNULL)
            self.assertEqual(launch.call_args.kwargs["creationflags"], getattr(subprocess, "CREATE_NO_WINDOW", 0))
            with patch.object(service.client, "_command") as send:
                service.stop()
            send.assert_called_once_with("exit")
            process.wait.assert_called_once_with(timeout=12)
        untouched = ControlService()
        untouched.stop()

    def test_existing_control_port_is_not_replaced(self):
        with tempfile.TemporaryDirectory() as temp, \
                patch("tools.replay.hayabusa_editor.live_session.socket.create_connection", return_value=Mock()) as connect, \
                patch("tools.replay.hayabusa_editor.live_session.subprocess.Popen") as launch:
            (Path(temp) / "Worker.exe").write_bytes(b"test executable placeholder")
            with self.assertRaisesRegex(RuntimeError, "已有服务"):
                ControlService().start("python", temp, 1, Path(temp) / "Worker.exe", log_path=Path(temp) / "log")
            connect.return_value.close.assert_called_once()
            launch.assert_not_called()

    def test_missing_folder_or_worker_is_rejected_before_launch(self):
        with tempfile.TemporaryDirectory() as temp, \
                patch("tools.replay.hayabusa_editor.live_session.socket.create_connection") as connect, \
                patch("tools.replay.hayabusa_editor.live_session.subprocess.Popen") as launch:
            worker = Path(temp) / "Worker.exe"
            worker.write_bytes(b"test executable placeholder")
            for folder in ("", " ", str(Path(temp) / "missing")):
                with self.subTest(folder=folder), self.assertRaisesRegex(ValueError, "MuMu 安装目录"):
                    ControlService().start("python", folder, 1, worker, log_path=Path(temp) / "log")
            for missing in ("", str(Path(temp) / "missing.exe"), temp):
                with self.subTest(worker=missing), self.assertRaisesRegex(ValueError, "Worker 可执行文件"):
                    ControlService().start("python", temp, 1, missing, log_path=Path(temp) / "log")
            connect.assert_not_called()
            launch.assert_not_called()


if __name__ == "__main__":
    unittest.main()
