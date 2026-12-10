using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ConstanceDebug
{
    internal enum HitCat { Hazard = 0, Enemy = 1, Ground = 2, Trigger = 3, Other = 4 }

    /// <summary>
    /// Draws the game's colliders as colour-coded outlines (F10).
    ///
    /// The lines are drawn with GL inside OnGUI, i.e. in the last pass of the frame, after every camera and the game's own UI:
    /// nothing the game renders - fog, mist, post-processing, particles - can cover them.
    ///
    /// Colours: yellow = environmental hazards, red = enemies and the player, turquoise = ground / solid, purple = triggers and
    /// sensors, grey = anything that could not be classified. Which collider gets which colour is decided from its layer, tag,
    /// the names and script types on its object and its parents (editable word lists), then from how it is simulated.
    /// </summary>
    internal static class Hitboxes
    {
        public static bool Enabled;

        const string CastHarmonyId = Plugin.PluginGuid + ".hitboxcasts";
        static readonly Harmony CastHarmony = new Harmony(CastHarmonyId);
        static readonly Dictionary<int, int> ActiveCastFrames = new Dictionary<int, int>();
        static MethodBase _castMethod;
        static bool _castHookAttempted;
        static string _castHookStatus = "not installed";

        // ------------------------------------------------------------------ settings
        public static readonly string[] Names = { "Environmental hazards", "Enemies / player", "Ground / solid", "Triggers / sensors", "Other / unknown" };
        public static readonly string[] ColourNames = { "yellow", "red", "turquoise", "purple", "grey" };
        public static readonly Color[] Colours =
        {
            new Color(1.00f, 0.90f, 0.10f, 1f),
            new Color(1.00f, 0.15f, 0.15f, 1f),
            new Color(0.10f, 0.95f, 0.85f, 1f),
            new Color(0.80f, 0.45f, 1.00f, 1f),
            new Color(0.80f, 0.80f, 0.80f, 1f),
        };

        static readonly ConfigEntry<bool>[] ShowE = new ConfigEntry<bool>[5];
        static ConfigEntry<float> _widthE;
        static ConfigEntry<bool> _flipE;
        static ConfigEntry<string> _hazardE, _enemyE, _groundE;

        public const string DefaultHazard = "hazard,spike,trap,lava,acid,thorn,deadly,killzone,kill zone,damagezone,damage zone,saw,laser,poison,needle,barb,envdamage,burn";
        public const string DefaultEnemy = "enemy,enemies,boss,player,constance,hurtbox,hitbox,hurt box,hit box,attack,projectile,bullet,minion,foe,monster,creature,weapon";
        public const string DefaultGround = "ground,floor,platform,wall,solid,terrain,geometry,oneway,one way,ceiling,slope,collision,blocker";

        public static void Init(ConfigFile cfg)
        {
            const string S = "Hitboxes";
            for (int i = 0; i < 5; i++)
                ShowE[i] = cfg.Bind(S, "Show" + new[] { "Hazards", "Enemies", "Ground", "Triggers", "Other" }[i], true, "Draw " + Names[i].ToLowerInvariant() + " (" + ColourNames[i] + ").");
            _widthE = cfg.Bind(S, "LineWidth", 2f, "Base line width in pixels at 1x zoom; scales with zoom.");
            _flipE = cfg.Bind(S, "FlipVertical", true,
                "The lines are drawn in the GUI pass, where GL's pixel matrix has its origin at the TOP of the screen. If the outlines are mirrored " +
                "(upside down around the middle of the screen), switch this.");
            _hazardE = cfg.Bind(S, "HazardWords", DefaultHazard,
                "Comma-separated words: a collider whose layer / tag / object or parent names / script type names contain one is an environmental hazard (yellow).");
            _enemyE = cfg.Bind(S, "EnemyWords", DefaultEnemy, "The same for enemies and the player (red). Checked after the hazard words.");
            _groundE = cfg.Bind(S, "GroundWords", DefaultGround, "The same for ground / solid (turquoise). Also makes a trigger count as ground.");
        }

        /// <summary>Mirror the lines vertically (GL pixel coordinates in OnGUI count from the top).</summary>
        public static bool FlipY
        {
            get { return _flipE == null || _flipE.Value; }
            set { if (_flipE != null) _flipE.Value = value; }
        }

        public static bool Shown(HitCat c) { return ShowE[(int)c] == null || ShowE[(int)c].Value; }
        public static void SetShown(HitCat c, bool v) { if (ShowE[(int)c] != null) ShowE[(int)c].Value = v; }

        public static float Width
        {
            get { return _widthE != null ? Mathf.Clamp(_widthE.Value, 1f, 10f) : 2f; }
            set { if (_widthE != null) _widthE.Value = Mathf.Clamp(value, 1f, 10f); }
        }

        public static string HazardWords { get { return _hazardE != null ? _hazardE.Value : DefaultHazard; } set { if (_hazardE != null) _hazardE.Value = value; Reclassify(); } }
        public static string EnemyWords { get { return _enemyE != null ? _enemyE.Value : DefaultEnemy; } set { if (_enemyE != null) _enemyE.Value = value; Reclassify(); } }
        public static string GroundWords { get { return _groundE != null ? _groundE.Value : DefaultGround; } set { if (_groundE != null) _groundE.Value = value; Reclassify(); } }

        public static void Toggle()
        {
            Enabled = !Enabled;
            if (!Enabled) ActiveCastFrames.Clear();
            _refreshAt = -99f;
            Plugin.Log.LogInfo("[Hitboxes] " + (Enabled ? "shown" : "hidden"));
        }

        // ------------------------------------------------------------------ the colliders
        sealed class Info
        {
            public Component C;
            public Transform Tr;
            public Component AttackHandler, EntityHitBoxHandler;
            public int Kind;                // 0 bounds only, 1 box, 2 circle, 3 capsule, 4 polygon, 5 edge, 6 composite
            public bool Is3D, Skip, Classified;
            public HitCat Cat = HitCat.Other;
            public string Layer = "";
            public string[] Types = new string[0];
            public Vector2[][] Paths;
            public float PathsAt = -99f;
        }

        static List<Info> _list = new List<Info>();
        static Dictionary<int, Info> _byId = new Dictionary<int, Info>();
        static readonly Queue<Info> Pending = new Queue<Info>();
        static float _refreshAt = -99f;

        /// <summary>Colliders per category (after classification) and how many were drawn last frame.</summary>
        public static readonly int[] Counts = new int[5];
        public static int Total, Drawn;

        static void AddAll(Type t, List<Component> into)
        {
            if (t == null) return;
            try
            {
                foreach (var o in UnityEngine.Object.FindObjectsByType(t, FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                {
                    var c = o as Component;
                    if (c != null) into.Add(c);
                }
            }
            catch (Exception e) { Plugin.Log.LogDebug("[Hitboxes] find " + t.Name + ": " + e.Message); }
        }

        static Info MakeInfo(Component c)
        {
            var i = new Info { C = c, Tr = c.transform };
            i.Is3D = Phys.Collider3D != null && Phys.Collider2D != null ? !Phys.Collider2D.IsInstanceOfType(c) : Phys.Collider2D == null;
            if (!i.Is3D)
            {
                if (Phys.Box2D != null && Phys.Box2D.IsInstanceOfType(c) && Phys.BoxSize != null) i.Kind = 1;
                else if (Phys.Circle2D != null && Phys.Circle2D.IsInstanceOfType(c) && Phys.CircleRadius != null) i.Kind = 2;
                else if (Phys.Capsule2D != null && Phys.Capsule2D.IsInstanceOfType(c) && Phys.CapsuleSize != null) i.Kind = 3;
                else if (Phys.Polygon2D != null && Phys.Polygon2D.IsInstanceOfType(c) && Phys.PolygonPath != null && Phys.PolygonPathCount != null) i.Kind = 4;
                else if (Phys.Edge2D != null && Phys.Edge2D.IsInstanceOfType(c) && Phys.EdgePoints != null) i.Kind = 5;
                else if (Phys.Composite2D != null && Phys.Composite2D.IsInstanceOfType(c) && Phys.CompositePath != null && Phys.CompositePointCount != null && Phys.CompositePathCount != null) i.Kind = 6;
            }
            return i;
        }

        static Component FindOnColliderOrBody(Component c, Component body, Type type)
        {
            if (type == null) return null;
            var component = c.GetComponent(type);
            return component != null || body == null ? component : body.GetComponent(type);
        }

        static Component FindOnCollider(Component c, Type type)
        {
            return type == null ? null : c.GetComponent(type);
        }

        static bool WrapsCollider(Component wrapper, Component collider)
        {
            if (wrapper == null || collider == null || Phys.ConstanceColliderCollider == null) return false;
            var wrappedCollider = Phys.ConstanceColliderCollider(wrapper) as Component;
            return wrappedCollider == collider;
        }

        static void Refresh()
        {
            Phys.Init();
            EnsureCastHook();
            var found = new List<Component>();
            AddAll(Phys.Collider2D, found);
            if (Phys.Collider3D != null && Phys.Collider3D != Phys.Collider2D) AddAll(Phys.Collider3D, found);

            var byId = new Dictionary<int, Info>(found.Count);
            var list = new List<Info>(found.Count);
            foreach (var c in found)
            {
                if (c == null || !c.gameObject.activeInHierarchy) continue;
                int id = c.GetInstanceID();
                Info i;
                if (!_byId.TryGetValue(id, out i)) { i = MakeInfo(c); Pending.Enqueue(i); }
                i.AttackHandler = null;
                i.EntityHitBoxHandler = null;
                if (!i.Is3D)
                {
                    try
                    {
                        var body = Phys.Body2D != null ? Phys.Body2D(c) as Component : null;
                        i.AttackHandler = FindOnColliderOrBody(c, body, Phys.AttackCollision2D);
                        var entityHitBox = FindOnCollider(c, Phys.EntityHitBox2D);
                        if (WrapsCollider(entityHitBox, c)) i.EntityHitBoxHandler = entityHitBox;
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogDebug("[Hitboxes] inspect game hitbox state: " + e.Message);
                    }
                }
                // a collider that is part of a composite is drawn by the composite (merged outline)
                try { i.Skip = !i.Is3D && Phys.UsedByComposite != null && Phys.UsedByComposite(c); } catch { i.Skip = false; }
                byId[id] = i;
                list.Add(i);
            }
            _byId = byId;
            _list = list;
            Total = list.Count;
            RecountCategories();
        }

        static void RecountCategories()
        {
            for (int k = 0; k < Counts.Length; k++) Counts[k] = 0;
            foreach (var i in _list) if (i.Classified && !i.Skip) Counts[(int)i.Cat]++;
        }

        // ------------------------------------------------------------------ classification
        static string[] _hz = new string[0], _en = new string[0], _gr = new string[0];
        static string _hzRaw, _enRaw, _grRaw;

        static string[] Parse(string raw)
        {
            var parts = (raw ?? "").Split(',', ';', '\n');
            var list = new List<string>();
            foreach (var p in parts)
            {
                string w = p.Trim().ToLowerInvariant();
                if (w.Length > 0) list.Add(w);
            }
            return list.ToArray();
        }

        static void RefreshWords()
        {
            if (_hzRaw != HazardWords) { _hzRaw = HazardWords; _hz = Parse(_hzRaw); }
            if (_enRaw != EnemyWords) { _enRaw = EnemyWords; _en = Parse(_enRaw); }
            if (_grRaw != GroundWords) { _grRaw = GroundWords; _gr = Parse(_grRaw); }
        }

        static bool HasAny(string text, string[] words)
        {
            foreach (var w in words) if (text.IndexOf(w, StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        /// <summary>Layer, tag, names and script types of the collider's object and its two parents, lower case.</summary>
        static string BuildText(Info i, out string layerName, out string[] types)
        {
            var go = i.C.gameObject;
            layerName = LayerMask.LayerToName(go.layer) ?? "";
            string tag = "";
            try { tag = go.tag; } catch { }

            var sb = new StringBuilder();
            sb.Append(layerName).Append(' ').Append(tag).Append(' ').Append(go.name);
            var own = new List<string>();

            var t = go.transform;
            for (int depth = 0; t != null && depth < 3; depth++)
            {
                if (depth > 0) sb.Append(' ').Append(t.name);
                foreach (var comp in t.gameObject.GetComponents<Component>())
                {
                    if (comp == null) continue;
                    var ty = comp.GetType();
                    if (!Reflect.IsGameType(ty)) continue;           // only the game's own scripts: built-in names (Tilemap...) would mislead
                    sb.Append(' ').Append(ty.Name);
                    if (depth == 0) own.Add(ty.Name);
                }
                t = t.parent;
            }
            types = own.ToArray();
            return sb.ToString().ToLowerInvariant();
        }

        static bool IsTrigger(Info i)
        {
            if (i.Is3D) return Phys.Trigger3D != null && Phys.Trigger3D(i.C);
            return Phys.Trigger2D != null && Phys.Trigger2D(i.C);
        }

        static bool Simulated(Info i)
        {
            if (i.Is3D)
            {
                if (Phys.Body3D == null || Phys.DetectCollisions3D == null) return true;
                var body = Phys.Body3D(i.C);
                return body == null || Phys.DetectCollisions3D(body);
            }

            if (Phys.Body2D == null || Phys.Simulated2D == null) return true;
            var body2D = Phys.Body2D(i.C);
            return body2D == null || Phys.Simulated2D(body2D);
        }

        /// <summary>True when something moves the collider (a dynamic or kinematic body): the player, enemies, projectiles.</summary>
        static bool IsMoving(Info i)
        {
            if (i.Is3D)
            {
                var b3 = Phys.Body3D != null ? Phys.Body3D(i.C) : null;
                return b3 != null;
            }
            var b = Phys.Body2D != null ? Phys.Body2D(i.C) : null;
            if (b == null) return false;
            if (Phys.BodyType == null) return true;
            return Phys.BodyType(b) != 2;                          // 2 = static
        }

        static void Classify(Info i)
        {
            i.Classified = true;
            try
            {
                RefreshWords();
                string layer;
                string[] types;
                string text = BuildText(i, out layer, out types);
                i.Layer = layer;
                i.Types = types;

                if (HasAny(text, _hz)) i.Cat = HitCat.Hazard;                // hazards first: a hazard may sit on an "enemy"-like object
                else if (HasAny(text, _en)) i.Cat = HitCat.Enemy;
                else if (IsMoving(i)) i.Cat = HitCat.Enemy;                  // something that moves is a creature or a projectile
                else if (HasAny(text, _gr)) i.Cat = HitCat.Ground;
                else if (IsTrigger(i)) i.Cat = HitCat.Trigger;
                else i.Cat = HitCat.Ground;                                  // a static solid collider
            }
            catch (Exception e)
            {
                i.Cat = HitCat.Other;
                Plugin.Log.LogDebug("[Hitboxes] classify: " + e.Message);
            }
        }

        /// <summary>The category a collider got (null if it is unknown or not classified yet). For tests and diagnostics.</summary>
        internal static HitCat? CategoryOf(Component c)
        {
            Info i;
            return c != null && _byId.TryGetValue(c.GetInstanceID(), out i) && i.Classified ? (HitCat?)i.Cat : null;
        }

        /// <summary>Forget all classifications (after the word lists changed).</summary>
        public static void Reclassify()
        {
            foreach (var i in _list) { i.Classified = false; Pending.Enqueue(i); }
            _hzRaw = _enRaw = _grRaw = null;
        }

        static void ClassifyPending(int budgetMs)
        {
            if (Pending.Count == 0) return;
            var sw = Stopwatch.StartNew();
            bool any = false;
            while (Pending.Count > 0 && sw.ElapsedMilliseconds < budgetMs)
            {
                var i = Pending.Dequeue();
                if (i.C == null || i.Classified) continue;
                Classify(i);
                any = true;
            }
            if (any || Pending.Count == 0) RecountCategories();
        }

        /// <summary>Called every frame from Update().</summary>
        public static void Tick()
        {
            PruneActiveCasts();
            if (!Enabled) { ActiveCastFrames.Clear(); return; }
            float now = Time.realtimeSinceStartup;
            if (now - _refreshAt > 0.75f) { _refreshAt = now; Refresh(); }
            ClassifyPending(2);
        }

        static void EnsureCastHook()
        {
            if (_castHookAttempted) return;
            _castHookAttempted = true;

            var type = Phys.EntityHitBox2D;
            if (type == null)
            {
                _castHookStatus = "entity hitbox type not found";
                return;
            }

            _castMethod = type.GetMethod("ExecuteHitBoxCast",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(bool), typeof(bool) }, null);
            if (_castMethod == null)
            {
                _castHookStatus = "ExecuteHitBoxCast not found";
                Plugin.Log.LogWarning("[Hitboxes] CConEntityHitBox.ExecuteHitBoxCast(bool, bool) not found; cast-active hitboxes cannot be shown");
                return;
            }

            try
            {
                var prefix = new HarmonyMethod(typeof(Hitboxes).GetMethod(
                    nameof(TrackEntityHitBoxCast), BindingFlags.Static | BindingFlags.NonPublic));
                CastHarmony.Patch(_castMethod, prefix: prefix);
                _castHookStatus = "installed";
                Plugin.Log.LogInfo("[Hitboxes] tracking active CConEntityHitBox casts");
            }
            catch (Exception e)
            {
                _castMethod = null;
                _castHookStatus = "patch failed";
                Plugin.Log.LogError("[Hitboxes] failed to track CConEntityHitBox casts: " + e);
            }
        }

        static void TrackEntityHitBoxCast(object __instance)
        {
            if (!Enabled) return;
            var component = __instance as Component;
            if (component != null) ActiveCastFrames[component.GetInstanceID()] = Time.frameCount;
        }

        static bool IsActiveCast(Info i)
        {
            if (i.EntityHitBoxHandler == null) return false;
            int frame;
            return ActiveCastFrames.TryGetValue(i.EntityHitBoxHandler.GetInstanceID(), out frame)
                && Time.frameCount - frame <= 1;
        }

        static void PruneActiveCasts()
        {
            if (ActiveCastFrames.Count == 0) return;
            int oldestFrame = Time.frameCount - 1;
            var expired = new List<int>();
            foreach (var entry in ActiveCastFrames)
                if (entry.Value < oldestFrame) expired.Add(entry.Key);
            foreach (int id in expired) ActiveCastFrames.Remove(id);
        }

        public static void Shutdown()
        {
            if (_castMethod != null)
            {
                try { CastHarmony.Unpatch(_castMethod, HarmonyPatchType.Prefix, CastHarmonyId); }
                catch (Exception e) { Plugin.Log.LogError("[Hitboxes] failed to remove cast tracking patch: " + e); }
                _castMethod = null;
            }
            ActiveCastFrames.Clear();
        }

        /// <summary>Synchronous version of Tick for tests and the report: finds and classifies everything now.</summary>
        internal static void RefreshNow()
        {
            Refresh();
            ClassifyPending(int.MaxValue);
        }

        // ------------------------------------------------------------------ drawing
        static Material _mat;
        static bool _matTried;
        static string _lastError;
        static int _skipDisplay, _skipMissing, _skipInactive, _skipDisabled, _skipPhysics, _skipError;
        static int _skipAttack, _skipEntity, _skipConstance, _skipOffscreen, _entityHitBoxesMatched, _castSimulationOverrides;

        static void EnsureMaterial()
        {
            if (_mat != null || _matTried) return;
            _matTried = true;
            foreach (var name in new[] { "Hidden/Internal-Colored", "Sprites/Default", "UI/Default", "GUI/Text Shader" })
            {
                var sh = Shader.Find(name);
                if (sh == null) continue;
                var m = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
                try
                {
                    m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                    m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    m.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
                    m.SetInt("_ZWrite", 0);
                    m.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);   // never hidden by anything
                }
                catch { }
                _mat = m;
                Plugin.Log.LogInfo("[Hitboxes] drawing with the shader " + name);
                return;
            }
            Plugin.Log.LogWarning("[Hitboxes] no usable shader found: using the slower IMGUI line fallback");
        }

        // the view, set once per frame
        static Matrix4x4 _vp;
        static Rect _pr;
        static Matrix4x4 _m;
        static float _widthPx;
        static bool _flip;
        static float _screenH;
        static Color _color;
        static int _segments;
        const int MaxSegments = 80000;

        struct FbSeg { public float X0, Y0, X1, Y1; public Color C; }
        static readonly List<FbSeg> Fallback = new List<FbSeg>();
        static bool _useFallback;

        // the polyline being built
        static float[] _px = new float[256], _py = new float[256];
        static bool[] _ok = new bool[256];
        static int _n;

        static bool Project(float x, float y, float z, out float sx, out float sy)
        {
            float cx = _vp.m00 * x + _vp.m01 * y + _vp.m02 * z + _vp.m03;
            float cy = _vp.m10 * x + _vp.m11 * y + _vp.m12 * z + _vp.m13;
            float cw = _vp.m30 * x + _vp.m31 * y + _vp.m32 * z + _vp.m33;
            if (cw <= 1e-5f) { sx = sy = 0f; return false; }              // behind the camera
            sx = _pr.x + (cx / cw * 0.5f + 0.5f) * _pr.width;
            sy = _pr.y + (cy / cw * 0.5f + 0.5f) * _pr.height;
            return true;
        }

        static void PushWorld(float x, float y, float z)
        {
            if (_n == _px.Length)
            {
                Array.Resize(ref _px, _n * 2);
                Array.Resize(ref _py, _n * 2);
                Array.Resize(ref _ok, _n * 2);
            }
            float sx, sy;
            _ok[_n] = Project(x, y, z, out sx, out sy);
            _px[_n] = sx;
            _py[_n] = sy;
            _n++;
        }

        /// <summary>A point in the collider's local space (x, y), moved to the world by the object's matrix.</summary>
        static void PushLocal(float lx, float ly)
        {
            PushWorld(_m.m00 * lx + _m.m01 * ly + _m.m03,
                      _m.m10 * lx + _m.m11 * ly + _m.m13,
                      _m.m20 * lx + _m.m21 * ly + _m.m23);
        }

        static void Seg(float x0, float y0, float x1, float y1)
        {
            float dx = x1 - x0, dy = y1 - y0;
            float len = Mathf.Sqrt(dx * dx + dy * dy);
            if (len < 0.01f || _segments >= MaxSegments) return;
            _segments++;

            if (_useFallback) { Fallback.Add(new FbSeg { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, C = _color }); return; }

            // GL (inside OnGUI) counts pixels from the top, our projection from the bottom
            if (_flip) { y0 = _screenH - y0; y1 = _screenH - y1; dy = y1 - y0; }

            float hw = _widthPx * 0.5f;
            float ux = dx / len, uy = dy / len;
            // a quad around the segment, a half width longer at both ends so that thick corners have no notch
            x0 -= ux * hw; y0 -= uy * hw; x1 += ux * hw; y1 += uy * hw;
            float nx = -uy * hw, ny = ux * hw;
            GL.Vertex3(x0 + nx, y0 + ny, 0f);
            GL.Vertex3(x1 + nx, y1 + ny, 0f);
            GL.Vertex3(x1 - nx, y1 - ny, 0f);
            GL.Vertex3(x0 - nx, y0 - ny, 0f);
        }

        static void Flush(bool closed)
        {
            for (int k = 0; k + 1 < _n; k++)
                if (_ok[k] && _ok[k + 1]) Seg(_px[k], _py[k], _px[k + 1], _py[k + 1]);
            if (closed && _n > 2 && _ok[_n - 1] && _ok[0]) Seg(_px[_n - 1], _py[_n - 1], _px[0], _py[0]);
            _n = 0;
        }

        static bool Visible(Bounds b)
        {
            Vector3 mn = b.min, mx = b.max;
            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            float z = b.center.z;
            for (int k = 0; k < 4; k++)
            {
                float sx, sy;
                if (!Project((k & 1) == 0 ? mn.x : mx.x, (k & 2) == 0 ? mn.y : mx.y, z, out sx, out sy)) return true;   // partly behind the camera: let it through
                if (sx < minX) minX = sx; if (sx > maxX) maxX = sx;
                if (sy < minY) minY = sy; if (sy > maxY) maxY = sy;
            }
            const float pad = 40f;
            return maxX >= _pr.x - pad && minX <= _pr.x + _pr.width + pad && maxY >= _pr.y - pad && minY <= _pr.y + _pr.height + pad;
        }

        static void LoadPaths(Info i, float now)
        {
            i.PathsAt = now;
            var paths = new List<Vector2[]>();
            try
            {
                if (i.Kind == 4)
                {
                    int n = Phys.PolygonPathCount(i.C);
                    for (int p = 0; p < n; p++) { var a = Phys.PolygonPath(i.C, p); if (a != null && a.Length > 1) paths.Add(a); }
                }
                else if (i.Kind == 5)
                {
                    var a = Phys.EdgePoints(i.C);
                    if (a != null && a.Length > 1) paths.Add(a);
                }
                else if (i.Kind == 6)
                {
                    int n = Phys.CompositePathCount(i.C);
                    for (int p = 0; p < n; p++)
                    {
                        int count = Phys.CompositePointCount(i.C, p);
                        if (count < 2) continue;
                        var a = new Vector2[count];
                        Phys.CompositePath(i.C, p, a);
                        paths.Add(a);
                    }
                }
            }
            catch (Exception e) { _lastError = "geometry of " + i.C.name + ": " + e.Message; }
            i.Paths = paths.ToArray();
        }

        static void EmitShape(Info i, Bounds b, float now)
        {
            Vector2 off = Phys.Offset != null && !i.Is3D ? Phys.Offset(i.C) : new Vector2(0f, 0f);

            switch (i.Kind)
            {
                case 1:      // box
                {
                    var size = Phys.BoxSize(i.C);
                    float hx = size.x * 0.5f, hy = size.y * 0.5f;
                    PushLocal(off.x - hx, off.y - hy); PushLocal(off.x + hx, off.y - hy);
                    PushLocal(off.x + hx, off.y + hy); PushLocal(off.x - hx, off.y + hy);
                    Flush(true);
                    break;
                }
                case 2:      // circle: radius is scaled by the larger axis of the object's scale
                {
                    float r = Phys.CircleRadius(i.C);
                    float sx = Mathf.Sqrt(_m.m00 * _m.m00 + _m.m10 * _m.m10 + _m.m20 * _m.m20);
                    float sy = Mathf.Sqrt(_m.m01 * _m.m01 + _m.m11 * _m.m11 + _m.m21 * _m.m21);
                    float R = r * Mathf.Max(sx, sy);
                    float cx = _m.m00 * off.x + _m.m01 * off.y + _m.m03;
                    float cy = _m.m10 * off.x + _m.m11 * off.y + _m.m13;
                    float cz = _m.m20 * off.x + _m.m21 * off.y + _m.m23;
                    const int steps = 28;
                    for (int k = 0; k < steps; k++)
                    {
                        float a = k * (2f * Mathf.PI / steps);
                        PushWorld(cx + Mathf.Cos(a) * R, cy + Mathf.Sin(a) * R, cz);
                    }
                    Flush(true);
                    break;
                }
                case 3:      // capsule: two half circles joined by straight sides
                {
                    // size is the bounding box; the direction says along which axis the capsule extends
                    var size = Phys.CapsuleSize(i.C);
                    bool horizontal = Phys.CapsuleDirection != null && Phys.CapsuleDirection(i.C) == 1;
                    float r = (horizontal ? size.y : size.x) * 0.5f;                       // the end caps are as wide as the short side
                    float half = Mathf.Max(0f, (horizontal ? size.x : size.y) * 0.5f - r); // half the straight part
                    // the outline is built for a vertical capsule; CapsulePoint turns it by 90 degrees for a horizontal one
                    const int arc = 10;
                    for (int k = 0; k <= arc; k++)                                // top: left to right over the top
                    {
                        float a = Mathf.PI - k * (Mathf.PI / arc);
                        CapsulePoint(off, horizontal, Mathf.Cos(a) * r, half + Mathf.Sin(a) * r);
                    }
                    for (int k = 0; k <= arc; k++)                                // bottom: right to left under the bottom
                    {
                        float a = 2f * Mathf.PI - k * (Mathf.PI / arc);
                        CapsulePoint(off, horizontal, Mathf.Cos(a) * r, -half + Mathf.Sin(a) * r);
                    }
                    Flush(true);
                    break;
                }
                case 4:      // polygon
                case 6:      // composite (merged outline of the colliders that feed it)
                case 5:      // edge (an open line)
                {
                    if (i.Paths == null || now - i.PathsAt > 2f) LoadPaths(i, now);
                    foreach (var path in i.Paths)
                    {
                        for (int k = 0; k < path.Length; k++) PushLocal(path[k].x + off.x, path[k].y + off.y);
                        Flush(i.Kind != 5);
                    }
                    break;
                }
                default:     // anything else (tilemaps without a composite, 3D colliders...): the bounding rectangle
                {
                    Vector3 mn = b.min, mx = b.max;
                    float z = b.center.z;
                    PushWorld(mn.x, mn.y, z); PushWorld(mx.x, mn.y, z); PushWorld(mx.x, mx.y, z); PushWorld(mn.x, mx.y, z);
                    Flush(true);
                    break;
                }
            }
        }

        static void CapsulePoint(Vector2 off, bool horizontal, float x, float y)
        {
            if (horizontal) PushLocal(off.x + y, off.y + x);
            else PushLocal(off.x + x, off.y + y);
        }

        /// <summary>Called from OnGUI. Only draws on Repaint, before the debug windows.</summary>
        public static void Draw()
        {
            if (!Enabled) return;
            var e = Event.current;
            if (e == null || e.type != EventType.Repaint) return;

            var cam = ZoomView.Target;
            if (cam == null) return;

            bool began = false;
            try
            {
                EnsureMaterial();
                _useFallback = _mat == null;
                Fallback.Clear();
                _segments = 0;
                Drawn = 0;
                _skipDisplay = _skipMissing = _skipInactive = _skipDisabled = _skipPhysics = _skipError = 0;
                _skipAttack = _skipEntity = _skipConstance = _skipOffscreen = _entityHitBoxesMatched = _castSimulationOverrides = 0;

                _flip = FlipY;
                _screenH = Screen.height;
                _vp = ZoomView.ViewProj(cam);
                _pr = cam.pixelRect;
                _widthPx = Width * ZoomView.Factor;
                float now = Time.realtimeSinceStartup;

                if (!_useFallback)
                {
                    GL.PushMatrix();
                    began = true;
                    GL.LoadPixelMatrix();
                    _mat.SetPass(0);
                    GL.Begin(GL.QUADS);
                }

                var list = _list;
                for (int k = 0; k < list.Count; k++)
                {
                    var i = list[k];
                    if (i.EntityHitBoxHandler != null) _entityHitBoxesMatched++;
                    if (i.Skip || !i.Classified || !Shown(i.Cat)) { _skipDisplay++; continue; }
                    if (i.C == null || i.Tr == null) { _skipMissing++; continue; }

                    try
                    {
                        if (!i.C.gameObject.activeInHierarchy) { _skipInactive++; continue; }
                        bool enabled = i.Is3D ? (Phys.Enabled3D == null || Phys.Enabled3D(i.C)) : (Phys.Enabled2D == null || Phys.Enabled2D(i.C));
                        if (!enabled) { _skipDisabled++; continue; }
                        bool activeCast = IsActiveCast(i);
                        bool physicsSimulated = Simulated(i);
                        if (!physicsSimulated && !activeCast) { _skipPhysics++; continue; }
                        if (i.AttackHandler != null && Phys.AttackCollisionEnabled != null && !Phys.AttackCollisionEnabled(i.AttackHandler)) { _skipAttack++; continue; }
                        if (i.EntityHitBoxHandler != null && Phys.EntityHitBoxEnabled != null && !Phys.EntityHitBoxEnabled(i.EntityHitBoxHandler)) { _skipEntity++; continue; }
                        bool constanceSimulated = i.EntityHitBoxHandler == null
                            || Phys.ConstanceColliderSimulated == null
                            || Phys.ConstanceColliderSimulated(i.EntityHitBoxHandler);
                        if (!constanceSimulated && !activeCast) { _skipConstance++; continue; }
                        if (activeCast && (!physicsSimulated || !constanceSimulated)) _castSimulationOverrides++;
                        Bounds b = i.Is3D ? (Phys.Bounds3D != null ? Phys.Bounds3D(i.C) : new Bounds()) : (Phys.Bounds2D != null ? Phys.Bounds2D(i.C) : new Bounds());
                        if (!Visible(b)) { _skipOffscreen++; continue; }

                        _color = Colours[(int)i.Cat];
                        if (!_useFallback) GL.Color(_color);
                        _m = i.Tr.localToWorldMatrix;
                        _n = 0;
                        EmitShape(i, b, now);
                        Drawn++;
                    }
                    catch (Exception ex)
                    {
                        // one odd collider must not stop the others
                        _skipError++;
                        _n = 0;
                        _lastError = ex.GetType().Name + ": " + ex.Message;
                        Plugin.Log.LogDebug("[Hitboxes] " + ex.Message);
                    }
                }

                if (_segments >= MaxSegments && _lastError == null) _lastError = "more than " + MaxSegments + " line segments: the rest is not drawn";
            }
            catch (Exception ex)
            {
                _lastError = ex.GetType().Name + ": " + ex.Message;
                Plugin.Log.LogDebug("[Hitboxes] draw: " + ex);
            }
            finally
            {
                if (began)
                {
                    GL.End();
                    GL.PopMatrix();
                }
            }

            if (_useFallback) DrawFallback();
        }

        /// <summary>No shader available: thin rotated rectangles through IMGUI (slow, so capped).</summary>
        static void DrawFallback()
        {
            var oldMatrix = GUI.matrix;
            var oldColor = GUI.color;
            int cap = Math.Min(Fallback.Count, 1500);
            float h = Screen.height;
            for (int k = 0; k < cap; k++)
            {
                var s = Fallback[k];
                float x0 = s.X0, y0 = h - s.Y0, x1 = s.X1, y1 = h - s.Y1;
                float dx = x1 - x0, dy = y1 - y0;
                float len = Mathf.Sqrt(dx * dx + dy * dy);
                GUI.matrix = oldMatrix;
                GUIUtility.RotateAroundPivot(Mathf.Atan2(dy, dx) * Mathf.Rad2Deg, new Vector2(x0, y0));
                GUI.color = s.C;
                GUI.DrawTexture(new Rect(x0, y0 - _widthPx * 0.5f, len, _widthPx), Texture2D.whiteTexture);
            }
            GUI.matrix = oldMatrix;
            GUI.color = oldColor;
        }

        public static string LastError { get { return _lastError; } }

        // ------------------------------------------------------------------ the report (to tune the word lists)
        static bool IsInHierarchy(Transform item, Transform root)
        {
            for (var t = item; t != null; t = t.parent)
                if (t == root) return true;
            return false;
        }

        static string TransformPath(Transform transform)
        {
            var names = new List<string>();
            for (var t = transform; t != null; t = t.parent) names.Add(t.name);
            names.Reverse();
            return string.Join("/", names.ToArray());
        }

        public static string Report()
        {
            var sb = new StringBuilder();
            int n2d = 0, n3d = 0;
            foreach (var i in _list) if (i.Is3D) n3d++; else n2d++;
            sb.Append("Hitboxes: ").Append(_list.Count).Append(" colliders (2D ").Append(n2d).Append(", 3D ").Append(n3d)
              .Append("), ").Append(Drawn).Append(" drawn last frame");
            if (Phys.Collider2D == null && Phys.Collider3D == null) sb.Append("  [no physics types found]");
            sb.AppendLine();

            for (int c = 0; c < 5; c++)
                sb.Append("  ").Append(ColourNames[c]).Append("  ").Append(Names[c]).Append(": ").Append(Counts[c]).AppendLine();
            sb.Append("Last-frame skips: options ").Append(_skipDisplay).Append(", missing ").Append(_skipMissing)
              .Append(", inactive ").Append(_skipInactive)
              .Append(", disabled ").Append(_skipDisabled).Append(", physics ").Append(_skipPhysics)
              .Append(", attack ").Append(_skipAttack).Append(", entity ").Append(_skipEntity)
              .Append(", Constance simulation ").Append(_skipConstance).Append(", off-screen ").Append(_skipOffscreen)
              .Append(", errors ").Append(_skipError).Append("; exact entity-hitbox matches ").Append(_entityHitBoxesMatched)
              .Append(", cast simulation overrides ").Append(_castSimulationOverrides).AppendLine();
            sb.Append("Attack-cast tracking: ").Append(_castHookStatus).AppendLine();

            var layers = new Dictionary<string, int[]>();
            var types = new Dictionary<string, int[]>();
            foreach (var i in _list)
            {
                if (!i.Classified || i.Skip) continue;
                string ln = string.IsNullOrEmpty(i.Layer) ? "(unnamed layer)" : i.Layer;
                int[] arr;
                if (!layers.TryGetValue(ln, out arr)) layers[ln] = arr = new int[5];
                arr[(int)i.Cat]++;
                foreach (var t in i.Types)
                {
                    if (!types.TryGetValue(t, out arr)) types[t] = arr = new int[5];
                    arr[(int)i.Cat]++;
                }
            }
            AppendTable(sb, "Layers", layers, 14);
            AppendTable(sb, "Script types on the collider's object", types, 16);
            var player = PlayerLocator.Get();
            int entityHitBoxCount = 0;
            foreach (var i in _list)
            {
                if (i.EntityHitBoxHandler == null) continue;
                if (entityHitBoxCount++ == 0) sb.AppendLine("Exact entity hitboxes (* = player hierarchy):");
                try
                {
                    bool playerOwned = player != null && IsInHierarchy(i.C.transform, player);
                    bool colliderEnabled = Phys.Enabled2D == null || Phys.Enabled2D(i.C);
                    bool entityEnabled = Phys.EntityHitBoxEnabled == null || Phys.EntityHitBoxEnabled(i.EntityHitBoxHandler);
                    string simulated = Phys.ConstanceColliderSimulated == null
                        ? "unknown"
                        : Phys.ConstanceColliderSimulated(i.EntityHitBoxHandler).ToString();
                    var bounds = Phys.Bounds2D != null ? Phys.Bounds2D(i.C) : new Bounds();
                    sb.Append("  ").Append(playerOwned ? "* " : "  ").Append(TransformPath(i.C.transform))
                      .Append(": collider=").Append(colliderEnabled)
                      .Append(", entity=").Append(entityEnabled)
                      .Append(", simulated=").Append(simulated)
                      .Append(", cast active=").Append(IsActiveCast(i))
                      .Append(", center=").Append(bounds.center)
                      .AppendLine();
                }
                catch (Exception e)
                {
                    sb.Append("  ").Append(TransformPath(i.C.transform)).Append(": error=").Append(e.GetType().Name).AppendLine();
                }
            }
            if (_lastError != null) sb.AppendLine("Last problem: " + _lastError);
            return sb.ToString().TrimEnd();
        }

        static void AppendTable(StringBuilder sb, string title, Dictionary<string, int[]> map, int max)
        {
            var rows = new List<KeyValuePair<string, int[]>>(map);
            rows.Sort((a, b) => Sum(b.Value).CompareTo(Sum(a.Value)));
            sb.AppendLine(title + " (colour counts):");
            for (int r = 0; r < rows.Count && r < max; r++)
            {
                var parts = new List<string>();
                for (int c = 0; c < 5; c++) if (rows[r].Value[c] > 0) parts.Add(ColourNames[c] + " " + rows[r].Value[c]);
                sb.AppendLine("  " + rows[r].Key + ": " + string.Join(", ", parts.ToArray()));
            }
            if (rows.Count > max) sb.AppendLine("  ... " + (rows.Count - max) + " more");
        }

        static int Sum(int[] a) { int s = 0; foreach (var v in a) s += v; return s; }
    }
}
