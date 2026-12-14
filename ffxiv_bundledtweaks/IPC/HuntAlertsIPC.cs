using Dalamud.Plugin.Ipc;

namespace ComplexTweaks.IPC;

public sealed class HuntAlertsIPC : BaseIPC, IPluginService, IDisposable {
    public record struct HuntAlertMessage(
        string Message,
        string HuntType,
        string HuntKind,
        uint HuntWorldId,
        uint CurrentWorldId,
        uint CurrentWorldRegionGroupId,
        uint HuntWorldRegionGroupId,
        DateTimeOffset PostedTime,
        long PostedEpoch,
        uint StartingAetheryteId,
        uint StartingTerritoryTypeId,
        int Instance,
        Vector2? MapLocationCoords,
        uint? CreatureNameId,
        string? MessageId);

    public sealed record SRankDeathMessage(string World, uint HuntWorldId, string CreatureName, uint? CreatureNameId, int Instance, long DeathEpoch, string MessageId);

    public event Action<HuntAlertMessage>? OnHuntAlert;
    public event Action<SRankDeathMessage>? OnDeath;

    private readonly ICallGateSubscriber<HuntAlertMessage, object> _onHuntAlert;
    private readonly ICallGateSubscriber<SRankDeathMessage, object> _onDeath;

    public HuntAlertsIPC() : base("HuntAlerts", Dynamis + "asuna") {
        _onHuntAlert = Svc.Interface.GetIpcSubscriber<HuntAlertMessage, object>("HuntAlerts.OnHuntAlertMessageReceived");
        _onDeath = Svc.Interface.GetIpcSubscriber<SRankDeathMessage, object>("HuntAlerts.OnDeath");
        _onHuntAlert.Subscribe(RaiseHuntAlert);
        _onDeath.Subscribe(RaiseDeath);
    }

    public void Dispose() {
        _onHuntAlert.Unsubscribe(RaiseHuntAlert);
        _onDeath.Unsubscribe(RaiseDeath);
    }

    private void RaiseHuntAlert(HuntAlertMessage message) => Raise(OnHuntAlert, message.MapLocationCoords == Vector2.Zero ? message with { MapLocationCoords = null } : message);
    private void RaiseDeath(SRankDeathMessage message) => Raise(OnDeath, message);

    private static void Raise<T>(Action<T>? handlers, T message) {
        foreach (var handler in handlers?.GetInvocationList().Cast<Action<T>>() ?? []) {
            try { handler(message); }
            catch (Exception ex) { IPluginLog.Get().Error(ex, $"[{nameof(HuntAlertsIPC)}] {typeof(T).Name} handler failed"); }
        }
    }
}
