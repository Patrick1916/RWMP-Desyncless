using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace Multiplayer.Client.Patches
{
    [HarmonyPatch(typeof(AnomalyUtility), nameof(AnomalyUtility.TryGetNearbyUnseenCell))]
    static class AnomalyUtility_TryGetNearbyUnseenCell
    {
        // Discards the result from CurrentViewRect and calls EmptyCellRect
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            var target = AccessTools.PropertyGetter(typeof(CameraDriver), nameof(CameraDriver.CurrentViewRect));
            var replace = AccessTools.Method(typeof(AnomalyUtility_TryGetNearbyUnseenCell), nameof(EmptyCellRect));

            foreach (var inst in insts)
            {
                yield return inst;

                if (inst.operand as MethodInfo == target)
                {
                    yield return new CodeInstruction(OpCodes.Pop);
                    yield return new CodeInstruction(OpCodes.Call, replace);
                }
            }
        }

        static CellRect EmptyCellRect()
        {
            return Multiplayer.Client != null ? CellRect.Empty : Find.CameraDriver.CurrentViewRect;
        }

        static void Prefix() => Rand.PushState(Find.TickManager.TicksAbs);
        static void Postfix() => Rand.PopState();
    }

    // #855: vanilla moves the offering out of the invoker's inventory while enumerating it; moving a whole stack
    // throws (collection modified) and the psychic ritual never completes. Same logic over a snapshot.
    [HarmonyPatch(typeof(PsychicRitualToil_InvokeHorax), nameof(PsychicRitualToil_InvokeHorax.HoldRequiredOfferings))]
    static class PsychicRitualToil_InvokeHorax_HoldRequiredOfferings
    {
        static bool Prefix(PsychicRitualToil_InvokeHorax __instance, PsychicRitual psychicRitual)
        {
            var offering = __instance.requiredOffering;
            if (offering == null)
                return false;

            foreach (Pawn pawn in psychicRitual.assignments.AssignedPawns(__instance.invokerRole))
                foreach (Thing thing in pawn.inventory.GetDirectlyHeldThings().ToList())
                    if (offering.filter.Allows(thing))
                        pawn.inventory.innerContainer.TryTransferToContainer(thing, pawn.carryTracker.innerContainer,
                            Mathf.CeilToInt(offering.GetBaseCount()));

            return false;
        }
    }
}