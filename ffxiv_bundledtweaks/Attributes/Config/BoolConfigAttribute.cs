using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System.Reflection;

namespace ComplexTweaks.Attributes.Config;

[AttributeUsage(AttributeTargets.Field)]
public class BoolConfigAttribute : BaseConfigAttribute {
    private (string Label, string? Desc, BaseIPC[] Required)? _meta;

    public override void Draw(Tweak tweak, object config, FieldInfo fieldInfo) {
        var value = (bool)fieldInfo.GetValue(config)!;
        _meta ??= BuildMeta(tweak, fieldInfo);
        var (label, desc, required) = _meta.Value;
        var missingIpcs = required.Length == 0 ? required : [.. required.Where(r => !r.IsLoaded)];

        if (missingIpcs.Length > 0 && !value) {
            using var disabled = ImRaii.Disabled(true);
            var checkboxValue = false;
            ImGui.Checkbox($"{label}##Input", ref checkboxValue);
        }
        else if (ImGui.Checkbox($"{label}##Input", ref value)) {
            fieldInfo.SetValue(config, value);
            OnChangeInternal(tweak, fieldInfo);
        }

        DrawConfigInfos(fieldInfo);

        if (desc != null) {
            ImGui.PushCursorY(-3);
            using var descriptionIndent = ImGui.ConfigIndent();
            ImGui.TextColoredWrapped(Colors.Grey, desc);
            ImGui.PushCursorY(3);
        }

        DrawMissingIpcs(missingIpcs);
    }

    private (string, string?, BaseIPC[]) BuildMeta(Tweak tweak, FieldInfo fieldInfo) {
        var cmdMethod = tweak.CachedType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(mi => mi.GetCustomAttribute<CommandHandlerAttribute>()?.ConfigFieldName == fieldInfo.Name);
        var cmdAttr = cmdMethod?.GetCustomAttribute<CommandHandlerAttribute>();
        var label = cmdAttr?.Commands.FirstOrDefault() ?? (!Label.IsEmpty ? Label : fieldInfo.Name.SplitWords());
        var desc = !cmdAttr?.HelpMessage.IsEmpty ?? false ? cmdAttr!.HelpMessage : !Description.IsEmpty ? Description : null;
        var registry = IPCRegistry.Get();
        return (label, desc, [.. registry.Required(fieldInfo).Concat(registry.Required(cmdMethod)).Distinct()]);
    }
}
