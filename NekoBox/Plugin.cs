using Dalamud.Game.Command;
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
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/nekobox";

    public Configuration Configuration { get; init; }
    public LobbyClient Lobby { get; init; }

    private readonly WindowSystem windowSystem = new("NekoBox");
    private readonly CommandRunner commandRunner;
    private readonly ConfigWindow configWindow;
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Lobby = new LobbyClient((ex, message) => Log.Error(ex, message));
        commandRunner = new CommandRunner(Configuration, Lobby);

        configWindow = new ConfigWindow(Configuration);
        mainWindow = new MainWindow(this);
        windowSystem.AddWindow(configWindow);
        windowSystem.AddWindow(mainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the NekoBox lobby window."
        });

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        ClientState.Logout += OnLogout;
    }

    public void Dispose()
    {
        ClientState.Logout -= OnLogout;
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        CommandManager.RemoveHandler(CommandName);
        windowSystem.RemoveAllWindows();

        commandRunner.Dispose();
        Lobby.Dispose();
    }

    /// <summary>Null when no character is logged in.</summary>
    public static MemberInfo? CurrentCharacter() =>
        PlayerState.IsLoaded && PlayerState.HomeWorld.IsValid
            ? new MemberInfo(PlayerState.CharacterName, PlayerState.HomeWorld.Value.Name.ToString())
            : null;

    public void ToggleConfigUi() => configWindow.Toggle();
    public void ToggleMainUi() => mainWindow.Toggle();

    private void OnCommand(string command, string args) => ToggleMainUi();

    private void OnLogout(int type, int code) => Lobby.Leave();
}
