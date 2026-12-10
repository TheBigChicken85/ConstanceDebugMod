using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ConstanceDebug
{
    /// <summary>
    /// The game's own teleport, as given by the developer:
    ///
    ///   var transitionManager = SceneRegistry.Get&lt;CConTransitionManager&gt;();
    ///   transitionManager.Init(new ConTransitionCommand_Default(
    ///       default, levelId, Direction.East, Vector2.zero,
    ///       SceneRegistry.GlobalConfig.respawnTransitionIn), 0F);
    ///
    /// (and the same with a checkpoint: new ConCheckPointId(text), checkpointId.ExtractLevelId()).
    /// It plays the game's transition and unloads the previous level, so the target level is loaded properly.
    /// Everything is done by reflection; if the game differs from this, a readable message says what was not found.
    /// </summary>
    internal static class GameTeleport
    {
        static string Inner(Exception e) { return (e.InnerException ?? e).Message; }

        /// <summary>An exception with the methods it passed through ("NullReferenceException: ... [at GameTeleport.X &lt; GameTeleport.Y]").</summary>
        public static string Where(Exception e)
        {
            var sb = new System.Text.StringBuilder(e.GetType().Name + ": " + e.Message);
            try
            {
                var frames = new System.Diagnostics.StackTrace(e, false).GetFrames();
                if (frames != null && frames.Length > 0)
                {
                    var names = new List<string>();
                    foreach (var f in frames.Take(4))
                    {
                        var m = f.GetMethod();
                        names.Add(m == null ? "?" : (m.DeclaringType != null ? m.DeclaringType.Name + "." : "") + m.Name);
                    }
                    sb.Append("  [at ").Append(string.Join(" < ", names.ToArray())).Append("]");
                }
            }
            catch { }
            return sb.ToString();
        }

        /// <summary>Runs bookkeeping that must never be able to stop a teleport.</summary>
        static void Quiet(Action a)
        {
            try { a(); }
            catch (Exception e) { Plugin.Log.LogDebug("[Teleport] " + e.Message); }
        }

        static bool _dry;       // a dry run builds everything but does not call into the game

        // ------------------------------------------------------------------ finding the pieces

        internal static MethodInfo GenericGet(Type t)
        {
            for (var c = t; c != null && c != typeof(object); c = c.BaseType)
                foreach (var m in c.GetMethods(Reflect.Declared))
                    if (m.Name == "Get" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 0)
                        return m;
            return null;
        }

        /// <summary>The registry class (CConSceneRegistry / SceneRegistry): the class named in the Collect setting, else the usual names.</summary>
        internal static Type FindRegistryType()
        {
            var names = new List<string>();
            string cm = Features.CollectMethodE != null ? Features.CollectMethodE.Value : null;       // Constance.CConSceneRegistry.Inventory.Collect
            if (!string.IsNullOrEmpty(cm))
            {
                var parts = cm.Split('.');
                if (parts.Length >= 3) names.Add(string.Join(".", parts, 0, parts.Length - 2));
            }
            names.AddRange(new[] { "Constance.CConSceneRegistry", "CConSceneRegistry", "Constance.SceneRegistry", "SceneRegistry" });

            foreach (var n in names)
            {
                var t = Reflect.FindType(n);
                if (t != null && GenericGet(t) != null) return t;
            }
            foreach (var t in Reflect.SearchTypes("SceneRegistry", 30))
                if (GenericGet(t) != null) return t;
            return null;
        }

        static bool TryMember(Type t, object inst, string name, out object value)
        {
            value = null;
            try
            {
                var f = Reflect.FindField(t, name);
                if (f != null) { value = f.GetValue(f.IsStatic ? null : inst); return true; }
                var p = Reflect.FindProperty(t, name);
                var g = p != null ? p.GetGetMethod(true) : null;
                if (g != null) { value = p.GetValue(g.IsStatic ? null : inst, null); return true; }
            }
            catch { }
            return false;
        }

        static MethodInfo FindInit(Type managerType, Type commandType)
        {
            MethodInfo best = null;
            for (var c = managerType; c != null && c != typeof(object); c = c.BaseType)
                foreach (var m in c.GetMethods(Reflect.Declared))
                {
                    if (m.Name != "Init") continue;
                    var ps = m.GetParameters();
                    if (ps.Length < 1 || !ps[0].ParameterType.IsAssignableFrom(commandType)) continue;
                    if (best == null || (ps.Length == 2 && ps[1].ParameterType == typeof(float))) best = m;
                }
            return best;
        }

        static Type _commandType;

        static int UsableConstructors(Type t)
        {
            return t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Count(c => c.GetParameters().Length >= 3);
        }

        /// <summary>
        /// ConTransitionCommand_Default. If the name exists more than once (another namespace, an old copy), the one that has a
        /// constructor with several parameters is the one the developer's call uses.
        /// </summary>
        static float _commandSearchAt = -99f;

        static Type FindCommandType()
        {
            if (_commandType != null) return _commandType;
            if (Time.realtimeSinceStartup - _commandSearchAt < 5f) return null;      // searched a moment ago and found nothing
            _commandSearchAt = Time.realtimeSinceStartup;
            var all = Reflect.SearchTypes("ConTransitionCommand_Default", 30).Where(t => t.Name == "ConTransitionCommand_Default").ToList();
            var found = all.Count > 0 ? all.OrderByDescending(UsableConstructors).First() : Reflect.FindType("ConTransitionCommand_Default");
            _commandType = found;
            return found;
        }

        /// <summary>Is the game's teleport usable? (Not an error: the older position-based warp is used when it is not.)</summary>
        static bool _availOk;
        static string _availWhy;
        static float _availAt = -999f;

        public static void ResetCache() { _availAt = -999f; _commandType = null; _commandSearchAt = -99f; _prefixCache = null; }

        /// <summary>Cached for two seconds: the window asks every frame and finding types is not free.</summary>
        public static bool Available(out string why)
        {
            if (Time.realtimeSinceStartup - _availAt < 2f) { why = _availWhy; return _availOk; }
            _availOk = CheckAvailable(out _availWhy);
            _availAt = Time.realtimeSinceStartup;
            why = _availWhy;
            return _availOk;
        }

        static bool CheckAvailable(out string why)
        {
            why = null;
            var registry = FindRegistryType();
            if (registry == null) { why = "the scene registry class was not found"; return false; }
            if (Reflect.FindType("CConTransitionManager") == null) { why = "CConTransitionManager was not found"; return false; }
            var cmd = FindCommandType();
            if (cmd == null) { why = "ConTransitionCommand_Default was not found"; return false; }
            if (Reflect.FindType("CConTransitionManager") != null && FindInit(Reflect.FindType("CConTransitionManager"), cmd) == null)
            { why = "CConTransitionManager.Init(command, float) was not found"; return false; }
            return true;
        }

        // ------------------------------------------------------------------ making a level / checkpoint id from text

        static string Shape(Type t)
        {
            var parts = new List<string>();
            foreach (var c in t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                parts.Add(t.Name + "(" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name).ToArray()) + ")");
            foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(string))).Take(6))
                parts.Add("static " + m.ReturnType.Name + " " + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name).ToArray()) + ")");
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Take(6))
                parts.Add("field " + f.FieldType.Name + " " + f.Name);
            return t.Name + " has: " + (parts.Count == 0 ? "nothing usable" : string.Join("; ", parts.ToArray()));
        }

        /// <summary>Builds a ConLevelId / ConCheckPointId from text: constructor(string), a Parse-like static method, a conversion operator, or its one text field.</summary>
        static object MakeId(Type t, string text, out string error)
        {
            error = null;
            const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags stat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            // If the game's own constructor / parser exists and REJECTS the text, that answer is final: building the id by hand
            // (below) would skip the game's validation.
            bool validator = false;

            // 1. constructor taking just a string
            foreach (var c in t.GetConstructors(inst))
            {
                var ps = c.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(string))
                {
                    validator = true;
                    try { return c.Invoke(new object[] { text }); } catch (Exception e) { error = Inner(e); }
                }
            }

            // 2. a static method string -> T (Parse, FromString, Create ...), conversion operators last
            string[] order = { "Parse", "FromString", "Create", "From", "op_Implicit", "op_Explicit" };
            var factories = t.GetMethods(stat)
                .Where(m => t.IsAssignableFrom(m.ReturnType) && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string))
                .OrderBy(m => { int i = Array.IndexOf(order, m.Name); return i < 0 ? 99 : i; });
            foreach (var m in factories)
            {
                validator = true;
                try { var o = m.Invoke(null, new object[] { text }); if (o != null) return o; } catch (Exception e) { error = Inner(e); }
            }

            // 3. TryParse(string, out T)
            foreach (var m in t.GetMethods(stat))
            {
                var ps = m.GetParameters();
                if (m.Name != "TryParse" || ps.Length != 2 || ps[0].ParameterType != typeof(string) || !ps[1].ParameterType.IsByRef) continue;
                validator = true;
                try
                {
                    var args = new object[] { text, null };
                    var ok = m.Invoke(null, args);
                    if (ok is bool && (bool)ok && args[1] != null) return args[1];
                    error = "the game does not accept \"" + text + "\" as a " + t.Name;
                }
                catch (Exception e) { error = Inner(e); }
            }

            if (validator) return null;

            // 4. a type that is just one piece of text
            var strFields = t.GetFields(inst).Where(f => f.FieldType == typeof(string)).ToList();
            if (strFields.Count == 1)
            {
                try
                {
                    object o = t.IsValueType ? Activator.CreateInstance(t) : FormatterServices.GetUninitializedObject(t);
                    strFields[0].SetValue(o, text);
                    return o;
                }
                catch (Exception e) { error = Inner(e); }
            }

            error = (error != null ? error + ".  " : "") + "Cannot build a " + t.Name + " from \"" + text + "\".  " + Shape(t);
            return null;
        }

        /// <summary>A level id made the way the boss rush mod gets one: from a checkpoint id "cp_&lt;level&gt;_&lt;guid&gt;" via ExtractLevelId().</summary>
        static object LevelFromCheckpoint(Type cpType, Type levelType, string levelText, ref string error)
        {
            string e;
            var cp = MakeId(cpType, "cp_" + levelText + "_00000000-0000-0000-0000-000000000000", out e);
            if (cp == null) { error = e; return null; }
            var extract = cpType.GetMethods(Reflect.All).FirstOrDefault(m => m.Name == "ExtractLevelId" && m.GetParameters().Length == 0);
            if (extract == null) return null;
            try
            {
                var lv = extract.Invoke(extract.IsStatic ? null : cp, null);
                return lv != null && levelType.IsInstanceOfType(lv) ? lv : null;
            }
            catch (Exception ex) { error = Inner(ex); return null; }
        }

        /// <summary>The game's own IsValid() on a level / checkpoint id (true if it has none).</summary>
        static bool IsValidId(object id)
        {
            if (id == null) return false;
            var m = id.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                      .FirstOrDefault(x => x.Name == "IsValid" && x.GetParameters().Length == 0 && x.ReturnType == typeof(bool));
            if (m == null) return true;
            try { return (bool)m.Invoke(id, null); } catch { return true; }
        }

        // ------------------------------------------------------------------ the teleport

        static string ShapeOfCommand(Type t)
        {
            var parts = new List<string>();
            foreach (var c in t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                parts.Add(t.Name + "(" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name + (p.IsOptional ? "?" : "")).ToArray()) + ")");
            foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Where(m => t.IsAssignableFrom(m.ReturnType)).Take(6))
                parts.Add("static " + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToArray()) + ")");
            return "Constructors / factories: " + (parts.Count == 0 ? "none" : string.Join("; ", parts.ToArray()));
        }

        /// <summary>Value for one constructor / method parameter. False if we cannot know what the game wants there.</summary>
        /// <summary>A static member of a type with the given name (e.g. Direction.East), if it has one.</summary>
        static bool TryStatic(Type t, string name, out object value)
        {
            value = null;
            const BindingFlags st = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            try
            {
                foreach (var f in t.GetFields(st))
                    if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase) && t.IsAssignableFrom(f.FieldType)) { value = f.GetValue(null); return value != null; }
                foreach (var pr in t.GetProperties(st))
                {
                    var g = pr.GetGetMethod(true);
                    if (g != null && g.IsStatic && pr.GetIndexParameters().Length == 0 && string.Equals(pr.Name, name, StringComparison.OrdinalIgnoreCase) && t.IsAssignableFrom(pr.PropertyType))
                    { value = pr.GetValue(null, null); return value != null; }
                }
            }
            catch { }
            return false;
        }

        /// <summary>Value for one constructor / method parameter. False if we cannot know what the game wants there.</summary>
        /// <param name="used">Bit 1: the checkpoint has been given out, bit 2: the level id has.</param>
        static bool TryArg(ParameterInfo p, Type levelType, object levelId, Type checkpointType, object checkpoint, object respawnIn, ref int used, out object value)
        {
            var pt = p.ParameterType;
            value = null;

            if (checkpointType != null && pt == checkpointType)
            {
                // the checkpoint goes into the FIRST checkpoint parameter (ToCheckPoint); a second one (FromCheckPoint) stays at its default
                if ((used & 1) == 0) { used |= 1; value = checkpoint ?? (pt.IsValueType ? Activator.CreateInstance(pt) : null); }
                else value = p.IsOptional ? OptionalDefault(p) : (pt.IsValueType ? Activator.CreateInstance(pt) : null);
                return true;
            }
            // the level id goes into the first parameter that wants one - never into an "object" parameter (everything is an object)
            if (levelId != null && (used & 2) == 0 && pt != typeof(object) && pt.IsInstanceOfType(levelId)) { used |= 2; value = levelId; return true; }

            // the direction: a class / struct with a static East (Direction.East), or an enum with East
            object east;
            if (!pt.IsPrimitive && !pt.IsEnum && TryStatic(pt, "East", out east)) { value = east; return true; }
            if (pt.IsEnum)
            {
                // any other enum keeps the game's own default (optional) or its first value
                if (Array.IndexOf(Enum.GetNames(pt), "East") >= 0) { value = Enum.Parse(pt, "East", true); return true; }
                if (p.IsOptional) { value = OptionalDefault(p); return true; }
                value = Enum.ToObject(pt, 0);
                return true;
            }
            if (pt == typeof(Vector2)) { value = new Vector2(0f, 0f); return true; }
            if (respawnIn != null && pt != typeof(object) && pt.IsInstanceOfType(respawnIn) && (!p.IsOptional || pt == respawnIn.GetType()))
            { value = respawnIn; return true; }

            // "ForceReload": true when asked for, or when the target is the level we are in (the game would ignore it otherwise)
            if (pt == typeof(bool) && p.Name != null && p.Name.IndexOf("ForceReload", StringComparison.OrdinalIgnoreCase) >= 0 && (ForceReload || _autoForce))
            { value = true; return true; }

            // optional parameters keep the value the game declared for them (this must come before the "0F" rule below)
            if (p.IsOptional) { value = OptionalDefault(p); return true; }

            // a direction we know no "East" for: "no direction" (null), as the boss rush mod passes it
            if (!pt.IsValueType && p.Name != null && p.Name.IndexOf("Direction", StringComparison.OrdinalIgnoreCase) >= 0) { value = null; return true; }

            if (pt == typeof(float)) { value = 0f; return true; }
            if (pt.IsValueType) { value = Activator.CreateInstance(pt); return true; }
            return false;      // an object we know nothing about: better to stop than to start a transition the game cannot finish
        }

        static object OptionalDefault(ParameterInfo p)
        {
            var pt = p.ParameterType;
            object d = p.DefaultValue;
            if (d == null || d is DBNull || d == Type.Missing) return pt.IsValueType ? Activator.CreateInstance(pt) : null;
            if (pt.IsEnum) return Enum.ToObject(pt, d);
            return d;
        }

        internal static string DescribeForTest(object o) { return Describe(o); }

        static string Describe(object o)
        {
            if (o == null) return "null";
            string s;
            try { s = o.ToString(); } catch { s = "?"; }
            // the game's own ToString() can return null (an empty id does): that is not an error, just nothing to show
            if (string.IsNullOrEmpty(s)) s = "(empty)";
            if (s.Length > 40) s = s.Substring(0, 40) + "...";
            return o.GetType().Name + "=" + s;
        }

        /// <summary>What was called last, written out (shown in the warp window and the log, to compare with the developer's snippet).</summary>
        public static string LastCall = "";

        /// <summary>Runs the developer's snippet. Returns null on success, otherwise what went wrong.</summary>
        static string Run(Type levelType, object levelId, Type checkpointType, object checkpoint)
        {
            var registry = FindRegistryType();
            if (registry == null) return "the scene registry class was not found";
            var managerType = Reflect.FindType("CConTransitionManager");
            if (managerType == null) return "CConTransitionManager was not found";
            var commandType = FindCommandType();
            if (commandType == null) return "ConTransitionCommand_Default was not found";

            var getGeneric = GenericGet(registry);
            object regInst = null;
            if (!getGeneric.IsStatic)
            {
                regInst = Reflect.Instance(registry);
                if (regInst == null) return "no live scene registry (load a save first)";
            }

            object manager;
            try { manager = getGeneric.MakeGenericMethod(managerType).Invoke(regInst, null); }
            catch (Exception e) { return "SceneRegistry.Get<CConTransitionManager>() failed: " + Inner(e); }
            if (manager == null) return "the transition manager is not available yet (load a save first)";

            // SceneRegistry.GlobalConfig.respawnTransitionIn - the game needs it, so do not go on without it
            object config, respawnIn;
            if (!TryMember(registry, regInst, "GlobalConfig", out config) || config == null) return "SceneRegistry.GlobalConfig was not found (or is empty)";
            if (!TryMember(config.GetType(), config, "respawnTransitionIn", out respawnIn) || respawnIn == null)
                return "SceneRegistry.GlobalConfig.respawnTransitionIn was not found (or is empty)";

            // The developer's call: new ConTransitionCommand_Default(default, levelId, Direction.East, Vector2.zero, respawnTransitionIn).
            // Use the constructor that takes exactly those things. A record's copy constructor (one parameter, "original") is never
            // used, and a constructor with more parameters is fine as long as the extra ones are optional.
            ConstructorInfo ctor = null;
            object[] ctorArgs = null;
            int bestScore = -1, bestLen = int.MaxValue, bestPartial = -1;
            string closestWhy = null;       // why the most promising constructor could not be used
            foreach (var c in commandType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var cps = c.GetParameters();
                if (cps.Length == 1 && cps[0].ParameterType.IsAssignableFrom(commandType)) continue;     // copy constructor

                var args = new object[cps.Length];
                bool ok = true, hasLevel = false; int used = 0;
                int score = 0, failIndex = -1;
                for (int i = 0; i < cps.Length && ok; i++)
                {
                    var pt = cps[i].ParameterType;
                    if (checkpointType != null && pt == checkpointType) score += 3;
                    else if (levelId != null && pt != typeof(object) && pt.IsInstanceOfType(levelId)) { hasLevel = true; score += 3; }
                    else if (pt.IsEnum || pt == typeof(Vector2) || pt.Name == "Direction") score += 2;
                    else if (respawnIn != null && pt != typeof(object) && pt.IsInstanceOfType(respawnIn)) score += 3;
                    ok = TryArg(cps[i], levelType, levelId, checkpointType, checkpoint, respawnIn, ref used, out args[i]);
                    if (!ok) failIndex = i;
                }
                if (!ok && score > bestPartial)
                {
                    bestPartial = score;
                    closestWhy = "cannot fill parameter " + (failIndex + 1) + " (" + cps[failIndex].ParameterType.Name + " " + cps[failIndex].Name + ") of " +
                                 commandType.Name + "(" + string.Join(", ", cps.Select(q => q.ParameterType.Name).ToArray()) + ")";
                }
                if (!ok || !hasLevel) continue;
                if (score > bestScore || (score == bestScore && cps.Length < bestLen))
                {
                    ctor = c; ctorArgs = args; bestScore = score; bestLen = cps.Length;
                }
            }
            if (ctor == null)
            {
                string shape = "none of the constructors of ConTransitionCommand_Default fits the call" +
                               (closestWhy != null ? " (closest: " + closestWhy + ")" : "") + ".  " + ShapeOfCommand(commandType);
                Plugin.Log.LogInfo("[Teleport] " + shape);
                return shape;
            }

            var desc = new List<string>();
            foreach (var a in ctorArgs) desc.Add(Describe(a));
            object command;
            try { command = ctor.Invoke(ctorArgs); }
            catch (Exception e) { return "creating the transition command failed: " + Inner(e); }

            var init = FindInit(manager.GetType(), commandType);
            if (init == null) return "CConTransitionManager.Init(command, float) was not found";

            var ips = init.GetParameters();
            var iargs = new object[ips.Length];
            iargs[0] = command;
            for (int i = 1; i < ips.Length; i++)
            {
                object v;
                int noneLeft = 3;      // Init takes the command and a delay: nothing else to hand out
                if (!TryArg(ips[i], levelType, levelId, checkpointType, checkpoint, respawnIn, ref noneLeft, out v))
                    return "cannot fill parameter " + (i + 1) + " (" + ips[i].ParameterType.Name + " " + ips[i].Name + ") of CConTransitionManager.Init";
                iargs[i] = v;
            }

            LastCall = "new " + commandType.Name + "(" + string.Join(", ", desc.ToArray()) + ")  ->  " + managerType.Name + ".Init(command" +
                       (ips.Length > 1 ? ", " + Describe(iargs[1]) : "") + ")";
            Plugin.Log.LogInfo("[Teleport] " + (_dry ? "dry run, would call " : "calling ") + LastCall);
            if (_dry) return null;

            try { init.Invoke(init.IsStatic ? null : manager, iargs); }
            catch (Exception e) { return "the game's Init failed: " + Inner(e); }
            return null;
        }

        // ------------------------------------------------------------------ is the game busy teleporting? (do not pause it then)

        /// <summary>Teleport with ForceReload = true (needed when the target is the level you are already in).</summary>
        public static bool ForceReload;

        /// <summary>Trace the game's transition methods for 6 s after a teleport, to see what it did with the command.</summary>
        public static bool TraceReaction;
        public static string TraceSummary = "";

        static bool _autoForce;                 // the target is the current level: the game would ignore it without a forced reload
        static float _traceStopAt;
        static string _beforeSig = "";
        static Vector3 _beforePos;
        static bool _hadPlayerBefore, _reactionChecked;

        static bool _busy;
        static string _busyLevel, _busyText;
        static float _busySince, _busyLoadedAt;
        static bool _warned;

        /// <summary>Set when a teleport has not produced the level after a while (usually: the name sent is not the one the game uses).</summary>
        public static string Warning = "";

        /// <summary>True from a teleport until the target level is loaded and has settled. A pause would stop the game's transition for good.</summary>
        public static bool Busy { get { return _busy; } }

        /// <summary>The loaded scenes and the current level, as one string: changes when the game really switches level.</summary>
        static string Signature()
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                sb.Append(sc.name).Append(sc.isLoaded ? '+' : '-').Append('|');
            }
            return sb.Append(CurrentLevelId()).ToString();
        }

        static bool SomethingChanged()
        {
            if (Signature() != _beforeSig) return true;
            var pl = PlayerLocator.Get();
            if (_hadPlayerBefore && pl == null) return true;
            return pl != null && _hadPlayerBefore && (pl.position - _beforePos).sqrMagnitude > 25f;
        }

        static void StartReactionTrace()
        {
            if (!TraceReaction || Trace.Running) return;
            TraceSummary = "";
            Trace.Start("TransitionManager,TransitionCommand");
            _traceStopAt = Time.realtimeSinceStartup + 6f;
        }

        static void FinishTrace()
        {
            if (!Trace.Running) return;
            Trace.Stop();
            var list = Trace.Snapshot(true);
            TraceSummary = list.Count == 0
                ? "After the command the game ran none of the traced transition methods (so it did not even start a transition)."
                : "After the command the game ran: " + string.Join("; ", list.Take(14).Select(e => e.Spec + " x" + e.Count).ToArray());
            Plugin.Log.LogInfo("[Teleport] " + TraceSummary);
        }

        static void MarkBusy(string levelId, string sentText)
        {
            _busy = true;
            _busyLevel = levelId;
            _busyText = sentText;
            _warned = false;
            Warning = "";
            _busySince = Time.realtimeSinceStartup;
            _busyLoadedAt = -1f;

            // what to compare with 3 s later; if this fails the check is simply skipped
            try
            {
                _beforeSig = Signature();
                var player = PlayerLocator.Get();
                _hadPlayerBefore = player != null;
                if (player != null) _beforePos = player.position;
                _reactionChecked = false;
            }
            catch (Exception e)
            {
                _reactionChecked = true;
                Plugin.Log.LogDebug("[Teleport] change check unavailable: " + e.Message);
            }
        }

        /// <summary>Called every frame.</summary>
        public static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (_traceStopAt > 0f && now >= _traceStopAt) { _traceStopAt = 0f; FinishTrace(); }

            if (!_busy) return;
            if (now - _busySince > 30f) { _busy = false; return; }                       // never hold it longer than that

            // 3 s after the command: did the game do anything at all?
            if (!_reactionChecked && now - _busySince > 3f)
            {
                _reactionChecked = true;
                if (!SomethingChanged())
                {
                    Warning = "The game took the command, but 3 s later nothing has changed (same scenes, same place). If you teleported to the level you are " +
                              "in, tick 'Force reload'. Otherwise tick 'Trace the game's reaction' and teleport again: the window then shows which game methods ran.";
                    Plugin.Log.LogWarning("[Teleport] " + Warning);
                }
            }
            if (_busyLevel == null) { if (now - _busySince > 6f) _busy = false; return; }  // a checkpoint: the level id is not known here
            if (IsLevelLoaded(_busyLevel))
            {
                if (_busyLoadedAt < 0f) _busyLoadedAt = now;
                else if (now - _busyLoadedAt > 3f) _busy = false;
            }
            else if (!_warned && now - _busySince > 12f)
            {
                _warned = true;
                Warning = "Level " + _busyLevel + " has not loaded after 12 s. The name sent to the game was '" + _busyText + "' - if the game uses another one " +
                          "(for example with a prefix), set it in 'Level name' in the warp window.";
                Plugin.Log.LogWarning("[Teleport] " + Warning);
            }
        }

        // ------------------------------------------------------------------ the levels that exist

        /// <summary>Names of the scenes in the game's scene list (empty if the game loads levels some other way, e.g. Addressables).</summary>
        static List<string> BuildSceneNames()
        {
            var names = new List<string>();
            try
            {
                int n = SceneManager.sceneCountInBuildSettings;
                for (int i = 0; i < n; i++)
                    names.Add(System.IO.Path.GetFileNameWithoutExtension(SceneUtility.GetScenePathByBuildIndex(i)));
            }
            catch { }
            return names;
        }

        /// <summary>The same name with the room id replaced: "Prod_J19" + J20 -> "Prod_J20".</summary>
        static string Reuse(string name, string oldId, string newId)
        {
            int k = name.IndexOf(oldId, StringComparison.Ordinal);
            return k < 0 ? null : name.Substring(0, k) + newId + name.Substring(k + oldId.Length);
        }

        /// <summary>Text in front of the room id in the names of objects inside the loaded scenes ("Prod_J19-RoomBounds" -> "Prod_").</summary>
        static List<string> _prefixCache;
        static float _prefixAt = -99f;

        static List<string> ObjectPrefixes()
        {
            // scanning the objects of the loaded levels is not free: once every 5 s at most
            if (_prefixCache != null && Time.realtimeSinceStartup - _prefixAt < 5f) return _prefixCache;
            _prefixAt = Time.realtimeSinceStartup;
            _prefixCache = ScanObjectPrefixes();
            return _prefixCache;
        }

        static List<string> ScanObjectPrefixes()
        {
            var found = new List<string>();
            try
            {
                int budget = 3000;
                for (int i = 0; i < SceneManager.sceneCount && found.Count < 3; i++)
                {
                    var sc = SceneManager.GetSceneAt(i);
                    if (!sc.isLoaded) continue;
                    GameObject[] roots;
                    try { roots = sc.GetRootGameObjects(); } catch { continue; }
                    foreach (var root in roots)
                    {
                        var names = new List<string> { root.name };
                        var t = root.transform;
                        for (int c = 0; c < t.childCount; c++) names.Add(t.GetChild(c).name);
                        foreach (var n in names)
                        {
                            if (--budget < 0) return found;
                            string nid = Rooms.IdFromText(n);
                            if (nid == null) continue;
                            int k = n.IndexOf(nid, StringComparison.Ordinal);
                            if (k > 0 && !char.IsLetterOrDigit(n[k - 1]))
                            {
                                string prefix = n.Substring(0, k);
                                if (!found.Contains(prefix)) found.Add(prefix);
                            }
                        }
                    }
                }
            }
            catch { }
            return found;
        }

        /// <summary>
        /// The names the game might use for this level, most certain first, each with where it comes from. The first one is sent:
        /// a name the game does not know is accepted by the id type but then leaves the game on its loading screen.
        /// </summary>
        public static List<KeyValuePair<string, string>> NameCandidates(string id, string label)
        {
            var list = new List<KeyValuePair<string, string>>();
            Action<string, string> add = (name, why) =>
            {
                if (!string.IsNullOrEmpty(name) && !list.Any(k => k.Key == name)) list.Add(new KeyValuePair<string, string>(name, why));
            };

            // 0. a naming rule typed by the user
            string tpl = Features.LevelNameTemplateE != null ? Features.LevelNameTemplateE.Value : null;
            if (!string.IsNullOrWhiteSpace(tpl) && tpl.Contains("{id}")) add(tpl.Trim().Replace("{id}", id), "your level name template '" + tpl.Trim() + "'");

            // 1. loaded scenes: the exact scene of this level, else the same naming applied to this id
            var loaded = new List<string>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (sc.isLoaded) loaded.Add(sc.name);
            }
            var listed = BuildSceneNames();

            // exact names first (certain) ...
            foreach (var n in loaded) if (Rooms.IdFromText(n) == id) add(n, "the loaded scene '" + n + "'");
            foreach (var n in listed) if (Rooms.IdFromText(n) == id) add(n, "the game's scene list");

            // ... then the naming of other levels applied to this id
            foreach (var n in loaded)
            {
                string sid = Rooms.IdFromText(n);
                if (sid != null && sid != id) add(Reuse(n, sid, id), "the naming of the loaded scene '" + n + "'");
            }
            foreach (var n in listed)
            {
                string sid = Rooms.IdFromText(n);
                if (sid != null && sid != id) add(Reuse(n, sid, id), "the naming in the game's scene list");
            }

            // 3. objects inside the loaded levels
            foreach (var prefix in ObjectPrefixes()) add(prefix + id, "objects named '" + prefix + "...' in the loaded level");

            // 4. the game's own checkpoint ids read "cp_Prod_F28_<guid>": the level inside is "Prod_F28"
            add("Prod_" + id, "the naming in the game's checkpoint ids (cp_Prod_F28_...)");

            // 5. last resorts
            add(id, "the plain room id (nothing in the game shows how levels are named)");
            if (!string.IsNullOrEmpty(label)) add(id + " - " + label, "the room id with its description");
            return list;
        }

        /// <summary>One line for the warp window: what would be sent for this room.</summary>
        public static string Describe(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "";
            var c = NameCandidates(id.Trim().ToUpperInvariant(), RoomData.LabelOf(id.Trim().ToUpperInvariant()));
            return c.Count == 0 ? "" : id.Trim().ToUpperInvariant() + " would be sent as '" + c[0].Key + "' (" + c[0].Value + ")";
        }

        /// <summary>The developer's "tel" command: teleport to a level by its id (e.g. "A01").</summary>
        public static bool ToLevel(string id, string label, out string message)
        {
            try { return ToLevelCore(id, label, out message); }
            catch (Exception e)
            {
                message = "internal error in the teleport: " + Where(e);
                Plugin.Log.LogError(e);
                return false;
            }
        }

        /// <summary>Builds everything the teleport would send and reports it, without calling into the game.</summary>
        public static bool DryRunLevel(string id, string label, out string message)
        {
            _dry = true;
            try { return ToLevel(id, label, out message); }
            finally { _dry = false; }
        }

        static bool ToLevelCore(string id, string label, out string message)
        {
            string why;
            if (!Available(out why)) { message = why; return false; }

            var levelType = Reflect.FindType("ConLevelId");
            if (levelType == null) { message = "ConLevelId was not found"; return false; }
            var cpType = Reflect.FindType("ConCheckPointId");

            // The game's scene list is only a reference if it actually holds the levels. Many games load them some other way
            // (Addressables): then the list has just a few unrelated scenes and says nothing about which levels exist.
            var scenes = BuildSceneNames();
            if (scenes.Any(n => Rooms.IdFromText(n) != null) && !scenes.Any(n => Rooms.IdFromText(n) == id))
            {
                message = "No scene for level " + id + " exists in the game's scene list (" + scenes.Count + " scenes checked) - not teleporting.";
                Plugin.Log.LogInfo("[Teleport] " + message);
                return false;
            }

            _autoForce = false;
            Quiet(() => { _autoForce = id == CurrentLevelId(); });
            if (!_dry) Quiet(StartReactionTrace);

            string last = null;
            foreach (var c in NameCandidates(id, label))
            {
                string text = c.Key, err;
                var levelId = MakeId(levelType, text, out err);
                // no usable constructor / parser: make the id from a checkpoint id instead (a game that rejects the text is not bypassed)
                if (levelId == null && cpType != null && err != null && err.Contains("Cannot build a")) levelId = LevelFromCheckpoint(cpType, levelType, text, ref err);
                if (levelId == null) { last = err; continue; }
                if (!IsValidId(levelId)) { last = "the game says '" + text + "' is not a valid level id"; continue; }

                err = Run(levelType, levelId, cpType, null);
                if (err == null)
                {
                    if (_dry) { message = "Dry run OK - the game would be sent '" + text + "' (" + c.Value + ").  " + LastCall; return true; }
                    MarkBusy(id, text);
                    message = "Teleporting to " + text + " (" + c.Value + ")" + (_autoForce ? " - forcing a reload, you are already in this level" : "");
                    Plugin.Log.LogInfo("[Teleport] " + message);
                    return true;
                }
                last = err;
            }
            message = last ?? "teleport failed";
            Plugin.Log.LogInfo("[Teleport] failed: " + message);
            return false;
        }

        /// <summary>The developer's "tel_cp" command: teleport to a checkpoint (its id also names the level).</summary>
        public static bool ToCheckpoint(string text, out string message)
        {
            try { return ToCheckpointCore(text, out message); }
            catch (Exception e)
            {
                message = "internal error in the teleport: " + Where(e);
                Plugin.Log.LogError(e);
                return false;
            }
        }

        public static bool DryRunCheckpoint(string text, out string message)
        {
            _dry = true;
            try { return ToCheckpoint(text, out message); }
            finally { _dry = false; }
        }

        static bool ToCheckpointCore(string text, out string message)
        {
            string why;
            if (!Available(out why)) { message = why; return false; }

            var cpType = Reflect.FindType("ConCheckPointId");
            if (cpType == null) { message = "ConCheckPointId was not found"; return false; }

            _autoForce = false;
            if (!_dry) Quiet(StartReactionTrace);

            string err;
            var checkpoint = MakeId(cpType, text, out err);
            if (checkpoint == null) { message = err; return false; }
            if (!IsValidId(checkpoint)) { message = "the game says '" + text + "' is not a valid checkpoint id (they look like cp_Prod_F28_<guid>)"; return false; }

            var extract = cpType.GetMethods(Reflect.All).FirstOrDefault(m => m.Name == "ExtractLevelId" && m.GetParameters().Length == 0);
            if (extract == null) { message = "ConCheckPointId.ExtractLevelId() was not found"; return false; }

            object levelId;
            try { levelId = extract.Invoke(extract.IsStatic ? null : checkpoint, null); }
            catch (Exception e) { message = "ExtractLevelId failed: " + Inner(e); return false; }
            if (levelId == null) { message = "ExtractLevelId returned nothing"; return false; }
            if (!IsValidId(levelId)) { message = "the game says the level in '" + text + "' is not valid"; return false; }

            err = Run(levelId.GetType(), levelId, cpType, checkpoint);
            if (err != null) { message = err; return false; }

            if (_dry) { message = "Dry run OK - the game would be sent checkpoint '" + text + "'.  " + LastCall; return true; }
            MarkBusy(null, text);
            message = "Teleporting to checkpoint " + text + " (the game's own transition)";
            Plugin.Log.LogInfo("[Teleport] " + message);
            return true;
        }

        // ------------------------------------------------------------------ which level are we in?

        /// <summary>The id of the loaded level (the level scenes are named after it), else the bound current-room value.</summary>
        public static string CurrentLevelId()
        {
            var ids = new List<string>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (!sc.isLoaded) continue;                                  // a level that is still loading is not "the current level"
                string id = Rooms.IdFromText(sc.name);
                if (id != null && !ids.Contains(id)) ids.Add(id);
            }
            if (ids.Count == 1) return ids[0];

            var pl = PlayerLocator.Get();
            if (pl != null && pl.gameObject != null)
            {
                string id = Rooms.IdFromText(pl.gameObject.scene.name);
                if (id != null) return id;
            }
            string active = Rooms.IdFromText(SceneManager.GetActiveScene().name);
            if (active != null) return active;
            if (ids.Count > 0) return ids[0];
            return Rooms.CurrentId();
        }

        /// <summary>Is a level scene with this id loaded right now?</summary>
        public static bool IsLevelLoaded(string id)
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (sc.isLoaded && Rooms.IdFromText(sc.name) == id) return true;     // "loaded", not just "started loading"
            }
            return false;
        }
    }
}
