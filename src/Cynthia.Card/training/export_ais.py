"""Export the evaluated actor to the CPU FP32 inference contract."""
import argparse
import hashlib
import json
from pathlib import Path

import numpy as np
import torch

from model import EntityNet


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def load_actor(checkpoint):
    saved = torch.load(checkpoint, map_location="cpu", weights_only=True)
    signature = saved["signature"]
    actor = EntityNet(len(signature["ids"]) + 1).eval().requires_grad_(False)
    # The evaluated actor is BF16; widen those exact weights to FP32 on CPU.
    actor.load_state_dict(saved["state"])
    return actor, signature


def example(batch, entities, actions, vocab):
    rng = np.random.default_rng(123)
    x = rng.normal(size=(batch, entities, 64)).astype(np.float32)
    x[..., 0] = rng.integers(0, vocab, size=x.shape[:2])
    x[..., 1] = rng.integers(0, 24, size=x.shape[:2])
    x[..., 2] = 1
    y = rng.normal(size=(batch, actions, 8)).astype(np.float32)
    y[..., 0] = rng.integers(0, entities, size=y.shape[:2])
    y[..., 1] = 1
    if entities > 1:
        x[:, -1] = 0
    if actions > 1:
        y[:, -1] = 0
    return x, y


def infer(actor, entities, actions):
    with torch.inference_mode():
        log_probs, value = actor(torch.from_numpy(entities), torch.from_numpy(actions))
    return log_probs.numpy(), value.numpy()


def export(checkpoint, output):
    import onnx
    import onnxruntime as ort

    actor, signature = load_actor(checkpoint)
    vocab = actor.card.num_embeddings
    x, y = example(2, 19, 11, vocab)
    output.parent.mkdir(parents=True, exist_ok=True)
    temporary = output.with_suffix(output.suffix + ".tmp")
    try:
        torch.onnx.export(
            actor, (torch.from_numpy(x), torch.from_numpy(y)), temporary,
            input_names=["entities", "actions"], output_names=["log_probs", "value"],
            dynamic_axes={"entities": {0: "B", 1: "E"}, "actions": {0: "B", 1: "A"},
                          "log_probs": {0: "B", 1: "A"}, "value": {0: "B"}},
            opset_version=17, dynamo=False, external_data=False,
        )
        model = onnx.load(temporary)
        onnx.helper.set_model_props(model, {
            "checkpoint_sha256": sha256(checkpoint),
            "actor_weights": "state",
            "signature": json.dumps(signature, ensure_ascii=False, separators=(",", ":")),
        })
        onnx.checker.check_model(model, full_check=True)
        onnx.save(model, temporary, save_as_external_data=False)
        if any(t.data_type != onnx.TensorProto.FLOAT and t.data_type != onnx.TensorProto.INT64
               for t in model.graph.initializer):
            raise ValueError("Unexpected initializer type in FP32 model")
        session = ort.InferenceSession(str(temporary), providers=["CPUExecutionProvider"])
        checks = []
        for b, e, a in ((1, 1, 1), (1, 37, 17), (2, 19, 11), (3, 63, 31), (1, 121, 71)):
            x, y = example(b, e, a, vocab)
            expected_lp, expected_value = infer(actor, x, y)
            lp, value = session.run(None, {"entities": x, "actions": y})
            np.testing.assert_allclose(lp, expected_lp, atol=1e-4, rtol=1e-5)
            np.testing.assert_allclose(value, expected_value, atol=1e-5, rtol=1e-5)
            np.testing.assert_array_equal(lp.argmax(axis=1), expected_lp.argmax(axis=1))
            legal = y[..., 1] != 0
            checks.append({"shape": [b, e, a], "max_log_prob_error": float(np.max(np.abs(lp[legal] - expected_lp[legal]))),
                           "max_value_error": float(np.max(np.abs(value - expected_value)))})
        temporary.replace(output)
    finally:
        temporary.unlink(missing_ok=True)
    print(json.dumps({"checkpoint_sha256": sha256(checkpoint), "model_sha256": sha256(output),
                      "model_bytes": output.stat().st_size, "checks": checks}, indent=2))


def compare(checkpoint, samples):
    actor, _ = load_actor(checkpoint)
    max_log_prob_error = max_probability_error = max_value_error = 0.0
    log_prob_error_sum = value_error_sum = 0.0
    states = legal_actions = matching_actions = 0
    mismatches = []
    with samples.open("r", encoding="utf-8-sig") as stream:
        for line_number, line in enumerate(stream, 1):
            row = json.loads(line)
            x = np.asarray(row["entities"], dtype=np.float32).reshape(1, -1, 64)
            y = np.asarray(row["actions"], dtype=np.float32).reshape(1, -1, 8)
            actual_lp = np.asarray(row["log_probs"], dtype=np.float32).reshape(1, -1)
            actual_value = np.float32(row["value"])
            if not x.shape[1] or not y.shape[1] or actual_lp.shape[1] != y.shape[1]:
                raise ValueError(f"Invalid observation or result shape on line {line_number}")
            legal = y[..., 1] != 0
            if (not legal.any() or not np.isfinite(actual_lp[legal]).all()
                    or not np.isneginf(actual_lp[~legal]).all() or not np.isfinite(actual_value)):
                raise ValueError(f"Invalid reported log probabilities or value on line {line_number}")
            actual_action = row["action"]
            if actual_action != int(actual_lp.argmax(axis=1)[0]):
                raise ValueError(f"Reported action disagrees with argmax on line {line_number}")
            lp, value = infer(actor, x, y)
            if (not np.isfinite(lp[legal]).all() or not np.isneginf(lp[~legal]).all()
                    or not np.isfinite(value).all()):
                raise ValueError(f"Invalid PyTorch result on line {line_number}")
            log_errors = np.abs(lp[legal] - actual_lp[legal])
            prob_errors = np.abs(np.exp(lp[legal]) - np.exp(actual_lp[legal]))
            value_error = float(abs(value[0] - actual_value))
            max_log_prob_error = max(max_log_prob_error, float(log_errors.max()))
            max_probability_error = max(max_probability_error, float(prob_errors.max()))
            max_value_error = max(max_value_error, value_error)
            log_prob_error_sum += float(log_errors.sum(dtype=np.float64))
            value_error_sum += value_error
            states += 1
            legal_actions += int(legal.sum())
            expected_action = int(lp.argmax(axis=1)[0])
            matching_actions += int(expected_action == actual_action)
            if expected_action != actual_action:
                mismatches.append({"line": line_number, "pytorch_action": expected_action,
                                   "reported_action": actual_action,
                                   "pytorch_log_prob_gap": float(lp[0, expected_action] - lp[0, actual_action]),
                                   "reported_log_prob_gap": float(actual_lp[0, actual_action] - actual_lp[0, expected_action])})
    if not states:
        raise ValueError("No alignment samples")
    print(json.dumps({"checkpoint_sha256": sha256(checkpoint), "samples_sha256": sha256(samples),
                      "states": states, "legal_actions": legal_actions,
                      "matching_actions": matching_actions, "action_match_rate": matching_actions / states,
                      "max_log_prob_error": max_log_prob_error,
                      "mean_log_prob_error": log_prob_error_sum / legal_actions,
                      "max_probability_error": max_probability_error,
                      "max_value_error": max_value_error, "mean_value_error": value_error_sum / states,
                      "action_mismatches": mismatches}, indent=2))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    command = parser.add_subparsers(dest="command", required=True)
    export_parser = command.add_parser("export")
    export_parser.add_argument("checkpoint", type=Path)
    export_parser.add_argument("output", type=Path)
    compare_parser = command.add_parser("compare")
    compare_parser.add_argument("checkpoint", type=Path)
    compare_parser.add_argument("samples", type=Path)
    args = parser.parse_args()
    torch.set_num_threads(2)
    if args.command == "export":
        export(args.checkpoint, args.output)
    else:
        compare(args.checkpoint, args.samples)


if __name__ == "__main__":
    main()
