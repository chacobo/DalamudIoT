using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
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
    private string? lastRelay;
    private long lastTime;

    public Plugin()
    {
        var file = Path.Combine(Api.GetPluginConfigDirectory(), "webhook.txt");
        if (File.Exists(file) && Uri.TryCreate(File.ReadAllText(file).Trim(), UriKind.Absolute, out var url)
            && url.Scheme is "http" or "https" && url.AbsolutePath.StartsWith("/api/webhook/", StringComparison.Ordinal)
            && url.Segments.Length == 4 && url.UserInfo == "" && url.Query == "" && url.Fragment == "")
            endpoint = url;
        else
            Log.Warning("Set a webhook URL in {File} and reload DalamudIoT.", file);

        Client.CfPop += OnDuty;
        Chat.ChatMessage += OnChat;
        Commands.AddHandler("/pagertest", new CommandInfo((_, _) => Send("test"))
            { HelpMessage = "Send a test alert. See Dalamud log for delivery status." });
    }

    private void OnDuty(ContentFinderCondition duty) => Send("duty_ready");

    private void OnChat(IHandleableChatMessage chat)
    {
        if (chat.Sender.TextValue != "Sonar" || !chat.Message.Payloads.Any(p => p is MapLinkPayload))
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

    private void Send(string kind)
    {
        if (endpoint is null)
        {
            if (kind == "test") Log.Warning("DalamudIoT webhook is not configured.");
            return;
        }
        _ = PostAsync(endpoint, kind);
    }

    private async Task PostAsync(Uri url, string kind)
    {
        try
        {
            using var response = await http.PostAsJsonAsync(url, new { version = 1, type = kind }).ConfigureAwait(false);
            Log.Information("Pager {Kind}: HTTP {Status}", kind, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            // Exception messages can contain the secret URL.
            Log.Warning("Pager {Kind}: delivery failed ({Error})", kind, ex.GetType().Name);
        }
    }

    public void Dispose()
    {
        Client.CfPop -= OnDuty;
        Chat.ChatMessage -= OnChat;
        Commands.RemoveHandler("/pagertest");
        http.Dispose();
    }
}
