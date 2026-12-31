using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Client.Colonies;

/// <summary>
/// A new colony begins in a copy of the world somebody else started in. The game keeps the progress of its expansions
/// for the whole world, so here it's put back to how it is in a new game.
/// </summary>
public static class ColonyWorldReset
{
    /// The steps, each of which may fail without affecting the others
    public static IEnumerable<(string name, Action action)> Steps()
    {
        var game = Current.Game;

        // Anomaly: the monolith and its level, unnatural corpses, duplicates, cooldowns of psychic rituals
        // Biotech: which bosses were called and defeated
        foreach (var component in game.components.Where(c => c is GameComponent_Anomaly or GameComponent_Bossgroup or
                     GameComponent_PawnDuplicator or GameComponent_PsychicRitualManager))
            yield return (component.GetType().Name, () =>
                CopyFields(Activator.CreateInstance(component.GetType(), game), component));

        yield return ("entity codex", () => Find.EntityCodex.Reset());
        yield return ("study", () => CopyFields(new StudyManager(), game.studyManager));

        // Biotech's mechanoid chips, for example
        yield return ("analysis", () => CopyFields(new AnalysisManager(), game.analysisManager));
        yield return ("hidden items", () => CopyFields(new HiddenItemsManager(), game.hiddenItemsManager));

        // Set again by the new colony's scenario
        yield return ("rules", () => CopyFields(new GameRules(), game.rules));

        // Decides how soon an incident or quest can happen again
        yield return ("story state", () => CopyFields(new StoryState(Find.World), Find.World.storyState));

        // Royalty and Odyssey
        yield return ("ships", () => game.transportShipManager.ships.Clear());
        yield return ("gravship", () => game.Gravship = null);
        yield return ("requests", () =>
        {
            var defaults = new Faction();
            foreach (var faction in Find.FactionManager.AllFactions.Where(f => !f.IsPlayer))
            {
                faction.lastTraderRequestTick = defaults.lastTraderRequestTick;
                faction.lastOrbitalTraderRequestTick = defaults.lastOrbitalTraderRequestTick;
                faction.lastMilitaryAidRequestTick = defaults.lastMilitaryAidRequestTick;
                faction.allowRoyalFavorRewards = defaults.allowRoyalFavorRewards;
                faction.allowGoodwillRewards = defaults.allowGoodwillRewards;
            }
        });
    }

    /// Keeps the object itself, as others may hold on to it
    private static void CopyFields(object from, object to)
    {
        for (var type = from.GetType(); type != null && type != typeof(object); type = type.BaseType)
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                                                 BindingFlags.DeclaredOnly))
                field.SetValue(to, field.GetValue(from));
    }

    /// The new colony has its map now. In a normal game, this happens at the same point.
    public static void OnColonyStarted(Scenario scenario)
    {
        if (!ColonySync.Active) return;

        // Nobody else lives in this world, so it follows the scenario of this colony. Some of its parts give quests,
        // cause incidents or activate the monolith.
        Current.Game.Scenario = scenario;

        foreach (var part in scenario.AllParts.ToList())
            // The first is done already, the dialog is only for the player themselves and the last is for new games only
            if (part is not (ScenPart_StartingResearch or ScenPart_GameStartDialog or ScenPart_PlayerFaction))
                Try(part.PostGameStart, part.def?.defName);

        if (ModsConfig.AnomalyActive)
            Try(Find.Anomaly.StartedNewGame, "Anomaly");
    }

    private static void Try(Action action, string name)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Log.Error($"Multiplayer: couldn't start {name} for the new colony: {e}");
        }
    }
}
