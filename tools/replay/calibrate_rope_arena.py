"""Physical key replay against archived hit cues. No policy, device, or optimizer is loaded."""
import argparse
import hashlib
import json
from pathlib import Path

import numpy as np

from ninja3_assistant.combat.hayabusa.rope_reference import Recording, ReferenceArena


def pair_events(flashes, contacts, tolerance=.25):
    """Maximize chronological one-to-one matches, then minimize absolute timing error."""
    # A missing cue or a spurious contact must not shift every subsequent pairing.
    row = [(0., []) for _ in range(len(contacts)+1)]
    for flash in flashes:
        previous, row = row, [(0., [])]
        for j, contact in enumerate(contacts):
            choices = [row[-1], previous[j+1]]
            delta = float(contact-flash)
            if abs(delta) <= tolerance:
                cost, pairs = previous[j]
                choices.append((cost + abs(delta), [*pairs, (float(flash), float(contact))]))
            row.append(min(choices, key=lambda v: (-len(v[1]), v[0])))
    return row[-1][1]


def compare(rec, mode, sweep):
    arena = ReferenceArena(rec, sweep=sweep)
    arena.reset()
    while not arena.done:
        arena.step("original" if mode == "original" else 0)
    errors = [abs(y-rec.body[i]) for i, y, _ in arena.poses if rec.direct[i]]
    segments = []
    for first, last in rec.spans:
        start, end = rec.times[first], rec.times[last]
        cues = [float(t) for t in rec.flashes if start <= t <= end]
        contacts = [t for t in arena.contacts if start <= t <= end]
        pairs = pair_events(cues, contacts)
        segments.append(dict(start=float(start), end=float(end), cues=cues, contacts=contacts,
                             pairs=pairs, strict_pairs=len(pair_events(cues, contacts, .1))))
    return dict(segments=segments, poses=len(errors), error_sum=float(sum(errors)))


def totals(results):
    segments = [s for r in results for s in r["segments"]]
    errors = [abs(a-b)*1000 for s in segments for a, b in s["pairs"]]
    contacts = sum(len(s["contacts"]) for s in segments)
    cues = sum(len(s["cues"]) for s in segments)
    poses = sum(r["poses"] for r in results)
    return dict(poses=poses, height_mae_px=sum(r["error_sum"] for r in results)/poses if poses else None,
                contacts=contacts, covered_cues=cues, pairs=len(errors),
                unmatched_contacts=contacts-len(errors), missed_cues=cues-len(errors),
                pairs_100ms=sum(s["strict_pairs"] for s in segments),
                median_error_ms=float(np.median(errors)) if errors else None,
                f1=2*len(errors)/(contacts+cues) if contacts+cues else None)


def evaluate(folder):
    fights, seen = [], set()
    for path in sorted(folder.glob("*.npz")):
        rec = Recording(path)
        if rec.digest in seen:
            raise ValueError(f"Repeated fight: {rec.run}")
        seen.add(rec.digest)
        results = {}
        for method in ("point", "sweep"):
            for mode in ("original", "wait"):
                results[f"{method}_{mode}"] = compare(rec, mode, method == "sweep")
        fights.append(dict(run=rec.run, worker_sha256=rec.digest, file_sha256=hashlib.sha256(path.read_bytes()).hexdigest(),
                           all_cues=len(rec.flashes), segments=len(rec.spans), frames=len(rec.times),
                           captured_seconds=rec.duration, results=results))
    if not fights:
        raise ValueError("No chronological recordings")
    summary = {key: totals([f["results"][key] for f in fights]) for key in fights[0]["results"]}
    all_cues = sum(f["all_cues"] for f in fights)
    covered = summary["point_original"]["covered_cues"]
    # This is only a consistency check against visual cues. Even complete agreement
    # would still need separate verification against health changes.
    return dict(kind="hit-cue-replay", all_cues=all_cues, uncovered_cues=all_cues-covered,
                summary=summary, fights=fights)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--reference", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    report = evaluate(args.reference)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, indent=2, allow_nan=False), encoding="utf8")
    print(json.dumps({k: v for k, v in report.items() if k != "fights"}, indent=2))


if __name__ == "__main__":
    main()
