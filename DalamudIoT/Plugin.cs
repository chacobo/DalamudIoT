using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Chat;
using Dalamud.Game.Command;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Enums;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

namespace DalamudIoT;

public sealed partial class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface Api { get; private set; } = null!;
    [PluginService] internal static IClientState Client { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;

    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly Uri Heartbeat = new("http://127.0.0.1:43172/v1/heartbeat");
    private long nextHeartbeat;
    private Settings saved;
    private Settings draft;
    private bool invalidDevice;
    private bool visible;
    private bool? popupOverride;
    private readonly List<string> registeredCommands = new();
    private volatile string status = "";
    private long nextCheck, renewAt;
    private int popPending;
    private long popFallbackUntil;
    private long dutyDeadline;
    private Hunt? selectedMark, currentMark;
    private int lastHp = -1;
    private const int DutyWindow = 45_000;
    private Uri? dutyLight;
    private readonly List<Hunt> hunts = new();
    private readonly HashSet<(string World, string Instance, uint Zone)> ssCycles = new();
    private long homeUntil, nextHealthCheck;
    private long timedUntil, sonarRenewAt;
    private Uri? sonarLight;
    private bool sonarMuted;
    private const string HuntCache = "DalamudIoT.Sonar.Reload.v1";
    private const long HomeGraceMilliseconds = 30_000;
    private const long HuntReloadLimitMilliseconds = 60_000;
    private Task delivery = Task.CompletedTask;

    public Plugin()
    {
        if (Api.GetPluginConfig() is Settings existing)
            saved = existing;
        else
        {
            saved = new Settings();
            saved.UseCorners();
        }
        if (saved.Version < 2)
        {
            // The original AutoTravel checkbox enabled both legs of the trip.
            saved.AutoLocation = saved.AutoTravel;
            saved.Version = 2;
        }
        draft = saved.Copy();
        ValidateDevice();
        RestoreHunts();
        Api.UiBuilder.Draw += Draw;
        Api.UiBuilder.OpenConfigUi += Open;
        Api.UiBuilder.OpenMainUi += OpenPopup;
        Register("/iot", new CommandInfo((_, _) => popupOverride = !PopupVisible(Environment.TickCount64))
            { HelpMessage = "Show or hide the hunt popup without clearing reports." });
        Register("/iotconfig", new CommandInfo((_, _) => visible = !visible)
            { HelpMessage = "Toggle DalamudIoT settings." });

        Framework.Update += OnUpdate;
        Client.CfPop += OnDuty;
        Client.ZoneInit += OnTravelZoneInit;
        Chat.LogMessage += OnTravelLog;
        Chat.ChatMessage += OnChat;
        Finder.ReceiveListing += OnListing;
        Register("/pagertest", new CommandInfo((_, _) => Send("test"))
            { HelpMessage = "Send a test alert. See Dalamud log for delivery status." });
    }

    private void Register(string command, CommandInfo info)
    {
        if (Commands.AddHandler(command, info)) registeredCommands.Add(command);
        else Log.Warning("Could not register {Command}; it is already in use.", command);
    }

    private void Open() => visible = true;
    private void OpenPopup() => popupOverride = true;
    private bool PopupVisible(long now) => popupOverride ?? (huntPartyOpen || sonarLight is not null ||
        hunts.Count > 0 || now < timedUntil || now < homeUntil || waitingForParty);

    private void RevealAlert()
    {
        if (popupOverride == false) popupOverride = null;
    }

    private void Draw()
    {
        var now = Environment.TickCount64;
        if (PopupVisible(now))
        {
            var open = true;
            var frame = ImGui.GetFrameHeight();
            ImGui.SetNextWindowSize(new Vector2(FullHuntWidth + AutomationWidth + 4 * frame, 23 * frame), ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowSizeConstraints(new Vector2(ActionWidth, 6 * frame), new Vector2(float.MaxValue));
            var show = ImGui.Begin("Sonar alert###DalamudIoTSonar", ref open,
                ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoFocusOnAppearing);
            try
            {
                if (show)
                {
                    DrawColumns(now, false);
                }
            }
            finally { ImGui.End(); }
            if (!open) { popupOverride = null; ResetHuntParty(); ClearSonar(); }
        }
        if (!visible) return;
        var expanded = ImGui.Begin("DalamudIoT", ref visible, ImGuiWindowFlags.AlwaysAutoResize);
        try
        {
            if (expanded) DrawColumns(now, true);
        }
        finally { ImGui.End(); }
    }

    private static float AutomationWidth => ImGui.CalcTextSize("Travel to hunt location").X + 2 * ImGui.GetFrameHeight();
    private static float ActionWidth => ImGui.CalcTextSize("Leave / Travel home").X +
        ImGui.CalcTextSize("Turn off Sonar light").X + 6 * ImGui.GetFrameHeight();
    private static float DestinationWidth => ImGui.CalcTextSize("Travel   Oldest").X + ImGui.GetFrameHeight();
    private static float FullHuntWidth => Math.Max(ActionWidth, ImGui.CalcTextSize("Hunt").X +
        ImGui.CalcTextSize("World / instance").X + DestinationWidth + 6 * ImGui.GetFrameHeight());

    private void DrawColumns(long now, bool config)
    {
        if (!config && ImGui.GetContentRegionAvail().X < FullHuntWidth + AutomationWidth + ImGui.GetFrameHeight())
        {
            DrawTravel(now);
            ImGui.Separator();
            DrawAutomation();
            return;
        }
        var sizing = config ? ImGuiTableFlags.SizingFixedFit : ImGuiTableFlags.SizingStretchProp;
        if (!ImGui.BeginTable("##IoTColumns", 2, sizing | ImGuiTableFlags.BordersInnerV)) return;
        try
        {
            if (config) ImGui.TableSetupColumn("Settings");
            else ImGui.TableSetupColumn("Reports", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Automation", ImGuiTableColumnFlags.WidthFixed, AutomationWidth);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (config) DrawSettings();
            else DrawTravel(now);
            ImGui.TableNextColumn();
            DrawAutomation();
        }
        finally { ImGui.EndTable(); }
    }

    private void DrawSettings()
    {
        var changed = ImGui.Checkbox("Direct ESPHome connection", ref draft.Direct);
        if (draft.Direct)
        {
            changed |= ImGui.InputText("Device IPv4", ref draft.Address, 15);
            if (ImGui.Button("Use 4x4 corners"))
            {
                draft.UseCorners();
                changed = true;
            }
            changed |= ImGui.InputText("Duty light", ref draft.LightName, 100);
            changed |= ImGui.InputText("Sonar light", ref draft.SonarLightName, 100);
            ImGui.TextUnformatted("Leave Sonar light blank to share the duty light.");
            ImGui.TextUnformatted("Trusted LAN only: HTTP, port 80");
            changed |= ImGui.SliderInt("Brightness (%)", ref draft.Brightness, 1, 100);
            ImGui.TextUnformatted("Turn off Sonar light keeps the hunt list open. X clears it.");
            ImGui.TextUnformatted("Duty stays lit until accepted, withdrawn or expired.");
            changed |= ImGui.ColorEdit3("Duty color", ref draft.DutyColor);
            changed |= ImGui.ColorEdit3("Sonar color", ref draft.SonarColor);
        }
        else ImGui.TextUnformatted("GamePager mode: run GamePager on this PC.");
        changed |= ImGui.SliderInt("FATE seconds (also direct tests)", ref draft.Seconds, 1, 60);
        changed |= ImGui.Checkbox("Duty Finder alerts", ref draft.Duty);
        changed |= ImGui.Checkbox("Sonar alerts", ref draft.Sonar);
        changed |= ImGui.Checkbox("Show Sonar popup when joining The Hunt in Party Finder", ref draft.ShowHuntParty);
        if (changed) SaveChanges();
        if (invalidDevice)
            ImGui.TextUnformatted("Check private IPv4 address and light names for direct alerts.");
        if (ImGui.Button("Test duty")) Send("test");
        ImGui.SameLine();
        if (ImGui.Button("Test Sonar")) Send("test", sonar: true);
        ImGui.TextUnformatted(status);
    }

    private void DrawAutomation()
    {
        ImGui.TextUnformatted("Hunt automation");
        ImGui.TextDisabled(draft.Sonar ? "New Sonar hunt" : "Sonar alerts are off");
        ImGui.TextDisabled("Solo start · One live hunt");
        FlowArrow();
        var changed = ImGui.Checkbox("Travel to world", ref draft.AutoTravel);
        ImGui.TextDisabled("Lifestream world visit");
        FlowArrow();
        changed |= ImGui.Checkbox("Travel to hunt location", ref draft.AutoLocation);
        ImGui.TextDisabled("Nearest aetheryte · Gil");
        FlowArrow();
        changed |= ImGui.Checkbox("Set flag and open map", ref draft.AutoMap);
        ImGui.TextDisabled("On teleport request");
        FlowArrow();
        changed |= ImGui.Checkbox("Join hunt group", ref draft.AutoJoinHunt);
        ImGui.TextDisabled("After world travel only");
        FlowArrow();
        changed |= ImGui.Checkbox("PLD + Iron Will", ref draft.AutoPaladin);
        ImGui.TextDisabled("On hunt arrival");
        FlowArrow();
        changed |= ImGui.Checkbox("Flying Mount Roulette", ref draft.AutoMount);
        ImGui.TextDisabled("After stance if enabled");
        if (changed) SaveChanges();
    }

    private static void FlowArrow()
    {
        var size = ImGui.GetFrameHeight();
        var top = ImGui.GetCursorScreenPos() + new Vector2(size * .5f, 0);
        var tip = top + new Vector2(0, size * .55f);
        var draw = ImGui.GetWindowDrawList();
        var color = ImGui.GetColorU32(ImGuiCol.TextDisabled);
        draw.AddLine(top, tip, color, 1.5f);
        draw.AddLine(tip, tip + new Vector2(-.18f, -.18f) * size, color, 1.5f);
        draw.AddLine(tip, tip + new Vector2(.18f, -.18f) * size, color, 1.5f);
        ImGui.Dummy(new Vector2(size, size * .55f));
    }

    private void ValidateDevice() =>
        invalidDevice = saved.Direct && (saved.Flash(false) is null || saved.Flash(true) is null);

    private void SaveChanges()
    {
        var next = draft.Copy();
        try { Api.SavePluginConfig(next); }
        catch (Exception ex)
        {
            draft = saved.Copy();
            status = "Couldn't save settings. Changes reverted.";
            Log.Warning("Settings save failed ({Error})", ex.GetType().Name);
            return;
        }
        if (saved.Sonar && !next.Sonar) ClearSonar();
        if (!next.ShowHuntParty) ResetHuntParty();
        if (!next.AutoJoinHunt) ResetSearch();
        if (arrival != null) arrival.ApplySettings(next);
        saved = next;
        ValidateDevice();
        status = "Saved automatically.";
    }

    private void DrawTravel(long now)
    {
        if (hunts.Count == 0 && now < homeUntil && !waitingForParty)
        {
            if (ImGui.Button("Leave / Travel home")) StartHome(now);
            ImGui.SameLine();
            ImGui.TextUnformatted($"Available for {(homeUntil - now + 999) / 1000}s");
            ImGui.TextWrapped("Travel leaves your party or disbands it if you lead.");
            if (travelMessage.Length > 0) ImGui.TextUnformatted(travelMessage);
            return;
        }
        if (huntPartyOpen) ImGui.TextUnformatted("Party Finder: The Hunt");
        if (searchTarget != null && ImGui.Button("Cancel Party Finder search")) ResetSearch();
        var canGoHome = huntPartyOpen || hunts.Count > 0 || now < homeUntil;
        if (hunts.Count == 0 && !huntPartyOpen && now >= homeUntil && now >= timedUntil && !waitingForParty)
        {
            ImGui.TextUnformatted("No active hunts");
            ImGui.TextDisabled("New Sonar reports will appear here.");
            if (ImGui.Button("Settings")) Open();
            return;
        }
        var oldest = Hunt.Destination(hunts);
        var available = ImGui.GetContentRegionAvail().X;
        var compact = available < FullHuntWidth;
        var nameWidth = ImGui.CalcTextSize("Hunt").X;
        var worldWidth = ImGui.CalcTextSize("World / instance").X;
        foreach (var hunt in hunts)
        {
            nameWidth = Math.Max(nameWidth, ImGui.CalcTextSize(hunt.DisplayName).X);
            worldWidth = Math.Max(worldWidth, ImGui.CalcTextSize($"{hunt.World} {hunt.Instance}").X);
        }
        if (compact) nameWidth = Math.Max(nameWidth, worldWidth);
        var room = available - DestinationWidth - (compact ? 0 : worldWidth) - 2 * ImGui.GetFrameHeight();
        nameWidth = Math.Clamp(nameWidth, 1, Math.Max(1, room));
        if (hunts.Count > 0 && ImGui.BeginTable(compact ? "##CompactHunts" : "##Hunts", compact ? 2 : 3,
            ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV))
        {
            try
            {
                ImGui.TableSetupColumn("Hunt", ImGuiTableColumnFlags.WidthFixed, nameWidth);
                if (!compact) ImGui.TableSetupColumn("World / instance", ImGuiTableColumnFlags.WidthFixed, worldWidth);
                ImGui.TableSetupColumn("Destination", ImGuiTableColumnFlags.WidthFixed, DestinationWidth);
                ImGui.TableHeadersRow();
                foreach (var hunt in hunts)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.PushTextWrapPos(0);
                    ImGui.TextUnformatted(hunt.DisplayName);
                    ImGui.PopTextWrapPos();
                    if (!compact) ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{hunt.World} {hunt.Instance}");
                    ImGui.TableNextColumn();
                    if (hunt.Dead || hunt.World.Length == 0) ImGui.TextUnformatted("Unavailable");
                    else if (waitingForParty || pendingHunt != null)
                        ImGui.TextUnformatted(hunt == pendingHunt ? "Selected" : "-");
                    else if (ImGui.Button($"Travel##{hunt.Name}|{hunt.Instance}|{hunt.World}")) StartTravel(hunt, now);
                    if (hunt == oldest) { ImGui.SameLine(); ImGui.TextUnformatted("Oldest"); }
                }
            }
            finally { ImGui.EndTable(); }
        }
        if (pendingHunt is { } pending)
        {
            ImGui.PushTextWrapPos(0);
            var status = waitingForParty ? "Leaving party for" : observingTeleport ? (castSeen ? "Teleport casting:" : "Teleport requested:") : "Waiting to teleport:";
            ImGui.TextUnformatted($"{status} {pending.DisplayName} <{pending.World}>");
            ImGui.PopTextWrapPos();
            if (ImGui.Button(observingTeleport ? "Stop monitoring teleport" : "Cancel follow-up teleport"))
            {
                travelMessage = observingTeleport ? "Teleport monitoring stopped." : "Teleport canceled.";
                ResetTeleport();
            }
        }
        else if (waitingForParty) ImGui.TextUnformatted("Waiting for party to clear before returning home...");
        else if (arrival != null && ImGui.Button("Cancel arrival actions")) arrival = null;
        else if (hunts.Count == 0 && now < timedUntil) ImGui.TextUnformatted("Sonar map alert");
        if (!waitingForParty && pendingHunt == null && canGoHome)
            ImGui.TextWrapped("Travel leaves your party or disbands it if you lead.");
        if (ImGui.BeginTable("##SonarActions", 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.BordersInnerV))
        {
            try
            {
                ImGui.TableSetupColumn("Home", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Leave / Travel home").X + 24);
                ImGui.TableSetupColumn("Light", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Turn off Sonar light").X + 24);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (pendingHunt == null && !waitingForParty && canGoHome)
                {
                    if (ImGui.Button("Leave / Travel home")) StartHome(now);
                }
                else ImGui.TextUnformatted("Sonar");
                ImGui.TableNextColumn();
                if (sonarMuted || (hunts.Count == 0 && now >= timedUntil)) ImGui.TextUnformatted("Light off");
                else if (ImGui.Button("Turn off Sonar light"))
                {
                    sonarMuted = true;
                    StopSonar();
                    Log.Information($"Sonar light muted; retained {hunts.Count} hunts.");
                }
            }
            finally { ImGui.EndTable(); }
        }
        if (travelMessage.Length > 0) ImGui.TextUnformatted(travelMessage);
    }

    private void OnDuty(ContentFinderCondition duty)
    {
        // CfPop runs on a worker thread. Handle it on the next framework tick.
        Interlocked.Exchange(ref popPending, 1);
    }

    private unsafe void OnUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        ObserveHuntJoin(now);
        var popped = Interlocked.Exchange(ref popPending, 0) != 0;
        if (!popped && now < nextCheck)
        {
            if (worldTrip && Client.IsLoggedIn) UpdateTravel(now);
            if (searchTarget != null && Client.IsLoggedIn) UpdateSearch(now);
            return;
        }
        nextCheck = now + 100;
        if (!saved.Direct && now >= nextHeartbeat && delivery.IsCompleted)
        {
            nextHeartbeat = now + 15000;
            QueuePost(Heartbeat, "heartbeat");
        }
        var enabled = saved.Duty && Client.IsLoggedIn;
        var finder = enabled ? ContentsFinder.Instance() : null;
        var state = finder == null ? ContentsFinderQueueState.None : finder->QueueInfo.QueueState;
        var answered = state is ContentsFinderQueueState.Accepted or ContentsFinderQueueState.InContent;
        var ready = state == ContentsFinderQueueState.Ready;
        if (enabled && !answered && !ready)
        {
            var prompt = GameGui.GetAddonByName("ContentsFinderConfirm", 1);
            ready = !prompt.IsNull && prompt.IsVisible;
        }
        // A pop can precede both UI and queue state, or neither may be observable.
        // Once either confirms the pop, follow its lifetime instead of the timer.
        if (!enabled || answered || ready)
            popFallbackUntil = 0;
        else if (popped)
            popFallbackUntil = now + DutyWindow;
        if (popped)
            Log.Information($"Duty pop: enabled={saved.Duty}, loggedIn={Client.IsLoggedIn}, queue={state}, confirmed={ready}");
        ready |= now < popFallbackUntil;
        if (!ready) dutyDeadline = 0;
        else if (dutyDeadline == 0) dutyDeadline = now + DutyWindow;
        if (!ready || !ReferenceEquals(saved, activeSettings))
        {
            StopDuty();
            if (ready)
            {
                activeSettings = saved;
                dutyLight = saved.Flash(false, 8);
            }
        }
        UpdateSonar(now);
        if (automaticTrip && retryTeleportAt > now) nextCheck = Math.Min(nextCheck, retryTeleportAt);
        if (dutyLight is null || now < renewAt) return;
        renewAt = now + 4000;
        SendLayer(dutyLight, false, (int)Math.Clamp(dutyDeadline - now, 0, DutyWindow));
    }

    private Settings? activeSettings;

    private void StopDuty()
    {
        if (dutyLight is not null)
            QueuePost(new Uri(dutyLight, "turn_off?transition=0"), "duty_end");
        dutyLight = null;
        activeSettings = null;
        renewAt = 0;
    }

    private void OnChat(IHandleableChatMessage chat)
    {
        if (!saved.Sonar || chat.Sender.TextValue != "Sonar")
            return;
        var message = chat.OriginalMessage.ToDalamudString();
        if (message.Payloads.OfType<MapLinkPayload>().FirstOrDefault() is not { } map) return;
        var text = message.TextValue.TrimEnd();
        var now = Environment.TickCount64;
        // Travel plugins can append links after Sonar's death marker.
        var marker = text.IndexOf("> was just killed", StringComparison.Ordinal);
        var dead = marker >= 0 || text.EndsWith(" was just killed", StringComparison.Ordinal);
        if (marker >= 0) text = text[..(marker + 1)];
        {
            // Sonar puts the rank and name before the map link, then instance and
            // <world> after the coordinates. A hunt may move before it dies.
            var name = string.Concat(message.Payloads.TakeWhile(p => p is not MapLinkPayload)
                .OfType<TextPayload>().Select(p => p.Text)).Trim();
            var start = text.LastIndexOf('<');
            var end = text.LastIndexOf('>');
            if (name.StartsWith("Rank ", StringComparison.Ordinal) && start >= 0 && end > start)
            {
                var beforeWorld = text[..start].TrimEnd();
                var token = beforeWorld[(beforeWorld.LastIndexOf(' ') + 1)..];
                var instance = (token.Length == 1 && token[0] is >= (char)SeIconChar.Instance1 and <= (char)SeIconChar.Instance9)
                    || (token.StartsWith('i') && uint.TryParse(token[1..], out _)) ? token : "";
                var world = new string(text[(start + 1)..end].Where(char.IsLetterOrDigit).ToArray());
                if (world.Length == 0) return;
                var main = name.StartsWith("Rank SS:", StringComparison.Ordinal);
                var minion = name.StartsWith("Rank SSMinion:", StringComparison.Ordinal);
                var cycle = (world, instance, map.TerritoryType.RowId);
                // Minion deaths can empty the list well before the boss appears.
                if (main && dead) ssCycles.Remove(cycle);
                var first = !dead && (main || minion) && ssCycles.Add(cycle);
                var index = hunts.FindIndex(h => h.Name == name && h.World == world && h.Instance == instance);
                if (index >= 0 && !dead) hunts[index].Territory = map.TerritoryType.RowId;
                if (dead && index >= 0)
                {
                    if (hunts[index] == pendingHunt || hunts[index] == searchTarget) CancelEndedHunt();
                    if (hunts[index] == selectedMark) selectedMark = null;
                    hunts.RemoveAt(index);
                    Log.Information($"Sonar death matched; remaining={hunts.Count}");
                    if (hunts.Count == 0)
                    {
                        // The completed hunt takes over from the party-only popup.
                        // Neither staying grouped nor leaving early changes this deadline.
                        ResetHuntParty();
                        RevealAlert();
                        homeUntil = now + HomeGraceMilliseconds;
                    }
                }
                else if (!dead && index < 0)
                {
                    var added = new Hunt(name, world, instance, map.TerritoryType.RowId);
                    hunts.Add(added);
                    RevealAlert();
                    sonarMuted = false;
                    homeUntil = nextHealthCheck = 0;
                    // A zero-HP row can remain visible until Sonar sends its death report.
                    // Refresh before deciding, even if the popup hasn't drawn yet.
                    var autoTravel = (saved.AutoTravel || saved.AutoLocation) && Client.IsLoggedIn;
                    if (autoTravel)
                    {
                        Commands.Commands.TryGetValue("/sonar", out var sonar);
                        Hunt.ReadHealth(hunts, sonar?.Handler.Target);
                        nextHealthCheck = now + 500;
                    }
                    var active = hunts.Count(h => !h.Dead);
                    Log.Information($"Sonar new hunt; active={active}, tracked={hunts.Count}");
                    if (autoTravel && active == 1 && !added.Dead && !main && (!minion || first) &&
                        !waitingForParty && pendingHunt == null && searchTarget == null)
                        StartTravel(added, now, soloOnly: true);
                }
            }
            else if (!dead)
            {
                RevealAlert();
                sonarMuted = false;
                timedUntil = now + Math.Clamp(saved.Seconds, 1, 60) * 1000L;
            }
        }
    }

    private static bool SameLight(Uri? a, Uri? b) =>
        a is not null && b is not null && a.GetLeftPart(UriPartial.Path) == b.GetLeftPart(UriPartial.Path);

    // Keep only plain runtime types across a short plugin reload. Never retain
    // the previous plugin assembly, a pending party action or a travel command.
    private void SaveHunts()
    {
        if (!Client.IsLoggedIn || !Player.IsLoaded || Player.ContentId == 0) return;
        AppDomain.CurrentDomain.SetData(HuntCache + ".ss", ssCycles.ToArray());
        AppDomain.CurrentDomain.SetData(HuntCache + ".homeUntil", homeUntil);
        var rows = hunts.Select(h => (h.Name, h.World, h.Instance)).ToArray();
        AppDomain.CurrentDomain.SetData(HuntCache + ".zones", hunts.Select(h => h.Territory).ToArray());
        AppDomain.CurrentDomain.SetData(HuntCache, (Environment.TickCount64, Player.ContentId, sonarMuted, rows));
    }

    private void RestoreHunts()
    {
        var data = AppDomain.CurrentDomain.GetData(HuntCache);
        var zones = AppDomain.CurrentDomain.GetData(HuntCache + ".zones") as uint[];
        AppDomain.CurrentDomain.SetData(HuntCache + ".zones", null);
        var cycles = AppDomain.CurrentDomain.GetData(HuntCache + ".ss");
        var homeDeadline = AppDomain.CurrentDomain.GetData(HuntCache + ".homeUntil");
        AppDomain.CurrentDomain.SetData(HuntCache + ".homeUntil", null);
        AppDomain.CurrentDomain.SetData(HuntCache + ".ss", null);
        AppDomain.CurrentDomain.SetData(HuntCache, null);
        if (data is not ValueTuple<long, ulong, bool, (string Name, string World, string Instance)[]> snapshot ||
            !saved.Sonar || !Client.IsLoggedIn || !Player.IsLoaded || snapshot.Item2 != Player.ContentId ||
            Environment.TickCount64 - snapshot.Item1 > HuntReloadLimitMilliseconds) return;
        if (cycles is (string, string, uint)[] active) ssCycles.UnionWith(active);
        if (homeDeadline is long until && until > Environment.TickCount64) homeUntil = until;
        for (var i = 0; i < snapshot.Item4.Length; i++)
        {
            var row = snapshot.Item4[i];
            if (row.World.Length > 0 && row.World.All(char.IsLetterOrDigit))
                hunts.Add(new Hunt(row.Name, row.World, row.Instance, zones?.ElementAtOrDefault(i) ?? 0));
        }
        sonarMuted = snapshot.Item3;
        Log.Information($"Sonar restored {hunts.Count} reports after plugin reload.");
    }

    private void ClearSonar()
    {
        hunts.Clear();
        selectedMark = currentMark = null;
        sonarMuted = false;
        timedUntil = homeUntil = 0;
        ResetTravel();
        StopSonar();
    }

    private void StopSonar()
    {
        if (sonarLight is not null)
            QueuePost(new Uri(sonarLight, "turn_off?transition=0"), "sonar_end");
        sonarLight = null;
        sonarRenewAt = 0;
    }

    private void UpdateSonar(long now)
    {
        if (!Client.IsLoggedIn)
        {
            ssCycles.Clear();
            ResetHuntParty();
            ClearSonar();
            return;
        }
        if (saved.ShowHuntParty) UpdateHuntParty(now);
        if (hunts.Count > 0 && now >= nextHealthCheck)
        {
            nextHealthCheck = now + 500;
            Commands.Commands.TryGetValue("/sonar", out var sonar);
            Hunt.ReadHealth(hunts, sonar?.Handler.Target);
        }
        currentMark = hunts.Count > 0 && Player.IsLoaded && !ChangingArea
            ? Hunt.Current(hunts, Player.CurrentWorld.Value.Name.ToString(), Client.TerritoryType, Client.Instance, selectedMark)
            : null;
        UpdateTravel(now);
        if (searchTarget != null) UpdateSearch(now);
        if (arrival != null) UpdateArrival(now);
        if (hunts.Count == 0 && now >= timedUntil)
        {
            StopSonar();
            if (!huntPartyOpen && now >= homeUntil && !waitingForParty) ResetTravel();
            return;
        }
        if (sonarMuted) return;
        if (now >= timedUntil && hunts.TrueForAll(h => h.Dead)) { StopSonar(); return; }
        var target = saved.Flash(true, 8);
        if (SameLight(target, dutyLight)) target = null;
        if (target != sonarLight) StopSonar();
        sonarLight = target;
        var hp = currentMark is { Pulled: true, HpBasisPoints: int value } ? value : -1;
        if (target is null || (now < sonarRenewAt && hp == lastHp)) return;
        // Coalesce changing HP while a slow device is still handling a previous update.
        if (now < sonarRenewAt && !delivery.IsCompleted) return;
        lastHp = hp;
        sonarRenewAt = now + 4000;
        SendLayer(target, true, hp);
    }

    private void SendLayer(Uri light, bool sonar, int value)
    {
        if (light.IsLoopback)
        {
            light = new Uri(light, $"?{(sonar ? "hpBasisPoints" : "remainingMs")}={value}");
        }
        else
        {
            var corner = sonar ? "Matrix Top Right" : "Matrix Top Left";
            if (Uri.UnescapeDataString(light.AbsolutePath) == $"/light/{corner}/turn_on")
            {
                var number = sonar ? "Matrix Hunt HP" : "Matrix Duty Remaining";
                QueuePost(new Uri(light, $"/number/{Uri.EscapeDataString(number)}/set?value={value}"), "progress");
            }
            if (sonar && value >= 0) light = saved.Flash(true, 8, pulled: true)!;
        }
        QueuePost(light, sonar ? "sonar_relay" : "duty_ready");
    }

    private void Send(string kind, bool sonar = false)
    {
        var url = saved.Flash(sonar);
        if (SameLight(url, dutyLight) || SameLight(url, sonarLight))
        {
            status = "This light is active. Test after the alert ends.";
            return;
        }
        if (url is null)
        {
            status = "Check private IPv4 address and light name.";
            if (kind == "test") { Log.Warning(status); Open(); }
            return;
        }
        status = "Sending...";
        if (saved.Direct)
        {
            var corner = sonar ? "Matrix Top Right" : "Matrix Top Left";
            if (Uri.UnescapeDataString(url.AbsolutePath) == $"/light/{corner}/turn_on")
            {
                var preview = sonar ? "Matrix Sonar Preview" : "Matrix Duty Preview";
                QueuePost(new Uri(url, $"/number/{Uri.EscapeDataString(preview)}/set?value={Math.Clamp(saved.Seconds, 1, 60) * 1000}"), "preview");
            }
        }
        QueuePost(saved.Direct ? url : new Uri(url, "test"), kind);
    }

    // Preserve command order even when a response arrives after the ready check ends.
    private void QueuePost(Uri url, string kind)
    {
        delivery = DeliverAfter(delivery, url, kind);
    }

    private async Task DeliverAfter(Task previous, Uri url, string kind)
    {
        await previous.ConfigureAwait(false);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (url.IsLoopback)
            {
                var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GamePager", "bridge.key");
                var token = (await File.ReadAllTextAsync(path).ConfigureAwait(false)).Trim();
                request.Headers.Authorization = new("Bearer", token);
            }
            using var response = await http.SendAsync(request).ConfigureAwait(false);
            if (kind == "heartbeat" && response.IsSuccessStatusCode) return;
            status = $"{kind}: HTTP {(int)response.StatusCode}";
            Log.Information("Pager {Kind}: HTTP {Status}", kind, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException
            or IOException or UnauthorizedAccessException or FormatException)
        {
            // Exception messages can contain the secret URL.
            status = $"{kind}: delivery failed.";
            Log.Warning("Pager {Kind}: delivery failed ({Error})", kind, ex.GetType().Name);
        }
    }

    public void Dispose()
    {
        Framework.Update -= OnUpdate;
        Client.CfPop -= OnDuty;
        Client.ZoneInit -= OnTravelZoneInit;
        Chat.LogMessage -= OnTravelLog;
        Chat.ChatMessage -= OnChat;
        Finder.ReceiveListing -= OnListing;
        Api.UiBuilder.Draw -= Draw;
        Api.UiBuilder.OpenConfigUi -= Open;
        Api.UiBuilder.OpenMainUi -= OpenPopup;
        foreach (var command in registeredCommands) Commands.RemoveHandler(command);
        StopDuty();
        SaveHunts();
        ClearSonar();
        _ = delivery.ContinueWith(_ => http.Dispose(), TaskScheduler.Default);
    }
}
