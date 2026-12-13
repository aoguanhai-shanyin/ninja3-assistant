"""Train a three-key policy offline. Practice episodes never qualify as live fights."""
import argparse
import hashlib
import json
from pathlib import Path

import gymnasium as gym
import numpy as np
from stable_baselines3 import PPO
from stable_baselines3.common.vec_env import DummyVecEnv
import torch

from ninja3_assistant.combat.hayabusa.policy_history import HISTORY_SIZE
from ninja3_assistant.combat.hayabusa.rope_arena import RopeArena, load_clips
from tools.models.train_hayabusa_policy import actor_parameters, digest, save_actor, write_report


class Practice(gym.Env):
    action_space = gym.spaces.Discrete(3)
    observation_space = gym.spaces.Box(-2., 2.5, (HISTORY_SIZE,), dtype=np.float32)

    def __init__(self, clips):
        self.arena = RopeArena(clips, shaped=True)

    def reset(self, *, seed=None, options=None):
        super().reset(seed=seed)
        return self.arena.reset(seed=seed)

    def step(self, action):
        obs, reward, terminal, truncated, info = self.arena.step(int(action))
        info.pop("episode")
        return obs, reward, terminal, truncated, info


def train(args):
    if args.steps <= 0 or args.steps % 4096:
        raise ValueError("Use a positive multiple of 4096 steps for two equal PPO phases")
    clips = load_clips(args.recordings) if args.recordings else ()
    args.output.mkdir(exist_ok=False, parents=True)
    torch.set_num_threads(1)
    env = DummyVecEnv([lambda: Practice(clips) for _ in range(8)])
    model = PPO("MlpPolicy", env, device="cpu", seed=args.seed, n_steps=256, batch_size=256,
                n_epochs=5, ent_coef=.005, learning_rate=.0003)
    if args.initial:
        prior = PPO.load(args.initial, device="cpu")
        model.policy.load_state_dict(prior.policy.state_dict())
    report = dict(kind="offline-practice", seed=args.seed, steps=args.steps,
                  initial_actor=digest(actor_parameters(model.policy)),
                  training_runs=sorted({clip.run for clip in clips}),
                  input_files={p.name: hashlib.sha256(p.read_bytes()).hexdigest()
                               for p in sorted(args.recordings.glob("*.npz"))} if clips else {},
                  stages=[])
    for stage in ("shaped", "survival"):
        for instance in env.envs:
            instance.arena.shaped = stage == "shaped"
        model.learn(total_timesteps=args.steps//2, reset_num_timesteps=False)
        obs = model.rollout_buffer.observations.reshape(-1, HISTORY_SIZE)
        target = "shaped" if stage == "shaped" else "policy"
        checkpoint = save_actor(model, args.output / target, obs[:512])
        report["stages"].append(dict(reward=stage, steps=model.num_timesteps, checkpoint=checkpoint))
        write_report(args.output / "training.json", report)
        print(json.dumps(report["stages"][-1]), flush=True)
    env.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--recordings", type=Path, help="Training NPZ directory. Otherwise use generated waves.")
    parser.add_argument("--initial", type=Path, help="Warm start from a trusted local 48-feature SB3 zip")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--steps", type=int, default=65536)
    parser.add_argument("--seed", type=int, default=185)
    train(parser.parse_args())
