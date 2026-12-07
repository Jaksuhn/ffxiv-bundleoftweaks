using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace ComplexTweaks.Tweaks;

public unsafe partial class UnspoilerPfListings : Tweak {
    public override string Name => "Unspoiler Party Finder";
    public override string Description => "Shows the duty name for pf listings you haven't unlocked instead of \"Locked Duty\".";

    [SigHook("48 89 5C 24 20 55 56 57 48 81 EC B0 00 00 00 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 A0 00 00 00 41 8B D8 41 0F B6 E9 48 8B F9 83 FA 0F")]
    private byte* GetDutyName(AgentLookingForGroup* agent, int category, uint dutyId, bool checkUnlocked)
        => GetDutyNameHook.Original(agent, category, dutyId, false);
}
