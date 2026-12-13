"""Bounded multiplayer opening probe. Only the confirmed first boss permits dodges."""
import argparse
import json
import threading
import time
from pathlib import Path

import cv2
import numpy as np

from ninja3_assistant.device.mumu import MuMu
from ninja3_assistant.device.native_touch import create_native_touch
from tools.diagnostics.warm_snow_multi_dodge import MultiplayerRopeReader, choose_flip, read_hazards


def gray_frame(path):
    return cv2.imdecode(np.fromfile(path, dtype=np.uint8), cv2.IMREAD_GRAYSCALE)


def score(roi, template):
    return cv2.minMaxLoc(cv2.matchTemplate(roi, template, cv2.TM_CCOEFF_NORMED))


class OpeningReader:
    def __init__(self, evidence, assets):
        self.controls = MultiplayerRopeReader(assets)
        neutral = gray_frame(evidence / '194142-snow-multi-r2-hud.png')
        hurt = gray_frame(evidence / '194153-snow-multi-r2-hud.png')
        dash = gray_frame(evidence / '194158-snow-multi-r2-hud.png')
        self.boss = hurt[34:75, 382:425].copy()
        self.poses = (
            (neutral[393:498, 339:410].copy(), 20, .62),
            (hurt[389:466, 300:408].copy(), 52, .72),
            (dash[407:498, 734:857].copy(), 63, .71),
        )

    def first_boss(self, gray):
        _, best, _, _ = score(gray[20:110, 370:460], self.boss)
        return best >= .83

    def player_x(self, gray, rope_y):
        top, left = rope_y - 171, 210
        roi = gray[top:rope_y + 6, left:970]
        matches = []
        for template, anchor, threshold in self.poses:
            result = cv2.matchTemplate(roi, template, cv2.TM_CCOEFF_NORMED)
            _, best, _, (x, y) = cv2.minMaxLoc(result)
            width = template.shape[1]
            result[:, max(0, x - width):x + width + 1] = -1
            if best >= threshold and best - result.max() >= .13 and y + template.shape[0] >= 85:
                matches.append(left + x + anchor)
        return matches[0] if matches and max(matches) - min(matches) <= 40 else None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--folder', required=True)
    parser.add_argument('--evidence', type=Path, required=True)
    parser.add_argument('--out', type=Path, required=True)
    parser.add_argument('--seconds', type=int, choices=range(30, 481), default=120)
    parser.add_argument('--act', action='store_true', help='Enable one responsive flip at a time')
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=True)
    reader = OpeningReader(args.evidence, Path('assets'))
    stop = threading.Event()
    device = MuMu(args.folder, 0)
    touch = create_native_touch(args.folder, 0, stop, lambda *_: None) if args.act else None
    if args.act and touch is None:
        device.close()
        raise RuntimeError('Native touch unavailable')
    started = time.perf_counter()
    last_sample = last_flip = 0.0
    waiting_side = None
    saw_active = False
    got_first_boss = False
    n = 0
    try:
        with (args.out / 'frames.jsonl').open('w', encoding='utf-8', buffering=1) as log:
            while time.perf_counter() - started < args.seconds:
                frame_start = time.perf_counter()
                rgb = device.capture()
                captured = time.perf_counter()
                gray = cv2.cvtColor(rgb, cv2.COLOR_RGB2GRAY)
                controls = reader.controls.read(rgb)
                active = controls is not None
                saw_active = saw_active or active
                boss = active and reader.first_boss(gray)
                got_first_boss = got_first_boss or boss
                hazards = read_hazards(rgb) if boss else None
                player_x = (reader.player_x(gray, hazards.rope_y)
                            if hazards and not controls.below_rope else None)
                flip = choose_flip(hazards, player_x=player_x,
                                   below_rope=controls.below_rope if active else None)
                side_changed = waiting_side is not None and active and controls.below_rope != waiting_side
                if side_changed:
                    waiting_side = None
                ack = False
                if touch and flip and waiting_side is None and captured - last_flip >= .6:
                    # No second command until another frame confirms the side changed.
                    ack = bool(touch.priority_tap(controls.flip, captured_at=captured, deadline=captured + .085,
                                                  wait_seconds=.035, hold_seconds=.026, preserve_slide=True))
                    last_flip = captured
                    if ack:
                        waiting_side = controls.below_rope
                if captured - last_sample >= (.45 if boss else 2.0) or flip or side_changed:
                    filename = f'{n:04d}.jpg'
                    cv2.imwrite(str(args.out / filename), cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR),
                                [cv2.IMWRITE_JPEG_QUALITY, 86])
                    log.write(json.dumps(dict(t=round(captured-started, 3), file=filename, active=active,
                                              first_boss=boss, x=player_x, flip=flip, sent=ack,
                                              side_changed=side_changed)) + '\n')
                    last_sample = captured
                    n += 1
                if not saw_active and captured - started > 70:
                    break
                stop.wait(max(0.0, (.095 if active else .25) - (time.perf_counter() - frame_start)))
    finally:
        if touch:
            touch.close()
        device.close()
    print(json.dumps(dict(frames=n, saw_active=saw_active, first_boss=got_first_boss)))


if __name__ == '__main__':
    main()
