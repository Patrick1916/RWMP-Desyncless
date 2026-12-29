using System;
using System.Collections.Generic;
using System.Linq;
using Ionic.Zlib;
using Multiplayer.API;
using Multiplayer.Client.Factions;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// Moves goods from a caravan to another player. They're taken out of the sender's world by one command and put into
/// the receiver's by another, so both colonies stay reproducible.
/// </summary>
public static class ColonyTransfers
{
    // The things are sent inside of commands, which have a size limit
    private const int MaxBatchSize = 40_000;

    public static List<Thing> GoodsOf(Caravan caravan) =>
        CaravanInventoryUtility.AllInventoryItems(caravan)
            .Where(t => t is not Pawn && !t.def.IsNutritionGivingIngestible)
            .ToList();

    public static string Describe(IEnumerable<Thing> things) =>
        things.Select(t => $"  - {t.LabelCap}").ToLineList();

    [SyncMethod]
    public static void GiveGoods(Caravan caravan, Settlement settlement)
    {
        if (caravan == null || settlement == null || !ColonySync.IsForeign(settlement.Faction) ||
            caravan.Tile != settlement.Tile)
            return;

        var goods = GoodsOf(caravan);
        if (goods.Count == 0) return;

        var batches = new List<List<byte[]>>();
        var batchSize = 0;

        foreach (var thing in goods)
        {
            var owner = CaravanInventoryUtility.GetOwnerOf(caravan, thing);
            if (owner == null || !owner.inventory.innerContainer.Remove(thing)) continue;

            var data = WriteThing(thing);
            if (batches.Count == 0 || batchSize + data.Length > MaxBatchSize)
            {
                batches.Add([]);
                batchSize = 0;
            }

            batches[batches.Count - 1].Add(data);
            batchSize += data.Length;
        }

        // Also send this when replaying commands after a reconnect, in case the connection was lost before the command
        // got executed the first time. The server ignores transfers it already knows.
        for (int i = 0; i < batches.Count; i++)
        {
            var writer = new ByteWriter();
            writer.WriteInt32(batches[i].Count);
            foreach (var data in batches[i])
                writer.WritePrefixedBytes(data);

            Multiplayer.Client.SendFragmented(new ClientColonyTransferPacket
            {
                transferId = $"{Find.TickManager.TicksGame}:{caravan.ID}:{goods[0].thingIDNumber}:{i}",
                kind = ColonyTransferKind.Goods,
                targetFactionId = settlement.Faction.loadID,
                data = GZipStream.CompressBuffer(writer.ToArray())
            }.Serialize());
        }

        if (TickPatch.currentExecutingCmdIssuedBySelf)
            Messages.Message("MpColonyGoodsGiven".Translate(settlement.Faction.Name), caravan,
                MessageTypeDefOf.TaskCompletion, false);
    }

    /// Executed as a command
    public static void Receive(ByteReader reader, Faction faction)
    {
        var kind = (ColonyTransferKind)reader.ReadByte();
        var sender = reader.ReadString();
        var senderFactionId = reader.ReadInt32();
        var data = reader.ReadPrefixedBytes();

        switch (kind)
        {
            case ColonyTransferKind.Goods:
                ReceiveGoods(data, sender, faction);
                break;
            case ColonyTransferKind.Visit:
                ColonyVisits.ReceiveVisit(new ByteReader(data), sender, senderFactionId, faction);
                break;
            case ColonyTransferKind.Return:
                ColonyVisits.ReceiveReturn(new ByteReader(data), faction);
                break;
            case ColonyTransferKind.Lost:
                ColonyVisits.ReceiveLost(new ByteReader(data));
                break;
            case ColonyTransferKind.Recall:
                ColonyVisits.ReceiveRecall(senderFactionId);
                break;
        }
    }

    private static void ReceiveGoods(byte[] data, string sender, Faction faction)
    {
        var batch = new ByteReader(GZipStream.UncompressBuffer(data));

        var things = new List<Thing>();
        var count = batch.ReadInt32();
        for (int i = 0; i < count; i++)
            if (ReadThing(batch.ReadPrefixedBytes()) is { } thing)
                things.Add(thing);

        if (things.Count == 0) return;

        var label = "MpColonyGoodsReceivedLabel".Translate(sender);
        var text = "MpColonyGoodsReceived".Translate(sender, Describe(things));

        if (Find.Maps.FirstOrDefault(m => m.ParentFaction == faction && m.IsPlayerHome) is { } map)
        {
            map.AsyncTime().PreContext();
            map.PushFaction(faction, force: true);

            try
            {
                var cell = DropCellFinder.TradeDropSpot(map);
                DropPodUtility.DropThingsNear(cell, map, things, canRoofPunch: false, forbid: false);
                Find.LetterStack.ReceiveLetter(label, text, LetterDefOf.PositiveEvent, new LookTargets(cell, map));
            }
            finally
            {
                map.PopFaction();
                map.AsyncTime().PostContext();
            }
        }
        else if (Find.WorldObjects.Caravans.FirstOrDefault(c => c.Faction == faction) is { } caravan)
        {
            foreach (var thing in things)
                CaravanInventoryUtility.GiveThing(caravan, thing);
            Find.LetterStack.ReceiveLetter(label, text, LetterDefOf.PositiveEvent, new LookTargets(caravan));
        }
        else
        {
            Log.Error($"Multiplayer: goods from {sender} were lost because there is no colony to deliver them to");
        }
    }

    private static byte[] WriteThing(Thing thing)
    {
        var full = ScribeUtil.WriteExposable(thing);

        var writer = new ByteWriter();
        writer.WriteString(thing.def.defName);
        writer.WriteString(thing.Stuff?.defName ?? "");
        writer.WriteInt32(thing.stackCount);
        writer.WriteInt32(thing.def.useHitPoints ? thing.HitPoints : -1);
        writer.WriteInt32(thing.TryGetQuality(out var quality) ? (int)quality : -1);
        // Things too big for a command only keep what's above
        writer.WritePrefixedBytes(full.Length <= MaxBatchSize ? full : null);
        return writer.ToArray();
    }

    private static Thing ReadThing(byte[] data)
    {
        var reader = new ByteReader(data);
        var defName = reader.ReadString();
        var stuffName = reader.ReadString();
        var stackCount = reader.ReadInt32();
        var hitPoints = reader.ReadInt32();
        var quality = reader.ReadInt32();
        var full = reader.ReadPrefixedBytes();

        if (full != null)
        {
            try
            {
                if (ScribeUtil.ReadExposable<Thing>(full) is { def: not null } thing)
                    return thing;
            }
            catch (Exception e)
            {
                Log.Warning($"Multiplayer: couldn't fully read a received {defName}, creating a new one: {e}");
            }
        }

        var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
        if (def == null || typeof(MinifiedThing).IsAssignableFrom(def.thingClass))
        {
            Log.Error($"Multiplayer: received unknown thing {defName}");
            return null;
        }

        var replacement = ThingMaker.MakeThing(def, DefDatabase<ThingDef>.GetNamedSilentFail(stuffName));
        replacement.stackCount = stackCount;
        if (hitPoints >= 0)
            replacement.HitPoints = hitPoints;
        if (quality >= 0)
            replacement.TryGetComp<CompQuality>()?.SetQuality((QualityCategory)quality, null);
        return replacement;
    }
}
