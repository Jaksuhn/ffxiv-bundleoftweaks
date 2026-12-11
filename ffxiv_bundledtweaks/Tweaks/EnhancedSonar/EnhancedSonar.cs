using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using System.Reflection;
using System.Threading.Tasks;

namespace ComplexTweaks.Tweaks;

public class EnhancedSonarConfiguration {
    [EnumConfig(Label = "Auto Goto: respond to reports from")]
    public HuntReport Follow = HuntReport.Either;

    public HashSet<uint> SkippedExpansions = [];
}

public enum HuntReport { Either, Faloop, Sonar }

[Requires<SonarIPC>, Requires<HuntAlertsIPC>]
public sealed class EnhancedSonar : Tweak<EnhancedSonarConfiguration> {
    public override string Name => "Enhanced Sonar";
    public override string Description => "Adds a \"Combined\" tab to Sonar's window that shows Sonar and Faloop hunts in one.";

    // SonarPlugin.GUI.SonarMainWindow
    private sealed record SonarWindow(
        object Window, IUiBuilder Ui, FieldInfo HuntsVisible, FieldInfo FatesVisible, FieldInfo HuntRank, PropertyInfo TabBarFlags, PropertyInfo ListFlags, MethodInfo UpdateTrackers, MethodInfo DrawHunt, PropertyInfo Plugin);

    private static readonly uint[] TravelCities = [129, 130, 132];

    private HuntFeed _feed = null!;
    private SonarWindow? _sonar;
    private bool _combinedSelected;
    private readonly Dictionary<string, HuntSighting> _travelCandidates = [];
    private readonly HashSet<string> _travelled = [];
    private DateTime _nextTravelCheck;
    private bool _autoTravel;
    private HuntSighting? _travelTarget;

    public override void OnEnable() {
        _feed = new();
        _feed.Found += OnHuntReported;
        _feed.Updated += OnHuntReported;
        Svc.Interface.UiBuilder.Draw += TryAttach;
        Svc.Interface.ActivePluginsChanged += OnPluginsChanged;
        IFramework.Get().Update += AutoTravel;
    }

    public override void OnDisable() {
        IFramework.Get().Update -= AutoTravel;
        Svc.Interface.UiBuilder.Draw -= TryAttach;
        Svc.Interface.ActivePluginsChanged -= OnPluginsChanged;
        Detach();
        _feed.Dispose();
        lock (_travelCandidates)
            _travelCandidates.Clear();
    }

    private void OnPluginsChanged(IActivePluginsChangedEventArgs args) {
        if (args.AffectedInternalNames.Contains("SonarPlugin"))
            Detach();
    }

    #region Auto travel

    protected override void DrawCustomConfig() {
        ImGui.DrawSection("Auto Travel Expansions");
        foreach (var ex in ExVersion.Where(r => r.Name.ToString().Length > 0)) {
            var on = !Config.SkippedExpansions.Contains(ex.RowId);
            if (ImGui.Checkbox($"{ex.Name}##ex{ex.RowId}", ref on)) {
                if (on) Config.SkippedExpansions.Remove(ex.RowId);
                else Config.SkippedExpansions.Add(ex.RowId);
                OnConfigChangeInternal(nameof(Config.SkippedExpansions));
            }
        }
    }

    // only fresh reports count since a sonar reconnect could re-trigger old spawns
    private void OnHuntReported(HuntSighting h) {
        var now = DateTime.UtcNow;
        if (now - h.Seen < TimeSpan.FromMinutes(5) || h.Announced is { } announced && now - announced < TimeSpan.FromMinutes(1))
            if (_autoTravel && TravelEligible(h))
                lock (_travelCandidates)
                    _travelCandidates[h.Key] = h;
    }

    private bool TravelEligible(HuntSighting h)
        => h.Rank is "S" or "SS"
        && !Config.SkippedExpansions.Contains(TerritoryType.GetRow(h.TerritoryId).ExVersion.RowId)
        && Config.Follow switch {
            HuntReport.Faloop => h.Announced != null,
            HuntReport.Sonar => h.Source == "Sonar",
            _ => true,
        };

    // TODO: avoid checking on tick
    private void AutoTravel(IFramework _) {
        if (!_autoTravel || DateTime.UtcNow < _nextTravelCheck) return;
        _nextTravelCheck = DateTime.UtcNow.AddSeconds(1);
        if (Svc.Automation.Running || !TravelCities.Contains(IClientState.Get().TerritoryType) || IObjectTable.Get().LocalPlayer is not { IsBusy: false }) return;
        if (NextTravelTarget() is not { } next) return;
        Log($"Travelling to {next.Name} ({World.GetRow(next.WorldId).Name}, {next.TerritoryId})");
        Svc.Automation.Start(new TravelToHunt(this));
    }

    private HuntSighting? NextTravelTarget() {
        var alive = _feed.Alive().ToDictionary(h => h.Key);
        var dataCenter = IPlayerState.Get().CurrentWorld.Value.DataCenter.RowId;
        lock (_travelCandidates) {
            // re-check against current settings too
            foreach (var key in _travelCandidates.Keys.Where(k => !alive.TryGetValue(k, out var h) || _travelled.Contains(k) || !TravelEligible(h)).ToList())
                _travelCandidates.Remove(key);
            return _travelCandidates.Keys
                .Select(k => alive[k])
                .Where(h => World.GetRow(h.WorldId).DataCenter.RowId == dataCenter)
                .OrderByDescending(h => h.Announced != null) // faloop first
                .ThenByDescending(h => h.Seen) // then newest
                .FirstOrDefault();
        }
    }

    // re-picks after each world travel since a better mark may have been posted meanwhile
    private sealed class TravelToHunt(EnhancedSonar tweak) : TaskBase {
        protected override async Task Execute() {
            using var scope = BeginScope(nameof(TravelToHunt));
            try {
                HuntSighting? hunt;
                while ((hunt = tweak.NextTravelTarget()) is { } && hunt.WorldId != IPlayerState.Get().CurrentWorld.RowId) {
                    tweak._travelTarget = hunt;
                    await WorldTravel(hunt.WorldId);
                    if (!tweak._autoTravel) return;
                }
                if (hunt is null) return; // died or got filtered otw

                tweak._travelTarget = hunt;
                lock (tweak._travelCandidates)
                    tweak._travelCandidates.Remove(hunt.Key);
                tweak._travelled.Add(hunt.Key);
                if (hunt.Position is { } pos)
                    Flag(hunt.TerritoryId, pos, openMap: false);
                await TeleportTo(hunt.TerritoryId, hunt.Position ?? Vector3.Zero);
            }
            finally { tweak._travelTarget = null; }
        }

        private async Task WorldTravel(uint worldId) {
            Status = $"Travelling to {World.GetRow(worldId).Name}";
            await WaitWhile(() => IObjectTable.Get().LocalPlayer?.IsBusy ?? true, "WaitForTravelReady");
            unsafe {
                AgentWorldTravel.Instance()->Travel((ushort)worldId);
            }
            await WaitUntil(() => IPlayerState.Get().CurrentWorld.RowId == worldId && (IObjectTable.Get().LocalPlayer?.Interactable ?? false), "WaitForWorldTravel", timeout: TimeSpan.FromMinutes(5));
        }
    }

    #endregion

    #region Sonar window

    private void TryAttach() {
        // disabling from my config window happens mid-Draw, and the event's already-snapshotted invocation list still calls me afterwards
        if (Status != TweakStatus.Enabled || _sonar != null || !SonarWindowActive(ImGui.GetFrameCount() - 1)) return;
        try {
            if (SonarIPC.Get().GetService("SonarPlugin.GUI.SonarMainWindow") is not { } window) return;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var t = window.GetType();
            _sonar = new SonarWindow(
                window,
                ((IDalamudPluginInterface)t.GetProperty("PluginInterface", flags)!.GetValue(window)!).UiBuilder,
                t.GetField("_huntsVisible", flags)!,
                t.GetField("_fatesVisible", flags)!,
                t.GetField("_huntRank", flags)!,
                t.GetProperty("TabBarFlags", flags)!,
                t.GetProperty("ListFlags", flags)!,
                t.GetMethod("UpdateTrackers", flags)!,
                t.GetMethod("DrawHunt", flags)!,
                t.GetProperty("Plugin", flags)!);
            _sonar.Ui.Draw += DrawCombinedTab;
            Debug("Attached to Sonar's main window");
        }
        catch (Exception ex) {
            Error(ex, "Failed to attach to Sonar's main window");
            _sonar = null;
            Svc.Interface.UiBuilder.Draw -= TryAttach; // don't retry every frame
        }
    }

    private void Detach() {
        if (_sonar is { } s) {
            s.Ui.Draw -= DrawCombinedTab;
            // leaving Combined selected would leave Sonar's list empty until a tab is clicked
            if (_combinedSelected) {
                try {
                    s.HuntsVisible.SetValue(s.Window, true);
                    RefreshSonar(s);
                }
                catch (Exception ex) { Debug(ex, "Couldn't restore Sonar's list"); }
            }
        }
        _sonar = null;
        _combinedSelected = false;
    }

    private static void RefreshSonar(SonarWindow s)
        => s.UpdateTrackers.Invoke(s.Window, [.. s.UpdateTrackers.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)]);

    private static bool SonarWindowActive(int sinceFrame) {
        var window = ImGuiP.FindWindowByName("###SonarMainWindow");
        return !window.IsNull && window.LastFrameActive >= sinceFrame;
    }

    private void DrawCombinedTab() {
        if (Status != TweakStatus.Enabled || _sonar is not { } s || !SonarWindowActive(ImGui.GetFrameCount())) return;
        try {
            var visible = ImGui.Begin("###SonarMainWindow");
            try {
                if (!visible) return;
                var selected = false;
                ImGui.BeginChild("###SonarTabBarWindow", new Vector2(0, 24) * ImGui.GetIO().FontGlobalScale, false, (ImGuiWindowFlags)64 | (ImGuiWindowFlags)s.TabBarFlags.GetValue(s.Window)!);
                try {
                    if (ImGui.BeginTabBar("###SonarTabBar")) {
                        if (ImGui.BeginTabItem(" Combined ###SonarCombinedTab")) {
                            selected = true;
                            ImGui.EndTabItem();
                        }
                        DrawAutoTravelButton();
                        ImGui.EndTabBar();
                    }
                }
                finally { ImGui.EndChild(); }

                if (selected) {
                    // empty sonar's own list (it keeps drawing the last tab's rows otherwise); sonar's tabs set these back when clicked
                    if ((bool)s.HuntsVisible.GetValue(s.Window)! || (bool)s.FatesVisible.GetValue(s.Window)!) {
                        s.HuntsVisible.SetValue(s.Window, false);
                        s.FatesVisible.SetValue(s.Window, false);
                        RefreshSonar(s);
                    }
                    ImGui.BeginChild($"###{s.HuntRank.GetValue(s.Window)}TabScrollRegion", Vector2.Zero, false, (ImGuiWindowFlags)s.ListFlags.GetValue(s.Window)!);
                    try { DrawFeed(s); }
                    finally { ImGui.EndChild(); }
                }
                else if (_combinedSelected)
                    RefreshSonar(s); // switched back to a sonar tab; refill its list now instead of on its next tick
                _combinedSelected = selected;
            }
            finally { ImGui.End(); }
        }
        catch (Exception ex) {
            Error(ex, "Combined tab failed, detaching from Sonar");
            Detach();
        }
    }

    private void DrawAutoTravelButton() {
        var on = _autoTravel;
        if (on) {
            ImGui.PushStyleColor(ImGuiCol.Tab, ImGuiColors.HealerGreen with { W = 0.5f });
            ImGui.PushStyleColor(ImGuiCol.TabHovered, ImGuiColors.HealerGreen with { W = 0.7f });
        }
        try {
            var label = !on ? "Off"
                : (_travelTarget ?? NextTravelTarget()) is { } target ? $"On (queued: {target.Name}, {World.GetRow(target.WorldId).Name})"
                : "On";
            if (ImGui.TabItemButton($" Auto: {label} ###SonarAutoTravel", ImGuiTabItemFlags.Trailing)) {
                _autoTravel = !on;
                lock (_travelCandidates)
                    _travelCandidates.Clear(); // only react to spawns reported after turning it on
            }
        }
        finally {
            if (on) ImGui.PopStyleColor(2);
        }
        ImGui.TooltipOnHover("While in a city state, auto teleport to fresh s-rank reports.");
    }

    private void DrawFeed(SonarWindow s) {
        var hunts = _feed.Alive().OrderByDescending(h => h.Announced != null).ThenByDescending(h => h.Seen).ToList();
        if (hunts.Count == 0) {
            ImGui.TextDisabled("No S ranks reported");
            return;
        }

        foreach (var h in hunts) {
            var start = ImGui.GetCursorScreenPos();
            var header = (Min: start, Max: start + new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetFrameHeight()));
            var announced = h.Announced != null;
            if (announced) { // pastel blue header for Faloop-announced marks
                ImGui.PushStyleColor(ImGuiCol.Header, new Vector4(0.45f, 0.62f, 0.9f, 0.45f));
                ImGui.PushStyleColor(ImGuiCol.HeaderHovered, new Vector4(0.5f, 0.68f, 0.95f, 0.6f));
                ImGui.PushStyleColor(ImGuiCol.HeaderActive, new Vector4(0.55f, 0.72f, 1f, 0.75f));
            }
            try {
                if (h.SonarState?.GetType() == s.DrawHunt.GetParameters()[0].ParameterType)
                    s.DrawHunt.Invoke(s.Window, [h.SonarState]);
                else {
                    Warning($"DrawHunt doesn't know {h.Name} ({h.Key})");
                    var zone = TerritoryType.GetRow(h.TerritoryId).PlaceName.Value.Name.ToString();
                    var label = $"{h.Rank}: {h.Name} {zone}{(h.Instance > 0 ? $" i{h.Instance}" : "")} <{World.GetRow(h.WorldId).Name}>###{h.Key}";
                    if (ImGui.Selectable(label, announced) && h.Position is { } pos) // selected = draws the Header background
                        Flag(h.TerritoryId, pos, openMap: true);
                }
            }
            finally {
                if (announced) ImGui.PopStyleColor(3);
            }

            // have to manually handle this since sonar doesn't know about huntalert entries (obviously)
            if (ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(header.Min, header.Max) && ClickAction(s) == 5) // ClickAction.Remove
                _feed.Forget(h);
        }
    }

    // SonarMainWindow.PerformClickAction
    private static int? ClickAction(SonarWindow s) {
        var middle = ImGui.IsMouseClicked(ImGuiMouseButton.Middle);
        if (!middle && !ImGui.IsMouseClicked(ImGuiMouseButton.Right)) return null;
        var io = ImGui.GetIO();
        var modifier = io.KeyCtrl ? "Ctrl" : io.KeyShift ? "Shift" : io.KeyAlt ? "Alt" : "";
        var plugin = s.Plugin.GetValue(s.Window)!;
        var config = plugin.GetType().GetProperty("Configuration")!.GetValue(plugin)!;
        return Convert.ToInt32(config.GetType().GetField(modifier + (middle ? "MiddleClick" : "RightClick"))!.GetValue(config));
    }

    #endregion

    private static unsafe void Flag(uint territoryId, Vector3 pos, bool openMap) {
        var map = TerritoryType.GetRow(territoryId).Map.RowId;
        AgentMap.Instance()->SetFlagMapMarker(territoryId, map, pos);
        if (openMap)
            AgentMap.Instance()->OpenMapByMapId(map, territoryId);
    }
}
