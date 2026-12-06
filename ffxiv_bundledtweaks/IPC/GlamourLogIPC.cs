namespace ComplexTweaks.IPC;

[Flags]
public enum GlamourLogStoreTargets {
    None = 0,
    Armoire = 1 << 0,
    Dresser = 1 << 1,
}

public sealed partial class GlamourLogIPC() : BaseIPC("GlamourLog", Croizat), IPluginService {
    [Ipc] public partial bool IsItemOwned(uint itemId);
    [Ipc] public partial bool IsItemStorable(uint itemId);
    [Ipc] public partial bool IsSetComplete(uint setItemId);
    [Ipc] public partial List<uint> GetArmoireItemIds();
    [Ipc] public partial GlamourLogStoreTargets HasAnythingToStore();
    [Ipc] public partial bool ReadyToStore();
    [Ipc] public partial bool EntrustAll();
    [Ipc] public partial bool IsBusy();
}
