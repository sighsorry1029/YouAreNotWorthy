# Runtime verification

This standalone .NET 8 executable checks a built YouAreNotWorthy DLL against a
local Valheim installation. It does not launch Valheim, deploy the plugin, or
modify a world, character, configuration, or generated reference file. Build the
plugin separately before running it. The verifier is intentionally outside the
plugin project and release package.

## Build and run

Requirements: a .NET SDK that supports targeting .NET 8, the .NET 8 runtime,
the plugin DLL and its dependencies, and a Valheim
installation with the original `valheim_Data/Managed/assembly_valheim.dll` for
the game version being checked.
The project reads `../../environment.props`. Command-line MSBuild properties
override its values, so a clean checkout does not need a machine-specific source
edit. `CorlibPath` overrides the Managed compile-reference directory.
The verifier references the original game assembly and
`UnityEngine.CoreModule.dll`; its standalone Harmony API is pinned to the
`Lib.Harmony` NuGet package, version 2.4.1.

From the repository root in PowerShell:

```powershell
$gamePath = 'C:\Program Files (x86)\Steam\steamapps\common\Valheim'
dotnet build YouAreNotWorthy.csproj -c Debug -p:DeployToGame=true
dotnet build Verification/RuntimeVerification/RuntimeVerification.csproj -c Debug
dotnet Verification/RuntimeVerification/bin/Debug/net8.0/YNW.RuntimeVerification.dll --repo . --game "$gamePath" --configuration Debug
./Verification/Verify-GameReferences.ps1
```

The verifier's `-c Debug` controls its own compilation. `--configuration Debug`
selects the **plugin** at `<repo>/bin/Debug/YouAreNotWorthy.dll`; use
`--configuration Release` for the release plugin. The default plugin
configuration is Debug. Both `--repo` and `--game` are required. `--plugin <path>`
can select an explicitly supplied DLL instead of `<repo>/bin/<configuration>`.
`--help` prints the accepted arguments. Missing paths, failed assertions, or
unsupported IL fail with exit code 1; a completed run returns 0.

Game/Unity compile references are not copied into the verifier output. It loads
original game assemblies from `--game` and checks the actual loaded path. Use
`--managed <directory>` to check the dedicated server's `valheim_server_Data/Managed`
with the same plugin DLL and client BepInEx dependencies. Runtime lookup also
searches BepInEx/core, `<repo>/Libs`, and the selected plugin DLL directory.
`Verify-GameReferences.ps1 -ManagedPath <directory>` checks all final DLL game
type/member references and rejects obsolete literal-field load/store instructions.

For before/after comparison, keep this verifier fixed and run it once with
`--repo <baseline checkout>` and once with `--repo <updated checkout>`. Build both
plugin DLLs first and use the same game installation for both runs.

## Optional PoV and COAH compatibility checks on Windows x64

Run the following command from the project root with a BepInEx directory that
contains Path of Valheiman. Supply the profile path used for the test.

```powershell
.\Verification\Verify-PoV.ps1 -BepInExPath $profileBepInEx
.\Verification\Verify-PoV.ps1 -BepInExPath $profileBepInEx -CoahDll $pathToCoahDll
```

The script builds only the separate .NET Framework 4.8 verifier and reads the
existing `bin\Debug\YouAreNotWorthy.dll`. Use `-PluginDll`, `-PoVDll` and
`-ManagedPath` to override the defaults. The selected Valheim installation
must have its original Managed directory and MonoBleedingEdge runtime.
Each case uses a separate process and loads the game's x64 Mono runtime.
The script prints the SHA-256 hashes of the selected plugins, HarmonyX and the game DLL.

The checks register the relevant YNW and PoV Harmony patches in both orders
and exercise `TryActivate`, `CheckDependencies`, `Install` and `Shutdown`. They check
the rewritten award, merchant and world queries, separation of personal keys
and shared markers, confirmed boss rewards, and rollback after a missing or
changed patch. Mono.Cecil creates in-memory variants with a new version and
MVID, a changed boss key calculation or an inverted purchase branch. It never
rewrites the installed files.

With `-CoahDll`, additional cases load Children of the Ancient Heart alone
and alongside PoV. They check both loading orders, arena and treasure reads,
the two arena reset sites, personal Cwanytyp queries and independent shutdown.
Active boss encounters survive integration shutdown and clear on world reset.
The checks also exercise missing patches, an unrelated
rebuild, a different reset key and a change to the next altar key requirement.

The harness uses HarmonyX 2.9's wrapper generation with an isolated patch
backend. It disables the global stack trace hooks in the test process and
does not redirect game methods. It injects the stock nesting depth and uses
an uninitialized ZoneSystem with an in-memory key dictionary to test reads
and leaving the scope. Plugin startup, live scope entry, networking, real
shop transactions and world persistence still require gameplay checks.

On a test server with COAH, check the
first and subsequent land/cargo conditions before and after the Elder and
Bonemass. Check a blank condition and a different configured boss. Defeat
Astronikus, restart the server and revisit the empty arena. Verify that
`coah arena renew` resets only Astronikus and permits another defeat.
Repeat with PoV enabled. Keep a second character out of the fights to check
personal rewards and Cwanytyp eligibility separately.

## What the .NET 8 verifier checks

- The compiled range check covers the strict 64 m 3D and 160 m horizontal
  boundaries, airborne bosses, diagonals, long-distance departures, proximity-only
  events and invalid positions. Boss damage credit uses the compiled server ledger
  with distinct peer objects, character profiles and boss encounters. Checks cover
  reports at 61 and 61.01 seconds before death (60 seconds plus reporting allowance),
  a refreshed hit, ownership handoff, a late hit following removal, nearby
  recipients, duplicate reports and a replacement connection. Rebirth cases
  check that distant credit requires damage in the recipient's generation,
  delayed credit retains its event time and the personal grant filter rejects
  stale events and mismatched recipients. The verifier also checks ordinary
  grants without a rebirth cutoff, the game's damage callback signature and
  Harmony targets. These isolated checks do not trigger an actual rebirth,
  load a character save or open a multiplayer connection.

- Personal/shared key classification, embedded default YAML validation/index compilation,
  the same read-only checks for the selected game's local progression.yml when present, and the
  1.0 spawn precheck followed by refusal when no eligible player exists.
- Children of the Ancient Heart 1.2.4 world markers pass through both the
  `GetGlobalKey(string)` and `RPC_SetGlobalKey` prefixes without a local player.
  Astronikus is personal once the server registers its prefab. Unrecognized
  flags with similar names keep the original reads and writes. The
  verifier runs the compiled YNW prefixes in isolation. Checking chest counts
  across a world save and restart requires a server running both mods.
- PoV 4.10.1/5.0.3 world-key classification and refusal of personal registration,
  including altar/vein placement, Blight scheduling, monolith rewards/sieges,
  salvage pins, combat setup and first-drop markers. Cases include long layouts,
  bare cooldown/siege/combat/total queries, casing, version/prefix boundaries,
  unrelated personal keys, and rejection as a configured personal defeat key.
  Existing valued-only monster-power, monolith-generation and dungeon-kind
  writes are also preserved without broad namespace exceptions.
  These classification checks do not invoke the Get/Set Harmony prefixes.
  World storage, RPC synchronization, PoV rewards and existing-save recovery
  still require game verification.
- Global-key query routing through re-emitted IL from the built YNW prefixes.
  The default policy covers registered defeat keys, vanilla interactions and
  YAML requirements. Checks cover removal of a key source, a world change,
  unknown RPC grant rejection and switching legacy personalization on and off.
  The API and mixed raid checks confirm that a query or raid condition cannot
  register an unknown world flag. Character commands still accept explicit
  non-reserved literals.
  Every defined enum is checked for personal/shared routing and preservation of
  the original result on passthrough. Undefined numeric values retain the
  observed fallback. Personal string cases check canonical spelling and both
  present/missing results; shared/value-bearing/empty strings retain passthrough.
  The enum reference catalog is also checked independently of observations.
  The diagnostic observer, player lookup and local-player field are substituted
  in this isolated test; no Unity clock or real character is accessed.
- CreatureSpawner condition routing through re-emitted YNW helper/prefix IL.
  Required/blocking personal and shared combinations check native delegation,
  shared-condition short-circuits, canonical key forwarding, and the independent
  direct Spawn guard (including preservation/clearing of its result).
  World reads, transform access and player eligibility are substituted; key
  classification and the routing decisions use the built plugin's code.
- Static Harmony targets (including merged ServerSync), dynamic YNW target
  factories, named arguments and injected field existence. Two optional
  InventorySlots hooks are explicitly skipped by the standalone verifier.
- All eight vanilla methods transformed by YNW, including interaction key writes
  and location-icon transport/UI queries. Branches are widened during test IL
  emission; the production transpiler output itself is unchanged.
- The exact reflected overloads and expected original call patterns used by the
  SpawnSystem.UpdateSpawnList, CreatureSpawner.UpdateSpawner, and
  Character.OnDeath transpilers.
- The **actual transpiler methods from the selected plugin DLL**, including the
  expected replacement calls and disappearance of the replaced original calls.
- Re-emission and JIT compilation of the transformed IL, preserving local
  variables, branch labels and supported exception regions.
- The actual private `RestrictionEvaluator.ResolveEffectiveTier` method, reached
  through a small typed dynamic delegate. Cases cover a missing resolver,
  cached ranked and cached null results, direct requirement floors, repeated
  lookups after a cache miss, strongest ingredients in a production path,
  easiest alternative paths, an unclassified alternative in both orders,
  multiple production steps, and self cycles with/without a direct requirement.
  These cases construct graphs; they do not copy the resolution algorithm.

Tier tests instantiate uninitialized managed ItemData/SharedData objects as graph
identities and leave `m_dropPrefab` null. They exercise neither Unity object
construction nor prefab lookup. A broken private test seam causes an explicit
failure; the harness does not silently skip the affected checks.

Two informational lines report managed bytes allocated by 1,000 warmed cached
lookups, for a ranked result and a null result. The loop uses the same typed
delegate as the functional checks, with no reflection argument-array allocation
per call. Allocation totals are comparison data, not pass/fail thresholds and
not a Unity performance measurement.

## Limits and remaining game checks

The transformed game methods are **JIT-compiled but never invoked**.
Direct calls to Unity `InternalCall` methods in the verification IL are replaced
with signature-compatible stubs that return defaults. No gameplay behavior is
inferred from those stubs. The small decoder handles the installed targets; it
is not a general-purpose replacement for Harmony's patch pipeline and rejects
unsupported forms such as `calli`.
The YNW query tests separately execute re-emitted plugin methods with the
explicit boundary substitutions above. They do not measure frame time or
verify actual player eligibility, network ownership, Unity object lifetime,
diagnostic file writing, or exception logging in the game.

This run does not call plugin Awake/PatchAll, combine patches from other mods,
test Harmony priority/order/finalizers, or execute Unity's Mono/native runtime.
The verifier's NuGet Harmony version can differ from the installed BepInEx
Harmony version. Success therefore establishes a useful managed compatibility
check, not successful plugin initialization or real game execution.

Still verify in Valheim: startup and shutdown/event cleanup; remote client,
listen host, and dedicated server behavior; optional mod order and reflection;
network ownership and admin authorization; required/blocking spawn keys and
group spawns; snapshot readiness; UI lifecycle and frame costs; configuration,
save and public API compatibility; repeated requests and inventory quantity
conservation, including disconnects and owner changes. The tier cases do not
test runtime graph discovery, native prefab equality, cache invalidation,
concurrent changes, or every cyclic graph.

On a listen host and a dedicated server, have two characters hit the same boss.
Leave one in the fight while the other takes a portal beyond 160 m. Kill the
boss within 60 seconds and confirm that only the remaining fighter qualifies.
Repeat with an archer 120 m away horizontally and a large height difference.
Check both participants as the boss owner. Try a fresh config and an old one
with `BossDamageCreditSeconds = 0`. Both should grant the archer the key.
Repeat without a hit and after 65 seconds without another hit. In both cases
only the 64 m proximity rule should apply.

For LevelNStat, use disposable saves on a listen host and a dedicated server.
Check YNW alone, then both mods in either load order. Have two players damage
one boss. Rebirth one player, keep both players at least 64 m away in 3D but
less than 160 m away horizontally and kill the boss. Only the other contributor
should receive distant credit.
Repeat with fresh damage after rebirth, then test nearby credit separately.
Delay a pre-rebirth grant until after the reset and verify that it cannot
restore a key. Reconnect and check personal unlocks, the other character's
progress and shared world keys. Repeat across a boss ownership transfer.

During the return flight, test both immediate delivery and delivery delayed
until landing. Neither should unlock the item. A fresh event after landing
should unlock it. Repeat after an ordinary death without rebirth to verify
that the original contribution still counts within 60 seconds.

The optional integration reads the mirrored LevelNStat_RebirthCount and the
local character's LevelNStat_RebirthWorld and LevelNStat_RebirthTime. For a
matching world it resolves PlayerProgression.IsRebirthPending(Player) once
per process on first use. If the method is unavailable, check the warning
and verify that only automatic grants for affected characters are withheld.
Restart after replacing either DLL. Install matching YNW builds on every peer.
YNW reports carry world time, bounded by server receipt time. Vanilla global
key requests carry no event time, so that path uses server receipt time.

For PoV 5.0.3, check initial world placement and save/restart on a dedicated
server, shared coordinate synchronization with two clients, individual altar
discoveries and boss progress, azurite respawn, Blight scheduling, monolith
points/siege cleanup, salvage pin cleanup, combat-setting persistence, and
world-first loot bonuses. Missing keys and duplicate Warden altars in an already
affected save need separate inspection; these checks do not repair that save.

## Console command lifecycle checks

`ConsoleCommandVerification` invokes the built plugin's two command owners with
the original game's protected `Terminal.commands` field in an isolated process.
It checks registration identity, flags and tab options, repeated registration,
owned-entry removal, preservation of a foreign replacement, re-registration,
repeated shutdown, and independent cleanup of the two owners. The registry is
restored in `finally`. No console action or network request is executed.

Pre-existing name conflicts and an unavailable registry reach the plugin's
warning logger, which also initializes ServerSync. The baseline DLL cannot run
that initialization without BepInEx's Unity `ThreadingHelper.Instance`. These
warning paths are reviewed in the diff but are not executed by this standalone
test; check them in Valheim. The harness does not stub plugin initialization.
