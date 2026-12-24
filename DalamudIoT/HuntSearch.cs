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
    private enum SearchStep { Open, Refresh, Listings, Detail, Confirm }
    private SearchStep step;
    private bool joinOnArrival;
    private Hunt? searchTarget;
    private long searchUntil, nextSearch, stepUntil;
    private uint searchWorld;
    private ulong selectedListing;
    private readonly Queue<ulong> candidates = new();
    private readonly HashSet<ulong> seen = new();

    private void ResetSearch()
    {
        joinOnArrival = false;
        searchTarget = null;
        step = SearchStep.Open;
        candidates.Clear();
        seen.Clear();
    }

    private void OnListing(IPartyFinderListing listing, IPartyFinderListingEventArgs args)
    {
        if (step != SearchStep.Listings || !args.Visible || listing.Category != DutyCategory.TheHunt ||
            listing.CurrentWorld.RowId != searchWorld || listing.Id == 0 || listing.Parties > 1 ||
            (listing.SearchArea & (SearchAreaFlags.Private | SearchAreaFlags.AllianceRaid)) != 0 ||
            listing.SlotsFilled >= listing.SlotsAvailable || !seen.Add(listing.Id)) return;
        candidates.Enqueue(listing.Id);
    }

    private unsafe void UpdateSearch(long now)
    {
        if (!saved.AutoJoinHunt || searchTarget is not { } target || target.Dead || !hunts.Contains(target) ||
            now >= searchUntil || InParty || (Player.IsLoaded && !OnWorld(target)))
        {
            if (now >= searchUntil) travelMessage = "Party Finder search timed out.";
            ResetSearch();
            return;
        }
        if (now < nextSearch || !Ready) return;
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
            ResetSearch();
            return;
        }
        if (showingDetail && (step < SearchStep.Detail || !matches)) { ResetSearch(); return; }
        switch (step)
        {
            case SearchStep.Open:
                agent->Show();
                step = SearchStep.Refresh;
                nextSearch = now + 1000;
                travelMessage = "Searching Party Finder for The Hunt...";
                break;
            case SearchStep.Refresh:
                if (!agent->IsAgentActive()) { ResetSearch(); return; }
                searchWorld = Player.CurrentWorld.RowId;
                if (searchWorld == 0) return;
                // RequestCategoryListings takes the bit index, not the category mask.
                const byte huntTab = 11; // TheHunt = 1 << 11
                step = SearchStep.Listings;
                if (!(agent->CategoryTab == huntTab ? agent->RequestListingsUpdate() : agent->RequestCategoryListings(huntTab)))
                    step = SearchStep.Refresh;
                nextSearch = now + 1000;
                break;
            case SearchStep.Listings:
                if (!agent->IsAgentActive()) { ResetSearch(); return; }
                if (!candidates.TryDequeue(out selectedListing)) return;
                if (!agent->OpenListing(selectedListing)) { nextSearch = now + 500; return; }
                step = SearchStep.Detail;
                nextSearch = now + 400;
                stepUntil = now + 5000;
                break;
            case SearchStep.Detail:
                if (!showingDetail)
                {
                    if (now >= stepUntil) step = SearchStep.Listings;
                    return;
                }
                var view = (AddonLookingForGroupDetail*)detail.Address;
                if (!view->IsReady) return;
                var button = view->JoinPartyButton;
                if (listing.CurrentWorld != searchWorld || listing.IsAlliance || listing.SlotsFilled >= listing.TotalSlots || button == null ||
                    button->OwnerNode == null || !button->IsEnabled || !button->OwnerNode->IsVisible())
                {
                    view->Close(false);
                    step = SearchStep.Listings;
                    nextSearch = now + 500;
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
                    view->ReceiveEvent(AtkEventType.ButtonClick, (int)click.Param, &click, &data);
                    return;
                }
                travelMessage = "Join button unavailable. Join manually.";
                ResetSearch();
                break;
            case SearchStep.Confirm:
                if (now >= stepUntil) ResetSearch();
                break;
        }
    }
}
