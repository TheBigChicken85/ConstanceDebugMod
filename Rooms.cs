using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ConstanceDebug
{
    // ====================================================================================================
    // Rooms, room transitions and quickwarp
    //
    // The game moves between rooms with a "screen transition" that sets up the camera, the room's objects
    // and so on. Teleporting the player alone skips all of that. So after a warp this
    // file replays the game's own room-change call (found with the Trace tab) and re-applies the position.
    // ====================================================================================================

    /// <summary>Access to Rigidbody2D / Animator / Physics2D through reflection (no compile-time module reference).</summary>
    internal static class PhysAccess
    {
        public static Type RbType, AnimType;
        public static PropertyInfo RbVel, RbAng, AnimLayers, InfoHash, InfoTime;
        public static MethodInfo AnimGetState, AnimPlay, AnimUpdate, SyncTransforms;
        static bool _done;

        public static void Init()
        {
            if (_done) return;
            _done = true;
            try
            {
                RbType = Type.GetType("UnityEngine.Rigidbody2D, UnityEngine.Physics2DModule");
                if (RbType != null)
                {
                    RbVel = RbType.GetProperty("linearVelocity") ?? RbType.GetProperty("velocity");
                    RbAng = RbType.GetProperty("angularVelocity");
                    if (RbVel == null || RbAng == null) RbType = null;
                }

                var p2d = Type.GetType("UnityEngine.Physics2D, UnityEngine.Physics2DModule");
                if (p2d != null) SyncTransforms = p2d.GetMethod("SyncTransforms", Type.EmptyTypes);

                AnimType = Type.GetType("UnityEngine.Animator, UnityEngine.AnimationModule");
                if (AnimType != null)
                {
                    AnimLayers = AnimType.GetProperty("layerCount");
                    AnimGetState = AnimType.GetMethod("GetCurrentAnimatorStateInfo", new[] { typeof(int) });
                    AnimPlay = AnimType.GetMethod("Play", new[] { typeof(int), typeof(int), typeof(float) });
                    AnimUpdate = AnimType.GetMethod("Update", new[] { typeof(float) });
                    if (AnimLayers != null && AnimGetState != null)
                    {
                        InfoHash = AnimGetState.ReturnType.GetProperty("fullPathHash");
                        InfoTime = AnimGetState.ReturnType.GetProperty("normalizedTime");
                    }
                    if (AnimLayers == null || AnimGetState == null || AnimPlay == null || InfoHash == null || InfoTime == null) AnimType = null;
                }
            }
            catch { }
        }

        public static void ZeroVelocity(GameObject go)
        {
            try
            {
                Init();
                if (RbType == null) return;
                var rb = go.GetComponent(RbType);
                if (rb == null) return;
                RbVel.SetValue(rb, new Vector2(0f, 0f), null);
                RbAng.SetValue(rb, 0f, null);
            }
            catch { }
        }

        public static void Sync()
        {
            try { Init(); if (SyncTransforms != null) SyncTransforms.Invoke(null, null); } catch { }
        }
    }

    internal class RoomInfo
    {
        public string Id, Area, Label;
    }

    /// <summary>The room list, taken from the world map (area letters = map colours).</summary>
    internal static class RoomData
    {
        public static readonly string[] Areas = { "P", "V", "F", "J", "A", "C", "VD" };
        public static readonly string[] AreaColours = { "blue", "teal", "orange", "magenta", "purple", "red", "dark" };

        public static readonly List<RoomInfo> All = Build();

        /// <summary>The description on the map ("pogo unlock tent" for C91), if the room has one.</summary>
        public static string LabelOf(string id)
        {
            var r = All.Find(x => x.Id == id);
            return r != null ? r.Label : null;
        }

        static void Range(List<RoomInfo> l, string area, int from, int to)
        {
            for (int i = from; i <= to; i++) l.Add(new RoomInfo { Id = area + i.ToString("00"), Area = area });
        }

        static List<RoomInfo> Build()
        {
            var l = new List<RoomInfo>();
            Range(l, "P", 1, 3);
            Range(l, "V", 1, 28);
            l.Add(new RoomInfo { Id = "V30", Area = "V" });
            Range(l, "F", 1, 30);
            Range(l, "J", 1, 22);
            Range(l, "A", 1, 33);
            Range(l, "C", 1, 5);
            foreach (int n in new[] { 90, 91, 93, 94, 95 })
                l.Add(new RoomInfo { Id = "C" + n, Area = "C", Label = n == 91 ? "pogo unlock tent" : null });
            Range(l, "VD", 1, 3);
            return l;
        }

        public static string AreaOf(string id)
        {
            if (id.StartsWith("VD", StringComparison.OrdinalIgnoreCase)) return "VD";
            return id.Length > 0 ? id.Substring(0, 1).ToUpperInvariant() : "";
        }

        /// <summary>The map rooms plus any extra IDs from the config (e.g. "V29;C92").</summary>
        public static List<RoomInfo> WithExtras()
        {
            var list = new List<RoomInfo>(All);
            var have = new HashSet<string>(list.Select(r => r.Id));
            foreach (var raw in (Features.ExtraRoomsE != null ? Features.ExtraRoomsE.Value : "").Split(';'))
            {
                var id = raw.Trim().ToUpperInvariant();
                if (id.Length >= 2 && have.Add(id)) list.Add(new RoomInfo { Id = id, Area = AreaOf(id) });
            }
            return list;
        }
    }

    internal static class Rooms
    {
        // ---------------------------------------------------------------- recorded room-change call

        public static object LastInstance;
        public static object[] LastArgs;
        public static int Calls;

        /// <summary>Called by the Harmony prefix on the room-change method.</summary>
        public static void Record(object instance, object[] args)
        {
            LastInstance = instance;
            LastArgs = args == null ? null : (object[])args.Clone();
            Calls++;
        }

        // ---------------------------------------------------------------- current room

        public static object CurrentValue()
        {
            object o;
            return Features.Room.TryGet(out o) ? o : null;
        }

        public static string CurrentText()
        {
            var o = CurrentValue();
            return o == null ? null : Cand.Describe(o);
        }

        static readonly Regex StrictId = new Regex(@"(?<![A-Z0-9])(VD|[PVFJAC])(\d{2})(?![0-9A-Za-z])");
        static readonly Regex LooseId = new Regex(@"(?<![A-Za-z0-9])(VD|[PVFJAC])(\d{2})(?![0-9A-Za-z])", RegexOptions.IgnoreCase);

        /// <summary>Finds a room ID such as "F05" inside a name like "Room_F05 (Clone)".</summary>
        public static string IdFromText(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var m = StrictId.Match(text);
            if (!m.Success) m = LooseId.Match(text);
            return m.Success ? m.Groups[1].Value.ToUpperInvariant() + m.Groups[2].Value : null;
        }

        public static string CurrentId() { return IdFromText(CurrentText()); }

        // ---------------------------------------------------------------- replaying the transition

        static string _methodSpec;
        static MethodInfo _method;

        static MethodInfo FindRoomMethod(string spec, int argCount, out Type type)
        {
            type = null;
            int dot = spec.LastIndexOf('.');
            if (dot <= 0) return null;
            type = Reflect.FindType(spec.Substring(0, dot));
            if (type == null) return null;
            return Reflect.FindMethods(type, spec.Substring(dot + 1)).FirstOrDefault(m => m.GetParameters().Length == argCount);
        }

        /// <summary>Converts a found room transform into whatever the method parameter wants (Transform, GameObject, a component).</summary>
        static object ForParameter(Transform room, Type paramType)
        {
            if (room == null) return null;
            if (paramType.IsAssignableFrom(typeof(Transform))) return room;
            if (paramType == typeof(GameObject) || paramType == typeof(UnityEngine.Object)) return room.gameObject;
            if (typeof(Component).IsAssignableFrom(paramType)) return room.GetComponent(paramType);
            return null;
        }

        /// <summary>
        /// Calls the game's room-change method again. args = the arguments of its last real call; if a room object
        /// is given, the argument that referred to a room is swapped for it (used by quickwarp).
        /// </summary>
        public static string Replay(object[] args, object instance, Transform otherRoom)
        {
            string spec = Features.RoomMethodE.Value;
            if (string.IsNullOrWhiteSpace(spec)) return "no room-change method configured";
            if (args == null) return "no room change observed yet - cross one door normally first";

            try
            {
                Type type;
                var m = FindRoomMethod(spec.Trim(), args.Length, out type);
                if (m == null) return "room-change method not found (" + spec + ")";

                var call = (object[])args.Clone();
                var ps = m.GetParameters();

                if (otherRoom != null)
                {
                    bool done = false;
                    for (int i = 0; i < call.Length && !done; i++)
                    {
                        var sub = ForParameter(otherRoom, ps[i].ParameterType);
                        bool wasRoom = call[i] is UnityEngine.Object || (call[i] is string && IdFromText((string)call[i]) != null);
                        if (sub != null && wasRoom) { call[i] = sub; done = true; }
                    }
                    if (!done) return "could not find which argument is the room";
                }

                object target = null;
                if (!m.IsStatic)
                {
                    target = Reflect.IsDestroyed(instance) ? null : instance;
                    if (target == null) target = Reflect.Instance(type);
                    if (target == null) return "no live " + type.Name + " to call it on";
                }

                var result = m.Invoke(target, call);
                var routine = result as IEnumerator;
                if (routine != null)
                {
                    var mb = target as MonoBehaviour ?? Plugin.Self;
                    mb.StartCoroutine(routine);
                }
                return "replayed " + type.Name + "." + m.Name;
            }
            catch (Exception e) { return "failed: " + (e.InnerException ?? e).Message; }
        }

        /// <summary>
        /// Runs after the player was moved by a warp: replays the room change, updates the
        /// current-room value, runs the user's extra calls and snaps the camera.
        /// </summary>
        public static string AfterTeleport(object[] args, object instance, object roomValue, Transform otherRoom, bool replay = true)
        {
            var notes = new List<string>();

            if (replay && !string.IsNullOrWhiteSpace(Features.RoomMethodE.Value))
                notes.Add(Replay(args, instance, otherRoom));

            if (roomValue != null && Features.Room.IsBound && Features.Room.CanWrite && Features.Room.TrySet(roomValue))
                notes.Add("current room set");

            foreach (var raw in (Features.AfterTeleportE.Value ?? "").Split(';'))
            {
                var spec = raw.Trim();
                if (spec.Length == 0) continue;
                notes.Add(spec + ": " + new ActionBinding(spec).Invoke());
            }

            if (Features.SnapCameraE.Value && SnapCamera()) notes.Add("camera snapped");
            return string.Join("; ", notes.ToArray());
        }

        static bool SnapCamera()
        {
            var cam = Camera.main;
            var pl = PlayerLocator.Get();
            if (cam == null || pl == null) return false;
            var cp = cam.transform.position;
            cam.transform.position = new Vector3(pl.position.x, pl.position.y, cp.z);
            return true;
        }

        // ---------------------------------------------------------------- keeping the player where we put it

        static Vector3 _reapplyPos;
        static int _reapplyLeft;
        static float _nextLearn;

        /// <summary>A room transition often moves the player to a door; re-apply the wanted position for a few frames.</summary>
        static bool _reapplyKeepVelocity;

        /// <summary>
        /// Keeps the player at a position for a few frames. A caller may pass its own short frame count and keepVelocity,
        /// so a player who was falling keeps falling instead of hanging in the air.
        /// </summary>
        public static void StartReapply(Vector3 worldPos, int frames = -1, bool keepVelocity = false)
        {
            _reapplyPos = worldPos;
            _reapplyKeepVelocity = keepVelocity;
            _reapplyLeft = Math.Max(0, frames >= 0 ? frames : Features.ReapplyFramesE.Value);
        }

        public static bool Reapplying { get { return _reapplyLeft > 0; } }

        public static void LateTick()
        {
            if (_reapplyLeft > 0)
            {
                _reapplyLeft--;
                var pl = PlayerLocator.Get();
                if (pl != null && (pl.position - _reapplyPos).sqrMagnitude > 1e-4f)
                {
                    pl.position = _reapplyPos;
                    if (!_reapplyKeepVelocity) PhysAccess.ZeroVelocity(pl.gameObject);
                    PhysAccess.Sync();
                    NoClip.Resync();
                }
            }

            Warps.AutoLearnTick();
        }
    }

    // ====================================================================================================
    // Warp points + quickwarp
    // ====================================================================================================

    internal class WarpPoint
    {
        public float X, Y, Z;
        public string Scene = "";
        public string RoomText = "";
        public bool Auto;
    }

    internal static class Warps
    {
        public class RoomCall { public object[] Args; public object Instance; }

        public static readonly Dictionary<string, WarpPoint> Points = new Dictionary<string, WarpPoint>();
        /// <summary>The room-change call that led into each room, learned during this session.</summary>
        public static readonly Dictionary<string, RoomCall> CallsById = new Dictionary<string, RoomCall>();
        static int _assocCalls = -1;
        public static string Status = "";
        static float _nextLearn;

        public static string FilePath
        {
            get { return Path.Combine(BepInEx.Paths.ConfigPath, "constance_warps.txt"); }
        }

        // ---------------------------------------------------------------- persistence

        public static string Serialize()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in Points.OrderBy(k => k.Key))
            {
                var p = kv.Value;
                sb.Append(kv.Key).Append('|')
                  .Append(p.X.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                  .Append(p.Y.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                  .Append(p.Z.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                  .Append((p.Scene ?? "").Replace('|', '/')).Append('|')
                  .Append(p.Auto ? "1" : "0").Append('|')
                  .Append((p.RoomText ?? "").Replace('|', '/')).Append('\n');
            }
            return sb.ToString();
        }

        public static void Deserialize(string text)
        {
            Points.Clear();
            foreach (var line in (text ?? "").Split('\n'))
            {
                var f = line.Trim().Split('|');
                if (f.Length < 6) continue;
                float x, y, z;
                if (!float.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out x)) continue;
                if (!float.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) continue;
                if (!float.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out z)) continue;
                Points[f[0]] = new WarpPoint { X = x, Y = y, Z = z, Scene = f[4], Auto = f[5] == "1", RoomText = f.Length > 6 ? f[6] : "" };
            }
        }

        public static void Load()
        {
            try { if (File.Exists(FilePath)) Deserialize(File.ReadAllText(FilePath)); }
            catch (Exception e) { Plugin.Log.LogWarning("Could not read warp points: " + e.Message); }
        }

        static void Save()
        {
            try { File.WriteAllText(FilePath, Serialize()); }
            catch (Exception e) { Plugin.Log.LogWarning("Could not write warp points: " + e.Message); }
        }

        // ---------------------------------------------------------------- editing

        public static string SaveHere(string id)
        {
            var pl = PlayerLocator.Get();
            if (pl == null) return "player not found";
            var p = pl.position;
            Points[id] = new WarpPoint { X = p.x, Y = p.y, Z = p.z, Scene = SceneManager.GetActiveScene().name, RoomText = Rooms.CurrentText() ?? "", Auto = false };
            Save();
            return "Saved warp point for " + id + " at (" + p.x.ToString("0.0", CultureInfo.InvariantCulture) + ", " + p.y.ToString("0.0", CultureInfo.InvariantCulture) + ")";
        }

        public static void Forget(string id)
        {
            if (Points.Remove(id)) Save();
        }

        public static string Describe(string id)
        {
            WarpPoint p;
            if (!Points.TryGetValue(id, out p)) return "no position known yet";
            return (p.Auto ? "learned entry point" : "saved point") + " (" + p.X.ToString("0.0", CultureInfo.InvariantCulture) + ", " +
                   p.Y.ToString("0.0", CultureInfo.InvariantCulture) + ")" + (string.IsNullOrEmpty(p.Scene) ? "" : ", scene " + p.Scene);
        }

        /// <summary>When the current-room value is bound, remember the first position seen in each room you visit.</summary>
        public static void AutoLearnTick()
        {
            if (Time.realtimeSinceStartup < _nextLearn) return;
            _nextLearn = Time.realtimeSinceStartup + 1f;
            if (!Features.Room.IsBound || NoClip.Active || Rooms.Reapplying) return;

            string text = Rooms.CurrentText();
            string id = Rooms.IdFromText(text);
            if (id == null) return;

            if (Rooms.Calls != _assocCalls)
            {
                _assocCalls = Rooms.Calls;
                if (Rooms.LastArgs != null)
                    CallsById[id] = new RoomCall { Args = (object[])Rooms.LastArgs.Clone(), Instance = Rooms.LastInstance };
            }
            if (Points.ContainsKey(id)) return;

            var pl = PlayerLocator.Get();
            if (pl == null) return;
            var p = pl.position;
            Points[id] = new WarpPoint { X = p.x, Y = p.y, Z = p.z, Scene = SceneManager.GetActiveScene().name, RoomText = text, Auto = true };
            Save();
            Plugin.Log.LogInfo("[Warp] learned entry point for " + id);
        }

        // ---------------------------------------------------------------- finding a room object in the scene

        /// <summary>The shallowest scene object whose name contains the room ID (e.g. "F05", "Room_F05", "F05 (Clone)").</summary>
        public static Transform FindRoomObject(string id)
        {
            var strict = new Regex("(?<![A-Z0-9])" + Regex.Escape(id) + "(?![0-9A-Za-z])");
            var loose = new Regex("(?<![A-Za-z0-9])" + Regex.Escape(id) + "(?![0-9A-Za-z])", RegexOptions.IgnoreCase);

            Transform best = null;
            int bestDepth = int.MaxValue, bestKids = -1;
            var all = UnityEngine.Object.FindObjectsByType(typeof(Transform), FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var o in all)
            {
                var t = o as Transform;
                if (t == null || !(strict.IsMatch(t.name) || loose.IsMatch(t.name))) continue;

                int depth = 0;
                for (var p = t.parent; p != null; p = p.parent) depth++;
                if (depth < bestDepth || (depth == bestDepth && t.childCount > bestKids))
                {
                    best = t; bestDepth = depth; bestKids = t.childCount;
                }
            }
            return best;
        }

        static bool TryCenter(Transform t, out Vector3 center)
        {
            center = t.position;
            bool any = false;
            Bounds b = default(Bounds);
            foreach (var r in t.GetComponentsInChildren<Renderer>())
            {
                if (!any) { b = r.bounds; any = true; }
                else b.Encapsulate(r.bounds);
            }
            if (any) center = b.center;
            return any;
        }

        // ---------------------------------------------------------------- warping

        /// <summary>
        /// Warps to a room. The game's own teleport is used when it exists (it plays the transition and unloads the old level);
        /// otherwise the player is moved to a remembered position (older method).
        /// </summary>
        public static string Warp(string id)
        {
            string message;
            if (GameTeleport.ToLevel(id, RoomData.LabelOf(id), out message)) return message;
            try { return "Game teleport not used (" + message + "). " + WarpByPosition(id); }
            catch (Exception e)
            {
                Plugin.Log.LogError(e);
                return "Game teleport not used (" + message + "). The position method failed as well: " + GameTeleport.Where(e);
            }
        }

        static string WarpByPosition(string id)
        {
            var pl = PlayerLocator.Get();
            if (pl == null) return "player not found (bind health in Hunt, or set PlayerObject)";

            WarpPoint pt;
            Points.TryGetValue(id, out pt);
            var roomObj = FindRoomObject(id);

            Vector3 pos;
            string source;
            if (pt != null)
            {
                pos = new Vector3(pt.X, pt.Y, pt.Z);
                source = pt.Auto ? "learned entry point" : "saved point";
                string scene = SceneManager.GetActiveScene().name;
                if (!string.IsNullOrEmpty(pt.Scene) && pt.Scene != scene) source += " (saved in scene '" + pt.Scene + "', you are in '" + scene + "')";
            }
            else if (roomObj != null)
            {
                TryCenter(roomObj, out pos);
                pos = new Vector3(pos.x, pos.y, pl.position.z);
                source = "centre of scene object '" + roomObj.name + "'";
            }
            else
            {
                return "No position known for " + id + ". Visit it once (with the current-room value bound it is learned automatically) " +
                       "or stand there and press 'Save here'.";
            }

            Teleport(pl, pos);
            RoomCall rc;
            string hook = CallsById.TryGetValue(id, out rc)
                ? Rooms.AfterTeleport(rc.Args, rc.Instance, null, null)               // the exact call that entered this room before
                : Rooms.AfterTeleport(Rooms.LastArgs, Rooms.LastInstance, null, roomObj); // otherwise swap the room into the last call
            Rooms.StartReapply(pos);
            return "Warped to " + id + " via " + source + (hook.Length > 0 ? "  [" + hook + "]" : "");
        }

        public static void Teleport(Transform player, Vector3 pos)
        {
            player.position = pos;
            PhysAccess.ZeroVelocity(player.gameObject);
            PhysAccess.Sync();
            NoClip.Resync();
        }
    }
}
