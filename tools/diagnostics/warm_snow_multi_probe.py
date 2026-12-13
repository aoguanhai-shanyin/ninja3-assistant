"""Read-only replay probe for Snow multiplayer's daily damage and page identity."""

import argparse
import json
import re
from decimal import Decimal
from pathlib import Path

import cv2

from ninja3_assistant.activities.intelligence.ocr import WindowsOcr

DAMAGE_TARGET = 4_000_000
DAMAGE_REGION = (500, 150, 642, 246)
# Two independent, fixed anchors distinguish the daily list from combat, room,
# and ranked screens. Neither anchor contains the changing numeric fields.
ANCHORS = ((100, 24, 254, 74), (506, 151, 638, 206))


def parse_damage(text):
    """Accept a full OCR reading; an empty or partial reading isn't zero."""
    match = re.fullmatch(r'([0-9]+(?:\.[0-9]+)?)(万)?', re.sub(r'[\s,，]', '', text))
    if match is None or ('.' in match[1] and match[2] is None):
        return None
    amount = Decimal(match[1]) * (10000 if match[2] else 1)
    return int(amount) if amount == int(amount) else None


def inspect(frame, reference, read_text):
    """Return current page evidence and only dispatch OCR inside the daily list."""
    if frame.shape != (720, 1280, 3) or reference.shape != frame.shape:
        raise ValueError('Expected upright RGB 1280×720 frames')
    gray = cv2.cvtColor(frame, cv2.COLOR_RGB2GRAY)
    ref_gray = cv2.cvtColor(reference, cv2.COLOR_RGB2GRAY)
    scores = []
    for x, y, right, bottom in ANCHORS:
        template = ref_gray[y:bottom, x:right]
        search = gray[y - 3:bottom + 3, x - 3:right + 3]
        scores.append(float(cv2.matchTemplate(search, template, cv2.TM_CCOEFF_NORMED).max()))
    daily = min(scores) >= .86
    damage = None
    if daily:
        x, y, right, bottom = DAMAGE_REGION
        crop = cv2.resize(frame[y:bottom, x:right], None, fx=4, fy=4, interpolation=cv2.INTER_CUBIC)
        reading = ''.join(read_text(crop).split())
        label = '今日对何罗神造成伤害'
        if reading.startswith(label):
            damage = parse_damage(reading[len(label):])
    return {
        'daily_page': daily,
        'anchor_scores': [round(score, 3) for score in scores],
        'personal_daily_damage': damage,
        'at_target': None if damage is None else damage >= DAMAGE_TARGET,
    }


def read_png(path):
    frame = cv2.imread(str(path))
    if frame is None:
        raise ValueError(f'Cannot read {path}')
    return cv2.cvtColor(frame, cv2.COLOR_BGR2RGB)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--daily-reference', required=True, type=Path)
    parser.add_argument('frames', type=Path, nargs='+')
    args = parser.parse_args()
    reference = read_png(args.daily_reference)
    ocr = WindowsOcr(persistent=True)
    try:
        for path in args.frames:
            result = inspect(read_png(path), reference, lambda crop: (ocr.read(crop) or {}).get('text', ''))
            print(json.dumps({'frame': str(path), **result}, ensure_ascii=False))
    finally:
        ocr.close()


if __name__ == '__main__':
    main()
