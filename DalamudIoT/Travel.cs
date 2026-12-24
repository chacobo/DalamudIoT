using System;
using System.Reflection;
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
        ResetSearch();
        pendingHunt = null;
        waitingForParty = false;
        deadline = 0;
        travelMessage = "";
    }

    private bool ChangingArea => Conditions[ConditionFlag.BetweenAreas] || Conditions[ConditionFlag.BetweenAreas51];
    private bool ReadyForUi => Player.IsLoaded && !ChangingArea && !Conditions[ConditionFlag.InCombat] &&
        !Conditions[ConditionFlag.OccupiedInEvent] &&
        !Conditions[ConditionFlag.BoundByDuty] && !Conditions[ConditionFlag.WatchingCutscene];
    private bool Ready => ReadyForUi && !Conditions[ConditionFlag.Casting];

    private bool OnWorld(Hunt target) => Player.CurrentWorld.Value.Name.ToString() == target.World;

    private void StartTravel(Hunt target, long now, bool soloOnly = false)
    {
        if (!hunts.Contains(target) || target.Dead) { travelMessage = "Hunt no longer active."; return; }
        BeginTravel(target, now, soloOnly);
    }

    private void BeginTravel(Hunt? target, long now, bool soloOnly = false)
    {
        var grouped = InParty;
        if (soloOnly && (grouped || Party.IsAlliance || InfoProxyCrossRealm.IsAllianceRaid())) return;
        ResetTravel();
        if (!Ready) { travelMessage = "Player busy. Try again when ready."; return; }
        if ((target is null || !OnWorld(target)) && !Commands.Commands.ContainsKey("/li"))
        {
            travelMessage = MissingLi;
            return;
        }
        if (grouped)
        {
            if (LeaveParty(now)) pendingHunt = target;
            return;
        }
        if (target is null) { SendHome(); return; }
        if (!OnWorld(target))
        {
            if (!Commands.ProcessCommand($"/li {target.World}")) { travelMessage = MissingLi; return; }
            joinOnArrival = saved.AutoJoinHunt;
            Log.Information($"Sonar world travel requested for hunt row {hunts.IndexOf(target) + 1}.");
        }
        pendingHunt = target;
        deadline = now + 300_000;
    }

    private static bool InParty => Party.Length > 1 || InfoProxyCrossRealm.IsLocalPlayerInParty();

    private void StartHome(long now) => BeginTravel(null, now);

    private unsafe bool LeaveParty(long now)
    {
        if (Party.IsAlliance || InfoProxyCrossRealm.IsAllianceRaid())
        {
            travelMessage = "Leave the alliance manually before traveling.";
            return false;
        }
        bool leader;
        if (InfoProxyCrossRealm.IsCrossRealmParty()) leader = InfoProxyCrossRealm.IsLocalPlayerPartyLeader();
        else
        {
            var id = Party.PartyLeaderIndex < Party.Length ? Party[(int)Party.PartyLeaderIndex]?.ContentId : null;
            if (id is null or 0) { travelMessage = "Party leader unavailable. Try again."; return false; }
            leader = id == Player.ContentId;
        }
        var proxy = InfoProxyPartyMember.Instance();
        if (proxy == null || !(leader ? proxy->DisbandParty() : proxy->LeaveParty()))
        {
            travelMessage = "Party action failed. Travel stopped.";
            return false;
        }
        waitingForParty = true;
        Log.Information(leader ? "Sonar travel: requested party disband." : "Sonar travel: requested party exit.");
        deadline = now + 10_000;
        return true;
    }

    private void SendHome()
    {
        waitingForParty = false;
        var current = Player.CurrentWorld.RowId;
        var home = Player.HomeWorld.RowId;
        if (current == 0 || home == 0)
        {
            travelMessage = "World unavailable. Try again.";
            return;
        }
        if (current != home)
        {
            if (!Commands.ProcessCommand("/li")) travelMessage = MissingLi;
            return;
        }

        // Lifestream exposes teleport via IPC, but its gateway setting is internal.
        // Resolve it at click time so changes and plugin reloads take effect immediately.
        travelMessage = "Lifestream gateway unavailable. Check Lifestream and attunement.";
        try
        {
            if (!Commands.Commands.TryGetValue("/li", out var li)) return;
            var plugin = li.Handler.Target?.GetType();
            if (plugin?.FullName != "Lifestream.Lifestream") return;
            var config = plugin.GetProperty("C", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
            var gateway = config?.GetType().GetField("WorldChangeAetheryte")?.GetValue(config);
            if (gateway is not Enum city) return;
            var id = Convert.ToUInt32(city);
            if (id is not (2 or 8 or 9)) return;
            if (Api.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport").InvokeFunc(id, 0))
                travelMessage = $"Gateway teleport requested: {city}.";
        }
        catch (Exception ex)
        {
            Log.Warning("Lifestream gateway unavailable ({Error})", ex.GetType().Name);
        }
    }

    private void CancelEndedHunt()
    {
        ResetTravel();
        travelMessage = "Travel canceled: selected hunt is no longer active.";
        Log.Information("Sonar travel canceled: selected hunt ended.");
    }

    private void UpdateTravel(long now)
    {
        if (pendingHunt is { } selected && (!hunts.Contains(selected) || selected.Dead))
        {
            CancelEndedHunt();
            return;
        }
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
            if (!Ready || InParty) return;
            BeginTravel(pendingHunt, now);
            return;
        }
        if (pendingHunt is not { } target) return;
        if (!Ready || !OnWorld(target)) return;
        pendingHunt = null;
        Commands.Commands.TryGetValue("/sonar", out var sonar);
        travelMessage = Hunt.Teleport(target, sonar?.Handler.Target)
            ? "Teleport requested." : "Teleport unavailable. Check Sonar and attunement.";
        if (joinOnArrival && saved.AutoJoinHunt && !target.Dead && !InParty)
        {
            searchTarget = target;
            searchUntil = now + 45_000;
            searchWorld = Player.CurrentWorld.RowId;
        }
        joinOnArrival = false;
    }
}
