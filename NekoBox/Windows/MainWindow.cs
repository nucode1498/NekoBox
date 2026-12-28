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
    private readonly Plugin plugin;
    private readonly LobbyClient lobby;
    private string codeInput = "";
    private string commandInput = "";

    public MainWindow(Plugin plugin) : base("NekoBox###NekoBoxMain")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(375, 330),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        this.plugin = plugin;
        lobby = plugin.Lobby;
    }

    public override void Draw()
    {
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
            ImGui.SameLine();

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

        ImGui.SameLine();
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

        ImGui.TextDisabled("/nekobox works in place of /nbx.");
    }

    private void DrawLobby(LobbyState state)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.Text($"Code: {JoinCode.Format(state.Code)}");
        ImGui.SameLine();
        if (ImGui.Button("Copy"))
        {
            ImGui.SetClipboardText(JoinCode.Format(state.Code));
        }

        ImGui.SameLine();
        if (ImGui.Button(state.IsHost ? "Close lobby" : "Leave"))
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
            _ = lobby.SendCommand(command);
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

            ImGui.SameLine();
            if (ImGui.SmallButton("Decline"))
            {
                lobby.Remove(member.Id);
            }

            ImGui.SameLine();
            ImGui.Text($"{member.Name} @ {member.World}");
        }
    }

    private void DrawMember(LobbyState state, LobbyMember member)
    {
        using var id = ImRaii.PushId(member.Id);
        if (state.IsHost && !member.IsHost)
        {
            using (ImRaii.Disabled(lobby.IsBusy))
            {
                if (ImGui.SmallButton("Remove"))
                {
                    lobby.Remove(member.Id);
                }
            }

            ImGui.SameLine();
        }

        var notes = (member.IsHost ? " (host)" : "") + (member.Id == state.SelfId ? " (you)" : "") + (member.IsOnline ? "" : " (offline)");
        ImGui.Text($"{member.Name} @ {member.World}{notes}");
    }
}
