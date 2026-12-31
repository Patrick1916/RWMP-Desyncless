using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Multiplayer.Client.Util;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Client.Colonies;

/// A map another player has open which isn't one of their settlements, like a camp. There's only one map per tile: going
/// there means going to that player's map.
public class ColonyCampMarker : MapParent
{
    public static WorldObjectDef Def => DefDatabase<WorldObjectDef>.GetNamed("MpColonyCamp");

    public string name;
    private Material cachedMat;
    private Color cachedColor;

    public override string Label => "MpColonyCaravanOf".Translate(name, Faction?.Name ?? "");

    public override Texture2D ExpandingIcon => WorldObjectDefOf.Camp.ExpandingIconTexture;

    public override Color ExpandingIconColor => Faction?.Color ?? Color.white;

    public override bool UseGenericEnterMapFloatMenuOption => false;

    public override Material Material
    {
        get
        {
            if (cachedMat == null || cachedColor != ExpandingIconColor)
            {
                cachedColor = ExpandingIconColor;
                cachedMat = MaterialPool.MatFrom(
                    WorldObjectDefOf.Camp.texture,
                    ShaderDatabase.WorldOverlayTransparentLit,
                    cachedColor,
                    WorldMaterials.WorldObjectRenderQueue
                );
            }

            return cachedMat;
        }
    }

    public override bool ShouldRemoveMapNow(out bool alsoRemoveWorldObject)
    {
        alsoRemoveWorldObject = false;
        return false;
    }

    public override IEnumerable<Gizmo> GetGizmos() => ForeignColonyGizmos.For(this);

    public override IEnumerable<Gizmo> GetCaravanGizmos(Caravan caravan) => ColonyVisits.CaravanGizmos(this, caravan);

    public override IEnumerable<FloatMenuOption> GetFloatMenuOptions(Caravan caravan) => [];

    public override IEnumerable<FloatMenuOption> GetTransportersFloatMenuOptions(IEnumerable<IThingHolder> pods,
        Action<PlanetTile, TransportersArrivalAction> launchAction) =>
        ColonyVisits.LaunchOptions(this, pods, launchAction, false);

    public override IEnumerable<FloatMenuOption> GetShuttleFloatMenuOptions(IEnumerable<IThingHolder> pods,
        Action<PlanetTile, TransportersArrivalAction> launchAction) =>
        ColonyVisits.LaunchOptions(this, pods, launchAction, true);

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref name, "name");
    }
}

static class ForeignColonyGizmos
{
    public static IEnumerable<Gizmo> For(MapParent target)
    {
        yield return new Command_Action
        {
            defaultLabel = "MpColonyWatch".Translate(),
            defaultDesc = "MpColonyWatchDesc".Translate(),
            icon = MapParent.ShowMapCommand,
            action = () => ColonyView.Open(target)
        };

        yield return ColonyRelations.Gizmo(target.Faction);

        if (Multiplayer.WorldComp.awayPawns.Count == 0) yield break;

        var recall = new Command_Action
        {
            defaultLabel = "MpColonyRecall".Translate(),
            defaultDesc = "MpColonyRecallDesc".Translate(),
            icon = ContentFinder<Texture2D>.Get("UI/Commands/FormCaravan", false) ?? BaseContent.BadTex,
            action = () => ColonyVisits.Recall(target.Faction)
        };
        if (!ColonySync.IsOnline(target.Faction))
            recall.Disable("MpColonyOffline".Translate(target.Faction.Name));
        yield return recall;
    }
}

[HarmonyPatch(typeof(Settlement), nameof(Settlement.GetGizmos))]
static class ForeignSettlementGizmos
{
    static void Postfix(Settlement __instance, ref IEnumerable<Gizmo> __result)
    {
        if (ColonySync.IsForeign(__instance.Faction))
            __result = ForeignColonyGizmos.For(__instance);
    }
}

/// Opening a second map on the same tile would keep the players apart
[HarmonyPatch]
static class OneMapPerTile
{
    static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(SettleInEmptyTileUtility), nameof(SettleInEmptyTileUtility.SettleCommand));
        yield return AccessTools.Method(typeof(SettleInEmptyTileUtility), nameof(SettleInEmptyTileUtility.SetupCamp));
    }

    static void Postfix(Caravan caravan, Command __result)
    {
        if (!ColonySync.Active) return;

        var here = Find.WorldObjects.AllWorldObjects.Where(o => o.Tile == caravan.Tile).ToList();
        if (here.OfType<ColonyCampMarker>().FirstOrDefault() is { } camp)
            __result?.Disable("MpColonyTileTaken".Translate(camp.Faction.Name));
        else if (here.OfType<ColonyConditionMarker>().FirstOrDefault() is { } marker)
            __result?.Disable("MpColonyConditionInspect".Translate(marker.Range, marker.Faction.Name));
    }
}
