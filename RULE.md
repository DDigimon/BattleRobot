# DG ROBOT WAR Battle Rules v0.1 (Draft)

Draft date: 2026-11-29. English version prepared: 2026-11-30.

Status: a proposed ruleset for review. The software does not yet enforce this complete competition ruleset.

Scope: one-on-one battles using the current browser frontend and remote Unity simulation, with a keyboard driver or the external battle controller on Blue and an action-algorithm-controlled robot on Red. The ten existing factory robot models and successfully registered custom robots may enter the divisions below.

This ruleset primarily draws on the 2016 revival of the UK television competition Robot Wars, with additional reference to the FRA Competition Regulations 2024 for general competition and judging principles. HP, battery energy, the 120 kg custom division, unrestricted pauses and holding, fault recovery, and configuration inspection are DG simulation adaptations. They must not be presented as official Robot Wars rules.

Terminology: a **bout** is one battle of up to 180 seconds of active fighting time. A **match** is a best-of-three contest between the same entrants. References to a new bout mean an explicitly authorized new-round transaction in the software.

## Article 1: Competition Divisions

| Division | Eligibility | Configuration and standings |
| --- | --- | --- |
| Factory Standard | The ten factory robot models | Each model uses its default mass, 1,000 HP, and default weapon performance, with one standard battery pack. Separate standings. |
| Custom Assembly | Published designs using the current v4 rules and accepted by native physics registration | Maximum complete mass of 120 kg. All entrants use the same armor-material and size-based HP rules. Separate standings. |
| Open Practice | Factory models, legacy designs, and custom settings accepted by the software | Free tuning is allowed. Results do not count toward either official division's standings. |

The 120 kg limit is a DG simulation class chosen to accommodate existing models with a reference mass of 113.4 kg. It is not an official UK Robot Wars weight class. Legacy v1-v3 custom publications cannot enter Custom Assembly directly: the design must be edited and published as a new version under the current rules. Existing published versions are not overwritten.

Exhibition bouts between divisions are allowed, but their results must not be combined in one standings table. Human-controlled Blue versus AI-controlled Red is a human-versus-AI contest, not a controlled benchmark for an algorithm leaderboard.

## Article 2: Inspection and Configuration Lock

Before each bout, record both robot IDs and publication versions, complete mass, maximum HP, battery specification, driving parameters, weapon slots and performance, Red's algorithm and version, and the arena and physics-rules versions.

Official divisions permit only registered parts and trusted models. A robot must fit properly in its starting area without intersecting the opponent or penetrating arena geometry. Duplicate collision geometry, hidden mass, direct save-file changes, or API requests must not be used to bypass the rules. A robot may use no more than the four existing Q/W/E/R weapon slots.

For this first ruleset, official divisions have a maximum driving speed of **1.2 m/s** and a maximum turning rate of **90 degrees/s**. Factory robots use their respective default weapon RPM, grip force, and action-speed multipliers. Custom robots inherit the default performance of each weapon's source model. A higher value being available on a tuning slider does not make it competition-legal. Equal RPM does not imply equal weapon effectiveness across different weapons.

Throughout a best-of-three match, both entrants retain the same robot models, publication versions, algorithms, and inspected settings. Once a bout starts, changing robots, algorithms, speed, weapon performance, or battery configuration, or manually powering down, is prohibited. Entrants may undergo a new inspection before their next match.

## Article 3: Mass, Batteries, and HP

Complete mass includes parts at their actual sizes and material densities, battery packs, and the chassis's internal-component mass allowance. Size changes must affect mass according to the current volume-scaling model; changing appearance while retaining the original mass is not permitted.

Each standard battery pack is fixed at **24 V, 5 Ah, 6 kg, and 120 Wh**. Factory Standard robots carry one pack. Custom Assembly robots may carry **1-5 packs**, all counted toward the 120 kg limit. Under the current parallel-pack simulation, N packs provide **24 V, 5N Ah, 6N kg, and 120N Wh**. Capacity and mass must remain linked. The independently editable PLAY fields must not be used to create a high-capacity, negligible-mass battery.

Custom Assembly retains the tradeoff between armor mass and HP. Every entrant uses the same version of the material table and HP formula; robots are not forced to have identical HP. Editing, republishing, refreshing, or reconnecting during a bout must not restore HP or battery energy.

## Article 4: Starting Procedure and Bout Duration

A bout lasts **180 seconds of active fighting time**. Blue and Red begin in their respective starting areas with zero chassis velocity, active weapons switched off, full HP, and full battery energy. One startup-energy charge is applied under the existing battery rules. Both robots become eligible to act, and the timer starts, on the referee's start signal.

Pauses, server interruptions, recovery handshakes, and referee interventions do not count as active fighting time. The server/simulation must persist the authoritative timer. Time elapsed since a browser page was opened is not a substitute for this timer, and refreshing must not reset it.

This version adds no extra arena mechanisms or House Robots. Existing pit areas are fixed, active hazards whose locations are announced before the bout. Changes to arena hazards require a new rules version and must not be introduced during a bout.

## Article 5: Winning, Losing, and Draws

The first robot to meet a valid elimination condition loses. If the order cannot be established reliably, software iteration order must not determine the winner.

1. **Structural KO:** HP reaches zero. The robot loses immediately. This is a DG simulation condition.
2. **Energy KO:** the battery is depleted and can no longer supply power. The robot loses immediately. This preserves the platform's energy rule; a connection-related pause is not an Energy KO.
3. **Pitting:** the main chassis actually falls into an active pit area. A weapon extending over the pit or briefly overhanging the edge does not, by itself, constitute elimination.
4. **Out of the arena:** the main body crosses the fighting-area boundary and lands in an external elimination area. A robot that goes over a barrier but rebounds into the arena without landing in an elimination area is not eliminated. A wheel or weapon merely extending beyond the edge is insufficient.
5. **Immobilization KO:** a robot with usable HP and battery energy is overturned, jammed, or damaged and cannot demonstrate independent movement. The referee calls "Demonstrate movement" and starts a 10-second countdown. The robot must drive under its own power outside the body footprint it occupied when the countdown began. Wheelspin, shaking in place, and movement caused by the opponent do not qualify. An immobilization countdown must not begin while the robot is being effectively held or pinned by an active opponent; assess movement after release.
6. **Surrender or serious infringement:** the bout ends when the referee accepts a surrender or imposes an elimination penalty. The pause button is not a surrender control.

If both robots suffer a valid KO in the same simulation adjudication step and no reliable order can be established, record a double-KO draw. A practice bout may retain that result. In a best-of-three match, a drawn bout awards neither side a win and is replayed as a new bout with both robots reset and fully replenished.

If neither robot has won when 180 seconds expires, stop the competition timer and further damage accumulation immediately. Apply the controller test-bout rule in Article 7 to eligible test bouts and proceed to human judging for other bouts.

The competition reference for timed bouts, immobilization, pitting/out-of-arena elimination, and judging is the [BBC's 2016 "The battle rules" article (mirror)](https://bbcinsight.pages.dev/programmes/articles/20zGntPHlh74VX2MtHXz6xY/the-battle-rules). Immediate HP and energy KOs are DG additions.

## Article 6: Weapons, Pushers, and Holding

Spinner, hammer, and piercing/gripping damage use the current simulation's actual contact, relative motion, inertia, grip force, and contact duration. Free-spinning without contact, missing the target, and purely cosmetic movement do not count as damage.

The arena environment multiplies all valid weapon HP damage by **0.01** for both competitors, including factory and custom robots. The default is defined in `display/damage_defaults.json` and its matching Unity resource.

Pushing, flipping, and lifting do not directly deduct HP. They can nevertheless win through arena control, overturning an opponent into immobilization, pitting, or a legal out-of-arena elimination, and can earn Aggression and Control scores. Artificial direct pushing damage must not be introduced merely to simplify scoring.

**There is no holding time limit.** Pinning against a barrier, blocking, preventing self-righting, and sustained control using a crushing, gripping, piercing-grip, or lifting mechanism may continue for as long as physical contact and available energy permit, until the controlling robot releases voluntarily or the bout ends.

No mandatory release, retreat distance, or re-grip cooldown applies. During active fighting, holding continues to consume energy and may cause damage under the normal contact and weapon simulation. Pauses freeze both effects. Unintentional mechanical entanglement may be handled through a technical pause; separation must not be used to repair damage, recharge batteries, or return robots to their starting positions.

Unrestricted holding is a DG rule. This ruleset does not adopt the holding-duration or compulsory-release restrictions in the [FRA Competition Regulations 2024](https://www.fightingrobots.co.uk/documents/Competition-Regulations.pdf#page=9).

## Article 7: Judges' Decisions

Official matches use three human judges scoring independently. Judges can review the recordings and telemetry and submit one scorecard each. The judging tool validates the three cards and applies this article's weighting and tie procedure to a frozen time-limit result. A time-limit result remains pending until the scorecards are filed.

When an LLM controller test bout reaches a valid 180-second time limit, record a draw if neither robot lost HP during the bout. If either robot lost HP, compare the robots' absolute remaining HP at expiry. The robot with higher remaining HP wins. Equal remaining HP is a draw.

| Criterion | Score | Weight | DG scoring basis |
| --- | --- | --- | --- |
| Aggression (A) | 1-5 | x3 | Initiating engagements, effective attacks, and sustained pressure. Evasion alone or spinning at a distance is not active aggression. |
| Effective Damage (D) | 1-5 | x2 | Opponent damage caused by valid weapon attacks, assessed using HP lost relative to the opponent's starting maximum HP. Exclude system faults and damage after a stoppage; do not compare absolute HP deductions. |
| Control (C) | 1-5 | x1 | Driving precision, weapon accuracy, legal pushing/holding, effective use of hazards, and hazard avoidance. A pusher can earn a high Control score without deducting HP. |

Each judge calculates **S = 3A + 2D + C**, with a maximum of 30 points. Comparing the two totals determines that judge's vote; a majority of the three judges determines the winner. The weights and 1-5 scale come from the [BBC's 2016 rules article (mirror)](https://bbcinsight.pages.dev/programmes/articles/20zGntPHlh74VX2MtHXz6xY/the-battle-rules).

To complete this draft's tie procedure, DG specifies that a judge whose totals are equal compares Aggression, then Control, then Effective Damage. If all remain equal, the judge may cast a tied vote. If neither robot receives a majority, the bout is a draw. Elimination and best-of-three matches use the replay procedure in Article 5. This tiebreak order is a DG rule.

## Article 8: Pauses, Disconnections, and Technical Faults

Practice bouts and official matches may use the existing "Pause Battle" and "Resume Battle" controls freely. **There is no limit on pause count, duration, or reason, and no referee approval is required.** Pausing, disconnecting, or taking time to recover from a fault does not by itself incur a warning, loss, or disqualification. Configuration remains locked during a bout, including while paused; pausing never permits replenishing HP or battery energy.

Every pause must freeze both robots' physics, weapons, AI, energy consumption, bout timer, and any active immobilization countdown. Current HP, energy, pose, and the bout's started state are retained. A manual pause requires an explicit resume action; a connection-related pause may resume on reconnection under the existing behavior. Recovery uses a fresh neutral-input handshake, must not replay old driving or weapon inputs, and must not charge startup energy again.

Remote input or video problems must not automatically be treated as competitive robot immobilization. Server failure, damaged checkpoints, unstable physics, incorrect models, and obvious geometry penetration require a technical pause. A system fault must not earn the opponent a competitive KO. Where reliable recovery is possible, continue with the original state and remaining active fighting time. Otherwise, declare the bout void and replay it through an explicit new-bout transaction, without recording a competitive loss against either entrant.

**There is no fault-recovery deadline.** Keep the bout paused while reliable recovery is pending; elapsed recovery time alone cannot force a loss, result, or restart. If the original state is confirmed to be unrecoverable, apply the void-and-replay procedure above. Unlimited recovery time never permits either entrant to replenish or tamper with its state.

## Article 9: Penalties and End of Bout

An ordinary infringement normally receives a warning and an instruction to correct it. Attacking before the start signal may result in a bout loss. Holding an opponent, choosing when to release, pausing, and taking time to recover from a fault are not infringements by themselves. Serious offenses, including server-state tampering, bypassing inspected settings, restoring energy or HP improperly, and falsifying mass or HP, may invalidate the entrant's match result immediately.

After a terminal result is confirmed, both robots cease competitive actions and the result is fixed. Resume must not revive a finished bout. Only a referee-authorized next bout or void replay permits a complete reset with full battery energy and HP. Replenishment between bouts is new-bout initialization, not an in-bout battery replacement.

## Article 10: Current Implementation and Remaining Work

This implementation review refers to deployed release `d2251e4af183518904ca7e4c33a5fd00bec1c7577fe3f819a03631b2fd5c6213`.

| Provision | Current status | Work required for competition use |
| --- | --- | --- |
| Both robots' HP and energy, actual collision damage, and pit elimination | Implemented | Retain these features; distinguish pitting from out-of-arena result labels. |
| Full starting state; no in-bout robot changes, tuning, or replenishment | Implemented | Add competition-level inspection and referee permissions. |
| Manual pause, connection pause, and state retention across refreshes | Implemented | Retain unrestricted pause count, duration, and use; no pause quotas or referee-only access. Preserve state and recovery records. |
| Factory/v4 divisions, 120 kg limit, trusted battery specifications, and performance limits | No dedicated competition inspection | Manual checks can be used initially; automated entry validation is required later. Software tolerance limits such as 1,000 kg are not competition limits. |
| 180-second active-time limit and stoppage at expiry | Implemented in the updated Unity Player | The persistent native timer advances only for active physics steps. On expiry Unity freezes the bout. A valid same-step elimination takes priority. The test controller applies Article 7's time-limit rule to eligible test bouts. |
| 10-second controlled-movement immobilization decision | Not implemented | Add movement demonstration, engagement exclusions, and pause-safe countdowns. Current HP/energy KOs are immediate. |
| Unrestricted holding | Supported by current behavior | No holding timer, compulsory release, retreat requirement, or re-grip cooldown is required. |
| Complete out-of-arena adjudication | Not implemented | Add external elimination areas and main-body detection, rather than labeling all falls as pitting. |
| Judges' scoring | Supported for time-limit results requiring human judging | Three human scorecards yield a separate durable judges' decision under Article 7. The native time-limit record is preserved. |
| Surrender, warnings, and best-of-three results | Not implemented | Referee actions and match-level aggregation remain manual. |
| Excluding technical faults from competitive losses | Incomplete | Some checkpoint/physics errors currently trigger failure. Classify them separately as technical interruptions or void bouts. |

Until these gaps are addressed, supervised test matches may follow this draft manually, but the system must not be described as fully enforcing it automatically. Suggested implementation order is inspection and fault classification, immobilization and out-of-arena decisions, then referee actions and match records. Pause quotas, recovery deadlines, and holding limits are not implementation requirements.

## References and Review Basis

- [BBC Robot Wars, "The battle rules" (2016 article mirror)](https://bbcinsight.pages.dev/programmes/articles/20zGntPHlh74VX2MtHXz6xY/the-battle-rules): reference for the television competition's timing, KO conditions, judging, and format. The BBC original could not be fetched directly during the source review; the linked mirror is not a BBC-owned domain.
- [FRA Competition Regulations, 2024 Edition](https://www.fightingrobots.co.uk/documents/Competition-Regulations.pdf): a separate competition ruleset used as supplementary reference, not a claim that all its rules are identical to the television competition's rules.
- Current implementation: `display/README.md`, `display/wars.py`, `display/assembly.py`, `display/battery_defaults.json`, and `display/roster_runtime/source/Assets/Scripts/WarsBattleRuntime.cs`.
