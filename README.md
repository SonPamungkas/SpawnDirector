<img width="2048" height="1152" alt="NOSEX (2)" src="https://github.com/user-attachments/assets/badb6352-abcf-4877-a53c-07062f81e419" />

# Spawner Equalizer Xpediter

Combined 2 of my outdated mods: hangar spawn control from `Spawn Control` with air and ground supply equalization from `Equalizer` into a single plugin.

## Features

<img width="500" height="300" alt="image" src="https://github.com/user-attachments/assets/a4015b10-4d7c-4e25-8991-a9b1491630dc" />
<img width="500" height="300" alt="image" src="https://github.com/user-attachments/assets/9b796b22-613e-468e-98db-dd0b93f2d5ef" />

- **Spawnpoint & Dimension-Based Hangar Controls (`1. Ground`, `2. Ship`)**:
  - Organizes toggles by **Spawnpoint (`Length x Width`)** sections containing per-aircraft **`(Length x Width)`** toggles for all standard vanilla and modded aircraft. Treat it as a suggestion and not a hard limit.
 
<img width="1193" height="300" alt="image" src="https://github.com/user-attachments/assets/63d4f578-0505-41a2-8e86-318830e4715f" />

  - Classifies each spawner (`Elevator`, `VTOL Elevator`, `Helipad`, `Deckspawn`, `Pad`, `VTOL Hangar`, `Hangar`) from `Hangar` fields (`elevator`, `doors`), `availableAircraft` `verticalLanding` composition, and `Airbase.verticalLandingPoints`.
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

<img width="602" height="107" alt="image" src="https://github.com/user-attachments/assets/bb9c2863-0813-4ee3-b148-be90d2a9b818" />

- **Dynamic Faction Control (`5. Faction Control`)**:
  - Populates faction filters dynamically from `Encyclopedia.i.factions` (`All` plus each registered `factionName`) for both aircraft and modded vehicles in a dedicated section. (NEVER INCLUDE VANILLA VEHICLE INTO THE LIST)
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
