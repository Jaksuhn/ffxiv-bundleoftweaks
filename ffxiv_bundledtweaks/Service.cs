using System.Reflection;

namespace ComplexTweaks.Services;

public sealed class IPCRegistry : IPluginService {
    private readonly Dictionary<Type, BaseIPC> _byType = Svc.GetServices<BaseIPC>().ToDictionary(i => i.GetType());

    public BaseIPC[] Required(ICustomAttributeProvider? provider)
        => provider == null ? [] : [.. provider.GetCustomAttributes(typeof(RequiresAttribute), true).Cast<RequiresAttribute>().Select(r => _byType[r.Ipc]).Distinct()];

    public BaseIPC[] GetMissing(ICustomAttributeProvider? provider) => [.. Required(provider).Where(i => !i.IsLoaded)];
    public BaseIPC[] GetMissing(Enum value) => GetMissing(value.GetType().GetField(value.ToString()));
}
