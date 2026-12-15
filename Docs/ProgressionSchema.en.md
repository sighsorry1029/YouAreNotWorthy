# You Are Not Worthy configuration and command guide

YNW tracks supported progression keys on each character. Two players in the same world can qualify for different trades, items, map icons, raids and spawns. World modifiers, seasonal flags and keys that carry a value still belong to the world.

## Where to edit

Install the same version of YNW on the host or dedicated server and every client. Start it once to create the files in `BepInEx/config/YouAreNotWorthy/`. For multiplayer, edit the **host or server** copies.

| File | Purpose |
| --- | --- |
| `progression.yml` | Define extra creature-kill rewards and item tiers. |
| `locations.yml` | Choose which location icons require a personal key. |
| `keys.reference.yml` | Look up discovered world and personal keys, defeat sources and raid keys. Generated after the world loads. |
| `items.reference.yml` | Look up item prefab names and their final requirements for the server's installed mods. Generated when the item database is ready. |

YNW watches the two configuration files independently. A valid edit takes effect on the server and syncs to connected clients in memory. An invalid edit leaves that file's last working rules active. On first startup, YNW can use embedded defaults if the local file is invalid. Connected players keep their own files for use outside the server session. The two reference files are reports; editing them has no effect.

## Which keys are personal?

The host or dedicated server controls this setting in `BepInEx/config/sighsorry.YouAreNotWorthy.cfg` and syncs it to clients.

```ini
[Progression]
PersonalizeUnknownGlobalKeys = false
```

By default, YNW personalizes known vanilla progression keys, defeat keys declared on registered creature prefabs, and personal keys named in `progression.yml` or `locations.yml`. For example, Monstrum's Asmodeus declares `defeated_asmodeus` on its prefab. A `defeated_` prefix alone does not qualify a key.

Other global keys keep their original reads and writes. A raid, spawn rule or query that mentions a key does not make it personal. Check `handling` in the server's `keys.reference.yml` after loading the world. Restart the world after changing content mods.

If your server relies on YNW 1.1.7 personalizing unlisted flags, set the option to `true`. This can block other mods from saving new world records. Valued keys and reserved world records stay shared in both modes. Changing the setting does not copy, delete or convert saved keys. An unlock stored only on a character will not satisfy a world check.

## Item tiers and creature kills

### Boss damage credit

Players less than **64 metres** away in three dimensions qualify without attacking.

Players farther away can also qualify if they dealt direct damage to that boss in the last **60 seconds** and stayed connected on the same character. They must be **less than 160 metres away horizontally** when the boss dies. The server uses its latest player positions when it processes the death. An archer 120 metres from Moder on the map can qualify regardless of her altitude. An archer who takes a portal to a base 3 km away and stays there misses the reward.

The 60-second window is fixed. YNW ignores any old `BossDamageCreditSeconds` entry in the server or client configuration, including `0`. The first hit is reported immediately. Repeat hits are reported at most once per second per attacker, so the server accepts a report up to 61 seconds before the kill.

Credit follows the individual boss when another player takes over its simulation. A separately spawned boss or phase has its own timer for each attacker. A player's direct weapon hit counts, including the impact of an arrow. Pet attacks and later fire or poison ticks do not refresh the timer. Ordinary creature kills, offerings and other interactions keep their distance rule. Tracking starts fresh on a world restart.

### YAML rules

Each top-level name in `progression.yml` defines a tier, except the reserved field `defeatKeys`. Put tiers in order from lowest to highest. Names such as `BlackForest` are labels and work in every biome.

```yaml
defeatKeys:
  - prefabs: [Serpent]
    key: defeat_serpent

Meadows:
  - Wood
  - Stone

BlackForest:
  requiredKey: defeated_eikthyr
  resources:
    - Bronze
    - HardAntler

SerpentItems:
  requiredKey: defeat_serpent
  resources:
    - SerpentMeat
```

- **Add a kill reward.** Give each rule a nonempty creature prefab list and one personal key. All listed prefabs award the same key. When a matching creature dies, active players **less than 64 metres away** qualify, using straight-line distance including height. The killing blow gives no special entitlement. Creatures that already set a supported defeat key normally need no extra rule.
- **Require a key.** Use a mapping with a nonempty `requiredKey` and an optional `resources` list. A tier with only `requiredKey` assigns no items directly. To remove one tier's key, use a resource list as shown for `Meadows`. A blank `requiredKey:` or `BlackForest: {}` fails validation.
- **Keep personal raids and spawns while disabling all item tiers.** Keep only the `defeatKeys` block if you use custom kill rewards. To disable those rewards too, replace the **whole file** with `{}`. Built-in boss progression still works. A blank file is invalid.

### How an item gets its requirement

Use internal prefab names or item tokens such as `$item_BlackCore`. YNW trims whitespace, strips a trailing `(Clone)` and a leading `$item_` or `$`, then compares lowercase letters and digits. For example, `Black_Core`, `black-core` and `$item_BlackCore` identify the same resource. Assign each resource only once.

An item inherits the highest tier among the ingredients in a recipe, cooking, fermentation or smelting path. If it has multiple production paths, YNW uses the easiest path. A directly assigned tier sets a minimum rank. Only the final tier supplies a key, so a higher unrestricted tier can produce an unrestricted result even if a lower tier has a key. Check `items.reference.yml` to see the result for a specific item.

| Default tier, in rank order | Required personal key |
| --- | --- |
| Meadows | None |
| BlackForest | `defeated_eikthyr` |
| Swamp | `defeated_gdking` |
| Ocean | `defeated_gdking` |
| SerpentItems | `defeat_serpent` |
| Mountain | `defeated_bonemass` |
| Plains | `defeated_dragon` |
| Mistlands | `defeated_goblinking` |
| AshLands | `defeated_queen` |
| DeepNorth | `defeated_fader` |

Updates preserve existing user YAML. Compare your file with the [shipped progression rules](../Config/progression.default.yml) to adopt new resources. Applying a change also rechecks equipped items and can unequip gear whose requirement the character no longer meets.

### What item restrictions cover

Players can collect, store, trade and craft items before unlocking them. YNW checks the final action, including equipping gear or ammunition, consuming food or mead, offering a boss item, activating an altar after placing its offerings, and using a physical key on a locked door. InventorySlots equipment routes also check the requirement. Putting an item in a quick slot or placing an offering on a stand is allowed.

A locked door can require both the physical item and its personal progression key. For example, the default rules assign `CryptKey` to the Swamp tier. Once an eligible player opens a door, others can pass through the shared open door. A server administrator can bypass item restrictions by enabling vanilla debug mode. Admin commands require admin rights alone.

## Location icons

In `locations.yml`, map a location's internal prefab name directly to one personal key. These are the [shipped location rules](../Config/locations.default.yml).

```yaml
Vendor_BlackForest: defeated_eikthyr
Hildir_camp: defeated_eikthyr
BogWitch_Camp: defeated_gdking
```

Leave a prefab out to allow its icon, or use `{}` as the whole file to disable YNW's icon restrictions. Use the location prefab even when Expand World Data assigns its own display token. For example, an EWD entry with `prefab: Dolmen01` and `iconAlways: Hammer,2,pulse` takes the YNW rule `Dolmen01: defeated_eikthyr`. The icon keeps its appearance.

Icon visibility updates on the next vanilla map refresh, normally within about five seconds of a key change. The underlying location data is shared. Unresolved locations, manual pins and saved Vegvisir pins remain visible according to the game's own rules.

## Raids, spawns and multiplayer keys

Supported deaths grant keys around the dead creature. Hildir chest returns, supported boss offerings and Vegvisir interactions use the trader, altar or stone as the centre. A supported write without an event position uses the requesting player's position when available. If YNW cannot identify the source, it blocks the personal-key world write and skips the grant. World modifiers and reserved shared records, including supported Path of Valheiman world records, keep their world-wide scope.

YNW follows the world's **Player based raids** setting. When the setting is on and an event defines alternate known-item or player-key conditions, the game uses those conditions. Otherwise YNW checks personal progression keys for the relevant player and shared conditions for the world. With the setting off, raids with personal requirements select eligible player locations.

A progression-gated creature spawn needs an eligible player. Spawners with both a required and a blocking personal key check them against the same player. Raid instances, spawn timers and creatures are shared, so a veteran visiting a newcomer's base can still trigger enemies there.

## Admin commands

Run these commands in the console. For character changes, start with `ynw:keys players` and copy the target's **17-digit SteamID64**. The target must be online through the Steam backend with their character loaded.

| Command | Result |
| --- | --- |
| `ynw:keys players` | List connected Steam players with loaded characters and their IDs. |
| `ynw:keys list <SteamID64>` | List the current character's native personal keys. |
| `ynw:keys add <SteamID64> <key>` | Grant one personal key to that character. |
| `ynw:keys remove <SteamID64> <key>` | Remove one personal key. A later progression event can award it again. |
| `ynw:items refresh` | Rescan the server's loaded items and update its `items.reference.yml`. |

Use the spelling shown by `list`, the reference file or the mod that defines the key. Empty keys, keys containing whitespace, valued keys and reserved world keys are rejected for add/remove. Editing a character's keys does not change how YNW handles global keys of the same name. The server verifies the requester's admin status and the target's current connection. Character names, offline saves and crossplay identities cannot serve as targets.

Adding or removing a key changes the same character data used by vanilla raids and other mods. YNW requests a normal profile save after a change. If saving fails, it reports a warning and the change is still present in memory.

`ynw:items refresh` uses the server's **currently applied** rules and loaded prefabs. After editing YAML, wait for `progression.yml reloaded and synchronized.` before running it. A remote admin can request the scan; the server writes the file and keeps its timestamp if the contents match.

### Reading the item report

An entry such as `ArmorBronzeChest, defeated_eikthyr` gives the prefab and its final key. A prefab listed alone has no resolved requirement. Entries are grouped by prefab owner and the game's item type, with unrestricted items first. Ordinary crafting materials can contribute to tiers without appearing as usable items in the report. Items discovered only during a modded interaction may also be absent.

## Requirement messages and translations

The tooltip and blocked-use message name the missing requirement. Hildir chest-return keys produce a *Find* message for the corresponding chest. Known creature sources produce *Defeat* or *Defeat either*. An unknown source produces *Obtain* followed by the key. The blocked message has a one-second cooldown.

To customize the text, place one file named `YouAreNotWorthy.<Valheim language name>.yml` anywhere under that client's `BepInEx/` directory. For example, `YouAreNotWorthy.English.yml` can use the following templates.

```yaml
blocked: "You are not worthy!"
defeat: "Defeat $1!"
defeatEither: "Defeat either $1!"
find: "Find $1!"
obtain: "Obtain $1!"
```

You may supply just one of the five entries. `blocked` takes no numeric placeholder. The other four require `$1` for the target and accept no other numeric placeholder. A valid file overrides only the supplied messages. With Korean selected, omitted messages use built-in Korean. Languages without an embedded translation use English. If the YAML or any supplied entry is invalid, YNW ignores the entire external file and uses those same language defaults.

Translation files are local to each client. Restart after adding, moving or renaming one. To reload edits to an already discovered file, restart or switch to another language and back. If two files match the selected language, YNW uses its built-in defaults.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| An edit appears to have no effect | Edit the host/server file. Check the log for validation errors and the reload message. Both YAML files must contain one root mapping. |
| A tier is rejected | Check for an empty resource list in a list-form tier, a blank or missing `requiredKey` in a mapping, duplicate normalized resources, or conflicting capitalization of the same personal key. |
| A location rule is rejected or misses its target | Use the filename `locations.yml` with exactly that casing. Use one prefab and one personal key per entry. Check for duplicate prefab names after normalization and for display tokens used in place of prefab names. |
| A player missed a kill reward | Proximity credit requires less than 64 metres in three dimensions. For a boss kill outside that radius, check horizontal distance at death (under 160 metres), direct damage in the last 60 seconds and continuous connection on the same character. Custom deaths that bypass the game's death method may need integration. |
| Settings came from an older release | Recreate old `locationIcons` entries in `locations.yml` using current location prefab names. YNW does not migrate a separate `ResourceMap.yml`, versioned progression schemas, old `killKeys` rules or saved character keys. Back up customized files before converting them. |
| A restriction works in vanilla but not in a modded interaction | Check whether the other mod uses the usual equip, consume, offering, raid or spawn path. A custom path may need to call the [public integration API](../API/YouAreNotWorthyApi.cs). |
