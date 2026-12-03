using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;

namespace ComplexTweaks.Tasks.SpendNuts;

public static class NutShopPlanner {
    public const uint SackOfNuts = 26533;

    public readonly record struct Offer(uint ShopId, string ShopName, uint ItemId, string ItemName, uint Cost, uint Count, uint Seals) {
        public double SealsPerNut => (double)Seals * Count / Cost;
    }

    public readonly record struct Vendor(uint NpcId, string NpcName, uint TerritoryId, Vector3 Position, string[] MenuPath);

    public static List<Offer> GetOffers() {
        var offers = new List<Offer>();
        foreach (var shop in SpecialShop.Where(s => s.Quest.RowId is 0 || QuestManager.IsQuestComplete(s.Quest.RowId))) {
            foreach (var entry in shop.Item) {
                var receive = entry.ReceiveItems[0];
                if (receive.Item.RowId == 0 || entry.ReceiveItems[1].Item.RowId != 0)
                    continue;
                if (entry.ItemCosts[0].ItemCost.RowId != SackOfNuts || entry.ItemCosts[1].ItemCost.RowId != 0 || entry.ItemCosts[2].ItemCost.RowId != 0)
                    continue;
                if (entry.Quest.RowId != 0 && !QuestManager.IsQuestComplete(entry.Quest.RowId))
                    continue;
                if (entry.AchievementUnlock.RowId != 0)
                    continue; // so help me god if nut gear is ever achievement locked
                if (ExpertDeliverySeals(receive.Item.RowId) is not { } seals || entry.ItemCosts[0].CurrencyCost == 0)
                    continue;
                offers.Add(new Offer(shop.RowId, shop.Name.ToString(), receive.Item.RowId, receive.Item.Value.Name.ToString(), entry.ItemCosts[0].CurrencyCost, Math.Max(receive.ReceiveCount, 1), seals));
            }
        }
        return [.. offers.OrderByDescending(o => o.SealsPerNut).ThenByDescending(o => o.Seals)];
    }

    private static uint? ExpertDeliverySeals(uint itemId)
        => Item.TryGetRow(itemId, out var row)
            && !row.IsUnique && row.Rarity != 1 && row.PriceLow != 0 && (row.EquipSlotCategory.RowId != 0 || row.FilterGroup == 44)
            && GCSupplyDutyReward.TryGetRow(row.LevelItem.RowId, out var reward) && reward.SealsExpertDelivery > 0
            ? reward.SealsExpertDelivery : null;

    public static List<Vendor> GetVendors(Offer offer) {
        var vendors = new List<Vendor>();
        foreach (var npc in ENpcBase.Rows) {
            if (FindMenuPath(npc, offer) is not { } path)
                continue;
            foreach (var (territory, pos) in Locate(npc.RowId))
                vendors.Add(new Vendor(npc.RowId, ENpcResident.GetRow(npc.RowId).Singular.ToString(), territory, pos, path));
        }
        return [.. vendors.OrderBy(v => v.TerritoryId != IClientState.Get().TerritoryType)];
    }

    private static string[]? FindMenuPath(ENpcBase npc, Offer offer) {
        foreach (var data in npc.ENpcData) {
            if (data.RowId == offer.ShopId)
                return [offer.ShopName];
            if (data.RowId >> 16 == 0x32 && TopicSelect.TryGetRow(data.RowId, out var topic) && topic.Shop.Any(s => s.RowId == offer.ShopId))
                return [topic.Name.ToString(), offer.ShopName];
        }
        return null;
    }

    private static IEnumerable<(uint Territory, Vector3 Position)> Locate(uint npcId) {
        var fromLevel = Level.Where(l => l.Type == 8 && l.Object.RowId == npcId && l.Territory.RowId != 0).Select(l => (l.Territory.RowId, new Vector3(l.X, l.Y, l.Z))).Distinct().ToList();
        return fromLevel.Count > 0 ? fromLevel : TownNpcPlacements.Value.Where(p => p.NpcId == npcId).Select(p => (p.Territory, p.Position));
    }

    private static readonly Lazy<List<(uint NpcId, uint Territory, Vector3 Position)>> TownNpcPlacements = new(() => {
        var result = new List<(uint, uint, Vector3)>();
        foreach (var tt in TerritoryType.Where(t => t.TerritoryIntendedUse.RowId == 0 && !t.Bg.IsEmpty)) {
            var bg = tt.Bg.ToString();
            var lgb = IDataManager.Get().GetFile<LgbFile>($"bg/{bg[..(bg.LastIndexOf('/') + 1)]}planevent.lgb");
            if (lgb == null) continue;
            foreach (var layer in lgb.Layers)
                foreach (var instance in layer.InstanceObjects)
                    if (instance.AssetType == LayerEntryType.EventNPC) {
                        var baseId = ((LayerCommon.ENPCInstanceObject)instance.Object).ParentData.ParentData.BaseId;
                        var t = instance.Transform.Translation;
                        result.Add((baseId, tt.RowId, new Vector3(t.X, t.Y, t.Z)));
                    }
        }
        return result;
    });
}
