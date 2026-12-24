using System.Collections.Generic;
using Dalamud.Game.Gui.PartyFinder.Types;
using Dalamud.IoC;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DalamudIoT;

public sealed partial class Plugin
{
    [PluginService] internal static IPartyFinderGui Finder { get; private set; } = null!;
    private enum SearchStep { Open, Refresh, Listings, Opening, Detail, Closing, Confirm }
    private const byte HuntTab = 11; // TheHunt = 1 << 11
    private SearchStep step;
    private bool joinOnArrival;
    private Hunt? searchTarget;
    private long searchUntil, retryAt, stepUntil;
    private uint searchWorld;
    private ulong selectedListing;
    private readonly Queue<ulong> candidates = new();
    private readonly HashSet<ulong> skipped = new();
    private readonly HashSet<ulong> received = new();

    private void ResetSearch()
    {
        joinOnArrival = false;
        searchTarget = null;
        step = SearchStep.Open;
        candidates.Clear();
        skipped.Clear();
        received.Clear();
        selectedListing = 0;
        retryAt = 0;
    }

    private void StopSearch(string reason)
    {
        Log.Information($"Hunt Party Finder stopped at {step}: {reason} Received={received.Count}, skipped={skipped.Count}.");
        ResetSearch();
        travelMessage = reason;
    }

    private void OnListing(IPartyFinderListing listing, IPartyFinderListingEventArgs args)
    {
        // Show() can deliver the whole batch before the tab request runs.
        if (searchTarget == null || listing.Id == 0 || listing.Category != DutyCategory.TheHunt) return;
        var world = listing.World.RowId != 0 ? listing.World.RowId : listing.CurrentWorld.RowId;
        if (!args.Visible || (world != 0 && world != searchWorld) || listing.Parties > 1 ||
            (listing.SearchArea & (SearchAreaFlags.Private | SearchAreaFlags.AllianceRaid)) != 0 ||
            listing.SlotsFilled >= listing.SlotsAvailable)
        {
            skipped.Add(listing.Id);
            return;
        }
        if (received.Add(listing.Id)) candidates.Enqueue(listing.Id);
    }

    private unsafe ulong NextListing(AgentLookingForGroup* agent)
    {
        // Cached rows may never raise ReceiveListing. Prefer the client's displayed order.
        if (agent->CategoryTab == HuntTab && agent->SearchAreaTab != 2)
        {
            var rows = agent->Listings.ListingIds;
            for (var i = 0; i < rows.Length && i < agent->NumberOfListingsDisplayed; i++)
                if (rows[i] != 0 && !skipped.Contains(rows[i])) return rows[i];
        }
        while (candidates.TryDequeue(out var id))
            if (!skipped.Contains(id)) return id;
        return 0;
    }

    private unsafe void UpdateSearch(long now)
    {
        if (!saved.AutoJoinHunt || searchTarget is not { } target || target.Dead || !hunts.Contains(target) ||
            now >= searchUntil || InParty || (Player.IsLoaded && !ChangingArea && !OnWorld(target)))
        {
            if (now >= searchUntil) StopSearch("Party Finder search timed out.");
            else if (InParty) StopSearch("Already in a party.");
            else StopSearch("Hunt search canceled.");
            return;
        }
        // Start while the teleport casts. Zoning can close the finder; reopen it
        // after loading only if we haven't already pressed Join.
        if (ChangingArea && step != SearchStep.Confirm && step != SearchStep.Open)
        {
            step = SearchStep.Open;
            retryAt = 0;
            candidates.Clear();
            received.Clear();
            skipped.Clear();
        }
        if (!ReadyForUi) return;
        var agent = AgentLookingForGroup.Instance();
        if (agent == null) return;
        var dialog = GameGui.GetAddonByName("SelectYesno", 1);
        var detail = GameGui.GetAddonByName("LookingForGroupDetail", 1);
        var showingDetail = !detail.IsNull && detail.IsVisible;
        ref var listing = ref agent->LastViewedListing;
        var matches = listing.ListingId == selectedListing && listing.Category == AgentLookingForGroup.DutyCategory.TheHunt;
        if (!dialog.IsNull && dialog.IsVisible)
        {
            if (step == SearchStep.Confirm && matches && now < stepUntil && agent->JoinConfirmAddonId != 0 &&
                dialog.Id == agent->JoinConfirmAddonId)
            {
                var yes = (AddonSelectYesno*)dialog.Address;
                if (!yes->IsReady || yes->YesButton == null || yes->YesButton->OwnerNode == null || !yes->YesButton->IsEnabled) return;
                ObserveHuntJoin(now);
                ResetSearch();
                yes->FireCallbackInt(0);
                travelMessage = "Hunt party join requested.";
                Log.Information("Sonar confirmed the selected Hunt listing.");
                return;
            }
            StopSearch("Another confirmation is open.");
            return;
        }
        if (showingDetail && (step < SearchStep.Opening || listing.ListingId != selectedListing))
        {
            StopSearch("Another listing is open.");
            return;
        }
        switch (step)
        {
            case SearchStep.Open:
                step = SearchStep.Refresh;
                if (!agent->IsAgentActive()) agent->Show();
                Log.Information("Sonar requested Party Finder after hunt teleport.");
                travelMessage = "Searching Party Finder for The Hunt...";
                goto case SearchStep.Refresh;
            case SearchStep.Refresh:
                if (!agent->IsAgentActive()) return;
                step = SearchStep.Listings;
                goto case SearchStep.Listings;
            case SearchStep.Listings:
                if (!agent->IsAgentActive()) { StopSearch("Party Finder closed."); return; }
                if (agent->SearchAreaTab == 2) { StopSearch("Party Finder is set to private groups."); return; }
                selectedListing = NextListing(agent);
                if (now >= retryAt && (agent->CategoryTab != HuntTab || selectedListing == 0))
                {
                    var requested = agent->CategoryTab == HuntTab ? agent->RequestListingsUpdate() : agent->RequestCategoryListings(HuntTab);
                    // Rate-limit only repeated requests. Always process available rows immediately.
                    retryAt = now + (requested ? 5000 : 1000);
                    Log.Information($"Hunt Party Finder refresh: accepted={requested}, displayed={agent->NumberOfListingsDisplayed}.");
                    if (selectedListing == 0) selectedListing = NextListing(agent);
                }
                if (selectedListing == 0) return;
                step = SearchStep.Opening;
                stepUntil = now + 5000;
                retryAt = 0;
                goto case SearchStep.Opening;
            case SearchStep.Opening:
                if (!showingDetail && !agent->IsAgentActive()) { StopSearch("Party Finder closed."); return; }
                if (!showingDetail && now < retryAt) return;
                if (!showingDetail && !agent->OpenListing(selectedListing))
                {
                    if (now >= stepUntil)
                    {
                        skipped.Add(selectedListing);
                        step = SearchStep.Listings;
                        Log.Information("Hunt Party Finder could not open listing; checking next row.");
                    }
                    retryAt = now + 1000;
                    return;
                }
                Log.Information("Hunt Party Finder requested listing details.");
                step = SearchStep.Detail;
                stepUntil = now + 5000;
                break;
            case SearchStep.Detail:
                var view = (AddonLookingForGroupDetail*)detail.Address;
                if (!showingDetail || !view->IsReady)
                {
                    if (now >= stepUntil)
                    {
                        skipped.Add(selectedListing);
                        step = SearchStep.Listings;
                    }
                    return;
                }
                var button = view->JoinPartyButton;
                var world = listing.World != 0 ? listing.World : listing.CurrentWorld;
                if (!matches || world != searchWorld || listing.IsAlliance || listing.NumberOfParties > 1 ||
                    (listing.JoinConditionFlags & (AgentLookingForGroup.JoinCondition.Private | AgentLookingForGroup.JoinCondition.AllianceRaid)) != 0 ||
                    listing.SlotsFilled >= listing.TotalSlots || button == null ||
                    button->OwnerNode == null || !button->IsEnabled || !button->OwnerNode->IsVisible())
                {
                    Log.Information($"Hunt Party Finder skipped row: hunt={matches}, local={world == searchWorld}, full={listing.SlotsFilled >= listing.TotalSlots}.");
                    skipped.Add(selectedListing);
                    step = SearchStep.Closing;
                    view->Close(false);
                    return;
                }
                // Use the Join button's own registered click parameter, never a guessed callback.
                for (var e = button->OwnerNode->AtkResNode.AtkEventManager.Event; e != null; e = e->NextEvent)
                {
                    if (e->State.EventType != AtkEventType.ButtonClick || e->Listener != (AtkEventListener*)view) continue;
                    var click = *e;
                    AtkEventData data = default;
                    step = SearchStep.Confirm;
                    stepUntil = now + 5000;
                    Log.Information("Hunt Party Finder activated Join.");
                    view->ReceiveEvent(AtkEventType.ButtonClick, (int)click.Param, &click, &data);
                    return;
                }
                StopSearch("Join button unavailable. Join manually.");
                break;
            case SearchStep.Closing:
                if (showingDetail) return;
                step = SearchStep.Listings;
                goto case SearchStep.Listings;
            case SearchStep.Confirm:
                if (now >= stepUntil) StopSearch("No Hunt join confirmation received.");
                break;
        }
    }
}
