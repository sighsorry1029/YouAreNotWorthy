using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace YouAreNotWorthy;

internal static class PoVShops
{
    private const string Namespace = "PassiveTree.Encounters.";

    internal static void Install(Harmony harmony, Assembly pov)
    {
        Type merchants = pov.GetType(Namespace + "Merchants", true)!;
        Type sigrid = pov.GetType(Namespace + "Sigrid", true)!;
        Type op = pov.GetType(Namespace + "EncounterDesk+Op", true)!;
        Type result = pov.GetType(Namespace + "EncounterDesk+Code", true)!;
        MethodInfo ask = Require(merchants, "OnAsk", typeof(void), typeof(long), typeof(ZPackage));
        MethodInfo serve = Require(sigrid, "Serve", result, typeof(ZDO), op,
            typeof(int).MakeByRefType(), typeof(long), typeof(long));
        harmony.Patch(ask, transpiler: new HarmonyMethod(typeof(PoVShops), nameof(CheckFind)));
        harmony.Patch(serve, transpiler: new HarmonyMethod(typeof(PoVShops), nameof(CheckSigrid)));
    }

    // Both shops already reject an empty slot before reserving it. Extend that check
    // only for new purchases, leaving pending deliveries, acknowledgements and refunds intact.
    private static bool Available(ItemDrop.ItemData? item, long sender, long playerId) =>
        item != null && PoVCompatibility.CanBuy(sender, playerId, item);

    internal static IEnumerable<CodeInstruction> CheckFind(
        IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase original)
    {
        List<CodeInstruction> code = instructions.ToList();
        Type merchants = original.DeclaringType!;
        Type finds = merchants.Assembly.GetType(Namespace + "Finds", true)!;
        Type op = merchants.Assembly.GetType(Namespace + "Merchants+Op", true)!;
        Type entry = merchants.Assembly.GetType(Namespace + "Merchants+Entry", true)!;
        Type result = merchants.Assembly.GetType(Namespace + "Merchants+Code", true)!;
        Type ledger = typeof(List<>).MakeGenericType(entry);
        (int start, int end) = BuyCase(code, op, "Find", "Gamble");
        MethodInfo reply = Require(merchants, "Reply", typeof(void), typeof(long), typeof(ZDO),
            op, typeof(string), result, ledger);
        int read = SingleCall(code, 0, start, AccessTools.DeclaredMethod(typeof(ZPackage), "ReadLong", Type.EmptyTypes));
        int stock = SingleCall(code, start, end, Require(finds, "Items", typeof(List<string>), typeof(ZDO)));
        int unpack = SingleCall(code, start, end, Require(merchants, "Unpack", typeof(ItemDrop.ItemData), typeof(string)));
        int sold = SingleCall(code, start, end, Require(finds, "SetSold", typeof(void), typeof(ZDO), typeof(string[])));
        int save = SingleCall(code, start, end, Require(merchants, "SaveLedger", typeof(void), typeof(ZDO), ledger));
        int replay = SingleCall(code, start, stock, reply);
        int buyer = code.FindIndex(unpack, end - unpack, i => i.opcode == OpCodes.Stfld &&
            i.operand is FieldInfo f && f.DeclaringType == entry && f.Name == "Player" && f.FieldType == typeof(long));

        // The RPC reads the character ID once, then captures it in a compiler-generated
        // closure. Copy the value on the stack without depending on that closure's name.
        if (read < 1 || !code[read - 1].IsLdarg(1) || code[read + 1].opcode != OpCodes.Stfld ||
            code[read + 1].operand is not FieldInfo player || player.FieldType != typeof(long) ||
            !(stock < unpack && unpack < buyer && buyer < sold && sold < save) ||
            code[buyer - 1].opcode != OpCodes.Ldfld || !Equals(code[buyer - 1].operand, player) ||
            (code[replay + 1].opcode != OpCodes.Leave && code[replay + 1].opcode != OpCodes.Leave_S) ||
            !code[unpack - 1].Calls(typeof(List<string>).GetProperty("Item")!.GetGetMethod()!) ||
            !code[unpack + 1].IsStloc() || !code[unpack + 2].IsLdloc() ||
            !Equals(code[unpack + 1].operand, code[unpack + 2].operand))
            throw new InvalidOperationException("Unknown PoV Merchants.Find transaction.");

        int check = unpack + 3;
        int accept = Accepted(code, check);
        if (accept >= buyer || !code[accept - 2].Calls(reply) ||
            (code[accept - 1].opcode != OpCodes.Leave && code[accept - 1].opcode != OpCodes.Leave_S) ||
            !code[accept - 4].LoadsConstant(Value(result, "Error")))
            throw new InvalidOperationException("Unknown PoV Merchants.Find rejection.");

        LocalBuilder playerId = generator.DeclareLocal(typeof(long));
        code.InsertRange(check, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldloc, playerId),
            CodeInstruction.Call(typeof(PoVShops), nameof(Available))
        });
        code.InsertRange(read + 1, new[] { new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, playerId) });
        return code;
    }

    internal static IEnumerable<CodeInstruction> CheckSigrid(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        List<CodeInstruction> code = instructions.ToList();
        Type sigrid = original.DeclaringType!;
        Type op = original.GetParameters()[1].ParameterType;
        Type result = ((MethodInfo)original).ReturnType;
        (int start, int end) = BuyCase(code, op, "Buy", "Buy");
        // The last two parameters are both Int64. Verify which one is used to form
        // the reservation and which is passed to the peer position check.
        Type world = sigrid.Assembly.GetType(Namespace + "EncounterWorld", true)!;
        int sold = SingleCall(code, 0, start, Require(sigrid, "ReadSold", typeof(string[]), typeof(ZDO)));
        int stock = SingleCall(code, start, end, Require(sigrid, "ReadStock", typeof(List<ItemDrop.ItemData>), typeof(ZDO)));
        int peer = SingleCall(code, start, end, Require(world, "PeerPos", typeof(bool), typeof(long),
            typeof(UnityEngine.Vector3).MakeByRefType()));
        int check = stock + 4;
        int accept = Accepted(code, check);
        int reserve = code.FindIndex(start, end - start, i => i.opcode == OpCodes.Stelem_Ref);
        int retry = code.FindIndex(start, stock - start, i => i.opcode == OpCodes.Ret);
        if (!code[sold + 3].IsLdarga(3) || !code[peer - 2].IsLdarg(4) ||
            retry <= start || !code[retry - 1].LoadsConstant(Value(result, "Ok")) ||
            !code[stock - 1].IsLdarg(0) || !code[stock + 1].IsLdarg(2) || code[stock + 2].opcode != OpCodes.Ldind_I4 ||
            !code[stock + 3].Calls(typeof(List<ItemDrop.ItemData>).GetProperty("Item")!.GetGetMethod()!) ||
            accept != check + 3 || !code[check + 1].LoadsConstant(Value(result, "No")) ||
            code[check + 2].opcode != OpCodes.Ret || accept >= peer || peer >= reserve ||
            !code.Skip(end).Any(i => i.opcode == OpCodes.Ldstr && Equals(i.operand, "pt.sig.sold")))
            throw new InvalidOperationException("Unknown PoV Sigrid.Buy reservation.");

        code.InsertRange(check, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_S, (byte)4),
            new CodeInstruction(OpCodes.Ldarg_3),
            CodeInstruction.Call(typeof(PoVShops), nameof(Available))
        });
        return code;
    }

    private static MethodInfo Require(Type type, string name, Type result, params Type[] args)
    {
        MethodInfo? method = type.GetMethod(name, BindingFlags.Static | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly | BindingFlags.ExactBinding, null, args, null);
        if (method == null || method.ReturnType != result)
            throw new MissingMethodException(type.FullName, name);
        return method;
    }

    private static int SingleCall(List<CodeInstruction> code, int start, int end, MethodInfo method)
    {
        int index = code.FindIndex(start, end - start, i => i.Calls(method));
        if (index < 0 || code.FindIndex(index + 1, end - index - 1, i => i.Calls(method)) >= 0)
            throw new InvalidOperationException($"Expected one call to {method.DeclaringType}.{method.Name} in PoV shop.");
        return index;
    }

    private static int Value(Type type, string name) => (int)Enum.Parse(type, name);

    private static (int Start, int End) BuyCase(List<CodeInstruction> code, Type op, string name, string first)
    {
        int dispatch = code.FindIndex(i => i.opcode == OpCodes.Switch);
        int offset = Value(op, first);
        int slot = Value(op, name) - offset;
        if (dispatch < 2 || !code[dispatch - 2].LoadsConstant(offset) || code[dispatch - 1].opcode != OpCodes.Sub ||
            code[dispatch].operand is not Label[] targets || slot < 0 || slot + 1 >= targets.Length)
            throw new InvalidOperationException($"Unknown PoV {op}.{name} dispatch.");
        int start = code.FindIndex(i => i.labels.Contains(targets[slot]));
        int end = code.FindIndex(i => i.labels.Contains(targets[slot + 1]));
        if (start <= dispatch || end <= start)
            throw new InvalidOperationException($"Unknown PoV {op}.{name} case.");
        return (start, end);
    }

    private static int Accepted(List<CodeInstruction> code, int check)
    {
        CodeInstruction branch = code[check];
        if ((branch.opcode != OpCodes.Brtrue && branch.opcode != OpCodes.Brtrue_S) ||
            branch.labels.Count != 0 || branch.operand is not Label target)
            throw new InvalidOperationException("Unknown PoV shop item check.");
        int accept = code.FindIndex(i => i.labels.Contains(target));
        if (accept <= check)
            throw new InvalidOperationException("Missing PoV shop item acceptance path.");
        return accept;
    }
}
