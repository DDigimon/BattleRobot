# Unity robot arena runtime

This directory is the deployed `display/roster_runtime/source/` project, built with Unity **6000.3.29f1**. `Assets`, `Packages` and `ProjectSettings` are sufficient to rebuild it. Generated Player output is managed separately in `../player/`. Stop the managed Player before replacing its files.

The actual arena FBX and layout are imported from the matching `dg_robot_war/data/scene` release. The floor, walls, deep pit, steps and deck rollers replace the former 60 m debugging grid. Arena contacts use layer 9, matching the vehicle support probe. The original scene asset remains unchanged; the imported source copy and runtime integration are included in this project.

All ten selectable robots are authored at the blue spawn and face the arena centre. The passive Pussycat target has a separate fixed red spawn. The physical birth poses are cached at startup, and every acknowledged reset restores all robot rigidbodies and the target, including linear/angular velocities and weapon intent. A target-position reset always returns to red; it does not regenerate the target beside the driver's current position.

The single capture camera uses a fixed oblique perspective from the blue side at 35 degrees elevation and 42 degrees vertical field of view. It shows vehicle sides and arena depth while framing the entire arena with margins. Driving, turning, changing robot size and opening the test target do not cause camera tracking, orbiting or zooming. Its aspect-dependent camera distance and optical centre are fitted to the union of actual arena geometry and a conservative robot/weapon operating envelope, with a 2% viewport margin. Camera-space hull support points avoid the phantom corners of a global bounding box. The view direction stays fixed, and cached fitting avoids extra per-frame geometry work. Arena framing coverage, camera and spawn information is included in native `arena` telemetry for verification. The browser matches the viewport aspect ratio to decoded video dimensions and retains the entire image without cropping.

## Reset and persistence

Selecting a genuinely different robot creates a new durable reset transaction. It restores the ten configured battery capacities and the target's 1000 HP, puts the selected robot at blue and the target at red, clears old controls and weapon events, and remains unarmed. The backend's `roster_selection_reset.json` journal makes partial selection/reset writes recoverable without issuing a second refill. Repeating a completed selection or requesting the same robot does not reset or refill anything.

The UI does not display the internal reset counter. It still uses the persistent `round_revision`/`round_id` pair to fence stale controls, images, target scene heartbeats and damage. Refreshing the page, restarting services, applying parameter changes, re-enabling control or resetting only the target position does not restore HP or energy. The explicit **重置模拟** action also starts the full durable reset protocol.

Native is the single writer of `*_battery_state.json`, `roster_target_health.json`, `roster_target_health_guard.json`, round progress, history and acknowledgments. Preserve those files and the backend selection journal during deployment and rollback. Never restore old balances or initialization guards to undo an installation.

## Motion and weapons

All ten robots default to a 1.2 m/s drive limit (previously 1.0 m/s). This release raises existing positive saved drive limits by approximately 20%, rounded to 0.1 m/s and capped at the existing 5 m/s limit; explicit zero limits stay zero. The guarded deployment changes only that value plus tuning transaction metadata. Turn rates, weapon RPM, grip force, battery configuration and balances are preserved. Canonical defaults and their acknowledgments use the normalized roster's double-precision values; casts to float are confined to physical motor properties so decimal settings such as 1.2 match the backend exactly.

Arrow keys drive. Q/W/E/R trigger installed slots only; rotating weapons toggle, ordinary mechanisms run one cycle, and Razer uses Q close/hold then Q release in the active test scene. Esc or expired input ownership stops active intent. Parameter editing is disabled while control is armed.

HUGE's corrected authored Q amplitude is **−420**, so its configured target magnitude of 360 RPM produces negative relative joint rotation. Other defaults are Hypno-Disc 450, Minotaur 600, Pussycat 450, SawBlaze W 600 and Tombstone 360 RPM. Stored settings override defaults, including the user's saved Pussycat 337 RPM. No weapon starts automatically after selection or reset.

Weapons use finite-torque rigidbody articulation, actual angular velocity, convex collisions and adaptive 100/200/400/800 Hz physics. Coasting weapons and moving targets continue to participate in collision processing. The physical scene uses simplified contact proxies; the model is a game simulation rather than calibrated vehicle engineering data.

Razer retains its authored raised initial pose of about 45°; relative joint angle zero is this rest pose. Battery consumption includes total robot mass and actual mechanical loads. Pushers, flippers, chassis and wheels do not damage target HP. Rotating weapons and hammers use actual contact performance; Razer damage requires real bilateral loaded grip contact.

## Build and run

Run these commands from the parent `roster_runtime/` directory after editing catalogue or tuning defaults:

```sh
python3 -B source/prepare_roster.py
"$UNITY_EDITOR" -batchmode -nographics -projectPath "$PWD/source" -buildTarget Linux64 -executeMethod RosterBuild.BuildLinux -logFile "$PWD/build-linux.log"
```

`RosterBuild.BuildLinux` regenerates the scene from the included assets and settings and validates the arena before building `linux/Roster.x86_64`. Build output is not automatically installed into the managed `player/` directory.

The managed runtime uses `--roster-data-dir /absolute/path/to/display/data`, captures at a target 30 FPS and publishes native JPEG frames plus matching telemetry. API requests are handled by the separate display service. Source changes require a Player rebuild; external raw model JSON alone does not hot-update compiled scene settings.

The current arena model retains the original perimeter structure at one quarter height. The four Barrier_* collision boxes match the 0.7625 m height and original horizontal footprint. The floor, pit, platform and both rollers remain. Full geometry framing is recalculated including the low fence.

Live capture defaults are 1280x800, JPEG quality 85 and target30FPS. The play-view gradient is removed. The camera-facing low-fence structures are rendered translucent to preserve visibility at the near edge; the four 0.7625m physical walls remain unchanged. The camera operating-height envelope is computed from actual robot rest geometry and weapon hinge rotation bounds, including the platform height.
