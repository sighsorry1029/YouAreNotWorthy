using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using SharedData = ItemDrop.ItemData.SharedData;

internal static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static string PluginPath;
    private static string OriginalManagedPath;
    private static string LocalProgressionPath;
    private static string[] SearchDirectories = Array.Empty<string>();

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && (args[0] == "--help" || args[0] == "-h"))
            {
                PrintUsage();
                return 0;
            }

            ConfigurePaths(args);
            AppDomain.CurrentDomain.AssemblyResolve += ResolveAssembly;
            foreach (string name in new[] { "assembly_utils", "assembly_guiutils", "assembly_valheim" })
                Assembly.LoadFrom(Path.Combine(OriginalManagedPath, name + ".dll"));
            return Verify();
        }
        catch (Exception exception)
        {
            System.Console.Error.WriteLine("[FAIL] " + exception);
            return 1;
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= ResolveAssembly;
        }
    }

    private static bool ItemResolverAvailable;
    private static string ItemRequiredKey = "";
    private static bool ItemRequirementStub(ref bool __result, ref string requiredKey)
    {
        requiredKey = ItemRequiredKey;
        __result = ItemResolverAvailable;
        return false;
    }

    private static void VerifyItemExclusions(Assembly plugin)
    {
        Type evaluator = plugin.GetType("YouAreNotWorthy.RestrictionEvaluator", true);
        Type index = plugin.GetType("YouAreNotWorthy.ProgressionIndex", true);
        Type loader = plugin.GetType("YouAreNotWorthy.ProgressionConfigLoader", true);
        FieldInfo current = index.GetField("_current", All);
        object original = current.GetValue(null);
        MethodInfo excluded = evaluator.GetMethod("IsExcluded", All);
        object state = Activator.CreateInstance(evaluator.GetNestedType("ResolverState", All), true);
        bool Skip(string prefab, string token = "$item_example") =>
            (bool)excluded.Invoke(null, new object[] { prefab, token, state });
        void Load(string yaml)
        {
            object[] args = { yaml, "item exclusion test", null };
            Check("test progression parses", (bool)loader.GetMethod("TryParseAndValidate", All).Invoke(null, args));
            index.GetMethod("Configure", All).Invoke(null, new[] { args[2] });
        }

        try
        {
            ItemDrop.ItemData Template(SharedData shared)
            {
                var item = (ItemDrop.ItemData)RuntimeHelpers.GetUninitializedObject(typeof(ItemDrop.ItemData));
                item.m_shared = shared;
                return item;
            }
            void Index(ItemDrop.ItemData item, string name) =>
                state.GetType().GetMethod("IndexTemplate", All).Invoke(state, new object[] { item, name });
            string Name(ItemDrop.ItemData item) =>
                (string)state.GetType().GetMethod("ExcludedTemplateName", All).Invoke(state, new object[] { item });
            SharedData Shared() => (SharedData)RuntimeHelpers.GetUninitializedObject(typeof(SharedData));
            var shared = Shared();
            var shield = Template(shared);
            Index(shield, "ShieldIronSquare");
            Index(shield, "ShieldIronSquare");
            Check("detached clone uses only unique shared identity", Name(Template(shared)) == "ShieldIronSquare"
                && Name(Template(Shared())) == null);
            Index(Template(shared), "PlayableModShield");
            Check("ambiguous clone keeps restriction, exact template remains identifiable",
                Name(Template(shared)) == null && Name(shield) == "ShieldIronSquare");
            var reversed = Shared();
            Index(Template(reversed), "PlayableModShield");
            Index(Template(reversed), "ShieldIronSquare");
            Check("ambiguous shared identity is order independent", Name(Template(reversed)) == null);

            Load("Meadows: [Iron, AxeBronze]");
            Check("NPC copies and inactive shield excluded", Skip("FW_AxeBronze", "$item_axebronze")
                && Skip("SP_AxeBronze") && Skip("ShieldIronSquare"));
            Check("other mod prefixes and regular shield unaffected", !Skip("FW_Custom")
                && !Skip("SP_Custom") && !Skip("ShieldIronTower"));
            Load("Meadows: [shieldironsquare, FW_AxeBronze]");
            Check("direct prefab opts in only that copy", !Skip("ShieldIronSquare")
                && !Skip("FW_AxeBronze") && Skip("SP_AxeBronze"));
            Load("Meadows: ['$item_example']");
            Check("literal token opts in matching copies", !Skip("SP_AxeBronze")
                && Skip("FW_AxeBronze", "$item_other"));
            Load("{}");
            Check("reload removes previous opt-in", Skip("ShieldIronSquare"));
            var interactions = (HashSet<string>)state.GetType().GetProperty("InteractionPrefabs", All).GetValue(state);
            interactions.Add("ShieldIronSquare");
            Check("interaction exception uses prefab identity", !Skip("ShieldIronSquare") && Skip("ShieldKnight"));
        }
        finally { current.SetValue(null, original); }
    }

    private static void VerifyItemUseApi(Assembly plugin)
    {
        Type api = plugin.GetType("YouAreNotWorthy.YouAreNotWorthyApi", true);
        Type keyResult = plugin.GetType("YouAreNotWorthy.KeyQueryResult", true);
        Type itemResult = plugin.GetType("YouAreNotWorthy.ItemUseQueryResult", true);
        string[] oldNames = { "Invalid", "Unavailable", "PersonalMissing", "PersonalPresent", "SharedMissing", "SharedPresent" };
        for (int i = 0; i < oldNames.Length; i++)
            Check("existing key API numeric contract: " + oldNames[i], Convert.ToInt32(Enum.Parse(keyResult, oldNames[i])) == i);
        string[] itemNames = { "Invalid", "Unavailable", "Allowed", "MissingRequirement" };
        for (int i = 0; i < itemNames.Length; i++)
            Check("item API numeric contract: " + itemNames[i], Convert.ToInt32(Enum.Parse(itemResult, itemNames[i])) == i);
        MethodInfo local = ExactMethod(api, "QueryLocalItemUse", typeof(string), typeof(string).MakeByRefType());
        MethodInfo peer = ExactMethod(api, "QueryPeerItemUse", typeof(ZNetPeer), typeof(string), typeof(string).MakeByRefType());
        Check("local item API public static out contract", local.IsPublic && local.IsStatic && local.ReturnType == itemResult && local.GetParameters()[1].IsOut);
        Check("peer item API public static out contract", peer.IsPublic && peer.IsStatic && peer.ReturnType == itemResult && peer.GetParameters()[2].IsOut);
        var peerCalls = PatchProcessor.GetOriginalInstructions(peer)
            .Where(instruction => instruction.operand is MethodInfo).Select(instruction => ((MethodInfo)instruction.operand).Name).ToList();
        Check("peer authentication precedes item resolution", peerCalls.IndexOf("TryGetAuthenticatedPeerCharacter") >= 0
            && peerCalls.IndexOf("TryGetAuthenticatedPeerCharacter") < peerCalls.IndexOf("QueryItemUse"));

        Type evaluator = plugin.GetType("YouAreNotWorthy.RestrictionEvaluator", true);
        MethodInfo resolver = ExactMethod(evaluator, "TryGetItemUseRequirement", typeof(string), typeof(string).MakeByRefType());
        MethodInfo query = api.GetMethod("QueryItemUse", All);
        Harmony isolation = new Harmony("ynw.verification.item-api");
        isolation.Patch(resolver, prefix: new HarmonyMethod(typeof(Program), nameof(ItemRequirementStub)));
        try
        {
            int Evaluate(string item, int keyValue, out string required)
            {
                Type delegateType = typeof(Func<,>).MakeGenericType(typeof(string), keyResult);
                var parameter = Expression.Parameter(typeof(string));
                Delegate keyQuery = Expression.Lambda(delegateType,
                    Expression.Constant(Enum.ToObject(keyResult, keyValue), keyResult), parameter).Compile();
                object[] args = { item, keyQuery, null };
                int result = Convert.ToInt32(query.Invoke(null, args));
                required = (string)args[2];
                return result;
            }
            ItemResolverAvailable = true;
            ItemRequiredKey = "defeated_queen";
            Check("invalid item is not allowed", Evaluate("", 3, out _) == 0);
            foreach (int key in Enumerable.Range(0, 6))
            {
                int expected = key < 2 ? 1 : key == 2 || key == 4 ? 3 : 2;
                Check("item use requires known key result " + key,
                    Evaluate("HatefulBlood", key, out string required) == expected && required == "defeated_queen");
            }
            ItemRequiredKey = "";
            Check("resolved unclassified item allowed", Evaluate("item", 1, out _) == 2);
            ItemResolverAvailable = false;
            Check("resolver unavailable is not unclassified", Evaluate("item", 3, out _) == 1);
        }
        finally { isolation.UnpatchAll(isolation.Id); }
    }

    private static void PrintUsage()
    {
        System.Console.WriteLine("Usage: YNW.RuntimeVerification --repo <checkout> --game <Valheim directory> [--managed <original Managed directory>] [--configuration Debug|Release] [--plugin <DLL>]");
        System.Console.WriteLine("Build this verifier against the same game directory. This is managed verification, not a Valheim play test.");
    }

    private static void ConfigurePaths(string[] args)
    {
        Dictionary<string, string> options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int index = 0; index < args.Length; index += 2)
        {
            string option = args[index];
            if ((option != "--repo" && option != "--game" && option != "--managed" && option != "--configuration" && option != "--plugin")
                || index + 1 >= args.Length || options.ContainsKey(option))
            {
                throw new ArgumentException("Unknown, duplicate, or incomplete option: " + option + ". Use --help for usage.");
            }

            options.Add(option, args[index + 1]);
        }

        if (!options.TryGetValue("--repo", out string repoArgument)
            || !options.TryGetValue("--game", out string gameArgument))
        {
            throw new ArgumentException("Both --repo and --game are required. Use --help for usage.");
        }

        string repo = Path.GetFullPath(repoArgument);
        string game = Path.GetFullPath(gameArgument);
        LocalProgressionPath = Path.Combine(game, "BepInEx", "config", "YouAreNotWorthy", "progression.yml");
        string configuration = options.TryGetValue("--configuration", out string configured) ? configured : "Debug";
        if (configuration != "Debug" && configuration != "Release")
        {
            throw new ArgumentException("--configuration must be Debug or Release.");
        }

        PluginPath = Path.GetFullPath(options.TryGetValue("--plugin", out string plugin)
            ? plugin
            : Path.Combine(repo, "bin", configuration, "YouAreNotWorthy.dll"));
        string managed = Path.GetFullPath(options.TryGetValue("--managed", out string managedArgument)
            ? managedArgument : Path.Combine(game, "valheim_Data", "Managed"));
        OriginalManagedPath = managed;
        if (!Directory.Exists(repo) || !File.Exists(Path.Combine(managed, "assembly_valheim.dll")))
        {
            throw new DirectoryNotFoundException("--repo must exist and --game must contain valheim_Data/Managed/assembly_valheim.dll.");
        }

        if (!File.Exists(PluginPath))
        {
            throw new FileNotFoundException("Build the plugin first or specify --plugin.", PluginPath);
        }

        SearchDirectories = new[]
        {
            Path.Combine(managed, "publicized_assemblies"),
            managed,
            Path.Combine(game, "BepInEx", "core"),
            Path.Combine(repo, "Libs"),
            Path.GetDirectoryName(PluginPath)
        };
        System.Console.WriteLine("[INFO] plugin: " + PluginPath);
        System.Console.WriteLine("[INFO] game dependencies: " + game);
    }

    private static int Verify()
    {
        Assembly plugin = Assembly.LoadFrom(PluginPath);
        Check("loaded requested original game assembly", string.Equals(typeof(Player).Assembly.Location,
            Path.Combine(OriginalManagedPath, "assembly_valheim.dll"), StringComparison.OrdinalIgnoreCase));
        System.Console.WriteLine("[INFO] original game assembly: " + typeof(Player).Assembly.Location);
        VerifyConfiguration(plugin);
        VerifyGlobalKeyQueries(plugin);
        VerifyGrantRanges(plugin);
        VerifyBossDamageCredit(plugin);
        VerifyRebirthGrants(plugin);
        VerifyCreatureConditionQueries(plugin);
        VerifyItemExclusions(plugin);
        VerifyItemUseApi(plugin);
        VerifyPatchTargets(plugin);
        VerifyLocationIconQueries(plugin);

        MethodInfo spawnUpdate = ExactMethod(typeof(SpawnSystem), "UpdateSpawnList",
            typeof(List<SpawnSystem.SpawnData>), typeof(DateTime), typeof(bool), typeof(string));
        MethodInfo findBase = ExactMethod(typeof(SpawnSystem), "FindBaseSpawnPoint",
            typeof(SpawnSystem.SpawnData), typeof(List<Player>), typeof(Vector3).MakeByRefType(), typeof(Player).MakeByRefType());
        MethodInfo getGlobal = ExactMethod(typeof(ZoneSystem), "GetGlobalKey", typeof(string));
        MethodInfo creatureUpdate = ExactMethod(typeof(CreatureSpawner), "UpdateSpawner");
        MethodInfo creatureCheck = ExactMethod(typeof(CreatureSpawner), "CheckGlobalKeys");
        MethodInfo creatureSpawn = ExactMethod(typeof(CreatureSpawner), "Spawn");
        MethodInfo death = ExactMethod(typeof(Character), "OnDeath");
        MethodInfo range2 = ExactMethod(typeof(Player), "IsPlayerInRange", typeof(Vector3), typeof(float));
        MethodInfo range3 = ExactMethod(typeof(Player), "IsPlayerInRange", typeof(Vector3), typeof(float), typeof(float));

        Type spawnPatch = plugin.GetType("YouAreNotWorthy.SpawnSystem_UpdateSpawnList_Patch", true);
        Type creaturePatch = plugin.GetType("YouAreNotWorthy.CreatureSpawner_UpdateSpawner_Patch", true);
        Type deathPatch = plugin.GetType("YouAreNotWorthy.Character_OnDeath_DefeatKey_Patch", true);
        Type spawnHelper = plugin.GetType("YouAreNotWorthy.SpawnPersonalization", true);
        Type creatureHelper = plugin.GetType("YouAreNotWorthy.CreatureSpawnPersonalization", true);

        MethodInfo spawnTranspiler = ExactMethod(spawnPatch, "Transpiler", typeof(IEnumerable<CodeInstruction>));
        MethodInfo creatureTranspiler = ExactMethod(creaturePatch, "Transpiler", typeof(IEnumerable<CodeInstruction>));
        MethodInfo deathTranspiler = ExactMethod(deathPatch, "Transpiler", typeof(IEnumerable<CodeInstruction>));
        MethodInfo findEligible = ExactMethod(spawnHelper, "FindEligibleBaseSpawnPoint",
            typeof(SpawnSystem), typeof(SpawnSystem.SpawnData), typeof(List<Player>),
            typeof(Vector3).MakeByRefType(), typeof(Player).MakeByRefType());
        MethodInfo hasRequired = ExactMethod(spawnHelper, "CanAttemptSpawnKey", typeof(ZoneSystem), typeof(string));
        MethodInfo personalRange2 = ExactMethod(creatureHelper, "IsPlayerInRange", typeof(Vector3), typeof(float), typeof(CreatureSpawner));
        MethodInfo personalRange3 = ExactMethod(creatureHelper, "IsPlayerInRange", typeof(Vector3), typeof(float), typeof(float), typeof(CreatureSpawner));
        MethodInfo maybeQueue = ExactMethod(deathPatch, "MaybeQueueVanillaDefeatKey", typeof(List<string>), typeof(string));

        Check("target: SpawnSystem.UpdateSpawnList exact overload", spawnUpdate != null);
        Check("target: SpawnSystem.FindBaseSpawnPoint exact overload", findBase != null);
        Check("target: ZoneSystem.GetGlobalKey(string)", getGlobal != null);
        Check("target: CreatureSpawner.UpdateSpawner", creatureUpdate != null);
        Check("target: CreatureSpawner.CheckGlobalKeys", creatureCheck != null);
        Check("target: CreatureSpawner.Spawn", creatureSpawn != null);
        Check("target: Character.OnDeath", death != null);

        Result spawn = ApplyTranspiler(spawnUpdate, spawnTranspiler);
        Result creature = ApplyTranspiler(creatureUpdate, creatureTranspiler);
        Result character = ApplyTranspiler(death, deathTranspiler);

        Check("pattern Spawn before: FindBaseSpawnPoint = 1", CountCall(spawn.Before, findBase) == 1);
        Check("pattern Spawn before: GetGlobalKey(string) = 1", CountCall(spawn.Before, getGlobal) == 1);
        Check("result Spawn: FindEligibleBaseSpawnPoint = 1", CountCall(spawn.After, findEligible) == 1);
        Check("result Spawn: CanAttemptSpawnKey = 1", CountCall(spawn.After, hasRequired) == 1);
        Check("result Spawn: original FindBaseSpawnPoint = 0", CountCall(spawn.After, findBase) == 0);
        Check("result Spawn: original GetGlobalKey(string) = 0", CountCall(spawn.After, getGlobal) == 0);

        Check("pattern Creature before: range check = 1", CountCall(creature.Before, range2) == 1);
        Check("pattern Creature before: noise check = 1", CountCall(creature.Before, range3) == 1);
        Check("result Creature: personal range check = 1", CountCall(creature.After, personalRange2) == 1);
        Check("result Creature: personal noise check = 1", CountCall(creature.After, personalRange3) == 1);
        Check("result Creature: original range check = 0", CountCall(creature.After, range2) == 0);
        Check("result Creature: original noise check = 0", CountCall(creature.After, range3) == 0);

        FieldInfo queue = typeof(Player).GetField("m_addUniqueKeyQueue", All);
        FieldInfo defeatKey = typeof(Character).GetField("m_defeatSetGlobalKey", All);
        MethodInfo listAdd = typeof(List<string>).GetMethod("Add", new[] { typeof(string) });
        int deathPatternCount = CountDeathQueuePatterns(character.Before, queue, defeatKey, listAdd);
        Check("pattern Character.OnDeath before: defeat queue write = 1", deathPatternCount == 1);
        Check("result Character.OnDeath: personal queue helper = 1", CountCall(character.After, maybeQueue) == 1);
        Check("result Character.OnDeath: matched List<string>.Add = 0", CountDeathQueuePatterns(character.After, queue, defeatKey, listAdd) == 0);

        VerifyTierResolution(plugin);
        ConsoleCommandVerification.Run(plugin, Check);
        System.Console.WriteLine("[PASS] all managed tier, reflection, pattern-count, transpiler-output, and dynamic IL/JIT checks passed");
        return 0;
    }

    private delegate bool EnumKeyPrefix(GlobalKeys key, ref bool result);
    private delegate bool StringKeyPrefix(string key, ref bool result);
    private static int ObservedQueryCount;
    private static int NativeQueryCount;
    private static string QueriedNativeKey;
    private static bool NativeQueryResult;

    private static void ObserveQueryStub(string key)
    {
        ObservedQueryCount++;
    }

    private static bool NativeKeyQueryStub(Player player, string key)
    {
        NativeQueryCount++;
        QueriedNativeKey = key;
        return NativeQueryResult;
    }

    private static bool ApiReadyStub() => true;

    private static DynamicMethod ReemitForChecks(
        MethodInfo method, params (MethodInfo Original, MethodInfo Replacement)[] replacements)
    {
        DecodedMethod decoded = IlDecoder.Decode(method);
        foreach (CodeInstruction instruction in decoded.Instructions)
        {
            // Avoid Player's Unity-dependent static initializer. These tests
            // substitute the character lookup and do not inspect a real player.
            if (instruction.opcode == OpCodes.Ldsfld
                && instruction.operand is FieldInfo field
                && field.DeclaringType == typeof(Player) && field.Name == "m_localPlayer")
            {
                instruction.opcode = OpCodes.Ldnull;
                instruction.operand = null;
            }
            foreach (var replacement in replacements)
                if (instruction.Calls(replacement.Original))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement.Replacement;
                }
        }
        EmitAndJit(decoded, decoded.Instructions);
        return decoded.Method;
    }

    private static void VerifyGrantRanges(Assembly plugin)
    {
        var classify = ExactMethod(plugin.GetType("YouAreNotWorthy.PlayerKeys", true), "GetGrantRange",
            typeof(Vector3), typeof(Vector3), typeof(bool));
        var death = new Vector3(-300, 200, 400);
        string Range(Vector3 player, bool verifiedBoss = true) =>
            classify.Invoke(null, new object[] { player, death, verifiedBoss }).ToString();

        Check("proximity alone uses strict 64m XYZ, including height",
            Range(new(-300, 136.1f, 400)) == "Nearby"
            && Range(new(-300, 136, 400), false) == "None"
            && Range(new(-300, 136, 400)) == "BossDamage");
        Check("only verified boss deaths allow recent hits below 160m horizontally, regardless of altitude",
            Range(new(-180, 0, 400)) == "BossDamage" && Range(new(-180, 0, 400), false) == "None"
            && Range(new(-300, 0, 559.9f)) == "BossDamage");
        Check("160m XZ is a strict circular limit, including diagonals and portal departures",
            Range(new(-140, 200, 400)) == "None" && Range(new(-300, 200, 239.9f)) == "None"
            && Range(new(-204, 200, 528)) == "None" && Range(new(-204, 200, 527)) == "BossDamage"
            && Range(new(-3300, 200, 400)) == "None");
        Check("invalid coordinates cannot qualify for either grant",
            Range(new(-300, float.NaN, 400)) == "None" && Range(new(float.PositiveInfinity, 200, 400)) == "None"
            && classify.Invoke(null, new object[] { death, new Vector3(-300, float.NaN, 400), true }).ToString() == "None");
    }

    private static void VerifyBossDamageCredit(Assembly plugin)
    {
        Type reportsType = plugin.GetType("YouAreNotWorthy.BossDamageCredit+HitReports", true);
        object reports = Activator.CreateInstance(reportsType, true);
        var recent = reportsType.GetMethod("Recent", All)
            .CreateDelegate<Func<ZDOID, int, ushort, double, bool>>(reports);
        var sent = reportsType.GetMethod("Sent", All)
            .CreateDelegate<Action<ZDOID, int, ushort, double>>(reports);
        var archer = new ZDOID(100L, 1u);
        var fighter = new ZDOID(200L, 1u);
        int count = 0;
        for (int i = 0; i < 10; ++i)
        {
            ZDOID source = i % 2 == 0 ? archer : fighter;
            if (!recent(source, 1, 7, i / 10d))
            {
                sent(source, 1, 7, i / 10d);
                ++count;
            }
        }
        Check("ten alternating hits report both attackers once", count == 2);
        Check("report cooldown is per attacker with an inclusive one-second refresh",
            !recent(archer, 1, 7, 1d) && recent(fighter, 1, 7, 1d));
        Check("rebirth, replacement character and boss owner revision bypass the cooldown",
            !recent(archer, 2, 7, .95) && !recent(new ZDOID(100L, 2u), 1, 7, .95)
            && !recent(archer, 1, 9, .95));

        Type fightType = plugin.GetType("YouAreNotWorthy.BossDamageCredit+Fight", true);
        var a = (ZNetPeer)RuntimeHelpers.GetUninitializedObject(typeof(ZNetPeer));
        var b = (ZNetPeer)RuntimeHelpers.GetUninitializedObject(typeof(ZNetPeer));
        var reconnected = (ZNetPeer)RuntimeHelpers.GetUninitializedObject(typeof(ZNetPeer));
        var grants = new List<(ZNetPeer, long, int, string, double)>();
        Action<ZNetPeer, long, int, string, double> grant = (peer, profile, generation, reward, eventTime) =>
            grants.Add((peer, profile, generation, reward, eventTime));
        const string key = "defeated_dragon";
        object Fight() => Activator.CreateInstance(fightType, All, null, new object[] { key, "Dragon" }, null);
        object Call(object fight, string method, params object[] args) => fightType.GetMethod(method, All).Invoke(fight, args);
        object first = Fight(), other = Fight();
        void Hit(object fight, ZNetPeer peer, long profile, double time, int generation = 0) =>
            Call(fight, "Hit", peer, profile, generation, time, grant);
        // World event time and the server's encounter clock have different origins.
        HashSet<(ZNetPeer, long, int)> Reward(object fight, double time) =>
            (HashSet<(ZNetPeer, long, int)>)Call(fight, "StartReward", key, 200L, time, time + 1000);

        Check("boss damage observer receives damage and the attributed character",
            typeof(Character).GetField("m_onDamaged").FieldType == typeof(Action<float, Character>));
        Check("boss authorizes its own native reward only",
            (bool)Call(first, "AllowsKey", key) && !(bool)Call(first, "AllowsKey", "defeated_queen"));
        Hit(first, a, 10, 1);
        Hit(first, a, 10, 80);
        Hit(first, b, 20, 79.99);
        Hit(other, b, 21, 140);
        Hit(first, a, 11, 140);
        Hit(first, null, 90, 140);
        Call(first, "RememberOwner", 100L, 140d);
        Call(first, "RememberOwner", 200L, 139d);
        Check("server-observed former owner may report an in-flight hit but cannot certify a death",
            (bool)Call(first, "AcceptsHit", 100L, 200L, 141d)
            && !(bool)Call(first, "AcceptsHit", 101L, 200L, 141d)
            && !(bool)Call(first, "AcceptsDeath", 100L, 200L)
            && (bool)Call(first, "AcceptsDeath", 200L, 200L));
        var outside = Reward(first, 141);
        outside.UnionWith(new[] { (a, 10L, 0), (b, 20L, 0), (b, 21L, 0), (reconnected, 11L, 0), (a, 12L, 0), (b, 22L, 0) });
        Check("boss death notice alone does not grant", grants.Count == 0);
        Check("duplicate death key cannot start another distribution", Reward(first, 141) == null);
        Call(first, "Prune", 143d);
        Call(first, "Confirm", grant);
        Check("a refreshed report at 61s qualifies but 61.01s, a different boss or a reconnected session do not",
            grants.SequenceEqual(new[] { (a, 10L, 0, key, 1141d) }));
        Check("late hit is bounded to a verified former owner",
            (bool)Call(first, "AcceptsHit", 100L, 0L, 142d)
            && !(bool)Call(first, "AcceptsHit", 100L, 0L, 146d)
            && !(bool)Call(first, "AcceptsHit", 200L, 0L, 142d));
        Hit(first, b, 22, 142);
        Hit(first, b, 22, 143);
        Call(first, "Confirm", grant);
        Check("in-flight hit after destruction is delivered once with the original event time",
            grants.SequenceEqual(new[] { (a, 10L, 0, key, 1141d), (b, 22L, 0, key, 1141d) }));
        Check("finished fights use network grace and idle fights retain the full 60s plus 1s allowance",
            (bool)Call(first, "Expired", 147d) && !(bool)Call(other, "Expired", 201d)
            && (bool)Call(other, "Expired", 201.01));
        Hit(other, null, 90, 199);
        var local = Reward(other, 200);
        local.Add((null, 90, 0));
        Call(other, "Confirm", grant);
        Check("connected listen host can receive remote-distance credit", grants.Last() == (null, 90L, 0, key, 1200d));
        object despawn = Fight();
        Hit(despawn, a, 10, 201);
        Call(despawn, "Confirm", grant);
        Check("destroying a boss without a confirmed death notice grants nothing", grants.Count == 3);

        grants.Clear();
        object departed = Fight();
        Hit(departed, a, 10, 240);
        Reward(departed, 250);
        Call(departed, "Confirm", grant);
        Hit(departed, a, 10, 251);
        Check("no damage candidates at death blocks both recorded and delayed hits but preserves the world defeat",
            grants.Count == 0 && (string)Call(departed, "get_ConfirmedBossKey") == key);

        object acrossRebirth = Fight();
        Hit(acrossRebirth, a, 10, 300, 1);
        Hit(acrossRebirth, b, 20, 300, 1);
        Hit(acrossRebirth, b, 20, 301, 2);
        var eligible = Reward(acrossRebirth, 302);
        eligible.Add((a, 10, 2));
        eligible.Add((b, 20, 2));
        Call(acrossRebirth, "Confirm", grant);
        Hit(acrossRebirth, a, 10, 303, 1);
        Check("rebirth requires fresh damage for distant credit and ignores late prior-generation hits",
            grants.SequenceEqual(new[] { (b, 20L, 2, key, 1302d) }));
    }

    private static void VerifyRebirthGrants(Assembly plugin)
    {
        var accepts = ExactMethod(plugin.GetType("YouAreNotWorthy.PlayerKeys", true), "AcceptsGrant",
            typeof(long), typeof(int), typeof(long), typeof(int), typeof(double), typeof(double))
            .CreateDelegate<Func<long, int, long, int, double, double, bool>>();
        Check("ordinary personal grants work without a rebirth cutoff",
            accepts(10, 0, 10, 0, 42, double.NegativeInfinity));
        Check("delayed grants must still match the character and generation",
            !accepts(10, 2, 11, 2, 43, 42) && !accepts(10, 1, 10, 2, 43, 42));
        Check("invalid identities and nonfinite event times cannot grant personal keys",
            !accepts(0, 0, 0, 0, 43, 42) && !accepts(10, -1, 10, -1, 43, 42)
            && !accepts(10, 2, 10, 2, double.NaN, 42) && !accepts(10, 2, 10, 2, double.PositiveInfinity, 42));
        Check("only events strictly after rebirth can restore a personal key",
            !accepts(10, 2, 10, 2, 41, 42) && !accepts(10, 2, 10, 2, 42, 42)
            && accepts(10, 2, 10, 2, 42.01, 42));
    }

    private static void VerifyGlobalKeyQueries(Assembly plugin)
    {
        Type patches = plugin.GetType("YouAreNotWorthy.ZoneSystem_GetGlobalKey_Patches", true);
        Type index = plugin.GetType("YouAreNotWorthy.ProgressionIndex", true);
        Type writer = plugin.GetType("YouAreNotWorthy.KeyReferenceWriter", true);
        MethodInfo sharedString = ExactMethod(index, "IsSharedWorldKey", typeof(string));
        MethodInfo evaluate = ExactMethod(patches, "Evaluate", typeof(string), typeof(bool).MakeByRefType());
        DynamicMethod isolatedEvaluate = ReemitForChecks(evaluate,
            (ExactMethod(writer, "ObserveGlobalKey", typeof(string)),
                typeof(Program).GetMethod(nameof(ObserveQueryStub), All)),
            (ExactMethod(plugin.GetType("YouAreNotWorthy.PlayerKeys", true), "HasNativeKey",
                    typeof(Player), typeof(string)),
                typeof(Program).GetMethod(nameof(NativeKeyQueryStub), All)));
        var enumPrefix = (EnumKeyPrefix)ReemitForChecks(ExactMethod(patches, "GlobalKeysPrefix",
            typeof(GlobalKeys), typeof(bool).MakeByRefType()),
            (evaluate, isolatedEvaluate)).CreateDelegate(typeof(EnumKeyPrefix));
        var stringPrefix = (StringKeyPrefix)ReemitForChecks(ExactMethod(patches, "StringPrefix",
            typeof(string), typeof(bool).MakeByRefType()),
            (evaluate, isolatedEvaluate)).CreateDelegate(typeof(StringKeyPrefix));
        // Compare names so the same verifier can load runtimes with different enum ordinals.
        var personalEnums = new HashSet<string>(StringComparer.Ordinal)
        {
            "defeated_eikthyr", "defeated_dragon", "defeated_goblinking", "defeated_gdking",
            "defeated_bonemass", "defeated_queen", "defeated_fader", "defeated_frozenking",
            "StoneCircle", "KilledTroll", "killed_surtling", "KilledBat"
        };

        // Re-emit the built prefix IL using the existing verifier. Substitute
        // only the observer and character lookup; classification is the real code.
        // This checks routing, not Unity's clock, player state or Harmony detours.
        {
            foreach (GlobalKeys key in Enum.GetValues(typeof(GlobalKeys)))
            {
                bool personal = personalEnums.Contains(key.ToString());
                Check("enum/string classification agrees: " + key,
                    (bool)sharedString.Invoke(null, new object[] { key.ToString() }) == !personal);
                foreach (bool nativeValue in new[] { false, true })
                {
                    ResetQuery(nativeValue);
                    bool result = !nativeValue;
                    bool runOriginal = enumPrefix(key, ref result);
                    Check("enum query preserves routing and result: " + key + "/" + nativeValue,
                        runOriginal == !personal && result == (personal ? nativeValue : !nativeValue)
                        && NativeQueryCount == (personal ? 1 : 0)
                        && ObservedQueryCount == (personal ? 1 : 0)
                        && (!personal || QueriedNativeKey == key.ToString()));
                }
            }

            foreach (GlobalKeys key in new[] { (GlobalKeys)(-1), (GlobalKeys)int.MinValue,
                         (GlobalKeys)((int)Enum.Parse<GlobalKeys>("Count") + 1), (GlobalKeys)int.MaxValue })
            {
                bool shared = (bool)sharedString.Invoke(null, new object[] { key.ToString() });
                ResetQuery(true);
                bool result = false;
                Check("undefined enum retains observed fallback: " + key,
                    enumPrefix(key, ref result) == shared && ObservedQueryCount == 1
                    && NativeQueryCount == (shared ? 0 : 1) && result == !shared);
            }

            MethodInfo setPrefabs = index.GetMethod("SetPrefabKeys", All);
            setPrefabs.Invoke(null, new object[] { new[] { "defeated_coah_astronikus", "defeated_asmodeus",
                "Slain_Custom", "coah_treasure_gen", "ynw_pov_defeated_fader", "NoMap", "quest_counter 2" } });
            foreach ((string key, string canonical) in new[]
                     {
                         (" DeFeAtEd_EiKtHyR ", "defeated_eikthyr"),
                         ("defeated_coah_astronikus", "defeated_coah_astronikus"),
                         ("DEFEATED_ASMODEUS", "defeated_asmodeus"),
                         ("slain_custom", "Slain_Custom"),
                         ("hildir1", "Hildir1"),
                         ("lastbossgate_open", "LastBossGate_Open")
                     })
            {
                foreach (bool nativeValue in new[] { false, true })
                {
                    ResetQuery(nativeValue);
                    bool result = !nativeValue;
                    Check("personal string preserves canonical key: " + key + "/" + nativeValue,
                        !stringPrefix(key, ref result) && result == nativeValue
                        && NativeQueryCount == 1 && QueriedNativeKey == canonical && ObservedQueryCount == 1);
                }
            }

            foreach (string key in new[] { null, "", " ", " PassiveMobs ", "ResourceRate 2",
                         "season_winter", "pov_power_at_done_1", "pov_mono_cooldown_123 456",
                         "pov_mirror_first_totem", "ynw_pov_defeated_fader" })
            {
                foreach (bool initial in new[] { false, true })
                {
                    ResetQuery(false);
                    bool result = initial;
                    Check("shared/empty string preserves original result: " + key + "/" + initial,
                        stringPrefix(key, ref result) && result == initial
                        && NativeQueryCount == 0 && ObservedQueryCount == 1);
                }
            }

            // COAH checks its markers again on a server with no local character.
            // Both the original write and the subsequent world read must run.
            Type writePatch = plugin.GetType("YouAreNotWorthy.ZoneSystem_RPC_SetGlobalKey_Patch", true);
            var writePrefix = (Func<long, string, bool>)ReemitForChecks(
                ExactMethod(writePatch, "Prefix", typeof(long), typeof(string)),
                (ExactMethod(writer, "ObserveGlobalKey", typeof(string)),
                    typeof(Program).GetMethod(nameof(ObserveQueryStub), All)))
                .CreateDelegate(typeof(Func<long, string, bool>));
            MethodInfo validate = plugin.GetType("YouAreNotWorthy.PlayerKeys", true)
                .GetMethod("TryValidateRequestedPersonalKey", All);
            bool Accepts(string key) => (bool)validate.Invoke(null, new object[] { key, null });
            var prepare = ReemitForChecks(plugin.GetType("YouAreNotWorthy.YouAreNotWorthyApi", true)
                    .GetMethod("TryPrepareKey", All),
                (plugin.GetType("YouAreNotWorthy.YouAreNotWorthyPlugin", true).GetMethod("get_IsApiReady", All),
                    typeof(Program).GetMethod(nameof(ApiReadyStub), All)));
            bool ApiPersonal(string key)
            {
                object[] arguments = { key, null, false, null };
                Check("API accepts valid global key: " + key, (bool)prepare.Invoke(null, arguments));
                return (bool)arguments[2];
            }
            Check("API distinguishes a real creature source from a prefix match",
                ApiPersonal("defeated_asmodeus") && !ApiPersonal("defeated_unregistered"));
            var raid = (RandomEvent)RuntimeHelpers.GetUninitializedObject(typeof(RandomEvent));
            raid.m_requiredGlobalKeys = new List<string> { "newmod_dungeon_generated" };
            raid.m_notRequiredGlobalKeys = new List<string> { "newmod_other" };
            Type raids = plugin.GetType("YouAreNotWorthy.RaidPersonalization", true);
            bool HasPersonalRaidKey() => (bool)raids.GetMethod("HasPersonalGlobalConditions", All)
                .Invoke(null, new object[] { raid });
            raids.GetMethod("RegisterEventKeys", All).Invoke(null, new object[] { raid });
            Check("raid references alone never claim unknown flags", !HasPersonalRaidKey());
            raid.m_notRequiredGlobalKeys.Add("Slain_Custom");
            Check("a mixed raid keeps its personal blocker", HasPersonalRaidKey());
            Check("server recognizes a registered nonstandard defeat key", Accepts("slain_custom"));
            foreach (string key in new[] { "defeated_not_registered", "newmod_dungeon_generated",
                         "coah_treasure_gen_custom", "coah_boss_extra", "quest_counter", "quest_counter 2" })
            {
                ResetQuery(true);
                bool result = false;
                Check("unknown world query and write survive observation: " + key,
                    stringPrefix(key, ref result) && !result && NativeQueryCount == 0
                    && writePrefix(123L, key) && !Accepts(key) && stringPrefix(key, ref result));
            }
            setPrefabs.Invoke(null, new object[] { Array.Empty<string>() });
            Check("a different world does not inherit a mod's defeat keys",
                !Accepts("slain_custom") && !Accepts("defeated_asmodeus") && Accepts("defeated_eikthyr")
                && !HasPersonalRaidKey() && !ApiPersonal("defeated_asmodeus"));
            foreach (string key in new[]
                     {
                         "coah_treasure_gen", "coah_treasure_dungeon4", "coah_treasure_castle", "coah_dungeon_key",
                         "coah_castle_floating1", "coah_castle_nochests2", "coah_dungeon_frame_1",
                         "coah_dungeon_template_1", "coah_posts_restored_1", "coah_torches_removed_1",
                         "coah_mechanism_placed", "coah_heart_burst", "coah_colossus_awake",
                         "coah_altar_key", "coah_altar_gem", "coah_altar_shield",
                         "coah_boss_key", "coah_boss_gem", "coah_boss_shield"
                     })
            {
                ResetQuery(false);
                bool result = true;
                Check("COAH reads world state without a local player: " + key,
                    stringPrefix(key, ref result) && result && NativeQueryCount == 0);
                Check("COAH allows the original world write: " + key, writePrefix(123L, key));
            }

            MethodInfo addEnums = writer.GetMethod("AddEnumGlobalKeys", All);
            var catalog = (IDictionary)Activator.CreateInstance(addEnums.GetParameters()[0].ParameterType);
            addEnums.Invoke(null, new object[] { catalog });
            MethodInfo invalidKey = ExactMethod(plugin.GetType("YouAreNotWorthy.YouAreNotWorthyApi", true),
                "IsInvalidKey", typeof(string));
            foreach (GlobalKeys key in Enum.GetValues(typeof(GlobalKeys)))
            {
                string name = key.ToString();
                bool isMarker = name is "NonServerOption" or "Count";
                Check("enum reference is independent of query observations: " + name,
                    catalog.Contains(name.ToLowerInvariant()) == !isMarker);
                Check("API rejects only the enum markers: " + name,
                    (bool)invalidKey.Invoke(null, new object[] { name }) == isMarker);
            }
        }
        static void ResetQuery(bool nativeValue)
        {
            ObservedQueryCount = NativeQueryCount = 0;
            QueriedNativeKey = null;
            NativeQueryResult = nativeValue;
        }
    }

    private delegate bool CreatureCheckPrefix(CreatureSpawner spawner, ref bool result);
    private delegate bool CreatureSpawnPrefix(CreatureSpawner spawner, ref ZNetView result);
    private static bool RequiredWorldPresent, BlockingWorldPresent, EligiblePlayerPresent;
    private static int WorldQueryCount, EligibilityQueryCount;
    private static string EligibleRequiredKey, EligibleBlockingKey;

    private static bool WorldConditionStub(string key)
    {
        WorldQueryCount++;
        return key switch
        {
            "NoMap" or "custom_world" => RequiredWorldPresent,
            "PassiveMobs" or "custom_block" => BlockingWorldPresent,
            _ => throw new InvalidOperationException("Unexpected shared condition: " + key)
        };
    }

    private static Transform ConditionTransformStub(Component component) => null;
    private static Vector3 ConditionPositionStub(Transform transform) => default;

    private static bool EligiblePlayerStub(Vector3 point, float range, float noise, bool requireNoise,
        bool requiredPersonal, string requiredKey, bool blockingPersonal, string blockingKey)
    {
        EligibilityQueryCount++;
        EligibleRequiredKey = requiredPersonal ? requiredKey : null;
        EligibleBlockingKey = blockingPersonal ? blockingKey : null;
        return EligiblePlayerPresent;
    }

    private static void VerifyCreatureConditionQueries(Assembly plugin)
    {
        Type helper = plugin.GetType("YouAreNotWorthy.CreatureSpawnPersonalization", true);
        MethodInfo check = ExactMethod(helper, "TryCheckPersonalConditions",
            typeof(CreatureSpawner), typeof(bool).MakeByRefType());
        DynamicMethod isolatedCheck = ReemitForChecks(check,
            (ExactMethod(plugin.GetType("YouAreNotWorthy.ProgressionIndex", true), "HasWorldKey", typeof(string)),
                typeof(Program).GetMethod(nameof(WorldConditionStub), All)),
            (typeof(Component).GetProperty("transform").GetMethod,
                typeof(Program).GetMethod(nameof(ConditionTransformStub), All)),
            (typeof(Transform).GetProperty("position").GetMethod,
                typeof(Program).GetMethod(nameof(ConditionPositionStub), All)),
            (ExactMethod(helper, "HasEligibleTriggerPlayer", typeof(Vector3), typeof(float), typeof(float),
                    typeof(bool), typeof(bool), typeof(string), typeof(bool), typeof(string)),
                typeof(Program).GetMethod(nameof(EligiblePlayerStub), All)));
        var checkPrefix = (CreatureCheckPrefix)ReemitForChecks(ExactMethod(
            plugin.GetType("YouAreNotWorthy.CreatureSpawner_CheckGlobalKeys_Patch", true), "Prefix",
            typeof(CreatureSpawner), typeof(bool).MakeByRefType()),
            (check, isolatedCheck)).CreateDelegate(typeof(CreatureCheckPrefix));
        var spawnPrefix = (CreatureSpawnPrefix)ReemitForChecks(ExactMethod(
            plugin.GetType("YouAreNotWorthy.CreatureSpawner_Spawn_Patch", true), "Prefix",
            typeof(CreatureSpawner), typeof(ZNetView).MakeByRefType()),
            (check, isolatedCheck)).CreateDelegate(typeof(CreatureSpawnPrefix));
        var existingResult = (ZNetView)RuntimeHelpers.GetUninitializedObject(typeof(ZNetView));

        // Expected outcomes include native delegation, both mixed-policy
        // directions, shared short-circuits, and independent direct Spawn entry.
        var cases = new (string Required, string Blocking, bool WorldRequired, bool WorldBlocking,
            bool Eligible, bool Personal, bool Blocked, int EligibilityCalls)[]
        {
            ("", "", false, false, false, false, false, 0),
            ("NoMap", "PassiveMobs", false, true, false, false, false, 0),
            ("NoMap", "", true, false, true, false, false, 0),
            ("custom_world", "custom_block", false, true, true, false, false, 0),
            ("custom_world", "defeated_dragon", false, false, true, true, true, 0),
            ("defeated_eikthyr", "custom_block", true, true, true, true, true, 0),
            ("defeated_eikthyr", "", false, false, false, true, true, 1),
            ("defeated_eikthyr", "", false, false, true, true, false, 1),
            ("", "defeated_dragon", false, false, false, true, true, 1),
            ("", "defeated_dragon", false, false, true, true, false, 1),
            ("defeated_eikthyr", "defeated_dragon", false, false, false, true, true, 1),
            ("defeated_eikthyr", "defeated_dragon", false, false, true, true, false, 1),
            ("defeated_eikthyr", "PassiveMobs", false, true, true, true, true, 0),
            ("defeated_eikthyr", "PassiveMobs", false, false, false, true, true, 1),
            ("defeated_eikthyr", "PassiveMobs", false, false, true, true, false, 1),
            ("NoMap", "defeated_dragon", false, false, true, true, true, 0),
            ("NoMap", "defeated_dragon", true, false, false, true, true, 1),
            ("NoMap", "defeated_dragon", true, false, true, true, false, 1)
        };
        int caseIndex = 0;
        foreach (var test in cases)
        {
            var spawner = (CreatureSpawner)RuntimeHelpers.GetUninitializedObject(typeof(CreatureSpawner));
            spawner.m_requiredGlobalKey = test.Required;
            spawner.m_blockingGlobalKey = test.Blocking;
            RequiredWorldPresent = test.WorldRequired;
            BlockingWorldPresent = test.WorldBlocking;
            EligiblePlayerPresent = test.Eligible;
            foreach (bool initial in new[] { false, true })
            {
                ResetCounters();
                bool result = initial;
                Check("creature CheckGlobalKeys routing/result: " + caseIndex + "/" + initial,
                    checkPrefix(spawner, ref result) == !test.Personal
                    && result == (test.Personal ? test.Blocked : initial));
                VerifyQueries();
            }

            ResetCounters();
            ZNetView spawned = existingResult;
            bool allowSpawn = !test.Personal || !test.Blocked;
            Check("independent direct Spawn guard: " + caseIndex,
                spawnPrefix(spawner, ref spawned) == allowSpawn
                && ReferenceEquals(spawned, allowSpawn ? existingResult : null));
            VerifyQueries();
            caseIndex++;

            void VerifyQueries()
            {
                Check("creature query short-circuit/canonical keys: " + caseIndex,
                    EligibilityQueryCount == test.EligibilityCalls
                    && (test.Personal || WorldQueryCount == 0)
                    && (EligibilityQueryCount == 0
                        || (EligibleRequiredKey == (test.Required == "defeated_eikthyr" ? test.Required : null)
                            && EligibleBlockingKey == (test.Blocking == "defeated_dragon" ? test.Blocking : null))));
            }
        }

        static void ResetCounters()
        {
            WorldQueryCount = EligibilityQueryCount = 0;
            EligibleRequiredKey = EligibleBlockingKey = null;
        }
    }

    private static void VerifyConfiguration(Assembly plugin)
    {
        Type index = plugin.GetType("YouAreNotWorthy.ProgressionIndex", true);
        MethodInfo shared = ExactMethod(index, "IsSharedWorldKey", typeof(string));
        foreach (string key in new[] { "defeated_queen", "defeated_fader", "defeated_frozenking", "defeated_eikthyr", "defeated_dragon", "defeated_goblinking", "defeated_gdking", "defeated_bonemass", "KilledTroll", "KilledBat", "killed_surtling", "Hildir3", "BossHildir1", "LastBossGate_Open", "defeated_frozenking_p3" })
            Check("personal key classification: " + key, !(bool)shared.Invoke(null, new object[] { key }));
        foreach (string key in new[] { "NonServerOption", "PlayerEvents", "activeBosses", "AshlandsOcean", "Count", "season_winter", "ResourceRate 2", "NoMap" })
            Check("shared key classification: " + key, (bool)shared.Invoke(null, new object[] { key }));
        VerifyPathOfValheimanKeys(plugin, index, ExactMethod(index, "IsReservedWorldKey", typeof(string)));

        // A read-only API or YAML lookup must not choose the spelling of a future grant.
        Type[] keySignature = { typeof(string), typeof(string).MakeByRefType() };
        object[] lookup = { "Ynw_Verifier_Unregistered", null };
        Check("read-only lookup resolves an unknown personal key",
            (bool)ExactMethod(index, "TryResolvePersonalKey", keySignature).Invoke(null, lookup)
            && (string)lookup[1] == "Ynw_Verifier_Unregistered");
        MethodInfo registeredKey = ExactMethod(index, "TryGetCanonicalPersonalKey", keySignature);
        Check("read-only lookup leaves the key unregistered", !(bool)registeredKey.Invoke(null, lookup));
        object[] grant = { "YNW_Verifier_Unregistered", null };
        MethodInfo policy = index.GetMethod("SetUnknownKeyPolicy", All);
        bool Shared(string key) => (bool)shared.Invoke(null, new object[] { key });
        Check("an explicit character command does not classify a global key", Shared((string)grant[0]));
        policy.Invoke(null, new object[] { true });
        Check("legacy mode preserves reserved keys", Shared("coah_treasure_gen") && Shared("NoMap")
            && Shared("ynw_pov_defeated_fader") && Shared("pov_rune_42") && Shared("test_counter 1"));
        Check("legacy registration sets the canonical spelling",
            (bool)ExactMethod(index, "TryRegisterPersonalKey", keySignature).Invoke(null, grant)
            && (bool)registeredKey.Invoke(null, lookup) && (string)lookup[1] == (string)grant[0]);
        policy.Invoke(null, new object[] { false });
        Check("legacy registration cannot leak into default policy",
            Shared((string)grant[0]) && !(bool)registeredKey.Invoke(null, lookup));

        Type loader = plugin.GetType("YouAreNotWorthy.ProgressionConfigLoader", true);
        string resource = plugin.GetManifestResourceNames().Single(name => name.EndsWith("progression.default.yml", StringComparison.Ordinal));
        using StreamReader reader = new StreamReader(plugin.GetManifestResourceStream(resource));
        ValidateProgression(reader.ReadToEnd(), "embedded default progression");
        if (File.Exists(LocalProgressionPath))
            ValidateProgression(File.ReadAllText(LocalProgressionPath), "installed local progression");

        void Configure(string yaml)
        {
            object[] arguments = { yaml, "policy test", null };
            Check("policy YAML parses", (bool)loader.GetMethod("TryParseAndValidate", All).Invoke(null, arguments));
            index.GetMethod("Configure", All).Invoke(null, new[] { arguments[2] });
        }
        Configure("defeatKeys:\n  - prefabs: [Wolf]\n    key: WolfVictory\nBronzeTier:\n  requiredKey: BronzeAccess\n  resources: [Bronze]\n");
        MethodInfo locations = plugin.GetType("YouAreNotWorthy.LocationIconConfigLoader", true).GetMethod("ApplySyncedYaml", All);
        Check("configured sources personalize keys", (bool)locations.Invoke(null, new object[] { "Vendor_BlackForest: VisitTrader" })
            && !Shared("wolfvictory") && !Shared("BRONZEACCESS") && !Shared("visittrader"));
        Configure("Free:\n  - Wood\n");
        Check("progression reload preserves independent location keys",
            Shared("WolfVictory") && Shared("BronzeAccess") && !Shared("visittrader"));
        object[] locationLookup = { "visittrader", null };
        Check("server location casing wins over previous local spelling",
            (bool)locations.Invoke(null, new object[] { "Vendor_BlackForest: VISITTRADER" })
            && (bool)registeredKey.Invoke(null, locationLookup) && (string)locationLookup[1] == "VISITTRADER");
        Check("location removal releases its key", (bool)locations.Invoke(null, new object[] { "{}" }) && Shared("VisitTrader"));

        void ValidateProgression(string yaml, string source)
        {
            object[] arguments = { yaml, source, null };
            Check(source + " validates", (bool)loader.GetMethod("TryParseAndValidate", All).Invoke(null, arguments));
            // Exercise key classification and index compilation as well as YAML syntax.
            // ValidateConfiguration builds a temporary index; it does not apply the YAML.
            index.GetMethod("ValidateConfiguration", All).Invoke(null, new[] { arguments[2] });
            Check(source + " compiles without applying configuration", true);
        }
        // No source-world read is allowed for a personal key before player selection.
        MethodInfo precheck = ExactMethod(plugin.GetType("YouAreNotWorthy.SpawnPersonalization", true),
            "CanAttemptSpawnKey", typeof(ZoneSystem), typeof(string));
        Check("personal spawn precheck defers without a world/player", (bool)precheck.Invoke(null, new object[] { null, "defeated_eikthyr" }));
        MethodInfo select = ExactMethod(precheck.DeclaringType, "FindEligibleBaseSpawnPoint",
            typeof(SpawnSystem), typeof(SpawnSystem.SpawnData), typeof(List<Player>),
            typeof(Vector3).MakeByRefType(), typeof(Player).MakeByRefType());
        object[] selection = { null, new SpawnSystem.SpawnData { m_requiredGlobalKey = "defeated_eikthyr" },
            new List<Player>(), null, null };
        Check("personal spawn cannot proceed without an eligible player", !(bool)select.Invoke(null, selection)
            && selection[4] == null);
    }

    private static void VerifyPathOfValheimanKeys(Assembly plugin, Type index, MethodInfo shared)
    {
        // Examples from PoV 4.10.1/5.0.3 world writers/readers, including a layout
        // larger than the diagnostic key observer's 256-character limit. Valued
        // writes and bare Boolean queries must agree where PoV uses both.
        string[] worldKeys =
        {
            "pov_monolith_placed_2", "pov_monolith_placed_2_125_600",
            "pov_monolith_layout_1_-120,300;0,-50",
            "pov_monolith_layout_1_" + string.Join(";", Enumerable.Range(0, 125).Select(i => $"{i * 600},{-i * 600}")),
            "pov_monolith_start_clearance_1", "pov_monolith_start_clearance_2",
            "pov_monolith_start_clearance_3", "pov_monolith_reset_1",
            "pov_mono_won_-120_300", "pov_mono_cooldown_-120_300",
            "pov_mono_cooldown_-120_300 1234567.5",
            "pov_rune_-120_300", "pov_rune_total", "pov_rune_total 12",
            "pov_dng_-120_300", "pov_dng_total", "pov_dng_total 10",
            "pov_poi_-120_300", "pov_poi_total", "pov_poi_total 8",
            "  POV_MONO_WON_-120_300  ",
            "pov_warden_altars_2_-120_300", "pov_warden_altars_done_2",
            "pov_azurite_veins_4_8_12_120_100_50",
            "pov_power_altars_1_3", "pov_power_at_-120_300", "pov_power_at_done_1",
            "pov_blight_since_10", "pov_blight_week_2",
            "pov_mono_drained_-120_300", "pov_mono_siege_-120_300",
            "pov_mono_siege_-120_300 1234567.5",
            "pov_salvage_-120_300", "pov_sunk_-120_300",
            "pov_vcombat", "pov_vcombat 1",
            "pov_mirror_first_totem", "  POV_MIRROR_FIRST_TOTEM  ", "ynw_pov_defeated_gdking",
            "pt_path_altar", "pt_path_altar_moved1", "pt_loot_first_eikthyr-jewel",
            "  POV_WARDEN_ALTARS_DONE_2  ", "  PT_LOOT_FIRST_RUNGARD-HEART  ",
            // These already work via valued writes and out-string/list reads;
            // preserving them does not require reserving their bare names.
            "pov_mpower_0 3", "pov_mono_gen_-120_300 1", "pov_dngk_-120_300 dungeon-generic"
        };
        MethodInfo register = ExactMethod(index, "TryRegisterPersonalKey", typeof(string), typeof(string).MakeByRefType());
        MethodInfo resolve = ExactMethod(index, "TryResolvePersonalKey", typeof(string), typeof(string).MakeByRefType());
        foreach (string key in worldKeys)
        {
            string label = key.Length > 80 ? "long monolith layout" : key;
            Check("PoV world classification: " + label, (bool)shared.Invoke(null, new object[] { key }));
            object[] registration = { key, null };
            Check("PoV refuses personal registration: " + label,
                !(bool)register.Invoke(null, registration) && (string)registration[1] == string.Empty);
        }

        foreach (string key in new[]
        {
            "pov_custom_progress", "pov_monolith_custom", "pov_monolith_placed_20",
            "pov_monolith_layout_10_100,200", "pov_monolith_reset_10", "pov_monolith_start_clearance_30",
            "pov_mono_wonder", "pov_runequest", "pov_dngquest", "pov_poiquest",
            "pov_warden_altars_20_100_200", "pov_warden_altars_done_20",
            "pov_azurite_veins_40_8_12", "pov_power_altars_10_3", "pov_power_atlas",
            "pov_blight_weekly_1", "pov_blight_sincequest", "pov_mono_drainedquest",
            "pov_mono_sieges_1", "pov_salvagequest", "pov_sunken_1", "pov_vcombat_extra",
            "pt_path_altar_other", "pt_path_altar_moved10", "pt_loot_firstborn",
            "pt.mono.100_200", "pt.guard.100_200", "pt_power_altars", "pt_warden_altars",
            "defeated_eikthyr", "defeated_frozenking_p3", "defeated_gdking", "defeated_fader",
            "pov_mirror_first_totem2", "ynw_pov_custom"
        })
        {
            Check("PoV exemption stays scoped: " + key, !(bool)shared.Invoke(null, new object[] { key })
                && (bool)resolve.Invoke(null, new object[] { key, null }));
        }

        // A shared PoV world marker must not become a personal defeat grant via YAML.
        object config = Activator.CreateInstance(plugin.GetType("YouAreNotWorthy.ProgressionConfig", true), nonPublic: true);
        Type ruleType = plugin.GetType("YouAreNotWorthy.DefeatKeyRule", true);
        object rule = Activator.CreateInstance(ruleType, nonPublic: true);
        ((IList)config.GetType().GetProperty("DefeatKeys", All).GetValue(config)).Add(rule);
        foreach (string key in new[] { "pov_monolith_reset_1", "pov_warden_altars_done_2",
            "pov_mirror_first_totem", "ynw_pov_defeated_fader",
            "pov_mono_siege_-120_300", "pt_path_altar", "pt_loot_first_eikthyr-jewel" })
        {
            ruleType.GetProperty("Key", All).SetValue(rule, key);
            bool rejected = false;
            try { index.GetMethod("ValidateConfiguration", All).Invoke(null, new[] { config }); }
            catch (TargetInvocationException exception) when (exception.InnerException is InvalidOperationException)
            { rejected = true; }
            Check("PoV world marker rejected as a configured personal key: " + key, rejected);
        }
    }

    private static void VerifyPatchTargets(Assembly plugin)
    {
        HashSet<MethodInfo> transformed = new HashSet<MethodInfo>();
        int targets = 0;
        foreach (Type patch in plugin.GetTypes().Where(type => type.Namespace == "YouAreNotWorthy" || type.Namespace == "ServerSync"))
        {
            if (!patch.IsDefined(typeof(HarmonyPatch), false)) continue;
            if (patch.Name.StartsWith("InventorySlots", StringComparison.Ordinal))
            {
                System.Console.WriteLine("[SKIP] optional installed-mod integration: " + patch.Name);
                continue;
            }
            List<HarmonyMethod> classAnnotations = HarmonyMethodExtensions.GetFromType(patch);
            MethodInfo factory = patch.GetMethod("TargetMethods", All);
            MethodInfo transpiler = patch.GetMethod("Transpiler", All);
            if (factory != null)
            {
                MethodBase[] originals = ((IEnumerable<MethodBase>)factory.Invoke(null, null)).ToArray();
                Check("dynamic target set: " + patch.Name, originals.Length > 0 && originals.All(method => method != null));
                foreach (MethodBase original in originals) VerifyOriginal((MethodInfo)original, patch, transpiler);
                continue;
            }
            foreach (MethodInfo method in patch.GetMethods(All | BindingFlags.DeclaredOnly))
            {
                bool isPatch = method.Name is "Prefix" or "Postfix" or "Finalizer" or "Transpiler"
                    || method.GetCustomAttributes().Any(attribute => attribute is HarmonyPrefix or HarmonyPostfix or HarmonyFinalizer or HarmonyTranspiler);
                if (!isPatch) continue;
                HarmonyMethod annotation = HarmonyMethod.Merge(classAnnotations.Concat(HarmonyMethodExtensions.GetFromMethod(method)).ToList());
                Check("declared patch target: " + patch.Name + "." + method.Name,
                    annotation.declaringType != null && annotation.methodName != null);
                MethodInfo original = AccessTools.Method(annotation.declaringType, annotation.methodName, annotation.argumentTypes);
                Check("resolved patch target: " + annotation.declaringType.Name + "." + annotation.methodName, original != null);
                VerifyOriginal(original, patch, method.Name == "Transpiler" ? method : null);
                // Check named Harmony arguments and field injection against the original metadata.
                foreach (ParameterInfo parameter in method.GetParameters())
                {
                    string name = parameter.Name;
                    if (name.StartsWith("___", StringComparison.Ordinal))
                        Check("injected field: " + name, AccessTools.Field(original.DeclaringType, name.Substring(3)) != null);
                    else if (!name.StartsWith("__", StringComparison.Ordinal) && method.Name != "Transpiler")
                        Check("injected argument: " + original.Name + "." + name, original.GetParameters().Any(p => p.Name == name));
                }
            }
        }
        System.Console.WriteLine("[INFO] resolved patch target bindings: " + targets + "; transpiled originals: " + transformed.Count);

        void VerifyOriginal(MethodInfo original, Type patch, MethodInfo transpiler)
        {
            targets++;
            if (transpiler != null && transformed.Add(original)) ApplyTranspiler(original, transpiler);
        }
    }

    private static void VerifyLocationIconQueries(Assembly plugin)
    {
        MethodInfo query = ExactMethod(typeof(ZoneSystem), "GetLocationIcons", typeof(Dictionary<Vector3, string>));
        foreach (var (patchName, replacementType, replacementName) in new[]
        {
            ("ZoneSystem_SendLocationIcons_Identity_Patch", "LocationIconIdentityTransport", "PopulateTransportIcons"),
            ("Minimap_UpdateLocationPins_Patch", "Minimap_UpdateLocationPins_Patch", "PopulateVisibleLocationIcons")
        })
        {
            MethodInfo transpiler = plugin.GetType("YouAreNotWorthy." + patchName, true).GetMethod("Transpiler", All);
            MethodInfo replacement = plugin.GetType("YouAreNotWorthy." + replacementType, true).GetMethod(replacementName, All);
            var call = new CodeInstruction(OpCodes.Callvirt, query);
            var rewritten = ((IEnumerable<CodeInstruction>)transpiler.Invoke(null, new object[] { new[] { call } })).Single();
            Check(patchName + " routes to its own icon policy", rewritten.opcode == OpCodes.Call
                && rewritten.Calls(replacement) && call.Calls(query));
            foreach (var unexpected in new[] { Array.Empty<CodeInstruction>(), new[] { call, call } })
            {
                bool rejected = false;
                try { ((IEnumerable<CodeInstruction>)transpiler.Invoke(null, new object[] { unexpected })).ToList(); }
                catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { rejected = true; }
                Check(patchName + " rejects a changed query count " + unexpected.Length, rejected);
            }
        }
    }

    private static void VerifyTierResolution(Assembly plugin)
    {
        Type evaluator = plugin.GetType("YouAreNotWorthy.RestrictionEvaluator", true);
        Type stateType = evaluator.GetNestedType("ResolverState", All)
            ?? throw new MissingMemberException(evaluator.FullName, "ResolverState");
        Type tierType = plugin.GetType("YouAreNotWorthy.CompiledItemTier", true);
        MethodInfo effective = ExactMethod(evaluator, "ResolveEffectiveTier", typeof(ItemDrop.ItemData), stateType, tierType);

        // Invoke the real plugin method without reflection argument-array allocations in the measured loop.
        DynamicMethod bridge = new DynamicMethod("YNW_VerifyEffectiveTier", typeof(object),
            new[] { typeof(ItemDrop.ItemData), typeof(object), typeof(object) }, typeof(Program).Module, true);
        ILGenerator il = bridge.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, stateType);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Castclass, tierType);
        il.Emit(OpCodes.Call, effective);
        il.Emit(OpCodes.Ret);
        var resolve = (Func<ItemDrop.ItemData, object, object, object>)bridge.CreateDelegate(
            typeof(Func<ItemDrop.ItemData, object, object, object>));

        object Tier(int rank) => Activator.CreateInstance(tierType, All, null, new object[] { rank, "test_tier_" + rank }, null);
        object State() => Activator.CreateInstance(stateType, nonPublic: true);
        IDictionary Map(object state, string property) => (IDictionary)stateType.GetProperty(property, All).GetValue(state);
        SharedData Node() => (SharedData)RuntimeHelpers.GetUninitializedObject(typeof(SharedData));
        ItemDrop.ItemData Item(SharedData shared)
        {
            // Only reference identity is used. Avoid SharedData/ItemData constructors and Unity native objects.
            var item = (ItemDrop.ItemData)RuntimeHelpers.GetUninitializedObject(typeof(ItemDrop.ItemData));
            item.m_shared = shared;
            return item;
        }

        void Expect(string label, object state, SharedData node, object direct, object expected)
        {
            ItemDrop.ItemData item = Item(node);
            Check("tier: " + label, ReferenceEquals(resolve(item, state, direct), expected));
            Check("tier repeat: " + label, ReferenceEquals(resolve(item, state, direct), expected));
        }

        object low = Tier(1);
        object middle = Tier(2);
        object high = Tier(3);
        SharedData lowInput = Node();
        SharedData highInput = Node();
        SharedData freeInput = Node();
        SharedData output = Node();
        object ProductionState()
        {
            object state = State();
            Map(state, "DirectTiers")[lowInput] = low;
            Map(state, "DirectTiers")[highInput] = high;
            return state;
        }

        Expect("no runtime keeps direct tier", null, output, low, low);
        Expect("no runtime without direct tier", null, output, null, null);

        object cached = State();
        Map(cached, "ResolvedTiers")[output] = middle;
        Expect("cached tier is stronger than direct", cached, output, low, middle);
        Expect("direct tier is stronger than cached", cached, output, high, high);
        object equalRankDirect = Tier(2);
        Expect("equal ranks keep the direct tier instance", cached, output, equalRankDirect, equalRankDirect);

        object cachedNull = ProductionState();
        Map(cachedNull, "ResolvedTiers")[output] = null;
        Map(cachedNull, "InputPaths")[output] = new List<SharedData[]> { new[] { highInput } };
        Expect("cached null is a resolved result", cachedNull, output, null, null);
        Expect("cached null preserves direct tier", cachedNull, output, low, low);

        object combined = ProductionState();
        Map(combined, "InputPaths")[output] = new List<SharedData[]> { new[] { lowInput, highInput } };
        Expect("one production path requires its strongest ingredient", combined, output, null, high);

        object alternatives = ProductionState();
        Map(alternatives, "InputPaths")[output] = new List<SharedData[]> { new[] { highInput }, new[] { lowInput } };
        Expect("alternative production paths choose the easiest tier", alternatives, output, null, low);
        Expect("direct tier remains a floor over an easier path", alternatives, output, high, high);

        foreach (bool freeFirst in new[] { false, true })
        {
            object freeAlternative = ProductionState();
            Map(freeAlternative, "InputPaths")[output] = freeFirst
                ? new List<SharedData[]> { new[] { freeInput }, new[] { highInput } }
                : new List<SharedData[]> { new[] { highInput }, new[] { freeInput } };
            Expect("unclassified alternative removes inherited tier; freeFirst=" + freeFirst, freeAlternative, output, null, null);
            Expect("unclassified alternative keeps direct floor; freeFirst=" + freeFirst, freeAlternative, output, middle, middle);
        }

        object chained = ProductionState();
        SharedData intermediate = Node();
        Map(chained, "InputPaths")[intermediate] = new List<SharedData[]> { new[] { highInput } };
        Map(chained, "InputPaths")[output] = new List<SharedData[]> { new[] { intermediate } };
        Expect("multiple production steps inherit the requirement", chained, output, null, high);
        Expect("unclassified miss and repeated lookup stay keyless", State(), freeInput, null, null);

        object cycle = State();
        Map(cycle, "InputPaths")[output] = new List<SharedData[]> { new[] { output } };
        Expect("self cycle without a direct requirement terminates", cycle, output, null, null);
        object directCycle = State();
        Map(directCycle, "DirectTiers")[output] = middle;
        Map(directCycle, "InputPaths")[output] = new List<SharedData[]> { new[] { output } };
        Expect("self cycle preserves its direct requirement", directCycle, output, null, middle);

        void ReportCachedAllocations(string label, object state)
        {
            ItemDrop.ItemData item = Item(output);
            for (int index = 0; index < 100; index++) resolve(item, state, null);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int index = 0; index < 1000; index++) resolve(item, state, null);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            System.Console.WriteLine("[INFO] " + label + ": " + allocated + " managed bytes / 1000 warmed calls; host .NET runtime, not Unity profiling");
        }

        ReportCachedAllocations("cached tier", cached);
        ReportCachedAllocations("cached null tier", cachedNull);
    }

    private static Result ApplyTranspiler(MethodInfo target, MethodInfo transpiler)
    {
        DecodedMethod decoded = IlDecoder.Decode(target);
        List<CodeInstruction> before = decoded.Instructions;
        object output = transpiler.Invoke(null, transpiler.GetParameters().Length == 1
            ? new object[] { before } : new object[] { before, target });
        List<CodeInstruction> after = ((IEnumerable<CodeInstruction>)output).ToList();
        EmitAndJit(decoded, after);
        Check("transformed IL re-emitted and JIT-compiled: " + target.DeclaringType.FullName + "." + target.Name, true);
        return new Result(before, after);
    }

    private static void EmitAndJit(DecodedMethod decoded, IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> verificationInstructions = instructions
            .Select(instruction => new CodeInstruction(instruction))
            .ToList();
        Dictionary<MethodBase, DynamicMethod> ecallStubs = new Dictionary<MethodBase, DynamicMethod>();
        foreach (CodeInstruction instruction in verificationInstructions)
        {
            if ((instruction.opcode == OpCodes.Call
                 || instruction.opcode == OpCodes.Callvirt
                 || instruction.opcode == OpCodes.Newobj)
                && instruction.operand is MethodBase called
                && (called.GetMethodImplementationFlags() & MethodImplAttributes.InternalCall) != 0)
            {
                if (!ecallStubs.TryGetValue(called, out DynamicMethod stub))
                {
                    stub = CreateECallStub(called);
                    ecallStubs.Add(called, stub);
                }

                instruction.opcode = OpCodes.Call;
                instruction.operand = stub;
            }
        }

        foreach (CodeInstruction instruction in verificationInstructions)
        {
            foreach (ExceptionBlock block in instruction.blocks.Where(block => block.blockType == ExceptionBlockType.EndExceptionBlock))
            {
                decoded.Generator.EndExceptionBlock();
            }

            foreach (ExceptionBlock block in instruction.blocks.Where(block => block.blockType != ExceptionBlockType.EndExceptionBlock))
            {
                switch (block.blockType)
                {
                    case ExceptionBlockType.BeginExceptionBlock:
                        decoded.Generator.BeginExceptionBlock();
                        break;
                    case ExceptionBlockType.BeginCatchBlock:
                        decoded.Generator.BeginCatchBlock(block.catchType);
                        break;
                    case ExceptionBlockType.BeginExceptFilterBlock:
                        decoded.Generator.BeginExceptFilterBlock();
                        break;
                    case ExceptionBlockType.BeginFaultBlock:
                        decoded.Generator.BeginFaultBlock();
                        break;
                    case ExceptionBlockType.BeginFinallyBlock:
                        decoded.Generator.BeginFinallyBlock();
                        break;
                    default:
                        throw new NotSupportedException("Unsupported exception block " + block.blockType);
                }
            }

            foreach (Label label in instruction.labels)
            {
                decoded.Generator.MarkLabel(label);
            }

            Emit(decoded.Generator, instruction.opcode, instruction.operand);
        }

        Type[] delegateSignature = decoded.Parameters.Concat(new[] { decoded.Target.ReturnType }).ToArray();
        Delegate compiled = decoded.Method.CreateDelegate(Expression.GetDelegateType(delegateSignature));
        RuntimeHelpers.PrepareDelegate(compiled);
    }

    private static DynamicMethod CreateECallStub(MethodBase called)
    {
        Type returnType;
        Type[] parameters;
        if (called is MethodInfo method)
        {
            returnType = method.ReturnType;
            parameters = (method.IsStatic ? Array.Empty<Type>() : new[] { method.DeclaringType })
                .Concat(method.GetParameters().Select(parameter => parameter.ParameterType))
                .ToArray();
        }
        else if (called is ConstructorInfo constructor)
        {
            returnType = constructor.DeclaringType;
            parameters = constructor.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
        }
        else
        {
            throw new NotSupportedException("Unsupported ECall member " + called);
        }

        DynamicMethod stub = new DynamicMethod(
            "YNW_ECallStub_" + called.DeclaringType.Name + "_" + called.Name,
            returnType,
            parameters,
            typeof(Program).Module,
            true);
        ILGenerator il = stub.GetILGenerator();
        if (returnType != typeof(void))
        {
            if (returnType.IsValueType)
            {
                LocalBuilder value = il.DeclareLocal(returnType);
                il.Emit(OpCodes.Ldloca, value);
                il.Emit(OpCodes.Initobj, returnType);
                il.Emit(OpCodes.Ldloc, value);
            }
            else
            {
                il.Emit(OpCodes.Ldnull);
            }
        }

        il.Emit(OpCodes.Ret);
        return stub;
    }

    private static void Emit(ILGenerator generator, OpCode opcode, object operand)
    {
        if (operand == null) { generator.Emit(opcode); return; }
        if (operand is Label label)
        {
            // Re-emission can expand local loads and calls beyond a short branch's range.
            if (opcode.OperandType == OperandType.ShortInlineBrTarget)
            {
                string longName = opcode.Name.Substring(0, opcode.Name.Length - 2);
                opcode = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
                    .Where(field => field.FieldType == typeof(OpCode))
                    .Select(field => (OpCode)field.GetValue(null)).Single(code => code.Name == longName);
            }
            generator.Emit(opcode, label);
            return;
        }
        if (operand is Label[] labels) { generator.Emit(opcode, labels); return; }
        if (operand is LocalBuilder local) { generator.Emit(opcode, local); return; }
        if (operand is string text) { generator.Emit(opcode, text); return; }
        if (operand is sbyte signedByte) { generator.Emit(opcode, signedByte); return; }
        if (operand is byte unsignedByte) { generator.Emit(opcode, unsignedByte); return; }
        if (operand is short shortValue) { generator.Emit(opcode, shortValue); return; }
        if (operand is int intValue) { generator.Emit(opcode, intValue); return; }
        if (operand is long longValue) { generator.Emit(opcode, longValue); return; }
        if (operand is float floatValue) { generator.Emit(opcode, floatValue); return; }
        if (operand is double doubleValue) { generator.Emit(opcode, doubleValue); return; }
        if (operand is FieldInfo field) { generator.Emit(opcode, field); return; }
        if (operand is MethodInfo method) { generator.Emit(opcode, method); return; }
        if (operand is ConstructorInfo constructor) { generator.Emit(opcode, constructor); return; }
        if (operand is Type type) { generator.Emit(opcode, type); return; }
        throw new NotSupportedException("Unsupported operand " + operand.GetType().FullName + " for " + opcode);
    }

    private static int CountCall(IEnumerable<CodeInstruction> instructions, MethodBase method)
    {
        return instructions.Count(instruction => instruction.operand is MethodBase candidate && candidate == method);
    }

    private static int CountDeathQueuePatterns(
        IReadOnlyList<CodeInstruction> codes,
        FieldInfo queue,
        FieldInfo defeatKey,
        MethodInfo listAdd)
    {
        int count = 0;
        for (int i = 0; i <= codes.Count - 4; i++)
        {
            if (codes[i].opcode == OpCodes.Ldsfld
                && Equals(codes[i].operand, queue)
                && codes[i + 1].opcode == OpCodes.Ldarg_0
                && codes[i + 2].opcode == OpCodes.Ldfld
                && Equals(codes[i + 2].operand, defeatKey)
                && codes[i + 3].Calls(listAdd))
            {
                count++;
            }
        }

        return count;
    }

    private static MethodInfo ExactMethod(Type type, string name, params Type[] parameters)
    {
        MethodInfo method = type.GetMethod(name, All, null, parameters, null);
        if (method == null)
        {
            throw new MissingMethodException(type.FullName, name + "(" + string.Join(",", parameters.Select(item => item.FullName)) + ")");
        }

        return method;
    }

    private static void Check(string label, bool passed)
    {
        System.Console.WriteLine((passed ? "[PASS] " : "[FAIL] ") + label);
        if (!passed)
        {
            throw new InvalidOperationException(label);
        }
    }

    private static Assembly ResolveAssembly(object sender, ResolveEventArgs args)
    {
        string simpleName = new AssemblyName(args.Name).Name;
        if (simpleName == "0Harmony")
        {
            return typeof(Harmony).Assembly;
        }

        string fileName = simpleName + ".dll";
        foreach (string directory in SearchDirectories)
        {
            string candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
            {
                return Assembly.LoadFrom(candidate);
            }
        }

        return null;
    }

    private sealed class DecodedMethod
    {
        internal DecodedMethod(
            MethodInfo target,
            DynamicMethod method,
            ILGenerator generator,
            Type[] parameters,
            List<CodeInstruction> instructions)
        {
            Target = target;
            Method = method;
            Generator = generator;
            Parameters = parameters;
            Instructions = instructions;
        }

        internal MethodInfo Target { get; }
        internal DynamicMethod Method { get; }
        internal ILGenerator Generator { get; }
        internal Type[] Parameters { get; }
        internal List<CodeInstruction> Instructions { get; }
    }

    private static class IlDecoder
    {
        private static readonly Dictionary<ushort, OpCode> Opcodes = typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.FieldType == typeof(OpCode))
            .Select(field => (OpCode)field.GetValue(null))
            .ToDictionary(opcode => unchecked((ushort)opcode.Value));

        internal static DecodedMethod Decode(MethodInfo target)
        {
            MethodBody body = target.GetMethodBody() ?? throw new InvalidOperationException("No method body for " + target);
            byte[] il = body.GetILAsByteArray();
            Type[] parameters = (target.IsStatic ? Array.Empty<Type>() : new[] { target.DeclaringType })
                .Concat(target.GetParameters().Select(parameter => parameter.ParameterType))
                .ToArray();
            DynamicMethod dynamicMethod = new DynamicMethod(
                "YNW_Verify_" + target.DeclaringType.Name + "_" + target.Name,
                target.ReturnType,
                parameters,
                target.Module,
                true)
            {
                InitLocals = body.InitLocals
            };
            ILGenerator generator = dynamicMethod.GetILGenerator();
            LocalBuilder[] locals = body.LocalVariables
                .Select(local => generator.DeclareLocal(local.LocalType, local.IsPinned))
                .ToArray();

            List<RawInstruction> raw = ReadRaw(target, il, locals);
            HashSet<int> targetOffsets = new HashSet<int>();
            foreach (RawInstruction instruction in raw)
            {
                if (instruction.Operand is BranchTarget branch)
                {
                    targetOffsets.Add(branch.Offset);
                }
                else if (instruction.Operand is SwitchTargets branches)
                {
                    foreach (int offset in branches.Offsets) targetOffsets.Add(offset);
                }
            }

            foreach (ExceptionHandlingClause clause in body.ExceptionHandlingClauses)
            {
                targetOffsets.Add(clause.TryOffset);
                targetOffsets.Add(clause.HandlerOffset);
                targetOffsets.Add(clause.HandlerOffset + clause.HandlerLength);
                if (clause.Flags == ExceptionHandlingClauseOptions.Filter)
                {
                    targetOffsets.Add(clause.FilterOffset);
                }
            }

            if ((targetOffsets.Contains(il.Length) || body.ExceptionHandlingClauses.Cast<ExceptionHandlingClause>()
                    .Any(clause => clause.HandlerOffset + clause.HandlerLength == il.Length))
                && raw.All(instruction => instruction.Offset != il.Length))
            {
                raw.Add(new RawInstruction(il.Length, OpCodes.Nop, null));
            }

            Dictionary<int, Label> labels = targetOffsets.ToDictionary(offset => offset, _ => generator.DefineLabel());
            List<CodeInstruction> codes = raw.Select(instruction =>
            {
                object operand = instruction.Operand;
                if (operand is BranchTarget branch) operand = labels[branch.Offset];
                else if (operand is SwitchTargets branches) operand = branches.Offsets.Select(offset => labels[offset]).ToArray();
                CodeInstruction code = new CodeInstruction(instruction.Opcode, operand);
                if (labels.TryGetValue(instruction.Offset, out Label label)) code.labels.Add(label);
                return code;
            }).ToList();
            Dictionary<int, CodeInstruction> byOffset = raw
                .Select((instruction, index) => new { instruction.Offset, Code = codes[index] })
                .ToDictionary(entry => entry.Offset, entry => entry.Code);

            foreach (IGrouping<(int TryOffset, int TryLength), ExceptionHandlingClause> group in
                     body.ExceptionHandlingClauses.Cast<ExceptionHandlingClause>()
                         .GroupBy(clause => (clause.TryOffset, clause.TryLength)))
            {
                byOffset[group.Key.TryOffset].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
                foreach (ExceptionHandlingClause clause in group.OrderBy(clause => clause.HandlerOffset))
                {
                    switch (clause.Flags)
                    {
                        case ExceptionHandlingClauseOptions.Clause:
                            byOffset[clause.HandlerOffset].blocks.Add(
                                new ExceptionBlock(ExceptionBlockType.BeginCatchBlock, clause.CatchType));
                            break;
                        case ExceptionHandlingClauseOptions.Finally:
                            byOffset[clause.HandlerOffset].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginFinallyBlock));
                            break;
                        case ExceptionHandlingClauseOptions.Fault:
                            byOffset[clause.HandlerOffset].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginFaultBlock));
                            break;
                        case ExceptionHandlingClauseOptions.Filter:
                            byOffset[clause.FilterOffset].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptFilterBlock));
                            byOffset[clause.HandlerOffset].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginCatchBlock));
                            break;
                        default:
                            throw new NotSupportedException("Unsupported exception clause " + clause.Flags);
                    }
                }

                int end = group.Max(clause => clause.HandlerOffset + clause.HandlerLength);
                byOffset[end].blocks.Add(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock));
            }

            return new DecodedMethod(target, dynamicMethod, generator, parameters, codes);
        }

        private static List<RawInstruction> ReadRaw(MethodInfo method, byte[] bytes, LocalBuilder[] locals)
        {
            List<RawInstruction> result = new List<RawInstruction>();
            Module module = method.Module;
            Type[] typeArguments = method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
            Type[] methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
            int position = 0;
            while (position < bytes.Length)
            {
                int offset = position;
                byte first = bytes[position++];
                ushort value = first == 0xfe ? (ushort)(0xfe00 | bytes[position++]) : first;
                if (!Opcodes.TryGetValue(value, out OpCode opcode))
                {
                    throw new InvalidOperationException("Unknown opcode 0x" + value.ToString("X4") + " at " + offset);
                }

                object operand;
                switch (opcode.OperandType)
                {
                    case OperandType.InlineNone:
                        operand = null;
                        break;
                    case OperandType.ShortInlineI:
                        operand = opcode == OpCodes.Unaligned
                            ? (object)bytes[position++]
                            : unchecked((sbyte)bytes[position++]);
                        break;
                    case OperandType.InlineI:
                        operand = ReadInt32(bytes, ref position);
                        break;
                    case OperandType.InlineI8:
                        operand = ReadInt64(bytes, ref position);
                        break;
                    case OperandType.ShortInlineR:
                        operand = ReadSingle(bytes, ref position);
                        break;
                    case OperandType.InlineR:
                        operand = ReadDouble(bytes, ref position);
                        break;
                    case OperandType.ShortInlineBrTarget:
                    {
                        int delta = unchecked((sbyte)bytes[position++]);
                        operand = new BranchTarget(position + delta);
                        break;
                    }
                    case OperandType.InlineBrTarget:
                    {
                        int delta = ReadInt32(bytes, ref position);
                        operand = new BranchTarget(position + delta);
                        break;
                    }
                    case OperandType.InlineSwitch:
                    {
                        int count = ReadInt32(bytes, ref position);
                        int[] deltas = new int[count];
                        for (int i = 0; i < count; i++) deltas[i] = ReadInt32(bytes, ref position);
                        int baseOffset = position;
                        operand = new SwitchTargets(deltas.Select(delta => baseOffset + delta).ToArray());
                        break;
                    }
                    case OperandType.InlineString:
                        operand = module.ResolveString(ReadInt32(bytes, ref position));
                        break;
                    case OperandType.InlineField:
                        operand = module.ResolveField(ReadInt32(bytes, ref position), typeArguments, methodArguments);
                        break;
                    case OperandType.InlineMethod:
                        operand = module.ResolveMethod(ReadInt32(bytes, ref position), typeArguments, methodArguments);
                        break;
                    case OperandType.InlineType:
                        operand = module.ResolveType(ReadInt32(bytes, ref position), typeArguments, methodArguments);
                        break;
                    case OperandType.InlineTok:
                        operand = module.ResolveMember(ReadInt32(bytes, ref position), typeArguments, methodArguments);
                        break;
                    case OperandType.InlineSig:
                        throw new NotSupportedException("InlineSig/calli is not supported by the verification decoder");
                    case OperandType.ShortInlineVar:
                    {
                        byte index = bytes[position++];
                        operand = IsLocalOpcode(opcode) ? (object)locals[index] : (short)index;
                        break;
                    }
                    case OperandType.InlineVar:
                    {
                        ushort index = ReadUInt16(bytes, ref position);
                        operand = IsLocalOpcode(opcode) ? (object)locals[index] : unchecked((short)index);
                        break;
                    }
                    default:
                        throw new NotSupportedException("Unsupported operand type " + opcode.OperandType);
                }

                result.Add(new RawInstruction(offset, opcode, operand));
            }

            return result;
        }

        private static bool IsLocalOpcode(OpCode opcode)
        {
            return opcode.Name.Contains("loc");
        }

        private static ushort ReadUInt16(byte[] bytes, ref int position)
        {
            ushort value = BitConverter.ToUInt16(bytes, position);
            position += 2;
            return value;
        }

        private static int ReadInt32(byte[] bytes, ref int position)
        {
            int value = BitConverter.ToInt32(bytes, position);
            position += 4;
            return value;
        }

        private static long ReadInt64(byte[] bytes, ref int position)
        {
            long value = BitConverter.ToInt64(bytes, position);
            position += 8;
            return value;
        }

        private static float ReadSingle(byte[] bytes, ref int position)
        {
            float value = BitConverter.ToSingle(bytes, position);
            position += 4;
            return value;
        }

        private static double ReadDouble(byte[] bytes, ref int position)
        {
            double value = BitConverter.ToDouble(bytes, position);
            position += 8;
            return value;
        }

        private sealed class RawInstruction
        {
            internal RawInstruction(int offset, OpCode opcode, object operand)
            {
                Offset = offset;
                Opcode = opcode;
                Operand = operand;
            }

            internal int Offset { get; }
            internal OpCode Opcode { get; }
            internal object Operand { get; }
        }

        private sealed class BranchTarget
        {
            internal BranchTarget(int offset) { Offset = offset; }
            internal int Offset { get; }
        }

        private sealed class SwitchTargets
        {
            internal SwitchTargets(int[] offsets) { Offsets = offsets; }
            internal int[] Offsets { get; }
        }
    }

    private sealed class Result
    {
        internal Result(List<CodeInstruction> before, List<CodeInstruction> after)
        {
            Before = before;
            After = after;
        }

        internal List<CodeInstruction> Before { get; }
        internal List<CodeInstruction> After { get; }
    }
}
