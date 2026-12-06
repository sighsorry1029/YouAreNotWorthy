using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;
using SharedData = ItemDrop.ItemData.SharedData;

namespace YouAreNotWorthy;

internal readonly struct GuardedItemReference
{
    internal GuardedItemReference(
        string prefabName,
        ItemDrop.ItemData.ItemType itemType,
        string requiredKey)
    {
        PrefabName = prefabName;
        ItemType = itemType;
        RequiredKey = requiredKey;
    }

    internal string PrefabName { get; }
    internal ItemDrop.ItemData.ItemType ItemType { get; }
    internal string RequiredKey { get; }
}

internal enum ItemUseContext
{
    Normal,
    Equipment,
    Interaction
}

internal static class RestrictionEvaluator
{
    // Reviewed InventorySlots codex IDs. Never match a prefix or a display name.
    // Keep these nodes in the production graph for other outputs and forced interactions.
    private static readonly HashSet<string> DefaultExclusions = new(StringComparer.Ordinal)
    {
        "CapeTest", "DvergerArbalest", "DvergerArbalest_shoot",
        "FW_ArmorBronzeChest", "FW_ArmorBronzeLegs", "FW_ArmorFenringChest",
        "FW_ArmorFenringLegs", "FW_ArmorMageChest", "FW_ArmorMageChest_Ashlands",
        "FW_ArmorMageLegs", "FW_ArmorMageLegs_Ashlands", "FW_ArmorPaddedCuirass",
        "FW_ArmorPaddedGreaves", "FW_ArmorTrollLeatherChest", "FW_ArmorTrollLeatherLegs",
        "FW_AxeBronze", "FW_BattleaxeCrystal", "FW_BowDraugrFang",
        "FW_CapeLinen", "FW_CapeTrollHide", "FW_CapeWolf",
        "FW_HelmetBronze", "FW_KnifeSilver", "FW_KnifeSkollAndHati",
        "FW_ShieldBlackmetalTower", "FW_StaffFireball", "FW_StaffLightning",
        "FW_SwordBlackmetal", "HealthUpgrade_Bonemass", "HealthUpgrade_GDKing",
        "IceShoes", "IceSkates", "SP_ArmorBronzeChest",
        "SP_ArmorBronzeLegs", "SP_ArmorDress1", "SP_ArmorFenringChest",
        "SP_ArmorFenringLegs", "SP_ArmorLeatherLegs", "SP_ArmorMageChest",
        "SP_ArmorMageChest_Ashlands", "SP_ArmorMageLegs", "SP_ArmorMageLegs_Ashlands",
        "SP_ArmorPaddedCuirass", "SP_ArmorPaddedGreaves", "SP_ArmorTrollLeatherChest",
        "SP_ArmorTrollLeatherLegs", "SP_ArmorTunic5", "SP_AxeBronze",
        "SP_BattleaxeCrystal", "SP_BowDraugrFang", "SP_CapeLinen",
        "SP_CapeTrollHide", "SP_CapeWolf", "SP_HelmetBronze",
        "SP_KnifeSilver", "SP_KnifeSkollAndHati", "SP_ShieldBlackmetalTower",
        "SP_StaffFireball", "SP_StaffLightning", "SP_SwordBlackmetal",
        "ShieldIronSquare", "ShieldKnight", "StaminaUpgrade_Greydwarf",
        "StaminaUpgrade_Troll", "StaminaUpgrade_Wraith", "TorchMist",
    };

    // Remaining VNEI 0.17.5 entries affect only the generated reference.
    private static readonly HashSet<string> VneiDefaultBlacklistedPrefabs =
        new(StringComparer.Ordinal)
        {
            "Rock_destructible_test",
            "Player",
            "TrainingDummy",
            "IronOre",
            "MineRock_Iron",
            "Pickable_BogIronOre",
            "Trailership",
            "FirTree_oldLog",
            "TrophyDraugrFem",
            "DvergerStaffSupport",
            "DvergerTest",
            "EvilHeart_Forest",
            "EvilHeart_Swamp",
            "FishAnglerRaw",
            "fallenvalkyrie_screech",
            "fallenvalkyrie_swoopattack",
            "fallenvalkyrie_wingspin"
        };

    private sealed class ResolverState
    {
        internal ObjectDB? ObjectDb;
        internal ZNetScene? NetScene;
        internal int ItemCount;
        internal int RecipeCount;
        internal int PrefabCount;
        internal int NonNetPrefabCount;
        internal Dictionary<SharedData, CompiledItemTier> DirectTiers { get; } = new();
        internal Dictionary<SharedData, List<SharedData[]>> InputPaths { get; } = new();
        internal Dictionary<SharedData, CompiledItemTier?> ResolvedTiers { get; } = new();
        // ObjectDB templates used by tooltips may have no m_dropPrefab. SharedData and
        // localized names can be identical for an NPC copy and a usable player item.
        private readonly Dictionary<ItemDrop.ItemData, string?> _templates = new();
        private readonly Dictionary<SharedData, string?> _sharedTemplates = new();

        internal void IndexTemplate(ItemDrop.ItemData item, string prefabName)
        {
            // Record ordinary items too. A detached clone can inherit an exclusion
            // only if no other registered prefab owns this exact SharedData instance.
            RecordOwner(_templates, item, prefabName);
            RecordOwner(_sharedTemplates, item.m_shared, prefabName);
        }

        private static void RecordOwner<T>(Dictionary<T, string?> owners, T data, string prefabName)
            where T : class
        {
            if (!owners.TryGetValue(data, out string? existing))
            {
                owners.Add(data, DefaultExclusions.Contains(prefabName) ? prefabName : null);
            }
            else if (existing != null && existing != prefabName)
            {
                owners[data] = null;
            }
        }

        internal string? ExcludedTemplateName(ItemDrop.ItemData item)
        {
            if (_templates.TryGetValue(item, out string? prefabName)) return prefabName;
            return _sharedTemplates.TryGetValue(item.m_shared, out prefabName) ? prefabName : null;
        }


        internal HashSet<string> InteractionPrefabs { get; } = new(StringComparer.Ordinal);
        internal HashSet<SharedData> GuardedInteractionItems { get; } = new();
        internal HashSet<string> ReferenceInteractionItemNames { get; } =
            new(StringComparer.Ordinal);
    }

    private static ResolverState? _resolver;
    private static float _nextResolverRetryTime;
    private static bool _resolverFailureLogged;

    internal static void InvalidateItemCache()
    {
        _resolver = null;
        _nextResolverRetryTime = 0f;
        _resolverFailureLogged = false;
    }

    internal static bool TryGetMissingRequirement(
        Player? player,
        ItemDrop.ItemData? item,
        out CompiledItemTier requirement,
        ItemUseContext context = ItemUseContext.Normal)
    {
        requirement = null!;
        if ((Object?)player == null
            || (Object?)Player.m_localPlayer == null
            || (Object)player != (Object)Player.m_localPlayer
            || item?.m_shared == null
            || IsAdminDebugBypass())
        {
            return false;
        }

        ResolverState? state = EnsureResolver();
        if (context == ItemUseContext.Normal && !IsGuardedItem(item, state))
        {
            return false;
        }

        string? prefabName = (Object?)item.m_dropPrefab != null
            ? Utils.GetPrefabName(item.m_dropPrefab!.name)
            : state?.ExcludedTemplateName(item);
        if (context != ItemUseContext.Interaction && IsExcluded(prefabName, item.m_shared.m_name, state))
        {
            return false;
        }

        CompiledItemTier? tier = ResolveEffectiveTier(item, state, DirectTierForNames(prefabName, item.m_shared.m_name));
        if (tier == null || string.IsNullOrEmpty(tier.RequiredKey)
            || PlayerKeys.HasNativeKey(player, tier.RequiredKey))
        {
            return false;
        }

        requirement = tier;
        return true;
    }

    private static bool IsExcluded(string? prefabName, string token, ResolverState? state)
    {
        return prefabName != null && DefaultExclusions.Contains(prefabName)
               && state?.InteractionPrefabs.Contains(prefabName) != true
               && !ProgressionIndex.IsExplicitItem(prefabName, token);
    }

    internal static bool TryCreateGuardedItemReferenceSnapshot(
        out List<GuardedItemReference> entries)
    {
        entries = new List<GuardedItemReference>();
        ResolverState? state = EnsureResolver();
        ObjectDB? objectDb = state?.ObjectDb;
        if (state == null || (Object?)objectDb == null || objectDb.m_items == null)
        {
            return false;
        }

        HashSet<string> seenPrefabs = new(StringComparer.OrdinalIgnoreCase);
        foreach (GameObject prefab in objectDb.m_items)
        {
            if ((Object?)prefab == null)
            {
                continue;
            }

            ItemDrop? itemDrop = prefab.GetComponent<ItemDrop>();
            ItemDrop.ItemData? item = itemDrop?.m_itemData;
            string prefabName = ValheimNameUtils.GetPrefabName(prefab);
            if (item?.m_shared == null
                || prefabName.Length == 0
                || IsExcluded(prefabName, item.m_shared.m_name, state))
            {
                continue;
            }

            CompiledItemTier? direct = FindDirectTier(item, prefabName);
            bool directlyConfigured = direct != null;
            bool defaultBlacklisted = VneiDefaultBlacklistedPrefabs.Contains(prefabName);
            bool allowWithoutInventoryIcon = directlyConfigured
                && (defaultBlacklisted || DefaultExclusions.Contains(prefabName));
            if (!IsReferenceGuardCandidate(item, state, allowWithoutInventoryIcon)
                || (defaultBlacklisted && !directlyConfigured)
                || !seenPrefabs.Add(prefabName))
            {
                continue;
            }

            CompiledItemTier? resolved = ResolveEffectiveTier(item, state, direct);
            entries.Add(new GuardedItemReference(
                prefabName,
                item.m_shared.m_itemType,
                resolved?.RequiredKey ?? string.Empty));
        }

        return true;
    }

    internal static void RevalidateEquipment(Player? player)
    {
        if ((Object?)player == null
            || (Object?)Player.m_localPlayer == null
            || (Object)player != (Object)Player.m_localPlayer)
        {
            return;
        }

        List<ItemDrop.ItemData> items = new(player.GetInventory().GetAllItems());
        foreach (ItemDrop.ItemData item in items)
        {
            if (item == null
                || (!item.m_equipped && !((Humanoid)player).IsItemEquiped(item))
                || !TryGetMissingRequirement(player, item, out _, ItemUseContext.Equipment))
            {
                continue;
            }

            ((Humanoid)player).UnequipItem(item, triggerEquipEffects: false);
        }
    }

    private static bool IsAdminDebugBypass()
    {
        return YouAreNotWorthyPlugin.IsLocalAdmin
               && Player.m_debugMode;
    }

    private static bool IsGuardedItem(ItemDrop.ItemData? item, ResolverState? state)
    {
        if (item?.m_shared == null)
        {
            return false;
        }

        return item.IsEquipable()
               || item.m_shared.m_itemType == ItemDrop.ItemData.ItemType.AmmoNonEquipable
               || item.m_shared.m_itemType == ItemDrop.ItemData.ItemType.Consumable
               || (state != null
                   && state.GuardedInteractionItems.Contains(GetResolverSharedData(item)));
    }

    private static bool IsReferenceGuardCandidate(
        ItemDrop.ItemData? item,
        ResolverState state,
        bool allowWithoutInventoryIcon)
    {
        if (item?.m_shared == null)
        {
            return false;
        }

        return state.ReferenceInteractionItemNames.Contains(item.m_shared.m_name)
               || ((allowWithoutInventoryIcon || HasPlayerInventoryIcon(item))
                   && IsGuardedItem(item, state));
    }

    private static bool HasPlayerInventoryIcon(ItemDrop.ItemData item)
    {
        return item.m_shared?.m_icons != null
               && item.m_shared.m_icons.Any(static icon => (Object?)icon != null);
    }

    // False means unavailable. Remote authorization must not fail open on a cache failure.
    internal static bool TryGetItemUseRequirement(string prefabName, out string requiredKey)
    {
        requiredKey = string.Empty;
        ResolverState? state = EnsureResolver();
        ItemDrop? itemDrop = state?.ObjectDb?.GetItemPrefab(prefabName)?.GetComponent<ItemDrop>();
        ItemDrop.ItemData? item = itemDrop?.m_itemData;
        if (state == null || item?.m_shared == null)
        {
            return false;
        }

        // Use the actual prefab identity even when ObjectDB resolved a caller-supplied alias.
        prefabName = itemDrop!.gameObject.name;
        if (IsExcluded(prefabName, item.m_shared.m_name, state))
        {
            return true;
        }

        requiredKey = ResolveEffectiveTier(item, state, FindDirectTier(item, prefabName))?.RequiredKey
                      ?? string.Empty;
        return true;
    }

    private static CompiledItemTier? ResolveEffectiveTier(
        ItemDrop.ItemData item,
        ResolverState? state,
        CompiledItemTier? direct)
    {
        if (state == null)
        {
            return direct;
        }

        SharedData shared = GetResolverSharedData(item);
        if (!state.ResolvedTiers.TryGetValue(shared, out CompiledItemTier? resolved))
        {
            resolved = ResolveTier(state, shared, new HashSet<SharedData>());
        }

        return Higher(direct, resolved);
    }

    private static SharedData GetResolverSharedData(ItemDrop.ItemData item)
    {
        return item.m_dropPrefab?
                   .GetComponent<ItemDrop>()?
                   .m_itemData?
                   .m_shared
               ?? item.m_shared;
    }

    private static ResolverState? EnsureResolver()
    {
        ObjectDB? objectDb = ObjectDB.instance;
        ZNetScene? netScene = ZNetScene.instance;
        int itemCount = objectDb?.m_items?.Count ?? -1;
        int recipeCount = objectDb?.m_recipes?.Count ?? -1;
        int prefabCount = netScene?.m_prefabs?.Count ?? -1;
        int nonNetPrefabCount = netScene?.m_nonNetViewPrefabs?.Count ?? -1;
        if (_resolver != null
            && (Object?)_resolver.ObjectDb == (Object?)objectDb
            && (Object?)_resolver.NetScene == (Object?)netScene
            && _resolver.ItemCount == itemCount
            && _resolver.RecipeCount == recipeCount
            && _resolver.PrefabCount == prefabCount
            && _resolver.NonNetPrefabCount == nonNetPrefabCount)
        {
            return _resolver;
        }

        if ((Object?)objectDb == null)
        {
            return null;
        }

        if (_resolver == null && Time.realtimeSinceStartup < _nextResolverRetryTime)
        {
            return null;
        }

        try
        {
            ResolverState candidate = BuildResolver(objectDb, netScene);
            _resolver = candidate;
            _nextResolverRetryTime = 0f;
            _resolverFailureLogged = false;
            return candidate;
        }
        catch (Exception ex)
        {
            if (!_resolverFailureLogged)
            {
                YouAreNotWorthyPlugin.Log.LogError($"Failed to build the item-tier resolver: {ex}");
                _resolverFailureLogged = true;
            }

            _resolver = null;
            _nextResolverRetryTime = Time.realtimeSinceStartup + 5f;
            return null;
        }
    }

    private static ResolverState BuildResolver(ObjectDB objectDb, ZNetScene? netScene)
    {
        ResolverState state = new()
        {
            ObjectDb = objectDb,
            NetScene = netScene,
            ItemCount = objectDb.m_items?.Count ?? -1,
            RecipeCount = objectDb.m_recipes?.Count ?? -1,
            PrefabCount = netScene?.m_prefabs?.Count ?? -1,
            NonNetPrefabCount = netScene?.m_nonNetViewPrefabs?.Count ?? -1
        };

        foreach (GameObject prefab in objectDb.m_items ?? new List<GameObject>())
        {
            ItemDrop? itemDrop = prefab?.GetComponent<ItemDrop>();
            RegisterItem(state, itemDrop);
            if (itemDrop?.m_itemData?.m_shared != null)
            {
                state.IndexTemplate(itemDrop.m_itemData, prefab!.name);
            }
            RegisterFeastInputPath(state, prefab, itemDrop);
        }

        foreach (Recipe recipe in objectDb.m_recipes ?? new List<Recipe>())
        {
            if ((Object?)recipe == null || (Object?)recipe.m_item == null)
            {
                continue;
            }

            List<ItemDrop> inputs = new();
            foreach (Piece.Requirement requirement in recipe.m_resources ?? Array.Empty<Piece.Requirement>())
            {
                if (requirement != null
                    && requirement.m_amount > 0
                    && (Object?)requirement.m_resItem != null)
                {
                    inputs.Add(requirement.m_resItem);
                }
            }

            if (recipe.m_requireOnlyOneIngredient)
            {
                foreach (ItemDrop input in inputs)
                {
                    AddInputPath(state, recipe.m_item, input);
                }
            }
            else
            {
                AddInputPath(state, recipe.m_item, inputs);
            }
        }

        if ((Object?)netScene != null)
        {
            List<OfferingBowl> itemStandBowls = new();
            List<ItemStand> itemStands = new();
            List<MonoBehaviour> components = new();
            foreach (GameObject prefab in ValheimNameUtils.EnumerateRegisteredPrefabs(netScene))
            {
                if ((Object?)prefab == null)
                {
                    continue;
                }

                // Unity replaces this list on each call. Walk the hierarchy once, including
                // inactive children, but keep the original registration order across types.
                prefab.GetComponentsInChildren(true, components);
                foreach (MonoBehaviour component in components)
                {
                    if (component is CookingStation station)
                    {
                        RegisterConversions(state, station);
                    }
                }

                foreach (MonoBehaviour component in components)
                {
                    if (component is Fermenter fermenter)
                    {
                        RegisterConversions(state, fermenter);
                    }
                }

                foreach (MonoBehaviour component in components)
                {
                    if (component is Smelter smelter)
                    {
                        RegisterConversions(state, smelter);
                    }
                }

                foreach (MonoBehaviour component in components)
                {
                    if (component is not OfferingBowl bowl || (Object?)bowl == null)
                    {
                        continue;
                    }

                    if (bowl.m_useItemStands)
                    {
                        itemStandBowls.Add(bowl);
                        RegisterReferenceOnlyInteractionItem(state, bowl.m_bossItem);
                    }
                    else if ((Object?)bowl.m_bossItem != null)
                    {
                        RegisterGuardedInteractionItem(state, bowl.m_bossItem);
                    }
                }

                foreach (MonoBehaviour component in components)
                {
                    if (component is ItemStand stand)
                    {
                        itemStands.Add(stand);
                    }
                    else if (component is Door door && (Object?)door != null && (Object?)door.m_keyItem != null)
                    {
                        RegisterGuardedInteractionItem(state, door.m_keyItem);
                    }
                }
            }

            RegisterItemStandOfferingItems(state, objectDb, itemStandBowls, itemStands);
        }

        return state;
    }

    private static void RegisterFeastInputPath(
        ResolverState state,
        GameObject? prefab,
        ItemDrop? rootItem)
    {
        if ((Object?)prefab == null)
        {
            return;
        }

        Feast? feast = prefab.GetComponent<Feast>();
        Piece? piece = prefab.GetComponent<Piece>();
        if ((Object?)feast == null || (Object?)piece == null)
        {
            return;
        }

        ItemDrop? foodItem = (Object?)feast.m_foodItem != null
            ? feast.m_foodItem
            : rootItem;
        IEnumerable<ItemDrop> placementResources =
            (piece.m_resources ?? Array.Empty<Piece.Requirement>())
            .Where(static requirement =>
                requirement != null
                && requirement.m_amount > 0
                && (Object?)requirement.m_resItem != null)
            .Select(static requirement => requirement.m_resItem);

        AddInputPath(state, foodItem, placementResources);
    }

    private static void RegisterGuardedInteractionItem(
        ResolverState state,
        ItemDrop? itemDrop)
    {
        if ((Object?)itemDrop == null || itemDrop.m_itemData?.m_shared == null)
        {
            return;
        }

        RegisterItem(state, itemDrop);
        state.GuardedInteractionItems.Add(itemDrop.m_itemData.m_shared);
        state.InteractionPrefabs.Add(itemDrop.gameObject.name);
        state.ReferenceInteractionItemNames.Add(itemDrop.m_itemData.m_shared.m_name);
    }

    private static void RegisterReferenceOnlyInteractionItem(
        ResolverState state,
        ItemDrop? itemDrop)
    {
        if ((Object?)itemDrop == null || itemDrop.m_itemData?.m_shared == null)
        {
            return;
        }

        RegisterItem(state, itemDrop);
        state.InteractionPrefabs.Add(itemDrop.gameObject.name);
        state.ReferenceInteractionItemNames.Add(itemDrop.m_itemData.m_shared.m_name);
    }

    private static void RegisterItemStandOfferingItems(
        ResolverState state,
        ObjectDB objectDb,
        IEnumerable<OfferingBowl> bowls,
        IEnumerable<ItemStand> itemStands)
    {
        string[] prefixes = bowls
            .Select(static bowl => bowl.m_itemStandPrefix ?? string.Empty)
            .Where(static prefix => prefix.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (prefixes.Length == 0)
        {
            return;
        }

        foreach (ItemStand itemStand in itemStands)
        {
            if ((Object?)itemStand == null
                || !prefixes.Any(prefix => ((Object)itemStand.gameObject).name.StartsWith(
                    prefix,
                    StringComparison.Ordinal)))
            {
                continue;
            }

            HashSet<string> unsupportedItemNames = new(
                (itemStand.m_unsupportedItems ?? new List<ItemDrop>())
                .Where(static item => (Object?)item != null && item.m_itemData?.m_shared != null)
                .Select(static item => item.m_itemData.m_shared.m_name),
                StringComparer.Ordinal);
            foreach (ItemDrop supportedItem in itemStand.m_supportedItems ?? new List<ItemDrop>())
            {
                if ((Object?)supportedItem == null
                    || supportedItem.m_itemData?.m_shared == null
                    || unsupportedItemNames.Contains(supportedItem.m_itemData.m_shared.m_name))
                {
                    continue;
                }

                RegisterReferenceOnlyInteractionItem(state, supportedItem);
            }

            HashSet<ItemDrop.ItemData.ItemType> supportedTypes = new(
                itemStand.m_supportedTypes ?? new List<ItemDrop.ItemData.ItemType>());
            if (supportedTypes.Count == 0)
            {
                continue;
            }

            foreach (GameObject itemPrefab in objectDb.m_items ?? new List<GameObject>())
            {
                ItemDrop? itemDrop = itemPrefab?.GetComponent<ItemDrop>();
                if ((Object?)itemDrop == null
                    || itemDrop.m_itemData?.m_shared == null)
                {
                    continue;
                }

                GameObject dropPrefab = (Object?)itemDrop.m_itemData.m_dropPrefab != null
                    ? itemDrop.m_itemData.m_dropPrefab!
                    : itemPrefab!;
                if (!HasPlayerInventoryIcon(itemDrop.m_itemData)
                    || (Object?)ItemStand.GetAttachPrefab(dropPrefab) == null
                    || !supportedTypes.Contains(itemDrop.m_itemData.m_shared.m_itemType)
                    || unsupportedItemNames.Contains(itemDrop.m_itemData.m_shared.m_name))
                {
                    continue;
                }

                RegisterReferenceOnlyInteractionItem(state, itemDrop);
            }
        }
    }

    private static void RegisterConversions(ResolverState state, CookingStation? station)
    {
        if ((Object?)station == null)
        {
            return;
        }

        if (station.m_conversion == null)
        {
            return;
        }

        foreach (CookingStation.ItemConversion conversion in station.m_conversion)
        {
            AddInputPath(state, conversion?.m_to, conversion?.m_from);
        }
    }

    private static void RegisterConversions(ResolverState state, Fermenter? fermenter)
    {
        if ((Object?)fermenter == null)
        {
            return;
        }

        if (fermenter.m_conversion == null)
        {
            return;
        }

        foreach (Fermenter.ItemConversion conversion in fermenter.m_conversion)
        {
            AddInputPath(state, conversion?.m_to, conversion?.m_from);
        }
    }

    private static void RegisterConversions(ResolverState state, Smelter? smelter)
    {
        if ((Object?)smelter == null)
        {
            return;
        }

        if (smelter.m_conversion == null)
        {
            return;
        }

        foreach (Smelter.ItemConversion conversion in smelter.m_conversion)
        {
            AddInputPath(state, conversion?.m_to, conversion?.m_from);
        }
    }

    private static void AddInputPath(ResolverState state, ItemDrop? output, ItemDrop? input)
    {
        if ((Object?)input != null)
        {
            AddInputPath(state, output, new[] { input });
        }
    }

    private static void AddInputPath(
        ResolverState state,
        ItemDrop? output,
        IEnumerable<ItemDrop> inputs)
    {
        if ((Object?)output == null || output.m_itemData?.m_shared == null)
        {
            return;
        }

        RegisterItem(state, output);
        List<SharedData> inputData = new();
        foreach (ItemDrop input in inputs)
        {
            if ((Object?)input == null || input.m_itemData?.m_shared == null)
            {
                continue;
            }

            RegisterItem(state, input);
            if (!inputData.Contains(input.m_itemData.m_shared))
            {
                inputData.Add(input.m_itemData.m_shared);
            }
        }

        if (inputData.Count == 0)
        {
            return;
        }

        SharedData outputData = output.m_itemData.m_shared;
        if (!state.InputPaths.TryGetValue(outputData, out List<SharedData[]> paths))
        {
            paths = new List<SharedData[]>();
            state.InputPaths[outputData] = paths;
        }

        SharedData[] inputPath = inputData.ToArray();
        foreach (SharedData[] existingPath in paths)
        {
            if (existingPath.Length != inputPath.Length)
            {
                continue;
            }

            bool exactMatch = true;
            for (int index = 0; index < inputPath.Length; index++)
            {
                if (ReferenceEquals(existingPath[index], inputPath[index]))
                {
                    continue;
                }

                exactMatch = false;
                break;
            }

            if (exactMatch)
            {
                return;
            }
        }

        paths.Add(inputPath);
    }

    private static void RegisterItem(ResolverState state, ItemDrop? itemDrop)
    {
        if ((Object?)itemDrop == null || itemDrop.m_itemData?.m_shared == null)
        {
            return;
        }

        CompiledItemTier? direct = FindDirectTier(
            itemDrop.m_itemData,
            ((Object)((Component)itemDrop).gameObject).name);
        if (direct == null)
        {
            return;
        }

        SharedData shared = itemDrop.m_itemData.m_shared;
        if (!state.DirectTiers.TryGetValue(shared, out CompiledItemTier existing)
            || direct.Rank > existing.Rank)
        {
            state.DirectTiers[shared] = direct;
        }
    }

    private static CompiledItemTier? ResolveTier(
        ResolverState state,
        SharedData shared,
        HashSet<SharedData> visiting)
    {
        if (state.ResolvedTiers.TryGetValue(shared, out CompiledItemTier? cached))
        {
            return cached;
        }

        state.DirectTiers.TryGetValue(shared, out CompiledItemTier direct);
        if (!visiting.Add(shared))
        {
            return direct;
        }

        CompiledItemTier? easiestPath = null;
        if (state.InputPaths.TryGetValue(shared, out List<SharedData[]> paths))
        {
            foreach (SharedData[] path in paths)
            {
                CompiledItemTier? pathTier = null;
                foreach (SharedData input in path)
                {
                    pathTier = Higher(pathTier, ResolveTier(state, input, visiting));
                }

                if (pathTier == null)
                {
                    // An unclassified production path is less restrictive than every ranked path.
                    easiestPath = null;
                    break;
                }

                if (easiestPath == null || pathTier.Rank < easiestPath.Rank)
                {
                    easiestPath = pathTier;
                }
            }
        }

        visiting.Remove(shared);
        CompiledItemTier? resolved = Higher(direct, easiestPath);
        state.ResolvedTiers[shared] = resolved;
        return resolved;
    }

    private static CompiledItemTier? FindDirectTier(
        ItemDrop.ItemData item,
        string? explicitPrefabName = null)
    {
        string prefabName = ValheimNameUtils.GetItemPrefabName(item);
        CompiledItemTier? direct = DirectTierForNames(prefabName, item.m_shared.m_name);
        return !string.IsNullOrWhiteSpace(explicitPrefabName)
               && !string.Equals(explicitPrefabName, prefabName, StringComparison.OrdinalIgnoreCase)
               && ProgressionIndex.TryGetItemTier(explicitPrefabName, out CompiledItemTier explicitTier)
            ? Higher(direct, explicitTier)
            : direct;
    }

    private static CompiledItemTier? DirectTierForNames(string? prefabName, string token)
    {
        CompiledItemTier? direct = null;
        if (!string.IsNullOrWhiteSpace(prefabName) && ProgressionIndex.TryGetItemTier(prefabName, out CompiledItemTier tier))
        {
            direct = tier;
        }

        return !string.IsNullOrWhiteSpace(token)
               && !string.Equals(prefabName, token, StringComparison.OrdinalIgnoreCase)
               && ProgressionIndex.TryGetItemTier(token, out CompiledItemTier sharedTier)
            ? Higher(direct, sharedTier)
            : direct;
    }

    private static CompiledItemTier? Higher(CompiledItemTier? left, CompiledItemTier? right)
    {
        if (left == null)
        {
            return right;
        }

        return right != null && right.Rank > left.Rank ? right : left;
    }
}
