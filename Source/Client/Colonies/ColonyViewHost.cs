using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Ionic.Zlib;
using Multiplayer.Client.Saving;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// Sends our own maps to the players watching them. Only reads the state of the game, so it can't affect it.
/// </summary>
public static class ColonyViewHost
{
    private const float PawnInterval = 0.1f;
    private const float GridInterval = 1f;
    private const float PawnResendInterval = 2f;
    private const int ThingsPerFrame = 3000;
    private const int SerializedPerFrame = 100;

    private static readonly Dictionary<int, WatchedMap> watched = new();

    private class WatchedMap
    {
        public bool needsMap = true;
        public bool sendingMap;

        public ColonyViewDelta delta = ColonyViewDelta.Empty;
        public int lastTimeSpeed = -1;

        public readonly ViewTracker<ViewedThing> things = new();
        public Thing[] pass = [];
        public int passIndex;

        public readonly ViewTracker<ViewedPawn> pawns = new();
        public readonly Dictionary<int, (int signature, float at)> pawnsSent = new();
        public readonly Dictionary<int, string> activities = new();
        public float nextPawnsAt;

        public TerrainDef[] terrain;
        public RoofDef[] roofs;
        public bool[] fog;
        public float nextGridsAt;
        public float nextTimeAt;
    }

    public static void HandlePacket(ServerColonyWatchPacket packet)
    {
        if (packet.watching)
            watched[packet.settlementId] = new WatchedMap();
        else
            watched.Remove(packet.settlementId);
    }

    public static void Reset() => watched.Clear();

    /// Also the marker for choosing where a gravship lands: whoever gets one is asked to choose
    public static bool IsInFlight(Thing thing) =>
        thing is Projectile or Skyfaller or GravshipLandingMarker || thing.def.category == ThingCategory.Mote;

    public static void Update()
    {
        if (watched.Count == 0) return;

        if (!ColonySync.Active)
        {
            Reset();
            return;
        }

        if (TickPatch.Simulating || Multiplayer.reloading || Multiplayer.game == null ||
            Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting ||
            Multiplayer.Client.State != ConnectionStateEnum.ClientPlaying)
            return;

        foreach (var (settlementId, watch) in watched.ToList())
        {
            try
            {
                Update(settlementId, watch);
            }
            catch (Exception e)
            {
                Log.Error($"Multiplayer: couldn't send the map of settlement {settlementId}: {e}");
                watched.Remove(settlementId);
                Send(settlementId, ColonyViewKind.Unavailable, []);
            }
        }
    }

    private static void Update(int settlementId, WatchedMap watch)
    {
        var map = ColonySync.FindSharedMap(settlementId);
        if (map == null || ColonyView.IsView(map))
        {
            watched.Remove(settlementId);
            Send(settlementId, ColonyViewKind.Unavailable, []);
            return;
        }

        if (watch.needsMap)
        {
            SendMap(settlementId, watch, map);
            return;
        }

        var now = Time.realtimeSinceStartup;

        ScanThings(watch, map);

        if (now >= watch.nextGridsAt)
        {
            watch.nextGridsAt = now + GridInterval;
            ScanGrids(watch, map, send: true);
        }

        // Changes add up until the map itself is on its way
        if (watch.sendingMap || now < watch.nextPawnsAt) return;
        watch.nextPawnsAt = now + PawnInterval;

        ScanPawns(watch, map);
        SendDelta(settlementId, watch, map, now);
    }

    private static void SendMap(int settlementId, WatchedMap watch, Map map)
    {
        byte[] data;
        SaveCompression.doSaveCompression = true;
        try
        {
            ScribeUtil.StartWritingToDoc();
            Scribe.EnterNode("maps");
            Scribe_Deep.Look(ref map, "li");
            ColonyViewExtras.Write(map.listerThings.AllThings);
            Scribe.ExitNode();
            Scribe.saver.loadIDsErrorsChecker.Clear();

            // Everything travels as a part of the map
            var root = ScribeUtil.FinishWritingToDoc().DocumentElement!;
            var mapNode = root["li"]!;
            foreach (var name in ColonyViewExtras.Nodes)
                if (root[name] is { } extra)
                    mapNode.AppendChild(extra);
            data = ScribeUtil.XmlToByteArray(mapNode);
        }
        finally
        {
            SaveCompression.doSaveCompression = false;
        }

        // From here on only the differences are needed
        watch.needsMap = false;
        watch.sendingMap = true;

        foreach (var thing in map.listerThings.AllThings)
            if (thing is not Pawn && !IsInFlight(thing))
                watch.things.See(thing.thingIDNumber, StateOf(thing), SignatureOf(thing));
        watch.things.FinishPass();

        foreach (var pawn in map.mapPawns.AllPawnsSpawned)
        {
            var signature = SignatureOf(pawn);
            watch.pawnsSent[pawn.thingIDNumber] = (signature, Time.realtimeSinceStartup);

            // Without the state, so that it gets sent with the first update
            watch.pawns.See(pawn.thingIDNumber, default, signature);
        }
        watch.pawns.FinishPass();

        ScanGrids(watch, map, send: false);

        var client = Multiplayer.Client;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var compressed = GZipStream.CompressBuffer(data);
            OnMainThread.Enqueue(() =>
            {
                // Somebody else could have started watching in the meantime
                if (Multiplayer.Client != client || watched.GetValueOrDefault(settlementId) != watch) return;
                Send(settlementId, ColonyViewKind.Map, compressed);
                watch.sendingMap = false;
            });
        });
    }

    private static void ScanThings(WatchedMap watch, Map map)
    {
        if (watch.passIndex >= watch.pass.Length)
        {
            if (watch.pass.Length > 0)
                watch.delta.removed.AddRange(watch.things.FinishPass());

            watch.pass = map.listerThings.AllThings.ToArray();
            watch.passIndex = 0;
        }

        var end = Math.Min(watch.passIndex + ThingsPerFrame, watch.pass.Length);
        var serialized = 0;

        for (; watch.passIndex < end && serialized < SerializedPerFrame; watch.passIndex++)
        {
            var thing = watch.pass[watch.passIndex];
            if (thing is Pawn || !thing.Spawned || thing.Map != map || IsInFlight(thing)) continue;

            var state = StateOf(thing);
            switch (watch.things.See(thing.thingIDNumber, state, SignatureOf(thing)))
            {
                case ViewTracker<ViewedThing>.Change.Replace:
                    watch.delta.added.Add(WriteThing(thing));
                    serialized++;
                    break;
                case ViewTracker<ViewedThing>.Change.Update:
                    watch.delta.changed.Add(state);
                    break;
            }
        }
    }

    private static byte[] WriteThing(Thing thing) =>
        ScribeUtil.WriteExposable(thing, beforeElement: () => ColonyViewExtras.Write([thing]));

    private static ViewedThing StateOf(Thing thing) => new()
    {
        id = thing.thingIDNumber,
        x = (short)thing.Position.x,
        z = (short)thing.Position.z,
        rotation = thing.Rotation.AsByte,
        stackCount = thing.stackCount,
        hitPoints = thing.def.useHitPoints ? thing.HitPoints : -1,
        extra = thing switch
        {
            // Small steps wouldn't be visible
            Plant plant => (byte)((int)(Mathf.Clamp01(plant.growthInt) * 20f) * 255 / 20),
            Building_Door door => door.openInt ? (byte)1 : (byte)0,
            _ => 0
        }
    };

    private static int SignatureOf(Thing thing)
    {
        var signature = thing.factionInt?.loadID ?? -1;

        if (thing is IThingHolder holder && holder.GetDirectlyHeldThings() is { } held)
            signature = Gen.HashCombineInt(signature, held.TotalStackCount);

        if (thing is ThingWithComps withComps)
        {
            // Shuttles and transport pods: without this, whoever gets out would also stay inside for the viewer
            foreach (var comp in withComps.AllComps)
                if (comp is IThingHolder compHolder && compHolder.GetDirectlyHeldThings() is { } inside)
                {
                    signature = Gen.HashCombineInt(signature, inside.TotalStackCount);
                    foreach (var pawn in inside.OfType<Pawn>())
                        signature = Gen.HashCombineInt(signature, pawn.thingIDNumber);
                }

            if (withComps.GetComp<CompPowerTrader>() is { } power)
                signature = Gen.HashCombineInt(signature, power.PowerOn ? 1 : 2);
            if (withComps.GetComp<CompRottable>() is { } rottable)
                signature = Gen.HashCombineInt(signature, (int)rottable.Stage);
        }

        return signature;
    }

    private static int SignatureOf(Pawn pawn)
    {
        var signature = pawn.factionInt?.loadID ?? -1;

        void Add(int value) => signature = Gen.HashCombineInt(signature, value);

        Add(pawn.HostFaction?.loadID ?? -1);
        Add(pawn.Downed ? 1 : 0);
        Add(pawn.equipment?.Primary?.thingIDNumber ?? 0);
        Add(pawn.carryTracker?.CarriedThing?.thingIDNumber ?? 0);
        Add(pawn.inventory?.innerContainer.TotalStackCount ?? 0);
        Add(pawn.ageTracker?.CurLifeStageIndex ?? 0);
        foreach (var hediff in pawn.health.hediffSet.hediffs)
            Add(hediff.loadID);
        Add((int)(pawn.health.summaryHealth.SummaryHealthPercent * 20f));

        if (pawn.apparel != null)
            foreach (var apparel in pawn.apparel.WornApparel)
                Add(apparel.thingIDNumber);

        return signature;
    }

    private static void ScanPawns(WatchedMap watch, Map map)
    {
        var now = Time.realtimeSinceStartup;
        var time = TimeSnapshot.GetAndSetFromMap(map);

        try
        {
            foreach (var pawn in map.mapPawns.AllPawnsSpawned)
            {
                var id = pawn.thingIDNumber;
                var signature = SignatureOf(pawn);

                // In a fight, they change all the time
                if (watch.pawnsSent.TryGetValue(id, out var sent) && sent.signature != signature &&
                    now < sent.at + PawnResendInterval)
                    signature = sent.signature;

                // Every pawn's activity about once per second
                var known = watch.activities.TryGetValue(id, out var previous);
                if (!known || (id + (int)(now / PawnInterval)) % 10 == 0)
                {
                    var activity = pawn.GetJobReport() ?? "";
                    if (activity != previous)
                        watch.delta.activities.Add(new ViewedActivity(id, activity));
                    watch.activities[id] = activity;
                }

                var state = StateOf(pawn);
                var change = watch.pawns.See(id, state, signature);

                if (change == ViewTracker<ViewedPawn>.Change.Replace)
                {
                    watch.delta.added.Add(WriteThing(pawn));
                    watch.pawnsSent[id] = (signature, now);
                }

                if (change != ViewTracker<ViewedPawn>.Change.None)
                    watch.delta.pawns.Add(state);
            }
        }
        finally
        {
            time?.Set();
        }

        foreach (var id in watch.pawns.FinishPass())
        {
            watch.delta.removed.Add(id);
            watch.pawnsSent.Remove(id);
            watch.activities.Remove(id);
        }
    }

    private static ViewedPawn StateOf(Pawn pawn)
    {
        // Between two cells while walking
        var offset = pawn.Drawer.tweener.TweenedPosRoot() - pawn.Position.ToVector3Shifted();

        var state = new ViewedPawn
        {
            id = pawn.thingIDNumber,
            x = (short)pawn.Position.x,
            z = (short)pawn.Position.z,
            rotation = pawn.Rotation.AsByte,
            drafted = pawn.Drafted,
            posture = (byte)(pawn.jobs?.posture ?? PawnPosture.Standing),
            offsetX = (short)Mathf.Clamp(Mathf.RoundToInt(offset.x * ViewedPawn.OffsetScale), -1000, 1000),
            offsetZ = (short)Mathf.Clamp(Mathf.RoundToInt(offset.z * ViewedPawn.OffsetScale), -1000, 1000),
            downed = pawn.Downed,
            weaponInHand = pawn.equipment?.Primary != null && pawn.CurJob?.def.neverShowWeapon != true &&
                           PawnRenderUtility.CarryWeaponOpenly(pawn)
        };

        if (pawn.stances?.curStance is Stance_Busy { focusTarg.IsValid: true, neverAimWeapon: false } stance &&
            pawn.CurJob?.def.neverShowWeapon != true)
        {
            state.aiming = true;
            state.aimX = (short)stance.focusTarg.Cell.x;
            state.aimZ = (short)stance.focusTarg.Cell.z;
        }

        return state;
    }

    private static void ScanGrids(WatchedMap watch, Map map, bool send)
    {
        var count = map.cellIndices.NumGridCells;
        var terrain = map.terrainGrid.topGrid;
        var roofs = map.roofGrid.roofGrid;

        if (send)
        {
            for (int i = 0; i < count; i++)
            {
                if (watch.terrain[i] != terrain[i])
                    watch.delta.terrain.Add(new ViewedCell(i, terrain[i]?.defName ?? ""));
                if (watch.roofs[i] != roofs[i])
                    watch.delta.roofs.Add(new ViewedCell(i, roofs[i]?.defName ?? ""));
                if (watch.fog[i] && !map.fogGrid.IsFogged(i))
                    watch.delta.unfogged.Add(i);
            }
        }

        watch.terrain = (TerrainDef[])terrain.Clone();
        watch.roofs = (RoofDef[])roofs.Clone();
        watch.fog ??= new bool[count];
        for (int i = 0; i < count; i++)
            watch.fog[i] = map.fogGrid.IsFogged(i);
    }

    private static void SendDelta(int settlementId, WatchedMap watch, Map map, float now)
    {
        var delta = watch.delta;
        var timeSpeed = map.AsyncTime().Paused ? TimeSpeed.Paused : map.AsyncTime().DesiredTimeSpeed;

        var empty = delta.removed.Count + delta.added.Count + delta.changed.Count + delta.pawns.Count +
            delta.terrain.Count + delta.roofs.Count + delta.unfogged.Count + delta.shots.Count +
            delta.activities.Count + delta.strikes.Count == 0;
        if (empty && (int)timeSpeed == watch.lastTimeSpeed && now < watch.nextTimeAt) return;

        delta.mapTicks = map.AsyncTime().mapTicks;
        delta.timeSpeed = (byte)timeSpeed;
        delta.ownerMs = (int)(Time.realtimeSinceStartupAsDouble * 1000);
        delta.ownerFps = (byte)Mathf.Clamp(Mathf.RoundToInt(1f / Math.Max(Time.smoothDeltaTime, 0.001f)), 0, 255);
        delta.weather = map.weatherManager.curWeather?.defName ?? "";

        Send(settlementId, ColonyViewKind.Delta, GZipStream.CompressBuffer(delta.Serialize()));

        watch.delta = ColonyViewDelta.Empty;
        watch.lastTimeSpeed = (int)timeSpeed;
        watch.nextTimeAt = now + 1f;
    }

    private static void Send(int settlementId, ColonyViewKind kind, byte[] data) =>
        Multiplayer.Client.SendFragmented(new ClientColonyViewPacket(settlementId, kind, data).Serialize());

    public static void OnStrike(Pawn pawn, bool hit, float angle)
    {
        if (watched.Count == 0 || TickPatch.Simulating || ColonyView.Applying || pawn is not { Spawned: true } ||
            !watched.TryGetValue(ColonySync.SharedIdOf(pawn.Map), out var watch) || watch.needsMap)
            return;

        watch.delta.strikes.Add(new ViewedStrike(pawn.thingIDNumber, hit, (short)Mathf.RoundToInt(angle)));
    }

    public static void OnShot(Projectile projectile)
    {
        if (watched.Count == 0 || TickPatch.Simulating || ColonyView.Applying || projectile.Map is not { } map ||
            !watched.TryGetValue(ColonySync.SharedIdOf(map), out var watch) || watch.needsMap)
            return;

        var multiplier = Math.Max(1f, map.AsyncTime().ActualRateMultiplier(map.AsyncTime().DesiredTimeSpeed));
        watch.delta.shots.Add(new ViewedShot
        {
            projectile = projectile.def.defName,
            fromX = projectile.origin.x,
            fromZ = projectile.origin.z,
            toX = projectile.destination.x,
            toZ = projectile.destination.z,
            seconds = projectile.ticksToImpact / 60f / multiplier
        });
    }
}

[HarmonyPatch(typeof(Projectile), nameof(Projectile.Launch), typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo),
    typeof(LocalTargetInfo), typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef))]
static class ColonyViewShots
{
    static void Postfix(Projectile __instance) => ColonyViewHost.OnShot(__instance);
}

[HarmonyPatch(typeof(Pawn_DrawTracker), nameof(Pawn_DrawTracker.Notify_MeleeAttackOn))]
static class ColonyViewMeleeAttacks
{
    static void Postfix(Pawn_DrawTracker __instance, Thing __0)
    {
        if (__0 != null)
            ColonyViewHost.OnStrike(__instance.pawn, false, (__0.Position - __instance.pawn.Position).AngleFlat);
    }
}

[HarmonyPatch(typeof(Pawn_DrawTracker), nameof(Pawn_DrawTracker.Notify_DamageApplied))]
static class ColonyViewHits
{
    static void Postfix(Pawn_DrawTracker __instance, DamageInfo dinfo) =>
        ColonyViewHost.OnStrike(__instance.pawn, true, dinfo.Angle);
}
