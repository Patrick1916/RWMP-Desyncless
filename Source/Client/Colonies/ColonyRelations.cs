using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// Each player decides whether they're hostile to another one. As soon as one of them is, both are enemies in both
/// worlds.
/// </summary>
public static class ColonyRelations
{
    private static MultiplayerWorldComp Comp => Multiplayer.WorldComp;

    [SyncMethod]
    public static void SetHostile(Faction other, bool hostile)
    {
        if (!ColonySync.IsForeign(other)) return;

        Comp.hostileTo.Remove(other.loadID);
        if (hostile)
            Comp.hostileTo.Add(other.loadID);

        Refresh(Faction.OfPlayer, other);

        if (!hostile && TickPatch.currentExecutingCmdIssuedBySelf && Comp.hostileFrom.Contains(other.loadID))
            Messages.Message("MpColonyStillHostile".Translate(other.Name), MessageTypeDefOf.CautionInput, false);
    }

    /// Part of executing the other player's state as a command
    public static void Apply(Faction own, Faction other, bool hostile)
    {
        if (own == null || Comp.hostileFrom.Contains(other.loadID) == hostile) return;

        if (hostile)
            Comp.hostileFrom.Add(other.loadID);
        else
            Comp.hostileFrom.Remove(other.loadID);

        Refresh(own, other);
        Messages.Message((hostile ? "MpColonyNowHostile" : "MpColonyNoLongerHostile").Translate(other.Name),
            hostile ? MessageTypeDefOf.ThreatBig : MessageTypeDefOf.PositiveEvent, false);
    }

    private static void Refresh(Faction own, Faction other)
    {
        var kind = Comp.hostileTo.Contains(other.loadID) || Comp.hostileFrom.Contains(other.loadID)
            ? FactionRelationKind.Hostile
            : FactionRelationKind.Neutral;

        own.SetRelation(new FactionRelation(other, kind));

        foreach (var map in Find.Maps)
        {
            map.attackTargetsCache.Notify_FactionHostilityChanged(own, other);
            // Decides which doors can be used
            map.reachability.ClearCache();
        }
    }

    public static Gizmo Gizmo(Faction other) => new Command_Action
    {
        defaultLabel = "MpColonyRelation".Translate(),
        defaultDesc = "MpColonyRelationDesc".Translate(other.Name),
        icon = MultiplayerStatic.ChangeRelationIcon,
        action = () => Find.WindowStack.Add(new FloatMenu([
            new FloatMenuOption(FactionRelationKind.Hostile.GetLabelCap(), () => SetHostile(other, true)),
            new FloatMenuOption(FactionRelationKind.Neutral.GetLabelCap(), () => SetHostile(other, false))
        ]))
    };
}

/// Enemies have to break doors down, like raiders
[HarmonyPatch(typeof(Building_Door), nameof(Building_Door.PawnCanOpen))]
static class HostilePlayersCantOpenDoors
{
    static void Postfix(Building_Door __instance, Pawn p, ref bool __result)
    {
        if (__result && ColonySync.Active && p.Faction is { IsPlayer: true } && __instance.Faction is { IsPlayer: true } &&
            p.Faction != __instance.Faction && p.HostFaction != __instance.Faction && p.Faction.HostileTo(__instance.Faction))
            __result = false;
    }
}
