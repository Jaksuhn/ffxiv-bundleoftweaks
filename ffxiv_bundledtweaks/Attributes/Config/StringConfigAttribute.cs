using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using System.Reflection;
using System.Text.RegularExpressions;

namespace ComplexTweaks.Attributes.Config;

[AttributeUsage(AttributeTargets.Field)]
public class StringConfigAttribute : BaseConfigAttribute {
    public string IsRegex = string.Empty;

    private FieldInfo? _isRegexField;

    public override void Draw(Tweak tweak, object config, FieldInfo fieldInfo) {
        var value = (string)fieldInfo.GetValue(config)!;

        ImGui.Text(FieldLabel(fieldInfo));

        if (ImGui.InputText("##Input", ref value, 500)) {
            fieldInfo.SetValue(config, value);
            OnChangeInternal(tweak, fieldInfo);
        }

        TryReset(tweak, config, fieldInfo);

        // validate regex if IsRegex is set
        if (!string.IsNullOrEmpty(IsRegex) && !string.IsNullOrEmpty(value)) {
            if ((_isRegexField ??= config.GetType().GetField(IsRegex))?.GetValue(config) is true) {
                try {
                    _ = new Regex(value);
                    ImGui.SameLine();
                    ImGui.Icon(FontAwesomeIcon.Check, Colors.Valid, "Valid regex pattern");
                }
                catch (ArgumentException) {
                    ImGui.SameLine();
                    ImGui.Icon(FontAwesomeIcon.Ban, Colors.Invalid, "Invalid regex pattern");
                }
            }
        }

        if (!Description.IsEmpty)
            ImGui.TextColoredWrapped(Colors.Grey, Description);
    }
}
