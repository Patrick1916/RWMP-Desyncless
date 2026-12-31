using System;
using System.Linq;
using Multiplayer.Client.Util;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Client.Colonies;

/// Choosing where to land on another player's map
public static class ColonyLanding
{
    private static Rot4 rotation;

    public static void Choose(MapParent target, TransportersArrivalAction_VisitColony action, Action launch)
    {
        // Our own map with the shuttle or pods. There's none if they start from a caravan.
        var from = ColonyView.IsView(Find.CurrentMap) ? null : Find.CurrentMap;

        Find.WorldTargeter.StopTargeting();
        ColonyView.Open(target, () =>
        {
            if (action.shuttle && ShuttleDef is { } shuttle)
                ChooseForShuttle(shuttle, action, launch, from);
            else
                Find.Targeter.BeginTargeting(
                    TargetingParameters.ForDropPodsDestination(),
                    cell => Launch(cell.Cell, Rot4.North, action, launch, from),
                    null, null, CompLaunchable.TargeterMouseAttachment
                );

            Messages.Message("MpColonyChooseLanding".Translate(), MessageTypeDefOf.NeutralEvent, false);
        });
    }

    private static ThingDef ShuttleDef => DefDatabase<ThingDef>.GetNamedSilentFail("PassengerShuttle");

    private static void ChooseForShuttle(ThingDef shuttle, TransportersArrivalAction_VisitColony action, Action launch, Map from)
    {
        rotation = shuttle.defaultPlacingRot;

        AcceptanceReport CanLand(LocalTargetInfo cell) =>
            RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(cell, Find.CurrentMap, shuttle, rotation);

        Find.Targeter.BeginTargeting(
            new TargetingParameters { canTargetLocations = true, canTargetPawns = false, canTargetBuildings = false },
            cell =>
            {
                if (CanLand(cell).Accepted)
                    Launch(cell.Cell, rotation, action, launch, from);
            },
            highlightAction: cell =>
            {
                if (!cell.IsValid || !cell.Cell.InBounds(Find.CurrentMap)) return;
                GenDraw.DrawFieldEdges(
                    GenAdj.OccupiedRect(cell.Cell, rotation, shuttle.size).ClipInsideMap(Find.CurrentMap).Cells.ToList(),
                    CanLand(cell).Accepted ? Color.white : Color.red
                );
            },
            targetValidator: cell =>
            {
                var report = CanLand(cell);
                if (!report.Accepted && !report.Reason.NullOrEmpty())
                    Messages.Message(report.Reason, MessageTypeDefOf.RejectInput, false);
                return report.Accepted;
            },
            mouseAttachment: CompLaunchable.TargeterMouseAttachment,
            onGuiAction: _ =>
            {
                if (KeyBindingDefOf.Designator_RotateRight.KeyDownEvent)
                    Rotate(RotationDirection.Clockwise);
                else if (KeyBindingDefOf.Designator_RotateLeft.KeyDownEvent)
                    Rotate(RotationDirection.Counterclockwise);
            }
        );
    }

    private static void Rotate(RotationDirection direction)
    {
        rotation.Rotate(direction);
        Event.current.Use();
    }

    private static void Launch(IntVec3 cell, Rot4 rot, TransportersArrivalAction_VisitColony action, Action launch, Map from)
    {
        action.cell = cell;
        action.rotation = rot;

        if (from != null && Find.Maps.Contains(from))
            Current.Game.CurrentMap = from;
        else
            CameraJumper.TryShowWorld();

        launch();
    }
}
