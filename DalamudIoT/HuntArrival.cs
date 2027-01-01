using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace DalamudIoT;

internal enum ArrivalStep { Wait, Equip, IronWill, Mount, Done }

internal sealed class HuntArrival(Hunt target, Settings settings, long now)
{
    internal Hunt Target { get; } = target;
    internal long Deadline { get; } = now + 30_000;
    internal bool Paladin { get; private set; } = settings.AutoPaladin;
    internal bool Mount { get; private set; } = settings.AutoMount;
    internal bool Reached, GearRequested, StanceRequested;

    // Changes may cancel queued steps, but cannot add new ones to an existing arrival.
    internal void ApplySettings(Settings next)
    {
        Paladin &= next.AutoPaladin;
        Mount &= next.AutoMount;
    }

    internal ArrivalStep Next(bool isPaladin, bool hasIronWill)
    {
        if (Paladin && !isPaladin) return GearRequested || StanceRequested ? ArrivalStep.Wait : ArrivalStep.Equip;
        if (Paladin && !hasIronWill) return StanceRequested ? ArrivalStep.Wait : ArrivalStep.IronWill;
        return Mount ? ArrivalStep.Mount : ArrivalStep.Done;
    }
}

public sealed partial class Plugin
{
    private const uint PaladinJob = 19, IronWill = 28, IronWillStatus = 79, FlyingMountRoulette = 24;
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
            (!trip.Paladin && !trip.Mount) || Conditions[ConditionFlag.InCombat] || Conditions[ConditionFlag.Unconscious])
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
            player.ClassJob.RowId == 0 || player.ClassJob.RowId != Player.ClassJob.RowId) return;
        var actions = ActionManager.Instance();
        if (actions == null || actions->AnimationLock > 0 || actions->ActionQueued) return;
        var isPaladin = player.ClassJob.RowId == PaladinJob;
        var stance = trip.Paladin && isPaladin && player.StatusList.Any(s => s.StatusId == IronWillStatus);
        switch (trip.Next(isPaladin, stance))
        {
            case ArrivalStep.Equip:
                var sets = RaptureGearsetModule.Instance();
                if (sets == null) return;
                for (int id = 0; id < 100; id++)
                {
                    if (!sets->IsValidGearset(id)) continue;
                    var set = sets->GetGearset(id);
                    if (set == null || set->ClassJob != PaladinJob ||
                        (set->Flags & RaptureGearsetModule.GearsetFlag.MainHandMissing) != 0) continue;
                    trip.GearRequested = true;
                    if (sets->EquipGearset(id, 0) != 0) StopArrival("Could not equip the PLD gearset.");
                    else Log.Information("Hunt arrival: requested PLD gearset.");
                    return;
                }
                StopArrival("Save a PLD gearset with an available weapon first.");
                return;
            case ArrivalStep.IronWill:
                // The button becomes Release Iron Will while active. Never queue the toggle twice.
                if (actions->GetAdjustedActionId(IronWill) != IronWill ||
                    actions->GetActionStatus(ActionType.Action, IronWill) != 0) return;
                trip.StanceRequested = true;
                if (!actions->UseAction(ActionType.Action, IronWill)) StopArrival("Iron Will was unavailable.");
                else Log.Information("Hunt arrival: requested Iron Will.");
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
