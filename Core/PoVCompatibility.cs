using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace YouAreNotWorthy;

internal static class PoVCompatibility
{
    internal const string Guid = "treextr.pathofvalheiman";
    private const string Owner = YouAreNotWorthyPlugin.ModGUID + ".PoV";
    private const string Hall = "Encounters.HallMaps.";
    private static Harmony? _harmony;
    private static Assembly? _installed;
    private static Func<string, object?>? _roomRow;
    private static FieldInfo? _worldKey;
    [ThreadStatic] private static int _stockDepth;
    private static string? _pendingStop;
    internal static bool Active => _installed != null && _pendingStop == null;

    // Only bind a loaded plugin. A cached DLL or a plugin which failed in Awake is insufficient.
    internal static void Refresh()
    {
        try
        {
            bool wasActive = Active;
            TryActivate(Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) && plugin.Instance
                ? plugin.Instance.GetType().Assembly : null);
            if (!wasActive && Active)
                YouAreNotWorthyPlugin.Log.LogInfo("PoV personal progression, world difficulty and shop checks enabled.");
        }
        catch (Exception ex)
        {
            YouAreNotWorthyPlugin.Log.LogWarning($"PoV integration disabled. Other YNW rules are unchanged. {ex}");
        }
    }

    internal static void TryActivate(Assembly? pov)
    {
        if (pov == null)
        {
            if (_harmony != null) Shutdown();
            return;
        }
        try
        {
            CheckDependencies(pov);
            if (_installed == pov)
            {
                if (!PatchesIntact())
                    throw new InvalidOperationException("PoV patch set changed after installation.");
                return;
            }
            Shutdown();
            Install(new Harmony(Owner), pov);
        }
        catch
        {
            Shutdown();
            throw;
        }
    }

    private static void CheckDependencies(Assembly pov)
    {
        void Check(Type type, string method, Type[] args, string patchType, string kind, string owner,
            string? patchName = null)
        {
            MethodInfo target = AccessTools.DeclaredMethod(type, method, args);
            var info = Harmony.GetPatchInfo(target);
            var list = kind == "Prefix" ? info?.Prefixes : kind == "Postfix" ? info?.Postfixes : info?.Transpilers;
            Assembly expected = owner == Guid ? pov : typeof(PoVCompatibility).Assembly;
            if (list == null || list.Count(p => p.owner == owner && p.PatchMethod.DeclaringType?.Assembly == expected
                    && p.PatchMethod.DeclaringType.FullName == patchType && p.PatchMethod.Name == (patchName ?? kind)) != 1)
                throw new InvalidOperationException($"Missing or duplicate {patchType}.{kind} on {type.Name}.{method}.");
        }

        Check(typeof(Character), "OnDeath", Type.EmptyTypes, "PassiveTree.ProgressAwards+BossDeath", "Prefix", Guid);
        Check(typeof(Character), "OnDeath", Type.EmptyTypes, typeof(DefeatKeyPatches).FullName,
            "Postfix", YouAreNotWorthyPlugin.ModGUID);
        Check(typeof(Character), "OnDeath", Type.EmptyTypes, typeof(Character_OnDeath_DefeatKey_Patch).FullName,
            "Transpiler", YouAreNotWorthyPlugin.ModGUID);
        Check(typeof(ZoneSystem), "GetGlobalKey", new[] { typeof(string) },
            typeof(ZoneSystem_GetGlobalKey_Patches).FullName, "Prefix", YouAreNotWorthyPlugin.ModGUID, "StringPrefix");
        Check(typeof(ZoneSystem), "RPC_SetGlobalKey", new[] { typeof(long), typeof(string) },
            typeof(ZoneSystem_RPC_SetGlobalKey_Patch).FullName, "Prefix", YouAreNotWorthyPlugin.ModGUID);
        Check(typeof(ZoneSystem), "RPC_SetGlobalKey", new[] { typeof(long), typeof(string) },
            "PassiveTree.WorldKeys+Divert", "Prefix", Guid);
        Check(typeof(ZoneSystem), "GetGlobalKey", new[] { typeof(string), typeof(string).MakeByRefType() },
            "PassiveTree.WorldKeys+ReadFallback", "Postfix", Guid);
        Check(typeof(ZoneSystem), "PrepareSave", Type.EmptyTypes, "PassiveTree.WorldKeys+Save", "Postfix", Guid);
    }

    // Separate Harmony owner: a failed contract must not unpatch core YNW or another mod.
    internal static void Install(Harmony harmony, Assembly pov)
    {
        if (_harmony != null)
            throw new InvalidOperationException("PoV compatibility is already installed.");
        _harmony = harmony;
        try
        {
            Type T(string name) => pov.GetType("PassiveTree." + name, true)!;
            MethodInfo Method(string type, string name, Type result, params Type[] args)
            {
                var method = AccessTools.DeclaredMethod(T(type), name, args);
                if (method == null || !method.IsStatic || method.ReturnType != result ||
                    !method.GetParameters().Select(p => p.ParameterType).SequenceEqual(args))
                    throw new MissingMethodException(type, name);
                return method;
            }

            Type row = T("Loot.LootCatalog+CurrencyDef");
            var lookup = Method(Hall + "HallMapDefs", "Row", row, typeof(string));
            _roomRow = (Func<string, object?>)lookup.CreateDelegate(typeof(Func<string, object>));
            _worldKey = AccessTools.DeclaredField(row, "WorldKey");
            if (_worldKey == null || _worldKey.IsStatic || _worldKey.FieldType != typeof(string))
                throw new MissingFieldException(row.FullName, "WorldKey");

            MethodInfo record = Method("Dungeons", "RecordBoss", typeof(void), typeof(Player), typeof(string));
            MethodInfo award = Method("ProgressAwards", "Apply", typeof(void), T("ProgressAwards+Source"),
                typeof(string), typeof(string), typeof(Vector3), typeof(long), typeof(long), typeof(int));
            var awardIL = PatchProcessor.GetCurrentInstructions(award);
            if (awardIL.Count(i => i.Calls(record)) != 1 || !References(awardIL, "ProgressAwards", "Eligible")
                || !References(awardIL, "Encounters.Halls.HallsVegvisir", "RevealKill")
                || References(awardIL, "Humanoid", "AddUniqueKey"))
                throw new InvalidOperationException("PoV boss award routing changed.");
            harmony.Patch(record, transpiler: Hook(nameof(SeparateAward)));

            void WorldRead(MethodInfo method) => harmony.Patch(method, transpiler: Hook(nameof(ReplaceRead)));
            WorldRead(Method("CreatureLevels", "NextBossBiome", typeof(Heightmap.Biome)));
            WorldRead(Method("EnemyDifficulty", "BossShare", typeof(float), T("EnemyDifficulty+Stage"),
                typeof(bool), typeof(float)));
            WorldRead(Method("BossStars", "KilledBefore", typeof(bool), typeof(Character)));
            WorldRead(Method(Hall + "HallMapBossRules", "DonorKilled", typeof(bool), typeof(Character)));
            WorldRead(Method("BlightMist", "NaturalCap", typeof(int), typeof(Vector3)));
            WorldRead(Method("Encounters.Mirror.MirrorDwellers", "Of", typeof(string[]), typeof(Heightmap.Biome)));

            Type room = T(Hall + "RoomDef");
            var rooms = Method(Hall + "HallMapShop", "Offerable", typeof(List<>).MakeGenericType(room), typeof(int));
            var sigrid = Method("Encounters.Sigrid", "RollStock", typeof(void), typeof(ZDO), typeof(Vector3),
                typeof(int), typeof(string), typeof(System.Random));
            var obtainable = Method(Hall + "HallMapDefs", "Obtainable", typeof(bool), room);
            var currency = Method("Loot.LootDrops", "CurrencyHere", typeof(bool), T("Loot.LootDrops+Context"), row);
            RequireStockCall(rooms, obtainable);
            RequireStockCall(sigrid, Method("Loot.LootDrops", "CurrencyFor", T("Loot.LootDrops+Reward"),
                T("Loot.LootDrops+Context"), typeof(System.Random)));

            // Install the purchase guards before broadening either merchant's stock.
            PoVShops.Install(harmony, pov);
            PoVShopDisplay.Install(harmony, pov);
            WorldRead(obtainable);
            WorldRead(currency);
            foreach (MethodInfo method in new[] { rooms, sigrid })
                harmony.Patch(method, prefix: Hook(nameof(BeginStock)), finalizer: Hook(nameof(EndStock)));
            CapturePatches(harmony);
            _installed = pov;
        }
        catch
        {
            Shutdown();
            throw;
        }
    }

    private static HarmonyMethod Hook(string name) => new(typeof(PoVCompatibility), name);

    private static bool References(IEnumerable<CodeInstruction> body, string type, string name) =>
        body.Any(i => i.operand is MemberInfo m && m.Name == name &&
            (m.DeclaringType?.FullName == "PassiveTree." + type || m.DeclaringType?.FullName == type));

    // Inspect the actual predicate/local function reached by the stock builder, not its compiler-generated name.
    private static void RequireStockCall(MethodInfo builder, MethodInfo expected)
    {
        var body = PatchProcessor.GetCurrentInstructions(builder);
        if (body.Any(i => i.Calls(expected)))
            return;
        foreach (var method in body.Select(i => i.operand).OfType<MethodInfo>().Distinct())
            if (method.DeclaringType?.DeclaringType == builder.DeclaringType &&
                PatchProcessor.GetCurrentInstructions(method).Any(i => i.Calls(expected)))
                return;
        throw new InvalidOperationException($"PoV {builder.Name} no longer uses {expected.Name}.");
    }

    internal static IEnumerable<CodeInstruction> SeparateAward(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = instructions.ToList();
        var add = AccessTools.DeclaredMethod(typeof(Humanoid), nameof(Humanoid.AddUniqueKey), new[] { typeof(string) });
        var remember = AccessTools.DeclaredMethod(original.DeclaringType, "Remember", new[] { typeof(Player), typeof(string) });
        int at = code.FindIndex(i => i.Calls(add));
        if (at < 3 || at + 3 >= code.Count || code.Count(i => i.Calls(add)) != 1 ||
            !code[at - 3].IsLdarg(0) || !code[at - 2].IsLdloc() ||
            !References(new[] { code[at - 1] }, "BossPhases", "FinalKey") ||
            !code[at + 1].IsLdarg(0) || !code[at + 2].IsLdloc() || !code[at + 3].Calls(remember) ||
            !References(code, "Dungeons", "get_BossKeys"))
            throw new InvalidOperationException("Unknown PoV boss key grant.");
        code[at].opcode = OpCodes.Call;
        code[at].operand = AccessTools.Method(typeof(PoVCompatibility), nameof(GrantIfShared));
        return code;
    }

    private static void GrantIfShared(Humanoid player, string key)
    {
        // Leave Remember, RevealKill and AfterChange in PoV. YNW handles native personal keys on death.
        if (!AtBoundary() || !ProgressionIndex.TryRegisterPersonalKey(key, out _))
            player.AddUniqueKey(key);
    }

    internal static IEnumerable<CodeInstruction> ReplaceRead(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = instructions.ToList();
        var get = AccessTools.DeclaredMethod(typeof(ZoneSystem), nameof(ZoneSystem.GetGlobalKey), new[] { typeof(string) });
        var read = code.Single(i => i.Calls(get));
        bool stock = original.Name is "CurrencyHere" or "Obtainable";
        bool valid = original.Name switch
        {
            "NextBossBiome" => References(code, "CreatureLevels", "Bosses"),
            "BossShare" => References(code, "EnemyDifficulty", "bossOf") && References(code, "EnemyDifficulty", "get_BossStep"),
            "DonorKilled" or "KilledBefore" => References(code, "BossPhases", "FinalKey")
                && References(code, "Character", "m_defeatSetGlobalKey"),
            "NaturalCap" or "Of" => References(code, "SpawnSystem+SpawnData", "m_requiredGlobalKey"),
            "CurrencyHere" or "Obtainable" => code.Any(i => i.LoadsField(_worldKey)),
            _ => false
        };
        if (!valid)
            throw new InvalidOperationException($"PoV key source changed in {original}.");
        read.opcode = OpCodes.Call;
        read.operand = stock ? AccessTools.Method(typeof(PoVCompatibility), nameof(StockKey))
            : AccessTools.Method(typeof(PoVWorld), nameof(PoVWorld.Has));
        return code;
    }

    // The same two loot helpers also serve tooltips, rune rerolls and personal drops.
    // Limit the replacement to synchronous execution of the two stock builders.
    private static void BeginStock(out int __state)
    {
        __state = _stockDepth;
        if (AtBoundary()) _stockDepth++;
    }

    private static void EndStock(int __state) => _stockDepth = __state;

    private static bool StockKey(ZoneSystem zone, string key) =>
        _stockDepth > 0 ? PoVWorld.Has(zone, key) : zone.GetGlobalKey(key);

    private static string? Requirement(ItemDrop.ItemData item)
    {
        // A failed unpack is not an unrestricted product. The empty key is reserved
        // for an identified item that has no boss requirement.
        if (!item.m_dropPrefab) return null;
        string id = item.m_dropPrefab.name;
        if (!id.StartsWith("PT_HallRoom_BossRoom_", StringComparison.Ordinal))
            return "";
        object? row = _roomRow?.Invoke(id);
        return row == null ? null : (string?)_worldKey?.GetValue(row);
    }

    internal static bool CanBuyLocal(ItemDrop.ItemData item)
    {
        string? key = Requirement(item);
        return key == "" || (key != null && Active &&
            YouAreNotWorthyApi.QueryLocal(key) == KeyQueryResult.PersonalPresent);
    }

    internal static bool CanBuy(long sender, long playerId, ItemDrop.ItemData item)
    {
        string? key = Requirement(item);
        if (key == "") return true;
        if (key == null || !AtBoundary() || !ZNet.instance || !ZNet.instance.IsServer() || playerId == 0)
            return false;
        if (sender == ZNet.GetUID())
            return Player.m_localPlayer && Player.m_localPlayer.GetPlayerID() == playerId &&
                   YouAreNotWorthyApi.QueryLocal(key) == KeyQueryResult.PersonalPresent;
        ZNetPeer? peer = ZNet.instance.GetPeer(sender);
        return PlayerKeys.TryGetAuthenticatedPeerCharacter(peer, out var character) &&
               character.GetLong(ZDOVars.s_playerID, 0L) == playerId &&
               YouAreNotWorthyApi.QueryPeer(peer, key) == KeyQueryResult.PersonalPresent;
    }

    private static readonly Dictionary<MethodBase, MethodInfo[]> Hooks = new();

    private static MethodInfo[] Owned(MethodBase method, string owner)
    {
        var info = Harmony.GetPatchInfo(method);
        if (info == null) return Array.Empty<MethodInfo>();
        return info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
            .Where(p => p.owner == owner).Select(p => p.PatchMethod).ToArray();
    }

    private static void CapturePatches(Harmony harmony)
    {
        foreach (var method in harmony.GetPatchedMethods())
            Hooks.Add(method, Owned(method, harmony.Id));
        // 1 award, 6 world reads, 2 purchase guards, 5 UI hooks, 2 scoped reads, 2 scope pairs.
        if (Hooks.Count != 18 || Hooks.Values.Sum(h => h.Length) != 20)
            throw new InvalidOperationException("Incomplete PoV installation.");
    }

    internal static bool PatchesIntact() => _harmony != null && Hooks.Count != 0 &&
        Hooks.All(h => h.Value.SequenceEqual(Owned(h.Key, _harmony.Id)));

    // Never unpatch the stack that is executing the hook.
    internal static bool AtBoundary()
    {
        if (!Active) return false;
        try
        {
            CheckDependencies(_installed!);
            if (PatchesIntact()) return true;
            _pendingStop = "PoV patch set changed.";
        }
        catch (Exception ex)
        {
            _pendingStop = ex.Message;
        }
        return false;
    }

    internal static void FinishPendingStop()
    {
        if (_pendingStop == null) return;
        YouAreNotWorthyPlugin.Log.LogWarning($"Removing YNW's PoV integration. {_pendingStop}");
        Shutdown();
    }

    internal static void Shutdown()
    {
        bool releaseTracker = _installed != null && !BossDamageCredit.Enabled;
        _installed = null;
        _pendingStop = null;
        _stockDepth = 0;
        if (releaseTracker)
            BossDamageCredit.ResetWorld();
        _harmony?.UnpatchSelf();
        _harmony = null;
        _roomRow = null;
        _worldKey = null;
        Hooks.Clear();
    }
}
