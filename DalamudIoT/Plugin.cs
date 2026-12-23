using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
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
    private bool visible;
    private volatile string status = "";
    private long nextCheck, renewAt;
    private int popPending;
    private long popFallbackUntil;
    private Uri? dutyLight;
    private readonly List<Hunt> hunts = new();
    private long homeUntil, nextHealthCheck;
    private long timedUntil, sonarRenewAt;
    private Uri? sonarLight;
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
        draft = saved.Copy();
        Api.UiBuilder.Draw += Draw;
        Api.UiBuilder.OpenConfigUi += Open;
        Api.UiBuilder.OpenMainUi += Open;
        Commands.AddHandler("/pager", new CommandInfo((_, _) => visible = !visible)
            { HelpMessage = "Toggle DalamudIoT settings." });

        Framework.Update += OnUpdate;
        Client.CfPop += OnDuty;
        Chat.ChatMessage += OnChat;
        Commands.AddHandler("/pagertest", new CommandInfo((_, _) => Send("test"))
            { HelpMessage = "Send a test alert. See Dalamud log for delivery status." });
    }

    private void Open() => visible = true;

    private void Draw()
    {
        var now = Environment.TickCount64;
        if (sonarLight is not null || hunts.Count > 0 || now < homeUntil || waitingForParty)
        {
            var open = true;
            var show = ImGui.Begin("Sonar alert###DalamudIoTSonar", ref open,
                ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoFocusOnAppearing);
            try
            {
                if (show)
                {
                    ImGui.TextUnformatted($"Active hunt reports: {hunts.Count}");
                    if (hunts.Count > 0 || now < homeUntil || waitingForParty)
                        DrawTravel(now);
                    if (ImGui.Button(sonarLight is null ? "Dismiss" : "Turn off Sonar light")) open = false;
                }
            }
            finally { ImGui.End(); }
            if (!open) ClearSonar();
        }
        if (!visible) return;
        var expanded = ImGui.Begin("DalamudIoT", ref visible, ImGuiWindowFlags.AlwaysAutoResize);
        try
        {
            if (!expanded) return;
            ImGui.Checkbox("Direct ESPHome connection", ref draft.Direct);
            if (draft.Direct)
            {
                ImGui.InputText("Device IPv4", ref draft.Address, 15);
                if (ImGui.Button("Use 4x4 corners")) draft.UseCorners();
                ImGui.InputText("Duty light", ref draft.LightName, 100);
                ImGui.InputText("Sonar light", ref draft.SonarLightName, 100);
                ImGui.TextUnformatted("Leave Sonar light blank to share the duty light.");
                ImGui.TextUnformatted("Trusted LAN only: HTTP, port 80");
                ImGui.SliderInt("Brightness (%)", ref draft.Brightness, 1, 100);
                ImGui.TextUnformatted("Hunts stay lit until reported dead or dismissed.");
                ImGui.TextUnformatted("Duty stays lit until accepted, withdrawn or expired.");
                ImGui.ColorEdit3("Duty color", ref draft.DutyColor);
                ImGui.ColorEdit3("Sonar color", ref draft.SonarColor);
            }
            else ImGui.TextUnformatted("GamePager mode: run GamePager on this PC.");
            ImGui.SliderInt("FATE seconds (also direct tests)", ref draft.Seconds, 1, 60);
            ImGui.Checkbox("Duty Finder alerts", ref draft.Duty);
            ImGui.Checkbox("Sonar alerts", ref draft.Sonar);
            ImGui.Checkbox("Teleport to closest aetheryte after hunt travel (costs gil)", ref draft.TeleportAfterTravel);
            if (ImGui.Button("Save"))
            {
                if (draft.Direct && (draft.Flash(false) is null || draft.Flash(true) is null))
                    status = "Check private IPv4 address and light name.";
                else
                {
                    if (!draft.Sonar) ClearSonar();
                    saved = draft.Copy();
                    Api.SavePluginConfig(saved);
                    status = "Saved.";
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Test duty")) Send("test", draft);
            ImGui.SameLine();
            if (ImGui.Button("Test Sonar")) Send("test", draft, true);
            ImGui.TextUnformatted(status);
        }
        finally { ImGui.End(); }
    }

    private void DrawTravel(long now)
    {
        if (waitingForParty)
        {
            ImGui.TextUnformatted("Waiting for party to clear before /li...");
            return;
        }
        if (hunts.Count > 0 && now >= nextHealthCheck)
        {
            nextHealthCheck = now + 500;
            Commands.Commands.TryGetValue("/sonar", out var sonar);
            Hunt.ReadHealth(hunts, sonar?.Handler.Target);
        }
        var target = Hunt.Destination(hunts);
        if (pendingHunt is not null)
        {
            ImGui.TextUnformatted($"Waiting to teleport: {pendingHunt.Name} <{pendingHunt.World}>");
            if (ImGui.Button("Cancel follow-up teleport")) pendingHunt = null;
        }
        else if (target is not null)
        {
            ImGui.TextUnformatted($"{target.Name} {target.Instance} <{target.World}> ({target.Status})");
            // A changed destination between mouse-down and release cancels the click.
            if (ImGui.Button($"Travel##{target.Name}|{target.Instance}|{target.World}"))
                StartTravel(target, now);
        }
        else if (now < homeUntil && sonarLight is null)
            ImGui.TextUnformatted($"Closing in {(homeUntil - now + 999) / 1000}s");
        if (ImGui.Button("Travel home")) StartHome(now);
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
        var popped = Interlocked.Exchange(ref popPending, 0) != 0;
        if (!popped && now < nextCheck) return;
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
            popFallbackUntil = now + 5000;
        if (popped)
            Log.Information($"Duty pop: enabled={saved.Duty}, loggedIn={Client.IsLoggedIn}, queue={state}, confirmed={ready}");
        ready |= now < popFallbackUntil;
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
        if (dutyLight is null || now < renewAt) return;
        renewAt = now + 4000;
        QueuePost(dutyLight, "duty_ready");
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
        if (!message.Payloads.Any(p => p is MapLinkPayload)) return;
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
                var index = hunts.FindIndex(h => h.Name == name && h.World == world && h.Instance == instance);
                if (dead && index >= 0)
                {
                    hunts.RemoveAt(index);
                    if (hunts.Count == 0) homeUntil = now + 10_000;
                }
                else if (!dead && index < 0)
                {
                    hunts.Add(new Hunt(name, world, instance));
                    homeUntil = nextHealthCheck = 0;
                }
            }
            else if (!dead)
                timedUntil = now + Math.Clamp(saved.Seconds, 1, 60) * 1000L;
        }
    }

    private static bool SameLight(Uri? a, Uri? b) =>
        a is not null && b is not null && a.GetLeftPart(UriPartial.Path) == b.GetLeftPart(UriPartial.Path);

    private void ClearSonar()
    {
        hunts.Clear();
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
        if (!saved.Sonar || !Client.IsLoggedIn)
        {
            ClearSonar();
            return;
        }
        UpdateTravel(now);
        if (hunts.Count == 0 && now >= timedUntil)
        {
            StopSonar();
            if (now >= homeUntil && !waitingForParty) ResetTravel();
            return;
        }
        var target = saved.Flash(true, 8);
        if (SameLight(target, dutyLight)) target = null;
        if (target != sonarLight) StopSonar();
        sonarLight = target;
        if (target is null || now < sonarRenewAt) return;
        sonarRenewAt = now + 4000;
        QueuePost(target, "sonar_relay");
    }

    private void Send(string kind, Settings? preview = null, bool sonar = false)
    {
        var config = preview ?? saved;
        var url = config.Flash(sonar);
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
        QueuePost(config.Direct ? url : new Uri(url, "test"), kind);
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
        Chat.ChatMessage -= OnChat;
        Api.UiBuilder.Draw -= Draw;
        Api.UiBuilder.OpenConfigUi -= Open;
        Api.UiBuilder.OpenMainUi -= Open;
        Commands.RemoveHandler("/pager");
        Commands.RemoveHandler("/pagertest");
        StopDuty();
        ClearSonar();
        _ = delivery.ContinueWith(_ => http.Dispose(), TaskScheduler.Default);
    }
}
