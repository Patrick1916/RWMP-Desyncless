using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using HarmonyLib;
using Ionic.Zlib;
using Multiplayer.API;
using Multiplayer.Client.Factions;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Multiplayer.Client.Colonies;

public enum ColonyArrival : byte
{
    Walk,
    DropPods,
    Shuttle
}

/// <summary>
/// Lets pawns go to another player's map. While they're there, only the owner of the map simulates them, and orders
/// given to them are executed by the owner. At home, they stay behind as world pawns, so that everything referring to
/// them remains valid. When they come back, what happened to them is loaded into the same object.
/// </summary>
public static class ColonyVisits
{
    // Pawns are sent inside of commands, which have a size limit
    private const int MaxBatchSize = 55_000;
    private const float ShuttleBoardingRadius = 15f;

    /// Set if the visitors chose where to land. Earlier versions didn't write it.
    private const int CellFlag = 0x80;

    private static List<Pawn> Away => Multiplayer.WorldComp.awayPawns;

    /// References to things which only exist at the other player's can't be resolved, and that's fine
    public static bool LoadingForeign { get; private set; }

    #region Leaving home

    [SyncMethod]
    public static void Enter(Caravan caravan, WorldObject target, int arrival, int cellX, int cellZ, int rotation)
    {
        if (caravan is not { Destroyed: false } || target is not MapParent || !ColonySync.IsForeign(target.Faction) ||
            caravan.Tile != target.Tile)
            return;

        var pawns = caravan.PawnsListForReading.ToList();
        var data = new List<byte[]>();

        foreach (var pawn in pawns)
        {
            var pawnData = WriteForTravel(pawn);
            if (pawnData.Length > MaxBatchSize)
            {
                if (TickPatch.currentExecutingCmdIssuedBySelf)
                    Messages.Message("MpColonyVisitTooMuch".Translate(pawn.LabelShortCap), caravan,
                        MessageTypeDefOf.RejectInput, false);
                return;
            }

            data.Add(pawnData);
        }

        var faction = caravan.Faction;
        var transferId = $"{Find.TickManager.TicksGame}:{caravan.ID}";

        caravan.RemoveAllPawns();
        if (!caravan.Destroyed)
            caravan.Destroy();

        foreach (var pawn in pawns)
        {
            // The receiver has them now
            ColonyShuttleTravel.Forget([pawn]);
            pawn.inventory?.innerContainer.ClearAndDestroyContents();
            pawn.equipment?.DestroyAllEquipment();
            pawn.apparel?.DestroyAll();

            if (!Find.WorldPawns.Contains(pawn))
                Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
            else
                Find.WorldPawns.ForcefullyKeptPawns.Add(pawn);

            if (!Away.Contains(pawn))
                Away.Add(pawn);
        }

        Send(ColonyTransferKind.Visit, target.Faction, transferId, data, (writer, batch) =>
        {
            writer.WriteInt32(target.ID);
            writer.WriteInt32(target.Tile.tileId);
            writer.WriteInt32(target.Tile.layerId);
            writer.WriteByte((byte)(arrival | (cellX >= 0 ? CellFlag : 0)));
            if (cellX >= 0)
            {
                writer.WriteInt32(cellX);
                writer.WriteInt32(cellZ);
                writer.WriteInt32(rotation);
            }
            writer.WriteInt32(batch);
        });

        if (TickPatch.currentExecutingCmdIssuedBySelf && !TickPatch.Simulating)
        {
            Messages.Message("MpColonyVisitLeft".Translate(target.Faction.Name), MessageTypeDefOf.TaskCompletion, false);

            // Not a part of the simulation
            var parent = (MapParent)target;
            OnMainThread.Enqueue(() => ColonyView.Open(parent));
        }
    }

    private static void Send(ColonyTransferKind kind, Faction target, string transferId, List<byte[]> data,
        Action<ByteWriter, int> writeHeader)
    {
        var batches = new List<List<byte[]>>();
        var size = 0;

        foreach (var item in data)
        {
            if (batches.Count == 0 || size + item.Length > MaxBatchSize)
            {
                batches.Add([]);
                size = 0;
            }

            batches[batches.Count - 1].Add(item);
            size += item.Length;
        }

        // Also when replaying, see ColonyTransfers.GiveGoods
        for (int i = 0; i < batches.Count; i++)
        {
            var writer = new ByteWriter();
            writeHeader(writer, i);
            writer.WriteInt32(batches[i].Count);
            foreach (var item in batches[i])
                writer.WritePrefixedBytes(item);

            Multiplayer.Client.SendFragmented(new ClientColonyTransferPacket
            {
                transferId = $"{kind}:{transferId}:{i}",
                kind = kind,
                targetFactionId = target.loadID,
                data = writer.ToArray()
            }.Serialize());
        }
    }

    private static List<byte[]> ReadItems(ByteReader reader)
    {
        var items = new List<byte[]>();
        var count = reader.ReadInt32();
        for (int i = 0; i < count; i++)
            items.Add(reader.ReadPrefixedBytes());
        return items;
    }

    /// Compressed xml, without what only makes sense in the world the thing is from
    private static byte[] WriteForTravel(Thing thing)
    {
        var doc = ScribeUtil.LoadDocument(ScribeUtil.WriteExposable(thing, beforeElement: () => ColonyShuttleTravel.Write(thing)));
        var node = doc.DocumentElement!["root"]!;

        if (thing is Pawn)
        {
            foreach (var path in new[] { "social/directRelations", "ideo", "ownership", "jobs/curJob", "jobs/curDriver", "jobs/jobQueue", "mindState/duty" })
                if (node.SelectSingleNode(path) is XmlElement element)
                {
                    if (path.StartsWith("jobs") || path.EndsWith("duty"))
                        element.ParentNode!.RemoveChild(element);
                    else
                        element.InnerXml = "";
                }

            foreach (var memory in node.SelectNodes("needs//memories/li[otherPawn and otherPawn != 'null']")!.Cast<XmlNode>().ToList())
                memory.ParentNode!.RemoveChild(memory);
        }

        // Policies are different ones everywhere, the default is used instead
        foreach (var reference in node.SelectNodes(".//*[not(*)]")!.Cast<XmlNode>().ToList())
            if (IsPolicy(reference.InnerText))
                reference.InnerText = "null";

        return GZipStream.CompressBuffer(ScribeUtil.XmlToByteArray(doc.DocumentElement));
    }

    private static bool IsPolicy(string loadId) =>
        loadId.StartsWith("ApparelPolicy_") || loadId.StartsWith("DrugPolicy_") ||
        loadId.StartsWith("FoodPolicy_") || loadId.StartsWith("ReadingPolicy_");

    private static Thing Read(byte[] data)
    {
        LoadingForeign = true;
        try
        {
            var doc = ScribeUtil.LoadDocument(GZipStream.UncompressBuffer(data));
            ColonyShuttleTravel.AssignNewIds(doc);

            List<TransportShip> ships = null;
            var thing = ScribeUtil.ReadExposable<Thing>(ScribeUtil.XmlToByteArray(doc.DocumentElement),
                _ => ships = ColonyShuttleTravel.Read());
            ColonyShuttleTravel.Register(ships);
            if (thing != null)
                thing.mapIndexOrState = -1;
            return thing;
        }
        catch (Exception e)
        {
            Log.Error($"Multiplayer: couldn't read a visitor or their belongings: {e}");
            return null;
        }
        finally
        {
            LoadingForeign = false;
        }
    }

    #endregion

    #region At the other player's

    /// Executed as a command by the owner of the map
    public static void ReceiveVisit(ByteReader reader, string sender, int senderFactionId, Faction owner)
    {
        var targetId = reader.ReadInt32();
        var tile = new PlanetTile(reader.ReadInt32(), reader.ReadInt32());
        var arrivalData = reader.ReadByte();
        var arrival = (ColonyArrival)(arrivalData & ~CellFlag);
        var cell = IntVec3.Invalid;
        Rot4? rotation = null;
        if ((arrivalData & CellFlag) != 0)
        {
            cell = new IntVec3(reader.ReadInt32(), 0, reader.ReadInt32());
            rotation = new Rot4(reader.ReadInt32());
        }

        var batch = reader.ReadInt32();
        var items = ReadItems(reader);

        var visitors = Find.FactionManager.GetById(senderFactionId);
        var map = ColonySync.FindSharedMap(targetId);

        if (visitors == null || map == null)
        {
            // Closed in the meantime
            if (visitors != null)
                SendHome(items, visitors, tile, $"{Find.TickManager.TicksGame}:rejected{targetId}:{batch}");
            else
                Log.Error($"Multiplayer: visitors of the unknown player {sender} were lost");
            return;
        }

        var things = items.Select(Read).Where(t => t != null).ToList();
        var pawns = things.OfType<Pawn>().ToList();
        if (pawns.Count == 0) return;

        map.AsyncTime().PreContext();
        map.PushFaction(owner, force: true);

        try
        {
            var hostile = visitors.HostileTo(owner);
            var near = map.mapPawns.SpawnedPawnsInFaction(visitors).FirstOrDefault() is { } earlier && batch > 0
                ? earlier.Position
                : IntVec3.Invalid;

            var shuttle = TakeShuttle(pawns);
            if (shuttle != null)
            {
                var info = new ActiveTransporterInfo();
                info.SetShuttle(shuttle);
                foreach (var pawn in pawns)
                    info.innerContainer.TryAdd(pawn);

                // Something could have been built there since it was chosen
                if (cell.InBounds(map) &&
                    RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(cell, map, shuttle.def, rotation).Accepted)
                {
                    near = cell;
                }
                else
                {
                    near = DropCellFinder.GetBestShuttleLandingSpot(map, visitors);
                    rotation = null;
                }

                TransportersArrivalActionUtility.DropShuttle(info, map, near, rotation, visitors);
            }
            else if (arrival != ColonyArrival.Walk)
            {
                if (cell.InBounds(map))
                    near = cell;
                if (!near.IsValid)
                    near = hostile
                        ? CaravanEnterMapUtility.FindNearEdgeCell(map, null)
                        : DropCellFinder.TradeDropSpot(map);
                DropPodUtility.DropThingsNear(near, map, pawns, canRoofPunch: false, forbid: false, faction: visitors);
            }
            else
            {
                if (!near.IsValid)
                    near = CaravanEnterMapUtility.FindNearEdgeCell(map, null);
                foreach (var pawn in pawns)
                    GenSpawn.Spawn(pawn, CellFinder.RandomSpawnCellForPawnNear(near, map, 4), map, Rot4.Random);
            }

            foreach (var pawn in pawns)
            {
                ColonyView.FixIdeo(pawn);

                // They wait for orders instead of starting to work here
                if (pawn is { Spawned: true, drafter: not null, Downed: false, IsMutant: false } && pawn.RaceProps.Humanlike)
                    pawn.drafter.Drafted = true;
            }

            if (batch == 0)
                Find.LetterStack.ReceiveLetter(
                    (hostile ? "MpColonyAttackLabel" : "MpColonyVisitLabel").Translate(visitors.Name),
                    (hostile ? "MpColonyAttack" : "MpColonyVisit").Translate(
                        visitors.Name, pawns.Select(p => $"  - {p.LabelCap}").ToLineList()),
                    hostile ? LetterDefOf.ThreatBig : LetterDefOf.NeutralEvent,
                    new LookTargets(near, map)
                );
        }
        finally
        {
            map.PopFaction();
            map.AsyncTime().PostContext();
        }
    }

    /// Caravans carry their shuttle in somebody's inventory
    private static Thing TakeShuttle(List<Pawn> pawns)
    {
        foreach (var pawn in pawns)
            if (pawn.inventory?.innerContainer.FirstOrDefault(t => t is Building_PassengerShuttle) is { } shuttle)
            {
                pawn.inventory.innerContainer.Remove(shuttle);
                return shuttle;
            }

        return null;
    }

    [SyncMethod]
    public static void Leave(Pawn pawn)
    {
        if (pawn is not { Spawned: true, Downed: false } || !ColonySync.IsForeign(pawn.Faction)) return;

        if (!RCellFinder.TryFindBestExitSpot(pawn, out var spot))
        {
            Log.Warning($"Multiplayer: {pawn} can't reach the edge of the map");
            return;
        }

        var job = JobMaker.MakeJob(JobDefOf.Goto, spot);
        job.exitMapOnArrival = true;
        pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc);
    }

    [SyncMethod]
    public static void TakeOff(Building shuttle)
    {
        if (shuttle is not Building_PassengerShuttle { Spawned: true } || !ColonySync.IsForeign(shuttle.Faction)) return;

        var map = shuttle.Map;
        var visitors = shuttle.Faction;
        var pawns = map.mapPawns.SpawnedPawnsInFaction(visitors)
            .Where(p => p.HostFaction == null && p.Position.InHorDistOf(shuttle.Position, ShuttleBoardingRadius))
            .ToList();

        var loaded = shuttle.TryGetComp<CompTransporter>()?.innerContainer;
        var cargo = loaded?.ToList() ?? [];
        if (pawns.Count + cargo.OfType<Pawn>().Count() == 0) return;

        foreach (var thing in cargo)
            loaded.Remove(thing);

        // Still spawned while it's written, otherwise its transport ship would contain a second copy of it
        SendHome(pawns.Concat(cargo).Append(shuttle).ToList(), visitors, map);
    }

    private static void SendHome(List<Thing> things, Faction visitors, Map map)
    {
        var data = new List<byte[]>();
        foreach (var thing in things)
        {
            if (thing is Pawn { carryTracker.CarriedThing: { } carried } carrier)
            {
                if (carried is Pawn && thing.Spawned)
                    carrier.carryTracker.TryDropCarriedThing(thing.Position, ThingPlaceMode.Near, out _);
                else
                    carrier.carryTracker.innerContainer.TryTransferToContainer(carried, carrier.inventory.innerContainer);
            }

            data.Add(WriteForTravel(thing));
        }

        SendHome(data, visitors, map.Tile, $"{Find.TickManager.TicksGame}:{things[0].thingIDNumber}");
        ColonyShuttleTravel.Forget(things);

        foreach (var thing in things)
        {
            if (thing.Spawned)
                thing.DeSpawn();
            if (!thing.Destroyed)
                thing.Destroy();
        }
    }

    private static void SendHome(List<byte[]> data, Faction visitors, PlanetTile tile, string transferId) =>
        Send(ColonyTransferKind.Return, visitors, transferId, data, (writer, _) =>
        {
            writer.WriteInt32(tile.tileId);
            writer.WriteInt32(tile.layerId);
        });

    /// Pawns leaving over the edge of the map
    public static bool TryExit(Pawn pawn)
    {
        if (!ColonySync.IsForeign(pawn.Faction) || !pawn.Spawned) return false;
        SendHome([pawn], pawn.Faction, pawn.Map);
        return true;
    }

    /// The map is about to be removed
    public static void SendEverybodyHome(Map map)
    {
        foreach (var group in map.mapPawns.AllPawnsSpawned.Where(p => ColonySync.IsForeign(p.Faction)).GroupBy(p => p.Faction).ToList())
        {
            var things = group.Cast<Thing>().ToList();
            things.AddRange(map.listerThings.AllThings.Where(t => t is Building_PassengerShuttle && t.Faction == group.Key));
            SendHome(things, group.Key, map);
        }
    }

    public static void OnLost(Pawn pawn, Faction visitors, Faction joined)
    {
        var writer = new ByteWriter();
        writer.WriteString(pawn.ThingID);
        writer.WriteInt32(joined?.loadID ?? -1);

        Multiplayer.Client.SendFragmented(new ClientColonyTransferPacket
        {
            transferId = $"{ColonyTransferKind.Lost}:{Find.TickManager.TicksGame}:{pawn.thingIDNumber}",
            kind = ColonyTransferKind.Lost,
            targetFactionId = visitors.loadID,
            data = writer.ToArray()
        }.Serialize());
    }

    #endregion

    #region Calling them back

    /// Works without seeing the map they're on
    [SyncMethod]
    public static void Recall(Faction owner)
    {
        if (!ColonySync.IsForeign(owner) || Away.Count == 0) return;

        Multiplayer.Client.SendFragmented(new ClientColonyTransferPacket
        {
            transferId = $"{ColonyTransferKind.Recall}:{Find.TickManager.TicksGame}:{owner.loadID}",
            kind = ColonyTransferKind.Recall,
            targetFactionId = owner.loadID,
            data = []
        }.Serialize());

        if (TickPatch.currentExecutingCmdIssuedBySelf)
            Messages.Message("MpColonyRecalled".Translate(), MessageTypeDefOf.TaskCompletion, false);
    }

    /// Executed as a command by the owner of the map
    public static void ReceiveRecall(int visitorsFactionId)
    {
        if (Find.FactionManager.GetById(visitorsFactionId) is not { } visitors || !ColonySync.IsForeign(visitors)) return;

        foreach (var map in Find.Maps.ToList())
        {
            map.AsyncTime().PreContext();
            map.PushFaction(visitors, force: true);
            try
            {
                foreach (var shuttle in map.listerThings.AllThings.OfType<Building_PassengerShuttle>().Where(s => s.Faction == visitors).ToList())
                    TakeOff(shuttle);
                foreach (var pawn in map.mapPawns.SpawnedPawnsInFaction(visitors).ToList())
                    Leave(pawn);
            }
            finally
            {
                map.PopFaction();
                map.AsyncTime().PostContext();
            }
        }
    }

    #endregion

    #region Back at home

    /// Executed as a command
    public static void ReceiveReturn(ByteReader reader, Faction faction)
    {
        var tile = new PlanetTile(reader.ReadInt32(), reader.ReadInt32());
        var pawns = new List<Pawn>();
        var things = new List<Thing>();

        foreach (var data in ReadItems(reader))
        {
            var doc = ScribeUtil.LoadDocument(GZipStream.UncompressBuffer(data));
            var id = doc.DocumentElement!["root"]?["id"]?.InnerText;

            if (Away.FirstOrDefault(p => p.ThingID == id) is { } original)
            {
                Restore(original, doc);
                Release(original);
                pawns.Add(original);
            }
            else if (Read(data) is { } thing)
            {
                if (thing is Pawn pawn)
                    pawns.Add(pawn);
                else
                    things.Add(thing);
            }
        }

        var caravan = Find.WorldObjects.Caravans.FirstOrDefault(c => c.Faction == faction && c.Tile == tile);
        if (caravan == null && pawns.Count > 0)
        {
            caravan = CaravanMaker.MakeCaravan(pawns, faction, tile, true);
            Find.LetterStack.ReceiveLetter("MpColonyReturnedLabel".Translate(), "MpColonyReturned".Translate(),
                LetterDefOf.NeutralEvent, new LookTargets(caravan));
        }
        else if (caravan != null)
        {
            foreach (var pawn in pawns)
            {
                caravan.AddPawn(pawn, true);
                if (!Find.WorldPawns.Contains(pawn))
                    Find.WorldPawns.PassToWorld(pawn);
            }
        }

        foreach (var pawn in pawns)
            if (!pawn.Dead)
                ColonyPawnSafety.KeepInWorld(pawn);

        if (caravan != null)
            foreach (var thing in things)
                caravan.AddPawnOrItem(thing, false);
        else if (things.Count > 0)
            Log.Error("Multiplayer: nobody was there to take what came back from a visit");
    }

    private static void Release(Pawn pawn)
    {
        Away.Remove(pawn);
        Find.WorldPawns.ForcefullyKeptPawns.Remove(pawn);
    }

    /// Loads the returning pawn's state into the pawn which stayed behind, so that everybody still knows them
    private static void Restore(Pawn pawn, XmlDocument doc)
    {
        var node = doc.DocumentElement!["root"]!;
        var ownNode = ScribeUtil.LoadDocument(ScribeUtil.WriteExposable(pawn)).DocumentElement!["root"]!;

        foreach (var path in new[] { "social", "ideo", "ownership", "needs/needs/li/thoughts", "outfits", "drugs", "foodRestriction", "reading" })
            if (node.SelectSingleNode(path) is { } changed && ownNode.SelectSingleNode(path) is { } own)
                changed.ParentNode!.ReplaceChild(doc.ImportNode(own, true), changed);

        var refs = ScribeUtil.sharedCrossRefs;
        var temporary = Find.WorldPawns.AllPawnsAliveOrDead
            .Where(p => !refs.allObjectsByLoadID.ContainsKey(p.GetUniqueLoadID()))
            .ToList();

        ColonyShuttleTravel.AssignNewIds(doc);

        LoadingForeign = true;
        try
        {
            foreach (var worldPawn in temporary)
                refs.RegisterLoaded(worldPawn);

            ScribeUtil.loading = true;
            ScribeUtil.InitFromXmlDoc(doc);
            ScribeUtil.SupplyCrossRefs();

            var ships = ColonyShuttleTravel.Read();

            var loader = Scribe.loader;
            loader.curXmlParent = node;
            loader.curParent = pawn;
            loader.curPathRelToParent = null;

            pawn.ExposeData();
            loader.crossRefs.RegisterForCrossRefResolve(pawn);
            loader.initer.RegisterForPostLoadInit(pawn);

            ScribeUtil.FinalizeLoading();
            ColonyShuttleTravel.Register(ships);
        }
        catch (Exception e)
        {
            Log.Error($"Multiplayer: couldn't fully restore {pawn} after a visit: {e}");
            ScribeUtil.loading = false;
            Scribe.loader.ForceStop();
        }
        finally
        {
            LoadingForeign = false;
            foreach (var worldPawn in temporary)
                refs.Unregister(worldPawn);
        }

        pawn.mapIndexOrState = -1;
        pawn.Drawer.renderer.SetAllGraphicsDirty();
    }

    /// Executed as a command
    public static void ReceiveLost(ByteReader reader)
    {
        var id = reader.ReadString();
        var joinedId = reader.ReadInt32();

        if (Away.FirstOrDefault(p => p.ThingID == id) is not { } pawn) return;
        Release(pawn);

        if (joinedId != -1 && Find.FactionManager.GetById(joinedId) is { } joined)
        {
            pawn.SetFaction(joined);
            Find.LetterStack.ReceiveLetter("MpColonyLostLabel".Translate(pawn.LabelShortCap),
                "MpColonyJoinedOther".Translate(pawn.LabelShortCap, joined.Name), LetterDefOf.NegativeEvent);
        }
        else
        {
            pawn.Kill(null);
            Find.LetterStack.ReceiveLetter("MpColonyLostLabel".Translate(pawn.LabelShortCap),
                "MpColonyDied".Translate(pawn.LabelShortCap), LetterDefOf.NegativeEvent);
        }
    }

    #endregion

    public static IEnumerable<Gizmo> CaravanGizmos(MapParent target, Caravan caravan)
    {
        var hostile = target.Faction.HostileTo(caravan.Faction);
        var command = new Command_Action
        {
            defaultLabel = (hostile ? "MpColonyAttackCommand" : "MpColonyVisitCommand").Translate(),
            defaultDesc = "MpColonyVisitCommandDesc".Translate(target.Faction.Name),
            icon = hostile ? Settlement.AttackCommand : MapParent.ShowMapCommand,
            action = () => Enter(caravan, target, (int)ColonyArrival.Walk, -1, -1, 0)
        };

        if (!ColonySync.IsOnline(target.Faction))
            command.Disable("MpColonyOffline".Translate(target.Faction.Name));
        else if (!caravan.PawnsListForReading.Any(caravan.IsOwner))
            command.Disable("MpColonyVisitNobody".Translate());

        yield return command;
    }

    public static IEnumerable<FloatMenuOption> LaunchOptions(MapParent target, IEnumerable<IThingHolder> pods,
        Action<PlanetTile, TransportersArrivalAction> launch, bool shuttle)
    {
        var hostile = target.Faction.HostileTo(Faction.OfPlayer);
        return TransportersArrivalActionUtility.GetFloatMenuOptions(
            () => !ColonySync.IsOnline(target.Faction)
                ? FloatMenuAcceptanceReport.WithFailReason("MpColonyOffline".Translate(target.Faction.Name))
                : TransportersArrivalAction_FormCaravan.CanFormCaravanAt(pods, target.Tile),
            () => new TransportersArrivalAction_VisitColony(target, shuttle),
            (hostile ? "MpColonyLandAttack" : "MpColonyLandVisit").Translate(target.Faction.Name),
            (tile, action) => ColonyLanding.Choose(target, (TransportersArrivalAction_VisitColony)action, () => launch(tile, action)),
            target.Tile,
            null
        );
    }
}

/// Lands as a caravan, which then enters the other player's map at once. If that's not possible, it can still do so later.
public class TransportersArrivalAction_VisitColony : TransportersArrivalAction_FormCaravan
{
    private WorldObject target;
    public bool shuttle;
    public IntVec3 cell = IntVec3.Invalid;
    public Rot4 rotation = Rot4.North;

    public TransportersArrivalAction_VisitColony()
    {
    }

    public TransportersArrivalAction_VisitColony(WorldObject target, bool shuttle) : base("MessageTransportPodsArrived")
    {
        this.target = target;
        this.shuttle = shuttle;
    }

    public override void Arrived(List<ActiveTransporterInfo> transporters, PlanetTile tile)
    {
        var before = Find.WorldObjects.Caravans.ToHashSet();
        base.Arrived(transporters, tile);

        // Whether the other player is online isn't known to the simulation, so this has to be a new command
        if (TickPatch.Simulating || Find.WorldObjects.Caravans.FirstOrDefault(c => !before.Contains(c)) is not { } caravan)
            return;

        OnMainThread.Enqueue(() =>
        {
            if (target is not { Destroyed: false } || caravan.Destroyed) return;

            if (ColonySync.IsOnline(target.Faction))
                ColonyVisits.Enter(caravan, target, (int)(shuttle ? ColonyArrival.Shuttle : ColonyArrival.DropPods),
                    cell.IsValid ? cell.x : -1, cell.z, rotation.AsInt);
            else
                Messages.Message("MpColonyOffline".Translate(target.Faction.Name), caravan, MessageTypeDefOf.CautionInput, false);
        });
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_References.Look(ref target, "target");
        Scribe_Values.Look(ref shuttle, "shuttle");
        Scribe_Values.Look(ref cell, "cell", IntVec3.Invalid);
        Scribe_Values.Look(ref rotation, "rotation", Rot4.North);
    }
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.ExitMap))]
static class VisitorsExitMap
{
    static bool Prefix(Pawn __instance) => !ColonyVisits.TryExit(__instance);
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.Kill))]
static class VisitorKilled
{
    static void Prefix(Pawn __instance, out Faction __state) =>
        __state = !ColonyView.Applying && !__instance.Dead && __instance.MapHeld != null && ColonySync.IsForeign(__instance.Faction)
            ? __instance.Faction
            : null;

    static void Postfix(Pawn __instance, Faction __state)
    {
        if (__state != null && __instance.Dead)
            ColonyVisits.OnLost(__instance, __state, null);
    }
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.SetFaction))]
static class VisitorChangedFaction
{
    static void Prefix(Pawn __instance, out Faction __state) =>
        __state = !ColonyView.Applying && !__instance.Dead && __instance.MapHeld != null && ColonySync.IsForeign(__instance.Faction)
            ? __instance.Faction
            : null;

    static void Postfix(Pawn __instance, Faction __state)
    {
        if (__state != null && __instance.Faction != __state && __instance.Faction != null)
            ColonyVisits.OnLost(__instance, __state, __instance.Faction);
    }
}

[HarmonyPatch(typeof(GameEnder), nameof(GameEnder.CheckOrUpdateGameOver))]
static class NoGameOverWhileVisiting
{
    static bool Prefix(GameEnder __instance)
    {
        if (!ColonySync.Active || !Multiplayer.WorldComp.awayPawns.Any(p => p.RaceProps.Humanlike && !p.Dead)) return true;
        __instance.gameEnding = false;
        return false;
    }
}

/// Don't let the game use them for anything else
[HarmonyPatch(typeof(WorldPawns), nameof(WorldPawns.GetSituation))]
static class AwayPawnSituation
{
    static void Postfix(Pawn p, ref WorldPawnSituation __result)
    {
        if (__result == WorldPawnSituation.Free && ColonySync.Active && Multiplayer.WorldComp.awayPawns.Contains(p))
            __result = WorldPawnSituation.ReservedByQuest;
    }
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.GetGizmos))]
static class VisitorGizmos
{
    static IEnumerable<Gizmo> Postfix(IEnumerable<Gizmo> gizmos, Pawn __instance)
    {
        foreach (var gizmo in gizmos)
            yield return gizmo;

        if (ColonyView.IsView(__instance.Map) && __instance.Faction == Faction.OfPlayer && !__instance.Downed)
            yield return new Command_Action
            {
                defaultLabel = "MpColonyLeave".Translate(),
                defaultDesc = "MpColonyLeaveDesc".Translate(),
                icon = ContentFinder<Texture2D>.Get("UI/Commands/FormCaravan", false) ?? BaseContent.BadTex,
                action = () => ColonyVisits.Leave(__instance)
            };
    }
}

[HarmonyPatch(typeof(Building_PassengerShuttle), nameof(Building_PassengerShuttle.GetGizmos))]
static class VisitorShuttleGizmos
{
    static void Postfix(Building_PassengerShuttle __instance, ref IEnumerable<Gizmo> __result)
    {
        if (!ColonyView.IsView(__instance.Map)) return;

        __result = __instance.Faction != Faction.OfPlayer
            ? []
            : [
                new Command_Action
                {
                    defaultLabel = "MpColonyTakeOff".Translate(),
                    defaultDesc = "MpColonyTakeOffDesc".Translate(),
                    icon = CompLaunchable.LaunchCommandTex,
                    action = () => ColonyVisits.TakeOff(__instance)
                }
            ];
    }
}
