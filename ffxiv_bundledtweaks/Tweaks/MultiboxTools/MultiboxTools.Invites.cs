using FFXIVClientStructs.FFXIV.Client.Game.Network;
using FFXIVClientStructs.FFXIV.Client.Network;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System.Threading.Tasks;

namespace ComplexTweaks.Tweaks;

public partial class MultiboxTools {
    private static readonly TimeSpan InviteResultTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CrossRealmTimeout = TimeSpan.FromSeconds(10);

    private sealed class PendingInvite(ClientSnapshot peer) {
        public ClientSnapshot Peer { get; } = peer;
        public TaskCompletionSource<InviteResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct InviteResult(uint ErrorCode, InviteType Type, string Name, ushort HomeWorldId);

    private PendingInvite? _pendingInvite;

    [AddressHook<PacketDispatcher>(nameof(PacketDispatcher.MemberFunctionPointers.HandleInviteResultPacket))]
    private unsafe void HandleInviteResultPacket(uint targetId, InviteResultPacket* packet) {
        HandleInviteResultPacketHook.Original(targetId, packet);
        try {
            if (packet == null || packet->Type is not (InviteType.Party or InviteType.CrossRealmParty or InviteType.InstanceParty))
                return;

            var result = new InviteResult(packet->LogMessageId, packet->Type, packet->NameString, packet->HomeWorldId);
            Log($"Invite result: {packet->NameString}@{result.HomeWorldId} type={result.Type} error={result.ErrorCode}");

            if (_pendingInvite is { } pending && string.Equals(pending.Peer.Name, packet->NameString, StringComparison.OrdinalIgnoreCase)) {
                _pendingInvite = null;
                pending.Result.TrySetResult(result);
            }
        }
        catch (Exception ex) {
            Error(ex, "Error in invite result hook");
        }
    }

    private unsafe void OnSelectYesnoSetup(AddonEvent type, AddonArgs args) {
        var addon = (AtkUnitBase*)args.Addon.Address;
        var agent = AgentPartyInvite.Instance();
        if (addon == null || agent == null || agent->ConfirmAddonId != addon->Id)
            return;

        var proxy = InfoProxyPartyInvite.Instance();
        if (proxy == null || proxy->InviterName.Length == 0)
            return;

        var name = proxy->InviterName.ToString();
        var world = proxy->InviterWorldId;
        var peer = GetPeers().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && (world == 0 || p.WorldId == world));
        if (peer is null)
            return;

        if (proxy->RespondToInvitation(name, true)) {
            Log($"Accepted party invite from {peer.DisplayName}");
            addon->Close(true);
        }
        else
            Warning($"Failed to accept party invite from {peer.DisplayName}");
    }

    private void FormParty() {
        var peers = GetPeers().Where(p => p.Cid != 0 && !IsInParty(p.Cid)).ToList();
        if (peers.Count == 0) {
            Log("Form Party: no inviteable clients");
            return;
        }

        _ = Task.Run(async () => {
            var invited = 0;
            foreach (var peer in peers) {
                if (await InviteAndWait(peer))
                    invited++;
            }
            Log($"Form Party: invited {invited}/{peers.Count} client(s)");
        });
    }

    private async Task<bool> InviteAndWait(ClientSnapshot peer) {
        var (pending, wasCrossRealm) = await IFramework.Get().Run(() => {
            var crossRealm = InfoProxyCrossRealm.IsCrossRealmParty();
            var p = new PendingInvite(peer);
            _pendingInvite = p;
            if (TryInviteClient(peer))
                return (p, crossRealm);
            _pendingInvite = null;
            return ((PendingInvite?)null, crossRealm);
        });
        if (pending is null)
            return false;

        var finished = await Task.WhenAny(pending.Result.Task, Task.Delay(InviteResultTimeout));
        if (finished != pending.Result.Task) {
            await IFramework.Get().Run(() => { if (_pendingInvite == pending) _pendingInvite = null; });
            Warning($"No invite result from server for {peer.DisplayName} within {InviteResultTimeout.TotalSeconds}s");
            return false;
        }

        var result = pending.Result.Task.Result;
        if (result.ErrorCode != 0) {
            Warning($"Server rejected invite for {peer.DisplayName} (type {result.Type}, error {result.ErrorCode})");
            return false;
        }

        // the first cross-world invite turns the party cross-world, which cancels anything sent before the switch lands
        if (result.Type is InviteType.CrossRealmParty && !wasCrossRealm) {
            var start = DateTime.UtcNow;
            while (!await IFramework.Get().Run(InfoProxyCrossRealm.IsCrossRealmParty)) {
                if (DateTime.UtcNow - start > CrossRealmTimeout) {
                    Warning($"Party didn't become cross-world within {CrossRealmTimeout.TotalSeconds}s of inviting {peer.DisplayName}");
                    break;
                }
                await IFramework.Get().DelayTicks(1);
            }
        }
        return true;
    }
}
