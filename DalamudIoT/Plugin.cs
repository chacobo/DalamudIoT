using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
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

public sealed class Plugin : IDalamudPlugin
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
    private readonly Uri? endpoint;
    private Settings saved;
    private Settings draft;
    private bool visible;
    private volatile string status = "";
    private string? lastRelay;
    private long lastTime;
    private long nextCheck, renewAt;
    private int popPending;
    private long popFallbackUntil;
    private Uri? dutyLight;
    private readonly HashSet<string> hunts = new();
    private long timedUntil, sonarRenewAt;
    private Uri? sonarLight;
    private Task delivery = Task.CompletedTask;

    public Plugin()
    {
        var file = Path.Combine(Api.GetPluginConfigDirectory(), "webhook.txt");
        if (File.Exists(file) && Uri.TryCreate(File.ReadAllText(file).Trim(), UriKind.Absolute, out var url)
            && url.Scheme is "http" or "https" && url.AbsolutePath.StartsWith("/api/webhook/", StringComparison.Ordinal)
            && url.Segments.Length == 4 && url.UserInfo == "" && url.Query == "" && url.Fragment == "")
            endpoint = url;
        if (Api.GetPluginConfig() is Settings existing)
            saved = existing;
        else
        {
            saved = new Settings { Direct = endpoint is null };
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
        if (sonarLight is not null)
        {
            var open = true;
            var show = ImGui.Begin("Sonar alert###DalamudIoTSonar", ref open,
                ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoFocusOnAppearing);
            try
            {
                if (show)
                {
                    ImGui.TextUnformatted($"Active hunt reports: {hunts.Count}");
                    if (ImGui.Button("Turn off Sonar light")) open = false;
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
                ImGui.SliderInt("FATE/test seconds", ref draft.Seconds, 1, 60);
                ImGui.TextUnformatted("Hunts stay lit until reported dead or dismissed.");
                ImGui.TextUnformatted("Duty stays lit until accepted, withdrawn or expired.");
                ImGui.ColorEdit3("Duty color", ref draft.DutyColor);
                ImGui.ColorEdit3("Sonar color", ref draft.SonarColor);
            }
            else ImGui.TextUnformatted(endpoint is null ? "Set webhook.txt and reload the plugin." : "Using webhook.txt");
            ImGui.Checkbox("Duty Finder alerts", ref draft.Duty);
            ImGui.Checkbox("Sonar alerts", ref draft.Sonar);
            if (ImGui.Button("Save"))
            {
                if (draft.Direct && (draft.Flash(false) is null || draft.Flash(true) is null))
                    status = "Check private IPv4 address and light name.";
                else
                {
                    if (!draft.Direct || !draft.Sonar) ClearSonar();
                    saved = draft.Copy();
                    Api.SavePluginConfig(saved);
                    status = "Saved.";
                }
            }
            ImGui.SameLine();
            if (ImGui.Button(draft.Direct ? "Test duty" : "Test webhook")) Send("test", draft);
            if (draft.Direct)
            {
                ImGui.SameLine();
                if (ImGui.Button("Test Sonar")) Send("test", draft, true);
            }
            ImGui.TextUnformatted(status);
        }
        finally { ImGui.End(); }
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
        if (popped && saved.Duty && !saved.Direct) Send("duty_ready");
        var enabled = saved.Direct && saved.Duty && Client.IsLoggedIn;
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
        if (popped && saved.Direct)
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
        QueuePost(dutyLight, "duty_ready", true);
    }

    private Settings? activeSettings;

    private void StopDuty()
    {
        if (dutyLight is not null)
            QueuePost(new Uri(dutyLight, "turn_off?transition=0"), "duty_end", true);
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
        if (saved.Direct)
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
                var key = $"{name}|{world}|{instance}";
                if (dead) hunts.Remove(key);
                else hunts.Add(key);
            }
            else if (!dead)
                timedUntil = now + Math.Clamp(saved.Seconds, 1, 60) * 1000L;
            return;
        }
        if (dead || (text == lastRelay && now - lastTime < 10000)) return;
        lastRelay = text;
        lastTime = now;
        Send("sonar_relay");
    }

    private static bool SameLight(Uri? a, Uri? b) =>
        a is not null && b is not null && a.GetLeftPart(UriPartial.Path) == b.GetLeftPart(UriPartial.Path);

    private void ClearSonar()
    {
        hunts.Clear();
        timedUntil = 0;
        StopSonar();
    }

    private void StopSonar()
    {
        if (sonarLight is not null)
            QueuePost(new Uri(sonarLight, "turn_off?transition=0"), "sonar_end", true);
        sonarLight = null;
        sonarRenewAt = 0;
    }

    private void UpdateSonar(long now)
    {
        if (!saved.Direct || !saved.Sonar || !Client.IsLoggedIn || (hunts.Count == 0 && now >= timedUntil))
        {
            ClearSonar();
            return;
        }
        var target = saved.Flash(true, 8);
        if (SameLight(target, dutyLight)) target = null;
        if (target != sonarLight) StopSonar();
        sonarLight = target;
        if (target is null || now < sonarRenewAt) return;
        sonarRenewAt = now + 4000;
        QueuePost(target, "sonar_relay", true);
    }

    private void Send(string kind, Settings? preview = null, bool sonar = false)
    {
        var config = preview ?? saved;
        var url = config.Direct ? config.Flash(sonar || kind == "sonar_relay") : endpoint;
        if (config.Direct && (SameLight(url, dutyLight) || SameLight(url, sonarLight)))
        {
            status = "This light is active. Test after the alert ends.";
            return;
        }
        if (url is null)
        {
            status = config.Direct ? "Check private IPv4 address and light name." : "Configure webhook.txt and reload.";
            if (kind == "test") { Log.Warning(status); Open(); }
            return;
        }
        status = "Sending...";
        QueuePost(url, kind, config.Direct);
    }

    // Preserve command order even when a response arrives after the ready check ends.
    private void QueuePost(Uri url, string kind, bool direct)
    {
        delivery = DeliverAfter(delivery, url, kind, direct);
    }

    private async Task DeliverAfter(Task previous, Uri url, string kind, bool direct)
    {
        await previous.ConfigureAwait(false);
        await PostAsync(url, kind, direct).ConfigureAwait(false);
    }

    private async Task PostAsync(Uri url, string kind, bool direct)
    {
        try
        {
            using var response = direct
                ? await http.PostAsync(url, null).ConfigureAwait(false)
                : await http.PostAsJsonAsync(url, new { version = 1, type = kind }).ConfigureAwait(false);
            status = $"{kind}: HTTP {(int)response.StatusCode}";
            Log.Information("Pager {Kind}: HTTP {Status}", kind, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException)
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
