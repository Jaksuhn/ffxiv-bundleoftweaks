namespace ComplexTweaks.IPC;

// reminding myself but the docs are in installedPlugins/Knightshopper/<ver>/docs/IPC.md
public sealed partial class KnightshopperIPC() : BaseIPC("Knightshopper", Dynamis + "knightmore"), IPluginService {
    public enum CurrencyId {
        BicolorGemstone = 0,
        Gil = 2,
        Hunt = 3,
        MGP = 4,
        PVP = 5,
        Scrip = 6,
        Tomestone = 7,
        Firmament = 8,
        Cosmocredits = 9,
        OccultCrescent = 10,
    }

    public enum StartResult {
        Started = 0,
        Busy = 1,
        InvalidCurrency = 2,
        EmptyList = 3,
        NotReady = 4,
        NotLoggedIn = 5,
        NotAllowed = 6,
        ItemUnavailable = 7,
        InvalidQuantity = 8,
        ListNotFound = 9,
    }

    public enum PurchaseState {
        Unknown = 0,
        Running = 1,
        CancellationRequested = 2,
        Succeeded = 3,
        Failed = 4,
        Cancelled = 5,
    }

    public readonly record struct StartResponse(StartResult Result, Guid OperationId, string Message) {
        public bool Started => Result == StartResult.Started;
    }

    public readonly record struct PurchaseStatus(PurchaseState State, int CurrentIndex, int TotalItems, uint CurrentItemId, string Message) {
        public bool IsFinished => State is PurchaseState.Succeeded or PurchaseState.Failed or PurchaseState.Cancelled or PurchaseState.Unknown;
    }

    [Ipc(Fallback = -1)] private partial int ApiVersion();
    [Ipc("Purchase.Start")] private partial (int Result, Guid OperationId, string Message) StartRaw(CurrencyId currency);
    [Ipc("Purchase.GetStatus")] private partial (int State, int CurrentIndex, int TotalItems, uint CurrentItemId, string Message) GetStatusRaw(Guid operationId);
    [Ipc("List.*")] private partial (Guid Id, string Name)[]? GetShoppingLists(CurrencyId currency); // null = older version without lists

    public bool IsAvailable => ApiVersion() >= 0;
    [Ipc] public partial bool IsBusy { get; }

    public bool HasShoppingList(CurrencyId currency) => IsAvailable && GetShoppingLists(currency) is not { Length: 0 };

    public StartResponse Start(CurrencyId currency) {
        if (!IsAvailable)
            return new(StartResult.NotReady, Guid.Empty, "Knightshopper not loaded");
        var r = StartRaw(currency);
        return new((StartResult)r.Result, r.OperationId, r.Message);
    }

    public PurchaseStatus GetStatus(Guid operationId) {
        if (!IsAvailable)
            return new(PurchaseState.Unknown, 0, 0, 0, "Knightshopper not loaded");
        var s = GetStatusRaw(operationId);
        return new((PurchaseState)s.State, s.CurrentIndex, s.TotalItems, s.CurrentItemId, s.Message);
    }

    [Ipc("Purchase.*")] public partial bool Cancel(Guid operationId);
}
