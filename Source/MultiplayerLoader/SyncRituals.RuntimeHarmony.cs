using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace MultiplayerLoader;

public static partial class SyncRituals
{
    private static readonly Dictionary<(Type, string), ISyncMethod> runtimeSyncMethods = new();
    private static readonly Dictionary<MethodBase, MethodInfo> runtimeReplacements = new();
    private static readonly Harmony runtimeHarmony = new("rwmt.Multiplayer.Rituals");

    // All ritual types share the compiled body of these generic methods, so the last one patched runs for every type.
    // It would use the other type's static role list. Hand over to the version made for this widget's type.
    private static bool RunOriginal(object instance, MethodBase running, out object result, params object[] args)
    {
        result = null;
        if (!running.DeclaringType!.IsInstanceOfType(instance))
        {
            var own = AccessTools.Method(instance.GetType(), running.Name).GetDeclaredMember();
            result = PatchedFor(own).Invoke(null, BindingFlags.DoNotWrapExceptions, null, [instance, .. args], null);
            return false;
        }

        return !runtimeSyncMethods.TryGetValue((instance.GetType(), running.Name), out var sync) || !sync.DoSync(instance, args);
    }

    // Other mods' ritual types aren't registered, so they get their version here the first time they need it.
    private static MethodInfo PatchedFor(MethodInfo target)
    {
        if (!runtimeReplacements.TryGetValue(target, out var replacement))
        {
            // The rest are the click handlers, which take a pawn and return nothing
            var prefix = target.Name is nameof(TryAssignAnyRole) or nameof(TryAssignReplace) or nameof(TryAssign) ? target.Name : nameof(Clicked);
            replacement = runtimeReplacements[target] = runtimeHarmony.Patch(target, prefix: new HarmonyMethod(typeof(SyncRituals), prefix));
        }

        return replacement;
    }

    // The arguments are listed because Harmony writes __args back, cast to the type of the body that runs.
    private static bool Clicked(object __instance, MethodBase __originalMethod, Pawn __0) =>
        RunOriginal(__instance, __originalMethod, out _, __0);

    private static bool TryAssignAnyRole(object __instance, MethodBase __originalMethod, Pawn __0, ref bool __result)
    {
        bool runOriginal = RunOriginal(__instance, __originalMethod, out var result, __0);
        __result = result is true;
        return runOriginal;
    }

    private static bool TryAssignReplace(object __instance, MethodBase __originalMethod, Pawn __0, object __1, Pawn __2, ref bool __result)
    {
        bool runOriginal = RunOriginal(__instance, __originalMethod, out var result, __0, __1, __2);
        __result = result is true;
        return runOriginal;
    }

    private static bool TryAssign(object __instance, MethodBase __originalMethod, Pawn __0, object __1, bool __2, Pawn __3, bool __4, bool __5, ref bool __result)
    {
        bool runOriginal = RunOriginal(__instance, __originalMethod, out var result, __0, __1, __2, __3, __4, __5);
        __result = result is true;
        return runOriginal;
    }

    public static void Init()
    {
        void Register(string method, Type widgetType, Action<ISyncMethod> postProcess)
        {
            // Keep the concrete widget type for serializers and dispatch on shared generic bodies.
            var sync = (ISyncMethod)syncMethod.Invoke(null, [widgetType, method, null]);
            postProcess?.Invoke(sync);
            runtimeSyncMethods.Add((widgetType, method), sync);

            // The closed generic method is the runtime target for each concrete widget.
            PatchedFor(AccessTools.Method(widgetType, method).GetDeclaredMember());
        }

        RegisterRitualSyncMethods(Register);
    }
}
