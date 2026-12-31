<img width="2048" height="1152" alt="nosex" src="https://github.com/user-attachments/assets/bc6770f2-daab-4961-96ad-5a9adaa735dd" />

# Spawn Equalizer Xpediter

Combined 2 of my outdated mods- hangar spawn control from `Spawn Control` with air and ground supply equalization from `Equalizer` in a single futureproofed plugin.

## Features

<img width="916" height="872" alt="image" src="https://github.com/user-attachments/assets/a4015b10-4d7c-4e25-8991-a9b1491630dc" />

- **Spawnpoint & Dimension-Based Hangar Controls (`1. Ground`, `2. Ship`)**:
  - Organizes toggles by **Spawnpoint (`Length x Width`)** sections containing per-aircraft **`(Length x Width)`** toggles for all standard vanilla and modded aircraft.
  - Dynamically classifies each spawner (`Elevator`, `VTOL Elevator`, `Helipad`, `Deckspawn`, `Pad`, `VTOL Hangar`, `Hangar`) from `Hangar` fields (`elevator`, `doors`), `availableAircraft` `verticalLanding` composition, and `Airbase.verticalLandingPoints`.
  - Measures ship elevator dimensions directly from the physical lift platform (`AnimatedPhysicsSurface` / vertical-lift `HangarDoor` colliders & meshes); non-elevator ship spawners and land spawners use the largest default aircraft (`Length x Width`) in their native list.
  - Orders multi-spawner units dynamically from Bow to Aft and Port to Starboard using local prefab coordinates, with automatic numbering on colliding labels.
  - Derives default modded aircraft permissions from each hangar's measured footprint and `verticalLanding` capability.
  - Evaluates faction restrictions against the hangar's actual owning `FactionHQ`.
  - Caches `Hangar.GetAvailableAircraft()` results per hangar via `ConditionalWeakTable` and invalidates only when settings change.

<img width="500" height="300" alt="image" src="https://github.com/user-attachments/assets/9fe6a628-12fc-4f43-96a4-8b30b0f30a02" />
<img width="500" height="300" alt="image" src="https://github.com/user-attachments/assets/6321e0d2-cdfc-4831-ba31-ef95ce277b02" />

- **Air & Ground Supply Equalization (`3. Aircraft Equalization`, `4. Vehicle Equalization`)**:
  - Snapshots pure-vanilla definitions at `Encyclopedia.AfterLoad` (before mod loaders mutate `Encyclopedia`).
  - Equalizes modded aircraft by `rankRequired` tier on `FactionHQ.OnMissionLoad` and `FactionHQ.AddSupplyUnit` (covering both `Factory.Produce` and `FactionHQ.AddConvoy`), using per-HQ fractional remainder accumulation and removing matched modded aircraft from `restrictedAircraft`.
  - Equalizes modded ground vehicles linked to a chosen vanilla `VehicleDefinition`, queueing them natively through `FactionHQ.VehicleSupply` and `VehicleDepot` alongside vanilla vehicles.
  - Automatically detects stationary ground vehicles (`!mobile` or zero onroad/offroad top speed) and blocks `VehicleDepot.TrySpawnVehicle` for them while keeping them linked in inventory for aircraft cargo deployment.
  - Suppresses equalization during `Aircraft.ReturnToInventory`, `WeaponManager.ReturnWeapons`, and `Player.UserCode_CmdReturnAirframe*` to prevent duplicate supply from returns/refunds.
- **Dynamic Faction Control (`5. Faction Control`)**:
  - Populates faction filters dynamically from `Encyclopedia.i.factions` (`All` plus each registered `factionName`) for both aircraft and modded vehicles in a dedicated section.
- **Global Settings (`0. Global Settings`)**:
  - `Reset All to Default` button
  - `Equalize Enabled` (default: `true`)
  - `Anti-Cheat Refund Block` (default: `true`)
  - `Allow All Aircraft Everywhere` (default: `false`)
  - `Allow Ships to Spawn All` (default: `false`)
  - `Allow Land Bases to Spawn All` (default: `false`)
  - `Allow All VTOLs on Helipads` (default: `false`)
  - `Strict Predesignated Spawns Only` (default: `false`)
  - `Verbose Logging` (default: `false`)
- **Blueprinter Compatibility**:
  - Soft-hooks `Blueprinter.PatchRunner.ApplyAllOps` and waits for `MainMenu` before building unit/hangar catalogs and binding configs.
