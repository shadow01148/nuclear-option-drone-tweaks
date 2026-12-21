# Findings: DroneTweaks is inert and drones still RTB

Date: 2026-12-20. Evidence: code in this repo plus public Nuclear Option 0.35 modding/decompile notes
(`simonsimme/Ground-Controll-RTS`, `JRascall/cromwell-3d`, Nuclear Option wiki). No game assemblies were
available locally, so none of this is runtime-verified.

## Root cause 1: the drone filter matches nothing

`DroneTweaksPlugin.Update()` tracked only aircraft whose `definition.unitName` contained an obsolete
drone designation that no aircraft in the game carries.
The only drone in Nuclear Option 0.35 is the **Q-4D Hammerhead** (internal dev name `UCAV1`), so the
filter never matched. `_trackedDrones`, `CombatAircraft`, `HeloAircraft` and `PatrolPoints` therefore
stay empty every scan, so `PreventRTB`, the `NoTarget` redirect and target splitting all do nothing.
This also explains why the README described the wrong drone.

Fix: match `"Q-4D"` or `"Hammerhead"` or, better, match by
`AircraftDefinition` reference. Log `definition.unitName` once to confirm.

## Root cause 2: RTB paths not covered even after the filter is fixed

- Only `AILandingState` and `AIHeloLandingState` are blocked in `Pilot.SwitchState`. Taxi, parked,
  transport and rearm states are not.
- `CombatAircraft`/`HeloAircraft` are rebuilt every scan (0.5 s default). A drone that entered
  `NoTarget` before the first scan, or whose state changed since the last scan, is not in the map and gets
  the vanilla behaviour.
- The `NoTarget` prefix does not reset `timeWithoutTarget`; it skips the original, but any other path
  that advances the timer still leads to landing.
- Helo drones only get the RTB redirect, never target splitting.
- Tracking is limited to drones of the local player's HQ while a local aircraft exists. Low-fuel and
  probability-of-success RTB can also use states other than the two landing states.

## What the vanilla AI does

`AIPilotCombatModes.NoTarget` counts no-target ticks and requests landing after about 15; its fuel check
sends the aircraft home when short. `AIHeloCombatState.NoTarget` flies to the nearest friendly airbase and
lands after about 15 s within 3 km. The current `NoTarget` prefix (skip original, overwrite
`destination`) is the right approach - it just never runs.

## Fix plan

1. Correct the unit filter, log a one-time sample.
2. Reset `timeWithoutTarget` in both `NoTarget` prefixes.
3. Extend the landing block to every return path observed at runtime (`AIPilotTaxiState`,
   `parkedState`, `AITransportState`, any rearm state) after logging `pilot.currentState?.GetType().Name`.
4. Handle helo drones in target splitting, not just RTB.
5. Fall back to the drone's own `NetworkHQ` when no local aircraft exists.
