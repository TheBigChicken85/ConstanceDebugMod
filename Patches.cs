using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ConstanceDebug
{
    /// <summary>
    /// Runtime Harmony patches on methods you pick in the Discover / Trace tabs:
    ///  - blocked methods       -> skipped while noclip is on (e.g. the respawn routine)
    ///  - frozen methods        -> skipped in frame-step mode except on the stepped frame (e.g. a real-time timer's Update)
    ///  - room-change method    -> its arguments are recorded, so warps can replay the last transition
    /// </summary>
    internal static class Patches
    {
        static readonly Harmony H = new Harmony(Plugin.PluginGuid);
        static readonly List<MethodBase> Patched = new List<MethodBase>();

        public static string RoomStatus = "not configured";
        public static string BlockStatus = "not configured";
        public static string FreezeStatus = "not configured";

        public static void Apply(string blockSpecs, string freezeSpecs, string roomSpec)
        {
            foreach (var m in Patched)
            {
                try { H.Unpatch(m, HarmonyPatchType.Prefix, Plugin.PluginGuid); } catch { }
            }
            Patched.Clear();

            BlockStatus = PatchList(blockSpecs, "BlockPrefix", false, true);
            FreezeStatus = PatchList(freezeSpecs, "FreezePrefix", true, false);
            RoomStatus = PatchList(roomSpec, "RoomCallPrefix", false, false);
        }

        /// <summary>Patches every "Type.Method" in a semicolon-separated list and summarises the outcome.</summary>
        static string PatchList(string specs, string prefixName, bool declaredOnly, bool enumAware)
        {
            var parts = (specs ?? "").Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (parts.Count == 0) return "not configured";

            int total = 0;
            var errors = new List<string>();
            foreach (var spec in parts)
            {
                string err;
                total += PatchOne(spec, prefixName, declaredOnly, enumAware, out err);
                if (err != null) errors.Add(spec + ": " + err);
            }
            string ok = "patched " + total + " method(s) from " + parts.Count + " entr" + (parts.Count == 1 ? "y" : "ies");
            return errors.Count == 0 ? ok : ok + "; problems: " + string.Join("; ", errors.ToArray());
        }

        static int PatchOne(string spec, string prefixName, bool declaredOnly, bool enumAware, out string error)
        {
            error = null;
            try
            {
                int dot = spec.LastIndexOf('.');
                if (dot <= 0) { error = "use the form Type.Method"; return 0; }

                var type = Reflect.FindType(spec.Substring(0, dot));
                if (type == null) { error = "type not found"; return 0; }

                var methods = Reflect.FindMethods(type, spec.Substring(dot + 1))
                    .Where(m => !m.IsAbstract && (!declaredOnly || m.DeclaringType == type))
                    .ToList();
                if (methods.Count == 0) { error = "method not found"; return 0; }

                int n = 0;
                foreach (var m in methods)
                {
                    // Coroutines (IEnumerator) can't just be skipped: give the caller an empty routine instead.
                    string pn = enumAware && m.ReturnType == typeof(IEnumerator) ? "BlockEnumPrefix" : prefixName;
                    var prefix = new HarmonyMethod(typeof(Patches).GetMethod(pn, BindingFlags.NonPublic | BindingFlags.Static));
                    H.Patch(m, prefix: prefix);
                    Patched.Add(m);
                    n++;
                }
                return n;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError(e);
                error = "patch failed: " + e.Message;
                return 0;
            }
        }

        // Returning false makes Harmony skip the original method.
        static bool BlockPrefix() { return !NoClip.Active; }

        /// <summary>Records the arguments of every call to the room-change method (runs before the original).</summary>
        static void RoomCallPrefix(object __instance, object[] __args) { Rooms.Record(__instance, __args); }

        static bool BlockEnumPrefix(ref IEnumerator __result)
        {
            if (!NoClip.Active) return true;
            __result = EmptyRoutine();
            return false;
        }

        static IEnumerator EmptyRoutine() { yield break; }

        /// <summary>In frame-step mode the method only runs on the stepped frame.</summary>
        static bool FreezePrefix() { return !(FrameStep.Active && !FrameStep.IsSteppedFrame); }
    }
}
