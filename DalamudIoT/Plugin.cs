using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Chat;
using Dalamud.Game.Command;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace DalamudIoT;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface Api { get; private set; } = null!;
    [PluginService] internal static IClientState Client { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(3) };
    private readonly Uri? endpoint;
    private Settings saved;
    private Settings draft;
    private bool visible;
    private volatile string status = "";
    private string? lastRelay;
    private long lastTime;

    public Plugin()
    {
        var file = Path.Combine(Api.GetPluginConfigDirectory(), "webhook.txt");
        if (File.Exists(file) && Uri.TryCreate(File.ReadAllText(file).Trim(), UriKind.Absolute, out var url)
            && url.Scheme is "http" or "https" && url.AbsolutePath.StartsWith("/api/webhook/", StringComparison.Ordinal)
            && url.Segments.Length == 4 && url.UserInfo == "" && url.Query == "" && url.Fragment == "")
            endpoint = url;
        saved = Api.GetPluginConfig() as Settings ?? new Settings { Direct = endpoint is null };
        draft = saved.Copy();
        Api.UiBuilder.Draw += Draw;
        Api.UiBuilder.OpenConfigUi += Open;
        Api.UiBuilder.OpenMainUi += Open;
        Commands.AddHandler("/pager", new CommandInfo((_, _) => Open())
            { HelpMessage = "Configure DalamudIoT alerts." });

        Client.CfPop += OnDuty;
        Chat.ChatMessage += OnChat;
        Commands.AddHandler("/pagertest", new CommandInfo((_, _) => Send("test"))
            { HelpMessage = "Send a test alert. See Dalamud log for delivery status." });
    }

    private void Open() => visible = true;

    private void Draw()
    {
        if (!visible) return;
        var expanded = ImGui.Begin("DalamudIoT", ref visible, ImGuiWindowFlags.AlwaysAutoResize);
        try
        {
            if (!expanded) return;
            ImGui.Checkbox("Direct ESPHome connection", ref draft.Direct);
            if (draft.Direct)
            {
                ImGui.InputText("Device IPv4", ref draft.Address, 15);
                ImGui.InputText("Light name", ref draft.LightName, 100);
                ImGui.TextUnformatted("Trusted LAN only: HTTP, port 80");
                ImGui.SliderInt("Brightness (%)", ref draft.Brightness, 1, 100);
                ImGui.SliderInt("Duration (seconds)", ref draft.Seconds, 1, 60);
                ImGui.ColorEdit3("Duty color", ref draft.DutyColor);
                ImGui.ColorEdit3("Sonar color", ref draft.SonarColor);
            }
            else ImGui.TextUnformatted(endpoint is null ? "Set webhook.txt and reload the plugin." : "Using webhook.txt");
            ImGui.Checkbox("Duty Finder alerts", ref draft.Duty);
            ImGui.Checkbox("Sonar alerts", ref draft.Sonar);
            if (ImGui.Button("Save"))
            {
                if (draft.Direct && draft.Flash(false) is null)
                    status = "Check private IPv4 address and light name.";
                else
                {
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
        if (saved.Duty) Send("duty_ready");
    }

    private void OnChat(IHandleableChatMessage chat)
    {
        if (!saved.Sonar || chat.Sender.TextValue != "Sonar" || !chat.Message.Payloads.Any(p => p is MapLinkPayload))
            return;
        var text = chat.Message.TextValue;
        var now = Environment.TickCount64;
        if (text.EndsWith(" was just killed", StringComparison.Ordinal)
            || (text == lastRelay && now - lastTime < 10000))
            return;
        lastRelay = text;
        lastTime = now;
        Send("sonar_relay");
    }

    private void Send(string kind, Settings? preview = null, bool sonar = false)
    {
        var config = preview ?? saved;
        var url = config.Direct ? config.Flash(sonar || kind == "sonar_relay") : endpoint;
        if (url is null)
        {
            status = config.Direct ? "Check private IPv4 address and light name." : "Configure webhook.txt and reload.";
            if (kind == "test") { Log.Warning(status); Open(); }
            return;
        }
        status = "Sending...";
        _ = PostAsync(url, kind, config.Direct);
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
        Client.CfPop -= OnDuty;
        Chat.ChatMessage -= OnChat;
        Api.UiBuilder.Draw -= Draw;
        Api.UiBuilder.OpenConfigUi -= Open;
        Api.UiBuilder.OpenMainUi -= Open;
        Commands.RemoveHandler("/pager");
        Commands.RemoveHandler("/pagertest");
        http.Dispose();
    }
}
