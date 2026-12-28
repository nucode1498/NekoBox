using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using NekoBox.Common;
using NekoBox.Lobby;

namespace NekoBox.Windows;

public class MainWindow : Window
{
    private const float BackgroundOpacity = 0.2f;

    private readonly Plugin plugin;
    private readonly LobbyClient lobby;
    private string codeInput = "";
    private string commandInput = "";

    public MainWindow(Plugin plugin) : base("NekoBox###NekoBoxMain")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(180, 120),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        this.plugin = plugin;
        lobby = plugin.Lobby;
    }

    public override void Draw()
    {
        DrawBackground();

        if (lobby.Error is { } error)
        {
            using var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            ImGui.TextWrapped(error);
        }

        if (lobby.State is { } state)
        {
            DrawLobby(state);
        }
        else
        {
            DrawLanding();
        }
    }

    /// <summary>Draws the cat faintly behind everything, centred and as large as fits. It stays put when scrolling.</summary>
    private static void DrawBackground()
    {
        var image = Plugin.TextureProvider.GetFromManifestResource(typeof(Plugin).Assembly, "cat.png").GetWrapOrDefault();
        if (image is null)
        {
            return;
        }

        var titleBar = new Vector2(0, ImGui.GetFrameHeight());
        var area = ImGui.GetWindowSize() - titleBar;
        var size = image.Size * MathF.Min(area.X / image.Size.X, area.Y / image.Size.Y);
        var start = ImGui.GetWindowPos() + titleBar + ((area - size) / 2);
        var tint = ImGui.GetColorU32(new Vector4(1, 1, 1, BackgroundOpacity));
        ImGui.GetWindowDrawList().AddImage(image.Handle, start, start + size, Vector2.Zero, Vector2.One, tint);
    }

    private void DrawLanding()
    {
        if (Plugin.CurrentCharacter() is not { } character)
        {
            ImGui.TextWrapped("Log in to a character to create or join a lobby.");
            return;
        }

        using (ImRaii.Disabled(lobby.IsBusy))
        {
            if (ImGui.Button("Create lobby"))
            {
                lobby.Create(plugin.Configuration.ServerUrl, character);
            }

            ImGui.SetNextItemWidth(160 * ImGuiHelpers.GlobalScale);
            ImGui.InputTextWithHint("##code", "XXXX-XXXX-XXXX", ref codeInput, 32);
            SameLineIfRoom("Join");

            var code = JoinCode.Normalize(codeInput);
            using (ImRaii.Disabled(code is null))
            {
                if (ImGui.Button("Join") && code is not null)
                {
                    lobby.Join(plugin.Configuration.ServerUrl, code, character);
                }
            }
        }

        DrawMenu();

        ImGui.TextWrapped(lobby.IsBusy ? "Connecting... This can take a minute if the server was asleep." : $"Server: {plugin.Configuration.ServerUrl}");
    }

    private void DrawMenu()
    {
        if (ImGui.Button("Settings"))
        {
            plugin.ToggleConfigUi();
        }

        SameLineIfRoom("Commands");
        if (ImGui.Button("Commands"))
        {
            ImGui.OpenPopup("commands");
        }

        using var popup = ImRaii.Popup("commands");
        if (!popup)
        {
            return;
        }

        using var wrap = ImRaii.TextWrapPos(320 * ImGuiHelpers.GlobalScale);
        foreach (var (command, description) in Plugin.CommandList)
        {
            ImGui.TextColored(ImGuiColors.DalamudYellow, command);
            ImGui.TextWrapped(description);
            ImGui.Spacing();
        }

        ImGui.TextDisabled("/nekobox works in place of /nb.");
    }

    private void DrawLobby(LobbyState state)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.Text($"Code: {JoinCode.Format(state.Code)}");
        SameLineIfRoom("Copy");
        if (ImGui.Button("Copy"))
        {
            ImGui.SetClipboardText(JoinCode.Format(state.Code));
        }

        var leaveLabel = state.IsHost ? "Close lobby" : "Leave";
        SameLineIfRoom(leaveLabel);
        if (ImGui.Button(leaveLabel))
        {
            lobby.Leave();
        }

        DrawMenu();

        if (lobby.Status == LobbyStatus.Reconnecting)
        {
            ImGui.TextColored(ImGuiColors.DalamudYellow, "Reconnecting...");
        }

        if (!state.IsApproved)
        {
            ImGui.TextWrapped("Waiting for the host to let you in.");
            return;
        }

        if (state.IsHost)
        {
            DrawCommandInput();
            DrawPending(state);
        }
        else
        {
            DrawCommandStatus();
        }

        ImGui.Spacing();
        ImGui.Text($"Members ({state.Members.Count}/{Protocol.MaxMembers})");
        ImGui.Separator();
        foreach (var member in state.Members)
        {
            DrawMember(state, member);
        }
    }

    private void DrawCommandInput()
    {
        ImGui.SetNextItemWidth(-60 * ImGuiHelpers.GlobalScale);
        var submitted = ImGui.InputTextWithHint(
            "##command", "/p hello", ref commandInput, CommandText.MaxBytes, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();

        var command = CommandText.Normalize(commandInput);
        using (ImRaii.Disabled(command is null))
        {
            submitted |= ImGui.Button("Send");
        }

        if (submitted && command is not null)
        {
            plugin.Send(command);
            commandInput = "";
        }
    }

    private void DrawCommandStatus()
    {
        var configuration = plugin.Configuration;
        ImGui.TextWrapped(
            !configuration.RunHostCommands ? "Commands from the host are ignored. Turn them on in Settings."
            : configuration.AllowAnyCommand ? "The host can run any command on this character."
            : "The host can run the commands on your allowed list.");
    }

    private void DrawPending(LobbyState state)
    {
        if (state.Pending.Count == 0)
        {
            return;
        }

        ImGui.Spacing();
        ImGui.Text("Waiting for approval");
        ImGui.Separator();
        foreach (var member in state.Pending)
        {
            using var id = ImRaii.PushId(member.Id);
            using var disabled = ImRaii.Disabled(lobby.IsBusy);
            if (ImGui.SmallButton("Approve"))
            {
                lobby.Approve(member.Id);
            }

            SameLineIfRoom("Decline");
            if (ImGui.SmallButton("Decline"))
            {
                lobby.Remove(member.Id);
            }

            var name = $"{member.Name} @ {member.World}";
            SameLineIfRoom(name);
            ImGui.TextWrapped(name);
        }
    }

    private void DrawMember(LobbyState state, LobbyMember member)
    {
        using var id = ImRaii.PushId(member.Id);
        var notes = (member.IsHost ? " (host)" : "") + (member.Id == state.SelfId ? " (you)" : "") + (member.IsOnline ? "" : " (offline)");
        var name = $"{member.Name} @ {member.World}{notes}";
        if (state.IsHost && !member.IsHost)
        {
            using (ImRaii.Disabled(lobby.IsBusy))
            {
                if (ImGui.SmallButton("Remove"))
                {
                    lobby.Remove(member.Id);
                }
            }

            SameLineIfRoom(name);
        }

        ImGui.TextWrapped(name);
    }

    /// <summary>Puts the next item on this line, or on a new one if the window is too narrow for it.</summary>
    private static void SameLineIfRoom(string label)
    {
        ImGui.SameLine();
        var width = ImGui.CalcTextSize(label).X + (ImGui.GetStyle().FramePadding.X * 2);
        if (ImGui.GetContentRegionAvail().X < width)
        {
            ImGui.NewLine();
        }
    }
}
