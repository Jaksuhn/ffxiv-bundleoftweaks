using ComplexTweaks.Configuration;
using ComplexTweaks.TweakSystem.Packs;
using Dalamud.Interface.ImGuiNotification;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace ComplexTweaks.Services;

public sealed class TweakPackService : IPluginService, IAsyncDisposable {
    private readonly Dictionary<string, LoadedPack> _loaded = [];
    private readonly HashSet<string> _updating = [];
    private readonly Dictionary<string, FileSystemWatcher> _watchers = [];

    public TweakPackService() {
        foreach (var repo in ConfigService.Get().Config.Repos)
            QueueUpdate(repo);
    }

    public void Add(TweakRepo repo) {
        var repos = ConfigService.Get().Config.Repos;
        if (repos.Any(existing => existing.Id == repo.Id))
            return;

        repos.Add(repo);
        ConfigService.Get().Save();
        QueueUpdate(repo);
    }

    public void QueueUpdate(TweakRepo repo) {
        if (repo.LocalPath != null) {
            Reload(repo);
            return;
        }
        if (!_updating.Add(repo.Id))
            return;
        _ = UpdateCore(repo);
    }

    public void Reload(TweakRepo repo) {
        Unload(repo);
        if (repo.LocalPath != null)
            LoadLocal(repo);
        else if (!TryLoadInstalled(repo) && repo.LastError == null)
            repo.LastError = "No cached tweaks.dll.";
        ConfigService.Get().Save();
    }

    public void Remove(TweakRepo repo) {
        Unload(repo);
        if (_watchers.Remove(repo.Id, out var watcher))
            watcher.Dispose();
        ConfigService.Get().Config.Repos.Remove(repo);
        var directory = Path.Combine(CacheRoot, repo.Owner, repo.Name);
        if (repo.LocalPath == null && Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
        ConfigService.Get().Save();
    }

    public bool IsUpdating(TweakRepo repo) => _updating.Contains(repo.Id);

    public ValueTask DisposeAsync() {
        foreach (var watcher in _watchers.Values)
            watcher.Dispose();
        _watchers.Clear();
        foreach (var repo in ConfigService.Get().Config.Repos.ToArray())
            Unload(repo);
        return ValueTask.CompletedTask;
    }

    private async Task UpdateCore(TweakRepo repo) {
        try {
            GitHubRelease latest;
            try {
                latest = await GitHubPackClient.GetLatestAsync(repo.Owner, repo.Name, CancellationToken.None);
                var downloaded = CachePath(repo, latest.Tag);
                if (!File.Exists(downloaded))
                    await GitHubPackClient.DownloadAsync(latest.DownloadUrl, downloaded, CancellationToken.None);
            }
            catch (Exception ex) {
                await IFramework.Get().Run(() => {
                    repo.LastError = ex.Message;
                    TryLoadInstalled(repo);
                    ConfigService.Get().Save();
                });
                return;
            }

            var path = CachePath(repo, latest.Tag);
            await IFramework.Get().Run(() => Apply(repo, latest.Tag, path));
        }
        finally {
            _updating.Remove(repo.Id);
        }
    }

    private void Apply(TweakRepo repo, string tag, string path) {
        var inspection = TweakPackMetadata.Inspect(path);
        if (!inspection.Ok) {
            repo.LastError = inspection.Error;
            TryLoadInstalled(repo);
            ConfigService.Get().Save();
            return;
        }

        if (_loaded.TryGetValue(repo.Id, out var loaded) && loaded.Tag == tag) {
            repo.LastError = null;
            ConfigService.Get().Save();
            return;
        }

        Unload(repo);
        repo.InstalledTag = tag;
        repo.LastError = null;
        LoadFile(repo, path);
        ConfigService.Get().Save();
    }

    private bool TryLoadInstalled(TweakRepo repo) {
        if (repo.InstalledTag is not { } tag)
            return false;
        if (_loaded.TryGetValue(repo.Id, out var loaded) && loaded.Tag == tag)
            return true;

        var path = CachePath(repo, tag);
        if (!File.Exists(path))
            return false;

        var inspection = TweakPackMetadata.Inspect(path);
        if (!inspection.Ok) {
            repo.LastError = inspection.Error;
            return false;
        }

        Unload(repo);
        repo.LastError = null;
        LoadFile(repo, path);
        return true;
    }

    private void LoadLocal(TweakRepo repo) {
        var path = repo.LocalPath!;
        Watch(repo, path);
        if (!File.Exists(path)) {
            repo.LastError = "File not found.";
            return;
        }

        TweakPackInspection inspection;
        try {
            inspection = TweakPackMetadata.Inspect(path);
        }
        catch (IOException ex) {
            repo.LastError = ex.Message;
            return;
        }
        if (!inspection.Ok) {
            repo.LastError = inspection.Error;
            return;
        }

        repo.InstalledTag = $"local @ {File.GetLastWriteTime(path):HH:mm:ss}";
        repo.LastError = null;
        LoadFile(repo, path);
    }

    private void Watch(TweakRepo repo, string path) {
        var directory = Path.GetDirectoryName(path);
        if (_watchers.ContainsKey(repo.Id) || !Directory.Exists(directory))
            return;

        var watcher = new FileSystemWatcher(directory, Path.GetFileName(path)) {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
        };
        // builds fire several events per write, so only the last one within 500ms reloads
        var version = 0;
        void OnChanged(object _, FileSystemEventArgs __) {
            var current = Interlocked.Increment(ref version);
            IFramework.Get().RunOnTick(() => {
                if (current != Volatile.Read(ref version) || !ConfigService.Get().Config.Repos.Contains(repo))
                    return;
                Reload(repo);
                var ok = repo.LastError == null;
                INotificationManager.Get().AddNotification(new Notification {
                    Title = $"{Svc.Interface.Manifest.Name} - {Path.GetFileName(path)}",
                    Content = ok ? $"Reloaded {(_loaded.TryGetValue(repo.Id, out var pack) ? pack.Tweaks.Count : 0)} tweaks" : $"Reload failed: {repo.LastError}",
                    Type = ok ? NotificationType.Success : NotificationType.Error,
                });
            }, TimeSpan.FromMilliseconds(500));
        }
        watcher.Changed += OnChanged;
        watcher.Created += OnChanged;
        watcher.Renamed += OnChanged;
        watcher.EnableRaisingEvents = true;
        _watchers[repo.Id] = watcher;
    }

    private void LoadFile(TweakRepo repo, string path) {
        var context = new TweakPackLoadContext();
        LoadedPack? pack = null;
        try {
            using var stream = File.OpenRead(path);
            var assembly = context.LoadFromStream(stream);
            pack = new LoadedPack(context, repo.InstalledTag ?? "");
            _loaded[repo.Id] = pack;

            foreach (var type in GetLoadableTypes(assembly)) {
                if (type is not { IsClass: true, IsAbstract: false } || !typeof(Tweak).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) == null)
                    continue;

                TweakActivation.PackId = repo.Id;
                Tweak tweak;
                try {
                    tweak = (Tweak)Activator.CreateInstance(type)!;
                }
                catch (Exception ex) {
                    ex.Log($"Failed to initialize {type.Name} from {repo.Id}");
                    continue;
                }
                finally {
                    TweakActivation.PackId = null;
                }

                pack.Tweaks.Add(tweak);
                TweakService.Get().Add(tweak);
            }

            foreach (var tweak in pack.Tweaks)
                _ = tweak.StartAsync(CancellationToken.None);
        }
        catch (Exception ex) {
            repo.LastError = ex.Message;
            if (pack != null)
                Unload(repo);
            else
                context.Unload();
            ex.Log($"Failed to load tweak pack {repo.Id}");
        }
    }

    private void Unload(TweakRepo repo) {
        if (!_loaded.Remove(repo.Id, out var pack))
            return;

        foreach (var tweak in pack.Tweaks) {
            tweak.Dispose();
            TweakService.Get().Remove(tweak);
        }
        pack.Tweaks.Clear();
        pack.Context.Unload();
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly) {
        try {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex) {
            return ex.Types.Where(type => type != null)!;
        }
    }

    private static string CacheRoot => Path.Combine(Svc.Interface.GetPluginConfigDirectory(), "packs");

    private static string CachePath(TweakRepo repo, string tag)
        => Path.Combine(CacheRoot, repo.Owner, repo.Name, tag, GitHubPackClient.AssetName);

    private sealed class LoadedPack(TweakPackLoadContext context, string tag) {
        public TweakPackLoadContext Context { get; } = context;
        public string Tag { get; } = tag;
        public List<Tweak> Tweaks { get; } = [];
    }
}
