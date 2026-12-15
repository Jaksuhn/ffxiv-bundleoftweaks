using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace ComplexTweaks.Utilities;

public static class Utils {
    public static IDalamudTextureWrap? GetIcon(uint iconId) => iconId != 0 ? ITextureProvider.Get()?.GetFromGameIcon(iconId).GetWrapOrEmpty() : null;

    public static unsafe bool IsCursorInGameWorld() {
        var input = UIInputData.Instance();
        if (input == null || Framework.Instance()->WindowInactive || ImGui.GetIO().WantCaptureMouse) return false;
        ref var raw = ref input->CursorInputs;
        ref var filtered = ref input->UIFilteredCursorInputs; // these get 0'd when the cursor is over an addon
        return filtered.PositionX != 0 || filtered.PositionY != 0 || (raw.PositionX == 0 && raw.PositionY == 0);
    }

    public static unsafe bool IsClickingInGameWorld(MouseButtonFlags button = MouseButtonFlags.LBUTTON)
        => IsCursorInGameWorld() && UIInputData.Instance()->UIFilteredCursorInputs.MouseButtonReleasedFlags.HasFlag(button);
}
