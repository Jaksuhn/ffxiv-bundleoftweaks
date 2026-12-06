using System.Threading.Tasks;

namespace ComplexTweaks.IPC;

public sealed partial class BossModIPC() : BaseIPC("BossMod", Veyn), IPluginService {
    [Ipc("Presets.*")] public partial string? Get(string name);
    [Ipc("Presets.*")] public partial bool Create(string presetSerialized, bool overwrite);
    [Ipc("Presets.*")] public partial string GetActive();
    [Ipc("Presets.*")] public partial bool SetActive(string name);
    [Ipc("Presets.*")] public partial bool ClearActive();
    [Ipc("Presets.*")] public partial List<string> GetActiveList();
    [Ipc("Presets.*")] public partial bool Activate(string name);
    [Ipc("Presets.*")] public partial bool Deactivate(string name);
    [Ipc("Presets.*")] public partial bool SetActiveList(List<string> names);
    [Ipc("Presets.*")] public partial bool AddTransientStrategy(string presetName, string moduleTypeName, string trackName, string value);

    [Ipc("ObstacleMap.*")] public partial bool Generate(Vector3 centerWorld, float radius, bool writeToFile);
    [Ipc("ObstacleMap.*", Fallback = TaskStatus.Canceled)] public partial TaskStatus GetGenerationStatus();
    [Ipc("ObstacleMap.*")] public partial bool HasTempMap();
    [Ipc("ObstacleMap.*")] public partial bool ClearTempMap();
    [Ipc("ObstacleMap.*")] public partial BitmapQuality? EvaluateTempMapQuality();

    public readonly record struct BitmapQuality(
        float BlockedFraction, // amount of cells blocked (higher = less navigable)
        float LargestPassableComponentFraction, // amount of valid cells clustered in one area (higher = more navigable)
        float TinyPassableComponentFraction, // amount of valid cells in tiny clusters (higher = more fragmented)
        float SpeckleFraction, // amount of isolated cells with no neighbors of the same type (higher = noiser)
        int PassableComponents // count of passable regions (higher = more fragmented)
    ) {
        public bool BlockedIdeal => BlockedFraction < 0.85f;
        public bool LargestCompIdeal => LargestPassableComponentFraction < 0.5f;
        public bool TinyCompIdeal => TinyPassableComponentFraction < 0.03f;
        public bool SpeckleIdeal => SpeckleFraction < 0.003f;
        public bool IsBad => !BlockedIdeal || !LargestCompIdeal || !TinyCompIdeal || !SpeckleIdeal;
        public override string ToString() => $"Blocked: {BlockedFraction:P1}/{BlockedIdeal}, LargestComp: {LargestPassableComponentFraction:P1}/{LargestCompIdeal}, TinyComp: {TinyPassableComponentFraction:P1}/{TinyCompIdeal}, Speckle: {SpeckleFraction:P1}/{SpeckleIdeal}, PassableComps: {PassableComponents}";
    }

    public class Modules {
        public const string AutoFarm = "BossMod.Autorotation.MiscAI.AutoFarm";
    }
}
