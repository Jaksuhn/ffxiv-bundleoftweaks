using Dalamud.Plugin;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;

namespace ComplexTweaks.IPC;

public sealed class SonarIPC() : BaseIPC("SonarPlugin"), IPluginService {
    public readonly record struct HuntEntry(string Key, string Name, string Rank, int Level, uint WorldId, uint TerritoryId, uint InstanceId, Vector3 Position, bool Alive, double LastSeen, double LastFound, object State);

    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    // this is after filters, not the raw list
    public List<HuntEntry> GetHunts(string? rank = null) {
        var result = new List<HuntEntry>();
        if (GetService("SonarPlugin.Trackers.RelayTrackerViews") is not { } views) return result;

        var view = rank is null ? Get(views, "Hunts") : GetRankView(views, rank);
        if (view is null || Get(Get(view, "Data"), "States") is not IEnumerable states) return result;

        foreach (var kv in states)
            result.Add(Parse(Get(kv, "Value")!));
        return result;
    }

    public Action? Subscribe(Action<HuntEntry> updated, Action<string> removed) {
        if (GetPluginInstance() is not { } plugin) return null;
        var tracker = Get(Get(Get(plugin, "Client"), "Trackers"), "Hunts")!;
        List<Action> unsubscribe = [];
        foreach (var name in (string[])["Found", "Updated", "Dead"])
            unsubscribe.Add(AddHandler(tracker, name, args => updated(Parse(args[0]!))));
        // Action<IRelayTrackerData<HuntRelay>, RelayState<HuntRelay>>
        unsubscribe.Add(AddHandler(Get(tracker, "Data")!, "Removed", args => removed((string)Get(Get(args[1], "Relay"), "RelayKey")!)));
        return () => unsubscribe.ForEach(u => u());
    }

    public HuntEntry? CreateHunt(string rank, uint worldId, uint zoneId, uint? instanceId, Vector3? position, uint? nameId) {
        if (GetPluginInstance() is not { } plugin) return null;
        var client = Get(plugin, "Client")!;
        var database = client.GetType().Assembly.GetType("Sonar.Data.Database")!;
        if (database.GetProperty("Hunts", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is not IEnumerable hunts) return null;

        object? row = null;
        foreach (var kv in hunts) {
            var hunt = Get(kv, "Value")!;
            if (nameId is { } id && (uint)Get(hunt, "Id")! == id) {
                row = hunt;
                break;
            }
            if (row == null && Get(hunt, "Rank")!.ToString() == rank && Get(hunt, "ZoneIds") is IEnumerable<uint> zones && zones.Contains(zoneId))
                row = hunt;
        }
        if (row == null) return null;

        var (relayType, stateType) = HuntTypes(client);
        var relay = Activator.CreateInstance(relayType)!;
        Set(relay, "Id", Get(row, "Id"));
        Set(relay, "WorldId", worldId);
        Set(relay, "ZoneId", zoneId);
        Set(relay, "InstanceId", instanceId ?? 0); // 0 = no instance symbol
        var pos = position ?? Vector3.Zero;
        Set(relay, "Coords", Activator.CreateInstance(Get(relay, "Coords")!.GetType(), pos.X, pos.Z, pos.Y)); // SonarVector3: X/Y horizontal, Z height
        Set(relay, "CurrentHp", 1u);
        Set(relay, "MaxHp", 1u);
        return Parse(Activator.CreateInstance(stateType, relay)!);
    }

    private static (Type Relay, Type State) HuntTypes(object client) {
        var sonar = client.GetType().Assembly;
        var relay = sonar.GetType("Sonar.Relays.HuntRelay")!;
        return (relay, sonar.GetType("Sonar.Trackers.RelayState`1")!.MakeGenericType(relay));
    }

    private static Action AddHandler(object target, string eventName, Action<object?[]> callback) {
        var ev = target.GetType().GetEvent(eventName, BindingFlags.Instance | BindingFlags.Public)!;
        var parameters = ev.EventHandlerType!.GetMethod("Invoke")!.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
        var args = Expression.NewArrayInit(typeof(object), parameters.Select(p => Expression.Convert(p, typeof(object))));
        var del = Expression.Lambda(ev.EventHandlerType, Expression.Invoke(Expression.Constant(callback), args), parameters).Compile();
        ev.AddEventHandler(target, del);
        return () => ev.RemoveEventHandler(target, del);
    }

    private static HuntEntry Parse(object state) {
        var relay = Get(state, "Relay");
        var info = Get(relay, "Info"); // null for missing ids
        var coords = Get(relay, "Coords")!; // SonarVector3: X/Y horizontal, Z height
        var ct = coords.GetType();
        return new HuntEntry(
            Key: (string)Get(relay, "RelayKey")!,
            Name: info is null ? "?" : Get(info, "Name")?.ToString() ?? "?",
            Rank: info is null ? "" : Get(info, "Rank")?.ToString() ?? "",
            Level: info is null ? 0 : (int)Get(info, "Level")!,
            WorldId: (uint)Get(relay, "WorldId")!,
            TerritoryId: (uint)Get(relay, "ZoneId")!,
            InstanceId: (uint)Get(relay, "InstanceId")!,
            Position: new Vector3((float)ct.GetField("X")!.GetValue(coords)!, (float)ct.GetField("Z")!.GetValue(coords)!, (float)ct.GetField("Y")!.GetValue(coords)!),
            Alive: (uint)Get(relay, "CurrentHp")! != 0,
            LastSeen: (double)Get(state, "LastSeen")!,
            LastFound: (double)Get(state, "LastFound")!,
            State: state);
    }

    public bool Remove(string key) {
        if (GetPluginInstance() is not { } plugin) return false;
        var data = Get(Get(Get(Get(plugin, "Client"), "Trackers"), "Hunts"), "Data")!;
        return data.GetType().GetMethod("Remove", [typeof(string)])?.Invoke(data, [key]) is true;
    }

    private static object? GetRankView(object views, string rank) {
        if (Get(views, "HuntsByRank") is not IEnumerable byRank) return null;
        foreach (var kv in byRank) {
            if (Get(kv, "Key")?.ToString() == rank)
                return Get(kv, "Value");
        }
        return null;
    }

    // SonarPlugin.GUI.SonarMainWindow
    public object? GetService(string typeName) {
        if (GetPluginInstance() is not { } plugin) return null;
        if (GetField(plugin, "_container") is not IServiceProvider container) return null;
        return plugin.GetType().Assembly.GetType(typeName) is { } type ? container.GetService(type) : null;
    }

    private object? GetPluginInstance() {
        var dalamud = typeof(IDalamudPluginInterface).Assembly;
        var pmType = dalamud.GetType("Dalamud.Plugin.Internal.PluginManager")!;
        var pm = dalamud.GetType("Dalamud.Service`1")!.MakeGenericType(pmType).GetMethod("Get", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
        if (Get(pm, "InstalledPlugins") is not IEnumerable plugins) return null;
        foreach (var lp in plugins) {
            if ((string?)Get(lp, "InternalName") == Name)
                return GetField(lp, "instance");
        }
        return null;
    }

    private static object? Get(object? obj, string name) {
        ArgumentNullException.ThrowIfNull(obj, name);
        for (var t = obj.GetType(); t != null; t = t.BaseType) {
            if (t.GetProperty(name, Flags) is { } p)
                return p.GetValue(obj);
        }
        throw new MissingMemberException(obj.GetType().FullName, name);
    }

    private static void Set(object obj, string name, object? value) {
        for (var t = obj.GetType(); t != null; t = t.BaseType) {
            if (t.GetProperty(name, Flags) is { CanWrite: true } p) {
                p.SetValue(obj, value);
                return;
            }
        }
        throw new MissingMemberException(obj.GetType().FullName, name);
    }

    private static object? GetField(object obj, string name) {
        for (var t = obj.GetType(); t != null; t = t.BaseType) {
            if (t.GetField(name, Flags) is { } f)
                return f.GetValue(obj);
        }
        throw new MissingMemberException(obj.GetType().FullName, name);
    }
}
