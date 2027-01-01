using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Newtonsoft.Json;

namespace NekoBox;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    public string ServerUrl { get; set; } = "https://nekobox-iwn7.onrender.com";

    /// <summary>Off by default: running a host's commands is something each player opts into.</summary>
    public bool RunHostCommands { get; set; }

    public bool AllowAnyCommand { get; set; }

    /// <summary>Command words only. Whatever follows the word is accepted.</summary>
    // Replace, or loading would append the saved entries to these defaults.
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> AllowedCommands { get; set; } = ["/echo", "/e", "/party", "/p", "/nb", "/autofollow", "/bmrai", "/leaveduty", "/rsr"];

    /// <summary>In yalms. Auto-follow stops moving once this close.</summary>
    // Clamped here too, so that a value saved under an older minimum is raised.
    public float AutoFollowDistance
    {
        get => autoFollowDistance;
        set => autoFollowDistance = Math.Clamp(value, AutoFollow.MinDistance, AutoFollow.MaxDistance);
    }

    private float autoFollowDistance = 2f;

    /// <summary>Whether auto-follow travels to a party member who is in another zone.</summary>
    public bool AutoFollowCrossZone { get; set; } = true;

    /// <summary>Whether auto-follow travels to a party member who is out of sight in the same zone.</summary>
    public bool AutoFollowLongDistance { get; set; } = true;

    /// <summary>The mount auto-follow uses. Zero means Mount Roulette.</summary>
    public uint AutoFollowMountId { get; set; }

    /// <summary>Whether MappingTheRealm's routes keep away from the possible traps Palantir knows of.</summary>
    public bool AvoidTraps { get; set; } = true;

    /// <summary>In yalms. Traps further away than this are left out until the character gets closer.</summary>
    public float TrapRange
    {
        get => trapRange;
        set => trapRange = Math.Clamp(value, TrapAvoidance.MinRange, TrapAvoidance.MaxRange);
    }

    private float trapRange = 50f;

    /// <summary>Whether MappingTheRealm's movement keeps away from mobs in deep dungeons that would notice the character.</summary>
    public bool AvoidMobs { get; set; } = true;

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
