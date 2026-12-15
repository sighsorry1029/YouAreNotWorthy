using System;
using System.Collections.Generic;
using Object = UnityEngine.Object;

namespace YouAreNotWorthy;

internal sealed class CompiledItemTier
{
    internal CompiledItemTier(int rank, string requiredKey)
    {
        Rank = rank;
        RequiredKey = requiredKey;
    }

    internal int Rank { get; }
    internal string RequiredKey { get; }
}

internal static class ProgressionIndex
{
    // Valheim 1.0.30 inserted boss keys before activeBosses. C# inlines enum
    // constants, so resolve these markers once against the loaded game assembly.
    private static readonly GlobalKeys NonServerOption = RuntimeKey(nameof(GlobalKeys.NonServerOption));
    private static readonly GlobalKeys ActiveBosses = RuntimeKey(nameof(GlobalKeys.activeBosses));
    private static readonly GlobalKeys AshlandsOcean = RuntimeKey(nameof(GlobalKeys.AshlandsOcean));
    private static readonly GlobalKeys CountMarker = RuntimeKey(nameof(GlobalKeys.Count));

    private static GlobalKeys RuntimeKey(string name) => (GlobalKeys)Enum.Parse(typeof(GlobalKeys), name);

    private static readonly HashSet<string> SharedBooleanKeys = new(StringComparer.Ordinal)
    {
        "season_winter",
        "season_fall",
        "season_summer",
        "season_spring",
        // Children of the Ancient Heart rechecks these world markers on the
        // server. A missing treasure marker can recreate persistent chests.
        "coah_treasure_gen",
        "coah_treasure_dungeon4",
        "coah_treasure_castle",
        "coah_dungeon_key",
        "coah_castle_floating1",
        "coah_castle_nochests2",
        "coah_dungeon_frame_1",
        "coah_dungeon_template_1",
        "coah_posts_restored_1",
        "coah_torches_removed_1",
        "coah_mechanism_placed",
        // The three altar victories advance the same puzzle for the whole world.
        "coah_altar_key",
        "coah_altar_gem",
        "coah_altar_shield",
        "coah_boss_key",
        "coah_boss_gem",
        "coah_boss_shield",
        "coah_heart_burst",
        "coah_colossus_awake",
        // Path of Valheiman server placement, cleanup and world-setting markers.
        "pov_monolith_placed_2",
        "pov_monolith_reset_1",
        "pov_monolith_start_clearance_1",
        "pov_monolith_start_clearance_2",
        "pov_monolith_start_clearance_3",
        "pov_warden_altars_done_2",
        "pov_vcombat",
        "pov_mirror_first_totem",
        "pt_path_altar",
        "pt_path_altar_moved1"
    };

    private sealed class IndexState
    {
        internal Dictionary<string, List<string>> DefeatKeysByPrefab { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, List<string>> DefeatPrefabsByKey { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> ExplicitItems { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, CompiledItemTier> ItemTiersByResource { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, int> ItemTierRanksByKey { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string> PersonalKeys { get; } = new(StringComparer.Ordinal);
    }

    private static IndexState _current = new();

    internal static void Configure(ProgressionConfig progression)
    {
        _current = Build(progression);
    }

    internal static void ValidateConfiguration(ProgressionConfig progression)
    {
        _ = Build(progression);
    }

    internal static bool TryGetCanonicalPersonalKey(string? key, out string canonicalKey)
    {
        if (!TryGetBooleanKeyName(key, out string booleanKey))
        {
            canonicalKey = string.Empty;
            return false;
        }

        string normalized = ValheimNameUtils.NormalizeKey(booleanKey);
        if (normalized.Length > 0 && _current.PersonalKeys.TryGetValue(normalized, out canonicalKey))
        {
            return true;
        }

        canonicalKey = string.Empty;
        return false;
    }

    internal static bool TryResolvePersonalKey(string? key, out string canonicalKey)
        => TryResolveOrRegisterPersonalKey(key, registerIfMissing: false, out canonicalKey);

    internal static bool TryRegisterPersonalKey(string? key, out string canonicalKey)
        => TryResolveOrRegisterPersonalKey(key, registerIfMissing: true, out canonicalKey);

    private static bool TryResolveOrRegisterPersonalKey(string? key, bool registerIfMissing, out string canonicalKey)
    {
        if (!TryGetBooleanKeyName(key, out canonicalKey))
        {
            return false;
        }

        string normalizedKey = ValheimNameUtils.NormalizeKey(canonicalKey);
        if (normalizedKey.Length == 0 || IsSharedWorldKey(canonicalKey))
        {
            canonicalKey = string.Empty;
            return false;
        }

        if (_current.PersonalKeys.TryGetValue(normalizedKey, out string existingKey))
        {
            canonicalKey = existingKey;
        }
        else if (registerIfMissing)
        {
            _current.PersonalKeys[normalizedKey] = canonicalKey;
        }

        return true;
    }

    internal static bool TryGetDefeatKeys(string? prefabName, out IReadOnlyList<string> keys)
    {
        string normalized = ValheimNameUtils.NormalizePrefabName(prefabName);
        if (_current.DefeatKeysByPrefab.TryGetValue(normalized, out List<string> configuredKeys))
        {
            keys = configuredKeys;
            return true;
        }

        keys = Array.Empty<string>();
        return false;
    }

    internal static bool TryGetDefeatPrefabs(string? key, out IReadOnlyList<string> prefabs)
    {
        string normalized = ValheimNameUtils.NormalizeKey(key);
        if (normalized.Length > 0
            && _current.DefeatPrefabsByKey.TryGetValue(normalized, out List<string> configuredPrefabs))
        {
            prefabs = configuredPrefabs;
            return true;
        }

        prefabs = Array.Empty<string>();
        return false;
    }

    internal static bool TryGetItemTier(string? resourceName, out CompiledItemTier tier)
    {
        string normalized = ValheimNameUtils.NormalizeResourceName(resourceName);
        return _current.ItemTiersByResource.TryGetValue(normalized, out tier);
    }

    // Normal tier matching folds punctuation and aliases. Opting a hidden prefab back
    // in requires its own ID or a deliberately configured localization token.
    internal static bool IsExplicitItem(string prefabName, string token)
    {
        return _current.ExplicitItems.Contains(prefabName)
               || (token?.StartsWith("$", StringComparison.Ordinal) == true
                   && _current.ExplicitItems.Contains(token));
    }

    internal static bool TryGetItemTierKeyRank(string? key, out int rank)
    {
        string normalized = ValheimNameUtils.NormalizeKey(key);
        return _current.ItemTierRanksByKey.TryGetValue(normalized, out rank);
    }

    internal static bool IsSharedWorldKey(string? key)
    {
        string rawKey = (key ?? string.Empty).Trim();
        if (rawKey.Length == 0)
        {
            return false;
        }

        string booleanKey = ZoneSystem.GetKeyValue(rawKey, out string value, out _);
        if (!string.IsNullOrEmpty(value))
        {
            return true;
        }

        string normalizedKey = ValheimNameUtils.NormalizeKey(booleanKey);
        if (SharedBooleanKeys.Contains(normalizedKey) || WorldBossKeys.IsMarker(normalizedKey))
        {
            return true;
        }

        // PoV reads these world records through both GetGlobalKey overloads and
        // GetGlobalKeys. Keep bare-name queries shared too (cooldown, siege and
        // total writes have values). These are reviewed 4.10.1/5.0.3 world
        // families, not all pov_/pt_ names; native character records stay separate.
        if (normalizedKey.StartsWith("pov_monolith_placed_2_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_monolith_layout_1_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_mono_won_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_mono_cooldown_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_mono_drained_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_mono_siege_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_rune_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_dng_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_poi_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_warden_altars_2_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_azurite_veins_4_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_power_altars_1_", StringComparison.Ordinal)
            // The power-at family includes coordinates and its publication marker.
            || normalizedKey.StartsWith("pov_power_at_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_blight_since_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_blight_week_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_salvage_", StringComparison.Ordinal)
            || normalizedKey.StartsWith("pov_sunk_", StringComparison.Ordinal)
            // Legacy world records. Recent PoV versions read the character key directly.
            || normalizedKey.StartsWith("pt_loot_first_", StringComparison.Ordinal))
        {
            return true;
        }

        if (!Enum.TryParse(booleanKey, true, out GlobalKeys globalKey))
        {
            return false;
        }

        return IsSharedWorldKey(globalKey);
    }

    internal static bool IsSharedWorldKey(GlobalKeys key)
    {
        return key <= NonServerOption || key == ActiveBosses || key == AshlandsOcean || key == CountMarker;
    }

    internal static bool IsGlobalKeyMarker(string name) =>
        Enum.TryParse(name, true, out GlobalKeys key) && (key == NonServerOption || key == CountMarker);

    internal static bool HasWorldKey(string? key)
    {
        string rawKey = (key ?? string.Empty).Trim();
        if (rawKey.Length == 0 || (Object?)ZoneSystem.instance == null)
        {
            return false;
        }

        string baseKey = ZoneSystem.GetKeyValue(rawKey.ToLowerInvariant(), out string requiredValue, out _);
        // The mirror marker lives in PoV's WorldKeys. Only its two-argument fallback
        // can see the value. Other shared queries must not read PoV character records.
        string currentValue;
        bool present = baseKey == "pov_mirror_first_totem" && PoVCompatibility.Active
            ? ZoneSystem.instance.GetGlobalKey(baseKey, out currentValue)
            : ZoneSystem.instance.m_globalKeysValues.TryGetValue(baseKey, out currentValue);
        if (!present)
        {
            return false;
        }

        return string.IsNullOrEmpty(requiredValue)
               || string.Equals(currentValue, requiredValue, StringComparison.Ordinal);
    }

    private static IndexState Build(ProgressionConfig progression)
    {
        IndexState next = new();
        CompileDefeatKeys(progression, next);
        CompileItemTiers(progression, next);
        return next;
    }

    private static void CompileDefeatKeys(ProgressionConfig progression, IndexState index)
    {
        foreach (DefeatKeyRule rule in progression.DefeatKeys)
        {
            string canonicalKey = rule.Key.Trim();
            AddPersonalKey(index, canonicalKey);
            foreach (string prefab in rule.Prefabs)
            {
                string normalizedPrefab = ValheimNameUtils.NormalizePrefabName(prefab);
                AddUniqueValue(index.DefeatKeysByPrefab, normalizedPrefab, canonicalKey);
                AddUniquePrefab(index.DefeatPrefabsByKey, canonicalKey, prefab);
            }
        }
    }

    private static void CompileItemTiers(
        ProgressionConfig progression,
        IndexState index)
    {
        for (int rank = 0; rank < progression.Tiers.Count; rank++)
        {
            ItemTierConfig tier = progression.Tiers[rank];
            string canonicalKey = tier.RequiredKey.Trim();
            AddPersonalKey(index, canonicalKey);
            string normalizedKey = ValheimNameUtils.NormalizeKey(canonicalKey);
            if (normalizedKey.Length > 0
                && !index.ItemTierRanksByKey.ContainsKey(normalizedKey))
            {
                index.ItemTierRanksByKey[normalizedKey] = rank;
            }

            CompiledItemTier compiled = new(
                rank,
                canonicalKey);

            foreach (string resource in tier.Resources)
            {
                string normalized = ValheimNameUtils.NormalizeResourceName(resource);
                if (index.ItemTiersByResource.ContainsKey(normalized))
                {
                    throw new InvalidOperationException(
                        $"Resource '{resource}' is assigned to more than one item tier.");
                }

                index.ExplicitItems.Add(resource.Trim());
                index.ItemTiersByResource[normalized] = compiled;
            }
        }
    }

    private static void AddUniquePrefab(
        Dictionary<string, List<string>> map,
        string key,
        string prefab)
    {
        string normalizedKey = ValheimNameUtils.NormalizeKey(key);
        if (!map.TryGetValue(normalizedKey, out List<string> prefabs))
        {
            prefabs = new List<string>();
            map[normalizedKey] = prefabs;
        }

        string normalizedPrefab = ValheimNameUtils.NormalizePrefabName(prefab);
        foreach (string configuredPrefab in prefabs)
        {
            if (ValheimNameUtils.NormalizePrefabName(configuredPrefab) == normalizedPrefab)
            {
                return;
            }
        }

        prefabs.Add(prefab.Trim());
    }

    private static void AddPersonalKey(IndexState index, string? key)
    {
        string canonicalKey = (key ?? string.Empty).Trim();
        string normalizedKey = ValheimNameUtils.NormalizeKey(canonicalKey);
        if (normalizedKey.Length == 0)
        {
            return;
        }

        if (IsSharedWorldKey(canonicalKey))
        {
            throw new InvalidOperationException(
                $"Global key '{canonicalKey}' is shared world state and cannot be registered as a personal key.");
        }

        if (index.PersonalKeys.TryGetValue(normalizedKey, out string existingKey)
            && !string.Equals(existingKey, canonicalKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Personal key '{canonicalKey}' conflicts with configured casing '{existingKey}'. Use one canonical spelling everywhere.");
        }

        index.PersonalKeys[normalizedKey] = canonicalKey;
    }

    private static bool TryGetBooleanKeyName(string? key, out string booleanKey)
    {
        string rawKey = (key ?? string.Empty).Trim();
        if (rawKey.Length == 0)
        {
            booleanKey = string.Empty;
            return false;
        }

        _ = ZoneSystem.GetKeyValue(rawKey, out string value, out _);
        if (!string.IsNullOrEmpty(value))
        {
            booleanKey = string.Empty;
            return false;
        }

        if (Enum.TryParse(rawKey, true, out GlobalKeys globalKey)
            && Enum.IsDefined(typeof(GlobalKeys), globalKey))
        {
            booleanKey = globalKey.ToString();
            return true;
        }

        booleanKey = rawKey;
        return true;
    }

    private static void AddUniqueValue(
        Dictionary<string, List<string>> map,
        string key,
        string value)
    {
        if (!map.TryGetValue(key, out List<string> values))
        {
            values = new List<string>();
            map[key] = values;
        }

        if (!values.Contains(value))
        {
            values.Add(value);
        }
    }
}
