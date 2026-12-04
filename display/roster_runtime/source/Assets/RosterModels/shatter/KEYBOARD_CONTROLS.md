# Shatter! keyboard controls

Hold the arrow keys to drive. **Up/Down** moves forward or backward, and **Left/Right** turns. Opposing inputs cancel. Releasing the keys stops the preview drive.

| Key | Demo action | Animated node |
|---|---|---|
| Q | Overhead hammer swing | overhead_arm |

Q, W, E, and R are the four available action slots. Unlisted slots are empty. A spin action toggles on or off. A swing action completes one cycle for each accepted press. Repeat presses during a swing are ignored.

The preview uses an adjustable default of **1 m/s** and **90°/s**. The controls expose a normalized drive command for a later motor model. The Unity demo animates transforms and does not simulate contact or damage.

1. In Unity Package Manager, install `../robot_roster_tools/unity_plugin/com.dgrobotwar.roster-1.0.0.tgz` from a tarball.
2. Copy `shatter.fbx` and `roster_controls.json` into the same Unity Assets folder without renaming either file.
3. Drag the FBX into a scene and select its root in the Hierarchy. Choose **Tools > DG Robot War > Set Up Selected Roster Robot**.
4. Use **Input Manager (Old)** or **Both** for Active Input Handling. Start Play Mode and focus the Game view.

In Blender, press Play on the timeline to view the baked demonstration.
