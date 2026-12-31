using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Multiplayer.Client.Colonies;

/// Moves pawns along the way their owner's game reported, the game itself would jump from cell to cell
[HarmonyPatch(typeof(PawnTweener), nameof(PawnTweener.PreDrawPosCalculation))]
static class ViewedPawnPosition
{
    [HarmonyPriority(Priority.First)]
    static bool Prefix(PawnTweener __instance)
    {
        if (ColonyView.Map == null || !ColonyView.IsView(__instance.pawn.Map) ||
            !ColonyView.TryGetPosition(__instance.pawn, out var position))
            return true;

        __instance.lastTickSpringPos = __instance.tweenedPos;
        __instance.tweenedPos = position;
        __instance.lastDrawFrame = Time.frameCount;
        return false;
    }
}

/// Whether a weapon is visible depends on what the pawn is doing, which only its owner's game knows
[HarmonyPatch(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawEquipmentAndApparelExtras))]
static class ViewedPawnWeapon
{
    static bool Prefix(Pawn pawn, Vector3 drawPos, Rot4 facing, PawnRenderFlags flags)
    {
        if (ColonyView.Map == null || !ColonyView.IsView(pawn.Map) || (flags & PawnRenderFlags.Portrait) != 0 ||
            ColonyView.StateOf(pawn) is not { } state)
            return true;

        if (pawn.apparel != null)
            foreach (var apparel in pawn.apparel.WornApparel)
                apparel.DrawWornExtras();

        if (!state.aiming && !state.weaponInHand || pawn.Dead) return false;

        // Also when unarmed
        if (pawn.equipment?.Primary is not { } weapon) return false;

        var distance = pawn.ageTracker.CurLifeStage.equipmentDrawDistanceFactor;
        var pos = drawPos + new Vector3(0f, facing == Rot4.North ? -0.0029f : 0.0347f, 0f);

        if (state.aiming && (flags & PawnRenderFlags.NeverAimWeapon) == 0)
        {
            var direction = new Vector3(state.aimX + 0.5f, 0f, state.aimZ + 0.5f) - drawPos;
            direction.y = 0f;
            var angle = direction.sqrMagnitude > 0.001f ? direction.AngleFlat() : facing.AsAngle;
            PawnRenderUtility.DrawEquipmentAiming(weapon, pos + new Vector3(0f, 0f, 0.4f * distance).RotatedBy(angle), angle);
        }
        else
        {
            PawnRenderUtility.DrawCarriedWeapon(weapon, pos, facing, distance);
        }

        return false;
    }
}

/// <summary>
/// Orders given on another player's map are carried out by its owner. Something the interface does directly, like many
/// tools of the development mode, would only change our copy, which would then show something that's not true.
/// </summary>
[HarmonyPatch]
static class ViewIsReadOnly
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var method in AccessTools.GetDeclaredMethods(typeof(Pawn_HealthTracker)))
            if (method.ReturnType == typeof(void) && method.Name is nameof(Pawn_HealthTracker.AddHediff)
                    or nameof(Pawn_HealthTracker.RemoveHediff) or nameof(Pawn_HealthTracker.RemoveAllHediffs)
                    or nameof(Pawn_HealthTracker.RestorePart) or nameof(Pawn_HealthTracker.Reset))
                yield return method;

        yield return AccessTools.DeclaredMethod(typeof(Hediff), nameof(Hediff.Heal));
        yield return AccessTools.DeclaredMethod(typeof(Hediff_Injury), nameof(Hediff_Injury.Heal));
        yield return AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.Destroy));
        yield return AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Destroy));
        yield return AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Kill));
        yield return AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.SetFaction));
        yield return AccessTools.DeclaredMethod(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob));
    }

    [HarmonyPriority(Priority.Last)]
    static bool Prefix(object __instance, bool __runOriginal) =>
        !__runOriginal || !IsReadOnly(__instance switch
        {
            Thing thing => thing,
            Pawn_HealthTracker health => health.pawn,
            Hediff hediff => hediff.pawn,
            Pawn_JobTracker jobs => jobs.pawn,
            _ => null
        });

    public static bool IsReadOnly(Thing thing)
    {
        if (ColonyView.Map == null || ColonyView.Applying || thing == null || !ColonyView.IsView(thing.MapHeld)) return false;

        Messages.Message("MpColonyViewReadOnly".Translate(), MessageTypeDefOf.RejectInput, false);
        return true;
    }
}

[HarmonyPatch(typeof(Thing), nameof(Thing.TakeDamage))]
static class ViewTakesNoDamage
{
    static bool Prefix(Thing __instance, ref DamageWorker.DamageResult __result)
    {
        if (!ViewIsReadOnly.IsReadOnly(__instance)) return true;
        __result = new DamageWorker.DamageResult();
        return false;
    }
}

/// The health tab can remove conditions in development mode. That's not known to the original mod either.
[HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.RemoveHediff))]
public static class RemoveHediffFromInterface
{
    [HarmonyPriority(Priority.First)]
    static bool Prefix(Pawn_HealthTracker __instance, Hediff hediff)
    {
        if (!Multiplayer.ShouldSync || ColonyView.Applying || hediff == null || __instance.pawn is not { Spawned: true } pawn)
            return true;

        Remove(pawn, hediff.loadID);
        return false;
    }

    [SyncMethod(debugOnly = true)]
    public static void Remove(Pawn pawn, int hediffId)
    {
        if (pawn?.health.hediffSet.hediffs.FirstOrDefault(h => h.loadID == hediffId) is { } hediff)
            pawn.health.RemoveHediff(hediff);
    }
}
