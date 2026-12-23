using System;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.IoC;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace DalamudIoT;

public sealed partial class Plugin
{
    [PluginService] internal static IPartyList Party { get; private set; } = null!;
    [PluginService] internal static IPlayerState Player { get; private set; } = null!;
    [PluginService] internal static ICondition Conditions { get; private set; } = null!;

    private Hunt? pendingHunt;
    private bool waitingForParty;
    private long deadline;
    private string travelMessage = "";
    private const string MissingLi = "Lifestream /li unavailable. Check that it is enabled.";

    private void ResetTravel()
    {
        pendingHunt = null;
        waitingForParty = false;
        deadline = 0;
        travelMessage = "";
    }

    private bool Ready => Player.IsLoaded && !Conditions[ConditionFlag.BetweenAreas] &&
        !Conditions[ConditionFlag.BetweenAreas51] && !Conditions[ConditionFlag.InCombat] &&
        !Conditions[ConditionFlag.Casting] && !Conditions[ConditionFlag.OccupiedInEvent] &&
        !Conditions[ConditionFlag.BoundByDuty] && !Conditions[ConditionFlag.WatchingCutscene];

    private bool OnWorld(Hunt target) => Player.CurrentWorld.Value.Name.ToString() == target.World;

    private void StartTravel(Hunt target, long now)
    {
        ResetTravel();
        if (!Ready) { travelMessage = "Player busy. Try again when ready."; return; }
        if (!(saved.TeleportAfterTravel && OnWorld(target)) && !Commands.ProcessCommand($"/li {target.World}"))
        {
            travelMessage = MissingLi;
            return;
        }
        if (!saved.TeleportAfterTravel) return;
        pendingHunt = target;
        deadline = now + 300_000;
    }

    private static bool InParty => Party.Length > 1 || InfoProxyCrossRealm.IsLocalPlayerInParty();

    private unsafe void StartHome(long now)
    {
        ResetTravel();
        if (!Ready) { travelMessage = "Player busy. Try again when ready."; return; }
        if (!Commands.Commands.ContainsKey("/li")) { travelMessage = MissingLi; return; }
        if (!InParty) { SendHome(); return; }
        if (Party.IsAlliance || InfoProxyCrossRealm.IsAllianceRaid())
        {
            travelMessage = "Leave the alliance manually before traveling home.";
            return;
        }
        bool leader;
        if (InfoProxyCrossRealm.IsCrossRealmParty()) leader = InfoProxyCrossRealm.IsLocalPlayerPartyLeader();
        else
        {
            var id = Party.PartyLeaderIndex < Party.Length ? Party[(int)Party.PartyLeaderIndex]?.ContentId : null;
            if (id is null or 0) { travelMessage = "Party leader unavailable. Try again."; return; }
            leader = id == Player.ContentId;
        }
        var proxy = InfoProxyPartyMember.Instance();
        if (proxy == null || !(leader ? proxy->DisbandParty() : proxy->LeaveParty()))
        {
            travelMessage = "Party action failed. Home travel stopped.";
            return;
        }
        waitingForParty = true;
        deadline = now + 10_000;
    }

    private void SendHome()
    {
        waitingForParty = false;
        if (!Commands.ProcessCommand("/li")) travelMessage = MissingLi;
    }

    private void UpdateTravel(long now)
    {
        if (!waitingForParty && pendingHunt is null) return;
        if (now >= deadline)
        {
            ResetTravel();
            travelMessage = "Travel follow-up timed out.";
            homeUntil = Math.Max(homeUntil, now + 5000);
            return;
        }
        if (waitingForParty)
        {
            if (Ready && !InParty) SendHome();
            return;
        }
        if (pendingHunt is not { } target) return;
        if (!saved.TeleportAfterTravel || !hunts.Contains(target) || target.Dead)
        {
            pendingHunt = null;
            travelMessage = "Follow-up teleport canceled.";
            return;
        }
        if (!Ready || !OnWorld(target)) return;
        pendingHunt = null;
        Commands.Commands.TryGetValue("/sonar", out var sonar);
        travelMessage = Hunt.Teleport(target, sonar?.Handler.Target)
            ? "Teleport requested." : "Teleport unavailable. Check Sonar and attunement.";
    }
}
