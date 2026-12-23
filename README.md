# DalamudIoT

Light up an ESPHome RGB device when your FFXIV duty is ready or Sonar posts a hunt relay. This experimental Dalamud plugin connects directly over your local network. No Home Assistant or cloud service is required.

| Alert | Default color | 8×8 matrix preset | Duration |
| --- | --- | --- | --- |
| Duty Finder | Green | Top-left 4×4 | While your response is pending |
| Sonar hunts | Blue | Top-right 4×4 | Until the last death report or manual dismissal |
| Sonar FATEs | Blue | Top-right 4×4 | 5 seconds by default |

Both corners can light up at once. The bottom two stay free. You can also use a single RGB light.

## Install

1. Open `/xlsettings` → **Experimental** → **Custom Plugin Repositories**.
2. Add this URL, enable the repository, and save:

   ```text
   https://raw.githubusercontent.com/chacobo/DalamudIoT/main/repo.json
   ```

3. Open `/xlplugins`, search for **DalamudIoT**, and select **Install**.

## Connect and test

If your device doesn't have the ESPHome web server enabled, [configure it first](#esphome-setup).

1. Run `/pager` and enable **Direct ESPHome connection**.
2. Enter the device’s private IPv4 address without `http://` or a port.
3. Choose your light setup:
   - **Split matrix:** Click **Use 4x4 corners**. The firmware must already expose `Matrix Top Left` and `Matrix Top Right`. The preset fills in the names; it doesn't split the hardware.
   - **Single light:** Enter its exact name under **Duty light** and leave **Sonar light** blank.
   - **Two other lights:** Enter each light’s exact name.
4. Click **Test duty** and **Test Sonar** to preview your settings. Both tests default to five seconds at 10% brightness.
5. Enable the alerts you want and click **Save**. Run `/pagertest` to check the saved duty color. Run `/pager` again to close settings.

Upgrading from a single light? Your saved names stay in place until you select the corner preset and save.

## ESPHome setup

> [!WARNING]
> This setup exposes unauthenticated HTTP controls for all non-internal entities. Use a trusted, isolated network. Never forward port 80 to the internet.

Set `restore_mode: ALWAYS_OFF` on each RGB light. Add this top-level block to the device YAML and flash the firmware:

```yaml
web_server:
  port: 80
  local: true
  log: false
  ota: false
```

Reserve the device’s IP address in DHCP or use a static address. ESPHome’s native API alone cannot receive the plugin’s HTTP commands.

## How alerts work

- **Duty Finder:** The light stays on while the queue reports `Ready` or the unanswered prompt is visible. **Wait** keeps the light on if the queue remains `Ready`. Accepting, withdrawing, or letting the prompt expire normally ends the alert.
- **Fallback:** If Dalamud reports a pop but neither the queue nor the dialog confirms it, the light flashes for five seconds. If the PC disconnects during a sustained alert, the device restores its previous state within eight seconds.
- **Sonar hunts:** Enable hunt chat reports and **Show death reports** in Sonar. DalamudIoT matches reports by rank, name, world, and instance. The light stays on until all tracked hunts have a matching death report. If a report is missed, click **Turn off Sonar light** or close the alert window to clear all current reports. The next report can light it again. Logging out also clears the list.
- **Lifestream (optional):** Click **Travel** to send `/li WorldName` for the displayed hunt. The oldest active chat report takes priority. If its HP is below 100%, the popup selects the next live report when available. HP comes from an optional read-only lookup of Sonar internals and can lag or break after updates. **HP unknown** keeps a report eligible in arrival order. No command runs automatically.
- **Travel home** immediately disbands the party without confirmation if you lead it, or leaves it if you're a member. Once solo, it sends `/li`. If the party does not clear within 10 seconds, home travel stops. Leave alliances manually. After the last matching death report, the popup remains available for 10 seconds without extending the light. Dismissal and logout clear pending actions; they cannot undo an already submitted command.
- **Teleport to closest aetheryte after hunt travel** (optional, off by default): enable in `/pager` and save. After **Travel**, the plugin waits up to five minutes for the selected world, then requests Sonar's closest aetheryte for the original live mark. Already there? It skips `/li WorldName`. This can spend gil and requires attunement. Sonar internals can change. Cancel the follow-up in the popup if you cancel Lifestream travel. This does not select a zone instance.
- **Sonar FATEs and other map links:** These use the **FATE/test seconds** setting. The same popup can dismiss them early.
- **Shared light:** Duty takes priority. Sonar resumes afterward if a report is still active. Tests are blocked on a light with an active alert.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Test fails or returns HTTP 404 | Open `http://<device-ip>/` from the game PC. Check the light names, including spaces and capitalization. Older ESPHome versions may use object IDs instead. |
| `/pagertest` works but a duty pop is missed | Confirm **Duty Finder alerts** is enabled and saved. Look for `Duty pop:` in the Dalamud log to check event detection and `Pager duty_ready` for the HTTP response. |
| Sonar doesn't trigger or stays on | Check **Sonar alerts**, Sonar’s hunt and death chat settings, and any chat suppression during duties. The plugin only tracks reports it sees in chat. |

## Optional: GamePager mode (0.6.0)

Run GamePager under the same Windows account, configure its device and/or webhook, then disable **Direct ESPHome connection** in `/pager`, save and run `/pagertest`. The plugin sends alert state and a heartbeat to localhost using `%APPDATA%\GamePager\bridge.key`. No player names or chat text are sent.

**Migration:** 0.6.0 replaces legacy webhook mode with GamePager. Copy the existing URL into GamePager before upgrading. The plugin no longer reads `webhook.txt`; remove that file after verifying delivery. Direct ESPHome settings remain available.

## Build from source

Install .NET 10 and the Dalamud API 15 development files. Set `DALAMUD_HOME` to the directory containing `Dalamud.dll`, then run:

```sh
dotnet build DalamudIoT -c Release
```
