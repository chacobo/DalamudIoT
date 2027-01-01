using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.IoC;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace DalamudIoT;

internal enum JobRole { Tank, Healer, Melee, PhysicalRanged, MagicalRanged, Crafting, Gathering, Other }

internal sealed record JobChoice(ClassJob Row, string Name, string Abbreviation, JobRole Role)
{
    internal static JobRole Group(int role, uint category) => (role, category) switch
    {
        (1, _) => JobRole.Tank,
        (4, _) => JobRole.Healer,
        (2, _) => JobRole.Melee,
        (3, 30) => JobRole.PhysicalRanged, // Disciple of War
        (3, 31) => JobRole.MagicalRanged, // Disciple of Magic
        (0, 33) => JobRole.Crafting,
        (0, 32) => JobRole.Gathering,
        _ => JobRole.Other
    };

    internal string Heading => Role switch
    {
        JobRole.Melee => "Melee DPS",
        JobRole.PhysicalRanged => "Physical Ranged DPS",
        JobRole.MagicalRanged => "Magical Ranged DPS",
        JobRole.Crafting => "Disciples of the Hand",
        JobRole.Gathering => "Disciples of the Land",
        _ => Role.ToString()
    };
}

public sealed partial class Plugin
{
    [PluginService] internal static IDataManager Data { get; private set; } = null!;
    [PluginService] internal static ITextureProvider Textures { get; private set; } = null!;
    [PluginService] internal static IUnlockState Unlocks { get; private set; } = null!;

    // Only sheet metadata is stable across characters. Resolve levels and unlocks live.
    private JobChoice[]? jobs;
    private JobChoice[] Jobs => jobs ??= Data.GetExcelSheet<ClassJob>()
        .Where(row => row.RowId != 0 && row.ExpArrayIndex >= 0 && !row.Abbreviation.IsEmpty && !row.Name.IsEmpty)
        .Select(row => new JobChoice(row, System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(row.Name.ToString()),
            row.Abbreviation.ToString(), JobChoice.Group(row.Role, row.ClassJobCategory.RowId)))
        .OrderBy(job => job.Role).ThenBy(job => job.Row.UIPriority).ThenBy(job => job.Row.RowId).ToArray();

    private JobChoice? FindJob(uint id) => id == 0 ? null : Array.Find(Jobs, j => j.Row.RowId == id);
    private static bool Unlocked(JobChoice job)
    {
        if (!Player.IsLoaded) return false;
        if (Player.ClassJob.RowId == job.Row.RowId) return true;
        // IsClassJobUnlocked can reflect the shared level alone (e.g. ACN/SMN/SCH).
        var quest = job.Row.UnlockQuest;
        return Unlocks.IsClassJobUnlocked(job.Row) && (quest.RowId == 0 ||
            (quest.ValueNullable is { } unlock && Unlocks.IsQuestCompleted(unlock)));
    }
    private static string Level(JobChoice job, bool unlocked) => !Player.IsLoaded ? "—" :
        unlocked ? $"Lv. {Player.GetClassJobLevel(job.Row)}" : "Locked";

    private static void JobIcon(uint id, Vector2 position, float size, bool unlocked)
    {
        var lookup = new GameIconLookup(62100 + id);
        if (!Textures.TryGetFromGameIcon(lookup, out var icon) || !icon.TryGetWrap(out var wrap, out _)) return;
        ImGui.GetWindowDrawList().AddImage(wrap.Handle, position, position + new Vector2(size),
            Vector2.Zero, Vector2.One, unlocked ? 0xffffffffu : 0x77999999u);
    }

    private bool DrawJobSelector()
    {
        const string keep = "Keep current job";
        var selected = FindJob(draft.PreferredJob);
        var changed = false;
        var height = ImGui.GetFrameHeight();
        ImGui.TextDisabled("Preferred class / job");
        var preview = draft.PreferredJob == 0 ? keep : "Unavailable";
        if (selected != null)
        {
            var unlocked = Unlocked(selected);
            JobIcon(selected.Row.RowId, ImGui.GetCursorScreenPos(), height, unlocked);
            ImGui.Dummy(new Vector2(height));
            ImGui.SameLine();
            preview = $"{selected.Abbreviation}  ·  {Level(selected, unlocked)}";
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.SetNextWindowSizeConstraints(new Vector2(height * 14, 0), new Vector2(float.MaxValue, height * 16));
        if (ImGui.BeginCombo("##preferredJob", preview))
        {
            try
            {
                if (ImGui.Selectable(keep, draft.PreferredJob == 0)) { draft.PreferredJob = 0; changed = true; }
                JobRole? group = null;
                foreach (var job in Jobs)
                {
                    if (job.Role != group)
                    {
                        ImGui.Separator();
                        var color = job.Role switch
                        {
                            JobRole.Tank => new Vector4(.52f, .72f, 1, 1),
                            JobRole.Healer => new Vector4(.52f, .91f, .61f, 1),
                            JobRole.Melee or JobRole.MagicalRanged or JobRole.PhysicalRanged => new Vector4(1, .58f, .55f, 1),
                            _ => new Vector4(.95f, .83f, .57f, 1)
                        };
                        ImGui.TextColored(color, job.Heading);
                        group = job.Role;
                    }
                    if (DrawJobRow(job, selected == job, height)) { draft.PreferredJob = job.Row.RowId; changed = true; }
                }
            }
            finally { ImGui.EndCombo(); }
        }
        if (changed) selected = FindJob(draft.PreferredJob);
        if (selected?.Role == JobRole.Tank)
        {
            var stance = TankStance.ForJob(draft.PreferredJob);
            var available = stance != null && Unlocked(selected) && Player.GetClassJobLevel(selected.Row) >= TankStance.RequiredLevel;
            ImGui.BeginDisabled(!available);
            try
            {
                if (stance != null) changed |= ImGui.Checkbox($"Auto stance: {stance.Name}###autoStance", ref draft.AutoStance);
                else ImGui.TextDisabled("Stance not supported yet");
            }
            finally { ImGui.EndDisabled(); }
            if (stance != null && !available) ImGui.TextDisabled("Requires an unlocked Lv. 10 tank");
        }
        return changed;
    }

    private static bool DrawJobRow(JobChoice job, bool selected, float height)
    {
        var unlocked = Unlocked(job);
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var level = Level(job, unlocked);
        ImGui.BeginDisabled(!unlocked);
        try
        {
            var clicked = ImGui.Selectable($"##job{job.Row.RowId}", selected, ImGuiSelectableFlags.None, new Vector2(0, height));
            if (selected) ImGui.SetItemDefaultFocus();
            if (ImGui.IsItemVisible())
            {
                JobIcon(job.Row.RowId, start, height, unlocked);
                var draw = ImGui.GetWindowDrawList();
                var y = start.Y + (height - ImGui.GetTextLineHeight()) / 2;
                var color = ImGui.GetColorU32(unlocked ? ImGuiCol.Text : ImGuiCol.TextDisabled);
                draw.AddText(new Vector2(start.X + height + 6, y), color, job.Name);
                draw.AddText(new Vector2(start.X + width - ImGui.CalcTextSize(level).X, y), color, level);
            }
            return clicked && unlocked;
        }
        finally { ImGui.EndDisabled(); }
    }
}
