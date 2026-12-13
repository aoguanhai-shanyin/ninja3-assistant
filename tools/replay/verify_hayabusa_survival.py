"""Verify SS+ Hayabusa survival from the game countdown in recorded 1280x720 training frames."""

import argparse
import hashlib
from itertools import groupby
import json
from pathlib import Path
import re

import cv2
import numpy as np
import onnxruntime as ort

from ninja3_assistant.paths import resource_root
from tools.replay.evaluate_hayabusa_run import summarize


def image(path):
    frame = cv2.imread(str(path))
    if frame is None or frame.shape[:2] != (720, 1280):
        raise ValueError(f'Expected a 1280x720 capture: {path}')
    return frame


def highest_settings(frame):
    def selected(x, y):
        blue, green, red = cv2.split(frame[y + 5:y + 40, x + 5:x + 195].astype(np.int16))
        return ((red >= 225) & (green >= 145) & (green <= 235) & (red - blue > 60)).mean() > .6

    return (selected(565, 258) and selected(565, 419) and selected(345, 529) and selected(564, 529)
            and not selected(345, 204) and not selected(345, 365))


class Countdown:
    # The two hands rotate, but the bright 28-pixel dial always precedes the digits.
    dial = cv2.circle(np.zeros((33, 33), np.uint8), (16, 16), 14, 255, 2, cv2.LINE_AA)

    def __init__(self, models):
        options = ort.SessionOptions()
        options.intra_op_num_threads = 1
        self.model = ort.InferenceSession(str(models / 'rec.onnx'), options, providers=['CPUExecutionProvider'])
        self.characters = [''] + (models / 'characters.txt').read_text(encoding='utf-8').splitlines() + [' ']

    def read(self, frame):
        return self.read_region(frame[10:58, 560:746])

    def read_region(self, region):
        if region.shape == (48, 186):
            region = cv2.cvtColor(region, cv2.COLOR_GRAY2BGR)
        dial_area = cv2.cvtColor(region[4:44, 5:95], cv2.COLOR_BGR2GRAY)
        _, match, _, (x, _) = cv2.minMaxLoc(cv2.matchTemplate(dial_area, self.dial, cv2.TM_CCOEFF_NORMED))
        if match < .58:
            return None
        left = 5 + x + 16 + 21
        crop = cv2.resize(region[6:40, left:left + 107], (151, 48))
        pixels = np.zeros((1, 3, 48, 320), np.float32)
        pixels[0, :, :, :151] = crop.transpose(2, 0, 1).astype(np.float32) / 127.5 - 1
        scores = self.model.run(None, {self.model.get_inputs()[0].name: pixels})[0][0]
        tokens = [(self.characters[key], max(scores[i, key] for i, _ in group))
                  for key, group in groupby(enumerate(scores.argmax(axis=1)), key=lambda step: step[1]) if key]
        if not tokens or min(score for _, score in tokens) < .80:
            return None
        text = ''.join(symbol for symbol, _ in tokens)
        if match := re.fullmatch(r'([0-9]{1,3})[:：.]([0-9])', text):
            seconds = int(match[1]) + int(match[2]) / 10
            if seconds <= 600:
                return seconds
        return None


def assess(samples):
    if not samples:
        return 'no readable combat countdown'
    if samples[0][1] < 575:
        return 'missing the start of the 600-second attempt'
    for (at, value, _), (later, next_value, _) in zip(samples, samples[1:]):
        if later <= at or later - at > 45:
            return 'gap in the combat evidence'
        if next_value > value + .5 or (value == 0 and next_value > 0) or value - next_value > later - at + 3:
            return 'countdown reset or discontinuity'
    if samples[-1][1] > 2:
        return 'battle ended or evidence stopped before the countdown expired'
    nonzero = [sample for sample in samples if sample[1] > 0]
    if samples[-1][1] != 0 or not nonzero or nonzero[-1][1] > 3:
        return 'pending: inspect the final frames for an explicit game timeout; zero is unconfirmed'
    first_zero = next(sample for sample in samples if sample[1] == 0)
    if first_zero[0] - nonzero[-1][0] > 8:
        return 'pending: missing consecutive combat evidence at zero'
    return None


def verify_round(folder, timer):
    log = folder / 'worker.jsonl'
    episode_path = folder / 'episode.json'
    try:
        build = json.loads(episode_path.read_text(encoding='utf8')).get('worker_build')
    except (FileNotFoundError, json.JSONDecodeError):
        build = None
    report = summarize(log)
    samples = []
    paths = sorted((float(path.stem.removeprefix('frame-')), path) for path in folder.glob('frame-*.png'))
    for at, path in paths:
        value = timer.read(image(path))
        if value is not None:
            samples.append((at, value, path))
    problem = assess(samples)
    meta_path = folder / 'episode.json'
    if meta_path.is_file():
        settings_meta = json.loads(meta_path.read_text(encoding='utf8'))
        if '--require-highest-training' in settings_meta.get('worker_command', ()):
            panel = folder / 'parameters.png'
            if (not panel.is_file() or hashlib.sha256(panel.read_bytes()).hexdigest() != settings_meta.get('parameters_sha256')
                    or not highest_settings(image(panel))):
                problem = 'missing or invalid highest settings evidence from this round'
    if not report['boss_seen'] or report['training_entries'] != 1:
        problem = 'expected one training entry and a recognized Hayabusa fight'
    if report['error'] is not None:
        problem = f'pending: Worker error: {report["error"]}'
    # Independent game HUD captures distinguish fights even when the final result cards look identical.
    first_frame = samples[0][2] if samples else None
    fingerprint = hashlib.sha256(first_frame.read_bytes()).hexdigest() if first_frame else None
    zero = next((path for _, value, path in samples if value == 0), None)
    zero_hash = hashlib.sha256(image(zero)).hexdigest() if zero is not None else None
    checkpoints = []
    for index, (_, value, path) in enumerate(samples):
        if index in (0, len(samples) - 1) or int(value // 60) != int(samples[index - 1][1] // 60):
            checkpoints.append({'seconds_left': value, 'frame': str(path)})
    return {'round': str(folder), 'problem': problem, 'worker_outcome': report['outcome'],
            'readings': len(samples), 'checkpoints': checkpoints, 'first_frame_sha256': fingerprint, 'worker_build': build,
            'zero_frame_sha256': zero_hash, 'log_sha256': hashlib.sha256(log.read_bytes()).hexdigest()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('rounds', type=Path, nargs='+', help='one worker.jsonl and timed frame-*.png series per folder')
    parser.add_argument('--parameters', type=Path, required=True, help='recorded parameters shared by these rounds')
    parser.add_argument('--required', type=int, default=1)
    args = parser.parse_args()
    if args.required < 1:
        parser.error('--required must be positive')
    if not highest_settings(image(args.parameters)):
        parser.exit(1, 'The supplied settings frame does not show 140% ATK, 300% HP, double time and SS+6.\n')
    timer = Countdown(resource_root() / 'assets/ocr/ppocrv6-small')
    counted = set()
    counted_logs = set()
    counted_zero_frames = set()
    counted_build = None
    rounds = []
    for folder in args.rounds:
        result = verify_round(folder, timer)
        if result['problem'] is None:
            key = result['first_frame_sha256']
            build = result['worker_build']
            grouped = args.required > 1 or len(args.rounds) > 1
            if grouped and (not isinstance(build, dict) or not all(re.fullmatch(r'[0-9a-f]{64}', build.get(k) or '')
                                                 for k in ('host_sha256', 'managed_dll_sha256'))):
                result['problem'] = 'pending: Worker host and managed DLL hashes unconfirmed'
            elif grouped and counted_build is not None and counted_build != build:
                result['problem'] = 'Worker host or managed DLL differs across the evaluation group'
            elif (key in counted or result['log_sha256'] in counted_logs
                    or result['zero_frame_sha256'] in counted_zero_frames):
                result['problem'] = 'duplicate fight'
            else:
                counted_build = build
                counted.add(key)
                counted_logs.add(result['log_sha256'])
                counted_zero_frames.add(result['zero_frame_sha256'])
        rounds.append(result)
    print(json.dumps({'parameters': str(args.parameters), 'count': len(counted), 'required': args.required,
                      'rounds': rounds}, indent=2, ensure_ascii=False))
    return int(len(counted) < args.required)


if __name__ == '__main__':
    raise SystemExit(main())
