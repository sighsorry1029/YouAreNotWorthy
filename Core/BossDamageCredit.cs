using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using UnityEngine;

namespace YouAreNotWorthy;

// The server owns the ledger. Its keys identify one boss instance and one
// connected character, even when a different client takes over the boss AI.
internal static class BossDamageCredit
{
    private const string HitRpc = "YNW_BossDirectHit";
    private const string DeathRpc = "YNW_BossDefeat";
    private const string GrantRpc = "YNW_BossCreditGrant";
    private const double NetworkGrace = 5;
    private const double ConfirmationTimeout = 120;
    private static readonly Dictionary<Character, Action<float, Character>> Listeners = new();
    private static readonly Dictionary<ZDOID, Fight> Fights = new();
    private static ZDOMan? _world;
    private static double _nextCleanup;

    private static int _windowSeconds;
    internal static bool Enabled => _windowSeconds > 0;
    private static double Now => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

    internal static void SetWindow(int seconds)
    {
        if (_windowSeconds == seconds)
            return;
        _windowSeconds = seconds;
        ResetWorld();
        if (Enabled)
            StartWorld();
    }

    internal static void StartWorld()
    {
        if (!Enabled || !ZNetScene.instance || !ZNet.instance)
            return;
        if (ZNet.instance.IsServer() && _world == null && ZDOMan.instance != null)
        {
            _world = ZDOMan.instance;
            _world.m_onZDODestroyed += OnDestroyed;
        }
        foreach (Character character in Character.GetAllCharacters())
            Watch(character);
    }

    internal static void ResetWorld()
    {
        if (_world != null)
            _world.m_onZDODestroyed -= OnDestroyed;
        _world = null;
        foreach (var entry in Listeners)
            entry.Key.m_onDamaged -= entry.Value;
        Listeners.Clear();
        Fights.Clear();
        _nextCleanup = 0;
    }

    internal static void Watch(Character boss)
    {
        if (!Enabled || !boss || !boss.IsBoss() || Listeners.ContainsKey(boss))
            return;
        void OnDamage(float amount, Character attacker)
        {
            try
            {
                if (!(amount > 0) || !(attacker is Player player) || !boss.IsOwner() || !ZNet.instance)
                    return;
                ZDOID id = boss.GetZDOID();
                ZDOID source = player.GetZDOID();
                if (id.IsNone() || source.IsNone())
                    return;
                if (ZNet.instance.IsServer())
                    ReceiveHit(null, id, source);
                else
                    ZNet.instance.GetServerPeer()?.m_rpc.Invoke(HitRpc, id, source);
            }
            catch (Exception ex)
            {
                YouAreNotWorthyPlugin.Log.LogWarning($"Could not report direct damage to a boss: {ex.Message}");
            }
        }
        Listeners.Add(boss, OnDamage);
        boss.m_onDamaged += OnDamage;
    }

    internal static void Unwatch(Character character)
    {
        if (Listeners.TryGetValue(character, out var listener))
        {
            character.m_onDamaged -= listener;
            Listeners.Remove(character);
        }
    }

    internal static void Shutdown()
    {
        SetWindow(0);
        if (!ZNet.instance)
            return;
        foreach (ZNetPeer peer in ZNet.instance.GetConnectedPeers())
        {
            peer.m_rpc.Unregister(HitRpc);
            peer.m_rpc.Unregister(DeathRpc);
            peer.m_rpc.Unregister(GrantRpc);
        }
    }

    internal static void RegisterPeer(ZNet net, ZNetPeer peer)
    {
        try
        {
            BindPeer(net, peer);
        }
        catch (Exception ex)
        {
            YouAreNotWorthyPlugin.Log.LogWarning($"Could not register boss damage RPCs: {ex.Message}");
        }
    }

    private static void BindPeer(ZNet net, ZNetPeer peer)
    {
        if (net.IsServer())
        {
            peer.m_rpc.Register<ZDOID, ZDOID>(HitRpc, (rpc, boss, attacker) =>
            {
                if (Enabled && YouAreNotWorthyPlugin.IsApiReady && IsReporter(peer, rpc))
                    ReceiveHit(peer, boss, attacker);
            });
            peer.m_rpc.Register<ZDOID, string, Vector3>(DeathRpc, (rpc, boss, key, pos) =>
            {
                if (YouAreNotWorthyPlugin.IsApiReady && IsReporter(peer, rpc))
                    ReceiveDeath(peer, boss, key, pos);
            });
        }
        else
        {
            peer.m_rpc.Register<long, string>(GrantRpc, (rpc, expectedPlayer, key) =>
            {
                Player player = Player.m_localPlayer;
                if (YouAreNotWorthyPlugin.IsApiReady && DirectPeerChecks.IsServerConnection(rpc)
                    && player && player.GetPlayerID() == expectedPlayer)
                    PlayerKeys.MutateLocal(key, add: true);
            });
        }
    }

    private static bool IsReporter(ZNetPeer peer, ZRpc rpc) =>
        ReferenceEquals(peer.m_rpc, rpc) && PlayerKeys.TryGetAuthenticatedPeerCharacter(peer, out _);

    internal static bool TryReportDeath(ZDOID boss, string key, Vector3 position)
    {
        ZNet net = ZNet.instance;
        if (!Enabled || !net)
            return false;
        if (net.IsServer())
            return ReceiveDeath(null, boss, key, position);
        ZNetPeer? server = net.GetServerPeer();
        if (server?.m_rpc == null || !server.m_rpc.IsConnected())
            return false;
        server.m_rpc.Invoke(DeathRpc, boss, key, position);
        return true;
    }

    private static Fight? FindBoss(ZDOID id)
    {
        if (_world == null || id.IsNone())
            return null;
        if (Fights.TryGetValue(id, out Fight fight))
            return fight;
        ZDO? zdo = _world.GetZDO(id);
        GameObject? prefab = zdo == null ? null : ZNetScene.instance.GetPrefab(zdo.GetPrefab());
        Character? boss = prefab ? prefab.GetComponent<Character>() : null;
        if (!boss || !boss.IsBoss())
            return null;
        fight = new Fight(boss.m_defeatSetGlobalKey, prefab!.name, _windowSeconds);
        Fights.Add(id, fight);
        return fight;
    }

    internal static void ChangingOwner(ZDO zdo, long newOwner)
    {
        if (_world == null || !zdo.Persistent)
            return;
        long old = zdo.GetOwner();
        if (old == 0 || old == newOwner || !ReferenceEquals(_world.GetZDO(zdo.m_uid), zdo))
            return;
        // The old owner's final hit and the new owner's death notice travel on
        // different connections. Remember only server-observed handoffs.
        FindBoss(zdo.m_uid)?.RememberOwner(old, Now);
    }

    private static void ReceiveHit(ZNetPeer? reporter, ZDOID bossId, ZDOID attacker)
    {
        if (attacker.IsNone() || _world == null)
            return;
        Fight? fight = FindBoss(bossId);
        long sender = reporter?.m_uid ?? ZDOMan.GetSessionID();
        double now = Now;
        if (fight == null || !fight.AcceptsHit(sender, _world.GetZDO(bossId)?.GetOwner() ?? 0, now))
            return;
        ZNetPeer? peer = ZNet.instance.GetPeer(attacker.UserID);
        long playerId;
        if (peer != null && peer.m_characterID == attacker && PlayerKeys.TryGetAuthenticatedPeerCharacter(peer, out ZDO zdo))
            playerId = zdo.GetLong(ZDOVars.s_playerID, 0L);
        else if (Player.m_localPlayer && Player.m_localPlayer.IsOwner() && Player.m_localPlayer.GetZDOID() == attacker)
        {
            peer = null;
            playerId = Player.m_localPlayer.GetPlayerID();
        }
        else
            return;
        if (playerId != 0)
            fight.Hit(peer, playerId, now, Grant);
    }

    private static bool ReceiveDeath(ZNetPeer? reporter, ZDOID bossId, string key, Vector3 position)
    {
        if (bossId.IsNone() || !PlayerKeys.IsFinite(position))
            return false;
        Fight? fight = Enabled ? FindBoss(bossId) : null;
        ZDO? boss = _world?.GetZDO(bossId);
        long sender = reporter?.m_uid ?? ZDOMan.GetSessionID();
        double now = Now;
        if (boss != null && (fight == null
            || (sender != boss.GetOwner() && !fight.RecentOwner(sender, now))))
            return false;
        if (!PlayerKeys.TryValidateRequestedPersonalKey(key, out string canonical))
            return false;
        if (fight != null && fight.HasReward(canonical))
            return true;
        if (boss == null && fight != null)
            return false;
        bool configured = ProgressionIndex.TryGetDefeatPrefabs(canonical, out _);
        if (!configured)
            KeyReferenceWriter.ObserveGlobalKey(canonical);
        if (fight == null || !fight.AllowsKey(canonical) || !fight.AcceptsDeath(sender, boss!.GetOwner()))
        {
            // Exactly the existing authenticated positional request policy.
            // An unverified boss or a live config change never expands its radius.
            return PlayerKeys.TryDistributePersonalKeyAt(canonical, position);
        }
        var outside = fight.StartReward(canonical, sender, now);
        return outside == null || PlayerKeys.TryDistributePersonalKeyAt(canonical, position,
            (peer, id) => outside.Add((peer, id)));
    }

    private static void OnDestroyed(ZDO zdo)
    {
        if (!Fights.TryGetValue(zdo.m_uid, out Fight fight))
            return;
        try
        {
            if (fight.HasDeath && !fight.Expired(Now))
                fight.Confirm(Grant);
            else
                Fights.Remove(zdo.m_uid);
        }
        catch (Exception ex)
        {
            Fights.Remove(zdo.m_uid);
            YouAreNotWorthyPlugin.Log.LogWarning($"Could not finish boss damage credit: {ex.Message}");
        }
    }

    private static void Grant(ZNetPeer? peer, long expectedPlayer, string key)
    {
        // This runs inside native ZDO destruction. A failed delivery must
        // neither interrupt that operation nor prevent the next player's grant.
        try
        {
            if (peer == null)
            {
                if (Player.m_localPlayer && Player.m_localPlayer.GetPlayerID() == expectedPlayer)
                    PlayerKeys.MutateLocal(key, add: true);
            }
            else if (PlayerKeys.TryGetAuthenticatedPeerCharacter(peer, out ZDO current)
                     && current.GetLong(ZDOVars.s_playerID, 0L) == expectedPlayer)
                peer.m_rpc.Invoke(GrantRpc, expectedPlayer, key);
        }
        catch (Exception ex)
        {
            YouAreNotWorthyPlugin.Log.LogWarning($"Could not deliver boss defeat key '{key}': {ex.Message}");
        }
    }

    internal static void Expire()
    {
        if (Fights.Count == 0)
            return;
        double now = Now;
        if (now < _nextCleanup)
            return;
        _nextCleanup = now + NetworkGrace;
        List<ZDOID>? expired = null;
        foreach (var entry in Fights)
        {
            if (entry.Value.Expired(now))
                (expired ??= new()).Add(entry.Key);
            else
                entry.Value.Prune(now);
        }
        if (expired != null)
            foreach (ZDOID id in expired)
                Fights.Remove(id);
    }

    // All times are measured on the server's monotonic clock. No names, clocks,
    // requested recipient lists or progression keys supplied by a hitter are trusted.
    internal sealed class Fight
    {
        private readonly string _nativeKey;
        private readonly string _prefab;
        private readonly int _window;
        private readonly Dictionary<(ZNetPeer?, long), double> _hits = new();
        private readonly Dictionary<long, double> _formerOwners = new();
        private readonly Dictionary<string, HashSet<(ZNetPeer?, long)>> _outside = new(StringComparer.OrdinalIgnoreCase);
        private double _lastActivity = Now;
        private long _deathOwner;
        private double _death;
        private bool _confirmed;
        internal bool HasDeath => _outside.Count != 0;

        internal Fight(string nativeKey, string prefab, int window)
        {
            _nativeKey = nativeKey;
            _prefab = prefab;
            _window = window;
        }

        internal bool HasReward(string key) => _outside.ContainsKey(key);

        internal bool AllowsKey(string key) =>
            string.Equals(key, _nativeKey, StringComparison.OrdinalIgnoreCase)
            || (ProgressionIndex.TryGetDefeatKeys(_prefab, out var keys)
                && ContainsKey(keys, key));

        private static bool ContainsKey(IReadOnlyList<string> keys, string key)
        {
            foreach (string configured in keys)
                if (string.Equals(configured, key, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        internal void RememberOwner(long owner, double now)
        {
            _formerOwners[owner] = now;
            _lastActivity = now;
        }

        internal bool RecentOwner(long sender, double now) =>
            _formerOwners.TryGetValue(sender, out double left) && now - left <= NetworkGrace;

        internal bool AcceptsHit(long sender, long owner, double now)
        {
            if (sender == 0)
                return false;
            if (!HasDeath && sender == owner)
                return true;
            if (HasDeath && (sender == _deathOwner || now - _death > NetworkGrace))
                return false;
            return RecentOwner(sender, now);
        }

        internal bool AcceptsDeath(long sender, long owner) =>
            !_confirmed && sender != 0 && sender == owner && (!HasDeath || sender == _deathOwner);

        internal void Hit(ZNetPeer? peer, long playerId, double now, Action<ZNetPeer?, long, string> grant)
        {
            _lastActivity = now;
            // A report accepted after the death can only be in flight from a
            // previous owner. It cannot extend this encounter's cutoff.
            _hits[(peer, playerId)] = HasDeath ? _death : now;
            if (_confirmed)
                Deliver(peer, playerId, grant);
        }

        internal HashSet<(ZNetPeer?, long)>? StartReward(string key, long sender, double now)
        {
            if (_outside.ContainsKey(key))
                return null;
            if (!HasDeath)
            {
                _deathOwner = sender;
                _death = now;
            }
            var recipients = new HashSet<(ZNetPeer?, long)>();
            _outside.Add(key, recipients);
            return recipients;
        }

        internal void Confirm(Action<ZNetPeer?, long, string> grant)
        {
            _confirmed = true;
            foreach (var hit in _hits)
                if (_death - hit.Value <= _window)
                    Deliver(hit.Key.Item1, hit.Key.Item2, grant);
        }

        private void Deliver(ZNetPeer? peer, long playerId, Action<ZNetPeer?, long, string> grant)
        {
            foreach (var reward in _outside)
                if (reward.Value.Remove((peer, playerId)))
                    grant(peer, playerId, reward.Key);
        }

        internal bool Expired(double now) => HasDeath
            ? now - _death > (_confirmed ? NetworkGrace : ConfirmationTimeout)
            : now - _lastActivity > Math.Max(_window, NetworkGrace);

        internal void Prune(double now)
        {
            RemoveOlderThan(_formerOwners, now - NetworkGrace);
            // A pending death freezes eligibility at its own timestamp.
            RemoveOlderThan(_hits, (HasDeath ? _death : now) - _window);
        }

        private static void RemoveOlderThan<T>(Dictionary<T, double> times, double cutoff) where T : notnull
        {
            List<T>? expired = null;
            foreach (var entry in times)
                if (entry.Value < cutoff)
                    (expired ??= new()).Add(entry.Key);
            if (expired != null)
                foreach (T id in expired)
                    times.Remove(id);
        }
    }
}

[HarmonyPatch]
internal static class BossDamageCreditPatches
{
    [HarmonyPostfix, HarmonyPatch(typeof(Character), "Awake")]
    private static void CharacterAwake(Character __instance) => BossDamageCredit.Watch(__instance);

    [HarmonyPrefix, HarmonyPatch(typeof(Character), "OnDestroy")]
    private static void CharacterDestroy(Character __instance) => BossDamageCredit.Unwatch(__instance);

    [HarmonyPrefix, HarmonyPatch(typeof(ZDO), nameof(ZDO.SetOwner))]
    private static void ChangingOwner(ZDO __instance, long uid)
    {
        try
        {
            BossDamageCredit.ChangingOwner(__instance, uid);
        }
        catch (Exception ex)
        {
            YouAreNotWorthyPlugin.Log.LogWarning($"Could not track boss ownership change: {ex.Message}");
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(ZNetScene), "Awake")]
    private static void StartScene() => BossDamageCredit.StartWorld();

    [HarmonyPrefix, HarmonyPatch(typeof(ZNetScene), "Shutdown")]
    private static void StopScene() => BossDamageCredit.ResetWorld();

    [HarmonyPrefix, HarmonyPatch(typeof(ZNetScene), "OnDestroy")]
    private static void DestroyScene() => BossDamageCredit.ResetWorld();
}
