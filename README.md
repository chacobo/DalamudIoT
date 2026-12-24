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
5. Enable the alerts you want. **All `/pager` settings apply and save immediately.** Run `/pagertest` to check the saved duty color. Run `/pager` again to close settings.

Upgrading from a single light? Selecting the corner preset immediately replaces both light names.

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
- **Sonar hunts:** Enable hunt chat reports and **Show death reports** in Sonar. The popup lists hunts by first report, oldest first. Rank, name, world and instance identify each hunt. HP changes and repeated reports never reorder the list. Known dead hunts are unavailable for travel. A short plugin reload (up to 60 seconds, same process and loaded character) preserves the list and the light's mute state. Pending actions are never restored.
- **Party Finder (off by default):** In `/pager`, check **Show Sonar popup when joining The Hunt in Party Finder**. Joining from solo opens the popup with **Leave / Travel home**, even without a Sonar report or with Sonar alerts disabled. Joining alone never activates a light, leaves the party or starts travel. Leaving the group ends this reason to show the popup; active reports still follow their normal rules. X dismisses the popup and clears current reports as usual.
- **Join detection:** The plugin looks for the game's Party Finder confirmation dialog for **The Hunt**, then checks for the listed leader in your newly joined party within 15 seconds. Browsing, existing parties and Treasure Hunt listings don't qualify. A skipped or very brief dialog, unavailable leader ID or leadership change can prevent detection. A separate invitation from the same leader immediately after a canceled confirmation could also match. In-game verification is pending.
- **Turn off Sonar light** in the right column silences the current alerts. The popup, reports and pending travel stay active. A new distinct hunt or timed map alert can light the corner again. Use **X** to clear all reports and pending actions. Logout also clears the list.
- **Auto-travel (off by default):** Enable **Auto-travel when a new hunt is the only hunt** in `/pager`. With Sonar alerts enabled, a newly reported hunt triggers Travel **only while solo** and only if it's the sole active hunt. Rows with zero HP are ignored even before their death reports arrive. Unknown HP counts as active. If you're in a party or alliance, including as leader, the hunt stays in the popup for manual travel. Leaving the group later does not trigger travel. Teleports can cost gil. Duplicate reports and a list shrinking to one do not trigger it. A busy player may need to click Travel manually.
- **SS hunts:** Only the first SS minion report in a world, zone and instance can trigger auto-travel. Later minions and the main SS report are suppressed for automatic travel, even after dismissing the popup. The main SS death report rearms that location. Keep Sonar death reports enabled; a missed death can suppress later cycles until logout. Normal hunt tracking and manual travel still apply.
- **Auto-join (off by default):** Enable **Auto-join The Hunt after Lifestream travel to a mark** independently for manual or automatic hunt trips. On arrival, the plugin checks whether it can teleport, then starts Party Finder immediately even if teleport is unavailable. It checks displayed rows and incoming listings for the first available public, single-party **The Hunt** group on that world, skipping full groups and disabled Join buttons. It accepts only the selected listing's Party Finder confirmation. The listing may target another mark. Same-world trips, unrelated world changes and Travel home never start a search. Search expires after 45 seconds; if the server rejects a join, join manually.
- **Hunt teleport:** The plugin checks the game's Teleport action and animation lock, and waits for Lifestream to finish. A matching Sonar position works even if HP is unknown. Within 15 seconds of arrival it retries rejected requests up to four times at half-second intervals, even if you joined a party in the meantime. Retries never leave your new party or repeat an accepted teleport. Cancel teleport or search separately in the popup, or use X to clear both.
- **Every Travel button immediately leaves your party or disbands it for everyone if you lead it, without confirmation.** This includes same-world hunts and home. Leave alliances manually. Travel waits up to 10 seconds for the party to clear. Check the destination before clicking. Teleports can spend gil and require attunement.
- **Travel** on a hunt row targets that exact hunt. New arrivals never redirect it. After leaving the party, a cross-world trip sends `/li WorldName` through Lifestream and waits up to five minutes for arrival. On the target world, the plugin requests Sonar's closest aetheryte. This does not select a zone instance. A death report cancels pending follow-up for that hunt. Cancel the follow-up in the popup if you cancel Lifestream. No cancellation can undo an already submitted command.
- **Leave / Travel home** sends `/li` if you're away from your home world. Already home? It teleports to Lifestream's configured **Teleport world change gateway**. After the last matching death report, the popup remains available for 10 seconds without extending the light. HP, closest-aetheryte selection and gateway lookup depend on Sonar or Lifestream internals and may break after updates.
- **Sonar FATEs and other map links:** These use the **FATE/test seconds** setting. The same popup can dismiss them early.
- **Shared light:** Duty takes priority. Sonar resumes afterward if a report is still active. Tests are blocked on a light with an active alert.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Test fails or returns HTTP 404 | Open `http://<device-ip>/` from the game PC. Check the light names, including spaces and capitalization. Older ESPHome versions may use object IDs instead. |
| `/pagertest` works but a duty pop is missed | Confirm **Duty Finder alerts** is enabled. Look for `Duty pop:` in the Dalamud log to check event detection and `Pager duty_ready` for the HTTP response. |
| Sonar doesn't trigger or stays on | Check **Sonar alerts**, Sonar’s hunt and death chat settings, and any chat suppression during duties. The plugin only tracks reports it sees in chat. |

## Optional: GamePager mode (0.6.0)

Run GamePager under the same Windows account, configure its device and/or webhook, then disable **Direct ESPHome connection** in `/pager` and run `/pagertest`. The plugin sends alert state and a heartbeat to localhost using `%APPDATA%\GamePager\bridge.key`. No player names or chat text are sent.

**Migration:** 0.6.0 replaces legacy webhook mode with GamePager. Copy the existing URL into GamePager before upgrading. The plugin no longer reads `webhook.txt`; remove that file after verifying delivery. Direct ESPHome settings remain available.

## Build from source

Install .NET 10 and the Dalamud API 15 development files. Set `DALAMUD_HOME` to the directory containing `Dalamud.dll`, then run:

```sh
dotnet build DalamudIoT -c Release
```
