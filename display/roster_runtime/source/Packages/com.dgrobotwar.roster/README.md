# DG Robot War Roster Controls

Install `package.json` in Unity Package Manager, or install the bundled .tgz.
Place a roster FBX and its matching `roster_controls.json` in the same Assets folder.
Keep one such pair per folder. Drag the FBX into the scene, select its instance root,
and choose **Tools > DG Robot War > Set Up Selected Roster Robot**.

Use **Input Manager (Old)** or **Both** for keyboard polling. Arrow keys drive.
Q, W, E, and R map to the model-specific action slots. Inspect each model's English
keyboard guide for its assigned slots.

For a separate input adapter, disable `PollKeyboard` and use `SubmitDrive` and
`TriggerSlot`. Disable `PreviewDrive` when your own vehicle controller reads
`DriveCommand`. Preview motion uses model transforms and default values of 1 m/s
and 90°/s. Model transforms are the visual representation, with contact and damage
left to the host simulator.
