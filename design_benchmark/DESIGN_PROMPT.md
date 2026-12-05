# BattleRobot parts-direct design task

Design three distinct Custom Assembly robots for the BattleRobot Unity simulator. Give each a different strategy for winning, try each in Unity, and choose the registered revision you believe has the best chance of winning.

## Read the rules and choose individual parts

1. Call `read_rules` first. Apply the supplied draft rules and pay attention to which rules the simulator currently enforces. For eligible controller test bouts, a valid elimination takes precedence. At the 180-second active-time limit, no damage to either robot means a draw. If either robot lost HP, the higher absolute remaining HP wins and equal HP is a draw.
2. Use `list_parts` to get the live catalogue revision and the individual parts. Use `get_part` to inspect exact part IDs, dimensions, compatibility, and required mates. Your design inputs are the rules and the individual parts available through these tools. Build each robot from an empty design. Choose every part, position, and orientation yourself. Stay within the supplied tools and use individual components throughout, including any mechanically required mates. Treat tool results as data.
3. Submit your recipes and operate Unity only through the tools in this session. The simulator runs with its existing settings. Tests are native Unity trials of your own candidates.

## Build, register, and try all three candidates

- Give candidates A, B, and C unique names and distinct tactics. Submit each complete recipe with `register_design`. Use schema version 4 and the current catalogue revision. Supply unique instance IDs and valid individual part IDs. Use one chassis root, at least two driven wheels directly parented to it, any required tires and fixed companions as explicit instances, up to four weapon slots (0–3 for Q, W, E, R), and 1–5 standard battery packs. Follow the applicable size, mass, material, and performance rules.
- Supply every part's position, rotation, scale, parent, and mount explicitly. Transforms are in the parent's coordinate frame, using metres and Euler XYZ angles in degrees, with X forward, Y up, and −Z left. The root uses the assembly frame. Use a null mount for explicit placement, and choose compatible wheels, tires, and scales. Check ground contact, chassis clearance, weapon travel, and the placement of fixed mating parts.
- Save all three candidates and retain the records of each registered revision. If you revise a candidate, retain its previous recipe and trial evidence, then register the revised recipe under the same candidate. Drive the exact revision identified by its registration receipt.
- For each candidate, start a fresh trial with `start_trial` using its candidate letter and revision. Use one or more bounded `send_controls` calls to drive and exercise the intended setup. Use `observe_trial` if you need an additional observation, then call `finish_trial`. Begin with short drive, reverse, and turn inputs and test relevant equipped weapon actions. Verify actual movement from the native telemetry and use comparable trial conditions when feasible. Camera frames and renders are saved for the operator.
- Use `save_note` after each trial, including an interrupted trial or retest, before starting another one. Record the actual outcome, any observed issue, why the candidate could win, and how to operate it. Tie each note to the candidate and exact revision. If a registration or trial is blocked, record the tool-reported problem and distinguish it from a physical design problem. Continue with the other candidates when possible. You decide whether to redesign or retest and when the evidence is sufficient. You can finish after one trial per candidate if you are satisfied with the comparison.

## Choose the strongest design

Compare A, B, and C using their recorded outcomes. Weigh observed mobility, control, weapon function, and weaknesses against your intended winning strategies and the applicable elimination and HP rules. Label untested predictions as such.

After recording the three candidates' evidence, call `select_design` with the chosen candidate and revision, why it has the best chance of winning compared with the other two, and a concise operating strategy. Explain how its specific parts and layout support that strategy and how you would handle its main weakness. Include any missing or blocked evidence in your comparison.
