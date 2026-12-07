# You Are Not Worthy

Two Vikings can share a world and reach the same trader at different stages of the game. You Are Not Worthy (YNW) uses each character’s progress to decide what they can buy or use, which map icons they see, and which raids or creature spawns they can trigger.

![Trader showing different stock based on character progress](https://i.ibb.co/WNy7zLSB/merchantlocked.png)

*Trader stock depends on what each character has unlocked.*

![Item tooltip showing a missing progression requirement](https://i.ibb.co/spD7LCyn/itemslocked.png)

*Players can gather and craft gear early. Its tooltip shows what they still need before they can equip or use it.*

![Locked door showing the character’s missing requirement](https://i.ibb.co/Y7RPRSPq/doorlocked.png)

*A locked door can require both the physical key and the progress needed to use it.*

![Boss summon blocked by the offering’s requirement](https://i.ibb.co/jKJKD99/summonlocked.png)

*Boss altars check whether the character can use the offering.*

![Modded portal checking the player’s personal progression](https://i.ibb.co/gLRRZ0Ww/adminportalrestriction.gif)

*Other mods can use the same check for interactions such as portals.*

## Getting started

Install the same version of YNW on the host or dedicated server and on every player’s client. Start the game or server once to generate the defaults in `BepInEx/config/YouAreNotWorthy/`. For multiplayer, edit the files on the host or server. Valid changes sync to connected players automatically. If an edit fails validation, YNW keeps the last working rules for that file.

Players less than **64 metres** from a supported kill or interaction can earn its progression key. A player who directly damaged a boss can also earn its key from any distance if they stay connected. The default window is **60 seconds**, with one extra second to account for hit reporting. Adjust `BossDamageCreditSeconds` under `[Progression]` in the host or server’s `BepInEx/config/sighsorry.YouAreNotWorthy.cfg`, or set it to `0` for distance-only rewards.

YNW respects the world’s **Player based raids** setting. Enemies are shared once they spawn, so an eligible veteran near a newcomer’s base can still draw higher-tier enemies there.

## Adjusting progression

**Item tiers** go in `progression.yml`, ordered from lowest to highest. In this example, wood has no key requirement. Bronze gear inherits the Eikthyr requirement through its recipe.

```yaml
Meadows:
  - Wood

BlackForest:
  requiredKey: defeated_eikthyr
  resources:
    - Bronze
```

To remove the key requirement from one tier, list its resources directly under its name, as shown for `Meadows`. The names group items regardless of the biome the player is in.

YNW skips selected NPC and test items, including `ShieldIronSquare`, for ordinary equipment and consumption. To restore one, add its prefab name to a tier's `resources`. Door and offering checks still apply. The generated `items.reference.yml` shows the current requirements.

**Want personal raids and spawns with no item restrictions?** Keep your existing `defeatKeys` section and remove all item tiers. If you also want to turn off custom creature-kill grants, replace the **entire contents** of `progression.yml` with `{}`. Built-in boss progression still works in either case.

**Map icons** use a separate file, `locations.yml`. For example, `Vendor_BlackForest: defeated_eikthyr` reveals Haldor’s location icon after the character earns Eikthyr’s key. Use the location prefab name, including when Expand World Data supplies a custom icon. To show all location icons allowed by the game and other mods, put `{}` in this file as its entire contents.

## Compatibility

- **LevelNStat** is optional. After rebirth, deal fresh damage to qualify for distant boss credit. Nearby kills can still unlock keys without a hit. YNW checks the character’s generation and the event time before applying delayed rewards. Update the server and all clients together because the reward messages have changed.
- **Path of Valheiman** keeps its shared world records for monoliths, dungeons, altars, azurite veins and other world features reviewed in PoV 4.10.1 and 5.0.3. Supported boss keys still track each character’s progress.
- **InventorySlots** applies YNW’s equipment requirements when equipping through its slots.
- **BossRules** 1.1.2+ can waive offering costs for supported Queen and Frozen King summons while still checking the character’s item requirements.

See the [configuration and admin command guide](https://github.com/sighsorry1029/YouAreNotWorthy/blob/main/Docs/ProgressionSchema.en.md) for YAML examples, Steam player commands and help reading the server’s generated key and item lists. Mod authors can use the [public API for key and item checks](https://github.com/sighsorry1029/YouAreNotWorthy/blob/main/API/YouAreNotWorthyApi.cs).
