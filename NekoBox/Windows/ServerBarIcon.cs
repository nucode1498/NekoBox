using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Interface.Utility;

namespace NekoBox.Windows;

/// <summary>
/// The cat in the game's server info bar. The bar only holds text, so its entry is a blank one that keeps the
/// space and takes the clicks, and the picture is drawn over it.
/// </summary>
public sealed class ServerBarIcon : IDisposable
{
    /// <summary>Before the game's own HUD scaling.</summary>
    private const float Size = 20f;

    private readonly IDtrBarEntry entry;

    public ServerBarIcon(Action onClick)
    {
        entry = Plugin.DtrBar.Get("NekoBox", " ");
        entry.MinimumWidth = (ushort)Size;
        entry.Tooltip = "NekoBox";
        entry.OnClick = _ => onClick();
    }

    public void Dispose() => entry.Remove();

    public void Draw()
    {
        // Hidden entries report no bounds, but one in a hidden bar still does.
        var bar = Plugin.GameGui.GetAddonByName("_DTR");
        var (min, max) = entry.ScreenBounds;
        if (bar.IsNull || !bar.IsVisible || max.X <= min.X)
        {
            return;
        }

        // A small copy of cat.png, as scaling the full one down this far while drawing looks jagged.
        var image = Plugin.TextureProvider.GetFromManifestResource(typeof(Plugin).Assembly, "cat-small.png").GetWrapOrDefault();
        if (image is null)
        {
            return;
        }

        // The position includes the HUD scale, but the width and height do not.
        var area = (max - min) * bar.Scale;
        var size = new Vector2(Size * bar.Scale);
        var start = ImGuiHelpers.MainViewport.Pos + min + ((area - size) / 2);
        ImGui.GetBackgroundDrawList(ImGuiHelpers.MainViewport).AddImage(image.Handle, start, start + size);
    }
}
