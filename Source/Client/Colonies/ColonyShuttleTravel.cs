using System.Collections.Generic;
using System.Linq;
using System.Xml;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// A shuttle belongs to a transport ship, which is saved with the world and not with the shuttle. When a shuttle goes to
/// another player, its ship goes along and becomes a part of their world.
/// </summary>
public static class ColonyShuttleTravel
{
    private const string Ships = "travelShips";

    private static List<TransportShip> ShipsOf(IEnumerable<Thing> things)
    {
        var ships = new List<TransportShip>();
        var held = new List<Thing>();

        foreach (var thing in things)
        {
            held.Clear();
            if (thing is IThingHolder holder)
                ThingOwnerUtility.GetAllThingsRecursively(holder, held);
            held.Add(thing);

            foreach (var ship in held.Select(t => t.TryGetComp<CompShuttle>()?.shipParent))
                if (ship != null && !ships.Contains(ship))
                    ships.Add(ship);
        }

        return ships;
    }

    /// Writes into the current node
    public static void Write(Thing thing)
    {
        var ships = ShipsOf([thing]);
        if (ships.Count > 0)
            Scribe_Collections.Look(ref ships, true, Ships, LookMode.Deep);
    }

    /// The things have left this world, to be called before they're destroyed
    public static void Forget(IEnumerable<Thing> things)
    {
        foreach (var ship in ShipsOf(things))
            if (Find.TransportShipManager.ships.Contains(ship))
                Find.TransportShipManager.DeregisterShipObject(ship);
    }

    /// A ship could still be known here from an earlier flight. Only to be called from commands, so that it's reproducible.
    public static void AssignNewIds(XmlDocument doc)
    {
        if (doc.DocumentElement![Ships] is not { } ships) return;

        foreach (var ship in ships.ChildNodes.OfType<XmlElement>().ToList())
        {
            foreach (var job in ship.SelectNodes(".//*[loadID]")!.OfType<XmlElement>().ToList())
                AssignNewId(doc, job, "ShipJob_", Find.UniqueIDsManager.GetNextShipJobID());
            AssignNewId(doc, ship, "TransportShip_", Find.UniqueIDsManager.GetNextTransportShipID());
        }
    }

    private static void AssignNewId(XmlDocument doc, XmlElement element, string prefix, int id)
    {
        // Zero isn't written
        var node = element["loadID"] ?? (XmlElement)element.AppendChild(doc.CreateElement("loadID"))!;
        var old = prefix + (node.InnerText == "" ? "0" : node.InnerText);
        node.InnerText = id.ToString();

        foreach (var reference in doc.SelectNodes("//*[not(*)]")!.Cast<XmlNode>().Where(n => n.InnerText == old).ToList())
            reference.InnerText = prefix + id;
    }

    /// Only while loading, with the document's root as the current node
    public static List<TransportShip> Read()
    {
        List<TransportShip> ships = null;
        if (Scribe.loader.curXmlParent[Ships] != null)
            Scribe_Collections.Look(ref ships, true, Ships, LookMode.Deep);
        return ships;
    }

    public static void Register(List<TransportShip> ships)
    {
        if (ships == null) return;
        foreach (var ship in ships)
            if (ship is { shipThing: not null, Disposed: false } && !Find.TransportShipManager.ships.Contains(ship))
                Find.TransportShipManager.RegisterShipObject(ship);
    }
}

/// Visitors travel without their queued jobs, but the game relies on the queue itself. This also repairs saved pawns.
[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.ExposeData))]
static class JobQueueAlwaysExists
{
    static void Postfix(Pawn_JobTracker __instance)
    {
        if (Scribe.mode != LoadSaveMode.Saving)
            __instance.jobQueue ??= new JobQueue();
    }
}
