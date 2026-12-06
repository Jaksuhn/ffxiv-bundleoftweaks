using Lumina.Excel.Sheets;
using System.Text;

namespace ComplexTweaks.Tweaks;

public partial class RelicTracker {
    private sealed class Cell {
        public uint[] Items = [];
        public List<Achievement> Achievements = [];
        public uint[] UnlockLinks = [];
        public (uint Item, uint Count)[] Cost = []; // currencies/materials for this job's upgrade, the previous stage left out
        public bool IsExchanged; // whether it's bought vs a reward
    }

    private sealed class Step(Quest quest, (uint Item, uint Count)[] items, string[] duties) {
        public Quest Quest = quest;
        public (uint Item, uint Count)[] Items = items; // from RITEMn params
        public string[] Duties = duties; // from INSTANCEDUNGEONn
    }

    private sealed class Weapon(uint job, int stages) {
        public uint Job = job;
        public uint Icon => 62100 + Job;
        public Cell[] Cells = [.. Enumerable.Range(0, stages).Select(_ => new Cell())];
    }

    private sealed class Family(string name, string expansion, uint[] qcjrRows, int stages) {
        public string Name = name;
        public string Expansion = expansion;
        public uint[] QcjrRows = qcjrRows;
        public string[] Stages = new string[stages];
        public List<Step>[] StageSteps = [.. Enumerable.Range(0, stages).Select(_ => new List<Step>())];
        public List<Weapon> Weapons = [];

        public Weapon Get(uint job) {
            var weapon = Weapons.FirstOrDefault(w => w.Job == job);
            if (weapon == null)
                Weapons.Add(weapon = new Weapon(job, Stages.Length));
            return weapon;
        }
    }

    private sealed class Snapshot {
        public ulong ContentId;
        public Dictionary<uint, uint> Held = [];
        public bool AllaganTools;
    }

    private static List<Family> BuildFamilies() {
        List<Family> families = [
            Zodiac(),
            FromQcjr("Anima Weapons", "Heavensward", [3, 4, 5, 6, 7, 8, 9, 10]),
            Eureka(),
            FromQcjr("Resistance Weapons", "Shadowbringers", [12, 17, 18, 20, 21, 22]), // 13 is the repeat of 12
            FromQcjr("Manderville Weapons", "Endwalker", [23, 24, 28, 31]),
            FromQcjr("Phantom Weapons", "Dawntrail", [34, 35, 37, 38, 39]),
        ];

        var byRow = families.SelectMany(f => f.QcjrRows.Select((row, stage) => (row, f, stage))).ToDictionary(x => x.row, x => (Family: x.f, Stage: x.stage));
        var byItem = new Dictionary<uint, Cell>();
        foreach (var cell in families.SelectMany(f => f.Weapons).SelectMany(w => w.Cells))
            foreach (var item in cell.Items)
                byItem.TryAdd(item, cell);

        static uint RewardRow(Quest quest) => quest.ClassJobRewards.Select(r => r.RowId).FirstOrDefault();

        foreach (var ach in Achievement.Rows) {
            if (ach.ClassJobQuest is { } done && byRow.TryGetValue(RewardRow(done.Quest), out var target))
                target.Family.Weapons.FirstOrDefault(w => w.Job == done.Job.RowId)?.Cells[target.Stage].Achievements.Add(ach);
            // type 6: quest completed, e.g. ARR "A Relic Reborn" per job
            else if (ach.Type == 6 && Quest.TryGetRow(ach.Key.RowId, out var quest)) {
                foreach (var reward in quest.Reward.Where(r => r.RowId != 0))
                    if (byItem.TryGetValue(reward.RowId, out var cell) && !cell.Achievements.Contains(ach))
                        cell.Achievements.Add(ach);
            }
        }

        var duties = ContentFinderCondition.Where(c => c.ContentLinkType == 1).GroupBy(c => c.Content.RowId).ToDictionary(g => g.Key, g => g.First().Name.ToString());
        foreach (var quest in Quest.Rows) {
            if (!byRow.TryGetValue(RewardRow(quest), out var target))
                continue;
            var counts = ScriptCounts(quest.Id.ToString());
            var args = quest.QuestParams.Where(p => !p.ScriptInstruction.IsEmpty).Select(p => (Name: p.ScriptInstruction.ToString(), Arg: p.ScriptArg)).ToList();
            target.Family.StageSteps[target.Stage].Add(new Step(quest,
                [.. args.Where(a => a.Name.StartsWith("RITEM")).Select(a => (a.Arg, counts.GetValueOrDefault(a.Name, 1u)))],
                [.. args.Where(a => a.Name.StartsWith("INSTANCEDUNGEON") && duties.ContainsKey(a.Arg)).Select(a => duties[a.Arg])]));
        }

        // ARR Zenith and all of DT are shop exchanges after the first is job is done
        foreach (var shop in SpecialShop.Rows)
            foreach (var entry in shop.Item)
                foreach (var receive in entry.ReceiveItems)
                    if (receive.Item.RowId != 0 && byItem.TryGetValue(receive.Item.RowId, out var cell) && !cell.IsExchanged) {
                        cell.IsExchanged = true;
                        cell.Cost = [.. entry.ItemCosts.Where(c => c.ItemCost.RowId != 0 && !byItem.ContainsKey(c.ItemCost.RowId)).Select(c => (c.ItemCost.RowId, c.CurrencyCost))];
                    }

        foreach (var family in families) {
            // per-job cost is the repeatable quest's hand-in where there is one, the first-time quest sometimes asks for nothing
            for (var s = 0; s < family.Stages.Length; s++) {
                var steps = family.StageSteps[s].Where(st => st.Items.Length > 0).OrderByDescending(st => st.Quest.IsRepeatable).ToList();
                (uint Item, uint Count)[] cost = steps.Count > 0 ? [.. steps[0].Items.Where(i => !byItem.ContainsKey(i.Item))] : [];
                foreach (var weapon in family.Weapons.Where(w => !w.Cells[s].IsExchanged))
                    weapon.Cells[s].Cost = cost;
            }

            family.Weapons.Sort((a, b) => ClassJob.GetRow(a.Job).UIPriority.CompareTo(ClassJob.GetRow(b.Job).UIPriority));
            for (var s = 0; s < family.Stages.Length; s++)
                family.Stages[s] ??= StageName(family.Weapons.Where(w => w.Cells[s].Items.Length > 0).Select(w => Item.GetRow(w.Cells[s].Items[0]).Name.ToString()), s);
        }
        return families;
    }

    private static Family Zodiac() {
        var family = new Family("Zodiac Weapons", "A Realm Reborn", [], 8);
        (uint Job, Func<RelicItem, uint> Item)[] columns = [
            (19, r => r.GladiatorItem.RowId), (19, r => r.ShieldItem.RowId), (20, r => r.PugilistItem.RowId), (21, r => r.MarauderItem.RowId),
            (22, r => r.LancerItem.RowId), (23, r => r.ArcherItem.RowId), (24, r => r.ConjurerItem.RowId), (25, r => r.ThaumaturgeItem.RowId),
            (27, r => r.ArcanistSMNItem.RowId), (28, r => r.ArcanistSCHItem.RowId), (30, r => r.RogueItem.RowId),
        ];
        for (var s = 0; s < 8; s++) {
            var row = RelicItem.GetRow((uint)s);
            foreach (var (job, item) in columns) {
                var cell = family.Get(job).Cells[s];
                cell.Items = [.. cell.Items, item(row)];
            }
        }

        // giving Syndony a zeta (for the HW crystals) sets these. see CmnDef2AnimaWeapon010Trade.luab
        Dictionary<uint, uint> zetaLinks = new() {
            [10054] = 291,
            [10063] = 292,
            [10055] = 293,
            [10056] = 294,
            [10057] = 295,
            [10058] = 296,
            [10064] = 297,
            [10059] = 298,
            [10060] = 299,
            [10061] = 300,
            [10062] = 301,
        };
        foreach (var weapon in family.Weapons) {
            var zeta = weapon.Cells[7];
            zeta.UnlockLinks = [.. zeta.Items.Where(zetaLinks.ContainsKey).Select(i => zetaLinks[i])];
        }
        return family;
    }

    // QuestClassJobReward subrows are per job: RewardItem is the new stage, RequiredItem the previous
    private static Family FromQcjr(string name, string expansion, uint[] rows) {
        var family = new Family(name, expansion, rows, rows.Length);
        for (var s = 0; s < rows.Length; s++) {
            if (!QuestClassJobReward.TryGetSubrows(rows[s], out var subrows))
                continue;
            foreach (var sub in subrows) {
                if (sub.ClassJobCategory.ValueNullable is { } category)
                    family.Get(category.GetJob().RowId).Cells[s].Items = [.. sub.RewardItem.Where(r => r.RowId != 0).Select(r => r.RowId)];
            }
        }
        return family;
    }

    // no item table, upgrades are Gerolt's scripts. Achievement descriptions name one weapon from each line ("Galatyn Anemos", "elemental sword", "Antea Eureka"), the rest of the chain is found by name from those
    private static Family Eureka() {
        (string Label, int Line, Func<string, string> Name)[] stages = [
            ("Antiquated", 0, x => $"Antiquated {x}"), ("Base", 0, x => x), ("Anemos", 0, x => $"{x} Anemos"), ("Pagos", 0, x => $"{x} Pagos"), ("Pagos +1", 0, x => $"{x} Pagos +1"),
            ("Elemental", 1, x => $"Elemental {x}"), ("Elemental +1", 1, x => $"Elemental {x} +1"), ("Elemental +2", 1, x => $"Elemental {x} +2"),
            ("Pyros", 1, x => $"Pyros {x}"), ("Hydatos", 1, x => $"Hydatos {x}"), ("Hydatos +1", 1, x => $"Hydatos {x} +1"),
            ("Base Eureka", 2, x => x), ("Eureka", 2, x => $"{x} Eureka"), ("Physeos", 2, x => $"{x} Physeos"),
        ];
        var family = new Family("Eureka Weapons", "Stormblood", [], stages.Length);
        for (var s = 0; s < stages.Length; s++)
            family.Stages[s] = stages[s].Label;

        var byName = Item.Where(i => i.EquipSlotCategory.RowId is 1 or 2 or 13 && !i.Name.IsEmpty).GroupBy(i => i.Name.ToString()).ToDictionary(g => g.Key, g => g.First());
        var matches = Achievement.Where(a => a.AchievementCategory.RowId == 66).Select(a => { // Eureka Weapons
            var description = a.Description.ToString();
            var hits = byName.Keys.Where(n => description.Contains(n, StringComparison.OrdinalIgnoreCase)).ToList();
            return (Achievement: a, Items: hits.Where(n => !hits.Any(o => o != n && o.Contains(n))).Select(n => byName[n]).ToList());
        }).ToList();

        var lines = new Dictionary<(uint Job, bool OffHand), string?[]>();
        foreach (var item in matches.SelectMany(m => m.Items)) {
            if (item.ClassJobCategory.ValueNullable is not { } category)
                continue;
            var name = item.Name.ToString();
            var (line, x) = name.EndsWith(" Anemos") ? (0, name[..^7]) : name.StartsWith("Elemental ") ? (1, name[10..]) : name.EndsWith(" Eureka") ? (2, name[..^7]) : (-1, "");
            if (line < 0)
                continue;
            var key = (category.GetJob().RowId, item.EquipSlotCategory.RowId == 2);
            if (!lines.TryGetValue(key, out var names))
                lines[key] = names = new string?[3];
            names[line] = x;
        }

        foreach (var ((job, _), names) in lines.OrderBy(kv => kv.Key.OffHand)) {
            for (var s = 0; s < stages.Length; s++) {
                if (names[stages[s].Line] is { } x && byName.TryGetValue(stages[s].Name(x), out var item)) {
                    var cell = family.Get(job).Cells[s];
                    cell.Items = [.. cell.Items, item.RowId];
                }
            }
        }

        foreach (var (achievement, items) in matches)
            foreach (var cell in family.Weapons.SelectMany(w => w.Cells).Where(c => items.Any(i => c.Items.Contains(i.RowId))).Distinct())
                cell.Achievements.Add(achievement);
        return family;
    }

    private static string StageName(IEnumerable<string> names, int stage) {
        var words = names.Select(n => n.Split(' ')).ToList();
        if (words.Count == 0)
            return $"Stage {stage + 1}";

        int Common(Func<string[], int, string> at) {
            var n = 0;
            while (words.All(w => n < w.Length - 1 && at(w, n) == at(words[0], n)))
                n++;
            return n;
        }

        var suffix = Common((w, i) => w[^(i + 1)]);
        if (suffix > 0)
            return string.Join(' ', words[0][^suffix..]);
        var prefix = Common((w, i) => w[i]);
        return prefix > 0 ? string.Join(' ', words[0][..prefix]) : $"Stage {stage + 1}";
    }

    // this is terrible but I ain't hard coding them. counts are loaded by the quest script
    // GETTABLE Ra = R0["RITEMn"]; LOADK Ra+1 count
    private static Dictionary<string, uint> ScriptCounts(string scriptId) {
        var counts = new Dictionary<string, uint>();
        if (scriptId.Split('_') is not [_, { Length: >= 3 } number] || IDataManager.Get().GetFile($"game_script/quest/{number[..3]}/{scriptId}.luab")?.Data is not { } d)
            return counts;

        var p = 12;
        int Int() { p += 4; return BitConverter.ToInt32(d, p - 4); }
        string? Str() { var n = Int(); p += n; return n == 0 ? null : Encoding.Latin1.GetString(d, p - n, n - 1); }
        void Function() {
            Str();
            p += 12; // line defined, last line, upvalue/param/vararg/stack counts
            var code = new uint[Int()];
            for (var i = 0; i < code.Length; i++)
                code[i] = (uint)Int();
            var constants = new object?[Int()];
            for (var i = 0; i < constants.Length; i++)
                constants[i] = d[p++] switch { 1 => d[p++] != 0, 3 => BitConverter.ToDouble(d, (p += 8) - 8), 4 => Str(), _ => null };

            for (var i = 0; i + 1 < code.Length; i++) {
                uint ins = code[i], next = code[i + 1];
                if ((ins & 0x3f) == 6 && (ins >> 14 & 0x1ff) is >= 256 and var key && constants[key - 256] is string name && name.StartsWith("RITEM")
                    && (next & 0x3f) == 1 && (next >> 6 & 0xff) == (ins >> 6 & 0xff) + 1 && constants[next >> 14] is double count and > 0)
                    counts.TryAdd(name, (uint)count);
            }

            var functions = Int();
            for (var i = 0; i < functions; i++)
                Function();
            var lines = Int();
            p += lines * 4; // line info
            for (var locals = Int(); locals > 0; locals--) { Str(); p += 8; }
            for (var upvalues = Int(); upvalues > 0; upvalues--) Str();
        }
        Function();
        return counts;
    }

    private static Snapshot GetInvSnapshot() {
        var allagan = AllaganToolsIPC.Get() is { IsLoaded: true } a && a.IsInitialized() ? a : null;
        return new Snapshot {
            ContentId = IPlayerState.Get().ContentId,
            AllaganTools = allagan != null,
            Held = allagan?.GetCharactersOwnedByActive(true).SelectMany(allagan.GetCharacterItems).GroupBy(i => i.Item).ToDictionary(g => g.Key, g => (uint)g.Sum(i => i.Quantity)) ?? [],
        };
    }
}
