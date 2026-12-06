namespace ComplexTweaks.IPC;

public sealed partial class TextAdvanceIpc() : BaseIPC("TextAdvance", Nightmare), IPluginService {
    [Ipc] public partial bool EnableExternalControl(string pluginName, ExternalTerritoryConfig config);
    [Ipc] public partial bool DisableExternalControl(string pluginName);
    [Ipc] public partial bool IsInExternalControl();

    public sealed class ExternalTerritoryConfig {
        public bool? EnableQuestAccept;
        public bool? EnableQuestComplete;
        public bool? EnableRewardPick;
        public bool? EnableRequestHandin;
        public bool? EnableCutsceneEsc;
        public bool? EnableCutsceneSkipConfirm;
        public bool? EnableTalkSkip;
        public bool? EnableRequestFill;
        public bool? EnableAutoInteract;
    }
}
