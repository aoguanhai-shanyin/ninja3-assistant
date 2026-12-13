"""Conservative horizontal corroboration during a player detector dropout."""
import cv2
import numpy as np


def aura_near(strip, x):
    """Check the magenta halo around an established x. No bar, vertical pose or HP output."""
    center = round(x/4)
    # Exclude the status icons, buttons and header. Ignore the yellow/orange bar.
    crop = strip[25:126, max(47, center-14):min(283, center+15)]
    if crop.size == 0:
        return False
    b, g, r = cv2.split(crop.astype(np.int16))
    pink = (r > 85) & (r > g+24) & (b > g+10)
    if not 30 <= pink.sum() <= 400:
        return False
    # A narrow streak on one side is not enough to hold an anchor.
    return np.count_nonzero(pink.sum(axis=1) >= 3) >= 4 and abs(np.where(pink)[1].mean()-14) <= 7


class HorizontalAnchor:
    """Renew only an established horizontal position, never create a player from an effect."""

    def __init__(self):
        self.last = self.support = None

    def confirm(self, t, strip, px, measured_at):
        if self.last is None or self.last[0] != measured_at or t-self.last[1] > .25:
            self.support = None
        nearby = aura_near(strip, px)
        if nearby and self.last and self.last[0] == measured_at and t-self.last[1] <= .10 and self.last[2]:
            self.support = t
        self.last = measured_at, t, nearby
        return self.support is not None and t-self.support <= 1 and t-measured_at <= 6
