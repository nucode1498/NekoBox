using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using GamePlayerState = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState;

namespace NekoBox.Windows;

/// <summary>A searchable dropdown of the mounts this character has, for auto-follow to use.</summary>
public sealed class MountPicker(Configuration configuration)
{
    private const string Roulette = "Mount Roulette";

    private List<(uint Id, string Name)> mounts = [];
    private string search = "";

    public void Draw()
    {
        ImGui.Text("Auto-follow mount");
        ImGui.SetNextItemWidth(-1);
        using var combo = ImRaii.Combo("##autoFollowMount", Name(configuration.AutoFollowMountId));
        if (!combo)
        {
            return;
        }

        // Read the mounts each time the list opens: they differ between characters, and new ones get unlocked.
        if (ImGui.IsWindowAppearing())
        {
            mounts = Unlocked();
            search = "";
            ImGui.SetKeyboardFocusHere();
        }

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##mountSearch", "Search", ref search, 64);

        using var list = ImRaii.Child("##mounts", new Vector2(0, 200 * ImGuiHelpers.GlobalScale));
        if (!list)
        {
            return;
        }

        if (search.Length == 0)
        {
            Option(0, Roulette);
        }

        foreach (var (id, name) in mounts.Where(mount => mount.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase)))
        {
            Option(id, name);
        }

        if (mounts.Count == 0)
        {
            ImGui.TextWrapped("Log in to a character to see its mounts.");
        }
    }

    private void Option(uint id, string name)
    {
        if (ImGui.Selectable($"{name}##{id}", configuration.AutoFollowMountId == id))
        {
            configuration.AutoFollowMountId = id;
            configuration.Save();
            // The list is a child window, so choosing from it does not close the dropdown by itself.
            ImGui.CloseCurrentPopup();
        }
    }

    private static string Name(uint id) =>
        id != 0 && Plugin.DataManager.GetExcelSheet<Mount>().GetRowOrDefault(id) is { } mount ? Name(mount) : Roulette;

    // The game stores mount names in lower case.
    private static string Name(Mount mount) => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(mount.Singular.ToString());

    private static unsafe List<(uint Id, string Name)> Unlocked()
    {
        if (!Plugin.PlayerState.IsLoaded)
        {
            return [];
        }

        var unlocked = new List<(uint Id, string Name)>();
        foreach (var mount in Plugin.DataManager.GetExcelSheet<Mount>())
        {
            if (!mount.Singular.IsEmpty && GamePlayerState.Instance()->IsMountUnlocked(mount.RowId))
            {
                unlocked.Add((mount.RowId, Name(mount)));
            }
        }

        return unlocked.OrderBy(mount => mount.Name, StringComparer.CurrentCulture).ToList();
    }
}
