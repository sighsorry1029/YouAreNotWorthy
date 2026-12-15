# Changelog

## 1.2.0

- YNW now leaves unknown global keys shared by default so other mods can save their world progress. Known vanilla progression keys and personal keys listed in `progression.yml` or `locations.yml` stay personal.
- The server automatically detects defeat keys declared by registered creatures, including Monstrum's `defeated_asmodeus`, and syncs them to clients. Check `handling` in the server's `keys.reference.yml` to see how YNW treats each key.
- If your server relied on 1.1.7 personalizing unknown flags, set `PersonalizeUnknownGlobalKeys = true` under `[Progression]` in `sighsorry.YouAreNotWorthy.cfg`. Existing character keys and world records are preserved. A key saved only on a character will not satisfy a shared world check.
- Players less than 64 metres from a boss when it dies still earn the key without attacking. This distance includes height.
- Direct hits in the last 60 seconds also qualify if you stay connected on the same character and are less than 160 metres horizontally from the boss when it dies. This still covers airborne bosses while excluding players who leave the fight for a distant base.
- The 60-second window is fixed, with one extra second for hit reporting. Servers that previously set `BossDamageCreditSeconds = 0` now grant damage credit too.
- For mod authors, `QueryLocal` and `QueryPeer` now use the same key policy. Unknown flags return `SharedPresent` or `SharedMissing` by default when world data is available.
- Update the host or dedicated server and all clients to YNW 1.2.0 together.

## 1.1.7

- Fix a treasure generation loop with Children of the Ancient Heart (COAH), tested with 1.2.4. Dedicated servers now recognize COAH's saved chest, dungeon, castle and altar progress.
- Astronikus stays defeated across server restarts. To fight him again, a server admin can use `coah arena renew`.
- Land chests and cargo now check the world's boss kills for COAH's `defeated_*` altar key requirements. By default, the Elder unlocks the first key and Bonemass unlocks the next two. YNW still awards boss keys individually, and Cwanytyp still checks each character's own keys.
- COAH and Path of Valheiman share the same world boss records. If an older world has only personal keys for a boss, defeat that boss again to record the kill in that world.
- Update the host or dedicated server and all clients to YNW 1.1.7 together.

## 1.1.6

- Add optional compatibility with Path of Valheiman (PoV), tested with 7.5.7. YNW decides who earns a personal boss key. PoV can still share its own achievements, points and Halls locations with other players.
- Use the world's boss kills for Blight progression, biome difficulty, boss stars and spawn conditions in mirrors and Blight zones. The guaranteed first mirror totem now applies once per world.
- Hallvard and Sigrid use world progress when restocking. Each buyer needs their own boss key for a locked boss room. The server checks eligibility before reserving the item. Existing stock stays until the next refresh.
- Existing personal keys are preserved. If an older world has no record of a boss kill, defeat that boss again to unlock its world progression.
- Update the host or dedicated server and all clients to YNW 1.1.6 together.

## 1.1.5

- Reduce boss hit reports in co-op. Each character's first direct hit on a boss is reported immediately; repeated hits from that character are reported at most once per second, even when players take turns attacking. A new character, rebirth or boss ownership change starts fresh.
- The server allows one extra second for distant boss credit to account for unreported repeat hits (61 seconds from the last report at the default). Setting `BossDamageCreditSeconds = 0` still gives proximity-only rewards.
- Update the host or dedicated server and all clients together.

## 1.1.4

- Skip ordinary use and equipment restrictions for 66 specific NPC and test items, including `ShieldIronSquare` and selected `FW_` and `SP_` prefabs. These items also disappear from `items.reference.yml` by default. Other mods can still use the same prefixes.
- To restore a restriction, add the exact prefab ID to a tier's `resources` in `progression.yml`. A shared `$item_` token can affect multiple items.
- Keep door and offering checks and recipe-based progression for other items. Equipment rechecks, InventorySlots integration and public API v2 now use the same default exclusions. No new dependency is required.
- Update the host or dedicated server and all clients together.

## 1.1.3

- Support rebirth in the optional LevelNStat mod. YNW checks the recipient, generation and event time so delayed boss rewards cannot restore progress from a previous generation. Automatic grants pause during the return flight.
- After rebirth, deal fresh damage to qualify for distant boss credit. Nearby players can still earn keys without attacking once the return is complete.
- Reduce loading work by scanning each prefab hierarchy once when identifying processing stations for item restrictions.
- Update the host or dedicated server and every client to YNW 1.1.3 together. The personal reward messages have changed even when LevelNStat is absent.

## 1.1.2

- Ranged fighters can now earn a boss's progression key at any distance if they dealt direct damage to that boss in the last 60 seconds and stayed connected on the same character. Players less than 64 metres from the kill still qualify without attacking.
- Set `BossDamageCreditSeconds` under `[Progression]` in the host or dedicated server’s `sighsorry.YouAreNotWorthy.cfg` to adjust the window, or set it to `0` for distance-only rewards. Pet attacks and later fire or poison damage do not refresh the timer.
- Install YNW 1.1.2 on the host or dedicated server and on every client.

## 1.1.1

- Fix a Valheim 1.0.30 startup error that disabled YNW when it read `defeated_queen` in `progression.yml`, including the built-in default. Existing configurations work without edits.
- Read global key numbers from the running game. Queen, Fader, Frozen King, troll and surtling kills remain personal progression. World settings such as `activeBosses` and `AshlandsOcean` stay shared.
- Update the BepInExPack dependency to 5.4.2360. Install YNW 1.1.1 on the host or dedicated server and on every client.
- Add an English configuration and command guide. The README now shows how to keep personal raids and creature spawns while turning off item restrictions.

## 1.1.0

- Reduce overhead in shared world-option queries used by creature AI and building checks. Known shared enum keys now pass directly to the game's lookup without repeated string conversion, observation or classification.
- Reuse resolved personal-key names and classify creature spawn requirements once per check, reducing duplicate work without adding persistent caches.
- Preserve personal progression, Path of Valheiman shared-key compatibility, spawn safeguards, public API v2, configuration and save formats. Update YNW on the host/server and clients.
- Add isolated regression checks for enum and string queries, canonical key names, the key reference catalog, and shared/personal spawn conditions. FPS gains have not been measured in-game.

## 1.0.10

- Extend Path of Valheiman compatibility for the world records used in 5.0.3: Warden and Power altar placement, azurite vein placement, Blight scheduling, and the starting path altar.
- Preserve shared monolith reward and siege records, salvage map markers, world combat setup, and world-first loot bonuses. Handle bare-name queries as well as valued writes where PoV uses both.
- Keep PoV's individual progression and altar discoveries, YNW's personal boss progression, public API v2 and save formats unchanged. Only identified world keys are reserved; no PoV dependency is added. Update YNW on the host/server and clients.
- Add regression checks for the new world keys, similarly named personal keys, valued records and rejection of shared keys as personal requirements.
- Existing saves are not migrated or repaired. Back up affected worlds before loading: missing Warden placement records can cause PoV to place altars again even when older objects exist. Duplicate altar cleanup and reconstruction of blocked world records require separate inspection.

## 1.0.9

- Fix Path of Valheiman 4.10.1 world records being blocked or converted into personal keys: monolith layout, placement, reset, completion and cooldowns, plus runestone discovery, dungeon completion and legacy place records.
- Preserve PoV's native character records and YNW's personal boss progression. Only the identified world-key families are shared; no PoV dependency is added. Update YNW on the host/server and clients.
- Keep public API v2 and its existing signatures and result values. The reserved PoV keys now return shared-key results and cannot be configured as personal requirements.
- Add regression checks for PoV key families, long layouts, cooldown/total queries and similarly named personal keys.
- Existing saves are not migrated or repaired. Back up affected worlds before loading: if PoV's reset marker is missing, its own initialization can remove existing world monolith completion records.

## 1.0.8

- Add read-only API v2 item-use checks for the local character and authenticated server peers, allowing integrations to waive item costs while preserving progression requirements. Unavailable item or character data does not authorize use; existing key-query contracts are preserved.
- Support BossRules 1.1.2 personal first-victory Queen and inner Frozen King summons. The external Frozen King gate remains paid, and final completion uses `defeated_frozenking_p3`. Install both updated mods on the host/server and clients.
- Reuse the existing item-tier cache and personal-key snapshots without changing saved keys or progression YAML. The new strict item-use API does not apply an administrator/debug bypass; existing native item restrictions are unchanged.
- Add API contract and result regression checks, and update the BepInEx package requirement to 5.4.2351.

## 1.0.7

- Increased the personal-key grant radius from 32 to 64 metres so nearby players can receive progression credit from large or airborne enemies more reliably.
- Simplified item-reference write states and centralized console-command registry ownership checks without changing commands, permissions, or network behavior.
- Added regression checks for console-command registration, replacement safety, repeated shutdown, and client/server game-assembly compatibility.
- Rewrote the package description with concise Valheim multiplayer, personal progression, raid, spawn, item-tier, and server-sync search terms.

## 1.0.6

- Added compatibility with Valheim 1.0.7, including updated spawn, tooltip, item-stand, location-icon, and private Harmony targets.
- Fixed Vanilla boss progression keys being misclassified after the `GlobalKeys` layout changed.
- Updated the embedded ServerSync implementation for the new `ZRoutedRpc.Everybody` constant contract.
- Kept YouAreNotWorthy active when an installed InventorySlots version fails before registering its own patches; only the unavailable optional hooks are skipped.
- Added 42 Valheim 1.0.7 resources to the default progression map, including Deep North materials under `defeated_fader`, while preserving production-path inheritance and existing tier assignments.
- Expanded compatibility checks to validate original client and dedicated-server assemblies, Harmony targets, transpilers, and both embedded and installed progression configuration.

## 1.0.5

- Reduced allocations during repeated item-tier checks and personal-key grants while preserving progression rules.
- Consolidated identical administrator RPC checks without changing authorization or network messages.
- Added a reproducible managed regression harness for item-tier resolution and spawn/death transpilers.
- Added automatic local game DLL updates after successful Debug builds with `DeployToGame=true`.
- Removed outdated resource counts from the progression documentation.

## 1.0.4

- Added per-character minimap visibility rules through the new ServerSynced `locations.yml`.
- Added Expand World Data location-prefab resolution while preserving custom icon, size, and animation tokens.
- Added independent validation, hot reload, and last-known-good handling for location rules.

## 1.0.3

- Fixed personalized GlobalKey queries for remote players on dedicated servers.
- Fixed boss and event personal keys not reaching nearby remote players on dedicated servers.

## 1.0.2

- Fixed dedicated-server admins being rejected by client-side ServerSync checks for `ynw:keys` and `ynw:items refresh`.
- Fixed runtime peer authentication to use Valheim's public connected-peer APIs.
- Fixed `ynw:keys players` excluding connected characters whose `Player` object was not instantiated on the dedicated server.

## 1.0.1

- Fixed personal progression restrictions for ItemStand-style boss altars such as Moder and Yagluth.
- Hardened personal-key distribution and fallback handling to avoid lost progression on failed requests.
- Improved item-tier resolution, generated item references, and InventorySlots compatibility diagnostics.
- Improved startup cleanup and compatibility with modded SpawnSystem patches.

## 1.0.0

- Initial release.
