using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace DalamudIoT;

public sealed partial class Plugin
{
    private bool huntPartyOpen;
    private ulong expectedLeader;
    private long joinDeadline;

    private void ResetHuntParty()
    {
        huntPartyOpen = false;
        expectedLeader = 0;
        joinDeadline = 0;
    }

    // LastViewedListing persists after browsing. Only arm it while the game's
    // own Party Finder join confirmation is visible and the player is solo.
    private unsafe void ObserveHuntJoin(long now)
    {
        if (!saved.ShowHuntParty || huntPartyOpen || !Client.IsLoggedIn) return;
        var agent = AgentLookingForGroup.Instance();
        if (agent == null || agent->JoinConfirmAddonId == 0) return;
        var dialog = GameGui.GetAddonByName("SelectYesno", 1);
        if (dialog.IsNull || !dialog.IsVisible || dialog.Id != agent->JoinConfirmAddonId || InParty) return;
        ref var listing = ref agent->LastViewedListing;
        if (listing.Category != AgentLookingForGroup.DutyCategory.TheHunt || listing.ListingId == 0)
        {
            expectedLeader = 0;
            return;
        }
        var leader = listing.LeaderContentId != 0 ? listing.LeaderContentId : agent->ListingContentId;
        if (expectedLeader == 0 && leader != 0) Log.Information("Hunt Party Finder join dialog observed.");
        expectedLeader = leader;
        joinDeadline = now + 15_000;
    }

    private unsafe void UpdateHuntParty(long now)
    {
        if (huntPartyOpen)
        {
            if (!InParty) ResetHuntParty();
            return;
        }
        if (expectedLeader == 0) return;
        if (now >= joinDeadline)
        {
            ResetHuntParty();
            return;
        }
        if (!InParty) return;
        if (InfoProxyCrossRealm.IsCrossRealmParty())
        {
            var member = InfoProxyCrossRealm.GetMemberByContentId(expectedLeader);
            if (member == null || !member->IsPartyLeader) return;
        }
        else
        {
            if (Party.PartyLeaderIndex >= Party.Length) return;
            var leader = Party[(int)Party.PartyLeaderIndex]?.ContentId;
            if (leader is null or 0) return;
            if (leader != expectedLeader) { ResetHuntParty(); return; }
        }
        expectedLeader = 0;
        huntPartyOpen = true;
        RevealAlert();
        Log.Information("Joined Hunt Party Finder group; showing Sonar controls.");
    }
}
