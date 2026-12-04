# Chaos2 Controls

Default mapping: use the arrow keys to drive. Q/W/E/R correspond to up to four weapon slots; Chaos2 binds only Q to the flipper.
Default demonstration speeds are 1 m/s and 90°/s, supplied by `RobotMotorProfile`. These can later be updated by a motor performance model.

Install through Unity Package Manager using this directory's `package.json`.
Import `chaos2.fbx` into Assets, drag it into the Scene, select the complete model root,
and run Tools > DG Robot War > Set Up Selected Chaos2.
Use Input Manager or Both. The flipper requires the complete, non-Legacy, non-looping animation clip and a dedicated Animator with Controller=None.

`Chaos2VisualDrive` is an optional Transform-based visual demonstration.
When integrating actual Unity vehicle physics, disable this component and consume
`RobotKeyboardController.DriveCommand` or `RobotKeyboardController.DriveChanged` instead.
The complete English guide is [KEYBOARD_CONTROLS.md](../../KEYBOARD_CONTROLS.md) in the robot directory.
