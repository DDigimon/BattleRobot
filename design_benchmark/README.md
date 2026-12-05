# BattleRobot design benchmark

Compare how tool-calling LLMs build robots from the same parts and rules.
Each model chooses the parts and transforms for three candidates, registers
them, drives them in Unity PLAY, and selects a revision. The benchmark
saves the submitted recipes, previews, native trial traces, and model notes.

## Requirements

- An x86-64 Linux machine with Python 3.11 or newer, Xvfb, xauth, and OpenGL
  or Mesa. You can operate it over SSH from macOS or Windows.
- A matching BattleRobot Linux Player. Build it with Linux (Mono) support
  in Unity Editor **6000.3.29f1** and an Editor license that covers your use.
  You can also use a matching BattleRobot Linux runtime you already have.
  [Unity Editor downloads](https://unity.com/releases/editor/whats-new/6000.3.29f1)
- A model endpoint that implements OpenAI-compatible Chat Completions and
  structured function calls (`tool_calls`). Obtain the model ID, API base
  URL, and any credentials from your provider.

The repository includes the numbered GLB parts under `data/elements/parts/`
and their matching catalogue and runtime geometry under `display/`. The
companion Blender dataset is optional. Running a completed Player requires
no Unity Hub sign-in or Editor activation.

## 1. Build and start the workshop

Clone the repository and enter its root.

```bash
git clone https://github.com/DDigimon/BattleRobot.git
cd BattleRobot
```

On Ubuntu 24.04 x86-64, install the runtime dependencies once.

```bash
sudo apt-get update
sudo apt-get install python3 xvfb xauth libgl1 libgl1-mesa-dri libglx-mesa0 libgtk-3-0t64 libwayland-client0 libwayland-cursor0
```

Install and activate the specified Editor. If Unity Hub offers **Linux
Build Support (Mono)** as a separate module, install it as well. The build's
first import fetches pinned Unity packages and requires Git and network
access. Run these Bash commands from the repository root and enter the
absolute path to your own Editor executable when prompted.

```bash
IFS= read -r -p 'Unity Editor executable path: ' UNITY_EDITOR
(
  set -e
  cd display/roster_runtime
  python3 -B source/prepare_roster.py
  "$UNITY_EDITOR" -batchmode -nographics \
    -projectPath "$PWD/source" -buildTarget Linux64 \
    -executeMethod RosterBuild.BuildLinux -logFile "$PWD/build-linux.log"
  test -x linux/Roster.x86_64
  mkdir -p player
  cp -a linux/. player/
)
```

Start the Player and its HTTP service in the first terminal. If you are
using a matching precompiled runtime, run the following commands from the
extracted runtime root instead.

```bash
python3 -B display/roster_runtime/manage_runtime.py start
python3 -B display/server.py --no-recording
```

Keep this terminal open. The simulator listens on `127.0.0.1:8766`.
Run the benchmark on the same Linux machine. Leave the workshop idle
and run one design job at a time per instance. The benchmark can run
without opening the browser.

## 2. Run your model

In a second Bash terminal, start from the repository root. Enter your
provider's API base URL, including any version path it requires, and its
model ID. When the service requires a key, the prompt reads it without
echoing it or placing the value in shell history. Press Enter at the key
prompt for an unauthenticated local endpoint.

```bash
IFS= read -r -p 'Model API base URL: ' MODEL_API_BASE
IFS= read -r -p 'Model ID: ' MODEL_ID
IFS= read -r -s -p 'Model API key, if required: ' BATTLE_ROBOT_API_KEY
printf '\n'
export BATTLE_ROBOT_API_KEY

python3 -B design_benchmark/design_agent.py \
  --runtime-dir . \
  --api-base "$MODEL_API_BASE" \
  --model "$MODEL_ID" \
  --output-dir ../battlerobot-runs/run-001

unset BATTLE_ROBOT_API_KEY
```

Set `--runtime-dir` to the extracted runtime root if you use a precompiled
runtime. Keep the output directory outside the runtime root and choose a new
directory for each model. For a controlled comparison, use the same
runtime revision, [English prompt](DESIGN_PROMPT.md), and fresh workshop
state for each run. Each model decides whether to revise or retest.

The model receives the rules, individual parts, and native telemetry through
tools. Preassembled options, factory designs, prior runs, shell and web
access are outside that interface. Camera frames and previews are saved
locally for the operator. The API receives text and tool results.

## 3. Read the results

Open `REPORT.md` for the selection, previews, model notes, and links to
the trial trajectories. `result.json` indexes the same evidence, and
`run.json` identifies the model and prompt. Subdirectories `A/`, `B/` and
`C/` contain the saved recipes, exact revisions, registration receipts,
trial traces, and camera frames. The model's winning rationale is a
prediction based on its attempts in PLAY. Head-to-head scores require
separate matches.

Keep credentials, generated run directories, and Unity build logs local.
Operational receipts can contain paths from the machine that produced
them. Review local artifacts before sharing them.

When finished, press Ctrl+C in the first terminal to stop HTTP, then stop
the Player from the same runtime root.

```bash
python3 -B display/roster_runtime/manage_runtime.py stop
```
