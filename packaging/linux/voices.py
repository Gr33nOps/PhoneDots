"""Makes the Linux copies of the voice models: python packaging/linux/voices.py  (needs: pip install onnx)

The models are kept in half precision, which not every graphics card can calculate with. Here they calculate in full
precision; the numbers stay stored in half precision, so the files don't grow, and are widened while loading.
"""
from pathlib import Path
import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper

folder = Path(__file__).resolve().parents[2] / "app" / "voices"
HALF, FULL = TensorProto.FLOAT16, TensorProto.FLOAT


def widen(tensor):
    if tensor.data_type == HALF:
        tensor.CopyFrom(numpy_helper.from_array(numpy_helper.to_array(tensor).astype(np.float32), tensor.name))


for name in ("content", "voice"):
    model = onnx.load(folder / f"{name}.onnx")
    graph = model.graph
    casts = []
    for tensor in graph.initializer:
        if tensor.data_type != HALF:
            continue
        if len(tensor.raw_data) < 4096:
            widen(tensor)
            continue
        wide = tensor.name
        tensor.name += "_half"
        casts.append(helper.make_node("Cast", [tensor.name], [wide], name=wide + "_widen", to=FULL))
    for node in graph.node:
        for attribute in node.attribute:
            if attribute.type == onnx.AttributeProto.TENSOR:
                widen(attribute.t)
            if node.op_type == "Cast" and attribute.name == "to" and attribute.i == HALF:
                attribute.i = FULL
    nodes = casts + list(graph.node)
    del graph.node[:]
    graph.node.extend(nodes)
    del graph.value_info[:]
    onnx.checker.check_model(model)
    (folder / "linux").mkdir(exist_ok=True)
    onnx.save(model, folder / "linux" / f"{name}.onnx")
