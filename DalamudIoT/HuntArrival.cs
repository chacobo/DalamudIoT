using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace DalamudIoT;

internal enum ArrivalStep { Wait, Equip, Stance, Mount, Done }

internal sealed record TankStance(string Name, uint ActionId, uint StatusId)
{
    internal const int RequiredLevel = 10;
    // Only verified PvE action/status pairs. New jobs can still equip without a mapping.
    internal static TankStance? ForJob(uint id) => id switch
    {
        1 or 19 => new("Iron Will", 28, 79),
        3 or 21 => new("Defiance", 48, 91),
        32 => new("Grit", 3629, 743),
        37 => new("Royal Guard", 16142, 1833),
        _ => null
    };
}

internal sealed class HuntArrival(Hunt target, Settings settings, long now)
{
    internal Hunt Target { get; } = target;
    internal long Deadline { get; } = now + 30_000;
    internal uint JobId { get; private set; } = settings.PreferredJob;
    internal TankStance? Stance { get; private set; } = settings.AutoStance ? TankStance.ForJob(settings.PreferredJob) : null;
    internal bool Mount { get; private set; } = settings.AutoMount;
    internal bool Reached, GearRequested, StanceRequested;

    // Changes may cancel queued steps, but cannot add new ones to an existing arrival.
    internal void ApplySettings(Settings next)
    {
        if (JobId != next.PreferredJob) JobId = 0;
        if (JobId == 0 || !next.AutoStance) Stance = null;
        Mount &= next.AutoMount;
    }

    internal ArrivalStep Next(uint currentJob, bool hasStance)
    {
        if (JobId != 0 && currentJob != JobId) return GearRequested || StanceRequested ? ArrivalStep.Wait : ArrivalStep.Equip;
        if (Stance != null && !hasStance) return StanceRequested ? ArrivalStep.Wait : ArrivalStep.Stance;
        return Mount ? ArrivalStep.Mount : ArrivalStep.Done;
    }
}

public sealed partial class Plugin
{
    private const uint FlyingMountRoulette = 24;
    private HuntArrival? arrival;

    private void StopArrival(string message)
    {
        arrival = null;
        travelMessage = message;
        Log.Information($"Hunt arrival: {message}");
    }

    private unsafe void UpdateArrival(long now)
    {
        if (arrival is not { } trip) return;
        if (trip.Target != selectedMark || trip.Target.Dead || !hunts.Contains(trip.Target) ||
            (trip.JobId == 0 && !trip.Mount) || Conditions[ConditionFlag.InCombat] || Conditions[ConditionFlag.Unconscious])
        {
            arrival = null;
            return;
        }
        if (now >= trip.Deadline) { StopArrival("Hunt arrival actions timed out."); return; }
        // ZoneInit can precede player/instance updates. Wait for a positive match,
        // then cancel if the player leaves that destination during setup.
        if (currentMark != trip.Target)
        {
            if (trip.Reached) arrival = null;
            return;
        }
        if (ChangingArea || !Player.IsLoaded || Client.TerritoryType == 0 ||
            Objects.LocalPlayer is not { IsTargetable: true, IsCasting: false } player ||
            OverlayVisible("NowLoading") || OverlayVisible("FadeMiddle") || OverlayVisible("FadeBack")) return;
        trip.Reached = true;
        if (player.IsDead || Conditions[ConditionFlag.Mounted] || Conditions[ConditionFlag.RidingPillion] ||
            Conditions[ConditionFlag.Mounting] || Conditions[ConditionFlag.Mounting71] ||
            Conditions[ConditionFlag.MountOrOrnamentTransition])
        {
            arrival = null;
            return;
        }
        if (!Ready || Conditions[ConditionFlag.Occupied] || Conditions[ConditionFlag.Casting87] ||
            player.Level == 0 || player.ClassJob.RowId == 0 || player.ClassJob.RowId != Player.ClassJob.RowId) return;
        var actions = ActionManager.Instance();
        if (actions == null || actions->AnimationLock > 0 || actions->ActionQueued) return;
        var stance = trip.Stance;
        var stanceSatisfied = stance == null || player.Level < TankStance.RequiredLevel ||
            player.StatusList.Any(s => s.StatusId == stance.StatusId);
        switch (trip.Next(player.ClassJob.RowId, stanceSatisfied))
        {
            case ArrivalStep.Equip:
                var job = FindJob(trip.JobId);
                if (job == null || !Unlocked(job)) { StopArrival("Preferred job unavailable on this character."); return; }
                var sets = RaptureGearsetModule.Instance();
                if (sets == null) return;
                for (int id = 0; id < 100; id++)
                {
                    if (!sets->IsValidGearset(id)) continue;
                    var set = sets->GetGearset(id);
                    if (set == null || set->ClassJob != trip.JobId ||
                        (set->Flags & RaptureGearsetModule.GearsetFlag.MainHandMissing) != 0) continue;
                    trip.GearRequested = true;
                    if (sets->EquipGearset(id, 0) != 0) StopArrival($"Could not equip the {job.Abbreviation} gearset.");
                    else Log.Information($"Hunt arrival: requested {job.Abbreviation} gearset.");
                    return;
                }
                StopArrival($"Save a {job.Abbreviation} gearset with an available weapon first.");
                return;
            case ArrivalStep.Stance when stance != null:
                // Stance buttons transform into their release actions. Never toggle one off.
                if (actions->GetAdjustedActionId(stance.ActionId) != stance.ActionId ||
                    actions->GetActionStatus(ActionType.Action, stance.ActionId) != 0) return;
                trip.StanceRequested = true;
                if (!actions->UseAction(ActionType.Action, stance.ActionId)) StopArrival($"{stance.Name} was unavailable.");
                else Log.Information($"Hunt arrival: requested {stance.Name}.");
                return;
            case ArrivalStep.Mount:
                if (actions->GetActionStatus(ActionType.GeneralAction, FlyingMountRoulette) != 0) return;
                StopArrival(actions->UseAction(ActionType.GeneralAction, FlyingMountRoulette)
                    ? "Flying Mount Roulette requested." : "Flying Mount Roulette was unavailable.");
                return;
            case ArrivalStep.Done:
                arrival = null;
                return;
        }
    }
}
