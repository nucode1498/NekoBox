using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace NekoBox;

public enum AggroType
{
    Sight,
    Sound,
    Proximity
}

/// <summary>What a mob notices, which can differ by territory.</summary>
public sealed record MobAggro(AggroType Type, Dictionary<uint, AggroType> ByTerritory)
{
    public AggroType In(uint territory) => ByTerritory.GetValueOrDefault(territory, Type);
}

/// <summary>
/// Reads Palantir's list of what each mob notices, so that the areas match the ones it draws. It offers no call for this, so an
/// update of Palantir can break it. Everything is copied, because holding on to its objects would keep it from unloading.
/// </summary>
internal static class PalantirMobs
{
    /// <summary>By name id. Empty if Palantir has not filled its list yet. Throws if it has changed.</summary>
    public static Dictionary<uint, MobAggro> Read()
    {
        var mobs = new Dictionary<uint, MobAggro>();
        foreach (var assembly in AssemblyLoadContext.All.SelectMany(context => context.Assemblies)
            .Where(assembly => assembly.GetName().Name == "Palantir"))
        {
            var list = assembly.GetType("Palantir.MobInformation.MobDatabase", true)!
                .GetField("MobInformation", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as IDictionary
                ?? throw new MissingFieldException("Palantir's list of mobs is not where it was.");
            foreach (DictionaryEntry entry in list)
            {
                var territories = new Dictionary<uint, AggroType>();
                foreach (var floor in (IEnumerable)Get(entry.Value!, "FloorAgro"))
                {
                    territories[(uint)Get(floor, "TerritoryId")] = TypeOf(floor);
                }

                mobs[(uint)entry.Key] = new MobAggro(TypeOf(entry.Value!), territories);
            }
        }

        return mobs;
    }

    private static AggroType TypeOf(object mob) => Enum.Parse<AggroType>(Get(mob, "AggroType").ToString()!);

    private static object Get(object from, string property) =>
        from.GetType().GetProperty(property)?.GetValue(from)
        ?? throw new MissingMemberException(from.GetType().FullName, property);
}
