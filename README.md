# Drone Tweaks — Nuclear Option

BepInEx 5 / Mono plugin (singleplayer only) for tweaking friendly Q-4D Hammerhead drone targeting behavior so bulk-launched drones split across targets instead of swarming a single unit.

## Features

- **Target splitting (`MaxDronesPerTarget`, default `0` = dynamic)** — when `0`, evenly distributes friendly Q-4D Hammerhead drones across all detected targets (`ceil(drones / targets)`). Set a positive number to enforce a fixed per-target cap. Excess drones are reassigned to the nearest other target already detected by your drone swarm.
- **RTB block (`PreventRTB`, default `true`)** — cancels `Pilot.SwitchState(AILandingState)` for friendly Q-4D Hammerhead drones (low fuel, `outOfAmmo`, and no-target timeout triggers) so they keep patrolling indefinitely.

## Build

```powershell
dotnet build DroneTweaks.csproj -c Release
```

Output: `bin\Release\NuclearOption-DroneTweaks.dll` -> `<game>\BepInEx\plugins\DroneTweaks\`.
