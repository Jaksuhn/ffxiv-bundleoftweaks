namespace ComplexTweaks.Attributes;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Field, AllowMultiple = true)]
public class RequiresAttribute(Type ipc) : Attribute {
    public Type Ipc { get; } = ipc;
}

public sealed class RequiresAttribute<T>() : RequiresAttribute(typeof(T)) where T : BaseIPC;
