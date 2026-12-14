using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace YouAreNotWorthy;

internal static class PoVShopDisplay
{
    private static readonly ConditionalWeakTable<object, string> LockedPrices = new();
    private static FieldInfo _item = null!, _sold = null!, _price = null!, _button = null!;
    private static MethodInfo _roomView = null!, _sigridStock = null!, _sigridZdo = null!;
    private static FieldInfo _roomItems = null!, _sigridSlots = null!;
    private static Func<ZDO, string[]> _readSold = null!;

    internal static void Install(Harmony harmony, Assembly pov)
    {
        const string encounters = "PassiveTree.Encounters.";
        const string maps = encounters + "HallMaps.";
        Type row = pov.GetType(maps + "ShopRow", true)!;
        Type rooms = pov.GetType(maps + "HallMapShopWindow+RoomShop", true)!;
        Type view = pov.GetType(maps + "HallMapShop+View", true)!;
        Type sigrid = pov.GetType(encounters + "Sigrid", true)!;
        Type shop = pov.GetType(encounters + "Sigrid+Shop", true)!;
        Type rows = typeof(List<>).MakeGenericType(row);
        _item = Field(row, "Item", typeof(ItemDrop.ItemData));
        _sold = Field(row, "Sold", typeof(bool));
        _price = Field(row, "Price", typeof(string));
        _button = Field(row, "Button", typeof(string));
        _roomItems = Field(view, "Items", typeof(List<ItemDrop.ItemData>));
        _sigridSlots = Field(shop, "at", typeof(List<int>));
        _roomView = Method(rooms, "get_V", view);
        _sigridZdo = Method(shop, "get_Z", typeof(ZDO));
        _sigridStock = Method(sigrid, "Stock", typeof(List<ItemDrop.ItemData>));
        MethodInfo readSold = AccessTools.DeclaredMethod(sigrid, "ReadSold", new[] { typeof(ZDO) });
        if (readSold == null || !readSold.IsStatic || readSold.ReturnType != typeof(string[]))
            throw new MissingMethodException(sigrid.FullName, "ReadSold");
        _readSold = (Func<ZDO, string[]>)readSold.CreateDelegate(typeof(Func<ZDO, string[]>));

        MethodInfo roomRows = Method(rooms, "Rows", rows);
        MethodInfo roomBuy = Method(rooms, "Buy", typeof(void), typeof(int), typeof(Action<string, bool>));
        MethodInfo sigRows = Method(shop, "Rows", rows);
        MethodInfo sigBuy = Method(sigrid, "Buy", typeof(void), typeof(int));
        MethodInfo sigSelect = Method(shop, "Buy", typeof(void), typeof(int), typeof(Action<string, bool>));
        MethodInfo complete = Method(sigrid, "Complete", typeof(void), typeof(int));
        // Only the temporary presentation rows may be changed. A reservation is
        // completed by Sigrid.Complete, separately from a new Sigrid.Buy request.
        CheckRows(roomRows, _roomView, _roomItems);
        CheckRows(sigRows, readSold, _sigridSlots);
        var select = PatchProcessor.GetCurrentInstructions(sigSelect);
        if (!select.Any(i => i.Calls(complete)) || !select.Any(i => i.Calls(sigBuy))
            || !select.Any(i => i.Calls(readSold)) || !select.Any(i => i.LoadsField(_sigridSlots))
            || !PatchProcessor.GetCurrentInstructions(roomBuy).Any(i => i.Calls(_roomView))
            || !PatchProcessor.GetCurrentInstructions(sigBuy).Any(i => i.Calls(_sigridStock)))
            throw new InvalidOperationException("PoV shop purchase or reservation contract changed.");

        MethodInfo draw = AccessTools.DeclaredMethod(rooms.DeclaringType, "Draw", Type.EmptyTypes);
        if (draw == null || !draw.IsStatic || draw.ReturnType != typeof(void))
            throw new MissingMethodException(rooms.DeclaringType?.FullName, "Draw");
        harmony.Patch(draw, transpiler: new HarmonyMethod(typeof(PoVShopDisplay), nameof(SoldLabel)));
        var display = new HarmonyMethod(typeof(PoVShopDisplay), nameof(LockRows));
        harmony.Patch(roomRows, postfix: display);
        harmony.Patch(sigRows, postfix: display);
        harmony.Patch(roomBuy, prefix: new HarmonyMethod(typeof(PoVShopDisplay), nameof(BuyRoom)));
        harmony.Patch(sigBuy, prefix: new HarmonyMethod(typeof(PoVShopDisplay), nameof(BuySigrid)));
    }

    private static MethodInfo Method(Type type, string name, Type result, params Type[] args)
    {
        MethodInfo method = AccessTools.DeclaredMethod(type, name, args);
        if (method == null || method.IsStatic || method.ReturnType != result)
            throw new MissingMethodException(type.FullName, name);
        return method;
    }

    private static FieldInfo Field(Type type, string name, Type expected)
    {
        FieldInfo field = AccessTools.DeclaredField(type, name);
        if (field == null || field.IsStatic || field.FieldType != expected)
            throw new MissingFieldException(type.FullName, name);
        return field;
    }

    private static void CheckRows(MethodInfo rows, MethodInfo read, FieldInfo slots)
    {
        var code = PatchProcessor.GetCurrentInstructions(rows);
        if (!code.Any(i => i.Calls(read)) || !code.Any(i => i.LoadsField(slots))
            || code.Count(i => i.opcode == OpCodes.Newobj && (i.operand as ConstructorInfo)?.DeclaringType == _item.DeclaringType) != 1
            || code.Count(i => i.opcode == OpCodes.Stfld && Equals(i.operand, _item)) != 1
            || code.Count(i => i.opcode == OpCodes.Stfld && Equals(i.operand, _sold)) != 1)
            throw new InvalidOperationException($"PoV {rows.DeclaringType} row contract changed.");
    }

    private static void LockRows(object __instance, IList __result)
    {
        // Sigrid filters some gear and maps the visible rows back to stock slots.
        // Keep both indices intact. Never write to the shared stock or sold flags.
        for (int i = 0; i < __result.Count; ++i)
        {
            object row = __result[i];
            if ((bool)_sold.GetValue(row) || _item.GetValue(row) is not ItemDrop.ItemData item
                || PoVCompatibility.CanBuyLocal(item) || Reserved(__instance, i))
                continue;

            bool korean = string.Equals(RequirementTranslations.GetSelectedLanguage(), "Korean",
                StringComparison.OrdinalIgnoreCase);
            _sold.SetValue(row, true);
            LockedPrices.Add(row, korean ? "<color=#e0a060>잠김</color>" : "<color=#e0a060>Locked</color>");
            _button.SetValue(row, korean ? "보스 처치 필요" : "Defeat the boss first");
        }
    }

    // The regular price branch jumps straight to set_text. Only the sold label
    // passes through our lookup, and the temporary row owns the lock's lifetime.
    private static IEnumerable<CodeInstruction> SoldLabel(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int key = code.FindIndex(i => i.opcode == OpCodes.Ldstr && Equals(i.operand, "enc.hmap.shop-sold"));
        if (key < 7 || key + 5 >= code.Count || code.FindLastIndex(i =>
                i.opcode == OpCodes.Ldstr && Equals(i.operand, "enc.hmap.shop-sold")) != key
            || !code[key - 7].IsLdloc() || !code[key - 6].LoadsField(_sold)
            || (code[key - 5].opcode != OpCodes.Brtrue && code[key - 5].opcode != OpCodes.Brtrue_S)
            || code[key - 5].operand is not Label sold || !code[key - 1].labels.Contains(sold)
            || code[key - 4].opcode != code[key - 7].opcode || !Equals(code[key - 4].operand, code[key - 7].operand)
            || !code[key - 3].LoadsField(_price)
            || (code[key - 2].opcode != OpCodes.Br && code[key - 2].opcode != OpCodes.Br_S)
            || code[key - 2].operand is not Label end || !code[key + 5].labels.Contains(end)
            || !code[key + 4].Calls(typeof(string).GetMethod(nameof(string.Concat),
                new[] { typeof(string), typeof(string), typeof(string) })!)
            || code[key + 5].operand is not MethodInfo setter || setter.Name != "set_text")
            throw new InvalidOperationException("PoV shop sold label contract changed.");

        var row = code[key - 7];
        code.Insert(key + 5, new CodeInstruction(row.opcode, row.operand));
        code.Insert(key + 6, CodeInstruction.Call(typeof(PoVShopDisplay), nameof(PriceText)));
        return code;
    }

    private static string PriceText(string original, object row) =>
        LockedPrices.TryGetValue(row, out string label) ? label : original;

    private static bool Reserved(object shop, int index)
    {
        if (shop.GetType() != _sigridSlots.DeclaringType || !Player.m_localPlayer
            || _sigridZdo.Invoke(shop, null) is not ZDO zdo)
            return false;
        var slots = (List<int>)_sigridSlots.GetValue(shop);
        string[] sold = _readSold(zdo);
        return index < slots.Count && (uint)slots[index] < (uint)sold.Length
            && sold[slots[index]] == "r" + Player.m_localPlayer.GetPlayerID();
    }

    private static bool BuyRoom(object __instance, int __0)
    {
        object? view = _roomView.Invoke(__instance, null);
        return view != null && Allowed(_roomItems.GetValue(view), __0);
    }

    private static bool BuySigrid(object __instance, int __0) =>
        Allowed(_sigridStock.Invoke(__instance, null), __0);

    private static bool Allowed(object? items, int slot) =>
        items is List<ItemDrop.ItemData> stock && (uint)slot < (uint)stock.Count
        && stock[slot] != null && PoVCompatibility.CanBuyLocal(stock[slot]);
}
