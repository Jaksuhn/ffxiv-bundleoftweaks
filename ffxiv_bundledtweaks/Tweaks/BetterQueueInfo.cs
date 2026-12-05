using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace ComplexTweaks.Tweaks;

public unsafe partial class BetterQueueInfo : Tweak {
    public override string Name => "Better World Travel Info";
    public override string Description => "Shows the real queue position and a more accurate wait time estimate.";

    private uint lastPosition;
    private long lastPositionTime;

    public override void OnEnable() {
        IAddonLifecycle.Get().RegisterListener(AddonEvent.PostSetup, "WorldTravelFinderStatus", OnRefresh);
        IAddonLifecycle.Get().RegisterListener(AddonEvent.PostRefresh, "WorldTravelFinderStatus", OnRefresh);
    }
    public override void OnDisable() => IAddonLifecycle.Get().UnregisterListener(OnRefresh);

    private void OnRefresh(AddonEvent type, AddonArgs args) {
        if (GetQueue() is not var (position, wait)) return;
        var addon = args.GetAddon<AtkUnitBase>();
        addon->GetTextNodeById(7)->SetText($"{position}");
        // 12 is the elapsed node
        addon->GetTextNodeById(16)->SetText(wait);
    }

    // TODO: replace with CS
    [SigHook("40 53 56 57 41 54 41 55 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 4C 8B EA 41 0F B6 F1 BA 4F 01 00 00")]
    private byte UpdateToDoListTravel(AgentHUD* hud, NumberArrayData* numbers, StringArrayData* strings, byte force) {
        var res = UpdateToDoListTravelHook.Original(hud, numbers, strings, force);
        var agent = AgentWorldTravel.Instance();
        if (res == 0 || MemoryHelper.ReadField<byte>(agent, 0x120) == 0 || MemoryHelper.ReadField<byte>(agent, 0x121) != 0 || GetQueue() is not var (position, wait)) return res;

        var index = numbers->IntArray[5] > 0 ? 6 : 5;
        var elapsed = MemoryHelper.ReadField<int>(agent, 0x128);
        var text = RaptureTextModule.Instance();
        strings->SetValueAndUpdate(index, $"{text->GetAddonText(12522)}{position}", false, true);
        strings->SetValueAndUpdate(index + 1, $"{text->FormatAddonText2IntInt(12523, elapsed / 60, elapsed % 60)}{wait}", false, true);
        return res;
    }

    private (uint Position, string Wait)? GetQueue() {
        var position = MemoryHelper.ReadField<uint>(AgentWorldTravel.Instance(), 0x12C);
        if (position == 0) return null;

        var now = Framework.GetServerTime();
        if (position != lastPosition) {
            lastPosition = position;
            lastPositionTime = now;
        }
        // queue moves 4 players every 10s
        var remaining = Math.Max(0, (position + 3) / 4 * 10 - (now - lastPositionTime));
        return (position, $"{remaining / 60}:{remaining % 60:00}");
    }
}
