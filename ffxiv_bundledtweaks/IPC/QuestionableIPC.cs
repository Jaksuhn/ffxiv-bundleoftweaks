namespace ComplexTweaks.IPC;

public sealed partial class QuestionableIPC() : BaseIPC("Questionable", Punish), IPluginService {
    [Ipc] public partial List<string> GetCurrentlyActiveEventQuests();
    [Ipc] public partial bool StartSingleQuest(string questId);
}
