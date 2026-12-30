using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// Some things on a map only refer to objects which are saved with the world: the pawn of a corpse is a world pawn, and
/// a shuttle belongs to a transport ship. A viewer doesn't have that world, so those objects are sent along.
/// </summary>
public static class ColonyViewExtras
{
    private const string CorpsePawns = "viewCorpsePawns";
    private const string Ships = "viewShips";

    public static readonly string[] Nodes = [CorpsePawns, Ships];

    /// Writes into the current node
    public static void Write(IEnumerable<Thing> things)
    {
        var pawns = new List<Pawn>();
        var ships = new List<TransportShip>();
        var held = new List<Thing>();

        foreach (var thing in things)
        {
            Collect(thing, pawns, ships);

            if (thing is not IThingHolder holder) continue;
            held.Clear();
            ThingOwnerUtility.GetAllThingsRecursively(holder, held);
            foreach (var inner in held)
                Collect(inner, pawns, ships);
        }

        // Dead pawns count as destroyed
        if (pawns.Count > 0)
            Scribe_Collections.Look(ref pawns, true, CorpsePawns, LookMode.Deep);
        if (ships.Count > 0)
            Scribe_Collections.Look(ref ships, true, Ships, LookMode.Deep);
    }

    private static void Collect(Thing thing, List<Pawn> pawns, List<TransportShip> ships)
    {
        if (thing is Corpse { InnerPawn: { } pawn } && !pawns.Contains(pawn))
            pawns.Add(pawn);
        if (thing.TryGetComp<CompShuttle>()?.shipParent is { } ship && !ships.Contains(ship))
            ships.Add(ship);
    }

    /// Only has to be called while loading: this makes them known to what refers to them
    public static void Read()
    {
        List<Pawn> pawns = null;
        List<TransportShip> ships = null;

        if (Scribe.loader.curXmlParent[CorpsePawns] != null)
            Scribe_Collections.Look(ref pawns, true, CorpsePawns, LookMode.Deep);
        if (Scribe.loader.curXmlParent[Ships] != null)
            Scribe_Collections.Look(ref ships, true, Ships, LookMode.Deep);
    }

    /// Without its pawn, a corpse causes errors wherever it's shown. In saved maps the pawn is missing.
    public static bool IsBroken(Thing thing) => thing is Corpse { InnerPawn: null };
}

/// While a pawn is being loaded, its needs are created after its addictions, which already ask for them
[HarmonyPatch(typeof(Hediff_Addiction), nameof(Hediff_Addiction.Need), MethodType.Getter)]
static class AddictionWithoutNeeds
{
    static bool Prefix(Hediff_Addiction __instance, ref Need_Chemical __result)
    {
        if (__instance.pawn?.needs != null) return true;
        __result = null;
        return false;
    }
}
