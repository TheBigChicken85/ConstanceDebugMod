using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace ConstanceDebug
{
    /// <summary>Compares objects by reference (visited sets must not call the game's own Equals / GetHashCode).</summary>
    internal sealed class RefEquality : System.Collections.Generic.IEqualityComparer<object>
    {
        public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
        public int GetHashCode(object o) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }
    }

    /// <summary>Reflection utilities so the mod needs no compile-time reference to the game's code.</summary>
    internal static class Reflect
    {
        public const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        public const BindingFlags Declared = All | BindingFlags.DeclaredOnly;

        static List<Type> _gameTypes;
        static readonly string[] SingletonNames = { "Instance", "instance", "Current", "current", "Singleton", "singleton", "I" };
        static readonly Dictionary<string, object> Cache = new Dictionary<string, object>();
        static readonly Dictionary<string, float> NextLookup = new Dictionary<string, float>();
        static readonly Dictionary<Assembly, bool> GameAsmCache = new Dictionary<Assembly, bool>();

        // ---------- types ----------

        static IEnumerable<Type> SafeTypes(Assembly a)
        {
            try { return a.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); }
            catch { return new Type[0]; }
        }

        static readonly string[] SkipPrefixes =
        {
            "System", "mscorlib", "netstandard", "Mono.", "MonoMod", "Microsoft", "UnityEngine", "UnityEditor",
            "Unity.", "BepInEx", "0Harmony", "HarmonyXInterop", "Newtonsoft", "ConstanceDebugMenu",
            "Accessibility", "I18N", "nunit", "Anonymously Hosted", "Steamworks"
        };

        public static List<string> GameAssemblyNames = new List<string>();

        static bool IsGameAssembly(string name)
        {
            foreach (var p in SkipPrefixes)
                if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        /// <summary>True if the type comes from the game's own code (not Unity, .NET, BepInEx).</summary>
        public static bool IsGameType(Type t)
        {
            var a = t.Assembly;
            bool b;
            if (!GameAsmCache.TryGetValue(a, out b))
            {
                b = !a.IsDynamic && IsGameAssembly(a.GetName().Name);
                GameAsmCache[a] = b;
            }
            return b;
        }

        /// <summary>All types in the game's own assemblies (everything except framework, Unity and BepInEx assemblies).</summary>
        public static List<Type> GameTypes
        {
            get
            {
                if (_gameTypes == null || _gameTypes.Count == 0)
                {
                    var asms = AppDomain.CurrentDomain.GetAssemblies()
                        .Where(a => !a.IsDynamic && IsGameAssembly(a.GetName().Name))
                        .ToList();
                    GameAssemblyNames = asms.Select(a => a.GetName().Name).ToList();
                    _gameTypes = asms.SelectMany(SafeTypes).ToList();
                }
                return _gameTypes;
            }
        }

        /// <summary>Types of ANY loaded assembly whose name contains the text (used when a configured type name does not exist).</summary>
        public static List<Type> SearchTypes(string text, int max)
        {
            var found = new List<Type>();
            if (string.IsNullOrWhiteSpace(text)) return found;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic) continue;
                foreach (var t in SafeTypes(a))
                {
                    if (t.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0 || t.Name.Contains("<")) continue;
                    found.Add(t);
                    if (found.Count >= max) return found;
                }
            }
            return found;
        }

        public static Type FindType(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            name = name.Trim();
            var t = GameTypes.FirstOrDefault(x => x.FullName == name) ?? GameTypes.FirstOrDefault(x => x.Name == name);
            if (t != null) return t;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { t = a.GetType(name, false); } catch { t = null; }
                if (t != null) return t;
            }
            return null;
        }

        // ---------- members (walk base classes so private inherited fields are found) ----------

        public static FieldInfo FindField(Type t, string name)
        {
            for (var c = t; c != null && c != typeof(object); c = c.BaseType)
            {
                var f = c.GetField(name, Declared);
                if (f != null) return f;
            }
            return null;
        }

        public static PropertyInfo FindProperty(Type t, string name)
        {
            for (var c = t; c != null && c != typeof(object); c = c.BaseType)
            {
                var p = c.GetProperties(Declared).FirstOrDefault(x => x.Name == name && x.GetIndexParameters().Length == 0);
                if (p != null) return p;
            }
            return null;
        }

        public static List<MethodInfo> FindMethods(Type t, string name)
        {
            var list = new List<MethodInfo>();
            for (var c = t; c != null && c != typeof(object); c = c.BaseType)
                list.AddRange(c.GetMethods(Declared).Where(m => m.Name == name && !m.IsGenericMethodDefinition));
            return list;
        }

        // ---------- instances ----------

        /// <summary>
        /// Finds a live instance of a type: static Instance/Current property, else FindFirstObjectByType.
        /// If objName is given, the Unity object with that name is used (needed when a class exists many times,
        /// e.g. a Health component on the player and on every enemy). Throttled and cached.
        /// </summary>
        public static object Instance(Type t, string objName = null)
        {
            string key = t.AssemblyQualifiedName + "|" + objName;
            object o;
            Cache.TryGetValue(key, out o);

            // Unity "fake null": a destroyed object still compares as non-null through System.Object.
            if (o is UnityEngine.Object && (UnityEngine.Object)o == null) o = null;
            if (o != null) return o;

            float now = Time.realtimeSinceStartup, next;
            if (NextLookup.TryGetValue(key, out next) && now < next) return null;
            NextLookup[key] = now + 0.5f;

            o = Lookup(t, objName);
            Cache[key] = o;
            return o;
        }

        static object Lookup(Type t, string objName)
        {
            try
            {
                if (objName != null && typeof(UnityEngine.Object).IsAssignableFrom(t))
                {
                    var all = UnityEngine.Object.FindObjectsByType(t, FindObjectsSortMode.None);
                    foreach (var x in all)
                        if (x != null && x.name == objName) return x;
                    return null;
                }

                foreach (var n in SingletonNames)
                {
                    var p = FindProperty(t, n);
                    var g = p != null ? p.GetGetMethod(true) : null;
                    if (g != null && g.IsStatic)
                    {
                        var v = p.GetValue(null, null);
                        if (v != null && t.IsInstanceOfType(v)) return v;
                    }
                    var f = FindField(t, n);
                    if (f != null && f.IsStatic)
                    {
                        var v = f.GetValue(null);
                        if (v != null && t.IsInstanceOfType(v)) return v;
                    }
                }
                if (typeof(UnityEngine.Object).IsAssignableFrom(t))
                    return UnityEngine.Object.FindFirstObjectByType(t);
            }
            catch (Exception e) { Plugin.Log.LogDebug("Instance lookup failed for " + t.Name + ": " + e.Message); }
            return null;
        }

        // ---------- conversion ----------

        public static object Coerce(object v, Type t)
        {
            if (v == null) return null;
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t.IsInstanceOfType(v)) return v;
            if (t == typeof(TimeSpan))
                return v is string ? TimeSpan.Parse((string)v, CultureInfo.InvariantCulture) : TimeSpan.FromSeconds(Convert.ToDouble(v, CultureInfo.InvariantCulture));
            if (t.IsEnum) return v is string ? Enum.Parse(t, (string)v, true) : Enum.ToObject(t, v);
            return Convert.ChangeType(v, t, CultureInfo.InvariantCulture);
        }

        /// <summary>Text for a game value, safe whatever it does: null, a ToString() that throws, or one that returns null (an empty id does).</summary>
        public static string SafeText(object o)
        {
            if (o == null) return "null";
            string s;
            try { s = o.ToString(); } catch { s = "?"; }
            return string.IsNullOrEmpty(s) ? "(empty)" : s;
        }

        /// <summary>True for a Unity object that has been destroyed ("fake null").</summary>
        public static bool IsDestroyed(object o)
        {
            return o is UnityEngine.Object && (UnityEngine.Object)o == null;
        }

        public static bool TryDouble(object o, out double d)
        {
            d = 0.0;
            if (o == null || o is bool || o is string) return false;
            if (o is TimeSpan) { d = ((TimeSpan)o).TotalSeconds; return true; }
            try
            {
                if (o is Enum) o = Convert.ChangeType(o, Enum.GetUnderlyingType(o.GetType()), CultureInfo.InvariantCulture);
                d = Convert.ToDouble(o, CultureInfo.InvariantCulture);
                return true;
            }
            catch { return false; }
        }

        public static bool TryFloat(object o, out float f)
        {
            f = 0f;
            if (o == null || o is bool || o is string) return false;
            if (o is TimeSpan) { f = (float)((TimeSpan)o).TotalSeconds; return true; }
            try
            {
                if (o is Enum) o = Convert.ChangeType(o, Enum.GetUnderlyingType(o.GetType()), CultureInfo.InvariantCulture);
                f = Convert.ToSingle(o, CultureInfo.InvariantCulture);
                return true;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// A reference to a field or property, written as text:
    ///   Type.Member                      e.g. PlayerStats.currentHealth
    ///   Type.field.member                nested objects, e.g. Player.stats.health
    ///   Type[ObjectName].Member          a specific Unity object, e.g. Health[Constance].CurrentHealth
    /// </summary>
    internal class Binding
    {
        public readonly string Spec;
        public string Error { get; private set; }
        public string Name { get; private set; }

        Type _type;
        string _objName;
        readonly List<MemberInfo> _chain = new List<MemberInfo>();
        FieldInfo _f;
        PropertyInfo _p;

        // "Type.Value => field.path * scale": a calculated, read-only value that is SET by moving the field it is calculated from
        Binding _src;
        double _scale;

        /// <summary>The spec without the "=> source" part (what is read).</summary>
        public string BaseSpec { get; private set; }

        public Binding(string spec)
        {
            Spec = (spec ?? "").Trim();
            BaseSpec = Spec;
            Name = Spec;
            Resolve();
        }

        public bool IsBound { get { return (_f != null || _p != null) && (_src == null || _src.IsBound); } }

        public Type DeclaringType { get { return _f != null ? _f.DeclaringType : _p != null ? _p.DeclaringType : null; } }

        /// <summary>The object that holds the value (null for static members). False if it is not in the scene right now.</summary>
        public bool TryGetOwner(out object owner)
        {
            owner = null;
            if (_chain.Count == 0 || (_f == null && _p == null)) return false;
            try { return ResolveOwner(out owner); }
            catch { return false; }
        }

        /// <summary>The live Unity object this binding hangs off (null for statics or if it is not in the scene).</summary>
        public UnityEngine.Object RootObject
        {
            get { return (_type == null || !IsBound) ? null : Reflect.Instance(_type, _objName) as UnityEngine.Object; }
        }

        public Type ValueType { get { return _f != null ? _f.FieldType : _p != null ? _p.PropertyType : null; } }
        public bool CanWrite { get { if (_src != null) return _src.CanWrite; return _f != null ? (!_f.IsLiteral && !(_f.IsInitOnly && _f.IsStatic)) : (_p != null && _p.CanWrite); } }

        void Resolve()
        {
            if (Spec.Length == 0) { Error = "not configured"; return; }

            string s = Spec;
            int arrow = s.IndexOf(" => ", StringComparison.Ordinal);
            if (arrow > 0)
            {
                string right = s.Substring(arrow + 4).Trim();
                s = s.Substring(0, arrow).Trim();
                BaseSpec = s;

                int star = right.LastIndexOf('*'), lastDot = s.LastIndexOf('.');
                double scale;
                if (star <= 0 || lastDot <= 0 ||
                    !double.TryParse(right.Substring(star + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out scale) || scale == 0)
                { Error = "bad source, use: Type.Value => field.path * scale"; return; }
                _scale = scale;
                _src = new Binding(s.Substring(0, lastDot) + "." + right.Substring(0, star).Trim());
            }

            int lb = s.IndexOf('['), rb = s.IndexOf(']');
            if (lb > 0 && rb > lb)
            {
                _objName = s.Substring(lb + 1, rb - lb - 1);
                s = s.Substring(0, lb) + s.Substring(rb + 1);
            }

            var parts = s.Split('.');
            if (parts.Length < 2) { Error = "use the form Type.Member"; return; }
            Name = parts[parts.Length - 1];

            // The longest prefix that is a known type is the root; the rest is the member path.
            int k;
            for (k = parts.Length - 1; k >= 1; k--)
            {
                _type = Reflect.FindType(string.Join(".", parts, 0, k));
                if (_type != null) break;
            }
            if (_type == null) { Error = "type not found"; return; }

            var cur = _type;
            for (int i = k; i < parts.Length; i++)
            {
                var f = Reflect.FindField(cur, parts[i]);
                var p = f == null ? Reflect.FindProperty(cur, parts[i]) : null;
                if (f == null && p == null)
                {
                    Error = "member '" + parts[i] + "' not found";
                    _chain.Clear();
                    return;
                }
                _chain.Add(f != null ? (MemberInfo)f : p);
                cur = f != null ? f.FieldType : p.PropertyType;
            }

            var last = _chain[_chain.Count - 1];
            _f = last as FieldInfo;
            _p = last as PropertyInfo;

            if (_p != null && !_p.CanWrite)
            {
                // get-only property (e.g. "public long PlayedTime { get; }"): its value lives in a hidden backing field
                var back = Reflect.FindField(_p.DeclaringType, "<" + _p.Name + ">k__BackingField");
                if (back != null)
                {
                    _chain[_chain.Count - 1] = back;
                    _f = back;
                    _p = null;
                }
            }

            if (_src != null && !_src.IsBound) Error = "source field: " + _src.Error;
        }

        static bool IsStaticMember(MemberInfo m)
        {
            var f = m as FieldInfo;
            if (f != null) return f.IsStatic;
            var p = (PropertyInfo)m;
            var acc = p.GetGetMethod(true) ?? p.GetSetMethod(true);
            return acc != null && acc.IsStatic;
        }

        static object GetMember(MemberInfo m, object o)
        {
            var f = m as FieldInfo;
            return f != null ? f.GetValue(o) : ((PropertyInfo)m).GetValue(o, null);
        }

        /// <summary>Finds the object that directly holds the final member (walking the member chain).</summary>
        bool ResolveOwner(out object owner)
        {
            owner = null;
            object cur = null;
            if (!IsStaticMember(_chain[0]))
            {
                cur = Reflect.Instance(_type, _objName);
                if (cur == null) return false;
            }
            for (int i = 0; i < _chain.Count - 1; i++)
            {
                cur = GetMember(_chain[i], cur);
                if (cur == null) return false;
            }
            owner = cur;
            return true;
        }

        public bool TryGet(out object value)
        {
            value = null;
            if (!IsBound) return false;
            try
            {
                object owner;
                if (!ResolveOwner(out owner)) return false;
                value = _f != null ? _f.GetValue(owner) : _p.GetValue(owner, null);
                return true;
            }
            catch { return false; }
        }

        public bool TryGetFloat(out float f)
        {
            f = 0f;
            object o;
            return TryGet(out o) && Reflect.TryFloat(o, out f);
        }

        public bool TryGetDouble(out double d)
        {
            d = 0.0;
            object o;
            return TryGet(out o) && Reflect.TryDouble(o, out d);
        }

        /// <summary>
        /// Sets a calculated value by moving the field it is calculated from by (wanted - current) / scale. Because it is
        /// based on the value as it is read right now, it also works when the value keeps changing by itself (a running clock).
        /// </summary>
        bool SetViaSource(object value)
        {
            if (!IsBound || !_src.CanWrite) return false;

            double target, now, source;
            object raw;
            if (!Reflect.TryDouble(value, out target) || !TryGetDouble(out now)) return false;
            if (!_src.TryGet(out raw) || !Reflect.TryDouble(raw, out source)) return false;
            return _src.TrySet(source + (target - now) / _scale);
        }

        public bool TrySet(object value)
        {
            if (_src != null) return SetViaSource(value);
            if (!IsBound || !CanWrite) return false;
            try
            {
                object root = null;
                if (!IsStaticMember(_chain[0]))
                {
                    root = Reflect.Instance(_type, _objName);
                    if (root == null) return false;
                }
                return SetChain(root, 0, Reflect.Coerce(value, ValueType));
            }
            catch (Exception e) { Plugin.Log.LogDebug("Set " + Spec + " failed: " + e.Message); return false; }
        }

        static void SetMember(MemberInfo m, object owner, object v)
        {
            var f = m as FieldInfo;
            if (f != null) f.SetValue(owner, v); else ((PropertyInfo)m).SetValue(owner, v, null);
        }

        /// <summary>Sets the last member of the chain. A struct on the way is a copy, so it is written back into its parent.</summary>
        bool SetChain(object cur, int i, object v)
        {
            var m = _chain[i];
            if (i == _chain.Count - 1) { SetMember(m, cur, v); return true; }

            object child = GetMember(m, cur);
            if (child == null) return false;
            bool isStruct = child.GetType().IsValueType;
            if (!SetChain(child, i + 1, v)) return false;
            if (isStruct) SetMember(m, cur, child);
            return true;
        }
    }

    /// <summary>A method call such as "Player.UnlockSkill(Dash)" or "Inventory.AddInspiration(3)".</summary>
    internal class ActionBinding
    {
        public readonly string Spec;
        public string Label;
        public string Error;

        Type _type;
        string _method;
        string[] _args = new string[0];

        public ActionBinding(string spec)
        {
            Spec = spec.Trim();
            Label = Spec;
            int open = Spec.IndexOf('('), close = Spec.LastIndexOf(')');
            if (open < 0 || close < open) { Error = "bad syntax, use Type.Method(args)"; return; }

            var head = Spec.Substring(0, open).Trim();
            var argStr = Spec.Substring(open + 1, close - open - 1).Trim();
            _args = argStr.Length == 0 ? new string[0] : argStr.Split(',').Select(a => a.Trim()).ToArray();

            int dot = head.LastIndexOf('.');
            if (dot <= 0) { Error = "bad syntax, use Type.Method(args)"; return; }
            _method = head.Substring(dot + 1);
            _type = Reflect.FindType(head.Substring(0, dot));
            if (_type == null) Error = "type not found";
            Label = _method + "(" + string.Join(", ", _args) + ")";
        }

        public string Invoke()
        {
            if (Error != null) return Error;
            try
            {
                var m = Reflect.FindMethods(_type, _method).FirstOrDefault(x => x.GetParameters().Length == _args.Length);
                if (m == null) return "no method '" + _method + "' with " + _args.Length + " parameter(s)";

                object inst = null;
                if (!m.IsStatic)
                {
                    inst = Reflect.Instance(_type);
                    if (inst == null) return "no live " + _type.Name + " instance (are you in a level?)";
                }
                var ps = m.GetParameters();
                var args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++) args[i] = Reflect.Coerce(_args[i], ps[i].ParameterType);

                var r = m.Invoke(inst, args);
                return "OK" + (r != null ? " -> " + r : "");
            }
            catch (Exception e) { return (e.InnerException ?? e).Message; }
        }
    }
}
