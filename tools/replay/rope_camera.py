"""Offline contact calibration with camera timestamps and causal visual cues."""
import cv2
import numpy as np

from ninja3_assistant.combat.hayabusa.replay_env import _JUMP_DELTA, _JUMP_TIMES, _UPPER
from tools.replay.rope_approach import ApproachReplay
from tools.replay.verify_rope_damage import _FIRE


def clock_visible(frame):
    """Test the shape of the countdown, without reading the numeric value."""
    mask = frame[15:47, 603:707].min(-1) > 179
    return 425 < mask.sum() < 875 and all(
        mask[:, a:b].sum() > 50 for a, b in ((15, 35), (35, 50), (50, 69), (73, 94)))


def hidden_cast_frames(samples, casts):
    """Split at actual clock loss after a cast. Never turn it into immunity or elapsed play."""
    pending = iter(sorted(casts))
    upcoming = next(pending, None)
    last = None
    hidden = False
    for index, t, visible in samples:
        while upcoming is not None and upcoming <= t:
            last = upcoming
            upcoming = next(pending, None)
        if visible:
            hidden = False
        elif last is not None and t-last <= .5:
            hidden = True
        if hidden:
            yield index


def field_cues(strip, px, rope, previous=None):
    """Inspect only the incoming side, excluding the 96 px wide player column."""
    if strip.shape != (130, 320, 3):
        raise ValueError("Expected a 320 x 130 playfield crop")
    cols = round(px/4)+(1 if px < 640 else -1)*np.arange(12, 113)
    b, g, r = cv2.split(strip[:, cols].astype(np.int16))
    hot = (r > 225) & (g > 184) & (r+12 >= b)
    # The horizontal gap between the boss bar and its status icons spans y=84..103.
    xs = np.flatnonzero(hot[6:11].sum(axis=0) >= 3)
    groups = np.split(xs, np.flatnonzero(np.diff(xs) > 1)+1)
    front = next((48+4*int(group[0]) for group in groups if len(group) >= 20), None)
    bright = np.flatnonzero(hot[:, :31].sum(axis=1) >= 19)
    return dict(px=float(px), rope=float(rope), upper=front, rows=(bright*4+62).tolist(),
                repeated=previous is not None and np.array_equal(strip[:, cols], previous[:, cols]))


def _upper_arrivals(rec, cues):
    """A clipped front is already at the masked column. Wait for the next distinct sample."""
    arrivals = set()
    for first, last in rec.spans:
        for i in range(first+1, last):
            prev = cues[i-1]["upper"]
            if cues[i]["upper"] != 48 or prev is None or prev <= 60:
                continue
            j = i+1
            while j <= last and cues[j]["repeated"]:
                j += 1
            if j <= last and rec.times[j]-rec.times[i] <= .25:
                arrivals.add(j)
    return arrivals


def _supported_band(rec, i, cue, y):
    if any(abs(row-y-cue["rope"]) <= 16 for row in cue["rows"]):
        return True
    # Near the center a camera pan can invert the inferred direction. Require
    # a broad field on the other side before accepting that side's trail.
    return abs(cue["px"]-640) <= 168 and any(
        k == _FIRE and x < -100 and abs(by-y) <= 64 and w > 168 for k, x, by, w, _ in rec.frames[i])


def _supported_fire(rec, first, i, obj):
    kind, x, y, _, _ = obj
    if kind != _FIRE or x > 100:
        return True
    # A nearby player effect may appear to approach when the camera anchor moves.
    return any(k == _FIRE and px > 100 and px-x > 12 and abs(py-y) <= 100
               for j in range(max(first, i-3), i) if rec.times[i]-rec.times[j] <= .25
               for k, px, py, _, _ in rec.frames[j])


class CameraReplay(ApproachReplay):
    """Experimental replay only. Positions after the segment start never steer the simulated height."""

    def __init__(self, recording, bands, fronts, clock, cues):
        if len(cues) != len(recording.times) or not all(t in clock for t in recording.times):
            raise ValueError("Missing camera observations")
        stopped = {t for t, (age, pixels) in clock.items() if age >= .32 and pixels >= 300}
        super().__init__(recording, bands, fronts, stopped, [c["repeated"] for c in cues])
        self.ticks = np.array(sorted(t for t, (age, pixels) in clock.items() if age == 0 and pixels >= 300))
        self.cues = cues
        self.upper = _upper_arrivals(recording, cues)
        for first, last in recording.spans:
            for i in range(first, last+1):
                self.bands[i] = [y for y in self.bands[i] if _supported_band(recording, i, cues[i], y)]
                self.recording.frames[i] = [o for o in self.recording.frames[i]
                                            if _supported_fire(recording, first, i, o)]

    def _reset_motion(self, height, now):
        super()._reset_motion(height, now)
        self.rises = []

    def _press(self, action, now):
        if action == 2 and not self.below:
            # In the two recorded glides the fourth rapid press sustained
            # flight even when it was too early for another ordinary jump.
            if self.motion != "jump":
                self.rises.clear()
            self.rises = [t for t in self.rises if now-t <= _JUMP_TIMES[-1]]
            self.rises.append(now)
            if len(self.rises) == 4 and self.height <= -180:
                self.motion, self.motion_at, self.origin, self.jumps = "glide", now, self.height, 4
                return True
        return super()._press(action, now)

    def _jump_age(self, now):
        # A high jump may outlast multiple repeated renders. Use the displayed
        # tenths to bound its progress, keeping the actual input clock unchanged.
        wall = now-self.motion_at
        end = self.raw.times[self.index]+now-self.clock
        start = end-wall
        k, n = np.searchsorted(self.ticks, [start, end], side="right")
        if k == 0 or self.ticks[k-1] < self.raw.times[self.raw.spans[self.segment][0]]:
            return wall
        before, after = start-self.ticks[k-1], end-self.ticks[n-1]
        # Decide whether the clock is reliable at launch. Switching to wall
        # time mid-flight and back on the next HUD tick can reverse a jump.
        if before >= .32:
            return wall
        return min(wall, .1*(n-k)+min(.1, after)-min(.1, before))

    def _advance(self, now):
        if self.motion == "glide":
            # Approximate observed ceiling hold, then use the ordinary fall curve.
            age = now-self.motion_at
            height = max(-380., self.origin-750*age) + 1500*max(0., age-1.25)**2
            if height >= _UPPER:
                self.motion, self.jumps, height = "idle", 0, _UPPER
            return height
        if self.motion != "jump" or self.origin >= -180:
            return super()._advance(now)
        age = self._jump_age(now)
        offset = (np.interp(age, _JUMP_TIMES, _JUMP_DELTA) if age <= _JUMP_TIMES[-1]
                  else (age-_JUMP_TIMES[-1])*750)
        height = max(-380., self.origin+float(offset))
        if age > .43 and height >= _UPPER:
            self.motion, self.jumps, height = "idle", 0, _UPPER
        return height

    def _touching(self):
        i = self.index
        return (super()._touching() or
                (i in self.upper and self.raw.times[i] not in self.stopped
                 and abs(self.height+self.cues[i-1]["rope"]-94) <= 40))
