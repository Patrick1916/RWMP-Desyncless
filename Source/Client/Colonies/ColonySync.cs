using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Ionic.Zlib;
using Multiplayer.Client.Factions;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// Client side of <see cref="ServerSettings.separateColonies"/>. This client only simulates its own world. The other
/// players' factions exist in it as stand-ins, with settlements that have no map, and change only through commands
/// from the server.
/// </summary>
public static class ColonySync
{
    public static bool Active => Multiplayer.Client != null && Multiplayer.session is { separateColonies: true };

    private static int Slot => Multiplayer.session.colonySlot;

    /// Whether this client is the one simulating the player faction. Depends on nothing but the id, so that the answer
    /// is the same when commands are replayed.
    public static bool IsOwn(int factionId) => ColonyManager.SlotOf(factionId) == Slot;

    /// Whether the faction is a stand-in for another player
    public static bool IsForeign(Faction faction) =>
        Active && faction is { IsPlayer: true } && faction != Multiplayer.WorldComp.spectatorFaction &&
        !IsOwn(faction.loadID);

    public static bool IsOnline(Faction faction) =>
        Multiplayer.session.players.Any(p => p.factionId == faction.loadID && p.status == PlayerStatus.Playing);

    /// The id other players know one of our maps by
    public static int SharedIdOf(Map map) =>
        map.Parent is Settlement settlement && IsOwnPlayer(settlement.Faction)
            ? settlement.ID
            : map.uniqueID + ColonyManager.CampIdOffset;

    public static Map FindSharedMap(int id) =>
        Find.Maps.FirstOrDefault(m => !ColonyView.IsView(m) && SharedIdOf(m) == id);

    private static bool IsOwnPlayer(Faction faction) => faction is { IsPlayer: true } && IsOwn(faction.loadID);

    /// <summary>
    /// Turns the world somebody else started in into the beginning of our own.
    /// </summary>
    public static void PrepareFreshWorld()
    {
        // Give this colony its own range of ids
        foreach (var field in typeof(UniqueIDsManager).GetFields(
                     BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            if (field.FieldType == typeof(int) && field.Name.StartsWith("next"))
                field.SetValue(Find.UniqueIDsManager,
                    (int)field.GetValue(Find.UniqueIDsManager) % ColonyManager.IdsPerSlot + Slot * ColonyManager.IdsPerSlot);

        Multiplayer.WorldComp.waitingFor = "";

        // These belong to the player whose world it was
        foreach (var quest in Find.QuestManager.QuestsListForReading.ToList())
            TryCleanup(() => Find.QuestManager.Remove(quest), quest);

        foreach (var caravan in Find.WorldObjects.Caravans.Where(c => c.Faction is { IsPlayer: true }).ToList())
            TryCleanup(() =>
            {
                caravan.RemoveAllPawns();
                caravan.Destroy();
            }, caravan);

        // They only exist in the other player's world and affect this one from there, see ColonyConditionMarker
        foreach (var site in Find.WorldObjects.Sites.Where(s => s.parts.Any(p => p.conditionCauser != null)).ToList())
            TryCleanup(site.Destroy, site);
        foreach (var marker in Find.WorldObjects.AllWorldObjects.OfType<ColonyConditionMarker>().ToList())
            TryCleanup(marker.Destroy, marker);

        // They'd land here
        foreach (var obj in Find.WorldObjects.AllWorldObjects
                     .Where(o => o is Gravship or TravellingTransporters && o.Faction is { IsPlayer: true }).ToList())
            TryCleanup(obj.Destroy, obj);

        if (Find.GravshipController is { } controller)
        {
            controller.gravship = null;
            controller.map = null;
            controller.landingMap = null;
            controller.landingMarker = null;
        }

        foreach (var (name, action) in ColonyWorldReset.Steps().ToList())
            TryCleanup(action, name);

        Find.LetterStack.letters.Clear();
        Multiplayer.WorldComp.hostileTo.Clear();
        Multiplayer.WorldComp.hostileFrom.Clear();
        Multiplayer.WorldComp.awayPawns.Clear();
        Multiplayer.WorldComp.gravshipTickOffset = Multiplayer.WorldComp.gravshipStartAbsTick = 0;
        Find.World.renderer.wantedMode = WorldRenderMode.Planet;
    }

    private static void TryCleanup(Action action, object obj)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Log.Error($"Multiplayer: couldn't remove {obj} from the new colony's world: {e}");
        }
    }

    /// <summary>
    /// Saves this colony on the server. Unlike a join point, this doesn't reload the game.
    /// </summary>
    public static void UploadSnapshot(GameDataSnapshot snapshot = null)
    {
        if (!Active || TickPatch.Simulating || Multiplayer.IsReplay ||
            Multiplayer.Client.State != ConnectionStateEnum.ClientPlaying)
            return;

        snapshot ??= SaveLoad.CreateGameDataSnapshot(SaveLoad.SaveGameData(), true);

        // Commands which have arrived but weren't executed yet aren't part of the snapshot
        var executedCmds = Multiplayer.session.receivedCmds - TickPatch.AllTickables.Sum(t => t.Cmds.Count);
        var client = Multiplayer.Client;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            var packet = new ClientColonySnapshotPacket
            {
                tick = snapshot.CachedAtTime,
                executedCmds = executedCmds,
                savedGame = GZipStream.CompressBuffer(snapshot.GameData),
                sessionData = GZipStream.CompressBuffer(snapshot.SessionData),
                mapData = snapshot.MapData.ToDictionary(kv => kv.Key, kv => GZipStream.CompressBuffer(kv.Value))
            }.Serialize();

            OnMainThread.Enqueue(() =>
            {
                // Could have disconnected or started reloading in the meantime
                if (Multiplayer.Client == client && client.State == ConnectionStateEnum.ClientPlaying)
                    client.SendFragmented(packet);
            });
        });
    }

    private const float StateInterval = 5f;
    private static float nextStateAt;
    private static int lastMapCount;
    private static ConnectionBase stateSentTo;
    private static byte[] lastState;

    /// Tells the others about changes to our faction, settlements and caravans
    public static void Update()
    {
        if (!Active || TickPatch.Simulating || Multiplayer.IsReplay || Multiplayer.reloading ||
            Multiplayer.game == null ||
            Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting ||
            Multiplayer.Client.State != ConnectionStateEnum.ClientPlaying ||
            Time.realtimeSinceStartup < nextStateAt && Find.Maps.Count == lastMapCount)
            return;

        // Others should hear about a new camp before they open their own on the same tile
        lastMapCount = Find.Maps.Count;
        nextStateAt = Time.realtimeSinceStartup + StateInterval;

        var faction = Multiplayer.RealPlayerFaction;
        if (faction == null || faction == Multiplayer.WorldComp.spectatorFaction || IsForeign(faction))
            return;

        var state = StateOf(faction);
        var serialized = state.Serialize();
        if (stateSentTo == Multiplayer.Client && lastState != null && lastState.SequenceEqual(serialized))
            return;

        stateSentTo = Multiplayer.Client;
        lastState = serialized;
        Multiplayer.Client.SendFragmented(new ClientColonyStatePacket(state).Serialize());
    }

    private static ColonyState StateOf(Faction faction)
    {
        Color32 color = faction.Color;

        return new ColonyState
        {
            factionId = faction.loadID,
            factionName = Shorten(faction.Name),
            r = color.r,
            g = color.g,
            b = color.b,
            settlements = Find.WorldObjects.Settlements
                .Where(s => s.Faction == faction)
                .Select(s => ToNet(s, s.Name))
                .Take(ColonyState.MaxWorldObjects)
                .ToList(),
            caravans = Find.WorldObjects.Caravans
                .Where(c => c.Faction == faction)
                .Select(c => ToNet(c, c.Name))
                .Take(ColonyState.MaxWorldObjects)
                .ToList(),
            hostileTo = Multiplayer.WorldComp.hostileTo.ToList(),
            camps = Find.Maps
                .Where(m => !ColonyView.IsView(m) && m is { IsPocketMap: false, Parent: { } parent } &&
                            SharedIdOf(m) != parent.ID && m.Tile.Valid)
                .Select(m => new ColonyWorldObject(
                    SharedIdOf(m), m.Tile.tileId, m.Tile.layerId, Shorten(m.Parent.Label)))
                .Take(ColonyState.MaxWorldObjects)
                .ToList(),
            conditionCausers = ColonyConditionMarker.OwnCausers()
        };
    }

    private static ColonyWorldObject ToNet(WorldObject obj, string name) =>
        new(obj.ID, obj.Tile.tileId, obj.Tile.layerId, Shorten(name));

    private static string Shorten(string s) =>
        s == null ? "" : s.Length > ColonyState.MaxNameLength ? s.Substring(0, ColonyState.MaxNameLength) : s;

    /// Doesn't depend on who is looking, as this is used when executing commands
    private static Faction OwnFaction => Find.FactionManager.AllFactions.FirstOrDefault(f =>
        IsOwnPlayer(f) && f != Multiplayer.WorldComp.spectatorFaction);

    /// Executed as a command
    public static void ApplyState(ColonyState state)
    {
        if (IsOwn(state.factionId)) return;

        var color = (Color)new Color32(state.r, state.g, state.b, 255);
        var faction = Find.FactionManager.GetById(state.factionId) ??
                      FactionCreator.NewFactionWithIdeo(
                          state.factionName, color, FactionDefOf.PlayerColony, new IdeologyData(), state.factionId);

        faction.Name = state.factionName;
        faction.color = color;

        ColonyRelations.Apply(OwnFaction, faction, state.hostileTo.Any(IsOwn));

        ApplyWorldObjects(
            state.settlements,
            Find.WorldObjects.Settlements.Where(s => s.Faction == faction && !s.HasMap).ToList(),
            WorldObjectDefOf.Settlement,
            faction,
            // Empty until the player has named it
            (settlement, name) => settlement.Name = name.NullOrEmpty() ? state.factionName : name
        );

        ApplyWorldObjects(
            state.caravans,
            Find.WorldObjects.AllWorldObjects.OfType<ColonyCaravanMarker>().Where(c => c.Faction == faction).ToList(),
            ColonyCaravanMarker.Def,
            faction,
            (caravan, name) => caravan.name = name
        );

        ApplyWorldObjects(
            state.camps,
            Find.WorldObjects.AllWorldObjects.OfType<ColonyCampMarker>().Where(c => c.Faction == faction).ToList(),
            ColonyCampMarker.Def,
            faction,
            (camp, name) => camp.name = name
        );

        ColonyConditionMarker.Apply(state.conditionCausers, faction);
    }

    private static void ApplyWorldObjects<T>(List<ColonyWorldObject> wanted, List<T> existing, WorldObjectDef def,
        Faction faction, Action<T, string> setName) where T : WorldObject
    {
        foreach (var obj in existing)
            if (wanted.All(w => w.id != obj.ID))
                obj.Destroy();

        foreach (var info in wanted)
        {
            var tile = new PlanetTile(info.tile, info.layer);
            var obj = existing.FirstOrDefault(o => o.ID == info.id);

            if (obj == null)
            {
                obj = (T)WorldObjectMaker.MakeWorldObject(def);
                obj.ID = info.id;
                obj.Tile = tile;
                obj.SetFaction(faction);
                setName(obj, info.name);
                Find.WorldObjects.Add(obj);
                continue;
            }

            if (obj.Tile != tile)
                obj.Tile = tile;
            setName(obj, info.name);
        }
    }
}
