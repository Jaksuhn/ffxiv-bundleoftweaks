using Dalamud.Interface.Utility.Raii;
using Dalamud.Bindings.ImGui;
using System.Reflection;

namespace ComplexTweaks.Attributes.Config;

[AttributeUsage(AttributeTargets.Field)]
public class EnumConfigAttribute : BaseConfigAttribute {
    public bool NoLabel = false;

    private (Enum Value, string Name, BaseIPC[] Required)[]? _options;
    private BaseIPC[]? _fieldRequired;

    public override void Draw(Tweak tweak, object config, FieldInfo fieldInfo) {
        var registry = IPCRegistry.Get();
        _fieldRequired ??= registry.Required(fieldInfo);
        _options ??= [.. Enum.GetValues(fieldInfo.FieldType).Cast<Enum>().Select(v => (v, v.ToString(), registry.Required(v.GetType().GetField(v.ToString()))))];
        static BaseIPC[] Missing(IEnumerable<BaseIPC> required) => [.. required.Where(r => !r.IsLoaded)];

        var selectedValue = (Enum)fieldInfo.GetValue(config)!;
        var selected = Array.Find(_options, o => Equals(o.Value, selectedValue));
        var missingIpcs = Missing(_fieldRequired.Concat(selected.Required ?? []).Distinct());

        if (!NoLabel) {
            ImGui.Text(!Label.IsEmpty ? Label : FieldLabel(fieldInfo));
        }

        using var indent = ImGui.ConfigIndent(!NoLabel);

        var comboWidth = _options.Max(o => ImGui.CalcTextSize(o.Name).X) + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X * 2;
        ImGui.SetNextItemWidth(comboWidth);

        using (var combo = ImRaii.Combo("##Input", selected.Name ?? selectedValue.ToString())) {
            if (combo.Success) {
                foreach (var (value, name, required) in _options) {
                    var valueMissing = Missing(required);
                    var unavailable = valueMissing.Length > 0;

                    if (ImGui.Selectable(name, Equals(selectedValue, value), unavailable ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None) && !unavailable) {
                        fieldInfo.SetValue(config, value);
                        OnChangeInternal(tweak, fieldInfo);
                    }

                    if (unavailable && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip($"Requires: {string.Join(", ", valueMissing.Select(m => m.Name))}");

                    if (Equals(selectedValue, value))
                        ImGui.SetItemDefaultFocus();
                }
            }
        }

        DrawMissingIpcs(missingIpcs);

        if (!Description.IsEmpty)
            ImGui.TextColoredWrapped(Colors.Grey, Description);
    }
}
