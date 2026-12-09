using Dalamud.Interface;
using Dalamud.Bindings.ImGui;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ComplexTweaks.Attributes.Config;

public abstract class BaseConfigAttribute : Attribute {
    public string Label = string.Empty;
    public string Description = string.Empty;
    public string DependsOn = string.Empty;

    // weak so tweak pack types can still unload
    private static readonly ConditionalWeakTable<Type, (FieldInfo Field, BaseConfigAttribute Attr, FieldInfo? DependsOn)[]> _fields = [];

    public static (FieldInfo Field, BaseConfigAttribute Attr, FieldInfo? DependsOn)[] Fields(Type configType)
        => _fields.GetValue(configType, t => [.. t.GetFields()
            .Select(f => (Field: f, Attr: f.GetCustomAttribute<BaseConfigAttribute>()))
            .Where(x => x.Attr != null)
            .Select(x => (x.Field, x.Attr!, x.Attr!.DependsOn.IsEmpty ? null : t.GetField(x.Attr.DependsOn)))]);

    public abstract void Draw(Tweak tweak, object config, FieldInfo fieldInfo);

    private string? _fieldLabel;
    protected string FieldLabel(FieldInfo fieldInfo) => _fieldLabel ??= fieldInfo.Name.SplitWords();

    protected static void OnChangeInternal(Tweak tweak, FieldInfo fieldInfo) => tweak.OnConfigChangeInternal(fieldInfo.Name);

    private ConfigInfoAttribute[]? _infos;
    protected void DrawConfigInfos(FieldInfo fieldInfo) {
        foreach (var attribute in _infos ??= [.. fieldInfo.GetCustomAttributes<ConfigInfoAttribute>()]) {
            ImGui.SameLine();
            ImGui.Icon(attribute.Icon, attribute.Color);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(attribute.Description);
        }
    }

    private (object? Value, string Text)? _default;
    protected bool TryReset(Tweak tweak, object config, FieldInfo fieldInfo) {
        _default ??= fieldInfo.GetValue(Activator.CreateInstance(config.GetType())!) is { } v ? (v, FormatDefault(v)) : (null, string.Empty);
        var (defaultValue, text) = _default.Value;
        if (defaultValue is null || !DrawResetButton(text))
            return false;

        fieldInfo.SetValue(config, defaultValue);
        OnChangeInternal(tweak, fieldInfo);
        return true;
    }

    protected static bool DrawResetButton(string defaultValueString) {
        if (string.IsNullOrEmpty(defaultValueString))
            return false;

        ImGui.SameLine();
        return ImGui.IconButton(FontAwesomeIcon.Undo, "##Reset");
    }

    protected static string FormatDefault(object value) => value switch {
        float f => string.Format(CultureInfo.InvariantCulture, "{0:0.00}", f),
        int i => string.Format(CultureInfo.InvariantCulture, "{0:0.00}", i),
        string s => s,
        _ => value.ToString() ?? string.Empty,
    };

    protected static void DrawMissingIpcs(BaseIPC[] missingIpcs) {
        if (missingIpcs.Length == 0)
            return;

        ImGui.SameLine();
        ImGui.Icon(60074, 24);

        using var warningIndent = ImGui.ConfigIndent();
        ImGui.TextV(Colors.Grey2, $"Missing {missingIpcs.Length} of the required plugins for this option to work:");
        foreach (var entry in missingIpcs) {
            ImGui.TextColoredWrapped(Colors.Grey2, entry.Repo == null ? entry.Name : $"{entry.Name}:");
            if (entry.Repo != null) {
                ImGui.SameLine();
                ImGui.CopyableText(entry.Repo);
            }
        }
    }
}
