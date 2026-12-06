using Dalamud.Game.Chat;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;
using System.Text;
using System.Text.RegularExpressions;
using LSeStringBuilder = Lumina.Text.SeStringBuilder;

namespace ComplexTweaks.Tweaks;

public class EnhancedChatMessagesConfiguration {
    [BoolConfig(Description = "World names in messages that contain a map link become links that travel to that world.")]
    public bool LinkWorlds = true;

    [BoolConfig(Description = "Clicking a map link with the modifier held sets the flag and runs the action below instead of opening the map.")]
    public bool ModifiedMapLinkClicks = true;

    [EnumConfig(DependsOn = nameof(ModifiedMapLinkClicks), Label = "Modifier Key")]
    public ClickModifierKeys MapLinkModifier = ClickModifierKeys.Shift;

    [EnumConfig(DependsOn = nameof(ModifiedMapLinkClicks), Label = "Action")]
    public EnhancedChatMessages.MapLinkAction MapLinkModifiedAction = EnhancedChatMessages.MapLinkAction.Teleport;
}

public partial class EnhancedChatMessages : Tweak<EnhancedChatMessagesConfiguration> {
    public override string Name => "Enhanced Chat Messages";
    public override string Description => "Various chat message tweaks.";

    public enum MapLinkAction {
        Teleport,
        [Requires<NavmeshIPC>] GoToFlag,
        [Requires<NavmeshIPC>, Requires<BossModIPC>] KillFlag,
    }

    private DalamudLinkPayload _worldLinkPayload = null!;
    private Regex? _worldRegex;
    private uint _worldRegexDataCenter;

    // world mentioned alongside a map link, so a modified click (which only gets the link's values) can travel there first
    private readonly Dictionary<(uint Territory, uint Map, int RawX, int RawY), uint> _mapLinkWorlds = [];

    public override void OnEnable() {
        IChatGui.Get().ChatMessage += OnChatMessage;
        _worldLinkPayload = IChatGui.Get().AddChatLinkHandler((uint)LinkHandlerId.WorldTravelLinkPayload, HandleWorldLink);
    }

    public override void OnDisable() {
        IChatGui.Get().ChatMessage -= OnChatMessage;
        IChatGui.Get().RemoveChatLinkHandler((uint)LinkHandlerId.WorldTravelLinkPayload);
        _mapLinkWorlds.Clear();
        _worldRegex = null;
    }

    private Regex? GetWorldRegex() {
        if (IPlayerState.Get().CurrentWorld.ValueNullable?.DataCenter.ValueNullable is not { RowId: var dc }) return null;
        if (_worldRegex is not null && _worldRegexDataCenter == dc)
            return _worldRegex;

        var names = World.CurrentDataCenterWorlds.Select(w => Regex.Escape(w.Name.ExtractText())).Where(n => n.Length > 0).OrderByDescending(n => n.Length);
        _worldRegex = new Regex($@"\b(?:{string.Join('|', names)})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        _worldRegexDataCenter = dc;
        return _worldRegex;
    }

    private void OnChatMessage(IHandleableChatMessage message) {
        if (!IClientState.Get().IsLoggedIn) return;

        try {
            // only bother with messages that contain a map link
            var mapLinks = message.Message.Payloads.OfType<MapLinkPayload>().ToList();
            if (mapLinks.Count == 0) return;
            if (GetWorldRegex() is not { } regex) return;

            var source = new ReadOnlySeStringSpan(message.Message.Encode());

            var currentWorld = IPlayerState.Get().CurrentWorld.RowId;
            uint? mentionedWorld = null;
            var changed = false;
            var inLink = false;
            var sb = new LSeStringBuilder();

            foreach (var payload in source) {
                if (payload.TryGetLinkType(out var type)) {
                    inLink = type != LinkMacroPayloadType.Terminator;
                    sb.Append(payload);
                    continue;
                }

                // ignore text already in a link
                if (inLink || payload.Type != ReadOnlySePayloadType.Text || payload.Body.IsEmpty) {
                    sb.Append(payload);
                    continue;
                }

                var text = Encoding.UTF8.GetString(payload.Body);
                var last = 0;
                foreach (Match match in regex.Matches(text.RemoveNotoriousMonsterNames(mask: ' '))) {
                    if (World.FindOnCurrentDataCenter(match.Value) is not { } world) continue;
                    mentionedWorld ??= world.RowId;
                    if (!Config.LinkWorlds || world.RowId == currentWorld) continue;

                    sb.Append(text[last..match.Index])
                        .Append(new ReadOnlySeStringSpan(_worldLinkPayload.Encode()))
                        .Append(match.Value)
                        .BeginMacro(MacroCode.Link).AppendIntExpression((int)LinkMacroPayloadType.Terminator).EndMacro();
                    last = match.Index + match.Length;
                    changed = true;
                }

                if (last == 0)
                    sb.Append(payload);
                else
                    sb.Append(text[last..]);
            }

            if (mentionedWorld is { } w)
                foreach (var mlp in mapLinks)
                    _mapLinkWorlds[(mlp.TerritoryType.RowId, mlp.Map.RowId, mlp.RawX, mlp.RawY)] = w;

            if (changed)
                message.Message = sb.ToReadOnlySeString().ToDalamudString();
        }
        catch (Exception ex) {
            Error(ex, $"[{nameof(OnChatMessage)}] Unexpected error");
        }
    }

    private void HandleWorldLink(uint _, SeString link) {
        var name = link.TextValue.Trim();
        if (World.FindOnCurrentDataCenter(name) is not { } world) {
            Warning($"Clicked world link but couldn't resolve world [{name}]");
            return;
        }
        if (world.RowId == IPlayerState.Get().CurrentWorld.RowId) return;
        TravelTo(world);
    }

    private void TravelTo(World world) {
        if (TerritoryType.GetRow(IClientState.Get().TerritoryType).IsWorldTravelTerritory) {
            WorldVisit(world);
            return;
        }

        var home = IPlayerState.Get().HomeAetheryte.ValueNullable?.Territory.ValueNullable;
        var homeIsCity = home is { IsWorldTravelTerritory: true };
        var useInstantReturn = homeIsCity && TweakService.Get().IsEnabled("InstantReturn");
        var city = homeIsCity ? home!.Value : Random.Shared.GetItems(TerritoryType.Where(t => t.IsWorldTravelTerritory), 1)[0];

        Automation.Start(TaskBase.From(async t => {
            if (useInstantReturn) {
                GameMain.ExecuteCommand(CommandFlag.InstantReturn.Value);
                await t.WaitUntilTerritory(city.RowId);
            }
            else if (city.PrimaryAetheryte is { } aetheryte)
                await t.TeleportTo(city.RowId, Coords.AetherytePosition(aetheryte));
            WorldVisit(world);
        }, "WorldLinkTravel"));
    }

    private unsafe void WorldVisit(World world) => AgentWorldTravel.Instance()->Travel((ushort)world.RowId);

    private unsafe bool IsModifierHeld() => Config.MapLinkModifier switch {
        ClickModifierKeys.None => true,
        ClickModifierKeys.Shift => UIInputData.Instance()->CurrentKeyModifier.HasFlag(KeyModifierFlag.Shift),
        ClickModifierKeys.Ctrl => UIInputData.Instance()->CurrentKeyModifier.HasFlag(KeyModifierFlag.Ctrl),
        ClickModifierKeys.Alt => UIInputData.Instance()->CurrentKeyModifier.HasFlag(KeyModifierFlag.Alt),
        _ => false
    };

    [AddressHook<LogViewer>(nameof(LogViewer.MemberFunctionPointers.HandleLinkClick))]
    private unsafe void LogViewer_HandleLinkClick(LogViewer* thisPtr, LinkData* linkData) {
        if (linkData == null || linkData->LinkType != (byte)LinkMacroPayloadType.MapPosition || !Config.ModifiedMapLinkClicks || !IsModifierHeld()) {
            LogViewer_HandleLinkClickHook.Original(thisPtr, linkData);
            return;
        }

        try {
            // "m:%d,%d,%d,%d"
            var territory = linkData->UIntValue1 >> 16;
            var map = linkData->UIntValue1 & 0xFFFF;
            var rawX = linkData->IntValue2;
            var rawY = linkData->IntValue3;
            var worldPos = new Vector3(rawX / 1000f, 0, rawY / 1000f);

            AgentMap.Instance()->SetFlagMapMarker(territory, map, worldPos);
            _mapLinkWorlds.TryGetValue((territory, map, rawX, rawY), out var worldId);
            Log($"Modified map link click: territory={territory} map={map} pos=({worldPos.X}, {worldPos.Z}) world={worldId} action={Config.MapLinkModifiedAction}");
            RunMapLinkAction(Config.MapLinkModifiedAction, worldId);
        }
        catch (Exception ex) {
            Error(ex, $"[{nameof(LogViewer_HandleLinkClick)}] Failed to handle modified map link click");
        }
    }

    private void RunMapLinkAction(MapLinkAction action, uint worldId) {
        if (IPCRegistry.Get().GetMissing(action).Length > 0) {
            Warning($"Missing plugins for {action}");
            return;
        }

        switch (action) {
            case MapLinkAction.Teleport:
                if (Coords.FindClosestAetheryteToFlag(false) is { } aetheryte)
                    ActionManager.Teleport(aetheryte);
                break;
            case MapLinkAction.GoToFlag:
                Automation.Start(TaskBase.From(async t => await t.MoveToFlag(MovementConfig.Everything), "GoToFlag"));
                break;
            case MapLinkAction.KillFlag:
                var world = worldId != 0 && worldId != IPlayerState.Get().CurrentWorld.RowId && World.TryGetRow(worldId, out var w) ? w.Name.ExtractText() : string.Empty;
                Automation.Start(new KillFlag(world));
                break;
        }
    }
}
