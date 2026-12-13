"""Experimental offline approach checks. Never pass HP observations to the replay."""
import cv2
import numpy as np

from tools.replay.verify_rope_damage import DamageReplay, _FIRE, _FLASH, _STAR


def fire_fronts(frame, player_x, rope):
    """Measure leading edges facing the player. Exclude the central 96 px and HUD."""
    if frame.shape != (130, 320, 3):
        raise ValueError("Expected a 320 x 130 playfield crop")
    sign = 1 if player_x < 640 else -1
    cols = round(player_x/4) + sign*np.arange(12, 113)
    b, g, r = cv2.split(frame[:, cols].astype(np.int16))
    hot = (r > 225) & (g > 184) & (r+12 >= b)
    rows = np.arange(130)*4+62
    hot[(rows[:, None] < 140) & (np.abs(cols[None, :]*4-640) < 225)] = False
    hot[rows > 535] = False
    _, labels, stats, _ = cv2.connectedComponentsWithStats(hot.astype(np.uint8))
    result = []
    for j, (x, _, w, h, area) in enumerate(stats[1:], 1):
        if w < 20 or w < 2*h or area < 60:
            continue
        ys, xs = np.where(labels == j)
        if (r[ys, xs] > b[ys, xs]+36).sum() < 14:
            continue
        y = np.median(ys[xs < x+6])*4+62
        result.append((48+int(x)*4, float(y-rope)))
    return result


def projected_rows(rec, fronts, repeated=None):
    """Predict height and crossing fraction within 120 ms of advancing renders."""
    if len(fronts) != len(rec.times):
        raise ValueError("Fire fronts must align with the archived samples")
    levels = [[] for _ in fronts]
    for first, last in rec.spans:
        # A duplicated SDK image is not another step of enemy movement. Do not
        # bridge a missing observation or more than 250 ms without a render.
        indices = [first] + [i for i in range(first+1, last+1) if repeated is None or not repeated[i]]
        for n, i in enumerate(indices[1:-1], 1):
            k = indices[n-1]
            if rec.times[i]-rec.times[k] > .25:
                continue
            dt = rec.times[i]-rec.times[i-1]
            for x, y in fronts[i]:
                # At 48 px the front may already have passed behind the masked column.
                if not 48 < x <= 168:
                    continue
                matches = [(abs(px-x-1500*dt)+abs(py-y), px, py) for px, py in fronts[k]
                           if max(12, 300*dt, abs(py-y)) < px-x < 2250*dt and abs(py-y) <= 64]
                if not matches:
                    continue
                _, px, py = min(matches)
                eta = x*dt/(px-x)
                age = 0.
                for m in range(n+1, len(indices)):
                    j = indices[m]
                    step = rec.times[j]-rec.times[j-1]
                    if rec.times[j]-rec.times[indices[m-1]] > .25 or age+step > .120001:
                        break
                    if age+step >= eta:
                        levels[j].append((y+(y-py)*x/(px-x), (eta-age)/step))
                        break
                    age += step
    return levels


def _incoming(rec, first, i, box):
    kind, x, y, w, _ = box
    if kind not in (_STAR, _FLASH, _FIRE):
        return True
    for j in range(max(first, i-3), i):
        dt = rec.times[i]-rec.times[j]
        if dt > .25:
            continue
        for k, px, py, pw, _ in rec.frames[j]:
            if k != kind or abs(py-y) > 100:
                continue
            if kind == _FLASH:
                # An outgoing beam can widen past the player while its far edge recedes.
                if px > pw*.5 and px+.5*pw > x+.5*w+12:
                    return True
                continue
            expected = dt*(960 if kind == _STAR else 1500)
            if not max(12, .25*expected) < px-x < 2*expected+.4*w:
                continue
            # Do not join two unrelated bursts across a gap.
            if kind == _FIRE and i-j > 1 and not any(
                    kk == kind and x < sx < px and abs(sy-y) <= 100
                    for t in range(j+1, i) for kk, sx, sy, _, _ in rec.frames[t]):
                continue
            return True
    return False


class ApproachReplay(DamageReplay):
    def __init__(self, recording, bands, fronts, stopped=(), repeated=None):
        super().__init__(recording, bands, stopped)
        self.arrivals = projected_rows(recording, fronts, repeated)
        for first, last in recording.spans:
            for i in range(first, last+1):
                self.recording.frames[i] = [box for box in self.recording.frames[i]
                                            if _incoming(recording, first, i, box)]

    def _front_contact(self):
        return any(abs(y-(self.start_y+fraction*(self.height-self.start_y))) <= 40
                   for y, fraction in self.arrivals[self.index])

    def _touching(self):
        i = self.index
        if self.raw.times[i] in self.stopped:
            return False
        repeated = self.raw.frames[i] and self.raw.frames[i-1] == self.raw.frames[i]
        return self._front_contact() or (not repeated and super()._touching())
