# Weapon damage balance

Balance revision: `weapon_profiles_2026_12_01_v2`. These are game balance coefficients, not measured real-world damage ratings. Weapon and part references use the permanent library codes.

| Kit | Function | Conversion | Reference example | Intended role |
| --- | --- | --- | --- | --- |
| G-001 | Lifting scoop | 0 direct HP | 0 HP | Lift and control |
| G-002 | Flipper | 0 direct HP | 0 HP | Overturn and control |
| G-003 | Vertical spinning bar | 1.10 HP/J | 100 J → 110 HP | Concentrated bar strikes |
| G-004 | Horizontal spinning disc | 0.90 HP/J | 100 J → 90 HP | Sweeping engagements |
| G-005 | Front drum | 0.20 HP/J | 100 J → 20 HP | Dense toothed impacts and repeated engagements |
| G-006 | Vertical cutting disc | 0.75 HP/J | 100 J → 75 HP | Repeated cutting contact |
| G-007 | Piercing claw | 0.35 HP/(N·s) | Actual 1,000 N held for 1 s → 350 HP | Sustained loaded grip |
| G-008 | Overhead arm and cutting disc | Arm: 0; disc: 1.45 HP/J | Disc contact: 100 J → 145 HP | Precisely positioned cutting |
| G-009 | Overhead hammer | 1.80 HP/J | 100 J → 180 HP | Concentrated intermittent strikes |
| G-010 | Horizontal spinning bar | 1.35 HP/J | 100 J → 135 HP | Heavy sweeping strikes |

The examples normalize effective contact energy, not RPM or a button press. They do not predict damage from a particular hit. Equal conversion coefficients would not make different weapons physically equivalent; this revision also gives their damage conversion different roles.

## Calculation

For spinning and swinging weapons, each physics step uses:

`damage_hp = hp_per_joule × min(sum(contact_work_j), 0.5 × joint_axis_inertia × relative_angular_speed²)`

Contact work includes normal impulse work and 0.35 of tangential impulse work. Eligible contact must have at least 0.01 N·s impulse and 0.05 m/s joint-driven tip speed. Actual weapon mass, dimensions, contact radius and rotation already affect inertia and contact work; they are not multiplied into damage a second time. Missing, idle unarmed pushing and free spinning without a target do not deduct HP.

For a valid two-sided loaded grip:

`damage_hp = 0.35 × min(actual_grip_force_n, applied_grip_limit_n) × contact_step_seconds`

Grip damage is integrated only while the real contact test succeeds. A requested force setting is not proof that the weapon reaches that force. Release or loss of valid contact stops accumulation.

Damage never exceeds the target's remaining HP. Existing armor-based maximum HP remains in effect; this change adds no location-based armor penetration, critical hits, detached parts or additional damage over time. The Native contact solver remains authoritative in both PLAY and WARS. Custom robots inherit coefficients from their bound weapon parts, including already published versions. Updating the balance does not replenish HP or energy or start a new round.

## Design basis

The roles follow the distinctions between kinetic spinners, cutting tools, hammers, crushers and control weapons in [NHRL's common robot types](https://wiki.nhrl.io/wiki/index.php/Common_Robot_Types) and [weapon functionality tests](https://wiki.nhrl.io/wiki/index.php?title=Functionality_Tests). The numerical coefficients above are DG design choices. In particular, a narrow contact or a controlled cutting position is represented here by a conversion coefficient; the simulation does not calculate material fracture or real cutting depth.

## 中文说明

本轮区分重击、连续切割、持续穿刺和控制型武器。表中的 100 J 是统一的有效接触能量示例，不是固定每击伤害。锤击和重型旋转杆偏重击，滚筒强调有效咬入，切割盘需要实际接触，夹爪必须夹住并持续施力；铲举、掀翻和推撞不直接扣血。质量、尺寸、转速继续通过真实物理过程影响伤害，不重复叠加倍率。编号、控制方式、调参、电池、HP 存档和既有自组机器人版本保持兼容。
