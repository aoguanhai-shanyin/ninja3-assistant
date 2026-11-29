"""Supply the private portrait tensors for the candidate's WinML session."""
import argparse
import json
from pathlib import Path
import shutil

import cv2
import numpy as np
from tools.build.build_intelligence_portrait_batch import make_model


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("assets", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    catalog_path = args.assets / "intelligence-cards.json"
    entries = json.loads(catalog_path.read_text(encoding="utf-8"))["cards"]
    artwork = []
    details = []
    for entry in entries:
        source = args.assets.parent / entry["template"]
        bgr = cv2.imread(str(source))
        if bgr is None:
            raise FileNotFoundError(source)
        rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        if rgb.shape[0] < 175 or rgb.shape[1] < 135:
            raise ValueError(f"Portrait is smaller than the expected crop: {entry['id']}")
        artwork.append(rgb[40:105, 10:120])
        detail = np.zeros((86, 110, 3), dtype=np.uint8)
        detail[:65] = bgr[40:105, 10:120]
        detail[65:, :105] = bgr[154:175, 30:135]
        details.append(detail)
    images = np.stack(artwork).transpose(0, 3, 1, 2).astype(np.float64)
    args.destination.mkdir(parents=True, exist_ok=True)
    if not cv2.imwrite(str(args.destination / "intelligence-card-details.png"), np.vstack(details)):
        raise OSError("Could not write intelligence card details")
    for name, height in (("filters", 65), ("upper_filters", 30)):
        crop = images[:, :, :height, :]
        centered = crop - crop.mean(axis=(2, 3), keepdims=True)
        norm = np.sqrt((centered * centered).sum(axis=(1, 2, 3), keepdims=True))
        if not norm.all():
            raise ValueError("A catalog portrait has no usable color variation")
        (centered / norm).astype("<f4").tofile(args.destination / f"{name}.bin")
    (args.destination / "intelligence-portrait-batch.onnx").write_bytes(make_model(len(entries)).SerializeToString())
    shutil.copyfile(catalog_path, args.destination / catalog_path.name)


if __name__ == "__main__":
    main()
