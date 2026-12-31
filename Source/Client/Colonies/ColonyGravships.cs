using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// Every player can have their own gravship, which only exists in their own world. The others see the maps it leaves
/// and lands on like any other, see <see cref="ColonySync"/>.
/// </summary>
public static class ColonyGravships
{
    /// With async time, a map's clock can be far away from the world's. If the ship leaves no map behind, the clock would
    /// jump when it lands, and with it cooldowns, food and everything else that depends on it.
    public static bool TryGetArrivalTime(Map map, out int mapTicks, out int gameStartAbsTick)
    {
        var comp = Multiplayer.WorldComp;
        mapTicks = Multiplayer.AsyncWorldTime.worldTicks + comp.gravshipTickOffset;
        gameStartAbsTick = comp.gravshipStartAbsTick;

        return ColonySync.Active && Multiplayer.GameComp.asyncTime && comp.gravshipStartAbsTick != 0 &&
               Find.WorldObjects.AllWorldObjects.OfType<Gravship>().Any(g => g.destinationTile == map.Tile);
    }
}

[HarmonyPatch(typeof(WorldComponent_GravshipController), nameof(WorldComponent_GravshipController.RemoveGravshipFromMap))]
static class RememberGravshipTime
{
    static void Prefix(Building_GravEngine engine)
    {
        if (!ColonySync.Active || engine?.Map?.AsyncTime() is not { } time) return;

        Multiplayer.WorldComp.gravshipTickOffset = time.mapTicks - Multiplayer.AsyncWorldTime.worldTicks;
        Multiplayer.WorldComp.gravshipStartAbsTick = time.GameStartAbsTick;
    }
}

/// Visitors who aren't on board go home. The game would treat them as left behind.
[HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.AbandonMap))]
static class VisitorsLeaveBeforeMapIsAbandoned
{
    static void Prefix(Map map)
    {
        if (ColonySync.Active && map != null && !ColonyView.IsView(map))
            ColonyVisits.SendEverybodyHome(map);
    }
}

/// The cutscenes end in the interface, at a moment that replaying the commands after reconnecting doesn't reproduce.
/// Commands given to the flying or landed ship could then come too early, so continue from a save made after it.
[HarmonyPatch]
static class SaveAfterGravshipCutscene
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(WorldComponent_GravshipController), nameof(WorldComponent_GravshipController.TakeoffEnded));
        yield return AccessTools.Method(typeof(WorldComponent_GravshipController), nameof(WorldComponent_GravshipController.LandingEnded));
    }

    static void Postfix()
    {
        if (ColonySync.Active && !TickPatch.Simulating && !Multiplayer.IsReplay)
            LongEventHandler.QueueLongEvent(() => ColonySync.UploadSnapshot(), "MpSaving", false, null);
    }
}
