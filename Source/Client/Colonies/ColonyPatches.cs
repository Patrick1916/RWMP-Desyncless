using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Multiplayer.Common.Networking.Packet;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Client.Colonies;

/// The map of another player's settlement doesn't exist here. Nothing may generate it, pawns go to that player instead.
[HarmonyPatch(typeof(Settlement), nameof(Settlement.GetCaravanGizmos))]
static class ForeignSettlementCaravanGizmos
{
    static void Postfix(Settlement __instance, Caravan __0, ref IEnumerable<Gizmo> __result)
    {
        if (ColonySync.IsForeign(__instance.Faction))
            __result = [..ColonyVisits.CaravanGizmos(__instance, __0), GiveGoodsGizmo(__instance, __0)];
    }

    private static Gizmo GiveGoodsGizmo(Settlement settlement, Caravan caravan)
    {
        return new Command_Action
        {
            defaultLabel = "MpColonyGiveGoods".Translate(),
            defaultDesc = "MpColonyGiveGoodsDesc".Translate(),
            icon = ContentFinder<Texture2D>.Get("UI/Commands/OfferGifts", false) ?? BaseContent.BadTex,
            action = () =>
            {
                var goods = ColonyTransfers.GoodsOf(caravan);
                if (goods.Count == 0)
                {
                    Messages.Message("MpColonyGiveGoodsNothing".Translate(), MessageTypeDefOf.RejectInput, false);
                    return;
                }

                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                    "MpColonyGiveGoodsConfirm".Translate(settlement.Faction.Name, ColonyTransfers.Describe(goods)),
                    () => ColonyTransfers.GiveGoods(caravan, settlement)
                ));
            }
        };
    }
}

[HarmonyPatch(typeof(Settlement), nameof(Settlement.GetFloatMenuOptions))]
static class ForeignSettlementFloatMenu
{
    static void Postfix(Settlement __instance, Caravan __0, ref IEnumerable<FloatMenuOption> __result)
    {
        if (ColonySync.IsForeign(__instance.Faction))
            __result = CaravanArrivalAction_VisitSettlement.GetFloatMenuOptions(__0, __instance);
    }
}

[HarmonyPatch(typeof(Settlement), nameof(Settlement.GetTransportersFloatMenuOptions))]
static class ForeignSettlementTransportersFloatMenu
{
    static void Postfix(Settlement __instance, IEnumerable<IThingHolder> __0,
        System.Action<PlanetTile, TransportersArrivalAction> __1, ref IEnumerable<FloatMenuOption> __result)
    {
        if (ColonySync.IsForeign(__instance.Faction))
            __result = ColonyVisits.LaunchOptions(__instance, __0, __1, false);
    }
}

[HarmonyPatch(typeof(Settlement), nameof(Settlement.GetShuttleFloatMenuOptions))]
static class ForeignSettlementShuttleFloatMenu
{
    static void Postfix(Settlement __instance, IEnumerable<IThingHolder> __0,
        System.Action<PlanetTile, TransportersArrivalAction> __1, ref IEnumerable<FloatMenuOption> __result)
    {
        if (ColonySync.IsForeign(__instance.Faction))
            __result = ColonyVisits.LaunchOptions(__instance, __0, __1, true);
    }
}

/// Lets the other players know when something bad happens
[HarmonyPatch(typeof(LetterStack), nameof(LetterStack.ReceiveLetter), typeof(Letter), typeof(string), typeof(int), typeof(bool))]
static class ColonyThreatNotice
{
    static void Postfix(Letter let, int delayTicks)
    {
        if (!ColonySync.Active || TickPatch.Simulating || Multiplayer.IsReplay) return;
        if (let.def != LetterDefOf.ThreatBig && let.def != LetterDefOf.ThreatSmall) return;
        if (delayTicks > 0 || Faction.OfPlayer != Multiplayer.RealPlayerFaction) return;

        string text = let.Label;
        if (text.Length > ClientColonyNoticePacket.MaxTextLength)
            text = text.Substring(0, ClientColonyNoticePacket.MaxTextLength);

        Multiplayer.Client.Send(new ClientColonyNoticePacket(text));
    }
}
