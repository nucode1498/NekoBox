using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using NekoBox.Common;
using NekoBox.Lobby;

namespace NekoBox.Windows;

public class ConfigWindow : Window
{
    private readonly Configuration configuration;
    private string serverUrl;
    private string allowedCommands;
    private readonly MountPicker mountPicker;

    public ConfigWindow(Configuration configuration) : base("NekoBox Settings###NekoBoxConfig")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(380, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        this.configuration = configuration;
        mountPicker = new MountPicker(configuration);
        serverUrl = configuration.ServerUrl;
        allowedCommands = string.Join('\n', configuration.AllowedCommands);
    }

    public override void Draw()
    {
        ImGui.Text("Server address");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##serverUrl", ref serverUrl, 256);
        if (ImGui.IsItemDeactivatedAfterEdit() && LobbyClient.ParseServerUrl(serverUrl) is not null)
        {
            configuration.ServerUrl = serverUrl.Trim();
            configuration.Save();
        }

        if (LobbyClient.ParseServerUrl(serverUrl) is null)
        {
            ImGui.TextWrapped("Not saved: enter an https:// address, or http://localhost for a server on this PC.");
        }

        ImGui.Spacing();
        ImGui.Separator();

        ImGui.Text("Auto-follow distance");
        var distance = configuration.AutoFollowDistance;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderFloat("##autoFollowDistance", ref distance, AutoFollow.MinDistance, AutoFollow.MaxDistance, "%.1f yalms"))
        {
            // Clamped because Ctrl+click lets any number be typed.
            configuration.AutoFollowDistance = Math.Clamp(MathF.Round(distance, 1), AutoFollow.MinDistance, AutoFollow.MaxDistance);
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            configuration.Save();
        }

        ImGui.TextWrapped($"Overworld minimum distance is {AutoFollow.OverworldMinDistance} yalms (same as /follow).");

        mountPicker.Draw();

        ImGui.Text("When the party member is out of sight");
        var crossZone = configuration.AutoFollowCrossZone;
        if (ImGui.Checkbox("Cross-zone travel", ref crossZone))
        {
            configuration.AutoFollowCrossZone = crossZone;
            configuration.Save();
        }

        var longDistance = configuration.AutoFollowLongDistance;
        if (ImGui.Checkbox("Long-distance travel within a zone", ref longDistance))
        {
            configuration.AutoFollowLongDistance = longDistance;
            configuration.Save();
        }

        ImGui.TextWrapped("They must be in your NekoBox lobby too. MappingTheRealm picks the route, with the mount and teleport options in its own settings.");

        ImGui.Spacing();
        ImGui.Separator();

        DrawTraps();

        ImGui.Spacing();
        ImGui.Separator();

        DrawMobs();

        ImGui.Spacing();
        ImGui.Separator();

        var runHostCommands = configuration.RunHostCommands;
        if (ImGui.Checkbox("Run commands the host sends", ref runHostCommands))
        {
            configuration.RunHostCommands = runHostCommands;
            configuration.Save();
        }

        using var disabled = ImRaii.Disabled(!configuration.RunHostCommands);
        var allowAny = configuration.AllowAnyCommand;
        if (ImGui.Checkbox("Allow any command", ref allowAny))
        {
            configuration.AllowAnyCommand = allowAny;
            configuration.Save();
        }

        ImGui.SameLine();
        if (ImGui.Button("Defaults"))
        {
            // A new configuration holds the defaults, so they are listed in one place only.
            configuration.AllowedCommands = new Configuration().AllowedCommands;
            allowedCommands = string.Join('\n', configuration.AllowedCommands);
            configuration.Save();
        }

        if (configuration.AllowAnyCommand)
        {
            ImGui.TextWrapped("The host can make this character do anything a chat command can. Only use this with a host you fully trust.");
            return;
        }

        ImGui.TextWrapped("Allowed commands, one per line. Anything after the command is accepted, so /autofollow allows any name.");
        ImGui.InputTextMultiline("##allowed", ref allowedCommands, 2048, new Vector2(-1, 100 * ImGuiHelpers.GlobalScale));
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            configuration.AllowedCommands = allowedCommands
                .Split('\n')
                .Select(CommandText.Normalize)
                .OfType<string>()
                .Select(CommandText.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            allowedCommands = string.Join('\n', configuration.AllowedCommands);
            configuration.Save();
        }
    }

    private void DrawMobs()
    {
        var avoidMobs = configuration.AvoidMobs;
        if (ImGui.Checkbox("Avoid mobs in deep dungeons", ref avoidMobs))
        {
            configuration.AvoidMobs = avoidMobs;
            configuration.Save();
        }

        ImGui.TextWrapped("Needs Palantir and MappingTheRealm. Goes around the sight and proximity areas Palantir draws, or waits until the way is clear. Walks instead of running near sound-aggro mobs, even while you are in combat. Mobs already in combat are ignored.");
    }

    private void DrawTraps()
    {
        var avoidTraps = configuration.AvoidTraps;
        if (ImGui.Checkbox("Avoid Palantir's traps in deep dungeons", ref avoidTraps))
        {
            configuration.AvoidTraps = avoidTraps;
            configuration.Save();
        }

        using var disabled = ImRaii.Disabled(!configuration.AvoidTraps);
        var range = configuration.TrapRange;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderFloat("##trapRange", ref range, TrapAvoidance.MinRange, TrapAvoidance.MaxRange, "Traps within %.0f yalms"))
        {
            configuration.TrapRange = MathF.Round(range);
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            configuration.Save();
        }

        ImGui.TextWrapped("Needs Palantir and MappingTheRealm. Applies to every route MappingTheRealm plans, but it may still cross a trap when there is no short way around.");
    }
}
