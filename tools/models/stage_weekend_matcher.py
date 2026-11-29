"""Stage the weekend template model and its local private weights."""
import argparse
import json
from pathlib import Path

import cv2
import numpy as np
import onnx
from ninja3_assistant.vision.template_match import build_model


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("assets", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    catalog = json.loads(Path(__file__).with_name("weekend_templates.json").read_text(encoding="utf-8"))
    source = args.assets / "template-match.onnx"
    model = onnx.load(source, load_external_data=False) if source.is_file() else build_model()
    graph = model.graph
    initializers = {tensor.name: tuple(tensor.dims) for tensor in graph.initializer}
    order, rois, templates = {}, [], []
    args.destination.mkdir(parents=True, exist_ok=True)
    for i, (name, filename, box, threshold, *location_scale) in enumerate(catalog):
        scale = location_scale[0] if location_scale else 1
        key = (tuple(box), scale)
        group = order.get(key)
        if group is None:
            group = order[key] = len(rois)
            size = [round(box[2] * scale), round(box[3] * scale)]
            rois.append({"box": box, "size": size})
        kernel = f"t{i}_kernel"
        _, _, height, width = initializers[kernel]
        image = cv2.imread(str(args.assets / filename), cv2.IMREAD_GRAYSCALE)
        if image is None:
            raise FileNotFoundError(filename)
        if image.shape != (height, width):
            image = cv2.resize(image, (width, height), interpolation=cv2.INTER_AREA)
        pixels = image.astype(np.float32) / 255
        centered = pixels - pixels.mean()
        energy = (centered * centered).sum()
        if energy <= 0:
            raise ValueError(f"Template has no usable contrast: {filename}")
        centered.astype("<f4", copy=False).tofile(args.destination / f"{kernel}.bin")
        np.array([energy], dtype="<f4").tofile(args.destination / f"t{i}_energy.bin")
        templates.append({"name": name, "box": box, "threshold": threshold, "scale": scale,
                          "locate": bool(location_scale), "height": height, "width": width})
    expected = [(f"r{i}_roi", [1, 1, *reversed(roi["size"])]) for i, roi in enumerate(rois)]
    actual = [(node.name, [dim.dim_value for dim in node.type.tensor_type.shape.dim]) for node in graph.input]
    if actual != expected:
        raise ValueError("Weekend model inputs do not match the template catalog")
    (args.destination / source.name).write_bytes(model.SerializeToString())
    (args.destination / "weekend-matcher.json").write_text(
        json.dumps({"version": 1, "regions": rois, "templates": templates}, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
