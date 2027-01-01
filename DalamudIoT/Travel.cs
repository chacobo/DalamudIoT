using System;
using System.Reflection;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.IoC;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace DalamudIoT;

public sealed partial class Plugin
{
    [PluginService] internal static IPartyList Party { get; private set; } = null!;
    [PluginService] internal static IPlayerState Player { get; private set; } = null!;
    [PluginService] internal static ICondition Conditions { get; private set; } = null!;
    [PluginService] internal static IObjectTable Objects { get; private set; } = null!;

    private Hunt? pendingHunt;
    private bool mapRequested;
    private bool waitingForParty;
    private bool worldTrip, arrived, automaticTrip;
    private int teleportAttempts;
    private bool observingTeleport, teleportRejected, castSeen, requestSeen, zoneSeen;
    private long retryTeleportAt;
    private const int AutoLocationDelayMs = 100;
    private long deadline;
    private string travelMessage = "";
    private const string MissingLi = "Lifestream /li unavailable. Check that it is enabled.";

    private void ResetTravel()
    {
        arrival = null;
        ResetSearch();
        ResetTeleport();
        travelMessage = "";
    }

    private void ResetTeleport()
    {
        joinOnArrival = false;
        pendingHunt = null;
        mapRequested = false;
        waitingForParty = false;
        worldTrip = arrived = automaticTrip = false;
        teleportAttempts = 0;
        observingTeleport = teleportRejected = castSeen = requestSeen = zoneSeen = false;
        retryTeleportAt = 0;
        deadline = 0;
    }

    private bool ChangingArea => Conditions[ConditionFlag.BetweenAreas] || Conditions[ConditionFlag.BetweenAreas51];
    private bool ReadyForUi => Player.IsLoaded && !ChangingArea && !Conditions[ConditionFlag.InCombat] &&
        !Conditions[ConditionFlag.OccupiedInEvent] &&
        !Conditions[ConditionFlag.BoundByDuty] && !Conditions[ConditionFlag.WatchingCutscene];
    private bool Ready => ReadyForUi && !Conditions[ConditionFlag.Casting];

    private bool OnWorld(Hunt target) => Player.CurrentWorld.Value.Name.ToString() == target.World;

    // Lifestream clicks visible Talk windows while busy. Check before creating a trip:
    // waiting for dialogue to close would turn a skipped report into a delayed departure.
    private static bool InStoryScene() =>
        Conditions[ConditionFlag.WatchingCutscene] || Conditions[ConditionFlag.WatchingCutscene78] ||
        Conditions[ConditionFlag.OccupiedInCutSceneEvent] || Conditions[ConditionFlag.OccupiedInQuestEvent] ||
        Conditions[ConditionFlag.OccupiedInEvent] || OverlayVisible("Talk");

    private void StartTravel(Hunt target, long now, bool soloOnly = false)
    {
        if (!hunts.Contains(target) || target.Dead) { travelMessage = "Hunt no longer active."; return; }
        if (soloOnly && InStoryScene())
        {
            travelMessage = "Auto-travel skipped during dialogue or cutscene. Use Travel when ready.";
            Log.Information("Sonar auto-travel skipped: dialogue or cutscene active.");
            return;
        }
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
        if (target is null) { selectedMark = null; SendHome(); return; }
        // Manual Travel explicitly requests the full trip. The two checkboxes
        // control only trips started automatically by a new report.
        if (soloOnly && !(OnWorld(target) ? saved.AutoLocation : saved.AutoTravel)) return;
        automaticTrip = soloOnly;
        if (!OnWorld(target))
        {
            if (!Commands.ProcessCommand($"/li {target.World}")) { travelMessage = MissingLi; return; }
            worldTrip = true;
            joinOnArrival = saved.AutoJoinHunt;
            Log.Information($"Sonar world travel requested for hunt row {hunts.IndexOf(target) + 1}.");
        }
        selectedMark = pendingHunt = target;
        if (automaticTrip && !worldTrip) retryTeleportAt = now + AutoLocationDelayMs;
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

    private static bool LifestreamBusy()
    {
        try { return Api.GetIpcSubscriber<bool>("Lifestream.IsBusy").InvokeFunc(); }
        catch (Exception) { return false; } // Older builds can lack this IPC.
    }

    private static unsafe bool RequestActive()
    {
        var telepo = Telepo.Instance();
        return telepo != null && telepo->ActiveTeleportRequest;
    }

    private static bool OverlayVisible(string name)
    {
        var addon = GameGui.GetAddonByName(name, 1);
        return !addon.IsNull && addon.IsVisible;
    }

    private static bool VisitReady() => !Conditions[ConditionFlag.ReadyingVisitOtherWorld] &&
        !Conditions[ConditionFlag.WaitingToVisitOtherWorld] && !Conditions[ConditionFlag.Casting87] &&
        Objects.LocalPlayer is { IsTargetable: true, IsCasting: false } &&
        !OverlayVisible("NowLoading") && !OverlayVisible("FadeMiddle") && !OverlayVisible("FadeBack") &&
        !RequestActive() && !LifestreamBusy();

    private void OnTravelZoneInit(ZoneInitEventArgs zone)
    {
        if (observingTeleport) zoneSeen = true;
    }

    private void OnTravelLog(ILogMessage message)
    {
        // LogMessage 1672: "Unable to teleport at this time." Ignore unrelated errors.
        if (!observingTeleport) return;
        if (message.LogMessageId == 1672) teleportRejected = true;
        if (message.LogMessageId == 1665) Log.Information("Game reports another teleport already underway (1665).");
    }

    private void ObserveTeleport(long now)
    {
        if (zoneSeen || ChangingArea)
        {
            Log.Information($"Hunt teleport zone transition observed. Cast={castSeen}, native request={requestSeen}.");
            if (pendingHunt is { } target && (saved.PreferredJob != 0 || saved.AutoMount))
                arrival = new HuntArrival(target, saved, now);
            ResetTeleport();
            travelMessage = "";
            return;
        }
        var active = RequestActive();
        requestSeen |= active;
        if (!castSeen && Objects.LocalPlayer is { IsCasting: true, CastActionId: 5 })
        {
            castSeen = true;
            Log.Information("Hunt Teleport cast started.");
        }
        // Neither a cleared native flag nor a missing cast proves failure. Never
        // replay after a cast, zoning, or an ambiguous timeout.
        if (!teleportRejected || active || castSeen || !Ready || Objects.LocalPlayer is not { IsCasting: false }) return;
        if (retryTeleportAt == 0)
        {
            Log.Information("Hunt teleport rejected by game before cast (1672).");
            RetryTeleport(now);
            return;
        }
        // Keep observing during backoff in case a cast or zone change supersedes the error.
        if (now < retryTeleportAt) return;
        observingTeleport = false;
    }

    private void OpenHuntMap(Hunt target, object? handler)
    {
        // The player is still at the departure point. Use the locked destination,
        // and don't reopen the map if the game later rejects and retries the cast.
        if (!saved.AutoMap || mapRequested || target != selectedMark || target.Dead || !hunts.Contains(target)) return;
        mapRequested = true;
        if (!Hunt.OpenMap(target, handler, out var result))
            travelMessage = "Could not open the selected hunt in Sonar.";
        Log.Information($"Hunt map: {result}.");
    }

    private void RetryTeleport(long now)
    {
        if (teleportAttempts < 5)
        {
            retryTeleportAt = now + 500;
            travelMessage = "Teleport unavailable. Retrying...";
            return;
        }
        ResetTeleport();
        travelMessage = "Teleport unavailable. Check Sonar and attunement.";
    }

    private static unsafe bool CanTeleport()
    {
        var actions = ActionManager.Instance();
        // Same availability check as Lifestream's TeleportService (Teleport = action 5).
        return actions != null && actions->AnimationLock <= 0 && actions->GetActionStatus(ActionType.Action, 5) == 0;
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
            Log.Information($"Travel follow-up timed out. Arrived={arrived}, teleport attempts={teleportAttempts}, accepted={observingTeleport}, native request={requestSeen}, cast={castSeen}.");
            travelMessage = observingTeleport ? "Teleport unconfirmed. No automatic retry." : "Travel follow-up timed out.";
            ResetTeleport();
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
        if (observingTeleport)
        {
            ObserveTeleport(now);
            if (observingTeleport || pendingHunt == null) return;
        }
        if (!Ready || Client.TerritoryType == 0) return;
        if (!OnWorld(target))
        {
            if (arrived) ResetTravel();
            return;
        }
        if (!arrived)
        {
            arrived = true;
            deadline = now + 15_000;
            // UpdateSearch runs after UpdateTravel. Arm it once, independently
            // of teleport availability, and never restart it during retries.
            if (joinOnArrival && saved.AutoJoinHunt && !InParty)
            {
                searchTarget = target;
                searchUntil = now + 45_000;
                searchWorld = Player.CurrentWorld.RowId;
            }
        }
        if (automaticTrip && !saved.AutoLocation)
        {
            ResetTeleport();
            travelMessage = "On hunt world. Location travel is off.";
            return;
        }
        if (now < retryTeleportAt) return;
        if (!CanTeleport() || (worldTrip && !VisitReady()))
        {
            if (retryTeleportAt == 0) Log.Information("Waiting for Teleport availability or Lifestream completion.");
            retryTeleportAt = now;
            return;
        }
        Commands.Commands.TryGetValue("/sonar", out var sonar);
        teleportAttempts++;
        retryTeleportAt = 0;
        observingTeleport = worldTrip || saved.AutoMap || saved.PreferredJob != 0 || saved.AutoMount;
        teleportRejected = requestSeen = false;
        var accepted = Hunt.Teleport(target, sonar?.Handler.Target, out var result);
        Log.Information($"Hunt teleport attempt {teleportAttempts}: {result}.");
        if (target.Dead) { CancelEndedHunt(); return; }
        if (!accepted)
        {
            observingTeleport = false;
            RetryTeleport(now);
            return;
        }
        if (observingTeleport)
        {
            travelMessage = "";
            OpenHuntMap(target, sonar?.Handler.Target);
            ObserveTeleport(now);
            return;
        }
        ResetTeleport();
        travelMessage = "Teleport requested.";
    }
}
