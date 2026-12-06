using Dalamud.Game;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TimeZoneNames;

namespace ComplexTweaks.Tweaks;

public class TimezoneTranslator : Tweak {
    public override string Name => "Timezone Translator";
    public override string Description => "Translates system message timestamps in chat to your time zone";

    // the server times are relative to the server associated with a given language, not whatever you log in to. fun.
    private static readonly Dictionary<ClientLanguage, (string Culture, string TimeZone)> Servers = new() {
        { ClientLanguage.Japanese, ("ja-JP", "Asia/Tokyo") },
        { ClientLanguage.English, ("en-US", "America/Los_Angeles") },
        { ClientLanguage.German, ("de-DE", "Europe/Berlin") },
        { ClientLanguage.French, ("fr-FR", "Europe/Paris") },
    };

    private static readonly string[] ChatPanels = ["ChatLogPanel_0", "ChatLogPanel_1", "ChatLogPanel_2", "ChatLogPanel_3"];

    private readonly Dictionary<ClientLanguage, ServerTimestampTranslator> _translators = [];
    private DalamudLinkPayload _linkPayload = null!;

    public override void OnEnable() {
        IChatGui.Get().ChatMessage += OnChatMessage;
        _linkPayload = IChatGui.Get().AddChatLinkHandler((uint)LinkHandlerId.TimestampLinkPayload, (_, _) => { });
        IAddonLifecycle.Get().RegisterListener(AddonEvent.PostReceiveEvent, ChatPanels, OnChatPanelEvent);
    }

    public override void OnDisable() {
        IChatGui.Get().ChatMessage -= OnChatMessage;
        IChatGui.Get().RemoveChatLinkHandler((uint)LinkHandlerId.TimestampLinkPayload);
        IAddonLifecycle.Get().UnregisterListener(OnChatPanelEvent);
    }

    private ServerTimestampTranslator? GetTranslator(ClientLanguage language) {
        if (_translators.TryGetValue(language, out var translator))
            return translator;
        if (!Servers.TryGetValue(language, out var server))
            return null;
        return _translators[language] = new ServerTimestampTranslator(language, new CultureInfo(server.Culture), TimeZoneInfo.FindSystemTimeZoneById(server.TimeZone));
    }

    private void OnChatMessage(IHandleableChatMessage message) {
        if (message.LogKind is not XivChatType.Notice) return;
        if (message.Message.TextValue.IsEmpty) return;
        if (GetTranslator(IClientState.Get().ClientLanguage) is not { } translator) return;

        var payloads = message.Message.Payloads;
        var ranges = new (int Start, int End)?[payloads.Count];
        var full = new StringBuilder();
        for (var i = 0; i < payloads.Count; i++) {
            if (payloads[i] is TextPayload { Text: { } text }) {
                ranges[i] = (full.Length, full.Length + text.Length);
                full.Append(text);
            }
        }

        var original = full.ToString();
        var replacements = translator.FindReplacements(original, DateTime.UtcNow, TimeZoneInfo.Local);
        if (replacements.Count == 0) {
            if (translator.TimeZoneLabel.IsMatch(original))
                Warning($"Notice mentions the server time zone but no timestamp was recognised: [{original}]");
            return;
        }

        var localTz = LocalTzAbbreviation;
        if (!translator.TimeZoneLabel.IsMatch(original)) // jp notices don't state a zone
            replacements[^1] = replacements[^1] with { Text = $"{replacements[^1].Text} ({localTz})" };

        var sb = new SeStringBuilder();
        var inLink = false;
        for (var i = 0; i < payloads.Count; i++) {
            if (ranges[i] is not { } range) {
                if (payloads[i] is RawPayload raw && raw.Data.SequenceEqual(RawPayload.LinkTerminator.Data))
                    inLink = false;
                else if (payloads[i].Encode() is [0x02, (byte)MacroCode.Link, ..])
                    inLink = true;
                sb.Add(payloads[i]);
                continue;
            }

            foreach (var (text, replacement) in ServerTimestampTranslator.Split(original, replacements, range.Start, range.End)) {
                var localText = translator.TimeZoneLabel.Replace(text, _ => localTz);
                if (replacement is not { } r || inLink) {
                    sb.AddText(localText);
                    continue;
                }
                sb.Add(CreateOriginalLink(r.Original));
                sb.AddText(localText);
                sb.Add(RawPayload.LinkTerminator);
            }
        }

        message.Message = sb.Build();
        Log($"Translated notice [{original}] -> [{message.Message.TextValue}]");
    }

    private DalamudLinkPayload CreateOriginalLink(string original) {
        var bytes = new Lumina.Text.SeStringBuilder()
            .BeginMacro(MacroCode.Link)
            .AppendIntExpression((int)Payload.EmbeddedInfoType.DalamudLink - 1)
            .AppendUIntExpression(_linkPayload.CommandId)
            .AppendIntExpression(0)
            .AppendIntExpression(0)
            .BeginStringExpression()
            .Append(JsonSerializer.Serialize(new[] { _linkPayload.Plugin, original }))
            .EndExpression()
            .EndMacro()
            .ToArray();
        return (DalamudLinkPayload)SeString.Parse(bytes).Payloads[0];
    }

    private unsafe void OnChatPanelEvent(AddonEvent type, AddonArgs args) {
        if (args is not AddonReceiveEventArgs receiveArgs || (int)receiveArgs.AtkEventType != (int)AtkEventType.LinkMouseOver) return;
        var link = receiveArgs.AtkEventData.Cast<AtkEventData>()->LinkData;
        if (link == null || link->Payload == null || (Payload.EmbeddedInfoType)(link->LinkType + 1) != Payload.EmbeddedInfoType.DalamudLink) return;

        foreach (var payload in new ReadOnlySeStringSpan(link->Payload)) {
            if (SeString.Parse(new Lumina.Text.SeStringBuilder().Append(payload).ToArray()).Payloads is [DalamudLinkPayload p, ..]
                && p.Plugin == _linkPayload.Plugin && p.CommandId == _linkPayload.CommandId) {
                var panel = args.GetAddon<AddonChatLogPanel>();
                AtkStage.Instance()->TooltipManager.ShowTooltip(panel->Id, (AtkResNode*)panel->ChatText, $"Original: {p.ExtraString}");
            }
            break; // only the link macro itself matters
        }
    }

    private static string LocalTzAbbreviation {
        get {
            var local = TimeZoneInfo.Local;
            var now = DateTime.Now;

            try {
                var abbrs = TZNames.GetAbbreviationsForTimeZone(local.Id, CultureInfo.CurrentCulture.Name);
                var candidate = local.IsDaylightSavingTime(now) ? abbrs.Daylight : abbrs.Standard;
                if (!string.IsNullOrWhiteSpace(candidate))
                    return candidate;
            }
            catch {
                // fall through to offset-based abbreviation
            }

            var offset = local.GetUtcOffset(now);
            var sign = offset >= TimeSpan.Zero ? "+" : "-";
            var hours = Math.Abs(offset.Hours).ToString("00", CultureInfo.InvariantCulture);
            var minutes = Math.Abs(offset.Minutes).ToString("00", CultureInfo.InvariantCulture);

            return minutes == "00" ? $"GMT{sign}{hours}" : $"GMT{sign}{hours}:{minutes}";
        }
    }
}
