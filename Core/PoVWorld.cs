using System;
using System.Collections.Generic;

namespace YouAreNotWorthy;

// World progress belongs to this world even if the last player leaves or changes character.
// Never derive it from a visiting character's keys. Only the names are cached.
internal static class PoVWorld
{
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
        if (!IsDefeat(key) || !PoVCompatibility.AtBoundary() || !ZNet.instance || !ZNet.instance.IsServer())
            return;

        ZoneSystem zone = ZoneSystem.instance;
        if (!zone || !PlayerKeys.TryValidateRequestedPersonalKey(key, out string canonical))
            return;
        string marker = Marker(canonical);
        if (!zone.GetGlobalKey(marker, out _))
            zone.SetGlobalKey(marker);
    }

    // Called only by the selected PoV world computations. The two-argument overload
    // reads real world data, including kills already saved before YNW was installed.
    internal static bool Has(ZoneSystem zone, string key)
    {
        if (!PoVCompatibility.Active || !IsDefeat(key))
            return zone.GetGlobalKey(key);

        return zone.GetGlobalKey(Marker(key), out _) || zone.GetGlobalKey(key, out _);
    }
}
