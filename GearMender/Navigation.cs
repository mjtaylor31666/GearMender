using System.Numerics;
using Dalamud.Plugin.Ipc;

namespace GearMender;

internal sealed class Navigation
{
    private readonly ICallGateSubscriber<bool> ready = Plugin.PI.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
    private readonly ICallGateSubscriber<bool> running = Plugin.PI.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
    private readonly ICallGateSubscriber<bool> pending = Plugin.PI.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");
    private readonly ICallGateSubscriber<Vector3, bool, float, bool> move = Plugin.PI.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo");
    private readonly ICallGateSubscriber<object> stop = Plugin.PI.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
    private readonly ICallGateSubscriber<Vector3, bool, float, Vector3?> floor = Plugin.PI.GetIpcSubscriber<Vector3, bool, float, Vector3?>("vnavmesh.Query.Mesh.PointOnFloor");
    public Vector3? Floor(Vector3 position) { try { return floor.InvokeFunc(position, false, 5f); } catch { return null; } }
    public bool Available => Plugin.PI.InstalledPlugins.Any(p => p.InternalName.Equals("vnavmesh", StringComparison.OrdinalIgnoreCase) && p.IsLoaded);
    public bool Ready => Try(() => ready.InvokeFunc());
    public bool Active => Try(() => running.InvokeFunc() || pending.InvokeFunc());
    public bool Walk(Vector3 position) => Try(() => move.InvokeFunc(position, false, 2.3f));
    public void Stop() { try { stop.InvokeAction(); } catch { } }
    private static bool Try(Func<bool> operation) { try { return operation(); } catch { return false; } }
}
