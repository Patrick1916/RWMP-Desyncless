using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld.Planet;
using RimWorld.QuestGen;

namespace Multiplayer.Client.Colonies;

/// Trade requests should come from settlements that can trade. The game only leaves out Faction.OfPlayer's.
/// Settlement.Visitable stays as it is everywhere else, as visits to other players depend on it.
static class NoQuestsFromForeignSettlements
{
    private static bool choosing;

    [HarmonyPatch]
    static class Choosing
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(QuestNode_GetNearbySettlement), nameof(QuestNode_GetNearbySettlement.RunInt));
            yield return AccessTools.Method(typeof(QuestNode_GetNearbySettlement), nameof(QuestNode_GetNearbySettlement.TestRunInt));
        }

        static void Prefix() => choosing = true;
        static void Finalizer() => choosing = false;
    }

    [HarmonyPatch(typeof(Settlement), nameof(Settlement.Visitable), MethodType.Getter)]
    static class Visitable
    {
        static void Postfix(Settlement __instance, ref bool __result)
        {
            if (choosing && ColonySync.IsForeign(__instance.Faction))
                __result = false;
        }
    }
}
