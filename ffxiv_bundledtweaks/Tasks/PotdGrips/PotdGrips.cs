using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.DutyState;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using System.Threading.Tasks;

namespace ComplexTweaks.Tasks.PotdGrips;

[RunnableTask]
[Requires<BossModIPC>, Requires<NavmeshIPC>]
public sealed class PotdGrips(string args) : TaskBase {
    private const uint SouthShroud = 153;
    private const uint EntryHall = 570;

    private readonly int slot = args.Trim() switch {
        "" or "1" => 0,
        "2" => 1,
        var other => throw new ArgumentException($"Invalid save slot \"{other}\", expected 1 or 2."),
    };
    private bool dutyCompleted;
    private int runs, gripsForged;

    protected override async Task Execute() {
        using var scope = BeginScope(nameof(PotdGrips));
        IDutyState.Get().DutyCompleted += OnDutyCompleted;
        try {
            while (true) {
                if (InDeepDungeon) {
                    await RunDuty();
                    await LeaveDuty();
                    runs++;
                }
                if (IClientState.Get().TerritoryType == EntryHall)
                    await ExitEntryHall();
                await ForgeGrips();
                await Enter();
            }
        }
        finally {
            IDutyState.Get().DutyCompleted -= OnDutyCompleted;
            IChatGui.Get().Print($"[PotdGrips] Stopped after {runs} run(s), forged {gripsForged} grip(s).");
        }
    }

    private void OnDutyCompleted(IDutyStateEventArgs args) => dutyCompleted = true;
    private static unsafe bool InDeepDungeon => EventFramework.Instance()->GetInstanceContentDeepDungeon() != null;
    private static unsafe int GripCount() => InventoryManager.Instance()->GetInventoryItemCount(23165);

    private async Task Enter() {
        using var scope = BeginScope(nameof(Enter));
        for (var attempt = 0; ; attempt++) {
            ErrorIf(attempt >= 3, "Couldn't enter the Palace of the Dead");
            Status = "Entering";
            await OpenCaptainMenu();
            SelectDeepDungeonMenu(LuaText("content/DeepDungeonEntrance", 2), 0);
            await WaitUntil(() => AtkUnitBase.IsAddonReady("DeepDungeonSaveData"), "WaitForSaveData", timeout: TimeSpan.FromSeconds(10));
            var state = GetSlotState(slot);
            Log($"Slot {slot + 1}: {state}");
            if (!state.HasData && !state.Unusable)
                break;
            FireCallback("DeepDungeonSaveData", -1);
            await Reset();
        }

        SelectSlot(slot);
        await AnswerEntryPrompts();
        await WaitUntil(() => InDeepDungeon && GameMain.IsTerritoryLoaded && IObjectTable.Get().LocalPlayer.Interactable, "WaitForDeepDungeon", timeout: TimeSpan.FromMinutes(2));
        dutyCompleted = false;

        async Task AnswerEntryPrompts() {
            using var scope = BeginScope(nameof(AnswerEntryPrompts));
            var fixedParty = LuaText("content/DeepDungeonEntrance", 8);
            var floorOne = LuaText("content/DeepDungeonEntrance", 16);
            var deadline = Environment.TickCount64 + 60_000;
            while (!InDeepDungeon && !ICondition.Get()[ConditionFlag.BetweenAreas]) {
                ErrorIf(Environment.TickCount64 > deadline, "Timed out waiting to enter");
                if (AtkUnitBase.IsAddonReady("ContentsFinderConfirm")) {
                    FireCallback("ContentsFinderConfirm", 8);
                    await DelayMs(1000);
                }
                else if (AtkUnitBase.IsAddonReady("SelectOk")) {
                    string text;
                    unsafe {
                        var addon = RaptureAtkUnitManager.Instance()->GetAddonByName("SelectOk");
                        text = addon != null && addon->AtkValuesCount > 0 ? ReadAtkString(addon->AtkValues[0]) : "";
                    }
                    Error($"Entry refused: {text}");
                }
                else if (AtkUnitBase.IsAddonReady("SelectYesno")) {
                    AddonSelectYesno.Yes();
                    await DelayMs(300);
                }
                else if (AtkUnitBase.IsAddonReady("SelectString")) {
                    var entries = SelectStringEntries();
                    var index = entries.FindIndex(e => e == floorOne || e == fixedParty);
                    ErrorIf(index < 0, $"Unexpected menu: [{string.Join(", ", entries)}]");
                    AddonSelectString.Select(index);
                    await DelayMs(300);
                }
                else if (AtkUnitBase.IsAddonReady("Talk")) {
                    AddonTalk.Progress();
                }
                await NextFrame();
            }
        }
    }

    private async Task Reset() {
        using var scope = BeginScope(nameof(Reset));
        Status = $"Resetting save slot {slot + 1}";
        await WaitWhile(() => ICondition.Get()[ConditionFlag.OccupiedInEvent] && !AtkUnitBase.IsAddonReady("DeepDungeonMenu"), "WaitForMenuOrEventEnd", timeout: TimeSpan.FromSeconds(5), abortOnTimeout: false);
        await OpenCaptainMenu();

        SelectDeepDungeonMenu(LuaText("content/DeepDungeonEntrance", 3), 1);
        await WaitUntil(() => AtkUnitBase.IsAddonReady("DeepDungeonSaveData"), "WaitForSaveData", timeout: TimeSpan.FromSeconds(10));

        SelectSlot(slot);
        await WaitWhile(() => AtkUnitBase.IsAddonReady("DeepDungeonSaveData"), "WaitForSaveDataClose", timeout: TimeSpan.FromSeconds(5), abortOnTimeout: false);
        await WaitUntilSkipping(() => AtkUnitBase.IsAddonReady("SelectYesno") || AtkUnitBase.IsAddonReady("DeepDungeonMenu") || !ICondition.Get()[ConditionFlag.OccupiedInEvent], "WaitForResetConfirm", UiSkipOptions.Talk);
        if (AtkUnitBase.IsAddonReady("SelectYesno"))
            FireCallback("SelectYesno", 0);

        await WaitUntilSkipping(() => AtkUnitBase.IsAddonReady("DeepDungeonMenu") || !ICondition.Get()[ConditionFlag.OccupiedInEvent], "WaitForResetDone", UiSkipOptions.Talk);
        await WaitUntil(() => !GetSlotState(slot).Unusable, "WaitForSlotCleared", timeout: TimeSpan.FromSeconds(5), abortOnTimeout: false);
    }

    private async Task GoTo(Vector3 pos) {
        if (IClientState.Get().TerritoryType == SouthShroud && IObjectTable.Get().LocalPlayer is { } player && Vector3.Distance(player.Position, pos) < 30f)
            await MoveToDirectly(pos, 3f);
        else
            await MoveTo(SouthShroud, pos, MovementConfig.GroundMove.WithTolerance(3f));
    }

    private async Task OpenCaptainMenu() {
        using var scope = BeginScope(nameof(OpenCaptainMenu));
        if (AtkUnitBase.IsAddonReady("DeepDungeonMenu"))
            return;
        Status = "Going to the expeditionary captain";
        await GoTo(new(187.551f, 7.208f, -39.252f));
        var captain = IObjectTable.Get().FirstOrDefault(o => o.BaseId == 1017323 && o.IsTargetable);
        ErrorIf(captain is null, "Expeditionary captain not found");
        await InteractWith(captain!, () => AtkUnitBase.IsAddonReady("DeepDungeonMenu"), skip: UiSkipOptions.Talk);
    }

    private async Task RunDuty() {
        using var scope = BeginScope(nameof(RunDuty));
        var deadSince = 0L;
        while (InDeepDungeon && !dutyCompleted) {
            int floor;
            unsafe { floor = EventFramework.Instance()->GetInstanceContentDeepDungeon() is var dd && dd != null ? dd->Floor : 0; }
            Status = $"Run {runs + 1}: floor {floor}";
            if (IObjectTable.Get().LocalPlayer?.IsDead ?? false) {
                if (deadSince == 0)
                    deadSince = Environment.TickCount64;
                else if (Environment.TickCount64 - deadSince > 10_000) {
                    Warning("Died, leaving");
                    return;
                }
            }
            else
                deadSince = 0;
            await DelayMs(1000);
        }
        Log($"Duty ended (completed={dutyCompleted})");
    }

    private async Task LeaveDuty() {
        using var scope = BeginScope(nameof(LeaveDuty));
        dutyCompleted = false;
        if (!InDeepDungeon)
            return;
        Status = "Leaving";
        await DelayMs(2000);
        await TryUntil(() => EventFramework.LeaveCurrentContent(true), () => !InDeepDungeon || ICondition.Get()[ConditionFlag.BetweenAreas], "Leave", timeoutSeconds: 5, maxRetries: 5);
        await WaitUntil(() => !InDeepDungeon && GameMain.IsTerritoryLoaded && IObjectTable.Get().LocalPlayer.Interactable, "WaitForOutside", timeout: TimeSpan.FromMinutes(1));
    }

    private async Task ExitEntryHall() {
        using var scope = BeginScope(nameof(ExitEntryHall));
        Status = "Leaving the entry hall";
        var exitName = EObjName.GetRow(2007002).Singular.ExtractText();
        var player = IObjectTable.Get().LocalPlayer!;
        var exit = IObjectTable.Get()
            .Where(o => o.ObjectKind == ObjectKind.EventObj && o.IsTargetable)
            .OrderByDescending(o => o.Name.TextValue.Equals(exitName, StringComparison.OrdinalIgnoreCase))
            .ThenBy(o => Vector3.DistanceSquared(o.Position, player.Position))
            .FirstOrDefault();
        ErrorIf(exit is null, "No exit found in the entry hall");
        await InteractWith(exit!, () => IClientState.Get().TerritoryType != EntryHall || ICondition.Get()[ConditionFlag.BetweenAreas], skip: UiSkipOptions.Talk | UiSkipOptions.YesNo);
        await WaitUntil(() => IClientState.Get().TerritoryType != EntryHall && GameMain.IsTerritoryLoaded && IObjectTable.Get().LocalPlayer.Interactable, "WaitForExit", timeout: TimeSpan.FromSeconds(30));
    }

    // each grip costs 10 arm and 10 armor
    private async Task ForgeGrips() {
        using var scope = BeginScope(nameof(ForgeGrips));
        var forgeText = LuaText("content/DeepDungeonReward", 7);
        while (true) {
            Status = $"Forging grips ({GripCount()} held)";
            await GoTo(new(180.639f, 8.928f, -40.520f));
            var kotor = IObjectTable.Get().FirstOrDefault(o => o.BaseId == 1017338 && o.IsTargetable);
            ErrorIf(kotor is null, "E-Una-Kotor not found");
            await InteractWith(kotor!, () => AtkUnitBase.IsAddonReady("SelectString"), skip: UiSkipOptions.Talk);

            var entries = SelectStringEntries();
            var forge = entries.FindIndex(e => e == forgeText);
            ErrorIf(forge < 0, $"Forge option not found in [{string.Join(", ", entries)}]");
            var before = GripCount();
            AddonSelectString.Select(forge);
            await WaitWhile(() => AtkUnitBase.IsAddonReady("SelectString"), "WaitForMenuClose", timeout: TimeSpan.FromSeconds(3), abortOnTimeout: false);

            if (await WaitForForgeConfirm(before)) {
                if (AtkUnitBase.IsAddonReady("SelectYesno"))
                    AddonSelectYesno.Yes();
                await WaitUntilSkipping(() => GripCount() > before, "WaitForGrip", UiSkipOptions.Talk | UiSkipOptions.YesNo);
            }
            await EndKotorEvent();
            if (GripCount() <= before) {
                Log($"Can't forge any more grips (forged {gripsForged} so far)");
                return;
            }
            gripsForged++;
            Log($"Forged a grip, now holding {GripCount()}");
        }

        // refused = her menu comes back, or the event ends without a grip
        async Task<bool> WaitForForgeConfirm(int gripsBefore) {
            using var scope = BeginScope(nameof(WaitForForgeConfirm));
            var deadline = Environment.TickCount64 + 20_000;
            var idleSince = 0L;
            while (Environment.TickCount64 < deadline) {
                if (AtkUnitBase.IsAddonReady("SelectYesno") || GripCount() > gripsBefore)
                    return true;
                if (AtkUnitBase.IsAddonReady("SelectString"))
                    return false;
                if (AtkUnitBase.IsAddonReady("Talk"))
                    AddonTalk.Progress();
                if (ICondition.Get()[ConditionFlag.OccupiedInEvent])
                    idleSince = 0;
                else if (idleSince == 0)
                    idleSince = Environment.TickCount64;
                else if (Environment.TickCount64 - idleSince > 1500)
                    return false;
                await NextFrame();
            }
            Warning("No forge confirmation or refusal seen, assuming refused");
            return false;
        }

        // closes her menu if it came back and waits until out of the event for a second
        async Task EndKotorEvent() {
            using var scope = BeginScope(nameof(EndKotorEvent));
            var nothingText = LuaText("content/DeepDungeonReward", 9);
            var idleSince = 0L;
            var deadline = Environment.TickCount64 + 30_000;
            while (idleSince == 0 || Environment.TickCount64 - idleSince < 1000) {
                ErrorIf(Environment.TickCount64 > deadline, "Stuck talking to E-Una-Kotor");
                if (AtkUnitBase.IsAddonReady("SelectString")) {
                    var entries = SelectStringEntries();
                    var nothing = entries.FindIndex(e => e == nothingText);
                    AddonSelectString.Select(nothing >= 0 ? nothing : entries.Count - 1);
                    await DelayMs(300);
                }
                else if (AtkUnitBase.IsAddonReady("Talk"))
                    AddonTalk.Progress();
                if (ICondition.Get()[ConditionFlag.OccupiedInEvent])
                    idleSince = 0;
                else if (idleSince == 0)
                    idleSince = Environment.TickCount64;
                await NextFrame();
            }
        }
    }

    // AtkValues[15] = entry count, [16..] = entry labels
    private unsafe void SelectDeepDungeonMenu(string label, int fallbackIndex) {
        var addon = RaptureAtkUnitManager.Instance()->GetAddonByName("DeepDungeonMenu");
        ErrorIf(addon == null || !addon->IsReady, "DeepDungeonMenu not open");
        var index = fallbackIndex;
        if (addon->AtkValuesCount > 15) {
            var count = addon->AtkValues[15].Int;
            for (var i = 0; i < count && 16 + i < addon->AtkValuesCount; i++) {
                if (ReadAtkString(addon->AtkValues[16 + i]) == label) {
                    index = i;
                    break;
                }
            }
        }
        FireCallback("DeepDungeonMenu", index);
    }

    // (slot, AtkValues[30 * slot + 12]) where the latter is the slot's data type
    private unsafe void SelectSlot(int index) {
        var addon = RaptureAtkUnitManager.Instance()->GetAddonByName("DeepDungeonSaveData");
        ErrorIf(addon == null || !addon->IsReady, "DeepDungeonSaveData not open");
        var values = stackalloc AtkValue[2];
        values[0].SetInt(index);
        values[1].SetInt(addon->AtkValues[30 * index + 12].Int);
        addon->FireCallback(2, values, true);
    }

    private readonly record struct SlotState(bool HasData, bool Unusable, string Reason);

    // per-slot 10 byte block in AgentDeepDungeonSaveData: +0x116 cleared, +0x117 needs zero KOs, +0x118 floors sealed
    private static unsafe SlotState GetSlotState(int index) {
        var agent = (byte*)AgentModule.Instance()->GetAgentByInternalId(AgentId.DeepDungeonSaveData);
        var addon = RaptureAtkUnitManager.Instance()->GetAddonByName("DeepDungeonSaveData");
        var hasData = addon != null && addon->AtkValuesCount > 30 * index + 12 && addon->AtkValues[30 * index + 12].Int != 0;
        if (agent == null)
            return new(hasData, false, "agent missing");
        var block = agent + 10 * index;
        var reason = block[278] != 0 ? "dungeon cleared" : block[279] != 0 ? "needs zero party KOs" : block[280] != 0 ? "floors sealed" : "";
        return new(hasData, reason.Length > 0, reason);
    }

    private static unsafe void FireCallback(string addonName, int value) {
        var addon = RaptureAtkUnitManager.Instance()->GetAddonByName(addonName);
        if (addon == null) return;
        var val = new AtkValue();
        val.SetInt(value);
        addon->FireCallback(1, &val, true);
    }

    private static unsafe List<string> SelectStringEntries() {
        var addon = (AddonSelectString*)RaptureAtkUnitManager.Instance()->GetAddonByName("SelectString");
        if (addon == null) return [];
        var menu = &addon->PopupMenu.PopupMenu;
        return [.. Enumerable.Range(0, menu->EntryCount).Select(i => MemoryHelper.ReadSeStringNullTerminated((nint)menu->EntryNames[i].Value).TextValue.Trim())];
    }

    private static unsafe string ReadAtkString(AtkValue value)
        => value.Type is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString && value.String.Value != null ? MemoryHelper.ReadSeStringNullTerminated((nint)value.String.Value).TextValue.Trim() : "";

    private static string LuaText(string sheet, uint row)
        => IDataManager.Get().GetExcelSheet<RawRow>(name: sheet).GetRowOrDefault(row) is { } r ? r.ReadStringColumn(1).ExtractText().Trim() : "";
}
