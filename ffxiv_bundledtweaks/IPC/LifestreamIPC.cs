namespace ComplexTweaks.IPC;

public sealed partial class LifestreamIPC() : BaseIPC("Lifestream", Nightmare), IPluginService {
    [Ipc] public partial bool IsBusy();
    [Ipc] public partial void ExecuteCommand(string command);
}
