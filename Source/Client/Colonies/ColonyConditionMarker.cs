using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Multiplayer.Common;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// Something in another player's world which causes a game condition around it, like a toxic spewer. It affects our maps
/// too if they're in range. The quest and the place itself only exist in the other player's world: when it's destroyed
/// there, the marker and with it the condition disappear here.
/// </summary>
public class ColonyConditionMarker : WorldObject, IThingHolderTickable
{
    public static WorldObjectDef Def => DefDatabase<WorldObjectDef>.GetNamed("MpColonyCondition");

    // World objects and things are numbered separately, camps use CampIdOffset
    private const int IdOffset = ColonyManager.CampIdOffset + ColonyManager.CampIdOffset / 2;

    private ThingOwner<Thing> held;
    private int range;

    // Doesn't change, so it's not necessary to calculate it on every tick
    private readonly Dictionary<PlanetTile, bool> inRange = new();

    public int Range => range;

    private Material cachedMat;

    public ColonyConditionMarker() => held = new ThingOwner<Thing>(this);

    private Thing Causer => held.Count > 0 ? held[0] : null;
    private CompCauseGameCondition Comp => Causer?.TryGetComp<CompCauseGameCondition>();
    private SitePartDef PartDef => DefDatabase<SitePartDef>.AllDefs.FirstOrDefault(d => Causer != null && d.conditionCauserDef == Causer.def);

    // It must not look for maps itself, see Tick
    public bool ShouldTickContents => false;
    public ThingOwner GetDirectlyHeldThings() => held;
    public void GetChildHolders(List<IThingHolder> outChildren) =>
        ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, held);

    #region In the world of the player who has it

    public static List<ColonyConditionCauser> OwnCausers()
    {
        var result = new List<ColonyConditionCauser>();

        // Sites nobody has entered yet
        foreach (var site in Find.WorldObjects.Sites)
            foreach (var part in site.parts)
                if (part.conditionCauser is { Destroyed: false, Spawned: false } thing)
                    Add(thing, site.Tile);

        foreach (var map in Find.Maps)
            if (!ColonyView.IsView(map) && !map.IsPocketMap)
                foreach (var thing in map.listerThings.ThingsInGroup(ThingRequestGroup.ConditionCauser))
                    Add(thing, map.Tile);

        return result.OrderBy(c => c.id).Take(ColonyConditionCauser.MaxCount).ToList();

        void Add(Thing thing, PlanetTile tile)
        {
            if (thing.TryGetComp<CompCauseGameCondition>() is not { Active: true, ConditionDef: not null } comp || comp.Props.worldRange <= 0 ||
                !tile.Valid || thing.def.defName.Length > ColonyConditionCauser.MaxDefNameLength)
                return;

            result.Add(Describe(comp) with
            {
                id = thing.thingIDNumber + IdOffset,
                tile = tile.tileId,
                layer = tile.layerId,
                range = comp.Props.worldRange,
                def = thing.def.defName
            });
        }
    }

    private static ColonyConditionCauser Describe(CompCauseGameCondition comp) => comp switch
    {
        CompCauseGameCondition_ForceWeather c => new() { weather = c.weather?.defName },
        CompCauseGameCondition_PsychicEmanation c => new() { gender = (byte)c.gender, droneLevel = (byte)c.droneLevel },
        CompCauseGameCondition_PsychicSuppression c => new() { gender = (byte)c.gender },
        CompCauseGameCondition_TemperatureOffset c => new() { temperature = c.temperatureOffset },
        _ => new()
    };

    #endregion

    #region In the worlds of the others

    /// Executed as a command
    public static void Apply(List<ColonyConditionCauser> wanted, Faction faction)
    {
        var existing = Find.WorldObjects.AllWorldObjects.OfType<ColonyConditionMarker>().Where(m => m.Faction == faction).ToList();

        foreach (var marker in existing)
            if (wanted.All(w => w.id != marker.ID))
                marker.Destroy();

        foreach (var info in wanted)
        {
            if (existing.FirstOrDefault(m => m.ID == info.id) is { } marker)
            {
                marker.Configure(info);
                continue;
            }

            // Only if the players have different mods
            if (DefDatabase<ThingDef>.GetNamedSilentFail(info.def) is not { } def) continue;

            marker = (ColonyConditionMarker)WorldObjectMaker.MakeWorldObject(Def);
            marker.ID = info.id;
            marker.Tile = new PlanetTile(info.tile, info.layer);
            marker.SetFaction(faction);
            marker.held.TryAdd(ThingMaker.MakeThing(def));

            if (marker.Comp == null) continue;

            marker.Configure(info);
            Find.WorldObjects.Add(marker);
            marker.Announce();
        }
    }

    private void Configure(ColonyConditionCauser info)
    {
        range = info.range;

        var comp = Comp;
        if (comp == null || Describe(comp) == Describe(info)) return;

        switch (comp)
        {
            case CompCauseGameCondition_ForceWeather c:
                c.weather = DefDatabase<WeatherDef>.GetNamedSilentFail(info.weather) ?? c.weather;
                break;
            case CompCauseGameCondition_PsychicEmanation c:
                c.gender = (Gender)info.gender;
                c.droneLevel = (PsychicDroneLevel)info.droneLevel;
                break;
            case CompCauseGameCondition_PsychicSuppression c:
                c.gender = (Gender)info.gender;
                break;
            case CompCauseGameCondition_TemperatureOffset c:
                c.temperatureOffset = info.temperature;
                break;
        }

        comp.ReSetupAllConditions();
    }

    // Only what it does
    private static ColonyConditionCauser Describe(ColonyConditionCauser info) => new()
    {
        weather = info.weather.NullOrEmpty() ? null : info.weather, gender = info.gender, droneLevel = info.droneLevel, temperature = info.temperature
    };

    private void Announce()
    {
        if (!Find.Maps.Any(Affects)) return;

        Find.LetterStack.ReceiveLetter(
            "MpColonyConditionLabel".Translate(Causer.LabelCap),
            "MpColonyCondition".Translate(Faction.Name, Causer.LabelNoCount, Comp.ConditionDef.label),
            LetterDefOf.NegativeEvent,
            new LookTargets(this)
        );
    }

    private bool Affects(Map map)
    {
        if (ColonyView.IsView(map) || map.IsPocketMap || !map.Tile.Valid || map.Tile.layerId != Tile.layerId) return false;

        if (!inRange.TryGetValue(map.Tile, out var result))
            result = inRange[map.Tile] = map.Tile == Tile ||
                Find.WorldGrid.TraversalDistanceBetween(Tile, map.Tile, true, range + 1) <= range;

        return result;
    }

    // Like CompCauseGameCondition.CompTick, which looks for the site it belongs to. The conditions last as long as
    // they're enforced.
    public override void Tick()
    {
        base.Tick();

        if (Comp is not { } comp) return;

        comp.causedConditions.RemoveAll(kv =>
            !Find.Maps.Contains(kv.Key) || kv.Value == null || !kv.Key.gameConditionManager.ActiveConditions.Contains(kv.Value));

        // Creating a condition can't change the maps, but errors in it shouldn't stop the others
        foreach (var map in Find.Maps)
        {
            if (map.AsyncTime() == null || !Affects(map) || GameCondition.MapExcludedByFilter(comp.ConditionDef, map)) continue;

            try
            {
                comp.EnforceConditionOn(map);
            }
            catch (Exception e)
            {
                Log.ErrorOnce($"Multiplayer: couldn't apply {comp.ConditionDef} of {this} to {map}: {e}", ID ^ map.uniqueID);
            }
        }
    }

    public override void Destroy()
    {
        base.Destroy();

        // Shows the game's message that it's gone
        if (Causer is not { } causer) return;
        try
        {
            causer.Destroy();
        }
        catch (Exception e)
        {
            Log.Error($"Multiplayer: couldn't destroy {causer}: {e}");
        }
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Deep.Look(ref held, "held", this);
        Scribe_Values.Look(ref range, "range");

        if (Scribe.mode == LoadSaveMode.PostLoadInit)
            held ??= new ThingOwner<Thing>(this);
    }

    #endregion

    #region Display

    public override string Label => "MpColonyCaravanOf".Translate(Causer?.LabelCapNoCount ?? def.label, Faction?.Name ?? "");

    public override Texture2D ExpandingIcon => PartDef?.ExpandingIconTexture ?? WorldObjectDefOf.Site.ExpandingIconTexture;

    public override Color ExpandingIconColor => Faction?.Color ?? Color.white;

    public override Material Material => cachedMat ??= MaterialPool.MatFrom(
        PartDef?.siteTexture ?? WorldObjectDefOf.Site.texture,
        ShaderDatabase.WorldOverlayTransparentLit,
        Color.white,
        WorldMaterials.WorldObjectRenderQueue
    );

    public override string GetInspectString()
    {
        var text = base.GetInspectString();
        var own = "MpColonyConditionInspect".Translate(range, Faction?.Name ?? "").ToString();
        return text.NullOrEmpty() ? own : $"{text}\n{own}";
    }

    public override void DrawExtraSelectionOverlays()
    {
        base.DrawExtraSelectionOverlays();
        if (range > 0)
            GenDraw.DrawWorldRadiusRing(Tile, range, null);
    }

    #endregion
}
