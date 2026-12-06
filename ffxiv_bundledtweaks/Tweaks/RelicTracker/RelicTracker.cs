using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using CSAchievement = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement;

namespace ComplexTweaks.Tweaks;

// TODO: add support for this to FFXIVCollectExport
public unsafe partial class RelicTracker : Tweak {
    public override string Name => "Relic Tracker";
    public override string Description => "Very simple relic tracker.";

    private List<Family>? _families;
    private Snapshot? _snapshot;

    protected override void DrawCustomConfig() {
        _families ??= BuildFamilies();
        if (!IClientState.Get().IsLoggedIn) {
            ImGui.TextColoredWrapped(Colors.Grey, "Log in to see your relic progress.");
            return;
        }
        if (_snapshot?.ContentId != IPlayerState.Get().ContentId)
            _snapshot = GetInvSnapshot();

        DrawProgress(_families, _snapshot);
    }

    private void DrawProgress(List<Family> families, Snapshot snapshot) {
        ImGui.DrawSection("Progress");
        if (ImGui.Button("Refresh")) {
            _snapshot = snapshot = GetInvSnapshot();
            if (!CSAchievement.Instance()->IsLoaded())
                CSAchievement.Instance()->RequestCompletedAchievements();
        }

        if (!snapshot.AllaganTools)
            ImGui.TextColoredWrapped(ImGuiColors.DalamudYellow, "Allagan Tools isn't loaded, so held weapons aren't checked.");
        if (!CSAchievement.Instance()->IsLoaded())
            ImGui.TextColoredWrapped(ImGuiColors.DalamudYellow, "Achievements aren't loaded.");

        foreach (var family in families)
            DrawFamily(family, snapshot);
    }

    private static void DrawFamily(Family family, Snapshot snapshot) {
        var unlock = IUnlockState.Get();
        bool Proven(Cell cell) => cell.Items.Any(snapshot.Held.ContainsKey) || cell.Achievements.Any(unlock.IsAchievementComplete) || cell.UnlockLinks.Any(unlock.IsUnlockLinkUnlocked);

        // a later stage implies every earlier one
        var columns = family.Weapons.Select(w => {
            var proven = w.Cells.Select(Proven).ToArray();
            return (Weapon: w, Proven: proven, Reached: Array.FindLastIndex(proven, p => p));
        }).ToList();
        var reached = columns.Select(c => c.Reached).ToArray();

        using var id = ImRaii.PushId(family.Name);
        var finished = columns.Count(c => c.Reached >= Array.FindLastIndex(c.Weapon.Cells, cell => cell.Items.Length > 0));
        var open = ImGui.CollapsingHeader($"{family.Name} ({family.Expansion})###header", ImGuiTreeNodeFlags.AllowItemOverlap);
        var count = $"{finished} of {columns.Count}";
        ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.CalcTextSize(count).X - ImGui.GetStyle().FramePadding.X);
        ImGui.TextColored(finished == columns.Count ? ImGuiColors.DalamudYellow : ImGuiColors.DalamudGrey, count);
        if (!open)
            return;

        DrawGrid(family, columns, snapshot);
        if (finished < columns.Count)
            DrawCosts(family, reached, snapshot);
        ImGui.Spacing();
    }

    private static void DrawGrid(Family family, List<(Weapon Weapon, bool[] Proven, int Reached)> columns, Snapshot snapshot) {
        var padding = ImGui.GetStyle().CellPadding.X * 2;
        var size = new Vector2(Math.Min(ImGui.GetFrameHeight() * 1.5f, ImGui.GetContentRegionAvail().X / columns.Count - padding));
        using var table = ImRaii.Table("Grid", columns.Count, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.RowBg);
        if (!table)
            return;

        void Centered(uint icon, bool faded) {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (ImGui.GetContentRegionAvail().X - size.X) / 2);
            using var alpha = ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.25f, faded);
            ImGui.Icon(icon, size);
        }

        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        foreach (var (weapon, _, _) in columns) {
            ImGui.TableNextColumn();
            Centered(weapon.Icon, false);
            ImGui.TooltipOnHover(ClassJob.GetRow(weapon.Job).NameEnglish.ToString());
        }

        for (var s = 0; s < family.Stages.Length; s++) {
            ImGui.TableNextRow();
            foreach (var (weapon, proven, reached) in columns) {
                ImGui.TableNextColumn();
                var cell = weapon.Cells[s];
                if (cell.Items.Length == 0) {
                    ImGui.Dummy(size);
                    continue;
                }
                Centered(Item.GetRow(cell.Items[0]).Icon, s > reached);
                if (!ImGui.IsItemHovered())
                    continue;

                var lines = new List<string> { string.Join(" / ", cell.Items.Select(i => Item.GetRow(i).Name.ToString())) };
                if (s <= reached && !proven[s])
                    lines.Add("Completion is implied by later steps.");
                if (s > reached && cell.Cost.Length > 0)
                    lines.Add(Costs(cell.Cost, snapshot));
                ImGui.SetTooltip(string.Join('\n', lines));
            }
        }
    }

    // leaves out finished steps
    private static void DrawCosts(Family family, int[] reached, Snapshot snapshot) {
        using var table = ImRaii.Table("Costs", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg | ImGuiTableFlags.PadOuterX);
        if (!table)
            return;
        ImGui.TableSetupColumn("Step");
        ImGui.TableSetupColumn("Jobs");
        ImGui.TableSetupColumn("Needed", ImGuiTableColumnFlags.WidthStretch);

        var size = new Vector2(ImGui.GetFrameHeight());
        for (var s = 0; s < family.Stages.Length; s++) {
            var left = family.Weapons.Where((w, i) => w.Cells[s].Items.Length > 0 && s > reached[i]).ToList();
            if (left.Count == 0)
                continue;

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Icon(Item.GetRow(left[0].Cells[s].Items[0]).Icon, size);
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(family.Stages[s]);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(StageTooltip(family, s, snapshot));

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted($"{left.Count} left");
            ImGui.TooltipOnHover(string.Join(", ", left.Select(w => ClassJob.GetRow(w.Job).Abbreviation.ToString())));

            ImGui.TableNextColumn();
            var needed = left.SelectMany(w => w.Cells[s].Cost).GroupBy(c => c.Item).Select(g => (Item: g.Key, Count: (uint)g.Sum(c => c.Count))).ToList();
            if (needed.Count == 0) {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Colors.Grey, family.StageSteps[s].Count > 0 || left.Any(w => w.Cells[s].IsExchanged) ? "Nothing to hand in" : "Unknown");
                continue;
            }
            foreach (var (item, count) in needed) {
                var row = Item.GetRow(item);
                ImGui.Icon(row.Icon, size);
                ImGui.TooltipOnHover(row.Name.ToString());
                ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
                ImGui.AlignTextToFramePadding();
                var have = snapshot.Held.GetValueOrDefault(item);
                if (snapshot.AllaganTools)
                    ImGui.TextColored(have >= count ? Colors.Valid : ImGuiColors.DalamudWhite, $"{have}/{count}");
                else
                    ImGui.TextUnformatted(count.ToString());
                ImGui.SameLine(0, ImGui.GetStyle().ItemSpacing.X * 3);
            }
            ImGui.NewLine();
        }
    }

    private static string Costs(IEnumerable<(uint Item, uint Count)> costs, Snapshot snapshot)
        => string.Join(", ", costs.Select(c => $"{c.Count}x {Item.GetRow(c.Item).Name}{(snapshot.AllaganTools ? $" (have {snapshot.Held.GetValueOrDefault(c.Item)})" : "")}"));

    private static string StageTooltip(Family family, int stage, Snapshot snapshot) {
        var lines = new List<string> { family.Stages[stage] };
        foreach (var step in family.StageSteps[stage]) {
            var quest = step.Quest;
            lines.Add($"{quest.Name.ToString().Trim()}{(quest.IsRepeatable ? " (repeatable)" : "")}: {(IUnlockState.Get().IsQuestCompleted(quest) ? "completed" : "not completed")}");
            if (step.Items.Length > 0)
                lines.Add($"    Hand in: {Costs(step.Items, snapshot)}");
            if (step.Duties.Length > 0)
                lines.Add($"    Duties: {string.Join(", ", step.Duties)}");
        }
        return string.Join('\n', lines);
    }
}
