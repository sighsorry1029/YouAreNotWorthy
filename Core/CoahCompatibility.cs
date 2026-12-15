using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;

namespace YouAreNotWorthy;

internal static class CoahCompatibility
{
    internal const string Guid = "p0kahontazz.coah";
    private const string Owner = YouAreNotWorthyPlugin.ModGUID + ".COAH";
    private const string Astronikus = "defeated_coah_astronikus";
    private static readonly List<MethodInfo> Targets = new();
    private static Harmony? _harmony;
    private static Assembly? _installed;
    private static string? _pendingStop;
    internal static bool Active => _installed != null && _pendingStop == null;

    internal static void Refresh()
    {
        try
        {
            bool wasActive = Active;
            TryActivate(Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) && plugin.Instance
                ? plugin.Instance.GetType().Assembly : null);
            if (!wasActive && Active)
                YouAreNotWorthyPlugin.Log.LogInfo("COAH arena and treasure boss requirements use world progress.");
        }
        catch (Exception ex)
        {
            YouAreNotWorthyPlugin.Log.LogWarning($"COAH boss integration disabled. {ex}");
        }
    }

    internal static void TryActivate(Assembly? coah)
    {
        if (coah == null)
        {
            if (_harmony != null) Shutdown();
            return;
        }
        try
        {
            if (_installed != coah)
            {
                Shutdown();
                WorldBossKeys.CheckCorePatches();
                Install(coah);
            }
            CheckHooks();
            _installed = coah;
        }
        catch
        {
            Shutdown();
            throw;
        }
    }

    private static void Install(Assembly coah)
    {
        Type arena = coah.GetType("ChildrenOfTheAncientHeart.CoahArena", true)!;
        Type clock = coah.GetType("ChildrenOfTheAncientHeart.CoahKeyClock", true)!;
        MethodInfo Method(Type type, string name, Type result, params Type[] args)
        {
            var method = AccessTools.DeclaredMethod(type, name, args);
            if (method == null || !method.IsStatic || method.ReturnType != result ||
                !method.GetParameters().Select(p => p.ParameterType).SequenceEqual(args))
                throw new MissingMethodException(type.FullName, name);
            return method;
        }

        var defeated = Method(arena, "get_Defeated", typeof(bool));
        var open = Method(clock, "Open", typeof(bool), typeof(int));
        var renew = Method(arena, "Renew", typeof(string));
        var command = Method(arena, "Command", typeof(void), typeof(Terminal.ConsoleEventArgs));
        var server = Method(arena, "ServerTick", typeof(void));
        var gate = Method(clock, "Gate", typeof(string), typeof(int));
        var land = Method(clock, "Land", typeof(string), typeof(string), typeof(Heightmap.Biome));
        var cargo = Method(clock, "Cargo", typeof(string));
        var settings = PatchProcessor.GetCurrentInstructions(gate);
        bool ReadsSetting(string name) => settings.Any(i => i.opcode == OpCodes.Ldsfld &&
            i.operand is FieldInfo field && field.DeclaringType == clock && field.Name == name &&
            field.FieldType == typeof(ConfigEntry<string>));
        int Calls(MethodInfo caller, MethodInfo target) =>
            PatchProcessor.GetCurrentInstructions(caller).Count(i => i.Calls(target));
        if (Calls(server, defeated) != 2 || Calls(command, defeated) != 1 ||
            Calls(land, open) != 1 || Calls(cargo, open) != 1 || Calls(open, gate) != 1 ||
            !ReadsSetting("firstKeyBoss") || !ReadsSetting("nextKeyBoss"))
            throw new InvalidOperationException("COAH arena or treasure progression routing changed.");

        _harmony = new Harmony(Owner);
        foreach (var target in new[] { defeated, open, renew, command })
        {
            _harmony.Patch(target, transpiler: new HarmonyMethod(typeof(CoahCompatibility), nameof(ReplaceKeyCall)));
            Targets.Add(target);
        }
    }

    // Retain COAH's Gate(found), empty-setting rule, server/admin checks and
    // summon scheduling. Cwanytyp contracts use a separate, personal query.
    private static IEnumerable<CodeInstruction> ReplaceKeyCall(IEnumerable<CodeInstruction> instructions,
        MethodBase original)
    {
        var code = instructions.ToList();
        bool reset = original.Name is "Renew" or "Command";
        var method = AccessTools.DeclaredMethod(typeof(ZoneSystem),
            reset ? nameof(ZoneSystem.RemoveGlobalKey) : nameof(ZoneSystem.GetGlobalKey), new[] { typeof(string) });
        int at = code.FindIndex(i => i.Calls(method));
        if (at < 1 || code.Count(i => i.Calls(method)) != 1 ||
            (original.Name == "Open" ? !code[at - 1].IsLdloc()
                : code[at - 1].opcode != OpCodes.Ldstr || !Equals(code[at - 1].operand, Astronikus)))
            throw new InvalidOperationException($"Unexpected COAH boss key call in {original}.");
        code[at].opcode = OpCodes.Call;
        code[at].operand = AccessTools.Method(typeof(CoahCompatibility),
            reset ? nameof(ResetArena) : nameof(ReadWorldKey));
        return code;
    }

    private static bool ReadWorldKey(ZoneSystem zone, string key) =>
        WorldBossKeys.IsDefeat(key) && AtBoundary()
            ? WorldBossKeys.Has(zone, key.ToLowerInvariant())
            : zone.GetGlobalKey(key);

    private static void ResetArena(ZoneSystem zone, string key)
    {
        // Only COAH's explicit reset sites may clear our record. An ordinary
        // client RemoveGlobalKey request for the vanilla name must never do so.
        zone.RemoveGlobalKey(key);
        if (!ZNet.instance || !ZNet.instance.IsServer() || key != Astronikus || !AtBoundary())
            return;
        BossDamageCredit.CancelPendingWorldDefeat(key);
        string marker = WorldBossKeys.Marker(key);
        if (zone.GetGlobalKey(marker, out _))
            zone.RemoveGlobalKey(marker);
    }

    private static void CheckHooks()
    {
        WorldBossKeys.CheckCorePatches();
        foreach (MethodInfo target in Targets)
        {
            var hooks = Harmony.GetPatchInfo(target)?.Transpilers;
            if (hooks == null || hooks.Count(p => p.owner == Owner &&
                    p.PatchMethod.DeclaringType == typeof(CoahCompatibility) &&
                    p.PatchMethod.Name == nameof(ReplaceKeyCall)) != 1)
                throw new InvalidOperationException($"Missing or duplicate COAH patch on {target}.");
        }
    }

    internal static bool AtBoundary()
    {
        if (!Active) return false;
        try
        {
            CheckHooks();
            return true;
        }
        catch (Exception ex)
        {
            _pendingStop = ex.Message;
            return false;
        }
    }

    // Unpatch after returning from the current COAH call.
    internal static void FinishPendingStop()
    {
        if (_pendingStop == null) return;
        YouAreNotWorthyPlugin.Log.LogWarning($"Removing YNW's COAH boss integration. {_pendingStop}");
        Shutdown();
    }

    internal static void Shutdown()
    {
        bool wasInstalled = _installed != null;
        _installed = null;
        _pendingStop = null;
        if (wasInstalled && !BossDamageCredit.TrackDeaths)
            BossDamageCredit.ResetWorld();
        _harmony?.UnpatchSelf();
        _harmony = null;
        Targets.Clear();
    }
}
