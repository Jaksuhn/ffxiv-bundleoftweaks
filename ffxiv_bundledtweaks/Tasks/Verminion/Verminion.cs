using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System.Threading.Tasks;
using CompanionSheet = Lumina.Excel.Sheets.Companion;
using CompanionTransient = Lumina.Excel.Sheets.CompanionTransient;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace ComplexTweaks.Tasks.Verminion;

// obligatory TODO: use cs fields
[RunnableTask]
public sealed class Verminion : TaskBase {
    private readonly bool hub = ConfigService.Get().GetTweakConfig<Tweaks.MultiboxToolsConfig>(nameof(Tweaks.MultiboxTools)).ActAsHub;
    private int matches;

    protected override async Task Execute() {
        using var scope = BeginScope(nameof(Verminion));
        try {
            while (true) {
                Status = $"Waiting for a match ({matches} played)";
                await WaitUntil(() => InMatch, "WaitForMatch", timeout: TimeSpan.FromHours(1));
                await Fight();
                await Finish();
                matches++;
            }
        }
        finally {
            IChatGui.Get().Print($"[Verminion] Stopped after {matches} match(es).");
        }
    }

    private static unsafe bool InMatch => Director() != null;

    private static unsafe GoldSaucerDirector* Director() {
        foreach (var d in EventFramework.Instance()->DirectorModule.DirectorList) {
            var director = d.Value;
            if (director != null && director->EventHandlerInfo != null && director->EventHandlerInfo->EventId.ContentId == EventHandlerContent.GoldSaucerDirector && director->ContentId == 7)
                return (GoldSaucerDirector*)director;
        }
        return null;
    }

    private async Task Fight() {
        using var scope = BeginScope(nameof(Fight));
        targets.Clear();
        bool? throwing = null;
        while (true) {
            unsafe {
                var director = Director();
                if (director == null || MemoryHelper.ReadField<int>(director, 1576) > 5) // phase
                    return;
                var phase = MemoryHelper.ReadField<int>(director, 1576);
                if (phase is 3 or 5 && (throwing ??= ShouldThrow()) is { } lose) {
                    // lose is just occasionally wander between search eye and shield to not be afk but also not interfere with the hub
                    if (lose) {
                        Summon(director, false, 60);
                        if (phase == 5)
                            Idle(director);
                    }
                    else {
                        if (phase == 5)
                            AimGate(director);
                        Summon(director, true, 240);
                        if (phase == 5)
                            Attack(director);
                    }
                }
            }
            Status = $"Match {matches + 1}{throwing switch { true => " (throwing)", false => " (attacking)", _ => "" }}";
            await DelayMs(250);
        }
    }

    // null until opp is visible
    // throw the game when an mbt peer is the opp and you're not the hub, otherwise try to win
    private bool? ShouldThrow() {
        if (hub)
            return false;
        var me = IObjectTable.Get().LocalPlayer;
        if (IObjectTable.Get().OfType<IPlayerCharacter>().FirstOrDefault(p => p.EntityId != me?.EntityId) is not { } opponent)
            return null;
        var peers = TweakService.Get().Tweaks.OfType<Tweaks.MultiboxTools>().FirstOrDefault()?.PeerCharacters() ?? [];
        var lose = peers.Contains((opponent.Name.TextValue, (ushort)opponent.HomeWorld.RowId));
        Log($"Opponent {opponent.Name}: {(lose ? "MultiboxTools peer, throwing" : "not a peer, attacking")}");
        return lose;
    }

    private static unsafe void Summon(GoldSaucerDirector* director, bool win, int limit) {
        var setup = MemoryHelper.ReadField<int>(director, 1576) == 3;
        var queued = MemoryHelper.ReadField<byte>(director, 1716); // summon queued count
        if (setup ? queued >= 10 : queued != 0 || MemoryHelper.ReadField<byte>(director, 1719) != 0) // summon pending
            return;
        var sheet = IDataManager.Get().GetExcelSheet<CompanionSheet>();
        var pick = GoldSaucerModule.Instance()->HotbarMinions.ToArray()
            .Where(id => id != 0 && sheet.HasRow(id))
            .OrderByDescending(id => win && (CompanionTransient.GetRowOrNull(id)?.StrengthArcana ?? false)) // return a shitty/the first minion if we're trying to throw
            .ThenBy(id => sheet.GetRow(id).Cost)
            .FirstOrDefault();
        if (pick == 0)
            return;
        var cost = (int)MemoryHelper.ReadField<byte>(director, 1721);
        for (var i = 0; i < queued; i++)
            cost += sheet.GetRowOrDefault(MemoryHelper.ReadField<uint>(director, 1640 + 8 * i))?.Cost ?? 0;
        var cap = setup ? (MemoryHelper.ReadField<byte>(director, 1582) == 8 ? 120 : 60) : 240; // during setup the cap is 60, or 120 if the rule at +1582 is 8; during battle it's always 240
        if (cost + sheet.GetRow(pick).Cost <= Math.Min(cap, limit))
            ActionManager.Instance()->UseAction(ActionType.Companion, pick);
    }

    private unsafe void Idle(GoldSaucerDirector* director) {
        if (Environment.TickCount64 < nextShuffle)
            return;
        nextShuffle = Environment.TickCount64 + 8000;
        var playerId = IObjectTable.Get().LocalPlayer!.EntityId;
        var playerObjs = IObjectTable.Get().Where(o => o.ObjectKind == ObjectKind.BattleNpc && o.SubKind == 7 && o.OwnerId == playerId && !o.IsDead).ToList();
        var pos = MemoryHelper.ReadField<Vector3>(director, 2032 + 48 * (6 + alternate++ % 2 + 8 * MemoryHelper.ReadField<byte>(director, 1585)) + 16); // +16 = position, 6/7 = our back structures, alternate between them
        foreach (var minion in playerObjs)
            GameMain.ExecuteLocationCommand(2000, &pos, (int)minion.EntityId, playerObjs.Count);
    }

    private long nextShuffle;

    // minion EntityId -> LayoutId of the stone it was sent to
    private readonly Dictionary<uint, uint> targets = [];
    private int alternate;

    private static unsafe List<(uint Layout, Vector3 Position)> GetArcanaStones(GoldSaucerDirector* director, out HashSet<uint> liveLayouts) {
        var enemy = 1 - MemoryHelper.ReadField<byte>(director, 1585); // side
        var live = new HashSet<uint>();
        for (var i = 0; i < 8; i++) {
            var entry = 2032 + 48 * (i + 8 * enemy);
            if (MemoryHelper.ReadField<byte>(director, entry) != 0 && MemoryHelper.ReadField<int>(director, entry + 12) > 0)
                live.Add(MemoryHelper.ReadField<uint>(director, entry + 4));
        }
        liveLayouts = live;
        var stones = IObjectTable.Get()
            .Where(o => o.ObjectKind == ObjectKind.EventObj && o.BaseId is 0x1E9E05 or 0x1E9E09 && live.Contains(((GameObject*)o.Address)->LayoutId))
            .Select(o => (Layout: ((GameObject*)o.Address)->LayoutId, o.Position))
            .OrderBy(s => MathF.Round(MathF.Abs(s.Position.X)))
            .ThenBy(s => s.Position.X)
            .ToList();
        if (stones.Count > 0 && MathF.Abs(stones[0].Position.X) < 4)
            stones.RemoveRange(1, stones.Count - 1);
        return stones;
    }

    // summon from our live gate closest to the stone the next new minion will be sent to. Gates are our structure entries 0-2,
    // which run opposite to gate select (entry i = gate 2 - i); +1722 = selected gate, sent with command 2008
    private unsafe void AimGate(GoldSaucerDirector* director) {
        var stones = GetArcanaStones(director, out _);
        if (stones.Count == 0)
            return;
        var next = stones[alternate % stones.Count].Position;
        var side = MemoryHelper.ReadField<byte>(director, 1585);
        var best = -1;
        for (var i = 0; i < 3; i++) {
            var entry = 2032 + 48 * (i + 8 * side);
            if (MemoryHelper.ReadField<byte>(director, entry) != 0 && (best < 0 || MathF.Abs(MemoryHelper.ReadField<float>(director, entry + 16) - next.X) < MathF.Abs(MemoryHelper.ReadField<float>(director, 2032 + 48 * (best + 8 * side) + 16) - next.X)))
                best = i;
        }
        if (best >= 0)
            MemoryHelper.WriteField(director, 1722, (byte)(2 - best));
    }

    private unsafe void Attack(GoldSaucerDirector* director) {
        var stones = GetArcanaStones(director, out var liveLayouts);
        if (stones.Count == 0)
            return;

        var me = IObjectTable.Get().LocalPlayer!.EntityId;
        var ours = IObjectTable.Get().Where(o => o.ObjectKind == ObjectKind.BattleNpc && o.SubKind == 7 && o.OwnerId == me && !o.IsDead).Select(o => o.EntityId).ToHashSet();
        foreach (var gone in targets.Keys.Where(id => !ours.Contains(id)).ToList())
            targets.Remove(gone);

        // send to middle at first, then split existing minions between the side stones, alternating left/right
        var orders = new List<(uint Minion, Vector3 Pos)>();
        foreach (var id in ours) {
            if (targets.TryGetValue(id, out var current) && liveLayouts.Contains(current))
                continue;
            var stone = stones[alternate++ % stones.Count];
            targets[id] = stone.Layout;
            orders.Add((id, stone.Position));
        }
        foreach (var (minion, pos) in orders) {
            var p = pos;
            GameMain.ExecuteLocationCommand(2000, &p, (int)minion, orders.Count);
        }
    }

    private async Task Finish() {
        using var scope = BeginScope(nameof(Finish));
        Status = "Leaving the match";
        while (InMatch) {
            if (AtkUnitBase.IsAddonReady("LovmResult"))
                Quit();
            await DelayMs(500);
        }

        static unsafe void Quit() {
            var val = new AtkValue();
            val.SetInt(-1);
            RaptureAtkUnitManager.Instance()->GetAddonByName("LovmResult")->FireCallback(1, &val, true);
        }
    }
}
