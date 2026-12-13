"""Loopback-only viewer for archived rope geometry and offline policies."""
import argparse
from collections import OrderedDict
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import secrets
from threading import Lock

import numpy as np

from ninja3_assistant.combat.hayabusa.policy_history import HISTORY_SIZE
from ninja3_assistant.combat.hayabusa.rope_arena import LIMIT, MAX_CONTACTS, TICK, RopeArena, load_clips
from ninja3_assistant.combat.hayabusa.rope_reference import Recording, ReferenceArena
from tools.diagnostics.hayabusa_rollout import Policy


def load_actor(path):
    actor = Policy(path, "eval", 0)
    if actor.size != HISTORY_SIZE:
        raise ValueError("The arena requires a 48-feature ONNX policy")
    return actor


def choose(actor, observation):
    logits = actor.logits(observation)
    probabilities = np.exp(logits - logits.max())
    return int(logits.argmax()), (probabilities / probabilities.sum()).tolist()


def label(recording):
    parts = recording.run.split("/")
    if parts[0] == "paired-movement":
        arm = "原地" if parts[2] == "baseline" else "移动"
        return f"移动对照 · 第 {int(parts[1][-2:])} 组 · {arm}"
    kind = "采样" if "collect" in parts else "初始验收" if "initial" in parts else "冻结验收"
    return f"{kind} · 第 {int(parts[-1][-3:])} 局"


class Viewer:
    def __init__(self, references, clips, actor):
        self.references = references
        self.clips = clips
        self.actor = actor
        self.games = OrderedDict()

    def request(self, path, data):
        if not isinstance(data, dict):
            raise ValueError("请求格式错误")
        if path == "/reset":
            seed, source = data["seed"], data["source"]
            if type(seed) is not int or not 0 <= seed <= 2**32-1:
                raise ValueError("需要非负整数种子")
            if source == "auto":
                source = "reference" if self.references else "recorded" if self.clips else "procedural"
            if source == "reference" and self.references:
                env = ReferenceArena(self.references[seed % len(self.references)])
            elif source == "recorded" and self.clips:
                env = RopeArena(self.clips)
            elif source == "procedural":
                env = RopeArena()
            else:
                raise ValueError("未加载该来源")
            obs, _ = env.reset(seed=seed)
            game_id = secrets.token_hex(12)
            if len(self.games) >= 16:
                self.games.popitem(last=False)
            action, probabilities, flash_before = 0, None, 0
        elif path == "/step":
            game_id, key, steps = data["id"], data["action"], data["steps"]
            if type(game_id) is not str or game_id not in self.games:
                raise ValueError("对局已过期，请重开")
            seed, source, env, obs = self.games[game_id]
            if env.done or type(steps) is not int or not 1 <= steps <= 10:
                raise ValueError("对局已结束或步数无效")
            if key == "original" and source != "reference":
                raise ValueError("只有实录可复演按键")
            if key not in (None, "original") and (type(key) is not int or key not in (0, 1, 2)):
                raise ValueError("按键无效")
            flash_before = getattr(env, "flash_count", 0)
            hits_before = env.hits
            until_event = data.get("until_event") is True and source == "reference"
            if until_event:
                steps = len(env.recording.times) - env.index
            probabilities = None
            for index in range(steps):
                if source == "reference" and env.index == env.end:
                    action, probabilities = 0, None
                elif key is None:
                    action, probabilities = choose(self.actor, obs) if self.actor else (0, None)
                elif key == "original":
                    action = int(env.recording.actions[env.index])
                else:
                    action = key if index == 0 else 0
                obs, *_ = env.step("original" if key == "original" else action)
                if env.done or (until_event and (env.flash_count != flash_before or env.hits != hits_before)):
                    break
        else:
            raise ValueError("未知操作")
        self.games[game_id] = seed, source, env, obs
        self.games.move_to_end(game_id)
        result = dict(id=game_id, seed=seed, source=source, recorded_available=bool(self.clips),
                      reference_available=bool(self.references), model="PPO" if self.actor else "原地基准",
                      elapsed=env.elapsed, duration=LIMIT*TICK, hits=env.hits, lives=MAX_CONTACTS-env.hits,
                      max_lives=MAX_CONTACTS, done=env.done,
                      time_limit_reached=source != "reference" and env.done and env.hits < MAX_CONTACTS,
                      player_y=env.height, below=env.below, action=action, probabilities=probabilities,
                      obstacles=env.obstacles(), invulnerable=env.invulnerable)
        if source == "reference":
            rec = env.recording
            next_dt = 0. if env.index == env.end else float(rec.times[env.index+1] - rec.times[env.index])
            result.update(run=label(rec), segment=env.segment+1, segments=len(rec.spans), duration=env.duration,
                          next_dt=next_dt, sample=int(env.index) + 1, samples=len(rec.times),
                          measured_y=float(rec.body[env.index]) if rec.direct[env.index] else None,
                          flash=env.flash_count > flash_before, flashes=env.flash_count,
                          lives=None, max_lives=None, longest=rec.longest)
        return result


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, status, content, mime):
        self.send_response(status)
        self.send_header("Content-Type", mime + "; charset=utf-8")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(content)))
        self.end_headers()
        self.wfile.write(content)

    def do_GET(self):
        if self.path == "/":
            self.reply(200, Path(__file__).with_suffix(".html").read_bytes(), "text/html")
        else:
            self.send_error(404)

    def do_POST(self):
        try:
            size = int(self.headers.get("Content-Length", 0))
            if not 0 < size <= 4096 or self.headers.get_content_type() != "application/json":
                raise ValueError("需要 JSON 请求")
            payload = json.loads(self.rfile.read(size))
            with self.server.viewer_lock:
                data = self.server.viewer.request(self.path, payload)
            status = 200
        except (KeyError, ValueError) as error:
            status, data = 400, {"error": str(error)}
        self.reply(status, json.dumps(data, allow_nan=False).encode(), "application/json")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--reference", type=Path, help="Directory of chronological reference NPZ files")
    parser.add_argument("--recordings", type=Path, help="Directory of optional practice clips")
    parser.add_argument("--policy", type=Path, help="48-feature ONNX actor. Default is a stationary control.")
    parser.add_argument("--port", type=int, default=8766)
    parser.add_argument("--open-browser", action="store_true")
    args = parser.parse_args()
    references = [Recording(p) for p in sorted(args.reference.glob("*.npz"))] if args.reference else []
    if args.reference and not references:
        parser.error("No chronological recordings found")
    clips = load_clips(args.recordings) if args.recordings else ()
    actor = load_actor(args.policy) if args.policy else None
    with ThreadingHTTPServer(("127.0.0.1", args.port), Handler) as server:
        server.viewer = Viewer(references, clips, actor)
        server.viewer_lock = Lock()
        url = f"http://127.0.0.1:{server.server_port}/"
        print(f"Offline arena: {url}", flush=True)
        if args.open_browser:
            import webbrowser
            webbrowser.open(url)
        server.serve_forever()


if __name__ == "__main__":
    main()
