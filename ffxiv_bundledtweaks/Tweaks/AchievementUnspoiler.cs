using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace ComplexTweaks.Tweaks;

public unsafe class AchievementUnspoiler : Tweak {
    public override string Name => "Achievement Unspoiler";
    public override string Description => "Shows hidden achievements and the name/description instead of '???'.";

    private readonly Dictionary<nint, byte> _original = [];

    public override void OnEnable() {
        var exd = Framework.Instance()->ExcelModuleInterface->ExdModule;
        var sheet = exd->GetSheetByName("AchievementHideCondition");
        if (sheet == null) return;

        for (var i = 0u; i < exd->GetRowCountBySheet(sheet); i++) {
            var row = exd->GetRowBySheetAndRowIndex(sheet, i);
            if (row == null || row->Data == null) continue;
            var flags = (byte*)row->Data;
            _original.TryAdd((nint)flags, *flags);
            *flags &= unchecked((byte)~7);
        }
    }

    public override void OnDisable() {
        foreach (var (ptr, value) in _original)
            *(byte*)ptr = value;
        _original.Clear();
    }
}
