using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;

namespace YouAreNotWorthy;

// World progress belongs to this world even if the last player leaves or changes character.
// Never derive it from a visiting character's keys. Only the names are cached.
internal static class WorldBossKeys
{
    // Preserve the names used in worlds saved before COAH shared this ledger.
    private const string Prefix = "ynw_pov_";
    private const string Defeat = "defeated_";
    private static readonly Dictionary<string, string> Markers = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsMarker(string? key) =>
        key != null && key.TrimStart().StartsWith(Prefix + Defeat, StringComparison.OrdinalIgnoreCase);

    internal static bool IsAuthority(long sender) =>
        ZNet.instance && ZNet.instance.IsServer() && sender != 0 && sender == ZNet.GetUID();

    internal static string Marker(string key)
    {
        if (!Markers.TryGetValue(key, out string marker))
            Markers[key] = marker = Prefix + key.ToLowerInvariant();
        return marker;
    }

    internal static bool IsDefeat(string? key) =>
        key != null && key.Length > Defeat.Length && key.StartsWith(Defeat, StringComparison.OrdinalIgnoreCase);

    internal static void Record(string? key)
    {
        if (!IsDefeat(key) || !ZNet.instance || !ZNet.instance.IsServer())
            return;
        bool pov = PoVCompatibility.AtBoundary();
        bool coah = CoahCompatibility.AtBoundary();
        if (!pov && !coah)
            return;

        ZoneSystem zone = ZoneSystem.instance;
        if (!zone || !PlayerKeys.TryValidateRequestedPersonalKey(key, out string canonical))
            return;
        string marker = Marker(canonical);
        if (!zone.GetGlobalKey(marker, out _))
            zone.SetGlobalKey(marker);
    }

    // The two-argument overload also sees defeats saved before installing YNW.
    internal static bool Has(ZoneSystem zone, string key)
    {
        if (!IsDefeat(key))
            return zone.GetGlobalKey(key);

        return zone.GetGlobalKey(Marker(key), out _) || zone.GetGlobalKey(key, out _);
    }

    internal static void CheckCorePatches()
    {
        void Require(IEnumerable<Patch>? patches, Type type, string name)
        {
            if (patches == null || patches.Count(p => p.owner == YouAreNotWorthyPlugin.ModGUID
                    && p.PatchMethod.DeclaringType == type && p.PatchMethod.Name == name) != 1)
                throw new InvalidOperationException($"Missing or duplicate {type.FullName}.{name}.");
        }

        var death = Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(Character), "OnDeath", Type.EmptyTypes));
        Require(death?.Postfixes, typeof(DefeatKeyPatches), "Postfix");
        Require(death?.Prefixes, typeof(DefeatKeyPatches), "Prefix");
        Require(death?.Transpilers, typeof(Character_OnDeath_DefeatKey_Patch), "Transpiler");
        var get = AccessTools.DeclaredMethod(typeof(ZoneSystem), "GetGlobalKey", new[] { typeof(string) });
        Require(Harmony.GetPatchInfo(get)?.Prefixes, typeof(ZoneSystem_GetGlobalKey_Patches), "StringPrefix");
        var rpc = new[] { typeof(long), typeof(string) };
        Require(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(ZoneSystem), "RPC_SetGlobalKey", rpc))?.Prefixes,
            typeof(ZoneSystem_RPC_SetGlobalKey_Patch), "Prefix");
        Require(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(ZoneSystem), "RPC_RemoveGlobalKey", rpc))?.Prefixes,
            typeof(ZoneSystem_RemoveBossMarker), "Prefix");
    }
}
