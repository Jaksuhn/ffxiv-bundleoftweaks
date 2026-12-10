using System.Threading.Tasks;

namespace ComplexTweaks.IPC;

public sealed partial class NavmeshIPC() : BaseIPC("vnavmesh", Veyn), IPluginService {
    [Ipc("Nav.*")] public partial bool IsReady { get; }
    [Ipc("Nav.*", Fallback = -1f)] public partial float BuildProgress { get; }

    [Ipc("Nav.*")] public partial Task<List<Vector3>>? Pathfind(Vector3 from, Vector3 to, bool fly);

    [Ipc("Path.*")] public partial void MoveTo(List<Vector3> waypoints, bool fly);
    [Ipc("Path.*")] public partial void Stop();
    [Ipc("Path.*")] public partial bool IsRunning();

    [Ipc("SimpleMove.*")] public partial bool PathfindInProgress { get; }
    [Ipc("SimpleMove.*")] public partial bool PathfindAndMoveTo(Vector3 dest, bool fly = false);

    [Ipc("Query.Mesh.*")] public partial Vector3? PointOnFloor(Vector3 p, bool allowUnlandable = false, float halfExtentXZ = 5);
    [Ipc("Query.Mesh.*")] public partial Vector3? NearestPointReachable(Vector3 p, float halfExtentXZ = 5, float halfExtentY = 5);
    [Ipc("Query.Mesh.*")] public partial Vector3? FlagToPoint();
}
