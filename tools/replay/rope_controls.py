"""Identify non-playable cut-ins that keep the timer visible but hide the controls."""
import cv2


def controls_visible(frame):
    """Look for either white arrow on the dark bottom control discs at 720p."""
    if frame.shape != (720, 1280, 3):
        raise ValueError("Expected a 1280x720 BGR recording")
    for x in (190, 1090):
        mask = cv2.inRange(frame[595:660, x-33:x+33], (175, 175, 175), (255, 255, 255))
        stem = cv2.countNonZero(mask[9:56, 29:37])
        if stem >= 240 and 680 <= cv2.countNonZero(mask) <= 2200:
            return True
    return False


def hidden_controls(samples):
    """Require an abrupt loss of controls and active slots. Never bridge a gap or a relay."""
    previous = armed = None
    missed = restored = 0
    for index, t, visible, signal in samples:
        if previous is not None:
            frame, last = previous
            if index <= frame or t <= last:
                raise ValueError("Unordered controls")
            if frame+1 != index or t-last > .25:
                armed = None
                missed = restored = 0
        previous = index, t
        # A single bright frame in the animation can look like an arrow.
        if missed >= 2 and armed is not None and t-armed <= 8 and signal["clock"] and not signal["slots"]:
            restored = restored+1 if visible else 0
            if restored < 2:
                yield index
                continue
        if visible or signal["slots"] or not signal["clock"]:
            missed = restored = 0
            armed = t if visible and len(signal["slots"]) >= 2 and signal["clock"] else None
        elif armed is not None and t-armed <= 8:
            missed += 1
            if missed >= 2:
                yield index
        else:
            missed = restored = 0
            armed = None
