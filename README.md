# BattleRobot

DG Robot War is a Unity robot battle simulation with a web interface and LLM design and match runners.

- [Local paths and configuration](PATHS.md)
- [Display and Unity setup](display/README.md)
- [Battle rules](RULE.md)

## Data and assets

The companion Hugging Face dataset contains 68 match trajectories from the
0.01× weapon-damage experiment, plus 134 editable Blender assets for the arena,
factory robots, parts, and a parts bundle. Its dataset card describes the
formats, and its trajectory index maps matchups and outcomes to JSONL files.

- [BattleRobot dataset and dataset card](https://huggingface.co/datasets/PigeonDai/BattleRobot)
- [Trajectory index](https://huggingface.co/datasets/PigeonDai/BattleRobot/blob/main/trajectory_index.json)
