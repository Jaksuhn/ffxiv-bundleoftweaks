namespace ComplexTweaks.IPC;

[Ipc("AllaganTools")]
public sealed partial class AllaganToolsIPC() : BaseIPC("InventoryTools", "https://kamori.goats.dev/Plugin/PluginMaster"), IPluginService {
    [Ipc] public partial bool IsInitialized();

    // active character plus its retainers
    [Ipc] public partial HashSet<ulong> GetCharactersOwnedByActive(bool includeOwner);

    // InventoryItem.ToNumeric: [Container, Slot, ItemId, Quantity, ...]
    [Ipc("GetCharacterItems")] private partial HashSet<ulong[]> GetCharacterItemsRaw(ulong characterId);
    public IEnumerable<(uint Item, uint Quantity)> GetCharacterItems(ulong characterId) => GetCharacterItemsRaw(characterId).Select(i => ((uint)i[2], (uint)i[3]));
}
