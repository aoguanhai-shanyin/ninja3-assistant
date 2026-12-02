"""Observe and sample the existing local Worker; never submit game input.

The control API returns SDK screenshots, not a native frame stream. The AVI is a
CFR preview of received samples; timestamps.csv is authoritative for replay time.
"""
import csv
import hashlib
import json
import math
import os
from pathlib import Path
import re
import socket
import subprocess
import sys
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit
from urllib.request import ProxyHandler, Request, build_opener

import cv2


REPO = Path(__file__).resolve().parents[3]
_ACTIVE = {"starting", "running", "paused", "stopping"}


def verify_profile(profile, worker):
    result = subprocess.run([str(worker), '--mode', 'verify-boss-profile', '--boss-profile', str(profile)],
        capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=120,
        creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    if result.returncode:
        raise ValueError((result.stderr or result.stdout)[-3000:])
    for line in result.stdout.splitlines():
        if line.startswith('{'):
            event = json.loads(line)
            value = event.get('value')
            if event.get('event') == 'verification' and isinstance(value, dict) and value.get('passed') is True:
                version = value.get('strategyVersion')
                if isinstance(version, str) and version:
                    return result.stdout, version
    raise ValueError('Worker 没有返回带策略版本的规则校验成功回执。')


def ensure_no_other_worker(index):
    """Read-only preflight before starting a second control service on Windows."""
    if type(index) is not int or index < 0 or os.name != "nt":
        raise ValueError("修正规则实测需要 Windows 和有效的 MuMu 实例序号。")
    command = ("Get-CimInstance Win32_Process -Filter \"Name='Ninja3Worker.exe'\" | "
               "Select-Object ProcessId,CommandLine | ConvertTo-Json -Compress")
    result = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
        capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=10,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if result.returncode:
        raise RuntimeError("无法核对当前Worker进程，请先检查原助手是否已停止。")
    rows = json.loads(result.stdout.strip().lstrip("\ufeff") or "[]")
    rows = [rows] if isinstance(rows, dict) else rows
    for row in rows:
        match = re.search(r'--index\s+"?(\d+)', row.get("CommandLine") or "")
        if not match:
            raise RuntimeError(f'无法确认 Worker PID {row["ProcessId"]} 使用的实例，请先在原控制端停止。')
        if match and int(match[1]) == index:
            raise RuntimeError(f'实例 {index} 已有 Worker PID {row["ProcessId"]}，请先在原控制端停止，避免双重输入。')


class ControlClient:
    """Client for assistant_control's local JSON API; start is observe-only."""

    def __init__(self, endpoint="http://127.0.0.1:17863", timeout=12):
        parsed = urlsplit(endpoint)
        if (parsed.scheme != "http" or parsed.hostname != "127.0.0.1" or
                parsed.username or parsed.password or parsed.query or parsed.fragment or
                parsed.path not in ("", "/", "/command")):
            raise ValueError("控制地址必须是 http://127.0.0.1:<端口>")
        self.port = parsed.port or 80
        self.endpoint = f"http://127.0.0.1:{self.port}"
        self.timeout = timeout
        self._opener = build_opener(ProxyHandler({}))

    def _command(self, command, **options):
        message = {"id": time.time_ns(), "command": command, **options}
        request = Request(self.endpoint + "/command", data=json.dumps(message).encode("utf-8"),
                          headers={"Content-Type": "application/json"})
        try:
            with self._opener.open(request, timeout=75 if command == "launch" else self.timeout) as response:
                payload = json.load(response)
        except HTTPError as error:
            try:
                detail = json.loads(error.read()).get("error", str(error))
            except (ValueError, AttributeError):
                detail = str(error)
            raise RuntimeError(str(detail)) from error
        except (URLError, OSError, ValueError) as error:
            raise RuntimeError(f"无法连接本机控制服务 {self.endpoint}: {error}") from error
        if not isinstance(payload, dict) or not payload.get("ok"):
            detail = payload.get("error", "控制服务返回失败") if isinstance(payload, dict) else "控制响应不是JSON对象"
            raise RuntimeError(str(detail))
        result = payload.get("result")
        if not isinstance(result, dict):
            raise RuntimeError("控制服务缺少结果对象")
        return result

    def status(self):
        return self._command("status")

    def launch(self, hide_game_window=False):
        return self._command("launch", hide_game_window=hide_game_window)

    def start_observe(self):
        current = self.status()
        if current.get("state") in _ACTIVE:
            if current.get("mode") == "capture" and current.get("state") in {"starting", "running", "paused"}:
                return current
            raise RuntimeError("已有其他 Worker 活动（旧 observe 会随战斗结束），请先停止后再启动持续采集 capture")
        return self._command("start", mode="capture", hide_game_window=False)

    def pause(self):
        return self._command("pause")

    def start_profile(self, profile, observe_only=False, strategy_version=None):
        profile = Path(profile).expanduser().resolve()
        if not profile.is_file() or type(observe_only) is not bool:
            raise ValueError("请选择已导出的本地运行配置。")
        current = self.status()
        if current.get("state") in _ACTIVE:
            raise RuntimeError("已有 Worker 活动，请先停止后再运行修正规则。")
        if strategy_version is not None and "boss_strategy_version" not in current:
            raise RuntimeError("控制服务未支持策略版本核对，请重新启动控制服务。")
        options = {} if strategy_version is None else {"boss_strategy_version": strategy_version}
        return self._command("start", mode="boss-profile", boss_profile=str(profile), observe_only=observe_only, **options)

    def resume(self):
        return self._command("resume")

    def stop(self):
        return self._command("stop")

    def screenshot(self, output):
        output = Path(output).resolve()
        result = self._command("screenshot", output=str(output))
        if Path(result.get("path", "")).resolve() != output or not output.is_file():
            raise RuntimeError("控制服务未保存所请求的截图")
        return result


class ScreenshotRecorder:
    """Sequential screenshot sampling on a background thread, with no touch API.

    start requires a running Worker. stop stops sampling only, not that Worker.
    latest_frame returns a copied BGR image so the UI can poll without extra API
    screenshots. Main timestamps are receipt times; capture occurred somewhere
    between requestStart and received. No source QPC/capture timestamp is exposed.
    """

    def __init__(self, client):
        self.client = client
        self._lock = threading.RLock()
        self._stop = threading.Event()
        self._thread = None
        self._latest = None
        self._state = {"running": False, "error": None, "frames": 0, "output_dir": None,
                       "video": None, "timestamps": None, "requested_fps": None,
                       "measured_fps": 0.0}

    def start(self, output_dir, fps=5.0, codec="FFV1"):
        fps = float(fps)
        if not math.isfinite(fps) or not 0 < fps <= 60:
            raise ValueError("采样频率必须大于0且不超过60；实际频率取决于截图接口")
        if codec not in ("FFV1", "MJPG"):
            raise ValueError("录像编码必须是 FFV1 无损或 MJPG 预览")
        with self._lock:
            if self._thread is not None and self._thread.is_alive():
                raise RuntimeError("录像已在进行")
            if self.client.status().get("state") != "running":
                raise RuntimeError("请先启动并等待 Worker 进入运行状态，再开始录像")
            output = Path(output_dir).resolve()
            output.mkdir(parents=True, exist_ok=False)
            (output / "captures").mkdir()
            self._stop = threading.Event()
            self._latest = None
            self._state = dict(running=True, error=None, frames=0, output_dir=str(output),
                video=str(output / "screen.avi"), timestamps=str(output / "timestamps.csv"),
                requested_fps=fps, measured_fps=0.0,
                capture_method="existing Worker MuMu SDK screenshot API",
                video_playback_fps=fps, timing="timestamps.csv receipt times; CFR AVI is a sample preview",
                codec=codec, lossless=codec == "FFV1",
                image_sha256_scope=("Decoded API screenshot BGR; FFV1 preserves these pixels losslessly"
                    if codec == "FFV1" else "Decoded API screenshot BGR before lossy MJPEG encoding"),
                sdk_capture_timestamp_available=False)
            self._thread = threading.Thread(target=self._record, args=(output, fps, codec), daemon=True)
            self._thread.start()
        return self.status()

    def _record(self, output, fps, codec):
        writer = None
        first_received = None
        try:
            with (output / "timestamps.csv").open("x", encoding="utf-8", newline="") as stream:
                timestamps = csv.writer(stream)
                timestamps.writerow(["index", "monotonicSeconds", "unixSeconds", "requestStart",
                                     "received", "width", "height", "image_sha256"])
                deadline = time.monotonic()
                while not self._stop.is_set():
                    index = self._state["frames"]
                    path = output / "captures" / f"frame-{index:08d}.png"
                    started = time.monotonic()
                    self.client.screenshot(path)
                    received, unix = time.monotonic(), time.time()
                    image = cv2.imread(str(path), cv2.IMREAD_COLOR)
                    if image is None:
                        raise RuntimeError("Worker 截图无法解码")
                    height, width = image.shape[:2]
                    if writer is None:
                        dimensions = (width, height)
                        writer = cv2.VideoWriter(str(output / "screen.avi"), cv2.VideoWriter_fourcc(*codec), fps, dimensions)
                        if not writer.isOpened():
                            raise RuntimeError(f"无法创建 {codec} AVI 录像；未降级到其他编码")
                    elif (width, height) != dimensions:
                        raise RuntimeError("截图尺寸发生变化，已停止当前录像")
                    writer.write(image)
                    digest = hashlib.sha256(image.tobytes()).hexdigest()
                    timestamps.writerow([index, received, unix, started, received, width, height, digest])
                    stream.flush()
                    path.unlink()
                    first_received = received if first_received is None else first_received
                    elapsed = received - first_received
                    with self._lock:
                        self._state.update(frames=index + 1,
                            measured_fps=index / elapsed if elapsed > 0 else 0.0)
                        self._latest = dict(index=index, monotonic_seconds=received, image=image)
                    # Slow requests never generate synthetic catch-up/duplicate frames.
                    deadline = max(deadline + 1 / fps, received)
                    if self._stop.wait(max(0, deadline - time.monotonic())):
                        break
        except Exception as error:
            with self._lock:
                self._state["error"] = str(error)
        finally:
            if writer is not None:
                writer.release()
            with self._lock:
                self._state["running"] = False
                result = dict(self._state)
            (output / "recording.json").write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")

    def status(self):
        with self._lock:
            return dict(self._state)

    def latest_frame(self):
        with self._lock:
            if self._latest is None:
                return None
            return {**self._latest, "image": self._latest["image"].copy()}

    def stop(self, timeout=15):
        self._stop.set()
        thread = self._thread
        if thread is not None:
            thread.join(timeout)
            if thread.is_alive():
                raise RuntimeError("截图请求尚未结束，录像仍在停止中")
        return self.status()


class ControlService:
    """Own only a service launched through this object; never replace an existing one."""

    def __init__(self):
        self.process = None
        self.client = None
        self.log_path = None

    def start(self, python, folder, index, worker, *, endpoint="http://127.0.0.1:17863", log_path):
        if self.process is not None and self.process.poll() is None:
            raise RuntimeError("本调试器启动的控制服务已在运行")
        if type(index) is not int or index < 0:
            raise ValueError("模拟器编号必须是非负整数")
        if not str(folder or "").strip() or not Path(folder).expanduser().is_dir():
            raise ValueError("请选择存在的 MuMu 安装目录")
        if not str(worker or "").strip() or not Path(worker).expanduser().is_file():
            raise ValueError("请选择存在的 Worker 可执行文件")
        folder, worker = Path(folder).expanduser().resolve(), Path(worker).expanduser().resolve()
        client = ControlClient(endpoint)
        try:
            connection = socket.create_connection(("127.0.0.1", client.port), timeout=.3)
        except OSError:
            pass
        else:
            connection.close()
            raise RuntimeError("该端口已有服务，请直接连接，避免重复启动控制者")
        self.log_path = Path(log_path).resolve()
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        command = [str(python or sys.executable), "-m", "tools.diagnostics.assistant_control",
                   "--folder", str(folder), "--index", str(index), "--worker",
                   str(worker), "--serve", "--port", str(client.port)]
        with self.log_path.open("x", encoding="utf-8") as log:
            self.process = subprocess.Popen(command, cwd=REPO, stdin=subprocess.DEVNULL,
                stdout=log, stderr=subprocess.STDOUT,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        self.client = client
        return {"pid": self.process.pid, "endpoint": client.endpoint,
                "log_path": str(self.log_path), "owned": True}

    def stop(self, timeout=12):
        process = self.process
        if process is None or process.poll() is not None:
            return
        try:
            self.client._command("exit")
        except RuntimeError:
            pass
        try:
            process.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            process.terminate()
            try:
                process.wait(timeout=3)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait(timeout=3)
