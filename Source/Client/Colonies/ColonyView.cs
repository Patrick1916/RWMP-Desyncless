using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml;
using HarmonyLib;
using Ionic.Zlib;
using Multiplayer.Client.Factions;
using Multiplayer.Client.Patches;
using Multiplayer.Client.Saving;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// A look at another player's map. The map is a copy which never ticks: its owner sends what changes, and orders given
/// on it are executed by the owner. It must not influence our own simulation, so it's taken out of the game's maps
/// while that runs, see <see cref="Hide"/>. It also stays out of the registries used for syncing and saving.
/// </summary>
public static class ColonyView
{
    /// Always the last one of the game's maps
    public static Map Map { get; private set; }

    /// Whether the view itself is being changed. Nothing that happens then may be synced or registered.
    public static bool Applying { get; private set; }

    private static int settlementId = -1;
    private static bool live;
    private static bool loading;
    private static bool hidden;
    private static Game game;

    private static readonly List<ColonyViewDelta> pending = [];
    private static readonly Dictionary<int, Thing> things = new();
    private static readonly Dictionary<int, string> activities = new();
    private static readonly Dictionary<int, ViewedPawn> pawnStates = new();
    private static readonly Dictionary<int, ViewedMotion> motions = new();
    private static readonly Dictionary<int, Vector3> positions = new();
    private static ViewClock clock = new();
    private static float lastDeltaAt;
    private static Action onReady;

    private static readonly List<(ViewedShot shot, float startedAt)> shots = [];

    public static bool IsView(Map map) => map != null && map == Map;

    public static bool IsViewId(int mapId) => Map != null && Map.uniqueID == mapId;

    public static ViewedPawn? StateOf(Pawn pawn) =>
        pawnStates.TryGetValue(pawn.thingIDNumber, out var state) ? state : null;

    public static bool TryGetPosition(Pawn pawn, out Vector3 position) =>
        positions.TryGetValue(pawn.thingIDNumber, out position);

    public static string ActivityOf(Pawn pawn) => activities.GetValueOrDefault(pawn.thingIDNumber);

    private static MapParent Settlement =>
        Find.WorldObjects.AllWorldObjects.OfType<MapParent>()
            .FirstOrDefault(s => s.ID == settlementId && ColonySync.IsForeign(s.Faction));

    /// <param name="ready">Called once the map is shown, not if that fails</param>
    public static void Open(MapParent settlement, Action ready = null)
    {
        if (Map != null && settlementId == settlement.ID)
        {
            Show(null);
            ready?.Invoke();
            return;
        }

        Close();
        onReady = ready;
        settlementId = settlement.ID;
        loading = true;
        Multiplayer.Client.Send(new ClientColonyWatchPacket(settlementId, true));
        Messages.Message("MpColonyViewRequested".Translate(settlement.Faction.Name), MessageTypeDefOf.SilentInput, false);
    }

    public static void HandlePacket(ServerColonyViewPacket packet)
    {
        if (packet.settlementId != settlementId || !ColonySync.Active) return;

        switch (packet.kind)
        {
            case ColonyViewKind.Map or ColonyViewKind.SavedMap:
                loading = true;
                pending.Clear();
                LongEventHandler.QueueLongEvent(
                    () => Load(packet.data, packet.kind == ColonyViewKind.Map),
                    "MpColonyViewLoading", false, null
                );
                break;

            case ColonyViewKind.Delta:
                var delta = ColonyViewDelta.Deserialize(GZipStream.UncompressBuffer(packet.data));
                clock.OnUpdate(delta.ownerMs / 1000.0, Time.realtimeSinceStartupAsDouble);
                pending.Add(delta);
                CountUpdate(packet.data.Length, delta.ownerFps);
                break;

            case ColonyViewKind.OwnerLeft:
                live = false;
                Messages.Message("MpColonyViewOwnerLeft".Translate(), MessageTypeDefOf.CautionInput, false);
                break;

            case ColonyViewKind.Unavailable:
                Messages.Message("MpColonyViewUnavailable".Translate(), MessageTypeDefOf.RejectInput, false);
                Close();
                break;
        }
    }

    private static void Load(byte[] compressed, bool isLive)
    {
        // Could have been closed or replaced while waiting
        if (!loading || Settlement is not { } settlement) return;

        var wasViewed = Map != null && Find.CurrentMap == Map && !WorldRendererUtility.WorldSelected;
        var camera = wasViewed ? Find.CameraDriver.MapPosition : (IntVec3?)null;

        RemoveMap();
        loading = false;

        Map map = null;
        var pendingActions = LongEventHandler.toExecuteWhenFinished.Count;
        try
        {
            using (new ApplyScope())
                map = ReadMap(GZipStream.UncompressBuffer(compressed), settlement);
        }
        catch (Exception e)
        {
            Log.Error($"Multiplayer: couldn't load the map of {settlement.Faction.Name}: {e}");
            // The map would still be drawn after it's gone
            var actions = LongEventHandler.toExecuteWhenFinished;
            if (actions.Count > pendingActions)
                actions.RemoveRange(pendingActions, actions.Count - pendingActions);

            Discard(map ?? Current.Game.maps.LastOrDefault(m => ColonyManager.SlotOf(m.uniqueID) == ColonyManager.SlotOf(settlement.Faction.loadID)));
            Messages.Message("MpColonyViewUnavailable".Translate(), MessageTypeDefOf.RejectInput, false);
            Close();
            return;
        }

        Map = map;
        game = Current.Game;
        live = isLive;

        lastDeltaTicks = map.AsyncTime().mapTicks;
        lastDeltaAt = Time.realtimeSinceStartup;

        things.Clear();
        foreach (var thing in map.listerThings.AllThings)
            things[thing.thingIDNumber] = thing;

        if (!isLive)
            Messages.Message("MpColonyViewSaved".Translate(settlement.Faction.Name), MessageTypeDefOf.CautionInput, false);

        // Lights can only be updated once the map has been drawn for the first time, which happens after loading
        LongEventHandler.ExecuteWhenFinished(() =>
        {
            if (Map != map) return;

            using (new ApplyScope())
            {
                map.PushFaction(settlement.Faction, force: true);
                Step("managers", () => map.AsyncTime().UpdateManagers());
                map.PopFaction();
            }

            Show(camera);

            var ready = onReady;
            onReady = null;
            ready?.Invoke();
        });
    }

    private static void Show(IntVec3? camera)
    {
        var cell = camera ??
                   Map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.Faction == Faction.OfPlayer)?.Position ??
                   Map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.Faction == Map.ParentFaction && p.RaceProps.Humanlike)?.Position ??
                   Map.Center;
        CameraJumper.TryJump(cell, Map);
    }

    private static Map ReadMap(byte[] data, MapParent settlement)
    {
        var doc = ScribeUtil.LoadDocument(data);

        // The scribe reads children of a parent node
        var root = doc.CreateElement("maps");
        var mapNode = doc.DocumentElement!;
        doc.RemoveChild(mapNode);
        root.AppendChild(mapNode);
        doc.AppendChild(root);

        foreach (var name in ColonyViewExtras.Nodes)
            if (mapNode[name] is { } extra)
                root.AppendChild(extra);

        foreach (var name in new[] { "lords", "reservations" })
            foreach (XmlNode node in mapNode.SelectNodes($".//{name}")!)
                node.RemoveAll();
        PrepareXml(root);

        Map map = null;
        SaveCompression.doSaveCompression = true;

        try
        {
            Read(doc, () =>
            {
                ColonyViewExtras.Read();
                Scribe_Deep.Look(ref map, mapNode.Name);
                if (map == null) throw new Exception("No map in the data");

                foreach (var thing in map.loadedFullThings)
                    if (thing != null && thing.mapIndexOrState >= 0)
                        thing.mapIndexOrState = -1;

                Current.Game.maps.Add(map);
            });

            map.loadedFullThings.RemoveAll(t => t is null or GravshipLandingMarker || ColonyViewExtras.IsBroken(t));

            // Before anything calculates their stats
            foreach (var pawn in map.loadedFullThings.OfType<Pawn>())
                Step("ideoligion", () => FixIdeo(pawn));

            map.info.parent = settlement;
            map.PushFaction(settlement.Faction, force: true);

            try
            {
                // Everything is in place long before it's done. As nothing gets simulated here, the rest isn't essential.
                try
                {
                    map.FinalizeLoading();
                }
                catch (Exception e) when (map.regionAndRoomUpdater.Enabled && map.listerThings.AllThings.Count > 0)
                {
                    Log.Error($"Multiplayer: couldn't fully initialize the view of {settlement.Faction.Name}, showing it anyway: {e}");
                }

                foreach (var faction in Find.FactionManager.AllFactions.Where(f => f.IsPlayer).ToList())
                    if (!map.MpComp().factionData.ContainsKey(faction.loadID) ||
                        !map.MpComp().customFactionData.ContainsKey(faction.loadID))
                        Step($"faction {faction.loadID}", () => MapSetup.InitNewFactionData(map, faction));

                // They'd hang in the air forever
                foreach (var thing in map.listerThings.AllThings.Where(ColonyViewHost.IsInFlight).ToList())
                    Step($"{thing}", () => thing.DeSpawn());

                foreach (var pawn in map.mapPawns.AllPawnsSpawned.ToList())
                    Step($"{pawn}", () => FixIdeo(pawn));

            }
            finally
            {
                map.PopFaction();
            }
        }
        finally
        {
            SaveCompression.doSaveCompression = false;
        }

        return map;
    }

    /// A part of loading the view which it can do without
    private static void Step(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Log.Error($"Multiplayer: couldn't prepare the view of another colony ({what}): {e}");
        }
    }

    /// Pawns don't do anything here on their own, and the pawns they're related to may not exist
    private static void PrepareXml(XmlNode node)
    {
        foreach (XmlNode relations in node.SelectNodes(".//directRelations")!)
            relations.RemoveAll();

        foreach (var name in new[] { "curJob", "curDriver" })
            foreach (var job in node.SelectNodes($".//jobs/{name}")!.Cast<XmlNode>().ToList())
                job.ParentNode!.RemoveChild(job);
    }

    /// The ideoligions founded by other players don't exist in our world
    public static void FixIdeo(Pawn pawn)
    {
        if (ModsConfig.IdeologyActive && pawn.ideo is { ideo: null } && pawn.RaceProps.Humanlike)
            pawn.ideo.ideo = (pawn.Faction?.ideos ?? Faction.OfPlayer.ideos)?.PrimaryIdeo;
    }

    /// Loads something without touching the objects known to the simulation, even if they have the same ids
    private static void Read(XmlDocument doc, Action read)
    {
        var refs = Scribe.loader.crossRefs;
        var previousDirectory = refs.loadedObjectDirectory;
        var directory = new LoadedObjectDirectory();

        directory.RegisterLoaded(Find.World);
        foreach (var faction in Find.FactionManager.AllFactions)
            directory.RegisterLoaded(faction);
        foreach (var obj in Find.WorldObjects.AllWorldObjects)
            directory.RegisterLoaded(obj);
        foreach (var ideo in Find.IdeoManager.IdeosListForReading)
        {
            directory.RegisterLoaded(ideo);
            foreach (var precept in ideo.PreceptsListForReading)
                directory.RegisterLoaded(precept);
        }

        try
        {
            ScribeUtil.loading = true;
            ScribeUtil.InitFromXmlDoc(doc);
            refs.loadedObjectDirectory = directory;
            read();
            ScribeUtil.FinalizeLoading();
        }
        catch
        {
            ScribeUtil.loading = false;
            Scribe.loader.ForceStop();
            throw;
        }
        finally
        {
            refs.loadedObjectDirectory = previousDirectory;
        }
    }

    private static Thing ReadThing(byte[] data)
    {
        var doc = ScribeUtil.LoadDocument(data);
        PrepareXml(doc.DocumentElement);

        Thing thing = null;
        Read(doc, () =>
        {
            ColonyViewExtras.Read();
            Scribe_Deep.Look(ref thing, "root");
        });

        if (thing != null)
            thing.mapIndexOrState = -1;
        return thing;
    }

    private const float RetryInterval = 10f;
    private static float nextRetryAt;

    public static void Update()
    {
        if (settlementId == -1) return;

        if (!ColonySync.Active || Map != null && (Current.Game != game || !Current.Game.maps.Contains(Map)))
        {
            // Reloading the game already got rid of the map
            Forget();
            return;
        }

        if (LongEventHandler.AnyEventNowOrWaiting || TickPatch.Simulating || Multiplayer.reloading ||
            Current.ProgramState != ProgramState.Playing || Multiplayer.Client.State != ConnectionStateEnum.ClientPlaying)
            return;

        if (Settlement is not { } settlement)
        {
            Close();
            return;
        }

        if (Map == null || loading) return;

        if (!live)
        {
            if (Time.realtimeSinceStartup > nextRetryAt && ColonySync.IsOnline(settlement.Faction))
            {
                nextRetryAt = Time.realtimeSinceStartup + RetryInterval;
                Multiplayer.Client.Send(new ClientColonyWatchPacket(settlementId, true));
            }

            return;
        }

        if (pending.Count > 0)
        {
            using (new ApplyScope())
            {
                Map.PushFaction(settlement.Faction, force: true);
                try
                {
                    foreach (var delta in pending)
                        Apply(delta);
                    Map.AsyncTime().UpdateManagers();
                }
                finally
                {
                    Map.PopFaction();
                    pending.Clear();
                }
            }
        }

        Animate();
        DrawShots();
    }

    private static int updates, updateBytes;
    private static float countingSince;

    /// Tells from a log whether a view that isn't smooth is due to the connection or to the owner's frame rate
    private static void CountUpdate(int bytes, int ownerFps)
    {
        updates++;
        updateBytes += bytes;

        var elapsed = Time.realtimeSinceStartup - countingSince;
        if (elapsed < 60f) return;

        if (elapsed < 120f)
            Log.Message($"Multiplayer: view of another colony: {updates / elapsed:0.0} updates/s, " +
                        $"{updateBytes / elapsed / 1024f:0.0} KB/s, shown {clock.Delay:0.00} s late, owner has {ownerFps} fps");

        updates = updateBytes = 0;
        countingSince = Time.realtimeSinceStartup;
    }

    /// Everything that happens between the updates
    private static void Animate()
    {
        var time = Map.AsyncTime();
        var rate = time.ActualRateMultiplier(time.DesiredTimeSpeed);
        time.mapTicks = lastDeltaTicks + (int)(Mathf.Min(Time.realtimeSinceStartup - lastDeltaAt, 1.5f) * 60f * rate);

        var moment = clock.TimeToShow(Time.realtimeSinceStartupAsDouble);
        var visualTicks = Mathf.Clamp(Mathf.RoundToInt(Time.deltaTime * 60f), 1, 60);

        foreach (var (id, motion) in motions)
        {
            if (!things.TryGetValue(id, out var thing) || thing is not Pawn { Spawned: true } pawn) continue;

            var sample = motion.At(moment);
            positions[id] = new Vector3(sample.x, pawn.def.Altitude, sample.z);
            if (pawn.rotationInt.AsByte != sample.rotation)
                pawn.rotationInt = new Rot4(sample.rotation);

            pawn.Drawer.jitterer.ProcessPostTickVisuals(visualTicks);
        }
    }

    private static int lastDeltaTicks;

    private static void Strike(ViewedStrike strike)
    {
        if (!things.TryGetValue(strike.id, out var thing) || thing is not Pawn { Spawned: true } pawn) return;

        // As the game does it
        pawn.Drawer.jitterer.AddOffset(strike.hit ? 0.17f : 0.5f, strike.angle);
        if (strike.hit)
            pawn.Drawer.renderer.flasher.lastDamageTick = Map.AsyncTime().mapTicks;
    }

    private static void Apply(ColonyViewDelta delta)
    {
        var time = Map.AsyncTime();
        time.mapTicks = lastDeltaTicks = delta.mapTicks;
        lastDeltaAt = Time.realtimeSinceStartup;
        time.DesiredTimeSpeed = (TimeSpeed)delta.timeSpeed;

        if (DefDatabase<WeatherDef>.GetNamedSilentFail(delta.weather) is { } weather && Map.weatherManager.curWeather != weather)
            Map.weatherManager.TransitionTo(weather);
        Map.weatherManager.curWeatherAge = (int)WeatherManager.TransitionTicks + 1;

        foreach (var cell in delta.terrain)
            Try(() => SetTerrain(cell));
        foreach (var cell in delta.roofs)
            Try(() => Map.roofGrid.SetRoof(
                Map.cellIndices.IndexToCell(cell.index),
                DefDatabase<RoofDef>.GetNamedSilentFail(cell.def)
            ));

        foreach (var id in delta.removed)
            Try(() => Remove(id));
        foreach (var data in delta.added)
            Try(() => Add(data));
        foreach (var info in delta.changed)
            Try(() => Change(info));
        foreach (var info in delta.pawns)
            Try(() => ChangePawn(info, delta.ownerMs / 1000.0));
        foreach (var activity in delta.activities)
            activities[activity.id] = activity.text;
        foreach (var strike in delta.strikes)
            Try(() => Strike(strike));
        foreach (var index in delta.unfogged)
            Try(() => Map.fogGrid.UnfogWorker(Map.cellIndices.IndexToCell(index)));

        foreach (var shot in delta.shots)
            shots.Add((shot, Time.realtimeSinceStartup));
    }

    /// One thing that can't be shown, for example because of a mod, shouldn't break the rest
    private static void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Log.ErrorOnce($"Multiplayer: couldn't update the view of another colony: {e}", e.StackTrace?.GetHashCode() ?? 0);
        }
    }

    private static void SetTerrain(ViewedCell cell)
    {
        if (DefDatabase<TerrainDef>.GetNamedSilentFail(cell.def) is { } terrain)
            Map.terrainGrid.SetTerrain(Map.cellIndices.IndexToCell(cell.index), terrain);
    }

    private static void Remove(int id, bool replaced = false)
    {
        if (!replaced)
        {
            activities.Remove(id);
            pawnStates.Remove(id);
            motions.Remove(id);
            positions.Remove(id);
        }

        if (!things.TryGetValue(id, out var thing)) return;
        things.Remove(id);
        if (!thing.Spawned) return;

        // Otherwise the pawn would drop it here
        if (thing is Pawn pawn)
            pawn.carryTracker?.innerContainer.Clear();

        Find.Selector.Deselect(thing);
        thing.DeSpawn();
    }

    private static void Add(byte[] data)
    {
        var thing = ReadThing(data);
        if (thing == null || ColonyViewExtras.IsBroken(thing)) return;

        things.TryGetValue(thing.thingIDNumber, out var previous);
        var wasSelected = previous != null && Find.Selector.IsSelected(previous);

        if (previous != null)
            Remove(thing.thingIDNumber, replaced: true);

        // Just got out, the update of what they were in comes later
        if (thing is Pawn)
            foreach (var transporter in Map.listerThings.ThingsInGroup(ThingRequestGroup.Transporter))
                if (transporter.TryGetComp<CompTransporter>()?.innerContainer is { } inside)
                    foreach (var copy in inside.Where(t => t.thingIDNumber == thing.thingIDNumber).ToList())
                        inside.Remove(copy);

        GenSpawn.Spawn(thing, thing.Position, Map, thing.Rotation, WipeMode.Vanish, respawningAfterLoad: true);
        things[thing.thingIDNumber] = thing;

        if (thing is Pawn pawn)
        {
            FixIdeo(pawn);
        }

        if (wasSelected)
            Find.Selector.Select(thing, playSound: false, forceDesignatorDeselect: false);
    }

    private static void Change(ViewedThing info)
    {
        if (!things.TryGetValue(info.id, out var thing) || !thing.Spawned) return;

        var cell = new IntVec3(info.x, 0, info.z);
        if (thing.Position != cell)
            thing.Position = cell;
        if (thing.Rotation.AsByte != info.rotation)
            thing.Rotation = new Rot4(info.rotation);

        thing.stackCount = info.stackCount;
        if (info.hitPoints >= 0 && thing.def.useHitPoints)
            thing.hitPointsInt = info.hitPoints;

        if (thing is Plant plant)
            plant.growthInt = info.extra / 255f;

        if (thing is Building_Door door)
        {
            door.openInt = info.extra != 0;
            door.ticksSinceOpen = door.openInt ? door.TicksToOpenNow : 0;
        }

        thing.DirtyMapMesh(Map);
    }

    private static void ChangePawn(ViewedPawn info, double time)
    {
        pawnStates[info.id] = info;
        if (!motions.TryGetValue(info.id, out var motion))
            motion = motions[info.id] = new ViewedMotion();
        motion.Add(new ViewedMotion.Sample(time,
            info.x + 0.5f + info.offsetX / ViewedPawn.OffsetScale,
            info.z + 0.5f + info.offsetZ / ViewedPawn.OffsetScale,
            info.rotation), clock.MaxGap);

        if (!things.TryGetValue(info.id, out var thing) || thing is not Pawn { Spawned: true } pawn) return;

        var cell = new IntVec3(info.x, 0, info.z);
        if (pawn.Position != cell)
            pawn.Position = cell;

        // The owner decides, whatever our own rules or mods make of the pawn's condition
        if (!pawn.Dead && pawn.Downed != info.downed)
            pawn.health.healthState = info.downed ? PawnHealthState.Down : PawnHealthState.Mobile;

        if (pawn.drafter != null)
            pawn.drafter.draftedInt = info.drafted;
        if (pawn.jobs != null)
            pawn.jobs.posture = (PawnPosture)info.posture;

        if (pawn.stances != null)
            pawn.stances.curStance = info.aiming
                ? new Stance_Cooldown(60, new IntVec3(info.aimX, 0, info.aimZ), pawn.equipment?.PrimaryEq?.PrimaryVerb) { stanceTracker = pawn.stances }
                : new Stance_Mobile { stanceTracker = pawn.stances };
    }

    private static void DrawShots()
    {
        shots.RemoveAll(s => Time.realtimeSinceStartup > s.startedAt + s.shot.seconds);
        if (Find.CurrentMap != Map || WorldRendererUtility.WorldSelected) return;

        foreach (var (shot, startedAt) in shots)
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(shot.projectile);
            if (def?.graphicData == null) continue;

            var from = new Vector3(shot.fromX, 0, shot.fromZ);
            var to = new Vector3(shot.toX, 0, shot.toZ);
            var pos = Vector3.Lerp(from, to, (Time.realtimeSinceStartup - startedAt) / Math.Max(shot.seconds, 0.01f));
            pos.y = AltitudeLayer.Projectile.AltitudeFor();

            var direction = to - from;
            Graphics.DrawMesh(
                MeshPool.GridPlane(def.graphicData.drawSize),
                pos,
                direction == Vector3.zero ? Quaternion.identity : Quaternion.LookRotation(direction),
                def.DrawMatSingle,
                0
            );
        }
    }

    public static void Close()
    {
        if (settlementId != -1 && Multiplayer.Client?.State == ConnectionStateEnum.ClientPlaying)
            Multiplayer.Client.Send(new ClientColonyWatchPacket(settlementId, false));

        RemoveMap();
        Forget();
    }

    private static void ClearState()
    {
        activities.Clear();
        shots.Clear();
        pawnStates.Clear();
        motions.Clear();
        positions.Clear();
        clock = new ViewClock();
        lastDeltaAt = Time.realtimeSinceStartup;
    }

    private static void Forget()
    {
        Map = null;
        game = null;
        settlementId = -1;
        live = loading = hidden = false;
        onReady = null;
        pending.Clear();
        things.Clear();
        ClearState();
    }

    private static void RemoveMap()
    {
        if (Map == null) return;

        if (hidden)
            Reveal();

        var map = Map;
        Map = null;

        if (Current.Game == game)
            Discard(map);

        things.Clear();
        ClearState();
    }

    /// Doesn't go through the game's way of removing maps, which would add the other player's pawns to our world
    private static void Discard(Map map)
    {
        if (map == null) return;

        using var _ = new ApplyScope();
        var maps = Current.Game.maps;

        Find.Selector.selected.RemoveAll(o => o is Thing t && t.MapHeld == map || o is Zone z && z.Map == map);

        if (Current.Game.currentMapIndex == maps.IndexOf(map))
        {
            Current.Game.currentMapIndex = (sbyte)(maps.Count > 1 ? 0 : -1);
            Find.World.renderer.wantedMode = WorldRenderMode.Planet;
        }

        maps.Remove(map);
        Multiplayer.game.asyncTimeComps.RemoveAll(c => c.map == map);
        Multiplayer.game.mapComps.RemoveAll(c => c.map == map);
        Find.ColonistBar.MarkColonistsDirty();

        Try(() => map.mapDrawer?.Dispose());
        Try(() => map.Dispose());
    }

    private static sbyte placeholderIndex;
    private static bool viewedWhenHidden;
    private static WorldRenderMode renderModeWhenHidden;

    /// Keeps the map away from everything that belongs to our own simulation or save until the result is disposed
    public static HideScope Hide()
    {
        if (Map == null || hidden || Current.Game != game) return default;

        var maps = Current.Game.maps;
        var index = maps.IndexOf(Map);

        // Our own maps have to keep their indices
        if (index != maps.Count - 1)
        {
            Log.Error("Multiplayer: the viewed map isn't the last one");
            Close();
            return default;
        }

        maps.RemoveAt(index);
        hidden = true;

        viewedWhenHidden = Current.Game.currentMapIndex == index;
        if (viewedWhenHidden)
        {
            placeholderIndex = (sbyte)(maps.Count > 0 ? 0 : -1);
            Current.Game.currentMapIndex = placeholderIndex;
            renderModeWhenHidden = Find.World.renderer.wantedMode;
        }

        return new HideScope(true);
    }

    private static void Reveal()
    {
        if (!hidden) return;
        hidden = false;
        if (Map == null || Current.Game != game) return;

        Current.Game.maps.Add(Map);

        // Unless something switched to another map in the meantime
        if (viewedWhenHidden && Current.Game.currentMapIndex == placeholderIndex)
        {
            Current.Game.currentMapIndex = (sbyte)(Current.Game.maps.Count - 1);
            Find.World.renderer.wantedMode = renderModeWhenHidden;
        }
    }

    public readonly struct HideScope(bool active) : IDisposable
    {
        public void Dispose()
        {
            if (active) Reveal();
        }
    }

    private readonly struct ApplyScope : IDisposable
    {
        private readonly bool prevApplying, prevDontSync, prevLocalIds;

        public ApplyScope()
        {
            prevApplying = Applying;
            prevDontSync = Multiplayer.dontSync;
            prevLocalIds = UniqueIdsPatch.useLocalIdsOverride;

            Applying = Multiplayer.dontSync = UniqueIdsPatch.useLocalIdsOverride = true;
            Rand.PushState();
        }

        public void Dispose()
        {
            Rand.PopState();
            Applying = prevApplying;
            Multiplayer.dontSync = prevDontSync;
            UniqueIdsPatch.useLocalIdsOverride = prevLocalIds;
        }
    }
}

/// Whatever adds or removes one of our own maps relies on their indices
[HarmonyPatch]
static class CloseViewWhenMapsChange
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Game), nameof(Game.AddMap));
        yield return AccessTools.Method(typeof(Game), nameof(Game.DeinitAndRemoveMap));
    }

    static void Prefix()
    {
        if (ColonyView.Map != null && !ColonyView.Applying)
            ColonyView.Close();
    }
}

[HarmonyPatch(typeof(Game), nameof(Game.DeinitAndRemoveMap))]
static class VisitorsLeaveRemovedMap
{
    static void Prefix(Map map)
    {
        if (ColonySync.Active && !ColonyView.IsView(map))
            ColonyVisits.SendEverybodyHome(map);
    }
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.GetJobReport))]
static class ViewedPawnActivity
{
    static bool Prefix(Pawn __instance, ref string __result)
    {
        if (ColonyView.Map == null || !ColonyView.IsView(__instance.Map)) return true;
        __result = ColonyView.ActivityOf(__instance);
        return false;
    }
}

/// Things of other players often refer to something that only exists in their world
[HarmonyPatch(typeof(Log), nameof(Log.Error), typeof(string))]
static class ExpectMissingReferences
{
    [HarmonyPatch(typeof(Log), nameof(Log.Warning), typeof(string))]
    static class Warnings
    {
        // Also about what gets replaced by a default afterwards, like the ideoligion
        static bool Prefix() =>
            Scribe.mode is not (LoadSaveMode.ResolvingCrossRefs or LoadSaveMode.PostLoadInit) ||
            !ColonyView.Applying && !ColonyVisits.LoadingForeign;
    }

    static bool Prefix() =>
        Scribe.mode != LoadSaveMode.ResolvingCrossRefs || !ColonyView.Applying && !ColonyVisits.LoadingForeign;
}

/// Nobody needs to know what a map is worth that's only looked at
[HarmonyPatch(typeof(WealthWatcher), nameof(WealthWatcher.ForceRecount))]
static class NoWealthOfViewedMap
{
    static bool Prefix() => !ColonyView.Applying;
}
