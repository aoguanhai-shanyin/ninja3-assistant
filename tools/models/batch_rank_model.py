"""Export a single inference for the six cards of a bounty board."""
import argparse
from pathlib import Path

import onnx


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    model = onnx.load(args.source)
    graph = model.graph
    source, = graph.input
    result, = graph.output
    dimensions = source.type.tensor_type.shape.dim
    if [d.dim_value for d in dimensions] != [1, 1, 75, 110]:
        raise ValueError("Unexpected S badge model input")
    if [(op.domain, op.version) for op in model.opset_import] != [("", 13)]:
        raise ValueError("Unexpected S badge model opset")
    reduction, = [node for node in graph.node if node.op_type == "ReduceMin"]
    if list(reduction.input) != ["distance"] or list(reduction.output) != [result.name]:
        raise ValueError("Unexpected S badge model output")
    dimensions[0].dim_value = 6
    result.type.tensor_type.shape.dim.add().dim_value = 6
    reduction.attribute.append(onnx.helper.make_attribute("axes", [1, 2, 3]))
    onnx.checker.check_model(model)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    onnx.save(model, args.output)


if __name__ == "__main__":
    main()
