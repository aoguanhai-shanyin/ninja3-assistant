"""Early Snow multiplayer lane cues. Offline candidate; does not send input."""

from dataclasses import dataclass

import cv2
import numpy as np


@dataclass(frozen=True)
class LaneHazards:
    rope_y: int
    upper_pillars: tuple[tuple[int, int], ...]
    lower_orbs: tuple[tuple[int, int], ...]


def _components(mask):
    labels = cv2.connectedComponentsWithStats(mask.astype(np.uint8), connectivity=8)[2]
    return ((int(x), int(y), int(w), int(h), int(a)) for x, y, w, h, a in labels[1:])


def read_hazards(rgb):
    """Read only already-confirmed first-boss active HUD frames at 1280×720."""
    if rgb.shape != (720, 1280, 3):
        raise ValueError('Expected upright RGB 1280×720 frame')
    rope_area = rgb[468:526, 466:841]
    dark = (rope_area.max(axis=2) < 28).mean(axis=1)
    if dark.max() < .65:
        return None
    rope_y = 468 + int(dark.argmax())
    left, right = 270, 900
    top_y = rope_y - 146
    upper = rgb[top_y:rope_y + 4, left:right].astype(np.int16)
    r, g, b = upper.transpose(2, 0, 1)
    pillars = tuple((x + left, x + left + w) for x, y, w, h, area in
                    _components((r > 150) & (r - g > 70) & (r - b > 62))
                    if 5 <= w <= 65 and h >= 48 and y + h >= 108 and area >= 360)
    # The purple ball has a bright outer rim; the body itself gives a compact
    # purple component. Restrict to the lower lane, above most HUD controls.
    bottom_y = rope_y + 14
    lower = rgb[bottom_y:min(rope_y + 128, 605), left:right].astype(np.int16)
    r, g, b = lower.transpose(2, 0, 1)
    orbs = tuple((x + left, x + left + w) for x, _, w, h, area in
                 _components((b - g > 23) & (r - g > 12) & (g < 112))
                 if 26 <= w <= 116 and h >= 24 and area >= 380 and .45 <= w / h <= 3)
    return LaneHazards(rope_y, pillars, orbs)


def choose_flip(hazards, *, player_x, below_rope):
    """Only flip out of imminent danger into a clear lane; uncertainty means no tap."""
    if hazards is None or player_x is None or below_rope is None or not 270 <= player_x <= 800:
        return None

    def nearby(span):
        return span[1] >= player_x - 22 and span[0] <= player_x + 150

    upper = any(map(nearby, hazards.upper_pillars))
    lower = any(map(nearby, hazards.lower_orbs))
    if not below_rope and upper and not lower:
        return 'down'
    if below_rope and lower and not upper:
        return 'up'
    return None

def incoming_at_arrival(previous, current, *, player_x, gap_seconds, arrival_seconds):
    """Check the destination after projecting visible, left-moving hazards."""
    if not .025 <= gap_seconds <= .22 or not .04 <= arrival_seconds <= .25:
        return True
    for lo, hi in current:
        if lo <= player_x + 32 and hi >= player_x - 22:
            return True
        nearest = min(previous, key=lambda span: abs(span[0] - lo), default=None)
        if nearest is None:
            # Newly seen near right-side threat has no validated speed yet.
            if player_x < lo <= player_x + 110:
                return True
            continue
        dx = lo - nearest[0]
        if not -80 <= dx < 0 or abs((hi - lo) - (nearest[1] - nearest[0])) > 30:
            if player_x < lo <= player_x + 110:
                return True
            continue
        projected = lo + dx * arrival_seconds / gap_seconds
        if projected <= player_x + 32 and hi >= player_x - 22:
            return True
    return False


@dataclass(frozen=True)
class RopeControls:
    flip: tuple[int, int]
    below_rope: bool


class MultiplayerRopeReader:
    """Reuse the existing movement templates; multiplayer has a different skill HUD."""

    def __init__(self, assets):
        from pathlib import Path

        folder = Path(assets) / 'warm-snow'
        self.templates = {}
        for glyph in ('down', 'up', 'jump'):
            template = cv2.imread(str(folder / f'motion-{glyph}.png'), cv2.IMREAD_GRAYSCALE)
            if template is None:
                raise FileNotFoundError(folder / f'motion-{glyph}.png')
            self.templates[glyph] = template

    def read(self, rgb):
        if rgb.shape != (720, 1280, 3):
            return None

        def match(glyph, left, right):
            template = self.templates[glyph]
            roi = cv2.cvtColor(rgb[560:704, left:right], cv2.COLOR_RGB2GRAY)
            result = cv2.matchTemplate(roi, template, cv2.TM_CCOEFF_NORMED)
            _, score, _, (x, y) = cv2.minMaxLoc(result)
            return score, (left + x + template.shape[1] // 2, 560 + y + template.shape[0] // 2)

        down, down_at = match('down', 80, 265)
        if down < .88:
            return None
        up, up_at = match('up', 1000, 1180)
        jump, _ = match('jump', 1000, 1180)
        if up >= .88 and up - jump >= .08:
            return RopeControls(up_at, below_rope=True)
        if jump >= .88 and jump - up >= .08:
            return RopeControls(down_at, below_rope=False)
        return None
