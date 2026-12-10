using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace ConstanceDebug
{
    internal enum HuntOp { Changed, Unchanged, Increased, Decreased, Value }

    /// <summary>Number = numeric field or enum, Flag = true/false (as 0/1), Count = number of entries in a list / set / dictionary, Ref = text or reference to a scene object (compared by equality only).</summary>
    internal enum CandKind { Number, Flag, Count, Ref }

    /// <summary>One numeric field that is being watched.</summary>
    internal class Cand
    {
        public UnityEngine.Object Root;  // Unity object this value hangs off (null for static fields)
        public Type RootType;
        public string RootName;
        public bool Multi;               // several objects of this type exist, so the name is needed to tell them apart
        public bool IsStatic;
        public CandKind Kind;
        public object Owner;             // object that directly holds the field (null for statics)
        public FieldInfo Field;
        public string Path;              // member path below the root, e.g. "stats.health"
        public float Start, Last;
        public object StartObj, LastObj;     // for Ref candidates
        public float TimeScale;              // set by the time search: field units per second (1, 1000, 60, 1e7 ...)

        /// <summary>Readable text for a Ref value: the name of a scene object, or the string itself.</summary>
        public static string Describe(object o)
        {
            if (o == null || Reflect.IsDestroyed(o)) return "null";
            var u = o as UnityEngine.Object;
            if (u != null) return u.name + " (" + u.GetType().Name + ")";
            return Reflect.SafeText(o);
        }

        public string LastText { get { return Kind == CandKind.Ref ? Describe(LastObj) : Format(Last); } }

        public string Format(float v)
        {
            switch (Kind)
            {
                case CandKind.Flag:  return v >= 0.5f ? "true" : "false";
                case CandKind.Count: return "Count " + v.ToString("0", CultureInfo.InvariantCulture);
                default:             return v.ToString("0.###", CultureInfo.InvariantCulture);
            }
        }

        string RootText { get { return RootType.FullName + (Multi && RootName != null ? "[" + RootName + "]" : ""); } }

        /// <summary>Text usable as a binding in the config file.</summary>
        public string Spec { get { return RootText + "." + Path; } }

        /// <summary>The root alone, e.g. for opening the Inspector.</summary>
        public string RootSpec { get { return RootText; } }

        public string Display
        {
            get
            {
                string p = Path.Replace("k__BackingField", "").Replace("<", "").Replace(">", " (auto-property)");
                return RootType.Name + (Multi && RootName != null ? "[" + RootName + "]" : "") + "." + p + (IsStatic ? "  (static)" : "");
            }
        }
    }

    /// <summary>
    /// Cheat-Engine style search: snapshot every numeric field of the live game objects, then keep only
    /// those that changed the way the value you are looking for changed (e.g. dropped after you got hit).
    /// </summary>
    internal static class Tracker
    {
        public static List<Cand> Cands = new List<Cand>();
        public static string Info = "No snapshot yet.";
        const int Cap = 80000;
        const float Eps = 1e-4f;

        sealed class RefComparer : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object a, object b) { return ReferenceEquals(a, b); }
            int IEqualityComparer<object>.GetHashCode(object o) { return RuntimeHelpers.GetHashCode(o); }
        }

        static readonly double[] KnownUnits = { 1, 10, 60, 100, 1000, 1000000, 10000000, 1000000000 };

        /// <summary>
        /// The timer field holds "raw", the screen shows "seconds": returns how many field units make one second,
        /// snapped to a usual value (1 = seconds, 1000 = milliseconds, 60 = frames, 10 000 000 = ticks ...).
        /// </summary>
        public static double GuessUnits(double raw, double seconds)
        {
            if (raw <= 0 || seconds <= 0) return 1;
            double ratio = raw / seconds, best = ratio, bestErr = double.MaxValue;
            foreach (var u in KnownUnits)
            {
                double err = Math.Abs(Math.Log(ratio / u));
                if (err < bestErr) { bestErr = err; best = u; }
            }
            return bestErr < Math.Log(1.3) ? best : ratio;     // within ~30 %: a known unit, otherwise the measured ratio
        }

        public static void Snapshot(string classFilter, int depth, bool statics, bool flags)
        {
            classFilter = (classFilter ?? "").Trim();
            var list = new List<Cand>();

            var roots = new List<UnityEngine.Object>();
            roots.AddRange(UnityEngine.Object.FindObjectsByType(typeof(MonoBehaviour), FindObjectsSortMode.None));
            roots.AddRange(UnityEngine.Object.FindObjectsByType(typeof(ScriptableObject), FindObjectsSortMode.None));

            // How many live objects exist per type (decides whether the object name is needed in the binding).
            var counts = new Dictionary<Type, int>();
            foreach (var r in roots)
            {
                if (r == null) continue;
                var t = r.GetType();
                int n;
                counts.TryGetValue(t, out n);
                counts[t] = n + 1;
            }

            int objects = 0;
            foreach (var r in roots)
            {
                if (r == null) continue;
                var t = r.GetType();
                if (!Reflect.IsGameType(t) || t.IsGenericType) continue;
                if (classFilter.Length > 0 && t.FullName.IndexOf(classFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                objects++;
                var ctx = new Cand { Root = r, RootType = t, RootName = r.name, Multi = counts[t] > 1 };
                Collect(ctx, r, "", 0, depth, flags, new HashSet<object>(new RefComparer()), list);
                if (list.Count >= Cap) break;
            }

            if (statics) CollectStatics(classFilter, flags, list);

            Cands = list;
            Info = "Snapshot: " + list.Count + (flags ? " values (numbers, flags, lists) from " : " numeric values from ") + objects + " objects" +
                   (list.Count >= Cap ? " (limit reached - use the class filter)" : "") + ".";
            Plugin.Log.LogInfo("[Hunt] " + Info);
        }

        static bool IsEngine(Type c)
        {
            var ns = c.Namespace ?? "";
            return ns.StartsWith("UnityEngine") || ns.StartsWith("System");
        }

        static bool IsNumeric(Type t)
        {
            if (t.IsEnum) return false;
            if (t == typeof(TimeSpan)) return true;
            switch (Type.GetTypeCode(t))
            {
                case TypeCode.Byte: case TypeCode.SByte:
                case TypeCode.Int16: case TypeCode.UInt16:
                case TypeCode.Int32: case TypeCode.UInt32:
                case TypeCode.Int64: case TypeCode.UInt64:
                case TypeCode.Single: case TypeCode.Double:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsCollectionType(Type t)
        {
            if (t == typeof(string) || t.IsPrimitive || t.IsEnum) return false;
            if (t.IsArray || typeof(ICollection).IsAssignableFrom(t)) return true;
            return typeof(IEnumerable).IsAssignableFrom(t) && t.GetProperty("Count", typeof(int)) != null;
        }

        /// <summary>Number of entries in an array / list / set / dictionary (0 for null).</summary>
        public static int CountOf(object o)
        {
            if (o == null) return 0;
            var a = o as Array;
            if (a != null) return a.Length;
            var c = o as ICollection;
            if (c != null) return c.Count;
            try
            {
                var p = o.GetType().GetProperty("Count", typeof(int));
                if (p != null) return (int)p.GetValue(o, null);
            }
            catch { }
            return 0;
        }

        static bool ToValue(CandKind kind, object raw, out float v)
        {
            v = 0f;
            switch (kind)
            {
                case CandKind.Flag:
                    if (!(raw is bool)) return false;
                    v = (bool)raw ? 1f : 0f;
                    return true;
                case CandKind.Count:
                    v = CountOf(raw);
                    return true;
                case CandKind.Ref:
                    return true;                 // compared as an object, the number is unused
                default:
                    return Reflect.TryFloat(raw, out v);
            }
        }

        static bool Classify(Type ft, bool flags, out CandKind kind)
        {
            kind = CandKind.Number;
            if (IsNumeric(ft)) return true;
            if (!flags) return false;
            if (ft.IsEnum) return true;
            if (ft == typeof(bool)) { kind = CandKind.Flag; return true; }
            if (IsCollectionType(ft)) { kind = CandKind.Count; return true; }
            if (ft == typeof(string) || typeof(UnityEngine.Object).IsAssignableFrom(ft)) { kind = CandKind.Ref; return true; }
            return false;
        }

        static void Collect(Cand ctx, object owner, string prefix, int level, int maxDepth, bool flags, HashSet<object> seen, List<Cand> list)
        {
            if (owner == null || list.Count >= Cap || !seen.Add(owner)) return;

            for (var c = owner.GetType(); c != null && c != typeof(object) && !IsEngine(c); c = c.BaseType)
            {
                FieldInfo[] fields;
                try { fields = c.GetFields(Reflect.Declared); } catch { continue; }

                foreach (var f in fields)
                {
                    if (f.IsStatic || f.IsLiteral) continue;
                    var ft = f.FieldType;

                    CandKind kind;
                    if (Classify(ft, flags, out kind))
                    {
                        float v = 0f;
                        object raw = null;
                        try { raw = f.GetValue(owner); if (!ToValue(kind, raw, out v)) continue; } catch { continue; }
                        list.Add(new Cand
                        {
                            Root = ctx.Root, RootType = ctx.RootType, RootName = ctx.RootName, Multi = ctx.Multi,
                            Owner = owner, Field = f, Path = prefix + f.Name, Kind = kind, Start = v, Last = v,
                            StartObj = raw, LastObj = raw
                        });
                    }
                    else if (level < maxDepth && ft.IsClass && ft != typeof(string)
                             && !typeof(UnityEngine.Object).IsAssignableFrom(ft)
                             && !typeof(Delegate).IsAssignableFrom(ft)
                             && !typeof(IEnumerable).IsAssignableFrom(ft))
                    {
                        object child = null;
                        try { child = f.GetValue(owner); } catch { continue; }
                        if (child == null) continue;

                        // Only follow exact-type, non-generic game classes, so the path can be resolved again later.
                        var ct = child.GetType();
                        if (ct != ft || ct.IsGenericType || !Reflect.IsGameType(ct)) continue;
                        Collect(ctx, child, prefix + f.Name + ".", level + 1, maxDepth, flags, seen, list);
                    }
                }
            }
        }

        static void CollectStatics(string classFilter, bool flags, List<Cand> list)
        {
            foreach (var t in Reflect.GameTypes)
            {
                if (list.Count >= Cap) return;
                if (t.IsGenericType || t.Name.Contains("<")) continue;
                if (classFilter.Length > 0 && t.FullName.IndexOf(classFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                FieldInfo[] fields;
                try { fields = t.GetFields(Reflect.Declared); } catch { continue; }

                foreach (var f in fields)
                {
                    if (!f.IsStatic || f.IsLiteral) continue;
                    CandKind kind;
                    if (!Classify(f.FieldType, flags, out kind)) continue;
                    // static readonly is fine for lists (their contents change), but not for plain values
                    if (f.IsInitOnly && kind != CandKind.Count) continue;
                    float v = 0f;
                    object raw = null;
                    try { raw = f.GetValue(null); if (!ToValue(kind, raw, out v)) continue; } catch { continue; }
                    list.Add(new Cand { RootType = t, IsStatic = true, Field = f, Path = f.Name, Kind = kind, Start = v, Last = v, StartObj = raw, LastObj = raw });
                }
            }
        }

        /// <summary>Reads the current value of a candidate. False if its object was destroyed.</summary>
        public static bool Read(Cand c, out float v)
        {
            v = 0f;
            if (!c.IsStatic && c.Root == null) return false; // Unity fake-null: object was destroyed
            try { return ToValue(c.Kind, c.Field.GetValue(c.IsStatic ? null : c.Owner), out v); }
            catch { return false; }
        }

        /// <summary>Reads the current object / text of a Ref candidate.</summary>
        public static bool ReadObj(Cand c, out object o)
        {
            o = null;
            if (!c.IsStatic && c.Root == null) return false;
            try { o = c.Field.GetValue(c.IsStatic ? null : c.Owner); return true; }
            catch { return false; }
        }

        /// <summary>Reads a numeric candidate at full precision (TimeSpan fields are read as seconds).</summary>
        public static bool ReadDouble(Cand c, out double d)
        {
            d = 0.0;
            if (!c.IsStatic && c.Root == null) return false;
            try { return Reflect.TryDouble(c.Field.GetValue(c.IsStatic ? null : c.Owner), out d); }
            catch { return false; }
        }

        static void Finish(string what, List<Cand> keep)
        {
            Cands = keep;
            Info = what + ": " + keep.Count + " candidate(s) left.";
            Plugin.Log.LogInfo("[Hunt] " + Info);
            if (keep.Count > 0 && keep.Count <= 40)
                foreach (var c in keep) Plugin.Log.LogInfo("[Hunt]   " + c.Display + " = " + c.LastText);
        }

        /// <summary>Keeps only candidates whose value moved the given way since the previous step.</summary>
        public static void Filter(HuntOp op, float x, float tolerance = 0.02f)
        {
            var keep = new List<Cand>();
            foreach (var c in Cands)
            {
                if (c.Kind == CandKind.Ref)
                {
                    // text / references can only be compared for "same" or "different"
                    object o;
                    if (!ReadObj(c, out o)) continue;
                    bool same = Equals(o, c.LastObj);
                    bool keepIt = op == HuntOp.Changed ? !same : op == HuntOp.Unchanged ? same : false;
                    if (keepIt) { c.LastObj = o; keep.Add(c); }
                    continue;
                }

                float v;
                if (!Read(c, out v)) continue;

                bool ok;
                switch (op)
                {
                    case HuntOp.Changed:   ok = Math.Abs(v - c.Last) > Eps; break;
                    case HuntOp.Unchanged: ok = Math.Abs(v - c.Last) <= Eps; break;
                    case HuntOp.Increased: ok = v > c.Last + Eps; break;
                    case HuntOp.Decreased: ok = v < c.Last - Eps; break;
                    default:               ok = Math.Abs(v - x) <= tolerance; break;
                }
                if (ok) { c.Last = v; keep.Add(c); }
            }
            Finish(op.ToString(), keep);
        }

        /// <summary>Keeps text / object-reference candidates whose current text contains the given text (e.g. the name of the room you are in).</summary>
        public static void FilterText(string text)
        {
            text = (text ?? "").Trim();
            var keep = new List<Cand>();
            foreach (var c in Cands)
            {
                if (c.Kind != CandKind.Ref) continue;
                object o;
                if (!ReadObj(c, out o)) continue;
                if (Cand.Describe(o).IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0) continue;
                c.LastObj = o;
                keep.Add(c);
            }
            Finish("Text '" + text + "'", keep);
        }

        // ---------------------------------------------------------------- time search

        static readonly double[] TimeScales = { 1.0, 1000.0, 60.0, 10000000.0, 100.0 };

        static bool IsIntegral(Type t)
        {
            switch (Type.GetTypeCode(t))
            {
                case TypeCode.Byte: case TypeCode.SByte: case TypeCode.Int16: case TypeCode.UInt16:
                case TypeCode.Int32: case TypeCode.UInt32: case TypeCode.Int64: case TypeCode.UInt64:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Parses "hh:mm:ss.xxxx", "mm:ss.xx" or "ss.xx" into seconds. decimals = digits typed after the dot.</summary>
        public static bool TryParseTime(string text, out double seconds, out int decimals)
        {
            seconds = 0.0; decimals = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var parts = text.Trim().Replace(',', '.').Split(':');
            if (parts.Length > 3) return false;

            double total = 0.0;
            for (int i = 0; i < parts.Length; i++)
            {
                double v;
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v) || v < 0) return false;
                if (i < parts.Length - 1 && parts[i].Contains(".")) return false;
                total = total * 60.0 + v;
            }
            var last = parts[parts.Length - 1];
            int dot = last.IndexOf('.');
            decimals = dot >= 0 ? last.Length - dot - 1 : 0;
            seconds = total;
            return true;
        }

        /// <summary>
        /// Keeps numeric fields that hold the given time in some unit: seconds, milliseconds, frames at 60 fps,
        /// centiseconds or .NET ticks (TimeSpan fields count as seconds). The unit is remembered in Cand.TimeScale.
        /// </summary>
        public static void FilterTime(double seconds, int decimals)
        {
            double baseTol = Math.Pow(10.0, -Math.Min(Math.Max(decimals, 0), 6));
            var keep = new List<Cand>();

            foreach (var c in Cands)
            {
                if (c.Kind != CandKind.Number) continue;
                double d;
                if (!ReadDouble(c, out d)) continue;

                var ft = c.Field.FieldType;
                bool timeSpan = ft == typeof(TimeSpan);
                bool integral = IsIntegral(ft);

                double matched = 0.0;
                foreach (var scale in TimeScales)
                {
                    if (timeSpan && scale != 1.0) break;
                    double sec = d / scale;
                    double tol = baseTol;
                    if (integral) tol = Math.Max(tol, 1.0 / scale);              // integer fields move in whole units
                    tol = Math.Max(tol, Math.Abs(sec) * 2.5e-7);                  // float precision
                    if (Math.Abs(sec - seconds) <= tol) { matched = scale; break; }
                }
                if (matched <= 0.0) continue;

                c.TimeScale = (float)matched;
                c.Last = (float)d;
                keep.Add(c);
            }
            Finish("Time " + seconds.ToString("0.####", CultureInfo.InvariantCulture) + " s", keep);
        }
    }
}
