using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ConstanceDebug
{
    internal class TraceEntry
    {
        public MethodBase Method;
        public string Spec;       // Type.Method, usable in the config
        public int Count;
        public float First;       // seconds after the trace started
        public string Args;       // arguments of the latest call
    }

    /// <summary>
    /// Records which game methods run while you do something (e.g. walk through a door), so the method that
    /// changes the room can be picked from a short list instead of guessed.
    /// </summary>
    internal static class Trace
    {
        public static bool Running;
        public static string Status = "Not started.";
        public static readonly List<TraceEntry> Order = new List<TraceEntry>();   // by first call

        const string HarmonyId = Plugin.PluginGuid + ".trace";
        const int MaxMethods = 800;
        public const int NoisyCount = 40;       // called this often during one trace = per-frame work, hidden by default

        static readonly Harmony H = new Harmony(HarmonyId);
        static readonly Dictionary<MethodBase, TraceEntry> Map = new Dictionary<MethodBase, TraceEntry>();
        static readonly List<MethodBase> Patched = new List<MethodBase>();
        static readonly HashSet<string> PerFrame = new HashSet<string>
        {
            "Update", "LateUpdate", "FixedUpdate", "OnGUI", "OnWillRenderObject", "OnRenderObject", "OnPreCull", "OnPostRender"
        };
        static float _startedAt;

        public static void Start(string keywords)
        {
            Stop();
            lock (Map) { Map.Clear(); Order.Clear(); }

            var kws = (keywords ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (kws.Length == 0) { Status = "Enter at least one class-name keyword."; return; }

            var prefix = new HarmonyMethod(typeof(Trace).GetMethod("TracePrefix", BindingFlags.NonPublic | BindingFlags.Static));
            int count = 0, failed = 0, types = 0;

            foreach (var t in Reflect.GameTypes)
            {
                if (count >= MaxMethods) break;
                if (t.IsGenericTypeDefinition || t.IsInterface || t.Name.Contains("<")) continue;
                string full = t.FullName ?? t.Name;
                if (!kws.Any(k => full.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                types++;

                MethodInfo[] ms;
                try { ms = t.GetMethods(Reflect.Declared); } catch { continue; }

                foreach (var m in ms)
                {
                    if (count >= MaxMethods) break;
                    if (m.IsAbstract || m.IsSpecialName || m.IsGenericMethodDefinition || m.Name.Contains("<")) continue;
                    if (PerFrame.Contains(m.Name)) continue;
                    if (m.GetParameters().Any(p => p.ParameterType.IsPointer)) continue;

                    try { H.Patch(m, prefix: prefix); Patched.Add(m); count++; }
                    catch { failed++; }
                }
            }

            _startedAt = Time.realtimeSinceStartup;
            Running = true;
            Status = "Tracing " + count + " methods of " + types + " classes" + (failed > 0 ? " (" + failed + " could not be patched)" : "") +
                     (count >= MaxMethods ? " - limit reached, use a narrower keyword" : "") +
                     ". Now do the thing you want to find (walk through a door), then press Stop.";
            Plugin.Log.LogInfo("[Trace] " + Status);
        }

        public static void Stop()
        {
            if (!Running && Patched.Count == 0) return;
            Running = false;
            foreach (var m in Patched)
            {
                try { H.Unpatch(m, HarmonyPatchType.Prefix, HarmonyId); } catch { }
            }
            Patched.Clear();

            int n;
            lock (Map) n = Order.Count;
            Status = "Stopped. " + n + " different methods were called. Methods called very often are per-frame work and are hidden by default.";
            Plugin.Log.LogInfo("[Trace] " + Status);
            DumpToLog();
        }

        /// <summary>A copy of the recorded calls in call order. Per-frame work (called very often) is left out unless asked for.</summary>
        public static List<TraceEntry> Snapshot(bool includeNoisy)
        {
            lock (Map)
                return Order.Where(e => includeNoisy || e.Count <= NoisyCount).ToList();
        }

        // Called by Harmony before every traced method.
        static void TracePrefix(MethodBase __originalMethod, object[] __args)
        {
            if (!Running) return;
            try
            {
                lock (Map)
                {
                    TraceEntry e;
                    if (!Map.TryGetValue(__originalMethod, out e))
                    {
                        e = new TraceEntry
                        {
                            Method = __originalMethod,
                            Spec = (__originalMethod.DeclaringType != null ? __originalMethod.DeclaringType.FullName : "?") + "." + __originalMethod.Name,
                            First = Time.realtimeSinceStartup - _startedAt
                        };
                        Map[__originalMethod] = e;
                        Order.Add(e);
                    }
                    e.Count++;
                    e.Args = Summarize(__args);
                }
            }
            catch { /* never disturb the game */ }
        }

        public static string Summarize(object[] args)
        {
            if (args == null || args.Length == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(Cand.Describe(args[i]));
                if (sb.Length > 120) { sb.Append(" ..."); break; }
            }
            return sb.ToString();
        }

        static void DumpToLog()
        {
            var sb = new StringBuilder("[Trace] methods in call order:\n");
            lock (Map)
                foreach (var e in Order)
                    sb.AppendLine("  t=" + e.First.ToString("0.00") + "s  x" + e.Count + "  " + e.Spec + "(" + e.Args + ")");
            Plugin.Log.LogInfo(sb.ToString());
        }
    }
}
