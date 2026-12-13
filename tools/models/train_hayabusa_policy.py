"""Clone human taps, train PPO with interactive replay dynamics, and export a three-key ONNX actor."""

import argparse
import hashlib
import json
from pathlib import Path

import gymnasium as gym
import numpy as np
import onnx
import onnxruntime as ort
import stable_baselines3
import torch
from onnx import TensorProto, helper, numpy_helper
from stable_baselines3 import PPO
from stable_baselines3.common.callbacks import BaseCallback

from ninja3_assistant.combat.hayabusa.policy_features import (
    ACTION_NAMES,
    OBSERVATION_SIZE,
)
from ninja3_assistant.combat.hayabusa.policy_history import (
    HISTORY_SIZE,
    HistoryReplay,
    feature_version,
)


class ReplayGym(gym.Env):
    action_space = gym.spaces.Discrete(len(ACTION_NAMES))

    def __init__(self, simulator=None, size=OBSERVATION_SIZE):
        self.simulator = (
            HistoryReplay(simulator)
            if simulator is not None and size == HISTORY_SIZE
            else simulator
        )
        self.observation_space = gym.spaces.Box(
            -2.0, 2.5, shape=(size,), dtype=np.float32
        )

    def reset(self, *, seed=None, options=None):
        super().reset(seed=seed)
        if self.simulator is None:
            raise RuntimeError(
                "Behavior cloning has observations only; PPO requires an interactive environment"
            )
        return self.simulator.reset(seed=seed, options=options)

    def step(self, action):
        obs, reward, terminated, truncated, info = self.simulator.step(int(action))
        # SB3 reserves "episode" for Monitor's terminal reward/length dictionary.
        info = {**info}
        info["replay_episode"] = info.pop("episode")
        return obs, reward, terminated, truncated, info


def actor_parameters(policy):
    return torch.cat(
        [
            p.detach().cpu().flatten()
            for layer in (policy.mlp_extractor.policy_net, policy.action_net)
            for p in layer.parameters()
        ]
    )


def digest(tensor):
    return hashlib.sha256(tensor.numpy().tobytes()).hexdigest()


def write_report(path, report):
    path.write_text(
        json.dumps(report, ensure_ascii=False, indent=2, allow_nan=False),
        encoding="utf-8",
    )


def mlp_actor_graph(policy, size):
    """Build the standard SB3 Flatten -> tanh MLP -> categorical logits graph."""
    nodes, weights = [], []
    current = "observation"
    layers = [*policy.mlp_extractor.policy_net, policy.action_net]
    for index, layer in enumerate(layers):
        nxt = "logits" if index == len(layers) - 1 else f"h{index}"
        if isinstance(layer, torch.nn.Linear):
            w, b = f"weight{index}", f"bias{index}"
            weights.extend(
                [
                    numpy_helper.from_array(layer.weight.detach().cpu().numpy(), w),
                    numpy_helper.from_array(layer.bias.detach().cpu().numpy(), b),
                ]
            )
            nodes.append(helper.make_node("Gemm", [current, w, b], [nxt], transB=1))
        elif isinstance(layer, torch.nn.Tanh):
            nodes.append(helper.make_node("Tanh", [current], [nxt]))
        else:
            raise ValueError(f"Unsupported actor layer {type(layer).__name__}")
        current = nxt
    inp = helper.make_tensor_value_info(
        "observation", TensorProto.FLOAT, ["batch", size]
    )
    out = helper.make_tensor_value_info(
        "logits", TensorProto.FLOAT, ["batch", len(ACTION_NAMES)]
    )
    graph = helper.make_graph(nodes, "HayabusaPhysicalKeys", [inp], [out], weights)
    return helper.make_model(
        graph, opset_imports=[helper.make_opsetid("", 17)], ir_version=9
    )


def save_actor(model, base, observations):
    """Export the entire action distribution and verify it against the saved policy."""
    model.save(base.with_suffix(".zip"))
    policy = model.policy
    size = model.observation_space.shape[0]
    version = feature_version(size)
    build_graph = getattr(policy, "build_onnx_actor", None)
    exported = build_graph() if build_graph is not None else mlp_actor_graph(policy, size)
    metadata = {item.key: item.value for item in exported.metadata_props}
    metadata.update(feature_version=version, actions=",".join(ACTION_NAMES))
    helper.set_model_props(exported, metadata)
    onnx.checker.check_model(exported)
    path = base.with_suffix(".onnx")
    onnx.save(exported, path)
    options = ort.SessionOptions()
    options.intra_op_num_threads = 1
    session = ort.InferenceSession(
        str(path), sess_options=options, providers=["CPUExecutionProvider"]
    )
    logits = session.run(["logits"], {"observation": observations})[0]
    if logits.shape != (len(observations), len(ACTION_NAMES)) or not np.isfinite(logits).all():
        raise ValueError("Expected three finite ONNX logits per observation")
    reloaded = PPO.load(base.with_suffix(".zip"), device="cpu")
    with torch.no_grad():
        tensor = torch.as_tensor(observations)
        expected = reloaded.policy.get_distribution(tensor).distribution.probs
        error = (
            torch.abs(torch.softmax(torch.from_numpy(logits), dim=1) - expected)
            .max()
            .item()
        )
    if not np.isfinite(error) or error > 1e-5 or not np.array_equal(
        np.argmax(logits, axis=1), reloaded.predict(observations, deterministic=True)[0]
    ):
        raise ValueError(
            f"ONNX actions differ from the reloaded PPO checkpoint: {error}"
        )
    manifest = {
        "onnx": str(path),
        "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
        "zip_sha256": hashlib.sha256(base.with_suffix(".zip").read_bytes()).hexdigest(),
        "actor_sha256": digest(actor_parameters(policy)),
        "feature_version": version,
        "actions": ACTION_NAMES,
        "parity_observations": len(observations),
        "max_probability_error": error,
    }
    write_report(base.with_suffix(".manifest.json"), manifest)
    return manifest


def demonstrations(path):
    with np.load(path, allow_pickle=False) as dataset:
        x, y, groups = dataset["features"], dataset["actions"], dataset["groups"]
        if (
            x.ndim != 2
            or x.shape[1] not in (OBSERVATION_SIZE, HISTORY_SIZE)
            or str(dataset["feature_version"]) != feature_version(x.shape[1])
        ):
            raise ValueError("Demonstration feature version differs from runtime")
    if len(x) != len(y) or len(groups) != len(y) or not np.isfinite(x).all():
        raise ValueError("Invalid demonstration observation shape or nonfinite values")
    if (
        not np.issubdtype(y.dtype, np.integer)
        or not np.isin(y, range(len(ACTION_NAMES))).all()
    ):
        raise ValueError("Demonstrations must contain discrete physical action indices")
    return x.astype(np.float32), y.astype(np.int64), groups


def score_teacher(model, x, y, groups, heldout):
    """Physical-key precision and recall in the labeled 15 Hz decision bins."""
    report = {}
    for board in [*heldout, "all"]:
        selected = np.isin(groups, heldout) if board == "all" else groups == board
        prediction = model.predict(x[selected], deterministic=True)[0]
        matrix = np.zeros((3, 3), dtype=int)
        np.add.at(matrix, (y[selected], prediction), 1)
        report[board] = {
            "confusion_truth_rows": matrix.tolist(),
            "keys": {
                name: {
                    "actual": int(matrix[i].sum()),
                    "predicted": int(matrix[:, i].sum()),
                    "matched": int(matrix[i, i]),
                    "precision": float(matrix[i, i] / max(1, matrix[:, i].sum())),
                    "recall": float(matrix[i, i] / max(1, matrix[i].sum())),
                }
                for i, name in enumerate(ACTION_NAMES)
            },
        }
    return report


def clone(args):
    x, y, groups = demonstrations(args.demonstrations)
    heldout = args.holdout_board.split(",")
    if set(heldout) - set(groups):
        raise ValueError("A requested human board is missing from the dataset")
    train = ~np.isin(groups, heldout)
    if train.all() or not train.any():
        raise ValueError(
            "Choose a holdout board with examples and at least one other training board"
        )
    model = PPO(
        "MlpPolicy",
        ReplayGym(size=x.shape[1]),
        n_steps=args.rollout_steps,
        batch_size=args.batch_size,
        learning_rate=0.0003,
        n_epochs=5,
        ent_coef=0.005,
        seed=args.seed,
        device="cpu",
    )
    rng = np.random.default_rng(args.seed)
    policy = model.policy
    parameters = [
        *policy.mlp_extractor.policy_net.parameters(),
        *policy.action_net.parameters(),
    ]
    optimizer = torch.optim.Adam(parameters, lr=0.001)
    inputs, actions = torch.from_numpy(x), torch.from_numpy(y)
    weights = torch.as_tensor(
        1 / np.sqrt(np.maximum(1, np.bincount(y[train], minlength=3))),
        dtype=torch.float32,
    )
    losses = []
    for _ in range(args.epochs):
        batch_losses = []
        perm = rng.permutation(np.flatnonzero(train))
        for start in range(0, len(perm), args.batch_size):
            ids = perm[start : start + args.batch_size]
            dist = policy.get_distribution(inputs[ids]).distribution
            loss = torch.nn.functional.nll_loss(
                dist.logits, actions[ids], weight=weights
            )
            optimizer.zero_grad()
            loss.backward()
            optimizer.step()
            batch_losses.append(loss.item())
        losses.append(float(np.mean(batch_losses)))
    board_report = score_teacher(model, x, y, groups, heldout)
    args.output.mkdir(parents=True, exist_ok=True)
    report = {
        "method": "behavior cloning",
        "feature_version": feature_version(x.shape[1]),
        "physical_keys": ACTION_NAMES,
        "training_rows": int(train.sum()),
        "training_class_counts": np.bincount(y[train], minlength=3).tolist(),
        "holdout_board": args.holdout_board,
        "holdout_confusion_truth_rows": board_report["all"]["confusion_truth_rows"],
        "heldout_teacher": board_report,
        "loss_by_epoch": losses,
        "seed": args.seed,
        "checkpoint": save_actor(model, args.output / "bc", x[~train]),
    }
    write_report(args.output / "bc-report.json", report)
    return report


class RolloutAudit(BaseCallback):
    def __init__(self, teacher=None, checkpoint_directory=None, checkpoint_every=0):
        super().__init__()
        self.rollouts = []
        self.teacher = teacher
        self.teacher_losses = []
        self.checkpoint_directory = checkpoint_directory
        self.checkpoint_every = checkpoint_every

    def _after_ppo_update(self):
        # Called between rollouts so the policy that samples new actions matches
        # every stored rollout log-probability. Actual rewards stay in PPO only.
        if self.teacher is None or not self.rollouts:
            return
        x, labels, per_key, rng = self.teacher
        policy = self.model.policy
        per_class = max(1, self.model.batch_size // len(ACTION_NAMES))
        losses = []
        for _ in range(self.model.n_epochs):
            ids = np.concatenate([rng.choice(group, per_class) for group in per_key])
            dist = policy.get_distribution(x[ids]).distribution
            loss = torch.nn.functional.nll_loss(dist.logits, labels[ids])
            policy.optimizer.zero_grad()
            loss.backward()
            torch.nn.utils.clip_grad_norm_(
                policy.parameters(), self.model.max_grad_norm
            )
            policy.optimizer.step()
            losses.append(loss.item())
        self.teacher_losses.append(float(np.mean(losses)))

    def _on_rollout_start(self):
        self._after_ppo_update()
        steps = self.model.num_timesteps
        if self.checkpoint_every and steps and steps % self.checkpoint_every == 0:
            # Save only; constructing or reloading a policy here would reseed sampling.
            self.checkpoint_directory.mkdir(parents=True, exist_ok=True)
            self.model.save(self.checkpoint_directory / f"step-{steps:06d}.zip")

    def _on_training_end(self):
        self._after_ppo_update()

    def _on_step(self):
        return True

    def _on_rollout_end(self):
        buffer = self.model.rollout_buffer
        actions = buffer.actions.astype(int).reshape(-1)
        self.rollouts.append(
            dict(
                steps=int(len(actions)),
                key_counts=np.bincount(actions, minlength=3).tolist(),
                reward_sum=float(buffer.rewards.sum()),
                mean_abs_advantage=float(np.abs(buffer.advantages).mean()),
                actor_before_update=digest(actor_parameters(self.model.policy)),
            )
        )


def evaluate_replays(episodes, model, seed):
    from ninja3_assistant.combat.hayabusa.replay_env import HayabusaReplayEnv

    rows = []
    for episode in episodes:
        count = len(episode.times)
        for index in sorted(
            {0, min(count - 2, count // 3), min(count - 2, 2 * count // 3)}
        ):
            sim = HayabusaReplayEnv([episode], seed=seed)
            if model is not None and model.observation_space.shape == (HISTORY_SIZE,):
                sim = HistoryReplay(sim)
            obs, _ = sim.reset(seed=seed, options={"start_index": index})
            reward = 0.0
            decisions = 0
            while True:
                action = (
                    int(model.predict(obs, deterministic=True)[0])
                    if model is not None
                    else 0
                )
                obs, r, terminated, truncated, info = sim.step(action)
                reward += r
                decisions += 1
                if terminated or truncated:
                    break
            rows.append(
                {
                    "run": episode.run,
                    "episode": episode.name,
                    "start_index": index,
                    "decisions": decisions,
                    "reward": float(reward),
                    "hits": int(info["hits"]),
                    "survival_seconds": float(info["survival_seconds"]),
                }
            )
    return {
        "starts": rows,
        "mean_reward": float(np.mean([r["reward"] for r in rows])),
        "mean_hits": float(np.mean([r["hits"] for r in rows])),
        "mean_survival_seconds": float(np.mean([r["survival_seconds"] for r in rows])),
    }


def train(args):
    from ninja3_assistant.combat.hayabusa import replay_env

    episodes = []
    paths = {}
    for directory in [args.episodes, *args.extra_episodes]:
        for episode in replay_env.load_episodes(directory):
            if episode.name in paths:
                raise ValueError(f"Duplicate replay episode: {episode.name}")
            paths[episode.name] = directory / f"{episode.name}.npz"
            episodes.append(episode)
    training = [e for e in episodes if e.run != args.holdout_run]
    validation = [e for e in episodes if e.run == args.holdout_run]
    if not training or not validation:
        raise ValueError(
            f"Need independent training and holdout runs; available: {sorted({e.run for e in episodes})}"
        )
    x, y, groups = demonstrations(args.demonstrations)
    sim = replay_env.HayabusaReplayEnv(training, seed=args.seed)
    env = ReplayGym(sim, size=x.shape[1])
    model = PPO.load(args.initial, env=env, device="cpu", seed=args.seed)
    if args.steps < model.n_steps:
        raise ValueError(f"Use at least one complete rollout ({model.n_steps} steps)")
    before = actor_parameters(model.policy)
    initial = evaluate_replays(validation, model, args.seed)
    wait = evaluate_replays(validation, None, args.seed)
    teacher = None
    heldout = []
    if args.teacher_holdout:
        heldout = args.teacher_holdout.split(",")
        if set(heldout) - set(groups):
            raise ValueError("The teacher holdout board is missing")
        per_key = [
            np.flatnonzero(~np.isin(groups, heldout) & (y == key))
            for key in range(len(ACTION_NAMES))
        ]
        if not all(len(group) for group in per_key):
            raise ValueError(
                "Teacher supervision needs all physical keys in training boards"
            )
        teacher = (
            torch.from_numpy(x),
            torch.from_numpy(y),
            per_key,
            np.random.default_rng(args.seed),
        )
    if args.checkpoint_every < 0 or args.checkpoint_every % model.n_steps:
        raise ValueError(
            "Checkpoint interval must be a nonnegative multiple of the rollout size"
        )
    audit = RolloutAudit(teacher, args.output / "checkpoints", args.checkpoint_every)
    model.learn(total_timesteps=args.steps, callback=audit, reset_num_timesteps=True)
    after = actor_parameters(model.policy)
    delta = float(torch.linalg.vector_norm(after - before))
    if not audit.rollouts or not np.isfinite(delta) or delta == 0:
        raise ValueError("PPO completed without a finite actor update")
    args.output.mkdir(parents=True, exist_ok=True)
    report = {
        "method": "SB3 PPO on interactive replay dynamics",
        "feature_version": feature_version(x.shape[1]),
        "physical_keys": ACTION_NAMES,
        "seed": args.seed,
        "training_runs": sorted({e.run for e in training}),
        "holdout_run": args.holdout_run,
        "episode_sha256": {
            name: hashlib.sha256(path.read_bytes()).hexdigest()
            for name, path in paths.items()
        },
        "simulator_sha256": hashlib.sha256(
            Path(replay_env.__file__).read_bytes()
        ).hexdigest(),
        "stable_baselines3": stable_baselines3.__version__,
        "torch": torch.__version__,
        "steps": model.num_timesteps,
        "optimization_epochs": model._n_updates,
        "initial_actor_sha256": digest(before),
        "initial_checkpoint_sha256": hashlib.sha256(
            args.initial.read_bytes()
        ).hexdigest(),
        "actor_change_l2": delta,
        "rollouts": audit.rollouts,
        "teacher_holdout": args.teacher_holdout,
        "teacher_key_loss_after_updates": audit.teacher_losses,
        "heldout_teacher": score_teacher(model, x, y, groups, heldout)
        if heldout
        else {},
        "heldout": {
            "wait": wait,
            "initial": initial,
            "ppo": evaluate_replays(validation, model, args.seed),
        },
        "checkpoint": save_actor(
            model, args.output / "policy", x[:: max(1, len(x) // 160)]
        ),
    }
    write_report(args.output / "ppo-report.json", report)
    return report


def temper(args):
    if not np.isfinite(args.temperature) or args.temperature <= 0:
        raise ValueError("Sampling temperature must be finite and positive")
    model = PPO.load(args.initial, device="cpu")
    x, _, _ = demonstrations(args.demonstrations)
    with torch.no_grad():
        before = model.policy.get_distribution(torch.from_numpy(x)).distribution.probs
        for parameter in model.policy.action_net.parameters():
            parameter.div_(args.temperature)
            model.policy.optimizer.state.pop(parameter, None)
        after = model.policy.get_distribution(torch.from_numpy(x)).distribution.probs
    if not torch.equal(before.argmax(1), after.argmax(1)):
        raise ValueError("Temperature must preserve deterministic physical keys")
    args.output.mkdir(parents=True, exist_ok=True)
    report = {
        "temperature": args.temperature,
        "source_checkpoint_sha256": hashlib.sha256(
            args.initial.read_bytes()
        ).hexdigest(),
        "mean_key_probabilities_before": before.mean(0).tolist(),
        "mean_key_probabilities_after": after.mean(0).tolist(),
        "checkpoint": save_actor(
            model, args.output / "policy", x[:: max(1, len(x) // 160)]
        ),
    }
    write_report(args.output / "temperature-report.json", report)
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    bc = sub.add_parser("clone")
    bc.add_argument(
        "--holdout-board",
        required=True,
        help="Comma-separated whole human boards to reserve",
    )
    bc.add_argument("--epochs", type=int, default=35)
    bc.add_argument("--batch-size", type=int, default=64)
    bc.add_argument("--rollout-steps", type=int, default=512)
    ppo = sub.add_parser("train")
    ppo.add_argument("--episodes", type=Path, required=True)
    ppo.add_argument(
        "--extra-episodes",
        type=Path,
        action="append",
        default=[],
        help="Additional independent source recordings",
    )
    ppo.add_argument("--holdout-run", required=True)
    ppo.add_argument("--initial", type=Path, required=True)
    ppo.add_argument("--steps", type=int, default=32768)
    ppo.add_argument(
        "--checkpoint-every",
        type=int,
        default=0,
        help="Save an intermediate SB3 policy after this many simulator steps",
    )
    ppo.add_argument(
        "--teacher-holdout",
        help="Add a balanced human minibatch per PPO epoch, excluding these comma-separated whole boards",
    )
    sampling = sub.add_parser("temper")
    sampling.add_argument("--temperature", type=float, required=True)
    sampling.add_argument("--initial", type=Path, required=True)
    for command in (bc, ppo, sampling):
        command.add_argument("--demonstrations", type=Path, required=True)
        command.add_argument("--output", type=Path, required=True)
        command.add_argument("--seed", type=int, default=185)
    args = parser.parse_args()
    torch.set_num_threads(1)
    report = {"clone": clone, "train": train, "temper": temper}[args.command](args)
    print(json.dumps(report["checkpoint"], ensure_ascii=False))


if __name__ == "__main__":
    main()
