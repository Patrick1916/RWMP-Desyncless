using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Client.Colonies;

/// Another player's caravan on the world map. The caravan itself only exists in that player's world.
public class ColonyCaravanMarker : WorldObject
{
    public static WorldObjectDef Def => DefDatabase<WorldObjectDef>.GetNamed("MpColonyCaravan");

    public string name;
    private Material cachedMat;
    private Color cachedColor;

    public override string Label => "MpColonyCaravanOf".Translate(name, Faction?.Name ?? "");

    public override Texture2D ExpandingIcon => WorldObjectDefOf.Caravan.ExpandingIconTexture;

    public override Color ExpandingIconColor => Faction?.Color ?? Color.white;

    public override Material Material
    {
        get
        {
            if (cachedMat == null || cachedColor != ExpandingIconColor)
            {
                cachedColor = ExpandingIconColor;
                cachedMat = MaterialPool.MatFrom(
                    WorldObjectDefOf.Caravan.texture,
                    ShaderDatabase.WorldOverlayTransparentLit,
                    cachedColor,
                    WorldMaterials.DynamicObjectRenderQueue
                );
            }

            return cachedMat;
        }
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref name, "name");
    }
}
