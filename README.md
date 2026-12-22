# DalamudIoT

Experimental Dalamud API 15 plugin for Duty Finder and Sonar alerts. A webhook receiver is required. ESPHome's native API alone cannot receive these HTTP requests.

## Install

In `/xlsettings` → Experimental → Custom Plugin Repositories, add and enable:

```
https://raw.githubusercontent.com/chacobo/DalamudIoT/main/repo.json
```

Save, open `/xlplugins`, and install **DalamudIoT**.

## Configure

Check the Dalamud log for the path to `webhook.txt` in the plugin configuration directory. Create that file with one URL, such as `http://127.0.0.1:8123/api/webhook/REPLACE_WITH_SECRET`. Use HTTPS outside a trusted network. Keep the URL private.

Reload the plugin, run `/pagertest`, and check the log for the HTTP response.

The plugin POSTs `{"version":1,"type":"test"}`. Duty Finder pops use `duty_ready`. Sonar chat messages containing a map link use `sonar_relay`. Detection depends on Sonar chat formatting. Chat text, coordinates and player names are never sent.

## Build

With .NET 10 and Dalamud API 15 development files installed, set `DALAMUD_HOME` to the directory containing `Dalamud.dll` and run `dotnet build DalamudIoT -c Release`.
