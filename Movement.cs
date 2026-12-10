using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ConstanceDebug
{
    /// <summary>Finds the player's Transform without knowing the game's classes.</summary>
    internal static class PlayerLocator
    {
        public static string Source = "not found";
        static Transform _cached;
        static float _next;

        public static void Reset() { _cached = null; _next = 0f; }

        public static Transform Get()
        {
            if (_cached != null) return _cached;           // Unity null check: false once destroyed
            if (Time.realtimeSinceStartup < _next) return null;
            _next = Time.realtimeSinceStartup + 0.5f;
            _cached = Find();
            return _cached;
        }

        static Transform Find()
        {
            // 1. explicit setting:  Type  or  Type[ObjectName]
            string spec = Features.PlayerObjectE != null ? Features.PlayerObjectE.Value : "";
            if (!string.IsNullOrWhiteSpace(spec))
            {
                var t = FromSpec(spec.Trim());
                if (t != null) { Source = "setting"; return t; }
            }

            // 2. a GameObject tagged "Player"
            try
            {
                var go = GameObject.FindWithTag("Player");
                if (go != null) { Source = "tag 'Player'"; return go.transform; }
            }
            catch { /* tag does not exist in this game */ }

            // 3. the Unity object that holds the bound health value
            var c = Features.Health.RootObject as Component;
            if (c != null) { Source = "health binding"; return c.transform; }

            Source = "not found";
            return null;
        }

        static Transform FromSpec(string spec)
        {
            string name = null;
            int lb = spec.IndexOf('['), rb = spec.IndexOf(']');
            if (lb > 0 && rb > lb)
            {
                name = spec.Substring(lb + 1, rb - lb - 1);
                spec = spec.Substring(0, lb);
            }
            var type = Reflect.FindType(spec);
            if (type == null) return null;

            var o = Reflect.Instance(type, name);
            var comp = o as Component;
            if (comp != null) return comp.transform;
            var go = o as GameObject;
            return go != null ? go.transform : null;
        }
    }

    internal enum NoclipMode
    {
        /// <summary>Leave the player's physics alone (walls still react to the player).</summary>
        Plain = 0,
        /// <summary>The player's solid colliders ignore solid level colliders; triggers (room transitions) still work.</summary>
        IgnoreSolids = 1,
        /// <summary>Switch the player's physics body off completely. No triggers either, unless the trigger key is held.</summary>
        FreezeBody = 2
    }

    /// <summary>
    /// Per-pair "ignore collision" between the player's solid colliders and every solid collider in the scene.
    /// Trigger colliders are never touched, so room transitions and similar triggers keep working.
    /// Uses reflection so the project needs no reference to the 2D physics module.
    /// </summary>
    internal static class SolidIgnore
    {
        static Type _colType;
        static MethodInfo _ignore;
        static PropertyInfo _isTrigger;
        static bool _initDone, _ok;
        static readonly List<Component[]> Pairs = new List<Component[]>();
        static readonly HashSet<long> Seen = new HashSet<long>();

        public static int Count { get { return Pairs.Count; } }

        static bool Init()
        {
            if (_initDone) return _ok;
            _initDone = true;
            try
            {
                _colType = Type.GetType("UnityEngine.Collider2D, UnityEngine.Physics2DModule");
                var phys = Type.GetType("UnityEngine.Physics2D, UnityEngine.Physics2DModule");
                if (_colType == null || phys == null) return false;
                _ignore = phys.GetMethod("IgnoreCollision", new[] { _colType, _colType, typeof(bool) });
                _isTrigger = _colType.GetProperty("isTrigger");
                _ok = _ignore != null && _isTrigger != null;
            }
            catch { _ok = false; }
            return _ok;
        }

        static bool IsSolid(Component c)
        {
            var b = c as Behaviour;
            if (b == null || !b.enabled) return false;
            try { return !(bool)_isTrigger.GetValue(c, null); }
            catch { return false; }
        }

        /// <summary>Ignores collisions between the player's solid colliders and all solid colliders now in the scene.</summary>
        public static void Refresh(Transform player)
        {
            if (!Init()) return;
            try
            {
                Pairs.RemoveAll(p => p[0] == null || p[1] == null);   // colliders of unloaded rooms

                var mine = new List<Component>();
                foreach (var c in player.GetComponentsInChildren(_colType))
                    if (IsSolid(c)) mine.Add(c);
                if (mine.Count == 0) return;

                var all = UnityEngine.Object.FindObjectsByType(_colType, FindObjectsSortMode.None);
                foreach (var o in all)
                {
                    var other = o as Component;
                    if (other == null || other.transform.IsChildOf(player) || !IsSolid(other)) continue;
                    foreach (var m in mine)
                    {
                        long key = ((long)m.GetInstanceID() << 32) ^ (long)(uint)other.GetInstanceID();
                        if (!Seen.Add(key)) continue;
                        _ignore.Invoke(null, new object[] { m, other, true });
                        Pairs.Add(new[] { m, other });
                    }
                }
            }
            catch (Exception e) { Plugin.Log.LogDebug("Ignore solids: " + e.Message); }
        }

        public static void RestoreAll()
        {
            if (_ok)
            {
                foreach (var p in Pairs)
                {
                    if (p[0] == null || p[1] == null) continue;
                    try { _ignore.Invoke(null, new object[] { p[0], p[1], false }); } catch { }
                }
            }
            Pairs.Clear();
            Seen.Clear();
        }
    }

    /// <summary>
    /// Noclip: every frame (after the game's own code) the player's position is set from our own movement,
    /// so walls and gravity can't push it around. WASD / arrow keys move, Shift is faster. 2D movement.
    /// </summary>
    internal static class NoClip
    {
        public static bool Active;
        public static NoclipMode Mode = NoclipMode.IgnoreSolids;
        public static float Speed = 8f;
        public static float FastMultiplier = 3f;
        public static string Status = "off";

        static Transform _t;
        static Vector3 _pos;
        static Type _rbType;
        static bool _rbTypeLooked;
        static Component _rb;
        static PropertyInfo _simProp, _velProp;
        static bool _prevSimulated, _simOn;
        static float _nextRefresh;

        public static void Toggle() { SetActive(!Active); }

        public static void SetActive(bool on)
        {
            if (on == Active) return;
            if (!on) Detach();
            Active = on;
            Status = on ? "on" : "off";
            Plugin.Log.LogInfo("Noclip " + (on ? "on" : "off") + " (" + Mode + ")");
        }

        /// <summary>Adopts the player's current position (after a warp moved it).</summary>
        public static void Resync()
        {
            if (Active && _t != null) _pos = _t.position;
        }

        public static void SetMode(NoclipMode m)
        {
            if (m == Mode) return;
            var t = _t;
            if (Active && t != null) Detach();
            Mode = m;
            if (Active && t != null) Attach(t);
        }

        public static void LateTick()
        {
            if (!Active) return;

            var t = PlayerLocator.Get();
            if (t == null)
            {
                if (_t != null) Detach();
                Status = "player object not found - bind health (Hunt tab) or set PlayerObject (Inspector)";
                return;
            }
            Status = "on  -  " + t.name + "  (found via " + PlayerLocator.Source + ")";

            if (t != _t) { Detach(); Attach(t); }

            // A big jump means the game teleported the player (room change): follow it instead of dragging back.
            if ((t.position - _pos).sqrMagnitude > 25f) _pos = t.position;

            if (!Plugin.MenuOpen)
            {
                float dx = 0f, dy = 0f;
                if (Keys.Held(KeyCode.A) || Keys.Held(KeyCode.LeftArrow)) dx -= 1f;
                if (Keys.Held(KeyCode.D) || Keys.Held(KeyCode.RightArrow)) dx += 1f;
                if (Keys.Held(KeyCode.S) || Keys.Held(KeyCode.DownArrow)) dy -= 1f;
                if (Keys.Held(KeyCode.W) || Keys.Held(KeyCode.UpArrow)) dy += 1f;

                float speed = Speed * (Keys.Held(KeyCode.LeftShift) ? FastMultiplier : 1f);
                _pos += new Vector3(dx, dy, 0f) * (speed * Time.unscaledDeltaTime);
            }

            t.position = _pos;
            ZeroVelocity();

            if (Mode == NoclipMode.IgnoreSolids && Time.realtimeSinceStartup >= _nextRefresh)
            {
                _nextRefresh = Time.realtimeSinceStartup + 1f;   // picks up the colliders of newly loaded rooms
                SolidIgnore.Refresh(t);
            }
            else if (Mode == NoclipMode.FreezeBody) HandleTriggerKey();
        }

        static void Attach(Transform t)
        {
            _t = t;
            _pos = t.position;
            _rb = null; _simProp = null; _velProp = null; _simOn = false;
            _nextRefresh = 0f;

            if (Mode == NoclipMode.FreezeBody) AttachBody(t);
            // IgnoreSolids is applied by the first LateTick refresh.
        }

        static void AttachBody(Transform t)
        {
            try
            {
                if (!_rbTypeLooked)
                {
                    _rbTypeLooked = true;
                    _rbType = Type.GetType("UnityEngine.Rigidbody2D, UnityEngine.Physics2DModule");
                }
                if (_rbType == null) return;

                var rb = t.GetComponent(_rbType);
                if (rb == null) return;
                _rb = rb;
                _simProp = _rbType.GetProperty("simulated");
                _velProp = _rbType.GetProperty("linearVelocity") ?? _rbType.GetProperty("velocity");

                // A non-simulated body is excluded from physics: no gravity, no collisions, no triggers.
                if (_simProp != null)
                {
                    _prevSimulated = (bool)_simProp.GetValue(_rb, null);
                    _simProp.SetValue(_rb, false, null);
                }
            }
            catch (Exception e) { Plugin.Log.LogDebug("Noclip attach: " + e.Message); }
        }

        /// <summary>Physics-body-off mode: hold the trigger key to switch physics back on so triggers (room transitions) fire.</summary>
        static void HandleTriggerKey()
        {
            if (_rb == null || _simProp == null || Plugin.NoclipTriggerKey == null) return;
            bool want = Keys.Held(Plugin.NoclipTriggerKey.Value);
            if (want == _simOn) return;
            _simOn = want;
            try { _simProp.SetValue(_rb, want ? _prevSimulated : false, null); } catch { }
        }

        static void Detach()
        {
            try
            {
                if (_rb != null)
                {
                    ZeroVelocity();
                    if (_simProp != null) _simProp.SetValue(_rb, _prevSimulated, null);
                }
            }
            catch (Exception e) { Plugin.Log.LogDebug("Noclip detach: " + e.Message); }
            SolidIgnore.RestoreAll();
            _rb = null;
            _t = null;
        }

        static void ZeroVelocity()
        {
            if (_rb == null || _velProp == null) return;
            try { _velProp.SetValue(_rb, new Vector2(0f, 0f), null); } catch { }
        }
    }

    /// <summary>
    /// Frame-step mode: the game is frozen (timeScale 0). Each step lets exactly one frame run with a fixed
    /// delta time (Time.captureFramerate), then freezes again.
    /// </summary>
    internal static class FrameStep
    {
        public static bool Active;
        public static float Fps = 60f;
        public static bool MatchPhysics = true;
        public static int StepsDone;

        /// <summary>If on, the timer only advances on a step when the game itself moved it (keeps loading screens excluded).</summary>
        public static bool TimerOnlyIfMoved;

        static double _timerExpected;
        static bool _timerHave;
        static bool _pending, _running;
        static int _runFrame;
        static float _savedScale = 1f, _savedFixed = 0.02f;
        static int _savedCapture;
        static float _heldSince = -1f, _lastRepeat;

        public static void Toggle() { SetActive(!Active); }

        public static void SetActive(bool on)
        {
            if (on == Active) return;
            if (on)
            {
                _savedScale = Time.timeScale > 0f ? Time.timeScale : 1f;
                _savedFixed = Time.fixedDeltaTime;
                _savedCapture = Time.captureFramerate;
                _pending = false;
                _running = false;
                StepsDone = 0;
                ResyncTimer();
                ApplyTiming();
                Time.timeScale = 0f;
            }
            else
            {
                Time.captureFramerate = _savedCapture;
                Time.fixedDeltaTime = _savedFixed;
                Time.timeScale = _savedScale;
            }
            Active = on;
            Plugin.Log.LogInfo("Frame-step mode " + (on ? "on" : "off"));
        }

        /// <summary>Applies the FPS / physics settings (also call after changing them while active).</summary>
        public static void ApplyTiming()
        {
            int fps = Mathf.RoundToInt(Mathf.Clamp(Fps, 1f, 1000f));
            Time.captureFramerate = fps;
            Time.fixedDeltaTime = MatchPhysics ? 1f / fps : _savedFixed;
        }

        /// <summary>True only during the single frame that a step lets run (used to freeze timers on all other frames).</summary>
        public static bool IsSteppedFrame { get { return _running && Time.frameCount > _runFrame; } }

        public static void RequestStep()
        {
            if (Active && !_pending && !_running) _pending = true;
        }

        /// <summary>Hotkey handling: tap = one step, hold = repeat at the target frame rate.</summary>
        public static void PollStepKey(KeyCode key)
        {
            if (!Active) { _heldSince = -1f; return; }
            float now = Time.unscaledTime;
            if (Keys.Down(key))
            {
                RequestStep();
                _heldSince = now;
                _lastRepeat = now;
            }
            else if (Keys.Held(key) && _heldSince >= 0f && now - _heldSince > 0.4f && now - _lastRepeat >= 1f / Mathf.Max(1f, Fps))
            {
                RequestStep();
                _lastRepeat = now;
            }
            else if (!Keys.Held(key)) _heldSince = -1f;
        }

        /// <summary>Runs in Update. A step requested in frame N lets frame N+1 run at timeScale 1.</summary>
        public static void Tick()
        {
            if (!Active || _running) return;
            Time.timeScale = 0f;
            if (_pending)
            {
                _pending = false;
                _running = true;
                _runFrame = Time.frameCount;
                Time.timeScale = 1f;
            }
        }

        /// <summary>Runs in LateUpdate: freezes again after the stepped frame has run.</summary>
        public static void LateTick()
        {
            if (!Active) return;

            if (_running && Time.frameCount > _runFrame)
            {
                _running = false;
                Time.timeScale = 0f;
                StepsDone++;
                AdvanceTimer();
            }
            else HoldTimer();
        }

        // ---------------------------------------------------------------- in-game timer
        // The bound timer value is owned by frame-step mode: held still on every frozen frame and moved
        // forward by exactly one frame per step, whatever clock the game itself uses.

        /// <summary>Re-reads the timer as the new reference value (after binding it, loading a state, ...).</summary>
        public static void ResyncTimer()
        {
            SpeedTimer.Resync();
            double v;
            if (Features.Timer.IsBound && Features.Timer.TryGetDouble(out v)) { _timerExpected = v; _timerHave = true; }
            else _timerHave = false;
        }

        static void HoldTimer()
        {
            if (!Features.Timer.IsBound || !Features.Timer.CanWrite) return;      // a read-only value cannot be held
            if (!_timerHave) { if (Features.Timer.IsBound) ResyncTimer(); return; }
            Features.Timer.TrySet(_timerExpected);
        }

        static void AdvanceTimer()
        {
            if (!Features.Timer.IsBound || !Features.Timer.CanWrite) return;

            double cur;
            if (!_timerHave || !Features.Timer.TryGetDouble(out cur)) { ResyncTimer(); return; }

            double perSecond = Features.TimerUnits;
            if (cur < _timerExpected - perSecond * 0.5)       // the game reset its timer (new run, load): follow it
            {
                _timerExpected = cur;
                return;
            }

            bool moved = Math.Abs(cur - _timerExpected) > 1e-9;
            if (TimerOnlyIfMoved && !moved) return;            // the game's own timer is paused

            _timerExpected += perSecond / Math.Max(1f, Fps);
            Features.Timer.TrySet(_timerExpected);
        }
    }

    /// <summary>
    /// Keeps the in-game timer in step with the game speed multiplier, using the same timer binding as frame-step mode.
    ///
    /// A timer that runs on real time (Stopwatch, unscaled delta time) ignores Time.timeScale, so at x0.5 it would run
    /// twice as fast as the game. Each frame this looks at what the game added to the timer and, if the game's clock is a
    /// real-time one, scales that by the current time scale (so a paused game also holds the timer). A timer that already
    /// follows Time.timeScale is left alone. It works this out by itself from the first frames.
    /// </summary>
    internal static class SpeedTimer
    {
        public static string Status = "inactive (game speed is x1)";

        static bool _active, _have;
        static double _expected;
        static double _votesScaled, _votesReal;

        public static void Resync() { _have = false; _active = false; }

        public static void LateTick()
        {
            bool speedChanged = Math.Abs(Features.GameSpeed - 1f) > 1e-3f;
            if (FrameStep.Active || !Features.TimerFollowsSpeed || !speedChanged)
            {
                _active = false;
                Status = FrameStep.Active ? "inactive (frame-step mode has the timer)" :
                         !Features.TimerFollowsSpeed ? "switched off" : "inactive (game speed is x1)";
                return;
            }
            if (!Features.Timer.IsBound) { _active = false; Status = "no timer bound yet (Hunt: Time search + Tm)"; return; }
            if (!Features.Timer.CanWrite) { _active = false; Status = "the bound timer is read-only"; return; }

            double cur;
            if (!Features.Timer.TryGetDouble(out cur)) { _active = false; _have = false; Status = "timer not readable (not in a level?)"; return; }

            if (!_active || !_have)
            {
                _active = true; _have = true;
                _expected = cur;
                _votesScaled = _votesReal = 0;
                Status = "following the game speed";
                return;
            }

            double units = Features.TimerUnits;
            double inc = cur - _expected;                        // what the game itself added since our last write
            if (inc < -units * 0.5) { _expected = cur; return; } // the game reset its timer (new run, load): follow it
            if (inc <= 0) return;                                // the game did not move it (paused, loading): leave it

            double dtScaled = Time.deltaTime, dtReal = Time.unscaledDeltaTime;
            if (dtScaled > 1e-6 && dtReal > 1e-6)
            {
                _votesScaled *= 0.98; _votesReal *= 0.98;
                if (Math.Abs(inc - dtScaled * units) < Math.Abs(inc - dtReal * units)) _votesScaled++; else _votesReal++;
            }

            bool gameScaled = _votesScaled > _votesReal;
            double k = gameScaled ? 1.0 : Time.timeScale;        // a real-time clock is slowed / sped up by the current time scale
            Status = gameScaled ? "the game's timer already follows the game speed" : "correcting a real-time timer (x" + k.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ")";

            _expected += inc * k;
            if (Math.Abs(_expected - cur) > 1e-9) Features.Timer.TrySet(_expected);
        }
    }
}
