using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BepInEx.Bootstrap;
using UnityEngine;
using Object = UnityEngine.Object;

namespace YouAreNotWorthy;

internal enum PersonalKeyMutationResult : byte
{
    InvalidKey,
    NoLocalPlayer,
    Added,
    AlreadyPresent,
    Removed,
    NotPresent
}

internal static class PlayerKeys
{
    internal const string GrantRpc = "YNW_GrantPersonalKeyV2";
    private static readonly int GenerationHash = "LevelNStat_RebirthCount".GetStableHashCode();
    private const string RpcDistributePersonalKeyAt = "YNW_DistributePersonalKeyAtV2";
    private const int MaxPersonalKeyLength = 256;
    internal const float PersonalKeyGrantRadius = 64f;
    internal const float BossDamageHorizontalRadius = 160f;

    private static ZRoutedRpc? _registeredRpc;

    internal static bool Has(string? key)
    {
        string normalizedKey = ValheimNameUtils.NormalizeKey(key);
        if (string.IsNullOrEmpty(normalizedKey))
        {
            return true;
        }

        if ((Object?)Player.m_localPlayer == null
            || !ProgressionIndex.TryGetCanonicalPersonalKey(normalizedKey, out string canonicalKey))
        {
            return false;
        }

        return HasNativeKey(Player.m_localPlayer, canonicalKey);
    }

    internal static bool HasNativeKey(Player? player, string? key)
    {
        if ((Object?)player == null || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        if (player.HaveUniqueKey(key))
        {
            return true;
        }

        foreach (string nativeKey in player.GetUniqueKeys())
        {
            if (string.Equals(nativeKey, key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static PersonalKeyMutationResult MutateLocal(string? key, bool add)
    {
        if (!ProgressionIndex.TryResolvePersonalKey(key, out string canonicalKey))
        {
            return PersonalKeyMutationResult.InvalidKey;
        }

        Player? player = Player.m_localPlayer;
        if ((Object?)player == null)
        {
            return PersonalKeyMutationResult.NoLocalPlayer;
        }

        if (add)
        {
            foreach (string nativeKey in player.GetUniqueKeys())
            {
                if (string.Equals(nativeKey, canonicalKey, StringComparison.OrdinalIgnoreCase))
                {
                    return PersonalKeyMutationResult.AlreadyPresent;
                }
            }

            player.AddUniqueKey(canonicalKey);
            return PersonalKeyMutationResult.Added;
        }

        List<string> storedKeys = FindNativeKeys(player, canonicalKey);
        if (storedKeys.Count == 0)
        {
            return PersonalKeyMutationResult.NotPresent;
        }

        bool removed = false;
        foreach (string storedKey in storedKeys)
        {
            removed |= player.RemoveUniqueKey(storedKey);
        }

        return removed ? PersonalKeyMutationResult.Removed : PersonalKeyMutationResult.NotPresent;
    }

    // LevelNStat mirrors the completed rebirth count. Without that optional
    // mirror, ordinary deaths and respawns stay in generation zero.
    internal static int Generation(ZDO character) => character.GetInt(GenerationHash, 0);

    internal static bool ValidTime(double time) => !double.IsNaN(time) && !double.IsInfinity(time);

    internal static bool AcceptsGrant(long expectedPlayer, int expectedGeneration,
        long currentPlayer, int currentGeneration, double eventTime, double cutoff) =>
        expectedPlayer != 0 && expectedPlayer == currentPlayer &&
        expectedGeneration >= 0 && expectedGeneration == currentGeneration &&
        ValidTime(eventTime) && eventTime > cutoff;

    // Resolve after plugin startup, on the first grant in a rebirth world.
    // The pending flag covers interrupted returns too. Let LevelNStat read
    // its own save format. The loaded assembly lives for the game session.
    private static readonly Lazy<Func<Player, bool>?> PendingReturn = new(ResolvePendingReturn);

    private static Func<Player, bool>? ResolvePendingReturn()
    {
        if (Chainloader.PluginInfos.TryGetValue("blizz.LevelNStat", out var plugin) && plugin.Instance)
        {
            Type? type = plugin.Instance.GetType().Assembly.GetType("LevelNStat.PlayerProgression");
            MethodInfo? method = type?.GetMethod("IsRebirthPending",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null, new[] { typeof(Player) }, null);
            if (method?.ReturnType == typeof(bool))
                return (Func<Player, bool>)method.CreateDelegate(typeof(Func<Player, bool>));
        }

        YouAreNotWorthyPlugin.Log.LogWarning("Cannot verify LevelNStat's pending return. Automatic personal keys are suspended in the character's rebirth world.");
        return null;
    }

    private static void ApplyLocalGrant(long expectedPlayer, int generation, string key, double eventTime)
    {
        Player player = Player.m_localPlayer;
        if (!player || !player.IsOwner() || !PersonalKeySnapshot.TryGetPlayerZdo(player, out ZDO character))
            return;

        int current = Generation(character);
        double cutoff = double.NegativeInfinity;
        if (current > 0 && player.m_customData.TryGetValue("LevelNStat_RebirthWorld", out string world)
            && world == ZNet.instance.GetWorldUID().ToString(CultureInfo.InvariantCulture))
        {
            if (PendingReturn.Value?.Invoke(player) != false
                || !player.m_customData.TryGetValue("LevelNStat_RebirthTime", out string raw)
                || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out cutoff)
                || !ValidTime(cutoff))
                return;
        }

        if (AcceptsGrant(expectedPlayer, generation, player.GetPlayerID(), current, eventTime, cutoff))
            MutateLocal(key, add: true);
    }

    internal static void Grant(ZNetPeer? peer, long expectedPlayer, int generation, string key, double eventTime)
    {
        // Deferred delivery can run inside native ZDO destruction. Isolate each recipient.
        try
        {
            if (peer == null)
                ApplyLocalGrant(expectedPlayer, generation, key, eventTime);
            else if (TryGetAuthenticatedPeerCharacter(peer, out ZDO current)
                && AcceptsGrant(expectedPlayer, generation, current.GetLong(ZDOVars.s_playerID, 0L),
                    Generation(current), eventTime, double.NegativeInfinity))
                peer.m_rpc.Invoke(GrantRpc, expectedPlayer, generation, key, eventTime);
        }
        catch (Exception ex)
        {
            YouAreNotWorthyPlugin.Log.LogWarning($"Could not deliver personal key '{key}': {ex.Message}");
        }
    }

    internal static void EnsurePlayerRpcRegistered()
    {
        ZRoutedRpc? rpc = ZRoutedRpc.instance;
        if (rpc == null)
        {
            return;
        }

        if (_registeredRpc == rpc)
        {
            return;
        }

        try
        {
            rpc.Register<string, Vector3, double>(RpcDistributePersonalKeyAt, RPC_DistributePersonalKeyAt);
            _registeredRpc = rpc;
        }
        catch (Exception ex)
        {
            YouAreNotWorthyPlugin.Log.LogError($"Failed to register YNW personal-key RPCs: {ex}");
        }
    }

    internal static bool TryGetAuthenticatedPeerCharacter(
        ZNetPeer? peer,
        out ZDO character)
    {
        character = null!;
        ZNet? net = ZNet.instance;
        ZDOMan? zdoMan = ZDOMan.instance;
        ZNetScene? scene = ZNetScene.instance;
        if (peer == null
            || (Object?)net == null
            || !net.IsServer()
            || zdoMan == null
            || (Object?)scene == null
            || !peer.IsReady()
            || peer.m_rpc == null
            || !peer.m_rpc.IsConnected()
            || peer.m_characterID.IsNone()
            || peer.m_characterID.UserID != peer.m_uid
            || !ReferenceEquals(net.GetPeer(peer.m_uid), peer))
        {
            return false;
        }

        ZDO? candidate = zdoMan.GetZDO(peer.m_characterID);
        if (candidate == null
            || !candidate.IsValid()
            || candidate.GetOwner() != peer.m_uid
            || candidate.GetLong(ZDOVars.s_playerID, 0L) == 0L)
        {
            return false;
        }

        GameObject? prefab = scene.GetPrefab(candidate.GetPrefab());
        if ((Object?)prefab == null || prefab.GetComponent<Player>() == null)
        {
            return false;
        }

        character = candidate;
        return true;
    }

    internal static bool TryDistributeGlobalKey(string? globalKey, long sender)
    {
        if (!ProgressionIndex.TryRegisterPersonalKey(globalKey, out string canonicalKey))
        {
            return false;
        }

        if (!TryGetSenderPosition(sender, out Vector3 sourcePosition))
        {
            YouAreNotWorthyPlugin.Log.LogWarning(
                $"Could not attribute global key '{globalKey}' to a player; no personal keys were distributed.");
            return false;
        }

        return TryDistributePersonalKeyAt(canonicalKey, sourcePosition, ZNet.instance.GetTimeSeconds());
    }

    internal static bool TryRequestPersonalKeyAt(
        string? personalKey,
        Vector3 eventPosition,
        bool originatedAsGlobalKey = false,
        ZDOID bossId = default)
    {
        if (!TryValidateRequestedPersonalKey(personalKey, out string canonicalKey))
        {
            return false;
        }

        try
        {
            double eventTime = ZNet.instance.GetTimeSeconds();
            if (!bossId.IsNone() && BossDamageCredit.TryReportDeath(bossId, canonicalKey, eventPosition, eventTime))
                return true;

            if ((Object?)ZNet.instance != null && ZNet.instance.IsServer())
            {
                if (originatedAsGlobalKey)
                {
                    KeyReferenceWriter.ObserveGlobalKey(canonicalKey);
                }

                return TryDistributePersonalKeyAt(canonicalKey, eventPosition, eventTime);
            }

            EnsurePlayerRpcRegistered();
            if (ZRoutedRpc.instance == null)
            {
                YouAreNotWorthyPlugin.Log.LogWarning(
                    $"Could not route personal key '{canonicalKey}' at its event position.");
                return false;
            }

            ZRoutedRpc.instance.InvokeRoutedRPC(
                RpcDistributePersonalKeyAt,
                canonicalKey,
                eventPosition, eventTime);
            return true;
        }
        catch (Exception ex)
        {
            YouAreNotWorthyPlugin.Log.LogWarning(
                $"Failed to route personal key '{canonicalKey}' with its event position: {ex}");
            return false;
        }
    }

    internal static bool TryDistributePersonalKeyAt(string? personalKey, Vector3 eventPosition,
        double eventTime, HashSet<(ZNetPeer?, long, int)>? bossCandidates = null)
    {
        if (!ProgressionIndex.TryRegisterPersonalKey(personalKey, out string canonicalKey))
        {
            return false;
        }

        ZNet? net = ZNet.instance;
        if ((Object?)net == null || !net.IsServer())
        {
            return false;
        }

        if (!ValidTime(eventTime))
            return false;
        eventTime = Math.Min(eventTime, net.GetTimeSeconds());

        // Snapshot eligibility when the server processes the death. Confirmation and
        // late hit reports must not move a player into or out of the candidate set.
        void Consider(ZNetPeer? peer, long id, int generation, Vector3 position)
        {
            switch (GetGrantRange(position, eventPosition, bossCandidates != null))
            {
                case GrantRange.Nearby:
                    Grant(peer, id, generation, canonicalKey, eventTime);
                    break;
                case GrantRange.BossDamage:
                    bossCandidates!.Add((peer, id, generation));
                    break;
            }
        }

        if (TryGetLocalServerPlayerPosition(out Vector3 localPosition)
            && PersonalKeySnapshot.TryGetPlayerZdo(Player.m_localPlayer, out ZDO local))
        {
            Consider(null, Player.m_localPlayer.GetPlayerID(), Generation(local), localPosition);
        }

        foreach (ZNetPeer peer in net.GetConnectedPeers())
        {
            if (!TryGetAuthenticatedPeerCharacter(peer, out ZDO character))
            {
                continue;
            }

            Consider(peer, character.GetLong(ZDOVars.s_playerID, 0L), Generation(character), character.GetPosition());
        }

        return true;
    }

    internal static void RegisterDirectPeer(ZNet net, ZNetPeer peer)
    {
        if (net.IsServer())
        {
            return;
        }

        try
        {
            peer.m_rpc.Register<long, int, string, double>(GrantRpc, RPC_SetPlayerKeyDirect);
        }
        catch (Exception ex)
        {
            YouAreNotWorthyPlugin.Log.LogError($"Failed to register the YNW direct personal-key grant RPC: {ex}");
        }
    }

    private static void RPC_SetPlayerKeyDirect(ZRpc server, long playerId, int generation, string key, double eventTime)
    {
        if (YouAreNotWorthyPlugin.IsApiReady && DirectPeerChecks.IsServerConnection(server))
            Grant(null, playerId, generation, key, eventTime);
    }

    private static void RPC_DistributePersonalKeyAt(
        long sender,
        string key,
        Vector3 eventPosition,
        double eventTime)
    {
        ZNet? net = ZNet.instance;
        if ((Object?)net == null || !net.IsServer())
        {
            YouAreNotWorthyPlugin.Log.LogWarning(
                $"Ignored non-server personal-key distribution request for '{SanitizeKeyForLog(key)}'.");
            return;
        }

        if (!TryGetAuthenticatedPeerCharacter(net.GetPeer(sender), out _))
        {
            YouAreNotWorthyPlugin.Log.LogWarning(
                $"Ignored personal-key distribution request for '{SanitizeKeyForLog(key)}' from an unready peer.");
            return;
        }

        if (!TryValidateRequestedPersonalKey(key, out string canonicalKey))
        {
            YouAreNotWorthyPlugin.Log.LogWarning(
                $"Ignored invalid personal-key distribution request from peer {sender}.");
            return;
        }

        if (!IsFinite(eventPosition) || !ValidTime(eventTime))
        {
            YouAreNotWorthyPlugin.Log.LogWarning(
                $"Ignored personal-key distribution request for '{canonicalKey}' with non-finite event data.");
            return;
        }

        // The only non-global event-position requests in the current schema are
        // configured custom defeat keys. Infer the reference category from the
        // authoritative server configuration instead of trusting a client flag.
        if (!ProgressionIndex.TryGetDefeatPrefabs(canonicalKey, out _))
        {
            KeyReferenceWriter.ObserveGlobalKey(canonicalKey);
        }

        TryDistributePersonalKeyAt(canonicalKey, eventPosition, eventTime);
    }

    private static bool TryGetSenderPosition(long sender, out Vector3 position)
    {
        position = Vector3.zero;
        ZNet? net = ZNet.instance;
        if ((Object?)net == null || !net.IsServer())
        {
            return false;
        }

        if (sender == ZNet.GetUID())
        {
            return TryGetLocalServerPlayerPosition(out position);
        }

        if (!TryGetAuthenticatedPeerCharacter(net.GetPeer(sender), out ZDO character))
        {
            return false;
        }

        position = character.GetPosition();
        return IsFinite(position);
    }

    private static bool TryGetLocalServerPlayerPosition(out Vector3 position)
    {
        position = Vector3.zero;
        ZNet? net = ZNet.instance;
        Player? player = Player.m_localPlayer;
        if ((Object?)net == null
            || !net.IsServer()
            || (Object?)player == null
            || !player.IsOwner()
            || player.GetZDOID().IsNone()
            || player.GetPlayerID() == 0L)
        {
            return false;
        }

        position = ((Component)player).transform.position;
        return IsFinite(position);
    }

    private enum GrantRange : byte { None, Nearby, BossDamage }

    private static GrantRange GetGrantRange(Vector3 playerPosition, Vector3 eventPosition, bool allowBossDamage)
    {
        if (!IsFinite(playerPosition) || !IsFinite(eventPosition))
            return GrantRange.None;
        if (Vector3.Distance(playerPosition, eventPosition) < PersonalKeyGrantRadius)
            return GrantRange.Nearby;
        if (!allowBossDamage)
            return GrantRange.None;

        float dx = playerPosition.x - eventPosition.x;
        float dz = playerPosition.z - eventPosition.z;
        return dx * dx + dz * dz < BossDamageHorizontalRadius * BossDamageHorizontalRadius
            ? GrantRange.BossDamage
            : GrantRange.None;
    }

    internal static bool IsValidGrantName(string candidate)
    {
        if (candidate.Length == 0 || candidate.Length > MaxPersonalKeyLength)
            return false;

        foreach (char character in candidate)
        {
            if (char.IsControl(character))
                return false;
        }
        return true;
    }

    internal static bool TryValidateRequestedPersonalKey(string? key, out string canonicalKey)
    {
        string candidate = (key ?? string.Empty).Trim();
        if (!IsValidGrantName(candidate))
        {
            canonicalKey = string.Empty;
            return false;
        }
        return ProgressionIndex.TryRegisterPersonalKey(candidate, out canonicalKey);
    }

    internal static bool IsFinite(Vector3 position)
    {
        return !float.IsNaN(position.x)
               && !float.IsInfinity(position.x)
               && !float.IsNaN(position.y)
               && !float.IsInfinity(position.y)
               && !float.IsNaN(position.z)
               && !float.IsInfinity(position.z);
    }

    private static string SanitizeKeyForLog(string? key)
    {
        string raw = key ?? string.Empty;
        int length = Math.Min(raw.Length, MaxPersonalKeyLength);
        char[] sanitized = new char[length];
        for (int i = 0; i < length; i++)
        {
            sanitized[i] = char.IsControl(raw[i]) ? '?' : raw[i];
        }

        return new string(sanitized);
    }

    private static List<string> FindNativeKeys(Player player, string key)
    {
        List<string> matches = new();
        foreach (string nativeKey in player.GetUniqueKeys())
        {
            if (string.Equals(nativeKey, key, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(nativeKey);
            }
        }

        return matches;
    }
}
