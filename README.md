# DalamudIoT

Experimental Dalamud API 15 plugin for Duty Finder and Sonar alerts. Send timed RGB flashes directly to ESPHome over your LAN. No Home Assistant or separate receiver is required in direct mode.

## Install

In `/xlsettings` → Experimental → Custom Plugin Repositories, add and enable:

```
https://raw.githubusercontent.com/chacobo/DalamudIoT/main/repo.json
```

Save, open `/xlplugins`, and install **DalamudIoT**.

## Direct ESPHome setup

1. On a trusted, isolated LAN, configure an ESPHome RGB light named `Onboard RGB` with `restore_mode: ALWAYS_OFF`. Enable the ESPHome REST API by adding this top-level block to the device YAML and flashing it:

   ```yaml
   web_server:
     port: 80
     local: true
     log: false
     ota: false
   ```

   This exposes unauthenticated HTTP controls for all non-internal entities. Restrict access to trusted devices. Never forward this port to the Internet. The native ESPHome API and native OTA settings are separate.

2. Open `/pager`, select **Direct ESPHome connection**, and enter the device's private IPv4 address without a port or URL. Reserve the address in DHCP or use a static address. Enter the exact light name (ESPHome 2026.12) or object ID if your firmware uses older routes.
3. Choose brightness, colors and Sonar/test duration. Enable each alert independently. **Test duty** and **Test Sonar** preview unsaved settings. Click **Save** to use them for live events. `/pagertest` uses the saved duty color. `/pager` toggles the settings window. Check the window or Dalamud log for HTTP status.

Defaults: green for duty, blue for Sonar, 10% brightness, five seconds for Sonar and tests. On a device with 20% channel correction and gamma 1, this gives about 2% peak output. The plugin POSTs to `/light/Onboard%20RGB/turn_on` with `r`, `g`, `b`, `brightness` and `flash` (seconds). HTTP success indicates acceptance; verify the physical light separately.

### Duty lifetime

Direct mode reads the game's Duty Finder queue state every 100 ms. Green stays on while the state is `Ready`, including when **Wait** hides the prompt if the game keeps that state. Accepting, withdrawing, expiry or a return to the queue ends the alert and sends `turn_off`. No buttons are clicked or intercepted.

Use a dedicated light. During a duty alert, tests are blocked and overlapping Sonar relays are combined into one flash afterward. The plugin renews an eight-second flash every four seconds so that if the PC disconnects, the board restores the previous state automatically. Keep the light off when idle.

## Legacy webhook mode

Existing valid `webhook.txt` installations default to webhook mode on first upgrade. To configure manually, disable direct mode in `/pager`, save, and create `webhook.txt` in the DalamudIoT plugin configuration directory.

Use one URL, such as `http://127.0.0.1:8123/api/webhook/REPLACE_WITH_SECRET`. Use HTTPS outside a trusted network. Keep the URL private.

Reload the plugin, run `/pagertest`, and check the log for the HTTP response.

The plugin POSTs `{"version":1,"type":"test"}`. Duty Finder pops use `duty_ready`. Sonar chat messages containing a map link use `sonar_relay`. Detection depends on Sonar chat formatting. Chat text, coordinates and player names are never sent.

## Build

With .NET 10 and Dalamud API 15 development files installed, set `DALAMUD_HOME` to the directory containing `Dalamud.dll` and run `dotnet build DalamudIoT -c Release`.
