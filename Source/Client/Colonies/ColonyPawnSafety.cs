using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// The game removes members of a caravan which aren't registered as world pawns, and then they're gone for good. They
/// get registered instead, so that nobody who has travelled between the players can be lost like that.
/// </summary>
[HarmonyPatch(typeof(Caravan), nameof(Caravan.CheckAnyNonWorldPawns))]
public static class ColonyPawnSafety
{
    static void Prefix(Caravan __instance)
    {
        if (!ColonySync.Active) return;

        foreach (var pawn in __instance.PawnsListForReading)
            if (!pawn.Dead)
                KeepInWorld(pawn);
    }

    public static void KeepInWorld(Pawn pawn)
    {
        if (Find.WorldPawns.Contains(pawn)) return;

        Log.Warning($"Multiplayer: {pawn} wasn't registered as a world pawn (state {pawn.mapIndexOrState}), fixing it");

        // Otherwise the game refuses to take them: they count as spawned, destroyed or discarded
        pawn.mapIndexOrState = -1;
        Find.WorldPawns.PassToWorld(pawn);
    }
}
