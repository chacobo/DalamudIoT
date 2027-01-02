# DalamudIoT

Light up an ESPHome RGB device when your FFXIV duty is ready or Sonar posts a hunt relay. This experimental Dalamud plugin connects directly over your local network. No Home Assistant or cloud service is required.

| Alert | Default color | 8×8 matrix preset | Duration |
| --- | --- | --- | --- |
| Duty Finder | Green | Top-left 4×4 | While your response is pending |
| Sonar hunts | Blue, orange for a pulled local mark | Top-right 4×4 | Until the last death report or manual dismissal |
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

1. Run `/iotconfig` and enable **Direct ESPHome connection**.
2. Enter the device’s private IPv4 address without `http://` or a port.
3. Choose your light setup:
   - **Split matrix:** Click **Use 4x4 corners**. The firmware must already expose `Matrix Top Left` and `Matrix Top Right`. The preset fills in the names; it doesn't split the hardware.
   - **Single light:** Enter its exact name under **Duty light** and leave **Sonar light** blank.
   - **Two other lights:** Enter each light’s exact name.
4. Click **Test duty** and **Test Sonar** to preview your settings. On updated GamePager matrices, tests fade one row at a time from the top. Sonar switches from blue to orange after the first fifth of the preview. GamePager uses five seconds. Direct mode uses the configured test duration with the 4×4 preset. `/pagertest` previews Duty.
5. Enable the alerts you want. **All settings apply and save immediately.** Run `/pagertest` to check the saved duty color. Run `/iotconfig` again to close settings.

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
- **Duty countdown:** The pop callback does not supply a deadline. The matrix counts down from 45 seconds, fading one row every 11.25 seconds from the top at your configured brightness. If neither the queue nor the dialog confirms a pop, the fallback expires after 45 seconds. If the PC disconnects during a sustained alert, the device restores its previous state within eight seconds.
- **Sonar hunts:** Enable hunt chat reports and **Show death reports** in Sonar. The popup lists hunts by first report, oldest first. Rank, name, world and instance identify each hunt. HP changes and repeated reports never reorder the list. Known dead hunts are unavailable for travel. A short plugin reload (up to 60 seconds, same process and loaded character) preserves the list and the light's mute state. Pending actions are never restored.
- **Current mark:** World, territory and instance must match. Travel selects a specific mark; otherwise the only local mark or the only pulled local mark wins. Ambiguous or remote reports retain the ordinary alert. A pulled local mark turns orange and loses one row per 25% HP lost. The updated matrix flashes the hunt quadrant for three seconds at 60 BPM, starting with half a second off. HP updates continue throughout. Use GamePager 0.7.0 or later, or the direct matrix preset.
- **Popup:** `/iot` shows or hides the popup, even with no reports. Hiding keeps the light, hunt list and pending actions intact. A new report can show it again. X clears reports and cancels pending actions. `/iotconfig` toggles settings. The **Hunt automation** column appears in both windows.
- **Resize:** Drag the popup's bottom-right corner. The Hunt column fits names like `S: The Forecaster`. At narrow widths, automation moves below the list and hunt details stack beside the Travel button. Scroll vertically when the list exceeds the window height.
- **Location timing:** Same-world automatic travel keeps its 100 ms delay. After a world visit, manual and automatic location travel wait for the world-visit flags to clear, the player to become targetable, loading and fade overlays to disappear, and Lifestream to finish. Party Finder starts independently on arrival.
- **Party Finder (off by default):** In `/iotconfig`, check **Show Sonar popup when joining The Hunt in Party Finder**. Joining from solo opens the popup with **Leave / Travel home**, even without a Sonar report or with Sonar alerts disabled. Joining alone never activates a light, leaves the party or starts travel. Leaving the group ends this reason to show the popup; active reports still follow their normal rules. X dismisses the popup and clears current reports as usual.
- **Join detection:** The plugin looks for the game's Party Finder confirmation dialog for **The Hunt**, then checks for the listed leader in your newly joined party within 15 seconds. Browsing, existing parties and Treasure Hunt listings don't qualify. A skipped or very brief dialog, unavailable leader ID or leadership change can prevent detection. A separate invitation from the same leader immediately after a canceled confirmation could also match. In-game verification is pending.
- **Turn off Sonar light** in the right column silences the current alerts. The popup, reports and pending travel stay active. A new distinct hunt or timed map alert can light the corner again. Use **X** to clear all reports and pending actions. Logout also clears the list.
- **Automatic travel (off by default):** **Travel to world** uses Lifestream for a hunt on another world. **Travel to hunt location** teleports to the closest aetheryte if already on that world or after automatic world travel. Enable just the first to stop at the gateway, or just the second for same-world hunts. Upgrading copies the old auto-travel setting to both. Manual Travel still requests the full trip.
- **Trigger:** With Sonar alerts enabled, travel starts **only while solo** and only for a newly reported sole active hunt. Zero HP is ignored; unknown HP counts as active. Leaving a group, duplicate reports and a list shrinking to one never trigger it. Teleports can cost gil. A busy player may need to click Travel manually.
- **Dialogue and cutscenes:** If a hunt arrives during a cutscene, quest event or visible NPC dialogue, the alert and hunt row stay available. Automatic travel skips that report entirely. Once the scene ends, use **Travel** on the row if you still want to go. This prevents a new hunt from starting Lifestream while you are reading dialogue. It does not stop an existing Lifestream task; `/li stop` cancels that task.
- **SS hunts:** The five minions and final boss share one row per world, zone and instance. The row shows **SS: awaiting boss** and the light stays blue between minion deaths. Only the first minion can trigger auto-travel. When the boss appears, the same row shows its name and normal local pull/HP alerts resume. Travel needs a live Sonar destination. Only the boss death report removes the encounter, rearms travel and starts the 30-second home countdown if no other hunts remain. No exact minion count is required. Keep Sonar death reports enabled: if the boss death is missed, use X to clear the row. Dismissing the popup does not rearm travel.
- **Join hunt group (off by default):** After manual or automatic Lifestream travel to a mark, Party Finder starts immediately even if location travel is off or teleport is unavailable. It checks displayed rows and incoming listings for the first available public, single-party **The Hunt** group on that world, skipping full groups and disabled Join buttons. It accepts only the selected listing's Party Finder confirmation. The listing may target another mark. Same-world trips, unrelated world changes and Travel home never start a search. Search expires after 45 seconds; if the server rejects a join, join manually.
- **Set flag and open map (off by default):** As soon as Sonar accepts a manual or automatic hunt teleport request, the plugin opens the map for the selected rank, name, world, territory and instance. It does this once per trip, before arrival, independently of Party Finder. Home trips, world-only visits and dead marks are excluded.
- **On hunt arrival → Preferred job:** Select **Keep current job** (default) or choose a combat job by role, icon and level. The list includes limited jobs and excludes base classes, crafters and gatherers. Locked jobs are grayed out. Previously selected classes fall back to **Keep current job**. After a manual or automatic hunt teleport, the plugin waits for the selected world, territory and instance to load. If a switch is needed, it equips the lowest-numbered valid matching gearset with an available main hand. Save a gearset for the chosen job first.
- **Auto stance:** Only shown for tanks. Enable Iron Will (PLD), Defiance (WAR), Grit (DRK) or Royal Guard (GNB) if missing. The toggle follows your tank selection. A new tank can be selected before its stance is supported; automation requires verified action and status IDs. Upgrading with **PLD + Iron Will** enabled selects Paladin and keeps auto stance on.
- **Flying Mount Roulette (off by default):** Works independently with **Keep current job**. Otherwise mounting waits for the selected job and any enabled, available tank stance. A missing gearset or failed stance stops the sequence. Arrival actions expire after 30 seconds and stop on combat, death, dismissal or a new trip. They never run on a world-only visit or a trip home.
- **Hunt teleport:** A matching Sonar position works even if HP is unknown. The plugin checks Teleport availability and animation lock. After a world visit it also monitors the native request, Teleport cast and zone transition. Within 15 seconds of arrival it retries a rejected request or an explicit temporary game rejection before casting up to four times, at least half a second apart. It never leaves a newly joined party to retry. A missing cast or timeout alone does not trigger a second teleport. Stop monitoring or cancel search separately in the popup, or use X to clear both. Stopping monitoring does not interrupt a cast.
- **Every Travel button immediately leaves your party or disbands it for everyone if you lead it, without confirmation.** This includes same-world hunts and home. Leave alliances manually. Travel waits up to 10 seconds for the party to clear. Check the destination before clicking. Teleports can spend gil and require attunement.
- **Travel** on a hunt row targets that exact hunt. New arrivals never redirect it. After leaving the party, a cross-world trip sends `/li WorldName` through Lifestream and waits up to five minutes for arrival. On the target world, the plugin requests Sonar's closest aetheryte. This does not select a zone instance. A death report cancels pending follow-up for that hunt. Cancel the follow-up in the popup if you cancel Lifestream. No cancellation can undo an already submitted command.
- **Leave / Travel home** sends `/li` if you're away from your home world. Already home? It teleports to Lifestream's configured **Teleport world change gateway**. The last matching death report shows the button at the top of the popup with a 30-second countdown, even if you hid the popup with `/iot`. Staying in the Hunt party or leaving early does not change the deadline. The countdown does not extend the light. HP, closest-aetheryte selection and gateway lookup depend on Sonar or Lifestream internals and may break after updates.
- **Sonar FATEs and other map links:** These use the **FATE/test seconds** setting. The same popup can dismiss them early.
- **Shared light:** Duty takes priority. Sonar resumes afterward if a report is still active. Tests are blocked on a light with an active alert.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Test fails or returns HTTP 404 | Open `http://<device-ip>/` from the game PC. Check the light names, including spaces and capitalization. Older ESPHome versions may use object IDs instead. |
| `/pagertest` works but a duty pop is missed | Confirm **Duty Finder alerts** is enabled. Look for `Duty pop:` in the Dalamud log to check event detection and `Pager duty_ready` for the HTTP response. |
| Sonar doesn't trigger or stays on | Check **Sonar alerts**, Sonar’s hunt and death chat settings, and any chat suppression during duties. The plugin only tracks reports it sees in chat. |

## Optional: GamePager mode (0.6.0)

Run GamePager under the same Windows account, configure its device and/or webhook, then disable **Direct ESPHome connection** in `/iotconfig` and run `/pagertest`. The plugin sends alert state and a heartbeat to localhost using `%APPDATA%\GamePager\bridge.key`. No player names or chat text are sent.

**Migration:** 0.6.0 replaces legacy webhook mode with GamePager. Copy the existing URL into GamePager before upgrading. The plugin no longer reads `webhook.txt`; remove that file after verifying delivery. Direct ESPHome settings remain available.

## Build from source

Install .NET 10 and the Dalamud API 15 development files. Set `DALAMUD_HOME` to the directory containing `Dalamud.dll`, then run:

```sh
dotnet build DalamudIoT -c Release
```
