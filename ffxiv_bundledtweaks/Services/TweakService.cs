using Dalamud.Plugin;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;

namespace ComplexTweaks.Services;

public sealed class TweakService : IPluginService, IAsyncDisposable {
    private readonly Lock _sync = new();
    private readonly HashSet<Tweak> _tweaks = [];

    public int Version { get; private set; } // iterate on change to _tweaks so it can be cached. should do something better tbh

    public IReadOnlyList<Tweak> Tweaks {
        get {
            lock (_sync)
                return [.. _tweaks];
        }
    }

    public TweakService() {
        ConfigService.Get().Config.EnabledTweaks.CollectionChanged += OnChange;
        Svc.Interface.ActivePluginsChanged += OnPluginsChanged;
        IClientState.Get().EnterPvP += ToggleAsNeeded;
        IClientState.Get().LeavePvP += ToggleAsNeeded;
    }

    public async Task InitializeTweaksAsync(CancellationToken cancellationToken) {
        var tweakTypes = GetType().Assembly.GetTypes().Where(type => type is { IsClass: true, IsAbstract: false } && typeof(Tweak).IsAssignableFrom(type)).ToList();
        ConfigService.Get().PruneTweaks(tweakTypes.Select(t => t.Name).ToHashSet()); // type names over constructed tweaks so failing to init doesn't lose the config

        foreach (var tweakType in tweakTypes) {
            IPluginLog.Get().Verbose($"Initializing {tweakType.Name}");
            try {
                Add((Tweak)Activator.CreateInstance(tweakType)!);
            }
            catch (Exception ex) {
                ex.Log($"Failed to initialize {tweakType.Name}");
            }
        }

        await Task.WhenAll(Tweaks.Select(t => t.StartAsync(cancellationToken)));
    }

    public void Add(Tweak tweak) {
        lock (_sync)
            if (_tweaks.Add(tweak))
                Version++;
    }

    public void Remove(Tweak tweak) {
        lock (_sync)
            if (_tweaks.Remove(tweak))
                Version++;
    }

    public Tweak? Find(string key) {
        var byKey = Tweaks.FirstOrDefault(tweak => tweak.ConfigKey == key);
        if (byKey != null)
            return byKey;

        var byName = Tweaks.Where(tweak => tweak.InternalName == key).Take(2).ToArray();
        return byName.Length == 1 ? byName[0] : null;
    }

    public bool IsEnabled(string name)
        => ConfigService.Get().Config.EnabledTweaks.Any(key => key == name || key.EndsWith($"/{name}"));

    public void Enable(string name) {
        var cfg = ConfigService.Get().Config;
        if (Find(name) is { } tweak && !cfg.EnabledTweaks.Contains(tweak.ConfigKey))
            cfg.EnabledTweaks.Add(tweak.ConfigKey);
    }

    public void Disable(string name)
        => ConfigService.Get().Config.EnabledTweaks.Remove(Find(name)?.ConfigKey ?? name);

    public void Toggle(string name) {
        var enabled = ConfigService.Get().Config.EnabledTweaks;
        var key = Find(name)?.ConfigKey ?? name;
        if (!enabled.Remove(key))
            enabled.Add(key);
    }

    private void OnChange(object? sender, NotifyCollectionChangedEventArgs e) {
        ToggleAsNeeded();
        ConfigService.Get().Save();
    }

    private void ToggleAsNeeded() {
        foreach (var t in Tweaks) {
            if (t.ShouldEnable())
                _ = t.StartAsync(CancellationToken.None);
            else if (t.ShouldDisable())
                _ = t.StopAsync(CancellationToken.None);
        }
    }

    private void OnPluginsChanged(IActivePluginsChangedEventArgs args) {
        foreach (var tweak in Tweaks) {
            if (ConfigService.Get().Config.EnabledTweaks.Contains(tweak.ConfigKey) && tweak.CanBeEnabled())
                _ = tweak.StartAsync(CancellationToken.None);

            if (tweak.Status == TweakStatus.Enabled && !tweak.HasRuntimeRequirements())
                _ = tweak.StopAsync(CancellationToken.None);

            if (tweak.Status == TweakStatus.Enabled)
                tweak.RefreshCommands();
        }
    }

    public ValueTask DisposeAsync() {
        ConfigService.Get().Config.EnabledTweaks.CollectionChanged -= OnChange;
        Svc.Interface.ActivePluginsChanged -= OnPluginsChanged;
        IClientState.Get().EnterPvP -= ToggleAsNeeded;
        IClientState.Get().LeavePvP -= ToggleAsNeeded;

        foreach (var t in Tweaks) {
            IPluginLog.Get().Debug($"Disposing {t.InternalName}");
            t.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
