using System;
using System.Collections.Generic;
using HarmonyLib;
using ServerSync;
using UnityEngine;

namespace YouAreNotWorthy;

// Only registered server prefabs establish new defeat keys. A lookup, a raid
// condition or a client reporting a death must never add a key to this list.
[HarmonyPatch]
internal static class DefeatKeyCatalog
{
    private static CustomSyncedValue<string>? _synced;
    private static string _published = "";
    private static ZNetScene? _scene;
    private static bool _dirty;
    private static float _retryAt;
    internal static IReadOnlyList<(string Prefab, string Key)> Sources { get; private set; }
        = Array.Empty<(string, string)>();

    internal static void Initialize(ConfigSync sync)
    {
        _synced = new CustomSyncedValue<string>(sync, "DefeatPrefabKeys", "");
        _synced.ValueChanged += ApplySyncedKeys;
    }

    // All scene Awake handlers have run, including COAH's prefab registration.
    // Publish before ZNet.Start loads the world or accepts the first connection.
    [HarmonyPostfix, HarmonyPatch(typeof(ZoneSystem), "Start")]
    private static void StartWorld()
    {
        Clear();
        _scene = ZNetScene.instance;
        if (!ZNet.instance || !ZNet.instance.IsServer() || _synced == null) return;
        // Never advertise the previous server's list if the first scan fails.
        if (_synced.Value != "") _synced.Value = "";
        _dirty = true;
        RefreshIfNeeded();
    }

    internal static void Invalidate()
    {
        if (_scene != null) _dirty = true;
    }

    internal static void RefreshIfNeeded()
    {
        if (!_dirty || Time.realtimeSinceStartup < _retryAt) return;
        if (!_scene || !ZNet.instance || !ZNet.instance.IsServer()
            || !YouAreNotWorthyPlugin.IsSourceOfTruth || _synced == null)
        {
            _dirty = false;
            return;
        }

        try
        {
            List<(string Prefab, string Key)> sources = new();
            SortedSet<string> names = new(StringComparer.Ordinal);
            foreach (var prefab in ValheimNameUtils.EnumerateRegisteredPrefabs(_scene!))
            {
                var character = prefab.GetComponent<Character>();
                if (!character || string.IsNullOrWhiteSpace(character.m_defeatSetGlobalKey)) continue;
                string key = character.m_defeatSetGlobalKey.Trim();
                sources.Add((ValheimNameUtils.GetPrefabName(prefab), key));
                if (PlayerKeys.IsValidGrantName(key) && !ProgressionIndex.IsReservedWorldKey(key))
                    names.Add(key);
            }

            Sources = sources;
            string value = string.Join("\n", names);
            if (value != _published)
            {
                ProgressionIndex.SetPrefabKeys(names);
                _published = value;
                YouAreNotWorthyPlugin.RefreshKeyPolicy();
            }
            if (_synced.Value != value) _synced.Value = value;
            _dirty = false;
            _retryAt = 0;
        }
        catch (Exception ex)
        {
            _retryAt = Time.realtimeSinceStartup + 5f;
            YouAreNotWorthyPlugin.Log.LogError($"Could not refresh server defeat keys. Retrying in 5 seconds. {ex}");
        }
    }

    private static void ApplySyncedKeys()
    {
        if (_synced == null || !_scene || !ZNet.instance) return;
        if (ZNet.instance.IsServer())
        {
            // Even an administrator cannot replace the server's prefab list.
            if (_synced.Value != _published) _synced.Value = _published;
            return;
        }
        if (YouAreNotWorthyPlugin.IsSourceOfTruth || !ConfigSync.ProcessingServerUpdate || _synced.Value == null) return;
        string[] keys = _synced.Value.Length == 0 ? Array.Empty<string>() : _synced.Value.Split('\n');
        foreach (string key in keys)
            if (!PlayerKeys.IsValidGrantName(key) || ProgressionIndex.IsReservedWorldKey(key)) return;
        ProgressionIndex.SetPrefabKeys(keys);
        YouAreNotWorthyPlugin.RefreshKeyPolicy();
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ZNetScene), "Shutdown")]
    private static void StopWorld(ZNetScene __instance)
    {
        if (ReferenceEquals(__instance, _scene)) Clear();
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ZNetScene), "OnDestroy")]
    private static void DestroyWorld(ZNetScene __instance) => StopWorld(__instance);

    private static void Clear()
    {
        _scene = null;
        _dirty = false;
        _retryAt = 0;
        _published = "";
        Sources = Array.Empty<(string, string)>();
        ProgressionIndex.SetPrefabKeys(Array.Empty<string>());
    }

    internal static void Shutdown()
    {
        if (_synced != null) _synced.ValueChanged -= ApplySyncedKeys;
        _synced = null;
        Clear();
    }
}
