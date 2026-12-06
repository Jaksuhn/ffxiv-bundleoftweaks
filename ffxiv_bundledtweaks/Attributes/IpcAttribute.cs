namespace ComplexTweaks.Attributes;

/// <summary>
/// On a partial method/property in a <see cref="BaseIPC"/>: generated as a call to "{prefix}.{name}". Name defaults to the member name, * expands to it.
/// On the class: overrides the prefix, which otherwise is the name passed to <see cref="BaseIPC"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Property)]
public sealed class IpcAttribute(string? name = null) : Attribute {
    public string? Name { get; } = name;
    /// <summary>Returned when the call gate isn't registered. Defaults to empty for strings/collections, default otherwise.</summary>
    public object? Fallback { get; set; }
}
