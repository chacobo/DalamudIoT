using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Dalamud.Game.Text;

namespace DalamudIoT;

internal sealed class Hunt(string name, string world, string instance, uint territory = 0)
{
    internal uint Territory { get; set; } = territory;
    internal int? HpBasisPoints { get; private set; }
    internal bool Pulled => started == true && !dead;
    internal static string InstanceLabel(uint id) => id switch
    {
        0 => "",
        <= 9 => ((char)((uint)SeIconChar.Instance1 + id - 1)).ToString(),
        _ => $"i{id}"
    };

    internal static Hunt? Current(List<Hunt> hunts, string world, uint zone, uint instance, Hunt? selected)
    {
        if (zone == 0) return null;
        var label = InstanceLabel(instance);
        Hunt? single = null, pulled = null;
        int count = 0, engaged = 0;
        foreach (var h in hunts)
        {
            if (h.Dead || h.Territory != zone || h.World != world || h.Instance != label) continue;
            if (h == selected) return h;
            single = h;
            count++;
            if (h.Pulled) { pulled = h; engaged++; }
        }
        return count == 1 ? single : engaged == 1 ? pulled : null;
    }
    internal string Name { get; private set; } = name;
    private const string MinionPrefix = "Rank SSMinion:";
    internal static bool IsMinion(string rankName) => rankName.StartsWith(MinionPrefix, StringComparison.Ordinal);
    internal static bool IsBoss(string rankName) => rankName.StartsWith("Rank SS:", StringComparison.Ordinal);
    internal bool AwaitingBoss => IsMinion(Name);
    internal string DisplayName => AwaitingBoss ? $"SS: awaiting boss ({Name[MinionPrefix.Length..].Trim()})" :
        Name.StartsWith("Rank ", StringComparison.Ordinal) ? Name[5..] : Name;

    // Keep the same object and list position so selection, travel and party search
    // follow the encounter. A boss death can arrive without its sighting.
    internal static int MatchReport(List<Hunt> rows, string name, string world, string instance, uint zone, bool killed)
    {
        var minion = IsMinion(name);
        var ss = minion || IsBoss(name);
        if (minion && killed) return -1;
        var index = rows.FindIndex(h => h.World == world && h.Instance == instance &&
            (ss ? h.Territory == zone && (h.AwaitingBoss || IsBoss(h.Name)) : h.Name == name));
        if (index < 0 || killed) return index;
        var row = rows[index];
        row.Territory = zone;
        if (row.AwaitingBoss) row.Name = name;
        return index;
    }
    internal string World { get; } = world;
    internal string Instance { get; } = instance;
    private bool? started;
    private bool dead;
    internal bool Dead => dead;
    internal string Status => dead ? "dead" : started switch { true => "started", false => "full HP", null => "HP unknown" };

    internal static Hunt? Destination(List<Hunt> reports) =>
        reports.Find(h => !h.dead && h.World.Length != 0);

    // Sonar chat carries found/death only. Read its optional tracker without retaining
    // plugin references across reloads. Chat remains authoritative for light lifetime.
    internal static void ReadHealth(List<Hunt> reports, object? handler) => ReadTracker(reports, handler, null, out _);

    internal static bool Teleport(Hunt hunt, object? handler, out string result) => ReadTracker([hunt], handler, hunt, out result);

    internal static bool OpenMap(Hunt hunt, object? handler, out string result) =>
        ReadTracker([hunt], handler, hunt, out result, openMap: true);

    private static bool ReadTracker(List<Hunt> reports, object? handler, Hunt? destination, out string result, bool openMap = false)
    {
        result = "Sonar commands unavailable";
        foreach (var hunt in reports)
        {
            hunt.started = null;
            hunt.HpBasisPoints = null;
            hunt.dead = false;
        }
        if (handler?.GetType().FullName != "SonarPlugin.SonarCommands") return false;
        try
        {
            result = "Sonar tracker unavailable";
            var client = handler.GetType().GetProperty("Client", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(handler);
            if (client is null) return false;
            var assembly = client.GetType().Assembly;
            var stateType = assembly.GetType("Sonar.Trackers.RelayState");
            if (stateType is null) return false;
            var getWorld = assembly.GetType("Sonar.Data.Extensions.SonarDataExtensions")?.GetMethod("GetWorld", [stateType]);
            // RelayState<T> hides the base Relay property.
            var relayProperty = stateType.GetProperty("Relay");
            var tracker = Read(Read(client, "Trackers"), "Hunts");
            if (getWorld is null || Read(Read(tracker, "Data"), "States") is not IEnumerable states) return false;
            result = "no matching hunt in Sonar tracker";
            foreach (var entry in states)
            {
                var state = Read(entry, "Value");
                if (state is null || Read(state, "InstanceId") is not uint id) continue;
                var instance = InstanceLabel(id);
                var info = Read(state, "Info");
                var name = $"Rank {Read(info, "Rank")}: {Read(info, "Name")}";
                if (!reports.Any(h => h.Name == name && h.Instance == instance)) continue;
                var world = Read(getWorld.Invoke(null, [state]), "Name") as string;
                var match = reports.Find(h => h.World == world && h.Name == name && h.Instance == instance &&
                    (!(h.AwaitingBoss || IsBoss(h.Name)) || Read(state, "ZoneId") is uint territory && h.Territory == territory));
                if (match is null) continue;
                if (openMap && (match.Territory == 0 || Read(state, "ZoneId") is not uint zone ||
                    zone != match.Territory || Read(state, "Status")?.ToString() == "Killed")) continue;
                var relay = relayProperty?.GetValue(state);
                if (match.AwaitingBoss)
                {
                    // Individual minions are travel destinations only. Never use their
                    // HP, pull or death as the state of the whole encounter.
                    if (match != destination || Read(state, "Status")?.ToString() == "Killed" ||
                        Read(relay, "CurrentHp") is uint minionHp && minionHp == 0) continue;
                }
                else if (Read(relay, "CurrentHp") is uint hp && Read(relay, "MaxHp") is uint max && max > 0)
                {
                    match.started = Read(relay, "IsPulled") as bool? ?? hp < max;
                    match.dead = hp == 0;
                    match.HpBasisPoints = (int)Math.Min(10000UL, (hp * 10000UL + max / 2) / max);
                }
                if (match != destination) continue;
                if (match.dead) { result = "hunt dead"; return false; }
                if (relay == null) { result = "hunt position unavailable"; return false; }
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
                var window = handler.GetType().GetProperty("MainWindow", flags)?.GetValue(handler);
                if (openMap)
                {
                    // Invoke the listing's explicit Map action, independent of mouse bindings.
                    var action = window?.GetType().Assembly.GetType("SonarPlugin.Config.ClickAction");
                    var click = action == null ? null : window!.GetType().GetMethod("PerformClickAction", flags,
                        null, [stateType, action], null);
                    if (click == null || !action!.IsEnum || !Enum.IsDefined(action, "Map"))
                    {
                        result = "Sonar map action unavailable";
                        return false;
                    }
                    click.Invoke(window, [state, Enum.Parse(action, "Map")]);
                    result = "requested Sonar flag and map";
                    return true;
                }
                // Only the single-argument overload avoids a city redirect on mismatch.
                var manager = window?.GetType().GetProperty("Aetherytes", flags)?.GetValue(window);
                var teleport = manager?.GetType().GetMethod("TeleportToClosest", [relay.GetType()]);
                if (teleport == null) { result = "Sonar teleport method unavailable"; return false; }
                var accepted = teleport.Invoke(manager, [relay]) is true;
                result = accepted ? "accepted" : "Sonar rejected request or no attuned aetheryte";
                return accepted;
            }
        }
        catch (Exception ex)
        {
            result = $"Sonar lookup failed ({ex.GetBaseException().GetType().Name})";
            // An incompatible or unloading Sonar must never block the popup or /li.
        }
        return false;
    }

    private static object? Read(object? source, string property) =>
        source?.GetType().GetProperty(property)?.GetValue(source);
}
