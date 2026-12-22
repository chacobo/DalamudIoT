# DalamudIoT

Light up an ESPHome RGB device when your FFXIV duty is ready or Sonar posts a hunt relay. This experimental Dalamud plugin connects directly over your local network. No Home Assistant or cloud service is required.

| Alert | Default color | 8×8 matrix preset | Duration |
| --- | --- | --- | --- |
| Duty Finder | Green | Top-left 4×4 | While your response is pending |
| Sonar | Blue | Top-right 4×4 | 5 seconds |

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
- **Sonar:** The plugin watches for chat messages from `Sonar` containing a map link. The duration setting applies to Sonar and tests.
- **Shared light:** Duty takes priority. Tests on that light are blocked, and overlapping Sonar relays produce one flash afterward.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Test fails or returns HTTP 404 | Open `http://<device-ip>/` from the game PC. Check the light names, including spaces and capitalization. Older ESPHome versions may use object IDs instead. |
| `/pagertest` works but a duty pop is missed | Confirm **Duty Finder alerts** is enabled and saved. Look for `Duty pop:` in the Dalamud log to check event detection and `Pager duty_ready` for the HTTP response. |
| Sonar doesn't trigger | Confirm **Sonar alerts** is enabled and that the relay includes a map link in chat. |

## Optional: webhook mode

To send events to an existing receiver, disable **Direct ESPHome connection** in `/pager` and save. Create `webhook.txt` in the DalamudIoT plugin configuration directory with one URL:

```text
http://127.0.0.1:8123/api/webhook/REPLACE_WITH_SECRET
```

Keep the URL private. Use HTTPS outside a trusted network. Reload the plugin and run `/pagertest`.

The plugin sends a JSON POST such as `{"version":1,"type":"test"}`. Live event types are `duty_ready` and `sonar_relay`. The payload excludes chat text, coordinates, and player names.

## Build from source

Install .NET 10 and the Dalamud API 15 development files. Set `DALAMUD_HOME` to the directory containing `Dalamud.dll`, then run:

```sh
dotnet build DalamudIoT -c Release
```
