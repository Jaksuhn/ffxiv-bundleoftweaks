using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System.Threading.Tasks;
using static ComplexTweaks.Tasks.SpendNuts.NutShopPlanner;

namespace ComplexTweaks.Tasks.SpendNuts;

[RunnableTask]
[Requires(Ipc.Navmesh | Ipc.AutoRetainer | Ipc.Lifestream)]
public sealed class SpendNuts : TaskBase {
    protected override async Task Execute() {
        using var scope = BeginScope(nameof(SpendNuts));
        var offers = GetOffers();
        ErrorIf(offers.Count == 0, "No items to buy found. What?");

        Offer? chosen = null;
        Vendor? vendor = null;
        foreach (var offer in offers) {
            if (GetVendors(offer).FirstOrDefault() is { NpcId: not 0 } v) {
                (chosen, vendor) = (offer, v);
                break;
            }
        }
        ErrorIf(chosen is null || vendor is null, "No vendor found for any nut offer");
        var (o, npc) = (chosen!.Value, vendor!.Value);

        Log($"Buying {o.ItemName} ({o.Cost} nuts, {o.Seals} seals) from {npc.NpcName} [{npc.TerritoryId}] {npc.Position}");
        await BuyAll(o, npc);
        await DeliverToGc();
    }

    private async Task BuyAll(Offer offer, Vendor npc) {
        using var scope = BeginScope(nameof(BuyAll));
        if (NutCount() < offer.Cost || InventoryManager.GetEmptySlots() == 0) {
            IChatGui.Get().Print($"[SpendNuts] Lack of nuts or space");
            return;
        }

        Status = $"Going to {npc.NpcName}";
        await MoveTo(npc.TerritoryId, npc.Position, MovementConfig.GroundMove.WithTolerance(3f));
        var obj = IObjectTable.Get().FirstOrDefault(o => o.BaseId == npc.NpcId && o.IsTargetable);
        ErrorIf(obj is null, $"{npc.NpcName} not found near {npc.Position}");

        await InteractWith(obj!, () => AtkUnitBase.IsAddonReady("ShopExchangeCurrency") || AtkUnitBase.IsAddonReady("SelectIconString") || AtkUnitBase.IsAddonReady("SelectString"), skip: UiSkipOptions.Talk);
        foreach (var entry in npc.MenuPath) {
            if (AtkUnitBase.IsAddonReady("ShopExchangeCurrency"))
                break;
            await WaitUntil(() => AtkUnitBase.IsAddonReady("SelectIconString") || AtkUnitBase.IsAddonReady("SelectString"), "WaitForMenu", timeout: TimeSpan.FromSeconds(5));
            SelectMenuEntry(entry);
            await WaitUntil(() => AtkUnitBase.IsAddonReady("ShopExchangeCurrency") || AtkUnitBase.IsAddonReady("SelectIconString") || AtkUnitBase.IsAddonReady("SelectString"), "WaitForMenuResult", timeout: TimeSpan.FromSeconds(5));
        }
        await WaitUntil(() => AtkUnitBase.IsAddonReady("ShopExchangeCurrency"), "WaitForShop", timeout: TimeSpan.FromSeconds(5));

        var maxPerPurchase = Math.Max(1u, Sheets.Item.GetRow(offer.ItemId).StackSize);
        while (true) {
            var nuts = NutCount();
            var qty = (int)Math.Min(Math.Min(InventoryManager.GetEmptySlots(), nuts / offer.Cost), maxPerPurchase);
            if (qty <= 0)
                break;
            Status = $"Buying {qty}x {offer.ItemName}";
            await WaitWhile(() => IsTransactionPending(offer.ShopId), "WaitForPreviousExchange", timeout: TimeSpan.FromSeconds(10));
            var index = FindShopIndex(offer.ShopId, offer.ItemId);
            ErrorIf(index is null, $"{offer.ItemName} not listed in the open shop");
            FireShopCallback(0, index!.Value, qty);
            await WaitForPurchase(nuts);
            Log($"Bought {(nuts - NutCount()) / offer.Cost}x {offer.ItemName}, {NutCount()} nuts left");
        }

        await CloseShop(offer.ShopId);
    }

    private async Task CloseShop(uint shopId) {
        using var scope = BeginScope(nameof(CloseShop));
        await WaitWhile(() => IsTransactionPending(shopId), "WaitForLastExchange", timeout: TimeSpan.FromSeconds(10));
        for (var attempt = 0; attempt < 3 && AtkUnitBase.IsAddonReady("ShopExchangeCurrency"); attempt++) {
            FireShopCallback(-1);
            await WaitWhile(() => AtkUnitBase.IsAddonReady("ShopExchangeCurrency"), "WaitForShopClose", timeout: TimeSpan.FromSeconds(2), abortOnTimeout: false);
        }
        if (AtkUnitBase.IsAddonReady("ShopExchangeCurrency")) {
            Warning("Shop didn't close from its callback");
            unsafe { RaptureAtkUnitManager.Instance()->GetAddonByName("ShopExchangeCurrency")->Close(true); }
        }
        await WaitWhile(() => AtkUnitBase.IsAddonReady("ShopExchangeCurrency") || IObjectTable.Get().LocalPlayer.IsBusy, "WaitForIdle", timeout: TimeSpan.FromSeconds(10));
    }

    private async Task WaitForPurchase(uint nutsBefore) {
        using var scope = BeginScope(nameof(WaitForPurchase));
        var deadline = Environment.TickCount64 + 10_000;
        while (NutCount() >= nutsBefore) {
            ErrorIf(Environment.TickCount64 > deadline, "Purchase did not go through");
            if (AtkUnitBase.IsAddonReady("SelectYesno"))
                AddonSelectYesno.Yes();
            else if (AtkUnitBase.IsAddonReady("ShopExchangeCurrencyDialog"))
                ClickDialogExchange();
            await NextFrame(10);
        }
        await WaitWhile(() => InventoryManager.IsUpdating, "WaitForInventory");
    }

    private async Task DeliverToGc() {
        using var scope = BeginScope(nameof(DeliverToGc));
        byte gc;
        unsafe { gc = PlayerState.Instance()->GrandCompany; }
        ErrorIf(gc == 0, "Not in a grand company");

        Status = "Going to the GC";
        LifestreamIPC.Get().ExecuteCommand("gc");
        await WaitUntil(LifestreamIPC.Get().IsBusy, "WaitForLifestreamStart", timeout: TimeSpan.FromSeconds(10));
        await WaitWhile(LifestreamIPC.Get().IsBusy, "WaitForLifestreamGc");
        await WaitWhile(() => IObjectTable.Get().LocalPlayer.IsBusy, "WaitForIdle");

        Status = "AutoRetainer expert delivery";
        ErrorIf(!AutoRetainerIPC.Get().EnqueueGCInitiation(), "AutoRetainer GC IPC unavailable");
        await WaitUntil(AutoRetainerIPC.Get().IsBusy, "WaitForAutoRetainerStart", timeout: TimeSpan.FromSeconds(10));
        await WaitWhile(AutoRetainerIPC.Get().IsBusy, "WaitForAutoRetainerDelivery");
    }

    private static unsafe uint NutCount() => CurrencyManager.Instance()->GetItemCount(SackOfNuts);
    private static unsafe SpecialShopEventHandler* GetShopHandler(uint shopId) => (SpecialShopEventHandler*)EventFramework.Instance()->GetEventHandlerById(shopId);

    private static unsafe int? FindShopIndex(uint shopId, uint itemId) {
        var handler = GetShopHandler(shopId);
        if (handler == null) return null;
        var itemCount = handler->Items.LongCount;
        for (var pos = 0; pos < handler->VisibleItems.LongCount; pos++) {
            var k = handler->VisibleItems[pos];
            if (k < itemCount && handler->Items[k].ReceiveItemIds[0] == itemId)
                return pos;
        }
        return null;
    }

    private static unsafe bool IsTransactionPending(uint shopId) {
        var handler = GetShopHandler(shopId);
        return handler != null && handler->WaitingForTransactionToFinish;
    }

    // callback (0, index, qty) = buy
    private static unsafe void FireShopCallback(params int[] values) {
        var addon = RaptureAtkUnitManager.Instance()->GetAddonByName("ShopExchangeCurrency");
        if (addon == null) return;
        var atk = stackalloc AtkValue[values.Length];
        for (var i = 0; i < values.Length; i++)
            atk[i].SetInt(values[i]);
        addon->FireCallback((uint)values.Length, atk, true);
    }

    private static unsafe void ClickDialogExchange() {
        var addon = RaptureAtkUnitManager.Instance()->GetAddonByName("ShopExchangeCurrencyDialog");
        var button = addon == null ? null : addon->GetComponentButtonById(17);
        if (button != null && button->IsEnabled) {
            var evt = new AtkEvent { Listener = &addon->AtkEventListener, Target = &AtkStage.Instance()->AtkEventTarget };
            var data = new AtkEventData();
            addon->ReceiveEvent(AtkEventType.ButtonClick, (int)button->AtkComponentBase.OwnerNode->AtkResNode.NodeId, &evt, &data);
        }
    }

    private unsafe void SelectMenuEntry(string text) {
        var icon = (AddonSelectIconString*)RaptureAtkUnitManager.Instance()->GetAddonByName("SelectIconString");
        var plain = (AddonSelectString*)RaptureAtkUnitManager.Instance()->GetAddonByName("SelectString");
        PopupMenu* menu;
        AtkUnitBase* unit;
        if (icon != null && icon->IsReady) {
            menu = &icon->PopupMenu.PopupMenu;
            unit = (AtkUnitBase*)icon;
        }
        else {
            ErrorIf(plain == null, "No menu open");
            menu = &plain->PopupMenu.PopupMenu;
            unit = (AtkUnitBase*)plain;
        }
        var entries = Enumerable.Range(0, menu->EntryCount).Select(i => MemoryHelper.ReadSeStringNullTerminated((nint)menu->EntryNames[i].Value).TextValue).ToList();
        var index = entries.FindIndex(e => e.Equals(text, StringComparison.OrdinalIgnoreCase));
        ErrorIf(index < 0, $"Menu entry \"{text}\" not found in [{string.Join(", ", entries)}]");
        var val = new AtkValue();
        val.SetInt(index);
        unit->FireCallback(1, &val, true);
    }
}
