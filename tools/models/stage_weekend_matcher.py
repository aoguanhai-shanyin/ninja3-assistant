"""Stage the weekend template model and its local private weights."""
import argparse
import json
from pathlib import Path

import cv2
import numpy as np
import onnx
from ninja3_assistant.vision.template_match import Template, build_model


# A race may finish with the HUD still visible. Keep every higher priority
# exit marker and all five obstacle maps in the in-race graph.
RACE_TEMPLATES = {
    'finish', 'result', 'spectate-back', 'summary-return',
    'race-marker-current', 'race-distance', 'race-effect',
    'spike', 'spike-needle', 'gate', 'plant', 'bomb',
}


def stage(assets, destination, catalog, model):
    graph = model.graph
    initializers = {tensor.name: tuple(tensor.dims) for tensor in graph.initializer}
    order, rois, templates = {}, [], []
    destination.mkdir(parents=True, exist_ok=True)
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
        image = cv2.imread(str(assets / filename), cv2.IMREAD_GRAYSCALE)
        if image is None:
            raise FileNotFoundError(filename)
        if image.shape != (height, width):
            image = cv2.resize(image, (width, height), interpolation=cv2.INTER_AREA)
        pixels = image.astype(np.float32) / 255
        centered = pixels - pixels.mean()
        energy = (centered * centered).sum()
        if energy <= 0:
            raise ValueError(f"Template has no usable contrast: {filename}")
        centered.astype("<f4", copy=False).tofile(destination / f"{kernel}.bin")
        np.array([energy], dtype="<f4").tofile(destination / f"t{i}_energy.bin")
        templates.append({"name": name, "box": box, "threshold": threshold, "scale": scale,
                          "locate": bool(location_scale), "height": height, "width": width})
    expected = [(f"r{i}_roi", [1, 1, *reversed(roi["size"])]) for i, roi in enumerate(rois)]
    actual = [(node.name, [dim.dim_value for dim in node.type.tensor_type.shape.dim]) for node in graph.input]
    if actual != expected:
        raise ValueError("Weekend model inputs do not match the template catalog")
    (destination / "template-match.onnx").write_bytes(model.SerializeToString())
    (destination / "weekend-matcher.json").write_text(
        json.dumps({"version": 1, "regions": rois, "templates": templates}, indent=2), encoding="utf-8")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("assets", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    catalog = json.loads(Path(__file__).with_name("weekend_templates.json").read_text(encoding="utf-8"))
    source = args.assets / "template-match.onnx"
    model = onnx.load(source, load_external_data=False) if source.is_file() else build_model()
    stage(args.assets, args.destination, catalog, model)

    profiles = json.loads(Path(__file__).with_name("weekend_activity_templates.json").read_text(encoding="utf-8"))
    racing = [entry for entry in catalog if entry[0] in RACE_TEMPLATES]
    if {entry[0] for entry in racing} != RACE_TEMPLATES:
        raise ValueError("Missing weekend race control or obstacle template")
    destinations = [(args.destination.parent / name, entries) for name, entries in profiles.items()]
    destinations.append((args.destination / "racing", racing))
    for destination, entries in destinations:
        # The shared graph format has a page-scores output and separate location maps.
        templates = [Template(name, asset, tuple(box), threshold, region_scale=scale[0] if scale else 1,
                              locate=bool(scale)) for name, asset, box, threshold, *scale in entries]
        stage(args.assets, destination, entries, build_model(templates))


if __name__ == "__main__":
    main()
