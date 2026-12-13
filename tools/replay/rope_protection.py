"""Causal, recording-only protection cues. Never use HP, flashes or later frames as inputs."""
from dataclasses import dataclass

import cv2
import numpy as np

from tools.datasets.rope_segments import _shield
from tools.replay.rope_camera import clock_visible


SLOTS = ((380, 628), (522, 618), (634, 618), (900, 628))


def _countdown(frame, x, y):
    roi = frame[y-23:y+24, x-32:x+33]
    binary = cv2.inRange(roi, (202, 202, 202), (255, 255, 255))
    contours, _ = cv2.findContours(binary, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    for stroke in contours:
        _, top, w, h = cv2.boundingRect(stroke)
        if (7 <= top <= 13 and 33 <= top+h <= 39 and 21 <= h <= 30
                and 5 <= w <= 23 and cv2.contourArea(stroke) >= 62):
            return True
    return False


def screen_signals(frame):
    """Extract compact evidence before replay. All positions refer to the recorded 720p HUD."""
    if frame.shape != (720, 1280, 3):
        raise ValueError("Expected a 1280x720 BGR recording")
    strip = cv2.resize(frame[60:580], (320, 130), interpolation=cv2.INTER_AREA)
    ring = _shield(cv2.cvtColor(strip, cv2.COLOR_BGR2GRAY))
    slots = [x for x, y in SLOTS if _countdown(frame, x, y)]
    badge = frame[647:669, 397:421]
    ink = badge.min(-1) > 160
    one = ((badge.max(-1) < 64).mean() > .56 and 25 <= ink.sum() <= 120
           and (ink[:, 7:17].sum(1) > 0).sum() >= 13)
    # Wide effects in the middle of the stage. A number in a slot alone cannot
    # identify an effect, and the small corner numeral is not a cooldown.
    b, g, r = cv2.split(strip[24:121, 112:208].astype(np.int16))
    gold = (r > 216) & (g > 146) & (r-b > 48)
    ice = (b > 224) & (g > 145) & (b-r > 60)
    return dict(clock=bool(clock_visible(frame)), ring=ring, slots=slots, badge=bool(one),
                gold=int(gold.sum()), ice=int(ice.sum()))


@dataclass(frozen=True)
class Protection:
    shield: bool = False
    casting: bool = False
    pending: tuple = ()
    cooldown: tuple = ()
    short_guard: bool = False
    effect: str = ""


class ProtectionTracker:
    """A press requests a cast. Require two HUD observations of a new state for confirmation."""

    def __init__(self):
        self.previous = None
        self.rings = []
        self.pending = {}
        self.casts = {}
        self.ninjutsu = None
        self.hidden = False
        self.resumed = None

    def observe(self, t, px, signal, presses=()):
        if self.previous is not None and t <= self.previous[0]:
            raise ValueError("Non-monotonic protection samples")
        if self.previous is not None and t-self.previous[0] > .25:
            self.__init__()
        for down, slot in presses:
            if down > t:
                raise ValueError("Future input in protection observation")
            if slot == "relay":
                self.__init__()
            elif slot == "ninjutsu":
                self.ninjutsu = down
            elif self.previous is not None:
                prev = self.previous[1]
                if slot not in prev["slots"]:
                    self.pending[slot] = (down, prev["badge"], "")
        if signal["clock"]:
            if self.hidden:
                self.resumed = t
            self.hidden = False
        elif self.ninjutsu is not None and t-self.ninjutsu <= .5:
            self.hidden = True

        self.rings = [(at, x) for at, x in self.rings if t-at <= .25 and abs(x-px) < 100]
        if signal["ring"] and abs(signal["ring"][0]-px) < 100 and signal["clock"]:
            self.rings.append((t, signal["ring"][0]))
        shield = len(self.rings) >= 2 and t-self.rings[-1][0] <= .15

        for slot, (down, had_badge, previous) in list(self.pending.items()):
            if t-down > 1. or self.hidden:
                del self.pending[slot]
                continue
            seen = ""
            if slot in signal["slots"]:
                seen = "cooldown"
            elif slot == 380 and signal["badge"] and not had_badge:
                seen = "charge"
            if seen and seen == previous:
                self.casts[slot] = down
                del self.pending[slot]
            else:
                self.pending[slot] = (down, had_badge, seen)
        self.previous = (t, signal)
        # The short release window is a hypothesis for the two weapon buttons
        # only. Never backdate it to excuse a contact before the HUD responded.
        short = any(slot in (380, 522) and t-down < .5 for slot, down in self.casts.items())
        effect = ""
        if self.resumed is not None and t-self.resumed < .5 and signal["gold"] > 300:
            effect = "cut_in"
        elif 900 in self.casts and t-self.casts[900] < 5 and signal["gold"] > 150:
            effect = "gold"
        elif 380 in self.casts and t-self.casts[380] < 2 and signal["ice"] > 120:
            effect = "beam"
        return Protection(shield, self.hidden, tuple(self.pending), tuple(signal["slots"]), short, effect)
