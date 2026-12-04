# Unity WARS controller

Each entrant is locked to its selected parts-direct publication in `entrants.json`.
The blue Reasoning agent updates a tactical plan. Luna receives the current WARS
camera frame and public telemetry, and returns axes and an optional weapon edge.
The red side uses Unity HFSM. Models never write to the Unity APIs directly.

Run from the source directory containing `display/` and `llms_control/`.
The default isolated Player is `display/roster_runtime/player/Roster.x86_64`.
Use `--player` to fill in the executable path for a different Unity installation,
and use `--seed-data` to fill in the runtime data path if it is outside `display/data`.

```sh
cd '<FILL_IN_PROJECT_PATH>'
python3 llms_control/run_match.py --list
python3 llms_control/run_match.py --entrant sol --output '<FILL_IN_MATCH_EVIDENCE_PATH>'
python3 llms_control/run_match.py --entrant all --output '<FILL_IN_MATCH_EVIDENCE_PATH>'
```

`--entrant sol` runs the same entry point against Chaos 2, Razer and Minotaur.
Add `--opponent chaos2` for a one-bout smoke test. The default launch uses one
private Unity and HTTP instance per bout and revalidates the copied publication.
The production registry and its live battle state are separate. The selected
publication and both sides' persisted tuning/battery configurations are used for
the exhibition. These bouts are not official-division results. An existing
dedicated instance can be supplied with `--unity-url`.

Sol and Astra use Codex CLI and the existing Copilot provider by default. Argon
and Carbon use Gemini CLI with its Gemini gateway. Grok and Luna use Responses.
The control process needs access to the server's loopback proxy and the installed
CLIs. Their paths and gateway can be set through the command options.

Set `DG_ROBOT_WAR_RESULTS_ROOT='<FILL_IN_RESULTS_ROOT_PATH>'` to choose the
results root for new runs. Without an override, `results/` is created beside
the project. The default match output is
`<results-root>/llm_controlling/<run_id>/<opponent>/<entrant>/`.
The `--output` option sets the match output directory directly.
The director records tactics, requested decisions, control replies, actual
two-sided trajectory samples and their source images. An HTTP control reply
records acceptance by the API; subsequent native observations show what Unity
did. The native result and the controller outcome are recorded in `result.json`.

In `entrants.json`, `${PROJECT_ROOT}` and `${DG_ROBOT_WAR_RESULTS_ROOT}` in
`notes_source` and `design_run_dir` label the paths to the original design
evidence. Fill in those roots when looking up archived material. The controller
uses the registered robot IDs from the seed data to start matches.

An elimination takes priority over the time limit. At a valid 180-second
expiry, the test controller records a draw if neither robot lost HP during the
bout. If either robot lost HP, the higher absolute remaining HP wins. Equal
remaining HP is a draw.

For bouts outside this controller test ruleset, Article 7 governs human judging.
Submit three independent human scorecards with
`python3 llms_control/judging.py --result result.json --scorecards cards.json`.
The scorecard file carries the same JSON `match_id` and `round_id` and a
`judges` array with three objects, each with `name`, `blue` and `red` keys.
The side objects contain integer `A`, `D`, and `C` scores from 1 through 5.
The command creates `judging.json` alongside the original result.
