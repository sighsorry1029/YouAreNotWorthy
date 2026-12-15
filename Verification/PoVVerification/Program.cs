using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Utils;

internal static class Program
{
    private static string[] dependencies;

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 5 && args.Length != 6)
                throw new ArgumentException("Expected case, Managed directory, BepInEx directory, YNW DLL, PoV DLL and optional COAH DLL.");
            string managed = Path.GetFullPath(args[1]);
            if (Type.GetType("Mono.Runtime") == null)
                return ValheimMono.Run(managed, args);
            string bep = Path.GetFullPath(args[2]);
            dependencies = new[] { managed, Path.Combine(bep, "core"), Path.Combine(bep, "plugins", "ValheimModding-Jotunn") };
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            foreach (string file in new[] { "assembly_valheim.dll", "assembly_utils.dll", "assembly_guiutils.dll" })
            {
                string path = Path.Combine(managed, file);
                Check(Assembly.LoadFrom(path).Location.Equals(path, StringComparison.OrdinalIgnoreCase), file);
            }
            Run(args[0], Path.GetFullPath(args[3]), Path.GetFullPath(args[4]), args.Length == 6 ? Path.GetFullPath(args[5]) : null);
            Console.WriteLine("[PASS] " + args[0]);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("[FAIL] " + e);
            return 1;
        }
    }

    private static Assembly Resolve(object sender, ResolveEventArgs e)
    {
        string file = new AssemblyName(e.Name).Name + ".dll";
        foreach (string dir in dependencies)
        {
            string path = Path.Combine(dir, file);
            if (File.Exists(path)) return Assembly.LoadFrom(path);
        }
        return null;
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string scenario, string pluginPath, string povPath, string coahPath)
    {
        Check(typeof(Harmony).Assembly.Location.Equals(Path.Combine(dependencies[1], "0Harmony.dll"),
            StringComparison.OrdinalIgnoreCase), "Unexpected Harmony DLL.");
        Assembly pov = scenario == "pov-first" ? Assembly.LoadFrom(povPath) : null;
        Assembly coah = scenario == "coah-first" ? Assembly.LoadFrom(coahPath) : null;
        var plugin = Assembly.LoadFrom(pluginPath);
        var compat = plugin.GetType("YouAreNotWorthy.PoVCompatibility", true);
        var credit = plugin.GetType("YouAreNotWorthy.BossDamageCredit", true);
        // HarmonyX normally hooks the native stack and redirects original methods.
        // Keep its patch registry, sorting, transpilation and wrapper generation only.
        typeof(Harmony).Assembly.GetType("HarmonyLib.Internal.RuntimeFixes.StackTraceFixes", true)
            .GetField("_applied", BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, true);
        PatchManager.ResolvePatcher += (_, e) => e.MethodPatcher = new EmitOnly(e.Original);

        var own = new Harmony("sighsorry.YouAreNotWorthy.PoV");
        var ynw = new Harmony("sighsorry.YouAreNotWorthy");
        var other = new Harmony("treextr.pathofvalheiman");
        void PatchYNW()
        {
            foreach (string name in new[] { "Character_OnDeath_DefeatKey_Patch", "DefeatKeyPatches",
                "ZoneSystem_GetGlobalKey_Patches", "ZoneSystem_RPC_SetGlobalKey_Patch", "ZoneSystem_RemoveBossMarker" })
                ynw.PatchAll(plugin.GetType("YouAreNotWorthy." + name, true));
        }

        var arena = plugin.GetType("YouAreNotWorthy.CoahCompatibility", true);
        if (scenario == "coah-first")
            Reject(() => Call(arena, "TryActivate", coah), "YouAreNotWorthy.DefeatKeyPatches");
        if (scenario != "pov-first") PatchYNW();
        if (scenario == "ynw-only")
        {
            Call(compat, "TryActivate", new object[] { null });
            Call(arena, "TryActivate", new object[] { null });
            Check(!(bool)Call(arena, "get_Active"), "Activated without COAH.");
            Check(!own.GetPatchedMethods().Any() && !(bool)Call(compat, "get_Active"), "Activated without PoV.");
            VerifyKeys(plugin);
            return;
        }

        if (coahPath != null)
        {
            coah ??= LoadCoah(scenario, coahPath);
            if (scenario != "coah-pov")
            {
                VerifyCoah(scenario, coah, arena, credit);
                return;
            }
            pov = Assembly.LoadFrom(povPath);
        }
        pov ??= LoadPoV(scenario, povPath);
        foreach (string name in new[] { "ProgressAwards+BossDeath", "WorldKeys+Divert", "WorldKeys+ReadFallback", "WorldKeys+Save" })
            other.PatchAll(pov.GetType("PassiveTree." + name, true));
        if (scenario == "pov-first")
        {
            Reject(() => Call(compat, "CheckDependencies", pov), "YouAreNotWorthy.DefeatKeyPatches");
            PatchYNW();
        }

        Call(compat, "CheckDependencies", pov);
        string[] before = PatchSet();
        if (scenario == "changed-award" || scenario == "changed-purchase")
        {
            Reject(() => Call(compat, "Install", own, pov),
                scenario == "changed-award" ? "boss key grant" : "shop item check");
            Check(!own.GetPatchedMethods().Any() && !(bool)Call(compat, "get_Active")
                && PatchSet().SequenceEqual(before), "Failed installation changed the existing patches.");
            return;
        }

        Call(compat, "TryActivate", pov);
        Call(compat, "TryActivate", pov);
        Check((bool)Call(compat, "get_Active") && (bool)Call(compat, "PatchesIntact"), "Incomplete activation.");
        VerifyHooks(own);
        VerifyScope(compat, plugin);
        if (scenario == "coah-pov")
        {
            Call(arena, "TryActivate", coah);
            Call(compat, "Shutdown");
            Check((bool)Call(arena, "AtBoundary"), "PoV shutdown broke COAH.");
            Call(compat, "TryActivate", pov);
            Call(arena, "Shutdown");
            Check((bool)Call(compat, "AtBoundary"), "COAH shutdown broke PoV.");
        }
        if (scenario == "partial")
        {
            MethodBase target = own.GetPatchedMethods().Single(m => m.Name == "Serve");
            own.Unpatch(target, HarmonyPatchType.Transpiler, own.Id);
            Check(!(bool)Call(compat, "PatchesIntact"), "Lost shop check was not detected.");
            Check(!(bool)Call(compat, "AtBoundary") && !(bool)Call(compat, "get_Active"),
                "A partial integration remained active at the next stock or purchase check.");
        }
        VerifyIntegrationShutdown(compat, credit);
        Call(compat, "Shutdown");
        Check(!own.GetPatchedMethods().Any() && !(bool)Call(compat, "get_Active") &&
            before.SequenceEqual(PatchSet()), "Shutdown left patches behind or removed someone else's patches.");
        if (scenario == "partial")
        {
            MethodBase save = other.GetPatchedMethods().Single(m => m.Name == "PrepareSave");
            other.Unpatch(save, HarmonyPatchType.Postfix, other.Id);
            Reject(() => Call(compat, "TryActivate", pov), "WorldKeys+Save");
            Check(!own.GetPatchedMethods().Any(), "Partial PoV registration left the integration active.");
        }
    }

    private static object Call(Type type, string name, params object[] args) =>
        type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Invoke(null, args);

    private static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (TargetInvocationException e) when (e.GetBaseException() is InvalidOperationException error
            && error.Message.Contains(reason))
        {
            Console.WriteLine("[REJECTED] " + error.Message);
            return;
        }
        throw new Exception("Expected rejection for " + reason);
    }

    private static IEnumerable<Patch> Patches(MethodBase method)
    {
        var p = Harmony.GetPatchInfo(method);
        return p.Prefixes.Concat(p.Postfixes).Concat(p.Transpilers).Concat(p.Finalizers);
    }

    private static string[] PatchSet() => Harmony.GetAllPatchedMethods().SelectMany(method => Patches(method)
        .Select(p => $"{method.DeclaringType}.{method}.{p.owner}.{p.PatchMethod.DeclaringType}.{p.PatchMethod}"))
        .OrderBy(s => s, StringComparer.Ordinal).ToArray();

    private static void VerifyHooks(Harmony own)
    {
        MethodBase[] targets = own.GetPatchedMethods().ToArray();
        Check(targets.Length == 18 && targets.SelectMany(m => Patches(m)).Count(p => p.owner == own.Id) == 20,
            "Unexpected integration patch count.");
        foreach (MethodBase target in targets)
        {
            var info = Harmony.GetPatchInfo(target);
            if (!info.Transpilers.Any(p => p.owner == own.Id))
            {
                bool scope = target.Name == "RollStock" || target.Name == "Offerable";
                bool correct = scope
                    ? info.Prefixes.Any(p => p.owner == own.Id && p.PatchMethod.Name == "BeginStock")
                      && info.Finalizers.Any(p => p.owner == own.Id && p.PatchMethod.Name == "EndStock")
                    : target.Name == "Rows"
                        ? info.Postfixes.Any(p => p.owner == own.Id && p.PatchMethod.Name == "LockRows")
                        : target.Name == "Buy" && info.Prefixes.Any(p => p.owner == own.Id &&
                            p.PatchMethod.Name == (target.DeclaringType.Name == "Sigrid" ? "BuySigrid" : "BuyRoom"));
                Check(correct, "Unexpected shop patch on " + target);
                continue;
            }
            var il = PatchProcessor.GetCurrentInstructions(target);
            int Calls(string name) => il.Count(i => i.operand is MethodInfo m && m.Name == name);
            bool valid = target.Name switch
            {
                "RecordBoss" => Calls("GrantIfShared") == 1 && Calls("Remember") == 1 && Calls("AddUniqueKey") == 0,
                "OnAsk" or "Serve" => Calls("Available") == 1,
                "Draw" => Calls("PriceText") == 1,
                "CurrencyHere" or "Obtainable" => Calls("StockKey") == 1 && Calls("GetGlobalKey") == 0,
                _ => il.Count(i => i.operand is MethodInfo m && m.DeclaringType?.Name == "PoVCompatibility" &&
                    m.Name == "ReadWorldKey") == 1 && Calls("GetGlobalKey") == 0
            };
            Check(valid, "Unexpected transpilation in " + target);
        }
        Console.WriteLine("[OK] 18 targets, 20 patches, transformed calls verified");
    }

    private static Assembly LoadCoah(string scenario, string path)
    {
        if (scenario != "coah-rebuild" && scenario != "coah-changed" && scenario != "coah-gate") return Assembly.LoadFrom(path);
        using var module = ModuleDefinition.ReadModule(path);
        // The isolated verifier only inspects methods. Skip the embedded Unity assets.
        module.Resources.Clear();
        if (scenario == "coah-rebuild")
        {
            module.Assembly.Name.Version = new Version(42, 0, 0, 0);
            module.Mvid = Guid.NewGuid();
        }
        else if (scenario == "coah-gate")
        {
            var clock = module.GetType("ChildrenOfTheAncientHeart.CoahKeyClock");
            var gate = clock.Methods.Single(m => m.Name == "Gate");
            gate.Body.Instructions.Single(i => i.Operand is FieldReference f && f.Name == "nextKeyBoss").Operand =
                clock.Fields.Single(f => f.Name == "firstKeyBoss");
        }
        else
        {
            var renew = module.GetType("ChildrenOfTheAncientHeart.CoahArena").Methods.Single(m => m.Name == "Renew");
            renew.Body.Instructions.Single(i => Equals(i.Operand, "defeated_coah_astronikus")).Operand = "different_key";
        }
        using var output = new MemoryStream();
        module.Write(output);
        return Assembly.Load(output.ToArray());
    }

    private static void VerifyIntegrationShutdown(Type compat, Type credit)
    {
        // The encounter belongs to the world even when the last optional integration stops.
        var fights = (System.Collections.IDictionary)AccessTools.DeclaredField(credit, "Fights").GetValue(null);
        var id = Activator.CreateInstance(Assembly.Load("assembly_valheim").GetType("ZDOID", true), 100L, 1u);
        var fight = Activator.CreateInstance(credit.GetNestedType("Fight", BindingFlags.NonPublic),
            BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { "defeated_dragon", "Dragon" }, null);
        fights.Add(id, fight);
        Call(compat, "Shutdown");
        Check(ReferenceEquals(fights[id], fight), "Integration shutdown discarded an active boss encounter.");
        Call(credit, "ResetWorld");
        Check(fights.Count == 0, "World reset retained boss encounters.");
    }

    private static void VerifyCoah(string scenario, Assembly coah, Type compat, Type credit)
    {
        string[] before = PatchSet();
        var own = new Harmony("sighsorry.YouAreNotWorthy.COAH");
        if (scenario == "coah-gate")
        {
            Reject(() => Call(compat, "TryActivate", coah), "COAH arena or treasure progression routing changed");
        }
        else if (scenario == "coah-changed")
        {
            Reject(() => Call(compat, "TryActivate", coah), "Unexpected COAH boss key call");
        }
        else
        {
            Call(compat, "TryActivate", coah);
            Call(compat, "TryActivate", coah);
            Check((bool)Call(compat, "AtBoundary"), "COAH world tracking did not activate.");
            var targets = own.GetPatchedMethods().ToArray();
            Check(targets.Length == 4, "Wrong number of COAH targets.");
            foreach (string name in new[] { "get_Defeated", "Open", "Renew", "Command" })
            {
                var il = PatchProcessor.GetCurrentInstructions(targets.Single(t => t.Name == name));
                string replacement = name == "Renew" || name == "Command" ? "ResetArena" : "ReadWorldKey";
                Check(il.Count(i => i.operand is MethodInfo m && m.DeclaringType == compat && m.Name == replacement) == 1
                    && !il.Any(i => i.operand is MethodInfo m && (m.Name == "GetGlobalKey" || m.Name == "RemoveGlobalKey")),
                    "Unexpected COAH transpilation in " + name);
            }
            var contract = coah.GetType("ChildrenOfTheAncientHeart.CwanyContracts", true);
            Check(PatchProcessor.GetCurrentInstructions(AccessTools.DeclaredMethod(contract, "Defeated"))
                .Any(i => i.operand is MethodInfo m && m.Name == "GetGlobalKey"), "Personal contract query lost.");
            Type zone = Assembly.Load("assembly_valheim").GetType("ZoneSystem", true);
            object instance = FormatterServices.GetUninitializedObject(zone);
            var keys = new Dictionary<string, string>();
            AccessTools.DeclaredField(zone, "m_globalKeysValues").SetValue(instance, keys);
            bool Read(string key) => (bool)Call(compat, "ReadWorldKey", instance, key);
            const string boss = "defeated_coah_astronikus";
            Check(!Read(boss), "New arena already defeated.");
            keys[boss] = "";
            Check(Read(boss), "Existing world defeat missing.");
            keys.Clear();
            keys["ynw_pov_" + boss] = "";
            keys["ynw_pov_custom"] = "";
            Check(Read(boss.ToUpperInvariant()) && !Read("custom"), "Wrong scope for a COAH key.");
            if (scenario == "coah-partial")
            {
                own.Unpatch(targets.Single(m => m.Name == "Renew"), HarmonyPatchType.Transpiler, own.Id);
                Check(!Read(boss) && !(bool)Call(compat, "get_Active"), "Partial COAH integration stayed active.");
            }
            VerifyIntegrationShutdown(compat, credit);
        }
        Check(!(bool)Call(compat, "get_Active") &&
            before.SequenceEqual(PatchSet()), "Failed to restore pre-COAH state.");
    }

    private static void VerifyKeys(Assembly plugin)
    {
        Type world = plugin.GetType("YouAreNotWorthy.WorldBossKeys", true);
        Type index = plugin.GetType("YouAreNotWorthy.ProgressionIndex", true);
        var shared = AccessTools.DeclaredMethod(index, "IsReservedWorldKey", new[] { typeof(string) });
        bool Shared(string key) => (bool)shared.Invoke(null, new object[] { key });
        Check(Shared("pov_mirror_first_totem") && !Shared("pov_mirror_first_totem2"), "Mirror exception too broad.");
        foreach (string key in new[] { "defeated_gdking", "defeated_fader", "defeated_coah_astronikus" })
        {
            string marker = (string)Call(world, "Marker", key.ToUpperInvariant());
            Check(marker == "ynw_pov_" + key && (bool)Call(world, "IsMarker", marker)
                && Shared(marker) && !Shared(key), "Wrong shared or personal key " + key);
        }
        Type fight = plugin.GetType("YouAreNotWorthy.BossDamageCredit+Fight", true);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (string key in new[] { "defeated_fader", "custom_reward" })
        {
            var example = Activator.CreateInstance(fight, flags, null, new object[] { "defeated_fader", "Fader" }, null);
            string Confirmed() => (string)fight.GetProperty("ConfirmedBossKey", flags).GetValue(example);
            fight.GetMethod("StartReward", flags).Invoke(example, new object[] { key, 1L, 1d, 1d });
            Check(Confirmed() == null, "Unconfirmed death credited.");
            fight.GetMethod("Confirm", flags).Invoke(example, new object[] { null });
            Check(Confirmed() == (key == "defeated_fader" ? key : null), "Wrong key credited after confirmation.");
        }
        const string boss = "defeated_coah_astronikus";
        foreach (string reset in new[] { boss, "defeated_fader" })
        {
            var pending = Activator.CreateInstance(fight, flags, null, new object[] { boss, "COAH_Astronikus" }, null);
            fight.GetMethod("StartReward", flags).Invoke(pending, new object[] { boss, 1L, 1d, 1d });
            fight.GetMethod("CancelWorldDefeat", flags).Invoke(pending, new object[] { reset });
            fight.GetMethod("Confirm", flags).Invoke(pending, new object[] { null });
            Check((string)fight.GetProperty("ConfirmedBossKey", flags).GetValue(pending) == (reset == boss ? null : boss)
                && (bool)fight.GetMethod("HasReward", flags).Invoke(pending, new object[] { boss }),
                "Reset incorrectly affected delayed world credit or personal reward tracking.");
        }
    }

    private static void VerifyScope(Type compat, Assembly plugin)
    {
        Type zone = Assembly.Load("assembly_valheim").GetType("ZoneSystem", true);
        object instance = FormatterServices.GetUninitializedObject(zone);
        var keys = new Dictionary<string, string> { ["ynw_pov_defeated_fader"] = "" };
        AccessTools.DeclaredField(zone, "m_globalKeysValues").SetValue(instance, keys);
        bool Read() => (bool)Call(compat, "StockKey", instance, "defeated_fader");
        Check(!Read(), "Personal query saw the marker.");
        // BeginStock checks a live session and can call the plugin logger. Supply
        // a nested depth here while testing the unmodified StockKey and EndStock.
        AccessTools.DeclaredField(compat, "_stockDepth").SetValue(null, 2);
        Check(Read(), "Shared stock missed the marker.");
        Call(compat, "EndStock", 1);
        Check(Read(), "Nested stock lost the outer scope.");
        Call(compat, "EndStock", 0);
        Check(!Read(), "Stock scope leaked.");
        keys.Clear();
        var world = plugin.GetType("YouAreNotWorthy.WorldBossKeys", true);
        Check(!(bool)Call(world, "Has", instance, "defeated_fader"), "Blank world treated as complete.");
        keys["defeated_fader"] = "";
        Check((bool)Call(world, "Has", instance, "defeated_fader"), "Existing world progress lost.");
    }

    private static Assembly LoadPoV(string scenario, string path)
    {
        if (scenario == "ynw-first" || scenario == "partial") return Assembly.LoadFrom(path);
        using var module = ModuleDefinition.ReadModule(path);
        Guid original = module.Mvid;
        if (scenario == "rebuild")
        {
            module.Assembly.Name.Version = new Version(42, 0, 0, 0);
            module.Mvid = Guid.NewGuid();
            var args = module.GetType("PassiveTree.Plugin").CustomAttributes
                .Single(a => a.AttributeType.Name == "BepInPlugin").ConstructorArguments;
            args[2] = new CustomAttributeArgument(args[2].Type, "42.0.0");
        }
        else if (scenario == "changed-award")
        {
            var body = module.GetType("PassiveTree.Dungeons").Methods.Single(m => m.Name == "RecordBoss").Body;
            var add = body.Instructions.Single(i => i.Operand is MethodReference r && r.Name == "AddUniqueKey");
            Check(add.Previous.Operand is MethodReference name && name.Name == "FinalKey", "Unknown boss award input.");
            add.Previous.OpCode = OpCodes.Nop;
            add.Previous.Operand = null;
        }
        else if (scenario == "changed-purchase")
        {
            var method = module.GetType("PassiveTree.Encounters.Sigrid").Methods.Single(m => m.Name == "Serve");
            var read = method.Body.Instructions.Single(i => i.Operand is MethodReference r && r.Name == "ReadStock");
            var accept = read.Next.Next.Next.Next;
            Check(accept.OpCode == OpCodes.Brtrue_S, "Unknown Sigrid acceptance branch.");
            accept.OpCode = OpCodes.Brfalse_S;
        }
        else throw new ArgumentException("Unknown scenario " + scenario);
        using var output = new MemoryStream();
        module.Write(output);
        Assembly loaded = Assembly.Load(output.ToArray());
        if (scenario == "rebuild")
            Check(loaded.GetName().Version.Major == 42 && loaded.ManifestModule.ModuleVersionId != original,
                "Did not load the changed build.");
        return loaded;
    }

    private sealed class EmitOnly : ManagedMethodPatcher
    {
        public EmitOnly(MethodBase original) : base(original) { }
        public override DynamicMethodDefinition PrepareOriginal() => CopyOriginal();
        public override MethodBase DetourTo(MethodBase replacement) =>
            replacement ?? throw new InvalidOperationException("No wrapper for " + Original);
    }
}
