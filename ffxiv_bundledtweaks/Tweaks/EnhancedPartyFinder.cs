using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace ComplexTweaks.Tweaks;

public class EnhancedPartyFinderConfig {
    [BoolConfig(Description = $"Shows the duty name for listings you haven't unlocked instead of \"Locked Duty\".")]
    public bool Unspoiler = false;

    [BoolConfig(Description = "Closes the main pf window after you've created a listing.")]
    public bool CloseAfterCreate = true;

    [BoolConfig(Description = "When joining a listing with a password, if you have a 4 digit code in your clipboard it'll auto enter it.")]
    public bool PasswordFromClipboard = false;

    [BoolConfig(Description = "Puts up the saved preset when opening the Party Finder.")]
    public bool AutoCreateListing = false;

    [EnumConfig(DependsOn = nameof(AutoCreateListing), Description = "Only auto-create while this is held.")]
    public EnhancedPartyFinder.Modifier AutoCreateModifier = EnhancedPartyFinder.Modifier.Shift;
    public byte[]? Preset;
}

public unsafe partial class EnhancedPartyFinder : Tweak<EnhancedPartyFinderConfig> {
    public override string Name => "Enhanced Party Finder";
    public override string Description => "Tweaks for creating/managing listings";

    public enum Modifier { None, Shift, Ctrl, Alt }

    private static readonly int RecruitmentSize = sizeof(AgentLookingForGroup.RecruitmentSub);
    private byte[]? _lastListing;
    private bool _pendingRecruit;

    public override void OnEnable() {
        IAddonLifecycle.Get().RegisterListener(AddonEvent.PostSetup, "LookingForGroup", OnMainSetup);
        IAddonLifecycle.Get().RegisterListener(AddonEvent.PreFinalize, "LookingForGroup", OnMainFinalize);
        IAddonLifecycle.Get().RegisterListener(AddonEvent.PostSetup, "LookingForGroupCondition", OnConditionSetup);
        IAddonLifecycle.Get().RegisterListener(AddonEvent.PostSetup, "LookingForGroupPrivate", OnPasswordSetup);
        ICondition.Get().ConditionChange += OnConditionChange;
    }

    public override void OnDisable() {
        IAddonLifecycle.Get().UnregisterListener(OnMainSetup, OnMainFinalize, OnConditionSetup, OnPasswordSetup);
        ICondition.Get().ConditionChange -= OnConditionChange;
        _pendingRecruit = false;
    }

    [SigHook("48 89 5C 24 ?? 55 56 57 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 41 8B D8 41 0F B6 E9 48 8B F9 83 FA 0F")]
    private byte* GetDutyName(AgentLookingForGroup* agent, int categoryIndex, uint dutyId, bool checkUnlocked)
        => GetDutyNameHook.Original(agent, categoryIndex, dutyId, checkUnlocked && !Config.Unspoiler);

    private void OnMainSetup(AddonEvent type, AddonArgs args) {
        if (!Config.AutoCreateListing || Config.Preset == null || !ModifierHeld() || ICondition.Get()[ConditionFlag.UsingPartyFinder])
            return;

        IFramework.Get().RunOnTick(() => {
            var agent = AgentLookingForGroup.Instance();
            LoadPreset(agent);
            _pendingRecruit = true;
            agent->PopulateRecruitmentCriteriaPopup(false, false);
        });

        bool ModifierHeld() {
            var io = ImGui.GetIO();
            return Config.AutoCreateModifier switch {
                Modifier.Shift => io.KeyShift,
                Modifier.Ctrl => io.KeyCtrl,
                Modifier.Alt => io.KeyAlt,
                _ => true,
            };
        }
    }

    private void OnMainFinalize(AddonEvent type, AddonArgs args) => _pendingRecruit = false;

    private void OnConditionSetup(AddonEvent type, AddonArgs args) {
        if (!_pendingRecruit)
            return;
        _pendingRecruit = false;

        var addon = (AddonLookingForGroupCondition*)args.Addon.Address;
        if (addon->RecruitMembersButton != null)
            addon->RecruitMembersButton->Click();
    }

    private void OnPasswordSetup(AddonEvent type, AddonArgs args) {
        if (!Config.PasswordFromClipboard)
            return;

        var clip = ImGui.GetClipboardText().Trim();
        if (clip is not { Length: 4 } || !clip.All(char.IsAsciiDigit))
            return;

        var code = int.Parse(clip);
        var address = args.Addon.Address;
        IFramework.Get().RunOnTick(() => {
            var addon = (AtkUnitBase*)address;
            if (RaptureAtkUnitManager.Instance()->GetAddonByName("LookingForGroupPrivate") != addon || !addon->IsVisible)
                return;
            var values = stackalloc AtkValue[2];
            values[0].SetInt(0);
            values[1].SetInt(code);
            addon->FireCallback(2, values, true);
        });
    }

    private void OnConditionChange(ConditionFlag flag, bool value) {
        if (flag != ConditionFlag.UsingPartyFinder || !value)
            return;

        _lastListing = GetListing(AgentLookingForGroup.Instance());
        if (Config.CloseAfterCreate)
            AtkUnitBase.CloseAddon("LookingForGroup");

        static byte[] GetListing(AgentLookingForGroup* agent) {
            var bytes = new byte[RecruitmentSize + 3];
            new ReadOnlySpan<byte>(&agent->StoredRecruitmentInfo, RecruitmentSize).CopyTo(bytes);
            BitConverter.TryWriteBytes(bytes.AsSpan(RecruitmentSize), agent->AvgItemLv);
            bytes[^1] = agent->AvgItemLvEnabled;
            return bytes;
        }
    }

    private void LoadPreset(AgentLookingForGroup* agent) {
        var preset = Config.Preset!;
        preset.AsSpan(0, RecruitmentSize).CopyTo(new Span<byte>(&agent->StoredRecruitmentInfo, RecruitmentSize));
        agent->AvgItemLv = BitConverter.ToUInt16(preset, RecruitmentSize);
        agent->AvgItemLvEnabled = preset[^1];
    }

    protected override void DrawCustomConfig() {
        if (!Config.AutoCreateListing) return;

        ImGui.DrawSection("Auto-Create Preset");
        if (Config.Preset is { } preset && preset.Length != RecruitmentSize + 3) {
            Warning("Struct size changed. Discarding preset.");
            Config.Preset = null;
            ConfigService.Get().Save();
        }

        ImGui.TextColoredWrapped(Colors.Grey, Config.Preset == null ? "No preset saved." : $"Preset: {Describe(Config.Preset)}");
        using (ImRaii.Disabled(_lastListing == null)) {
            if (ImGui.Button("Save last created listing as preset")) {
                Config.Preset = _lastListing;
                ConfigService.Get().Save();
            }
        }

        if (Config.Preset != null) {
            ImGui.SameLine();
            if (ImGui.Button("Clear preset")) {
                Config.Preset = null;
                ConfigService.Get().Save();
            }
        }

        static string Describe(byte[] bytes) {
            fixed (byte* p = bytes) {
                var info = (AgentLookingForGroup.RecruitmentSub*)p;
                return $"{info->SelectedCategory}, duty {info->SelectedDutyId}, \"{info->CommentString}\"";
            }
        }
    }
}
