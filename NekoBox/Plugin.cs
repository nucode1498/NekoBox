using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Command;
using Dalamud.Game.Text;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using NekoBox.Common;
using NekoBox.Lobby;
using NekoBox.Windows;

namespace NekoBox;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IPartyList PartyList { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static IDtrBar DtrBar { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;

    private const string CommandName = "/nekobox";
    private const string CommandAlias = "/nb";
    /// <summary>Shown by the Commands button. Keep in step with <see cref="OnCommand"/>.</summary>
    internal static readonly (string Command, string Description)[] CommandList =
    [
        ("/nb", "Open or close this window."),
        ("/nb s <command>", "Send a command to every other member, such as /nb s /p hello. Host only."),
        ("/nb wait <seconds>", $"Wait before sending the next command, such as /nb wait 2.2. Up to {MaxWaitSeconds} seconds. Host only."),
        ("/nb autofollow <name>", "Follow a party member, such as /nb autofollow First Last. Needs MappingTheRealm."),
        ("/nb autofollow target", "Follow the player you have targeted."),
        ("/nb autofollow off", "Stop following."),
    ];

    private const double MaxWaitSeconds = 60;
    private const string Usage = "Use /nekobox to open the window, /nekobox s <command> to send a command, /nekobox wait <seconds> to delay the next one, or /nekobox autofollow <name> to follow a player.";
    private const string HostOnly = "Only the host of a lobby can do that.";

    public Configuration Configuration { get; init; }
    public LobbyClient Lobby { get; init; }

    private readonly WindowSystem windowSystem = new("NekoBox");
    private readonly CommandRunner commandRunner;
    private readonly TrapAvoidance trapAvoidance;
    private readonly MobAvoidance mobAvoidance;
    private readonly AutoFollow autoFollow;
    private readonly LocationSharing locationSharing;
    private readonly ConfigWindow configWindow;
    private readonly MainWindow mainWindow;
    private readonly ServerBarIcon serverBarIcon;
    private readonly bool ownsAlias;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Lobby = new LobbyClient((ex, message) => Log.Error(ex, message));
        commandRunner = new CommandRunner(Configuration, Lobby);
        Lobby.OnSent += OnSent;
        // Before auto-follow, so that its paths use the latest traps and mobs.
        trapAvoidance = new TrapAvoidance(Configuration);
        mobAvoidance = new MobAvoidance(Configuration, trapAvoidance);
        autoFollow = new AutoFollow(Configuration, Lobby, trapAvoidance, mobAvoidance);
        locationSharing = new LocationSharing(Lobby);

        configWindow = new ConfigWindow(Configuration);
        mainWindow = new MainWindow(this);
        windowSystem.AddWindow(configWindow);
        windowSystem.AddWindow(mainWindow);
        serverBarIcon = new ServerBarIcon(ToggleMainUi);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the NekoBox lobby window.\n/nekobox s <command> → Send a command to every lobby member, such as /nekobox s /p hello\n/nekobox wait <seconds> → Wait before sending the next command, such as /nekobox wait 2.2\n/nekobox autofollow <name> → Follow a party member. Use target for your current target, or off to stop."
        });

        // Another plugin may already use the short name. Only remove it later if it is ours.
        ownsAlias = CommandManager.AddHandler(CommandAlias, new CommandInfo(OnCommand)
        {
            HelpMessage = $"Short for {CommandName}."
        });
        if (!ownsAlias)
        {
            Log.Warning($"{CommandAlias} is taken by another plugin. Use {CommandName} instead.");
        }

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.Draw += serverBarIcon.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        ClientState.Logout += OnLogout;
    }

    public void Dispose()
    {
        ClientState.Logout -= OnLogout;
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.Draw -= serverBarIcon.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        CommandManager.RemoveHandler(CommandName);
        if (ownsAlias)
        {
            CommandManager.RemoveHandler(CommandAlias);
        }

        windowSystem.RemoveAllWindows();
        serverBarIcon.Dispose();

        Lobby.OnSent -= OnSent;
        commandRunner.Dispose();
        autoFollow.Dispose();
        mobAvoidance.Dispose();
        trapAvoidance.Dispose();
        locationSharing.Dispose();
        Lobby.Dispose();
    }

    /// <summary>Null when no character is logged in.</summary>
    public static MemberInfo? CurrentCharacter() =>
        PlayerState.IsLoaded && PlayerState.HomeWorld.IsValid
            ? new MemberInfo(PlayerState.CharacterName, PlayerState.HomeWorld.Value.Name.ToString())
            : null;

    public void ToggleConfigUi() => configWindow.Toggle();
    public void ToggleMainUi() => mainWindow.Toggle();

    private void OnCommand(string command, string args)
    {
        var parts = args.Trim().Split(' ', 2);
        if (parts[0].Length == 0)
        {
            ToggleMainUi();
        }
        else if (parts[0].Equals("s", StringComparison.OrdinalIgnoreCase))
        {
            SendToMembers(parts.Length > 1 ? parts[1] : "");
        }
        else if (parts[0].Equals("wait", StringComparison.OrdinalIgnoreCase))
        {
            WaitBeforeNext(parts.Length > 1 ? parts[1] : "");
        }
        else if (parts[0].Equals("autofollow", StringComparison.OrdinalIgnoreCase))
        {
            Follow(parts.Length > 1 ? parts[1].Trim() : "");
        }
        else
        {
            ChatGui.PrintError(Usage, "NekoBox");
        }
    }

    private void Follow(string target)
    {
        // A character's name is always two words, so neither keyword can be mistaken for one.
        if (target.Length == 0 || target.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            PrintEcho(autoFollow.Stop() ? "Stopped following." : "Not following anyone.");
        }
        else if (!target.Equals("target", StringComparison.OrdinalIgnoreCase))
        {
            autoFollow.Start(target);
        }
        else if (TargetManager.Target is IPlayerCharacter selected
            && selected.GameObjectId != ObjectTable.LocalPlayer?.GameObjectId
            && selected.HomeWorld.IsValid)
        {
            // By name, so following carries on after the selection changes.
            autoFollow.Start($"{selected.Name.TextValue}@{selected.HomeWorld.Value.Name}");
        }
        else
        {
            ChatGui.PrintError("Target another player first.", "NekoBox");
        }
    }

    private void SendToMembers(string text)
    {
        if (CommandText.Normalize(text) is not { } command)
        {
            ChatGui.PrintError(Usage, "NekoBox");
        }
        else if (Lobby.State is not { IsHost: true })
        {
            ChatGui.PrintError(HostOnly, "NekoBox");
        }
        else
        {
            Send(command);
        }
    }

    private void WaitBeforeNext(string text)
    {
        // Always a decimal point, whatever the PC's language, so that shared macros work for everyone.
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || seconds is not (> 0 and <= MaxWaitSeconds))
        {
            ChatGui.PrintError($"Give a wait of up to {MaxWaitSeconds} seconds, such as /nekobox wait 2.2", "NekoBox");
        }
        else if (Lobby.State is not { IsHost: true })
        {
            ChatGui.PrintError(HostOnly, "NekoBox");
        }
        else
        {
            Lobby.Wait(TimeSpan.FromSeconds(seconds));
        }
    }

    /// <summary>Sends a command to every other member and reports the outcome in chat.</summary>
    public void Send(string command) => _ = SendAndReport(command);

    /// <summary>Shows a line in the echo channel, which only this player sees. Call on the framework thread.</summary>
    internal static void PrintEcho(string text) =>
        ChatGui.Print(new XivChatEntry { Type = XivChatType.Echo, Message = $"[NekoBox] {text}" });

    private void OnSent(string command)
    {
        var count = Lobby.State?.Members.Count(m => !m.IsHost && m.IsOnline) ?? 0;
        Framework.RunOnFrameworkThread(() => PrintEcho(
            count == 0 ? $"Nobody is here to receive: {command}" : $"Sent to {count} {(count == 1 ? "member" : "members")}: {command}"));
    }

    private async Task SendAndReport(string command)
    {
        if (await Lobby.SendCommand(command) is { } error)
        {
            await Framework.RunOnFrameworkThread(() => ChatGui.PrintError($"Not sent: {error}", "NekoBox"));
        }
    }

    private void OnLogout(int type, int code)
    {
        autoFollow.Stop();
        Lobby.Leave();
    }
}
