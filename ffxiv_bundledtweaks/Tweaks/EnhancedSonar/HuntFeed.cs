using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin;
using Lumina.Excel.Sheets;

namespace ComplexTweaks.Tweaks;

public sealed record HuntSighting(
    string Key, // same for life of the spawn
    string Name,
    string Rank,
    int Level,
    uint NameId, // only from huntalerts
    uint WorldId,
    uint TerritoryId,
    uint? Instance, // null when unknown: faloop reports i1 for instance-less zones too
    Vector3? Position, // no height from huntalerts or might be missing or (0, 0)
    DateTime Seen,
    string Source,
    DateTime? Announced, // when faloop posted it
    object? SonarState); // RelayState<HuntRelay> for DrawHunt, for faloop only marks

public sealed class HuntFeed : IDisposable {
    private static readonly TimeSpan HuntAlertsLifetime = TimeSpan.FromMinutes(30);

    public event Action<HuntSighting>? Found;
    public event Action<HuntSighting>? Updated;
    public event Action<HuntSighting>? Dead;

    private readonly Dictionary<string, string> _messageIds = []; // HuntAlerts message id -> live key
    private readonly Dictionary<string, long> _killed = []; // sonar relay key -> unix ms HuntAlerts reported it dead
    private readonly Dictionary<string, HuntSighting> _live = [];
    private readonly Dictionary<string, string> _aliases = []; // sonar relay key -> key of the HuntAlerts sighting it took over
    private readonly System.Threading.Lock _lock = new();
    private System.Action? _unsubscribeSonar;

    public HuntFeed() {
        HuntAlertsIPC.Get().OnHuntAlert += OnHuntAlert;
        HuntAlertsIPC.Get().OnDeath += OnHuntAlertDeath;
        Svc.Interface.ActivePluginsChanged += OnPluginsChanged;
        AttachSonar();
    }

    public void Dispose() {
        HuntAlertsIPC.Get().OnHuntAlert -= OnHuntAlert;
        HuntAlertsIPC.Get().OnDeath -= OnHuntAlertDeath;
        Svc.Interface.ActivePluginsChanged -= OnPluginsChanged;
        DetachSonar();
    }

    public List<HuntSighting> Alive(string? rank = null, uint? worldId = null, uint? territoryId = null) {
        lock (_lock) {
            ExpireAlerts();
            return [.. _live.Values.Where(h => (rank is null || h.Rank == rank) && (worldId is null || h.WorldId == worldId) && (territoryId is null || h.TerritoryId == territoryId))];
        }
    }

    public void Forget(HuntSighting sighting) => Forget(sighting.Key);

    private void Forget(string key) {
        lock (_lock) {
            key = _aliases.GetValueOrDefault(key, key);
            _live.Remove(key);
            foreach (var alias in _aliases.Where(a => a.Value == key).Select(a => a.Key).ToList())
                _aliases.Remove(alias);
        }
    }

    public static bool SameSpawn(HuntSighting a, HuntSighting b)
        => a.Rank == b.Rank && a.WorldId == b.WorldId && a.TerritoryId == b.TerritoryId && ((a.Instance ?? 0) <= 1 && (b.Instance ?? 0) <= 1 || a.Instance == b.Instance);

    private void OnPluginsChanged(IActivePluginsChangedEventArgs args) {
        if (!args.AffectedInternalNames.Contains("SonarPlugin")) return;
        DetachSonar();
        lock (_lock) {
            foreach (var key in _live.Where(kv => kv.Value.Source == "Sonar").Select(kv => kv.Key).ToList())
                _live.Remove(key);
            _aliases.Clear();
            _killed.Clear();
            // refresh synthed states for new assembly
            foreach (var (key, alert) in _live.ToList())
                _live[key] = alert with { SonarState = SonarHunt(alert)?.State };
        }
        AttachSonar();
    }

    private void AttachSonar() {
        if (!SonarIPC.Get().IsLoaded) return;
        try {
            _unsubscribeSonar = SonarIPC.Get().Subscribe(OnSonar, Forget);
            // seed what Sonar's window lists without raising events
            foreach (var entry in SonarIPC.Get().GetHunts().Where(h => h.Alive))
                Apply(entry);
        }
        catch (Exception ex) {
            IPluginLog.Get().Error(ex, $"[{nameof(HuntFeed)}] Failed to attach to Sonar");
        }
    }

    private void DetachSonar() {
        try { _unsubscribeSonar?.Invoke(); }
        catch (Exception ex) { IPluginLog.Get().Debug($"[{nameof(HuntFeed)}] Sonar unsubscribe failed: {ex.Message}"); }
        _unsubscribeSonar = null;
    }

    private void OnSonar(SonarIPC.HuntEntry entry) {
        try {
            if (Apply(entry) is ( { } ev, var sighting))
                ev(sighting);
        }
        catch (Exception ex) {
            IPluginLog.Get().Error(ex, $"[{nameof(HuntFeed)}] Sonar event for {entry.Name} failed");
        }
    }

    private (Action<HuntSighting>? Event, HuntSighting Sighting)? Apply(SonarIPC.HuntEntry entry) {
        if (entry.Rank is not ("S" or "SS" or "SSMinion")) return null;
        lock (_lock) {
            var key = _aliases.GetValueOrDefault(entry.Key, entry.Key);
            _live.TryGetValue(key, out var existing);
            var sighting = new HuntSighting(key, entry.Name, entry.Rank, entry.Level, existing?.NameId ?? 0, entry.WorldId, entry.TerritoryId, entry.InstanceId, entry.Position, existing?.Seen ?? (entry.LastFound > 0 ? DateTime.UnixEpoch.AddMilliseconds(entry.LastFound) : DateTime.UtcNow), "Sonar", existing?.Announced, entry.State);
            if (existing is null && _live.Values.FirstOrDefault(h => h.Source == "HuntAlerts" && SameSpawn(h, sighting)) is { } alert) {
                existing = alert;
                sighting = sighting with { Key = alert.Key, NameId = alert.NameId, Seen = alert.Seen, Announced = alert.Announced };
            }

            // Sonar can keep reporting a spawn HuntAlerts already called dead; a later find is a new spawn
            if (_killed.TryGetValue(entry.Key, out var killedAt)) {
                if (entry.Alive && entry.LastFound <= killedAt) return null;
                _killed.Remove(entry.Key);
            }

            if (!entry.Alive) {
                _aliases.Remove(entry.Key);
                if (existing is null) return null;
                _live.Remove(existing.Key);
                return (Dead, sighting);
            }

            if (sighting.Key != entry.Key)
                _aliases[entry.Key] = sighting.Key;
            _live[sighting.Key] = sighting;
            return (existing is null ? Found : Updated, sighting);
        }
    }

    private void OnHuntAlert(HuntAlertsIPC.HuntAlertMessage message) {
        IPluginLog.Get().Debug($"[{nameof(HuntFeed)}] HuntAlerts message: {message}");
        if (message.HuntType != "srank") return;
        var territoryId = message.StartingTerritoryTypeId != 0 ? message.StartingTerritoryTypeId
            : Aetheryte.TryGetRow(message.StartingAetheryteId, out var aetheryte) ? aetheryte.Territory.RowId : 0;
        if (message.HuntWorldId == 0 || territoryId == 0) {
            IPluginLog.Get().Debug($"[{nameof(HuntFeed)}] Ignoring HuntAlerts post without a world/zone");
            return;
        }

        Vector3? position = null;
        if (message.MapLocationCoords is { } coords && TerritoryType.TryGetRow(territoryId, out var territory)) {
            var link = new MapLinkPayload(territoryId, territory.Map.RowId, coords.X, coords.Y);
            position = new Vector3(link.RawX / 1000f, 0, link.RawY / 1000f);
        }

        var sighting = new HuntSighting(
            Key: $"huntalerts:{message.HuntWorldId}:{territoryId}:{message.Instance}:{message.PostedEpoch}",
            Name: message.CreatureNameId is { } id && BNpcName.TryGetRow(id, out var row) ? row.Singular.ToString() : "S Rank",
            Rank: "S",
            Level: 0,
            NameId: message.CreatureNameId ?? 0,
            WorldId: message.HuntWorldId,
            TerritoryId: territoryId,
            Instance: message.Instance > 1 ? (uint)message.Instance : null,
            Position: position,
            Seen: message.PostedTime == default ? DateTime.UtcNow : message.PostedTime.UtcDateTime,
            Source: "HuntAlerts",
            Announced: DateTime.UtcNow,
            SonarState: null);
        if (SonarHunt(sighting) is { } hunt)
            sighting = sighting with { Name = hunt.Name, Level = hunt.Level, SonarState = hunt.State };

        IPluginLog.Get().Debug($"[{nameof(HuntFeed)}] HuntAlerts S rank: {sighting}");
        Action<HuntSighting>? ev;
        lock (_lock) {
            ExpireAlerts();
            if (_live.Values.FirstOrDefault(h => SameSpawn(h, sighting)) is { } existing) {
                if (existing.Announced != null) return; // repeat post
                // sonar saw it first, just flag it as announced
                sighting = existing with { NameId = existing.NameId != 0 ? existing.NameId : sighting.NameId, Announced = sighting.Announced };
                IPluginLog.Get().Debug($"[{nameof(HuntFeed)}] Flagged {sighting.Name} ({sighting.Key}) as announced");
                ev = Updated;
            }
            else ev = Found;
            _live[sighting.Key] = sighting;
            if (!string.IsNullOrEmpty(message.MessageId))
                _messageIds[message.MessageId] = sighting.Key;
        }
        try { ev?.Invoke(sighting); }
        catch (Exception ex) { IPluginLog.Get().Error(ex, $"[{nameof(HuntFeed)}] HuntAlerts event for {sighting.Name} failed"); }
    }

    // gives HuntAlerts sightings Sonar's name/level and lets Sonar draw them
    private static SonarIPC.HuntEntry? SonarHunt(HuntSighting alert) {
        try {
            return SonarIPC.Get().CreateHunt(alert.Rank, alert.WorldId, alert.TerritoryId, alert.Instance, alert.Position, alert.NameId == 0 ? null : alert.NameId);
        }
        catch (Exception ex) {
            IPluginLog.Get().Debug($"[{nameof(HuntFeed)}] Couldn't build a Sonar state for {alert.Name}: {ex.Message}");
            return null;
        }
    }

    private void OnHuntAlertDeath(HuntAlertsIPC.SRankDeathMessage message) {
        IPluginLog.Get().Debug($"[{nameof(HuntFeed)}] HuntAlerts death: {message}");
        HuntSighting? dead;
        lock (_lock) {
            // by message id, else the same mark on that world/instance
            dead = _messageIds.Remove(message.MessageId ?? "", out var key) && _live.TryGetValue(key, out var byId) ? byId
                : _live.Values.FirstOrDefault(h => h.WorldId == message.HuntWorldId
                    && (message.CreatureNameId is { } id && h.NameId == id || h.Name.Equals(message.CreatureName, StringComparison.OrdinalIgnoreCase))
                    && ((h.Instance ?? 0) <= 1 && message.Instance <= 1 || h.Instance == message.Instance));
            if (dead is null) return;
            _live.Remove(dead.Key);
            var killedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var alias in _aliases.Where(a => a.Value == dead.Key).Select(a => a.Key).ToList()) {
                _aliases.Remove(alias);
                _killed[alias] = killedAt;
            }
            if (dead.Source == "Sonar")
                _killed[dead.Key] = killedAt;
        }
        try { Dead?.Invoke(dead); }
        catch (Exception ex) { IPluginLog.Get().Error(ex, $"[{nameof(HuntFeed)}] HuntAlerts death event for {dead.Name} failed"); }
    }

    private void ExpireAlerts() {
        foreach (var key in _live.Where(kv => kv.Value.Source == "HuntAlerts" && DateTime.UtcNow - kv.Value.Seen > HuntAlertsLifetime).Select(kv => kv.Key).ToList())
            _live.Remove(key);
        foreach (var id in _messageIds.Where(kv => !_live.ContainsKey(kv.Value)).Select(kv => kv.Key).ToList())
            _messageIds.Remove(id);
    }
}
