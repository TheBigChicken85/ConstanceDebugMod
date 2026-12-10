using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace ConstanceDebug
{
    internal class SourceHit
    {
        public string Path;          // relative to the object holding the value, e.g. "_data.playedMs"
        public string Spec;          // full binding of that field
        public string TypeName;
        public string Current;
        public double Scale;         // how much the value changes per unit of this field
        public string VirtualSpec;   // use this as the binding: it reads the value and sets it through this field
    }

    /// <summary>
    /// A calculated value such as "PlayedTime => _span.TotalMilliseconds" has no setter, so it cannot be written.
    /// This finds the fields it is calculated from: every number reachable from the object that holds it (also inside
    /// structs such as TimeSpan and inside nested objects such as a Stopwatch) is changed for an instant, and if the value
    /// reacts, the field is a source. The change is undone at once, before the game can run a frame.
    /// </summary>
    internal static class SourceFinder
    {
        public static string Status = "";

        const int MaxNodes = 500;
        const int MaxDepth = 3;
        static readonly double[] Deltas = { 1e3, 1e6, 1e9 };

        static bool IsNumber(Type t)
        {
            if (!t.IsPrimitive) return false;
            return t != typeof(bool) && t != typeof(char) && t != typeof(IntPtr) && t != typeof(UIntPtr);
        }

        public static List<SourceHit> Find(Binding value)
        {
            var hits = new List<SourceHit>();
            Status = "";

            if (!value.IsBound) { Status = "Nothing is bound (" + value.Error + ")."; return hits; }

            object owner;
            if (!value.TryGetOwner(out owner)) { Status = "The object that holds this value is not in the scene right now (load a save first)."; return hits; }

            string baseSpec = value.BaseSpec;
            int dot = baseSpec.LastIndexOf('.');
            if (dot <= 0) { Status = "Cannot work out where the value lives."; return hits; }
            string ownerSpec = baseSpec.Substring(0, dot);

            // 1. every number reachable from the holder
            var paths = new List<string>();
            int nodes = 0;
            var seen = new HashSet<object>(new RefEquality());
            Type start = owner != null ? owner.GetType() : value.DeclaringType;
            if (start == null) { Status = "Cannot work out where the value lives."; return hits; }
            if (owner != null) seen.Add(owner);
            Walk(start, owner, "", 0, paths, seen, ref nodes);

            // 2. change each one and see whether the value reacts
            double a, b;
            foreach (var path in paths)
            {
                var field = new Binding(ownerSpec + "." + path);
                object original;
                if (!field.IsBound || !field.CanWrite || !field.TryGet(out original) || original == null) continue;

                double orig;
                if (!Reflect.TryDouble(original, out orig)) continue;
                if (!value.TryGetDouble(out a) || !value.TryGetDouble(out b)) continue;
                double noise = Math.Abs(b - a);          // a clock that runs by itself moves a little between two reads

                double scale = 0;
                bool hit = false;
                foreach (double delta in Deltas)
                {
                    if (!field.TrySet(orig + delta)) continue;            // e.g. would overflow an int: skip this size
                    double after;
                    bool ok = value.TryGetDouble(out after);
                    field.TrySet(original);                               // exact original value back, immediately
                    if (!ok) continue;

                    double change = after - b;
                    if (Math.Abs(change) > noise * 10 + 1e-12) { scale = change / delta; hit = true; }   // the largest size that reacted is the most precise
                }
                if (!hit || scale == 0 || double.IsNaN(scale) || double.IsInfinity(scale)) continue;

                hits.Add(new SourceHit
                {
                    Path = path,
                    Spec = field.Spec,
                    TypeName = field.ValueType != null ? field.ValueType.Name : "?",
                    Current = original.ToString(),
                    Scale = scale,
                    VirtualSpec = baseSpec + " => " + path + " * " + scale.ToString("R", CultureInfo.InvariantCulture)
                });
            }

            // those that raise the value come first, then the least deeply nested
            hits = hits.OrderBy(h => h.Scale > 0 ? 0 : 1).ThenBy(h => h.Path.Count(c => c == '.')).ThenBy(h => h.Path, StringComparer.Ordinal).ToList();

            Status = hits.Count == 0
                ? "No field changed the value (searched " + paths.Count + " numbers). It may be calculated from something outside this object " +
                  "(a static, another object, the real clock); try 'Frz class' on the class that advances it."
                : hits.Count + " field(s) change the value. Use the one whose scale fits (positive = raises it); a Stopwatch / DateTime based clock may show two.";
            Plugin.Log.LogInfo("[Source] " + baseSpec + ": " + Status + "  " + string.Join("; ", hits.Select(h => h.Path + " x" + h.Scale.ToString("0.#####", CultureInfo.InvariantCulture)).ToArray()));
            return hits;
        }

        static void Walk(Type t, object obj, string path, int depth, List<string> found, HashSet<object> seen, ref int nodes)
        {
            for (var c = t; c != null && c != typeof(object) && c != typeof(ValueType); c = c.BaseType)
            {
                if (c != t && (c.Namespace ?? "").StartsWith("UnityEngine")) break;

                FieldInfo[] fields;
                try { fields = c.GetFields(Reflect.Declared); } catch { continue; }

                foreach (var f in fields)
                {
                    if (f.IsLiteral || f.IsStatic != (obj == null)) continue;      // fields of the instance, or statics when there is none
                    if (++nodes > MaxNodes) return;

                    string p = path.Length == 0 ? f.Name : path + "." + f.Name;
                    var ft = f.FieldType;

                    if (IsNumber(ft)) { found.Add(p); continue; }
                    if (ft.IsPrimitive || ft.IsEnum || ft.IsPointer || ft == typeof(string)) continue;
                    if (typeof(UnityEngine.Object).IsAssignableFrom(ft) || typeof(Delegate).IsAssignableFrom(ft) || typeof(IEnumerable).IsAssignableFrom(ft)) continue;
                    if (depth >= MaxDepth) continue;

                    object child;
                    try { child = f.GetValue(obj); } catch { continue; }
                    if (child == null) continue;

                    if (ft.IsValueType) Walk(ft, child, p, depth + 1, found, seen, ref nodes);                 // TimeSpan, DateTime ...
                    else if (seen.Add(child)) Walk(child.GetType(), child, p, depth + 1, found, seen, ref nodes);  // nested objects, Stopwatch ...
                }
            }
        }
    }
}
