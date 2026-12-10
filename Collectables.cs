using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace ConstanceDebug
{
    internal class CollectItem
    {
        public ScriptableObject Obj;
        public string TypeName;      // e.g. SConCollectable_InspirationDrawing
        public string Name;          // asset name
        public string Member;        // xyz of SceneRegistry.Collectables.xyz, if it can be found
    }

    internal class RegistryCandidate
    {
        public Type Type;
        public bool HasInventory, HasCollectables;
    }

    /// <summary>
    /// Skills and inspirations are ScriptableObjects (SConCollectable_*). They are unlocked exactly like the game does it:
    ///   SceneRegistry.Inventory.Collect(player, item)
    /// </summary>
    internal static class Collectables
    {
        public static readonly List<CollectItem> Items = new List<CollectItem>();
        public static readonly List<string> TypeNames = new List<string>();
        public static string Status = "Press Refresh (in a loaded game) to list the collectables.";
        public static readonly List<RegistryCandidate> Candidates = new List<RegistryCandidate>();

        // ------------------------------------------------------------------ finding the registry class

        static bool HasMember(Type t, string name)
        {
            return Reflect.FindField(t, name) != null || Reflect.FindProperty(t, name) != null || t.GetNestedType(name, Reflect.All) != null;
        }

        /// <summary>Searches every loaded assembly for classes that look like the registry (name contains "Registry").</summary>
        public static void FindRegistry()
        {
            Candidates.Clear();
            foreach (var t in Reflect.SearchTypes("Registry", 300))
            {
                bool inv = HasMember(t, "Inventory"), col = HasMember(t, "Collectables");
                Candidates.Add(new RegistryCandidate { Type = t, HasInventory = inv, HasCollectables = col });
            }
            Candidates.Sort((a, b) =>
            {
                int sa = (a.HasInventory ? 2 : 0) + (a.HasCollectables ? 1 : 0) + (a.Type.Name.IndexOf("SceneRegistry", StringComparison.OrdinalIgnoreCase) >= 0 ? 4 : 0),
                    sb = (b.HasInventory ? 2 : 0) + (b.HasCollectables ? 1 : 0) + (b.Type.Name.IndexOf("SceneRegistry", StringComparison.OrdinalIgnoreCase) >= 0 ? 4 : 0);
                return sb != sa ? sb.CompareTo(sa) : string.CompareOrdinal(a.Type.FullName, b.Type.FullName);
            });
            Status = Candidates.Count == 0
                ? "No class with 'Registry' in its name was found."
                : Candidates.Count + " possible registry class(es) found - press Use on the right one.";
            Plugin.Log.LogInfo("[Collectables] " + Status + "  " + string.Join(", ", Candidates.Select(c => c.Type.FullName).ToArray()));
        }

        /// <summary>Points the CollectMethod / CollectablesPath settings at a registry class.</summary>
        public static void UseRegistry(Type t)
        {
            Features.CollectMethodE.Value = t.FullName + ".Inventory.Collect";
            Features.CollectablesE.Value = t.FullName + ".Collectables";
            Status = "Using " + t.FullName + " - press Refresh.";
        }

        /// <summary>If exactly one class (preferably a game class) has an Inventory member, use it.</summary>
        static bool TryAutoRegistry()
        {
            FindRegistry();
            var withInv = Candidates.Where(c => c.HasInventory).ToList();
            if (withInv.Count > 1) withInv = withInv.Where(c => Reflect.IsGameType(c.Type)).ToList();
            if (withInv.Count != 1) return false;
            UseRegistry(withInv[0].Type);
            return true;
        }

        /// <summary>Lists every loaded ScriptableObject whose type name contains the filter.</summary>
        public static void Refresh()
        {
            Items.Clear();
            TypeNames.Clear();

            string filter = (Features.CollectTypeE.Value ?? "").Trim();
            var names = BuildMemberNames();
            var seen = new HashSet<int>();

            foreach (var o in Resources.FindObjectsOfTypeAll(typeof(ScriptableObject)))
            {
                var so = o as ScriptableObject;
                if (so == null || !seen.Add(so.GetInstanceID())) continue;

                var t = so.GetType();
                if (filter.Length > 0 && t.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                string member;
                names.TryGetValue(so, out member);
                Items.Add(new CollectItem { Obj = so, TypeName = t.Name, Name = so.name, Member = member });
            }

            Items.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(a.TypeName, b.TypeName);
                return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
            });
            foreach (var i in Items) if (!TypeNames.Contains(i.TypeName)) TypeNames.Add(i.TypeName);

            Status = Items.Count + " collectable(s) in " + TypeNames.Count + " type(s)" +
                     (Items.Count == 0 ? ". Nothing found - load a save first, or change the type filter." : ".");
            Plugin.Log.LogInfo("[Collectables] " + Status);
        }

        public static string PathOf(CollectItem it)
        {
            string root = Features.CollectablesE.Value;
            return string.IsNullOrEmpty(it.Member) ? it.Name : root + "." + it.Member;
        }

        // ------------------------------------------------------------------ the unlock call

        /// <summary>Calls the inventory's Collect(player, item). Returns a status text.</summary>
        public static string Collect(CollectItem it)
        {
            try
            {
                if (Reflect.IsDestroyed(it.Obj)) return it.Name + ": the asset is no longer loaded - press Refresh";

                var trace = new List<string>();
                string methodName;
                object inventory;
                string error = ResolveInventory(out inventory, out methodName, trace);
                if (error != null) { Plugin.Log.LogInfo("[Collectables] " + error); return error; }

                var invType = inventory.GetType();
                var itemType = it.Obj.GetType();
                var pick = PickMethod(invType, itemType, methodName);
                if (pick == null)
                {
                    var found = MethodsNamed(invType, n => n.IndexOf("Collect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                           n.IndexOf("Unlock", StringComparison.OrdinalIgnoreCase) >= 0)
                        .Select(Sig).Distinct().Take(10).ToList();
                    string list = found.Count == 0 ? "none" : string.Join("; ", found.ToArray());
                    Plugin.Log.LogInfo("[Collectables] no " + methodName + " overload accepts " + itemType.FullName + " on " + invType.FullName + ". Overloads: " + list);
                    return "No " + methodName + "(player, item) overload accepts a " + it.TypeName + " on " + invType.Name + ".  Overloads: " + list;
                }

                var cps = pick.Method.GetParameters();
                object player = ResolvePlayer(cps[pick.PlayerIdx].ParameterType, inventory, trace);
                if (player == null)
                {
                    string m = "Could not find a " + cps[pick.PlayerIdx].ParameterType.Name + " to pass as the player.  Tried: " + string.Join("; ", trace.ToArray());
                    Plugin.Log.LogInfo("[Collectables] " + m);
                    return m;
                }

                var args = new object[cps.Length];
                args[pick.PlayerIdx] = player;
                args[pick.ItemIdx] = it.Obj;
                for (int i = 0; i < cps.Length; i++) if (i != pick.PlayerIdx && i != pick.ItemIdx) args[i] = DefaultFor(cps[i]);

                pick.Method.Invoke(pick.Method.IsStatic ? null : inventory, args);
                return "Collected " + it.Name;
            }
            catch (Exception e)
            {
                var inner = e.InnerException ?? e;
                Plugin.Log.LogError(inner);
                return it.Name + ": " + GameTeleport.Where(inner);
            }
        }

        /// <summary>The overload to call: the configured name first, then any method starting with it.</summary>
        static Bound PickMethod(Type invType, Type itemType, string methodName)
        {
            Bound pick = null;
            foreach (Func<string, bool> pass in new Func<string, bool>[]
                     { n => n == methodName, n => n.StartsWith(methodName, StringComparison.OrdinalIgnoreCase) })
            {
                foreach (var m in MethodsNamed(invType, pass))
                {
                    var b = TryBind(m, itemType);
                    if (b != null && (pick == null || b.Score > pick.Score)) pick = b;
                }
                if (pick != null) break;
            }
            return pick;
        }

        /// <summary>A check that changes nothing: what is found, how, and what would be called.</summary>
        public static string CheckText = "";

        public static string Diagnose()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var trace = new List<string>();
                object inv;
                string methodName;
                string err = ResolveInventory(out inv, out methodName, trace);
                sb.AppendLine("Inventory: " + (err == null ? inv.GetType().FullName + " (found)" : "NOT FOUND"));
                foreach (var t in trace) sb.AppendLine("   " + t);
                if (err == null)
                {
                    var invType = inv.GetType();
                    var overloads = MethodsNamed(invType, n => n.IndexOf("Collect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                               n.IndexOf("Unlock", StringComparison.OrdinalIgnoreCase) >= 0)
                        .Select(Sig).Distinct().Take(12).ToList();
                    sb.AppendLine("Methods: " + (overloads.Count == 0 ? "none" : string.Join("; ", overloads.ToArray())));

                    if (Items.Count == 0) sb.AppendLine("Press Refresh to list the collectables; then this check also tests the player argument.");
                    else
                    {
                        var item = Items[0];
                        var pick = PickMethod(invType, item.Obj.GetType(), methodName);
                        if (pick == null) sb.AppendLine("No " + methodName + " overload accepts a " + item.TypeName + ".");
                        else
                        {
                            var cps = pick.Method.GetParameters();
                            sb.AppendLine("Would call: " + Sig(pick.Method) + "  (player = parameter " + (pick.PlayerIdx + 1) + ", " + cps[pick.PlayerIdx].ParameterType.Name + ")");
                            var ptrace = new List<string>();
                            object player = ResolvePlayer(cps[pick.PlayerIdx].ParameterType, inv, ptrace);
                            var uo = player as UnityEngine.Object;
                            sb.AppendLine("Player argument: " + (player == null ? "NOT FOUND" : player.GetType().Name + (uo != null ? " '" + uo.name + "'" : "")));
                            foreach (var t in ptrace) sb.AppendLine("   " + t);
                        }
                    }
                }
            }
            catch (Exception e) { sb.AppendLine("Check failed: " + GameTeleport.Where(e)); }
            CheckText = sb.ToString().TrimEnd();
            Plugin.Log.LogInfo("[Collectables] check:\n" + CheckText);
            return CheckText;
        }

        // ------------------------------------------------------------------ choosing the right overload

        class Bound { public MethodInfo Method; public int PlayerIdx, ItemIdx, Score; }

        static IEnumerable<MethodInfo> MethodsNamed(Type t, Func<string, bool> match)
        {
            for (var c = t; c != null && c != typeof(object); c = c.BaseType)
                foreach (var m in c.GetMethods(Reflect.Declared))
                    if (match(m.Name)) yield return m;
        }

        static string Sig(MethodInfo m)
        {
            string g = m.IsGenericMethodDefinition ? "<" + string.Join(",", m.GetGenericArguments().Select(a => a.Name).ToArray()) + ">" : "";
            return m.Name + g + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name + (p.IsOptional ? "?" : "")).ToArray()) + ")";
        }

        /// <summary>
        /// Can this method take (player, item)? Handles generic methods (Collect&lt;T&gt;), base classes / interfaces,
        /// optional extra parameters and the order (item, player). Null if it cannot.
        /// </summary>
        static Bound TryBind(MethodInfo m, Type itemType)
        {
            var ps = m.GetParameters();
            if (ps.Length < 2) return null;
            for (int i = 2; i < ps.Length; i++) if (!ps[i].IsOptional) return null;

            Bound best = null;
            for (int order = 0; order < 2; order++)
            {
                int pi = order == 0 ? 0 : 1, ii = order == 0 ? 1 : 0;

                MethodInfo cm = m;
                if (m.IsGenericMethodDefinition)
                {
                    if (m.GetGenericArguments().Length != 1 || !ps[ii].ParameterType.IsGenericParameter) continue;
                    try { cm = m.MakeGenericMethod(itemType); } catch { continue; }     // constraints not satisfied
                }

                var declared = cm.GetParameters()[ii].ParameterType;
                if (!declared.IsAssignableFrom(itemType)) continue;

                int score = declared == itemType ? 3
                          : (declared.IsInterface || declared == typeof(object) || declared == typeof(UnityEngine.Object) || declared == typeof(ScriptableObject)) ? 1
                          : 2;
                if (order == 1) score--;                      // prefer (player, item)
                if (best == null || score > best.Score) best = new Bound { Method = cm, PlayerIdx = pi, ItemIdx = ii, Score = score };
            }
            return best;
        }

        static object DefaultFor(ParameterInfo p)
        {
            object d = p.DefaultValue;
            if (d == null || d is DBNull || d == Type.Missing) return p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null;
            if (p.ParameterType.IsEnum) return Enum.ToObject(p.ParameterType, d);
            return d;
        }

        static bool HasCollect(Type t)
        {
            return MethodsNamed(t, n => n.IndexOf("Collect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        n.IndexOf("Unlock", StringComparison.OrdinalIgnoreCase) >= 0).Any();
        }

        /// <summary>Every readable field / property of an object (instance, with base classes). Reading may throw: those are skipped.</summary>
        static IEnumerable<KeyValuePair<string, object>> MembersOf(object target)
        {
            for (var c = target.GetType(); c != null && c != typeof(object); c = c.BaseType)
            {
                foreach (var f in c.GetFields(Reflect.Declared))
                {
                    if (f.IsStatic) continue;
                    object v = null;
                    try { v = f.GetValue(target); } catch { }
                    if (v != null) yield return new KeyValuePair<string, object>(f.Name, v);
                }
                foreach (var p in c.GetProperties(Reflect.Declared))
                {
                    if (p.GetIndexParameters().Length > 0 || !p.CanRead) continue;
                    var g = p.GetGetMethod(true);
                    if (g == null || g.IsStatic) continue;
                    object v = null;
                    try { v = p.GetValue(target, null); } catch { }
                    if (v != null) yield return new KeyValuePair<string, object>(p.Name, v);
                }
            }
        }

        /// <summary>registry.Get&lt;T&gt;() - how the game hands out its managers.</summary>
        static object FromRegistry(Type t, List<string> trace)
        {
            var reg = GameTeleport.FindRegistryType();
            var get = reg != null ? GameTeleport.GenericGet(reg) : null;
            if (get == null) return null;
            object inst = get.IsStatic ? null : Reflect.Instance(reg);
            if (!get.IsStatic && inst == null) { trace.Add("registry has no live instance"); return null; }
            try
            {
                var v = get.MakeGenericMethod(t).Invoke(inst, null);
                if (v == null) trace.Add("registry.Get<" + t.Name + ">() returned nothing");
                return v;
            }
            catch (Exception e) { trace.Add("registry.Get<" + t.Name + ">(): " + (e.InnerException ?? e).Message); return null; }
        }

        /// <summary>The inventory object, found in several ways (each recorded in the trace).</summary>
        static object FindInventory(List<string> trace)
        {
            var reg = GameTeleport.FindRegistryType();
            object regInst = reg != null ? Reflect.Instance(reg) : null;
            trace.Add("registry class: " + (reg == null ? "not found" : reg.FullName + (regInst == null ? " (no live instance)" : " (live instance found)")));

            // a registry member that looks like an inventory
            if (regInst != null)
                foreach (var kv in MembersOf(regInst))
                    if ((kv.Key.IndexOf("Inventory", StringComparison.OrdinalIgnoreCase) >= 0 || kv.Value.GetType().Name.IndexOf("Inventory", StringComparison.OrdinalIgnoreCase) >= 0)
                        && HasCollect(kv.Value.GetType()))
                    {
                        trace.Add("registry member '" + kv.Key + "' (" + kv.Value.GetType().Name + "): used");
                        return kv.Value;
                    }

            // classes that could be the inventory: game classes with a Collect / Unlock method
            var types = Reflect.SearchTypes("Inventory", 200)
                .Where(t => t.IsClass && !t.IsAbstract && Reflect.IsGameType(t) && HasCollect(t))
                .OrderBy(t => t.Name.IndexOf("Player", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 1).ThenBy(t => t.Name.Length)
                .Take(8).ToList();
            trace.Add("inventory classes: " + (types.Count == 0 ? "none with a Collect method" : string.Join(", ", types.Select(t => t.Name).ToArray())));

            foreach (var t in types)
            {
                var v = FromRegistry(t, trace);
                if (v != null) { trace.Add("registry.Get<" + t.Name + ">(): used"); return v; }
            }
            foreach (var t in types)
            {
                var v = Reflect.Instance(t);
                if (v != null) { trace.Add("live " + t.Name + " object: used"); return v; }
            }
            return null;
        }

        /// <summary>Finds the inventory: the configured path first, then the other ways. Returns an error text or null.</summary>
        static string ResolveInventory(out object inventory, out string methodName, List<string> trace)
        {
            inventory = null;
            methodName = "Collect";

            string spec = (Features.CollectMethodE.Value ?? "").Trim();
            int dot = spec.LastIndexOf('.');
            if (dot > 0) methodName = spec.Substring(dot + 1);

            // 1. the configured path (Type.member.member)
            if (dot <= 0) trace.Add("CollectMethod setting must look like SceneRegistry.Inventory.Collect");
            else
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    spec = (Features.CollectMethodE.Value ?? "").Trim();
                    dot = spec.LastIndexOf('.');
                    if (dot <= 0) break;
                    methodName = spec.Substring(dot + 1);
                    var holder = new Binding(spec.Substring(0, dot));
                    if (holder.TryGet(out inventory) && inventory != null)
                    {
                        trace.Add("configured path " + spec.Substring(0, dot) + ": found");
                        return null;
                    }
                    // the configured class name does not exist: try to find the real one once
                    if (attempt == 0 && !holder.IsBound && holder.Error == "type not found" && TryAutoRegistry()) continue;
                    trace.Add("configured path " + spec.Substring(0, dot) + ": " + (holder.IsBound ? "nothing there" : holder.Error));
                    break;
                }
            }
            inventory = null;

            // 2. the other ways
            inventory = FindInventory(trace);
            if (inventory != null) return null;

            return "Could not find the game's inventory.  Tried: " + string.Join("; ", trace.ToArray()) + ".  Press 'Check (no changes)' on the Unlocks tab for details.";
        }

        /// <summary>Finds what to pass as the "player" argument. Every attempt is recorded in the trace.</summary>
        static object ResolvePlayer(Type t, object inventory, List<string> trace)
        {
            // 1. a component of the right type on the player object
            var tr = PlayerLocator.Get();
            if (tr == null) trace.Add("player object: not located (see the Player tab)");
            else
            {
                if (typeof(Component).IsAssignableFrom(t))
                {
                    var c = tr.GetComponent(t) ?? tr.GetComponentInParent(t) ?? tr.GetComponentInChildren(t);
                    if (c != null) return c;
                    trace.Add("no " + t.Name + " on the player object '" + tr.name + "'");
                }
                if (t == typeof(GameObject)) return tr.gameObject;
            }

            // 2. the registry's Get<T>()
            var v = FromRegistry(t, trace);
            if (v != null) return v;

            // 3. a live object (singleton or scene object)
            try { v = Reflect.Instance(t); } catch { v = null; }
            if (v != null) return v;

            // 4. any live component that is of that type (also when it is an interface / base class)
            try
            {
                foreach (var o in UnityEngine.Object.FindObjectsByType(typeof(MonoBehaviour), FindObjectsInactive.Include, FindObjectsSortMode.None))
                    if (o != null && t.IsInstanceOfType(o)) return o;
                trace.Add("no live " + t.Name + " in the loaded scenes");
            }
            catch (Exception e) { trace.Add("scene search: " + e.Message); }

            // 5. something the inventory itself holds (it usually knows its owner)
            foreach (var kv in MembersOf(inventory))
                if (t.IsInstanceOfType(kv.Value)) { trace.Add("the inventory's own '" + kv.Key + "': used"); return kv.Value; }
            trace.Add("the inventory holds no " + t.Name);
            return null;
        }

        // ------------------------------------------------------------------ SceneRegistry.Collectables.xyz names

        /// <summary>Maps each collectable object to its member name on SceneRegistry.Collectables (best effort, used for display only).</summary>
        static Dictionary<object, string> BuildMemberNames()
        {
            var map = new Dictionary<object, string>(new RefEquality());
            try
            {
                string path = (Features.CollectablesE.Value ?? "").Trim();
                if (path.Length == 0) return map;

                object holder = null;
                Type holderType = null;

                var b = new Binding(path);
                object o;
                if (b.TryGet(out o) && o != null) { holder = o; holderType = o.GetType(); }
                else
                {
                    // SceneRegistry.Collectables may also be a nested (static) class
                    int dot = path.LastIndexOf('.');
                    var outer = dot > 0 ? Reflect.FindType(path.Substring(0, dot)) : null;
                    if (outer != null) holderType = outer.GetNestedType(path.Substring(dot + 1), Reflect.All);
                    if (holderType == null) holderType = Reflect.FindType(path);
                }
                if (holderType == null) return map;

                foreach (var f in holderType.GetFields(Reflect.All))
                {
                    if (!f.IsStatic && holder == null) continue;
                    AddMember(map, f.Name, SafeGet(() => f.GetValue(f.IsStatic ? null : holder)));
                }
                foreach (var p in holderType.GetProperties(Reflect.All))
                {
                    var g = p.GetGetMethod(true);
                    if (g == null || p.GetIndexParameters().Length > 0) continue;
                    if (!g.IsStatic && holder == null) continue;
                    AddMember(map, p.Name, SafeGet(() => p.GetValue(g.IsStatic ? null : holder, null)));
                }
            }
            catch (Exception e) { Plugin.Log.LogDebug("[Collectables] names: " + e.Message); }
            return map;
        }

        static object SafeGet(Func<object> read)
        {
            try { return read(); } catch { return null; }
        }

        static void AddMember(Dictionary<object, string> map, string name, object value)
        {
            var u = value as UnityEngine.Object;
            if (u != null && !map.ContainsKey(u)) map[u] = name;
        }
    }
}
