# WARS robot actions

The supplied Robot Actions rule-based AI controls only the red participant in WARS. The human blue robot keeps its browser keyboard controls. This package does not contain recorded animation sequences, learned weights, fabricated damage or a second battery manager.

`WarsActionsDriver` observes Native match state and clocks `RobotBrain` only while the match permits red control. Pausing freezes the same HFSM/action session; Native retains pose, HP, remaining Wh and its stable side-specific power session. `WarsCombatPort` reads the real red/blue Rigidbody actors and sends normal drive/weapon commands. It never writes HP, energy, round IDs or battery sessions.

The selectable algorithms execute different real paths:

- `hybrid`: Unity Behavior reactive graph, CrashKonijn GOAP native-job planner, UnityHFSM execution.
- `goap`: direct reactive safety guards, CrashKonijn GOAP native-job planner, UnityHFSM execution. No Behavior graph ticks.
- `hfsm`: direct reactive safety/tactical rules selecting UnityHFSM execution states. No GOAP planner or Behavior graph ticks.

The original ten profiles, steering, weapon retry and safe-drive logic are retained. HUGE keeps its authored negative spinner direction. Razer uses the normal Q clamp/release mechanism and physically confirmed grip; a policy never teleports a robot or assigns a hit.

`Editor/WarsBuild.cs` creates ten inactive, independent red physical roots on layer 11 at the red spawn after the original arena validation. They are not added to the ten-member global roster or its round acknowledgements. Same-model matches use separate controllers, weapon state, joints, motor profile and Native side-specific persistence.

## Dependencies and provenance

Unity Package Manager restores the exact versions listed in `dependencies.json`: UnityHFSM 2.2.0, CrashKonijn GOAP 3.1.2 and Unity Behavior 1.0.17. The Git dependencies use pinned commits. The package sources come from their upstream repositories and the Unity registry.

`source_manifest.json` is the original bundle's provenance, not a claim that the WARS adaptation is unchanged. Original selected-player takeover adapters are intentionally absent. WARS adds the red adapter/driver, mode selection and scene/algorithm validation, and redirects the original geometry check to the red adapter. The full install audit and archive/file hashes are in the release's `actions-install-audit.json`.

`RosterBuild.BuildLinux` builds and validates using Unity 6000.3.29f1. The original deterministic checks and all ten profiles in all three real modes run before saving the scene/building. Their synthetic perception fixtures verify actual toolkit execution and command behavior; live Rigidbody contact/energy checks are reported separately by Native core validation.
