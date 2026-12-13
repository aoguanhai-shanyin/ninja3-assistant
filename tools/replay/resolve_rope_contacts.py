"""Classify recorded collisions from the original keys and matched controls, before reading HP labels."""
from copy import copy
from dataclasses import asdict

import numpy as np

from tools.replay.rope_protection import ProtectionTracker
from tools.replay.verify_rope_contacts import ContactReplay
from tools.replay.verify_rope_damage import _FLASH, _STAR, compact_crossing, resumed_crossing


def protection_states(rec, cues, evidence):
    """Bind by worker, capture index and QPC. Process skill taps even inside omitted scenes."""
    if evidence["worker_sha256"] != rec.digest:
        raise ValueError("Protection cues belong to another fight")
    if not np.array_equal(rec.times, [row["t"] for row in cues]):
        raise ValueError("Camera samples are misaligned")
    casts = evidence["presses"]
    if any(a[0] > b[0] for a, b in zip(casts, casts[1:])):
        raise ValueError("Out-of-order casts")
    tracker = ProtectionTracker()
    index = action = 0
    states = []
    px = -1000
    for frame, t, signal in evidence["rows"]:
        if index == len(cues):
            break
        sample = cues[index]
        present = frame == sample["idx"]
        if present:
            if t != sample["t"]:
                raise ValueError("Mismatched frame time")
            px = sample["px"]
        first = action
        while action < len(casts) and casts[action][0] <= t:
            action += 1
        current = tracker.observe(t, px, signal, casts[first:action])
        if present:
            states.append(current)
            index += 1
    if index != len(cues):
        raise ValueError("Incomplete camera coverage")
    return states


def _uncertain_geometry(arena):
    """Veto unsupported extrapolations without using the observed player height."""
    i = arena.index-1
    raw = arena.raw
    first = raw.spans[arena.segment][0]
    if resumed_crossing(raw, first, i, arena.poses):
        # When the first fresh image still shows the same projectile ahead,
        # the whole stalled wall interval cannot count as its flight.
        j = i
        while j > first and raw.frames[j-1] == raw.frames[i]:
            j -= 1
        crossing = [obj for obj in raw.frames[i] if compact_crossing(
            [obj], raw.times[i+1]-raw.times[j], arena.height, arena.height, previous=raw.frames[j-1])]
        if crossing and all(any(k == _STAR and 48 < nx < x and abs(ny-y) < h/2 and abs(nw-w) < w/3
                                for k, nx, ny, nw, _ in raw.frames[i+1]) for _, x, y, w, h in crossing):
            return "still_ahead"
    nearby = [o for o in arena.recording.frames[i] if o[0] == _STAR and 0 < o[1] < 96
              and min(arena.start_y, arena.height)-60 <= o[2] <= max(arena.start_y, arena.height)+60]
    if nearby and all(w < 60 and h < 40 for _, _, _, w, h in nearby):
        if i > first and not any(k == _STAR and px > x+12 and abs(py-y) < h
                                 for _, x, y, _, h in nearby for k, px, py, _, _ in raw.frames[i-1]):
            return "small_untracked"
    return ""


def classify(arena, state):
    """Keep interception and cast uncertainty distinct from actual HP changes."""
    if state.casting:
        return "cut_in"
    if state.shield:
        return "shield"
    # Do not suppress a separate inbound attack just because a skill was used.
    i = arena.index-1
    incoming = compact_crossing(arena.recording.frames[i], arena.raw.times[i+1]-arena.raw.times[i],
                                arena.start_y, arena.height)
    if not incoming and not arena._front_contact() and arena.index not in arena.upper:
        band = [y for y in arena.bands[i] if abs(y-arena.start_y) <= 32]
        beam = any(k == _FLASH and w >= 2*h for k, _, _, w, h in arena.recording.frames[i+1])
        if (state.effect in ("gold", "cut_in") and band) or (state.effect == "beam" and beam):
            return "skill_effect"
        if band and all(abs(y-arena.height) > 40 and (y-arena.height)*(y-arena.start_y) > 0 for y in band):
            return "departing_band"
    if state.short_guard:
        return "release_window"
    return _uncertain_geometry(arena) or "exposed"


class ExposureReplay(ContactReplay):
    """Score exposure on recorded scenes. Interceptions must not start a hit cooldown."""

    def __init__(self, recording, bands, fronts, clock, cues, evidence):
        super().__init__(recording, bands, fronts, clock, cues)
        self.states = protection_states(recording, cues, evidence)

    def _touching(self):
        if not super()._touching():
            return False
        # Do not give a policy free immunity for an unverified release window.
        return classify(self, self.states[self.index-1]) in ("exposed", "release_window")


def resolve(recording, bands, fronts, clock, cues, evidence):
    modes = {}
    for mode in ("original", "wait", "swapped"):
        rec = copy(recording)
        if mode == "swapped":
            rec.actions = np.where(rec.actions == 0, 0, 3-rec.actions)
        # Keep the original contacts for audit, including those that used to
        # mask an independent approach during the hit cooldown.
        raw = ContactReplay(rec, bands, fronts, clock, cues)
        scored = ExposureReplay(rec, bands, fronts, clock, cues, evidence)
        contacts = {}
        for arena in (raw, scored):
            arena.reset()
            while not arena.done:
                count = len(arena.contacts)
                arena.step(0 if mode == "wait" else "original")
                if len(arena.contacts) == count:
                    continue
                i = arena.index
                state = scored.states[i-1]  # Never infer protection from the impact image.
                row = contacts.setdefault(i, dict(frame=cues[i]["idx"], time=arena.contacts[-1],
                    decision=classify(arena, state), state=asdict(state), raw=False, scored=False))
                row["raw" if arena is raw else "scored"] = True
        modes[mode] = [contacts[i] for i in sorted(contacts)]
    return modes
