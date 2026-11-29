"""Stage the local Hayabusa formation bank in row-major little-endian form."""
import argparse
from pathlib import Path
import shutil

import numpy as np


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("assets", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    with np.load(args.assets / "hayabusa-boards.npz", allow_pickle=False) as bank:
        features = np.asarray(bank["features"], dtype="<f4")
        labels = np.asarray(bank["labels"], dtype="<i4")
        sequences = np.asarray(bank["sequences"], dtype="<i4")
        progress = np.asarray(bank["progress"], dtype="<f4")
    if features.ndim != 2 or features.shape[1] != 500 or not np.isfinite(features).all() or not (
        len(features) == len(labels) == len(sequences) == len(progress)
    ):
        raise ValueError("Invalid Hayabusa formation bank")
    args.destination.mkdir(parents=True, exist_ok=True)
    with (args.destination / "hayabusa-boards.bin").open("wb") as stream:
        np.array([1, len(features)], dtype="<i4").tofile(stream)
        labels.tofile(stream)
        sequences.tofile(stream)
        progress.tofile(stream)
        features.tofile(stream)
    shutil.copyfile(args.assets / "hayabusa-boards.json", args.destination / "hayabusa-boards.json")


if __name__ == "__main__":
    main()
