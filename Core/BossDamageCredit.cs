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
    private const string HitRpc = "YNW_BossDirectHitV2";
    private const string DeathRpc = "YNW_BossDefeatV2";
    private const double ReportInterval = 1;
    private const double NetworkGrace = 5;
    private const double ConfirmationTimeout = 120;
    private static readonly Dictionary<Character, Action<float, Character>> Listeners = new();
    private static readonly Dictionary<ZDOID, Fight> Fights = new();
    private static ZDOMan? _world;
    private static double _nextCleanup;

    private static int _windowSeconds;
    internal static bool Enabled => _windowSeconds > 0;
    internal static bool TrackDeaths => Enabled || PoVCompatibility.Active || CoahCompatibility.Active;
    private static double Now => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

    internal static void SetWindow(int seconds)
    {
        if (_windowSeconds == seconds)
            return;
        _windowSeconds = seconds;
        ResetWorld();
        if (TrackDeaths)
            StartWorld();
    }

    internal static void StartWorld()
    {
        if (!TrackDeaths || !ZNetScene.instance || !ZNet.instance)
            return;
        if (ZNet.instance.IsServer() && _world == null && ZDOMan.instance != null)
        {
            _world = ZDOMan.instance;
            _world.m_onZDODestroyed += OnDestroyed;
        }
        if (!Enabled)
            return;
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
        // This listener (and its history) lives only as long as this loaded boss.
        HitReports? reports = null;
        void OnDamage(float amount, Character attacker)
        {
            try
            {
                if (!(amount > 0) || !(attacker is Player player) || !boss.IsOwner() || !ZNet.instance)
                    return;
                if (!PersonalKeySnapshot.TryGetPlayerZdo(player, out ZDO character))
                    return;
                ZDO? victim = ZDOMan.instance.GetZDO(boss.GetZDOID());
                if (victim == null)
                    return;
                ZDOID source = character.m_uid;
                int generation = PlayerKeys.Generation(character);
                ushort ownerRevision = victim.OwnerRevision;
                double now = Now;
                if (reports != null && reports.Recent(source, generation, ownerRevision, now))
                    return;
                if (ZNet.instance.IsServer())
                {
                    if (!ReceiveHit(null, victim.m_uid, source, generation))
                        return;
                }
                else
                {
                    ZRpc? rpc = ZNet.instance.GetServerPeer()?.m_rpc;
                    if (rpc == null || !rpc.IsConnected())
                        return;
                    rpc.Invoke(HitRpc, victim.m_uid, source, generation);
                }
                (reports ??= new()).Sent(source, generation, ownerRevision, now);
            }
            catch (Exception ex)
            {
                YouAreNotWorthyPlugin.Log.LogWarning($"Could not report direct damage to a boss: {ex.Message}");
            }
        }
        Listeners.Add(boss, OnDamage);
        boss.m_onDamaged += OnDamage;
    }

    // One stamp per attacking character, not one timer or pending RPC per hit.
    private sealed class HitReports
    {
        private readonly Dictionary<ZDOID, (int Generation, ushort OwnerRevision, double Time)> _sent = new();

        internal bool Recent(ZDOID source, int generation, ushort ownerRevision, double now) =>
            _sent.TryGetValue(source, out var last) && last.Generation == generation
            && last.OwnerRevision == ownerRevision && now - last.Time < ReportInterval;

        internal void Sent(ZDOID source, int generation, ushort ownerRevision, double now) =>
            _sent[source] = (generation, ownerRevision, now);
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
        _windowSeconds = 0;
        ResetWorld();
        if (!ZNet.instance)
            return;
        foreach (ZNetPeer peer in ZNet.instance.GetConnectedPeers())
        {
            peer.m_rpc.Unregister(HitRpc);
            peer.m_rpc.Unregister(DeathRpc);
            peer.m_rpc.Unregister(PlayerKeys.GrantRpc);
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
            peer.m_rpc.Register<ZDOID, ZDOID, int>(HitRpc, (rpc, boss, attacker, generation) =>
            {
                if (Enabled && YouAreNotWorthyPlugin.IsApiReady && IsReporter(peer, rpc))
                    ReceiveHit(peer, boss, attacker, generation);
            });
            peer.m_rpc.Register<ZDOID, string, Vector3, double>(DeathRpc, (rpc, boss, key, pos, time) =>
            {
                if (YouAreNotWorthyPlugin.IsApiReady && IsReporter(peer, rpc))
                    ReceiveDeath(peer, boss, key, pos, time);
            });
        }
    }

    private static bool IsReporter(ZNetPeer peer, ZRpc rpc) =>
        ReferenceEquals(peer.m_rpc, rpc) && PlayerKeys.TryGetAuthenticatedPeerCharacter(peer, out _);

    internal static bool TryReportDeath(ZDOID boss, string key, Vector3 position, double eventTime)
    {
        ZNet net = ZNet.instance;
        if (!TrackDeaths || !net)
            return false;
        if (net.IsServer())
            return ReceiveDeath(null, boss, key, position, eventTime);
        ZNetPeer? server = net.GetServerPeer();
        if (server?.m_rpc == null || !server.m_rpc.IsConnected())
            return false;
        server.m_rpc.Invoke(DeathRpc, boss, key, position, eventTime);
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

    private static bool ReceiveHit(ZNetPeer? reporter, ZDOID bossId, ZDOID attacker, int generation)
    {
        if (attacker.IsNone() || _world == null)
            return false;
        Fight? fight = FindBoss(bossId);
        long sender = reporter?.m_uid ?? ZDOMan.GetSessionID();
        double now = Now;
        if (fight == null || !fight.AcceptsHit(sender, _world.GetZDO(bossId)?.GetOwner() ?? 0, now))
            return false;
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
            return false;
        ZDO? current = _world.GetZDO(attacker);
        if (playerId == 0 || current == null || generation < 0 || PlayerKeys.Generation(current) != generation)
            return false;
        fight.Hit(peer, playerId, generation, now, PlayerKeys.Grant);
        return true;
    }

    private static bool ReceiveDeath(ZNetPeer? reporter, ZDOID bossId, string key, Vector3 position, double eventTime)
    {
        if (bossId.IsNone() || !PlayerKeys.IsFinite(position) || !PlayerKeys.ValidTime(eventTime))
            return false;
        eventTime = Math.Min(eventTime, ZNet.instance.GetTimeSeconds());
        Fight? fight = TrackDeaths ? FindBoss(bossId) : null;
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
            return PlayerKeys.TryDistributePersonalKeyAt(canonical, position, eventTime);
        }
        var outside = fight.StartReward(canonical, sender, now, eventTime);
        return outside == null || PlayerKeys.TryDistributePersonalKeyAt(canonical, position, eventTime,
            Enabled ? (peer, id, generation) => outside.Add((peer, id, generation)) : null);
    }

    private static void OnDestroyed(ZDO zdo)
    {
        if (!Fights.TryGetValue(zdo.m_uid, out Fight fight))
            return;
        try
        {
            if (fight.HasDeath && !fight.Expired(Now))
            {
                fight.Confirm(PlayerKeys.Grant);
                WorldBossKeys.Record(fight.ConfirmedBossKey);
            }
            else
                Fights.Remove(zdo.m_uid);
        }
        catch (Exception ex)
        {
            Fights.Remove(zdo.m_uid);
            YouAreNotWorthyPlugin.Log.LogWarning($"Could not finish boss damage credit: {ex.Message}");
        }
    }

    // An arena reset can destroy a boss whose owner already reported a kill.
    // Its delayed removal must still finish personal rewards without undoing the reset.
    internal static void CancelPendingWorldDefeat(string key)
    {
        foreach (Fight fight in Fights.Values)
            fight.CancelWorldDefeat(key);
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

    // Only the server's monotonic clock governs credit. World time travels
    // with the award solely to reject events predating a local rebirth.
    internal sealed class Fight
    {
        private readonly string _nativeKey;
        private readonly string _prefab;
        private readonly double _window;
        private readonly Dictionary<(ZNetPeer?, long, int), double> _hits = new();
        private readonly Dictionary<long, double> _formerOwners = new();
        private readonly Dictionary<string, HashSet<(ZNetPeer?, long, int)>> _outside = new(StringComparer.OrdinalIgnoreCase);
        private double _lastActivity = Now;
        private long _deathOwner;
        private double _death;
        private double _eventTime;
        private bool _confirmed;
        private bool _worldDefeatCancelled;
        internal bool HasDeath => _outside.Count != 0;
        // Configured bonus keys and unconfirmed owner reports never advance the world.
        internal string? ConfirmedBossKey => _confirmed && !_worldDefeatCancelled && !string.IsNullOrEmpty(_nativeKey)
            && HasReward(_nativeKey) ? _nativeKey : null;

        internal void CancelWorldDefeat(string key)
        {
            if (HasDeath && string.Equals(_nativeKey, key, StringComparison.OrdinalIgnoreCase))
                _worldDefeatCancelled = true;
        }

        internal Fight(string nativeKey, string prefab, int window)
        {
            _nativeKey = nativeKey;
            _prefab = prefab;
            // The last actual hit may be just under one report interval newer.
            _window = window + ReportInterval;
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

        internal void Hit(ZNetPeer? peer, long playerId, int generation, double now, Action<ZNetPeer?, long, int, string, double> grant)
        {
            _lastActivity = now;
            // A report accepted after the death can only be in flight from a
            // previous owner. It cannot extend this encounter's cutoff.
            _hits[(peer, playerId, generation)] = HasDeath ? _death : now;
            if (_confirmed)
                Deliver(peer, playerId, generation, grant);
        }

        internal HashSet<(ZNetPeer?, long, int)>? StartReward(string key, long sender, double now, double eventTime)
        {
            if (_outside.ContainsKey(key))
                return null;
            if (!HasDeath)
            {
                _deathOwner = sender;
                _death = now;
                _eventTime = eventTime;
            }
            var recipients = new HashSet<(ZNetPeer?, long, int)>();
            _outside.Add(key, recipients);
            return recipients;
        }

        internal void Confirm(Action<ZNetPeer?, long, int, string, double> grant)
        {
            _confirmed = true;
            foreach (var hit in _hits)
                if (_death - hit.Value <= _window)
                    Deliver(hit.Key.Item1, hit.Key.Item2, hit.Key.Item3, grant);
        }

        private void Deliver(ZNetPeer? peer, long playerId, int generation, Action<ZNetPeer?, long, int, string, double> grant)
        {
            foreach (var reward in _outside)
                if (reward.Value.Remove((peer, playerId, generation)))
                    grant(peer, playerId, generation, reward.Key, _eventTime);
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
    private static void StartScene()
    {
        PoVCompatibility.Refresh();
        CoahCompatibility.Refresh();
        BossDamageCredit.StartWorld();
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ZNetScene), "Shutdown")]
    private static void StopScene() => BossDamageCredit.ResetWorld();

    [HarmonyPrefix, HarmonyPatch(typeof(ZNetScene), "OnDestroy")]
    private static void DestroyScene() => BossDamageCredit.ResetWorld();
}
