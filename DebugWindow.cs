using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using UnityEngine;

namespace ConstanceDebug
{
    internal class DebugWindow
    {
        static readonly string[] Tabs = { "Player", "Hunt", "Tools", "Unlocks", "Trace", "Discover", "Inspector", "Hitboxes" };

        Rect _rect = new Rect(30, 30, 780, 660);
        int _tab;
        Vector2 _scroll;
        string _status = "";
        GUIStyle _clip;

        // Player tab
        string _hpAmt = "1", _ptAmt = "1";

        // Unlocks tab
        string _ulFilterBuf = "", _ulSearch = "";
        int _ulType;                                   // 0 = every type, 1.. = Collectables.TypeNames[_ulType - 1]
        List<CollectItem> _ulView = new List<CollectItem>();

        // calculated values: the fields they are calculated from (Inspector and Tools tab)
        string _srcFor = "";
        List<SourceHit> _srcHits = new List<SourceHit>();

        // Trace tab
        string _trKw = "room,transition,screen,camera,door,scene";
        bool _trShowNoisy;
        List<TraceEntry> _trView = new List<TraceEntry>();

        // Hunt tab
        string _huntClass = "", _huntValue = "", _huntTol = "0.02", _huntText = "", _huntTime = "";
        bool _huntNested = true, _huntStatics, _huntFlags;

        // Discover tab
        string _kw = "health,hp,paint,ink,mana,damage,hurt,timer,room";
        int _kind;
        List<Hit> _hits = new List<Hit>();

        // Inspector tab
        string _typeName = "";
        string _filter = "";
        Type _inspectType;
        string _inspectName;
        readonly List<string> _instanceNames = new List<string>();
        readonly List<string> _inspectPath = new List<string>();   // members opened below the class, e.g. _timer > _ticks
        string _inspectRootSpec;
        readonly List<Binding> _rows = new List<Binding>();
        List<Binding> _view = new List<Binding>();
        readonly Dictionary<string, string> _buf = new Dictionary<string, string>();

        // ------------------------------------------------------------------ frame

        public void Draw()
        {
            if (_clip == null)
                _clip = new GUIStyle(GUI.skin.label) { wordWrap = false, clipping = TextClipping.Clip };

            float s = Mathf.Clamp(Plugin.UIScale.Value, 0.5f, 3f);
            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1f));
            _rect = GUI.Window(0xC0DE, _rect, Window, "Constance Debug Menu   [" + Plugin.ToggleKey.Value + " to hide]");
            GUI.matrix = old;
        }

        void Window(int id)
        {
            _tab = GUILayout.Toolbar(_tab, Tabs);
            GUILayout.Space(6);

            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));
            switch (_tab)
            {
                case 0: PlayerTab(); break;
                case 1: HuntTab(); break;
                case 2: ToolsTab(); break;
                case 3: UnlocksTab(); break;
                case 4: TraceTab(); break;
                case 5: DiscoverTab(); break;
                case 6: InspectorTab(); break;
                case 7: HitboxTab(); break;
            }
            GUILayout.EndScrollView();

            GUILayout.BeginHorizontal();
            GUILayout.Label(_status);
            if (GUILayout.Button("Reload config", GUILayout.Width(110)))
            {
                Features.Reload();
                _status = "Config reloaded";
            }
            GUILayout.EndHorizontal();

            GUI.DragWindow(new Rect(0, 0, 10000, 20));
        }

        // ------------------------------------------------------------------ Player

        void PlayerTab()
        {
            Stat("Health", Features.Health, Features.MaxHealth, ref _hpAmt, ref Features.LockHealth);
            Stat("Paint", Features.Paint, Features.MaxPaint, ref _ptAmt, ref Features.LockPaint);

            GUILayout.BeginVertical("box");
            bool pause = GUILayout.Toggle(Features.PauseWhileOpen, "Pause the game while a menu window is open");
            if (pause != Features.PauseWhileOpen)
            {
                Features.PauseWhileOpen = pause;
                Plugin.OnPauseToggled(pause);
            }

            // The slider edits the WANTED speed (applied every frame while the game runs). It used to read and write
            // Time.timeScale directly, which the pause option and the game itself kept resetting.
            GUILayout.BeginHorizontal();
            GUILayout.Label("Game speed x" + Features.GameSpeed.ToString("0.00", CultureInfo.InvariantCulture), GUILayout.Width(140));
            float sp = GUILayout.HorizontalSlider(Features.GameSpeed, 0.05f, 5f);
            if (!Mathf.Approximately(sp, Features.GameSpeed)) Features.GameSpeed = Mathf.Round(sp * 20f) / 20f;
            if (GUILayout.Button("Reset", GUILayout.Width(60))) Features.GameSpeed = 1f;
            GUILayout.EndHorizontal();
            GUILayout.Label("Applied while the game is running - not while it is paused by the game, by a window or by frame-step mode.");

            Features.TimerFollowsSpeed = GUILayout.Toggle(Features.TimerFollowsSpeed,
                "In-game timer follows the game speed (uses the timer bound with Tm; set its units on the Tools tab)");
            GUILayout.Label("   Timer: " + SpeedTimer.Status);
            GUILayout.EndVertical();
        }

        void Stat(string label, Binding cur, Binding max, ref string amt, ref bool lockIt)
        {
            GUILayout.BeginVertical("box");
            GUILayout.Label(label + ":  " + Show(cur) + " / " + Show(max));
            if (!cur.IsBound) GUILayout.Label("   current value: " + cur.Error + "  (bind it in the Discover tab)");
            if (!max.IsBound) GUILayout.Label("   max value: " + max.Error + "  (needed for Fill / Lock)");

            GUILayout.BeginHorizontal();
            amt = GUILayout.TextField(amt, GUILayout.Width(70));
            float a = ParseF(amt);
            if (GUILayout.Button("Set")) Set(cur, a);
            if (GUILayout.Button("+")) Add(cur, a);
            if (GUILayout.Button("-")) Add(cur, -a);
            if (GUILayout.Button("Fill to max")) FillMax(cur, max);
            if (GUILayout.Button("Set max")) Set(max, a);
            GUILayout.EndHorizontal();

            lockIt = GUILayout.Toggle(lockIt, "Infinite " + label.ToLower() + " (keep at max)");
            GUILayout.EndVertical();
        }

        static string Clock(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "?";
            int h = (int)(seconds / 3600), m = (int)(seconds / 60) % 60;
            double s = seconds - h * 3600 - m * 60;
            return (h > 0 ? h + ":" + m.ToString("00") : m.ToString()) + ":" + s.ToString("00.00", CultureInfo.InvariantCulture);
        }

        static string Show(Binding b)
        {
            object v;
            return b.TryGet(out v) && v != null ? Reflect.SafeText(v) : "?";
        }

        static float ParseF(string s)
        {
            float f;
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out f) ? f : 0f;
        }

        void Set(Binding b, float v)
        {
            _status = b.TrySet(v)
                ? b.Name + " = " + v
                : b.IsBound ? "Could not set " + b.Name + " (no live instance yet? read-only?)" : "Not bound yet";
        }

        void Add(Binding b, float d)
        {
            float c;
            if (b.TryGetFloat(out c)) Set(b, c + d); else _status = "Could not read " + (b.IsBound ? b.Name : "value");
        }

        void FillMax(Binding cur, Binding max)
        {
            float m;
            if (max.TryGetFloat(out m)) Set(cur, m); else _status = "Max value is not bound";
        }

        // ------------------------------------------------------------------ Hitboxes + zoom

        string _hzBuf, _enBuf, _grBuf, _hitReport = "";
        bool _hitBufInit;

        void HitboxTab()
        {
            if (!_hitBufInit) { _hitBufInit = true; _hzBuf = Hitboxes.HazardWords; _enBuf = Hitboxes.EnemyWords; _grBuf = Hitboxes.GroundWords; }

            Hitboxes.Enabled = GUILayout.Toggle(Hitboxes.Enabled, "Show hitboxes   [" + Plugin.HitboxKey.Value + "]   (drawn above everything, also fog and mist)");
            for (int c = 0; c < 5; c++)
            {
                var cat = (HitCat)c;
                var old = GUI.color;
                GUI.color = Hitboxes.Colours[c];
                bool on = GUILayout.Toggle(Hitboxes.Shown(cat), "   " + Hitboxes.ColourNames[c] + " - " + Hitboxes.Names[c] + "   (" + Hitboxes.Counts[c] + ")");
                GUI.color = old;
                if (on != Hitboxes.Shown(cat)) Hitboxes.SetShown(cat, on);
            }
            GUILayout.Label("Colliders found: " + Hitboxes.Total + "   drawn last frame: " + Hitboxes.Drawn +
                            (Hitboxes.LastError != null ? "   problem: " + Hitboxes.LastError : ""));

            bool flip = GUILayout.Toggle(Hitboxes.FlipY, "Mirror vertically   (switch this if the outlines are upside down around the middle of the screen)");
            if (flip != Hitboxes.FlipY) Hitboxes.FlipY = flip;

            GUILayout.BeginHorizontal();
            GUILayout.Label("Line width at 1x " + Hitboxes.Width.ToString("0.0") + " px", GUILayout.Width(130));
            float w = GUILayout.HorizontalSlider(Hitboxes.Width, 1f, 8f);
            if (Math.Abs(w - Hitboxes.Width) > 0.05f) Hitboxes.Width = w;
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("Zoom x" + ZoomView.Factor.ToString("0.00") + "     hold [" + Plugin.ZoomInKey.Value + "] to zoom in, [" + Plugin.ZoomOutKey.Value +
                            "] to zoom out, [" + Plugin.ZoomResetKey.Value + "] to reset" +
                            (ZoomView.Zoomed && ZoomView.Applications == 0 ? "     (not reaching the camera yet)" : ""));
            GUILayout.BeginHorizontal();
            float f = GUILayout.HorizontalSlider(ZoomView.Factor, ZoomView.Min, ZoomView.Max);
            if (Math.Abs(f - ZoomView.Factor) > 1e-3f) ZoomView.SetFactor(f);
            if (GUILayout.Button("Reset zoom", GUILayout.Width(110))) ZoomView.Factor = 1f;
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("Words that decide the colour. A collider's layer, tag, the names of its object and parents and the names of the game's scripts on them are searched.");
            GUILayout.Label("Order: hazard words, enemy words, anything that is moved by physics (red), ground words, triggers (purple), everything else solid (turquoise).");
            WordRow("Yellow (hazards)", ref _hzBuf);
            WordRow("Red (enemy / player)", ref _enBuf);
            WordRow("Turquoise (ground)", ref _grBuf);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Apply words", GUILayout.Width(140))) Plugin.Defer(() => { Hitboxes.HazardWords = _hzBuf; Hitboxes.EnemyWords = _enBuf; Hitboxes.GroundWords = _grBuf; });
            if (GUILayout.Button("Back to defaults", GUILayout.Width(140)))
                Plugin.Defer(() =>
                {
                    _hzBuf = Hitboxes.DefaultHazard; _enBuf = Hitboxes.DefaultEnemy; _grBuf = Hitboxes.DefaultGround;
                    Hitboxes.HazardWords = _hzBuf; Hitboxes.EnemyWords = _enBuf; Hitboxes.GroundWords = _grBuf;
                });
            if (GUILayout.Button("Report layers / scripts", GUILayout.Width(180))) Plugin.Defer(() => { Hitboxes.RefreshNow(); _hitReport = Hitboxes.Report(); });
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_hitReport))
            {
                GUILayout.Label(_hitReport);
                if (GUILayout.Button("Copy this report", GUILayout.Width(150))) GUIUtility.systemCopyBuffer = _hitReport;
            }
        }

        void WordRow(string label, ref string buffer)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(150));
            buffer = GUILayout.TextField(buffer);
            GUILayout.EndHorizontal();
        }

        // ------------------------------------------------------------------ Tools

        string _fpsBuf = "", _unitsBuf = "", _unitsDetect = "";

        void ToolsTab()
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Quick warp window   [" + Plugin.WarpKey.Value + "]")) Plugin.ToggleWarpWindow();
            GUILayout.EndHorizontal();

            NoclipBox();
            FrameStepBox();
        }

        /// <summary>Shows a semicolon-separated config list with a remove button per entry.</summary>
        void SpecList(ConfigEntry<string> entry, string statusText)
        {
            var items = (entry.Value ?? "").Split(';');
            foreach (var raw in items)
            {
                string spec = raw.Trim();
                if (spec.Length == 0) continue;
                GUILayout.BeginHorizontal();
                GUILayout.Label(spec, _clip, GUILayout.Width(620));
                if (GUILayout.Button("x", GUILayout.Width(24))) Plugin.Defer(() => Features.Remove(entry, spec));
                GUILayout.EndHorizontal();
            }
            if (!string.IsNullOrEmpty(statusText)) GUILayout.Label("   " + statusText);
        }

        void NoclipBox()
        {
            GUILayout.BeginVertical("box");
            bool nc = GUILayout.Toggle(NoClip.Active, "Noclip   [" + Plugin.NoclipKey.Value + "]");
            if (nc != NoClip.Active) NoClip.SetActive(nc);
            GUILayout.Label("Status: " + NoClip.Status);
            GUILayout.Label("Move with WASD / arrow keys, Shift = x" + NoClip.FastMultiplier.ToString("0") +
                            " faster (2D). The menu must be closed to move.");
            GUILayout.BeginHorizontal();
            GUILayout.Label("Speed " + NoClip.Speed.ToString("0") + " units/s", GUILayout.Width(150));
            NoClip.Speed = Mathf.Round(GUILayout.HorizontalSlider(NoClip.Speed, 1f, 40f));
            GUILayout.EndHorizontal();

            GUILayout.Label("How the player's physics behaves while noclip is on:");
            int m = GUILayout.Toolbar((int)NoClip.Mode, new[] { "Plain", "Ignore walls (doors work)", "Physics body off" });
            if (m != (int)NoClip.Mode) NoClip.SetMode((NoclipMode)m);

            switch (NoClip.Mode)
            {
                case NoclipMode.Plain:
                    GUILayout.Label("Only the position is overridden; the game's collision still runs (it may push you or trigger respawns).");
                    break;
                case NoclipMode.IgnoreSolids:
                    GUILayout.Label("The player's solid colliders ignore every solid collider in the scene (re-checked every second for new rooms). " +
                                    "Triggers such as room transitions still fire. Pairs ignored: " + SolidIgnore.Count + ".");
                    break;
                default:
                    GUILayout.Label("The player's physics body is switched off: walls and hazards cannot touch you, but room transitions don't fire. " +
                                    "Hold " + Plugin.NoclipTriggerKey.Value + " to switch physics back on while you stand in a transition.");
                    break;
            }

            GUILayout.Space(4);
            GUILayout.Label("Methods that are skipped while noclip is on (add the respawn / death method with Blk in Discover > Methods):");
            if (string.IsNullOrEmpty(Features.BlockMethodsE.Value)) GUILayout.Label("   none");
            else SpecList(Features.BlockMethodsE, Patches.BlockStatus);

            GUILayout.Label("If you are respawned while noclipping, scan Methods for 'respawn', 'die', 'death' or 'hazard' and press Blk on the right one. " +
                            "The player is found via the PlayerObject setting, the 'Player' tag or the owner of the bound health value. " +
                            "If you switch noclip off inside a wall, switch it on again and move out first.");
            GUILayout.EndVertical();
        }

        void FrameStepBox()
        {
            GUILayout.BeginVertical("box");
            bool fs = GUILayout.Toggle(FrameStep.Active, "Frame-step mode (freezes the game)   [" + Plugin.FrameStepKey.Value + "]");
            if (fs != FrameStep.Active) FrameStep.SetActive(fs);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Step 1 frame   [" + Plugin.StepKey.Value + ", hold to repeat]")) FrameStep.RequestStep();
            GUILayout.Label("Frames stepped: " + FrameStep.StepsDone);
            GUILayout.EndHorizontal();

            if (string.IsNullOrEmpty(_fpsBuf)) _fpsBuf = FrameStep.Fps.ToString("0", CultureInfo.InvariantCulture);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Frame rate of one step", GUILayout.Width(160));
            _fpsBuf = GUILayout.TextField(_fpsBuf, GUILayout.Width(50));
            if (GUILayout.Button("Apply", GUILayout.Width(60)))
            {
                float f = ParseF(_fpsBuf);
                if (f >= 1f) { FrameStep.Fps = f; if (FrameStep.Active) FrameStep.ApplyTiming(); _status = "One step = 1/" + f.ToString("0") + " s"; }
            }
            GUILayout.EndHorizontal();

            bool mp = GUILayout.Toggle(FrameStep.MatchPhysics, "Match the physics step to this frame rate (one step = exactly one physics update)");
            if (mp != FrameStep.MatchPhysics) { FrameStep.MatchPhysics = mp; if (FrameStep.Active) FrameStep.ApplyTiming(); }

            GUILayout.Space(4);
            GUILayout.Label("In-game timer (kept still while frozen, +1 frame per step; also kept in step with the game speed slider):");
            if (Features.Timer.IsBound)
            {
                double tv;
                string clock = Features.Timer.TryGetDouble(out tv) ? "   = " + Clock(tv / Features.TimerUnits) + " with " + Features.TimerUnits.ToString("0.###", CultureInfo.InvariantCulture) + " units per second" : "";
                GUILayout.Label("   " + Features.Timer.Spec + " = " + Show(Features.Timer) + clock);
                if (!Features.Timer.CanWrite)
                {
                    GUILayout.Label("   This value is calculated by the game and has no setter. The button finds the field it is calculated from, " +
                                    "and the timer is then set through that field.");
                    if (GUILayout.Button("Find what it is calculated from", GUILayout.Width(250)))
                        Plugin.Defer(() => { _srcFor = Features.Timer.Spec; _srcHits = SourceFinder.Find(Features.Timer); _status = SourceFinder.Status; });
                }
            }
            else GUILayout.Label("   not bound (" + Features.Timer.Error + "). Freeze the game, read the timer on screen, type its value into Hunt > Exact value, " +
                                 "press Equals and click Tm on the matching row.");
            SourceResults();

            if (string.IsNullOrEmpty(_unitsBuf)) _unitsBuf = Features.TimerUnits.ToString("0.###", CultureInfo.InvariantCulture);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Timer units per second", GUILayout.Width(160));
            _unitsBuf = GUILayout.TextField(_unitsBuf, GUILayout.Width(80));
            if (GUILayout.Button("Apply", GUILayout.Width(60)))
            {
                float u = ParseF(_unitsBuf);
                if (u > 0f) { Features.SetTimerUnits(u); _status = "Timer: " + u + " units = 1 second"; }
            }
            GUILayout.Label("(1 = seconds, 1000 = milliseconds, 60 = frames)");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Timer on screen", GUILayout.Width(160));
            _unitsDetect = GUILayout.TextField(_unitsDetect, GUILayout.Width(100));
            if (GUILayout.Button("Detect units", GUILayout.Width(110)))
            {
                double secs, raw; int dec;
                if (Tracker.TryParseTime(_unitsDetect, out secs, out dec) && Features.Timer.TryGetDouble(out raw))
                {
                    double u = Tracker.GuessUnits(raw, secs);
                    Plugin.Defer(() =>
                    {
                        Features.SetTimerUnits((float)u);
                        _unitsBuf = "";
                        _status = "Timer units = " + u.ToString("0.###", CultureInfo.InvariantCulture) + " per second (field " + raw + " = " + secs + " s)";
                    });
                }
                else _status = "Bind the timer first, then type the time as shown, e.g. 18:33.25 (freeze the game first)";
            }
            GUILayout.Label("(freeze the game, type what the timer shows)");
            GUILayout.EndHorizontal();

            FrameStep.TimerOnlyIfMoved = GUILayout.Toggle(FrameStep.TimerOnlyIfMoved,
                "Only advance the timer when the game moved it itself (keeps loading screens out)");
            if (GUILayout.Button("Re-read the timer now", GUILayout.Width(180))) FrameStep.ResyncTimer();

            GUILayout.Space(4);
            GUILayout.Label("Alternative for timers that run on their own clock: methods that only run on the stepped frame " +
                            "(Frz in Hunt adds the class's Update / LateUpdate, Frz in Discover > Methods adds one method):");
            if (string.IsNullOrEmpty(Features.FreezeMethodsE.Value)) GUILayout.Label("   none");
            else SpecList(Features.FreezeMethodsE, Patches.FreezeStatus);

            GUILayout.Label("Each step lets one frame run with a fixed time step, then freezes again. " +
                            "You can click Step with the menu open and watch the game behind it. " +
                            "Keys are read by the game in real frames: a button you press while frozen is handled at once, " +
                            "its effect appears on the next step; a held key is seen on every step. " +
                            "This does not record or replay inputs.");
            GUILayout.EndVertical();
        }

        // ------------------------------------------------------------------ Unlocks

        void UnlockMany(List<CollectItem> items)
        {
            int ok = 0;
            string firstError = null;
            foreach (var it in items)
            {
                string r = Collectables.Collect(it);
                if (r.StartsWith("Collected")) ok++; else if (firstError == null) firstError = r;
            }
            _status = "Unlocked " + ok + " of " + items.Count + (firstError != null ? "  (" + firstError + ")" : "");
        }

        void UnlocksTab()
        {
            GUILayout.Label("Skills and inspirations are collectables. Unlock calls the game's own " + Features.CollectMethodE.Value +
                            "(player, item) for the item you pick. Load a save, then press Refresh.");

            if (string.IsNullOrEmpty(_ulFilterBuf)) _ulFilterBuf = Features.CollectTypeE.Value;
            GUILayout.BeginHorizontal();
            GUILayout.Label("Type filter", GUILayout.Width(80));
            _ulFilterBuf = GUILayout.TextField(_ulFilterBuf);
            if (GUILayout.Button("Refresh", GUILayout.Width(80)))
            {
                string f = _ulFilterBuf;
                Plugin.Defer(() => { Features.CollectTypeE.Value = f; Collectables.Refresh(); _ulType = 0; _status = Collectables.Status; });
            }
            GUILayout.EndHorizontal();
            GUILayout.Label(Collectables.Status);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Check (no changes)", GUILayout.Width(170))) Plugin.Defer(() => { Collectables.Diagnose(); });
            GUILayout.Label("finds the inventory and the player the way Unlock would, and shows what it found");
            GUILayout.EndHorizontal();
            if (!string.IsNullOrEmpty(Collectables.CheckText))
            {
                GUILayout.Label(Collectables.CheckText);
                if (GUILayout.Button("Copy this", GUILayout.Width(100))) GUIUtility.systemCopyBuffer = Collectables.CheckText;
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Find registry", GUILayout.Width(120))) Plugin.Defer(() => { Collectables.FindRegistry(); _status = Collectables.Status; });
            GUILayout.Label("Using: " + Features.CollectMethodE.Value, _clip);
            GUILayout.EndHorizontal();
            foreach (var rc in Collectables.Candidates.Take(20))
            {
                var type = rc.Type;
                GUILayout.BeginHorizontal();
                GUILayout.Label(type.FullName + (rc.HasInventory ? "   [has Inventory]" : "") + (rc.HasCollectables ? "   [has Collectables]" : ""), _clip, GUILayout.Width(560));
                if (GUILayout.Button("Use", GUILayout.Width(60))) Plugin.Defer(() => { Collectables.UseRegistry(type); _ulFilterBuf = ""; _status = Collectables.Status; });
                GUILayout.EndHorizontal();
            }

            if (Collectables.Items.Count == 0) return;

            var labels = new List<string> { "All types (" + Collectables.Items.Count + ")" };
            foreach (var t in Collectables.TypeNames)
            {
                string tn = t;
                labels.Add(tn + " (" + Collectables.Items.Count(i => i.TypeName == tn) + ")");
            }
            if (_ulType >= labels.Count) _ulType = 0;
            _ulType = GUILayout.SelectionGrid(_ulType, labels.ToArray(), 1);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Search", GUILayout.Width(60));
            _ulSearch = GUILayout.TextField(_ulSearch);
            if (GUILayout.Button("Unlock all shown", GUILayout.Width(140)))
            {
                var list = _ulView.ToList();
                Plugin.Defer(() => UnlockMany(list));
            }
            GUILayout.EndHorizontal();

            // rebuilt on Layout only, so the list stays identical for all events of one frame
            string typeFilter = _ulType == 0 ? null : Collectables.TypeNames[_ulType - 1];
            if (Event.current.type == EventType.Layout)
            {
                string q = (_ulSearch ?? "").Trim();
                _ulView = Collectables.Items
                    .Where(i => (typeFilter == null || i.TypeName == typeFilter) &&
                                (q.Length == 0 || i.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 (i.Member != null && i.Member.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)))
                    .Take(300).ToList();
            }

            foreach (var it in _ulView)
            {
                var item = it;
                GUILayout.BeginHorizontal();
                GUILayout.Label(it.Name + "   [" + Collectables.PathOf(it) + "]" + (typeFilter == null ? "   <" + it.TypeName + ">" : ""),
                                _clip, GUILayout.Width(610));
                if (GUILayout.Button("Unlock", GUILayout.Width(70))) Plugin.Defer(() => { _status = Collectables.Collect(item); });
                GUILayout.EndHorizontal();
            }
        }

        // ------------------------------------------------------------------ Trace

        void TraceTab()
        {
            GUILayout.Label(
                "Finds the game's room-change method, which the older quick-warp fallback needs to play the screen transition.\n" +
                "1) Press Start.  2) Close the menu and walk through a door (a normal screen transition).  3) Reopen and press Stop.\n" +
                "The methods that ran are listed in call order; the room change is usually one of the first with a room as argument. " +
                "Rm makes it the room-change method (Blk / Frz add it to the noclip-block / frame-step lists).");

            GUILayout.BeginHorizontal();
            GUILayout.Label("Classes containing", GUILayout.Width(120));
            _trKw = GUILayout.TextField(_trKw);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Start")) { string kw = _trKw; Plugin.Defer(() => { Trace.Start(kw); _status = Trace.Status; }); }
            if (GUILayout.Button("Stop")) Plugin.Defer(() => { Trace.Stop(); _status = Trace.Status; });
            _trShowNoisy = GUILayout.Toggle(_trShowNoisy, "Also show methods called very often");
            GUILayout.EndHorizontal();

            GUILayout.Label(Trace.Status);
            GUILayout.Label("Room-change method: " + (string.IsNullOrWhiteSpace(Features.RoomMethodE.Value) ? "not set" : Features.RoomMethodE.Value) +
                            "      calls seen: " + Rooms.Calls);

            if (!string.IsNullOrWhiteSpace(Features.RoomMethodE.Value))
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Clear the room-change method", GUILayout.Width(250))) Plugin.Defer(() => { Features.Assign(Features.RoomMethodE, "", false); _status = "Room-change method cleared"; });
                GUILayout.Label("(not needed when the game's own teleport is used; a wrong one can break the older fallback)");
                GUILayout.EndHorizontal();
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Replay the last call now", GUILayout.Width(200)))
                Plugin.Defer(() => { _status = Rooms.Replay(Rooms.LastArgs, Rooms.LastInstance, null); });
            GUILayout.Label("(stand in a room and press it: if the screen transition plays again, Rm is the right method)");
            GUILayout.EndHorizontal();

            if (Event.current.type == EventType.Layout) _trView = Trace.Snapshot(_trShowNoisy);

            int shown = 0;
            foreach (var e in _trView)
            {
                if (++shown > 150) break;
                string spec = e.Spec;
                GUILayout.BeginHorizontal();
                GUILayout.Label("t=" + e.First.ToString("0.00", CultureInfo.InvariantCulture) + "s  x" + e.Count + "   " + spec + "(" + e.Args + ")",
                                _clip, GUILayout.Width(450));
                if (Btn("Rm")) Bind(Features.RoomMethodE, spec, false, "");
                if (Btn("Blk")) Bind(Features.BlockMethodsE, spec, true, "");
                if (Btn("Frz")) Bind(Features.FreezeMethodsE, spec, true, "");
                if (Btn("Copy")) { GUIUtility.systemCopyBuffer = spec; _status = "Copied " + spec; }
                GUILayout.EndHorizontal();
            }
        }

        // ------------------------------------------------------------------ Hunt

        void Hunt(HuntOp op, float x)
        {
            float tol = ParseF(_huntTol);
            if (tol <= 0f) tol = 0.02f;
            Plugin.Defer(() =>
            {
                Tracker.Filter(op, x, tol);
                _status = Tracker.Cands.Count + " candidate(s) left";
            });
        }

        void HuntTab()
        {
            GUILayout.Label(
                "Finds game values by watching what changes (like Cheat Engine).\n" +
                "Health / paint: Snapshot at full health, close the menu, wait, reopen, Unchanged once or twice, get hurt, Decreased. Then bind with HP / Max / Pt / MaxPt.\n" +
                "In-game timer: freeze the game (F8), type the timer as shown on screen into 'Timer on screen' and press Time; the matching row gets 'Tm' (units are detected).\n" +
                "Current room: tick the references box, Snapshot, type the room you are in (e.g. A01) into 'Text contains', press Text, walk into another room and search again; then 'Room'.");

            GUILayout.BeginHorizontal();
            GUILayout.Label("Only classes containing", GUILayout.Width(150));
            _huntClass = GUILayout.TextField(_huntClass);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            _huntNested = GUILayout.Toggle(_huntNested, "Look inside nested objects");
            _huntStatics = GUILayout.Toggle(_huntStatics, "Include static fields");
            GUILayout.EndHorizontal();
            _huntFlags = GUILayout.Toggle(_huntFlags, "Also track true/false flags, lists, enums, text and references (needed for the current room)");

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("1. Snapshot"))
            {
                string cls = _huntClass; bool nest = _huntNested, st = _huntStatics, fl = _huntFlags;
                Plugin.Defer(() => { Tracker.Snapshot(cls, nest ? 2 : 0, st, fl); _status = Tracker.Info; });
            }
            if (GUILayout.Button("Unchanged")) Hunt(HuntOp.Unchanged, 0f);
            if (GUILayout.Button("Changed")) Hunt(HuntOp.Changed, 0f);
            if (GUILayout.Button("Decreased")) Hunt(HuntOp.Decreased, 0f);
            if (GUILayout.Button("Increased")) Hunt(HuntOp.Increased, 0f);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Exact value", GUILayout.Width(80));
            _huntValue = GUILayout.TextField(_huntValue, GUILayout.Width(80));
            GUILayout.Label("+/-", GUILayout.Width(24));
            _huntTol = GUILayout.TextField(_huntTol, GUILayout.Width(50));
            if (GUILayout.Button("Equals", GUILayout.Width(70))) Hunt(HuntOp.Value, ParseF(_huntValue));
            if (GUILayout.Button("Start over", GUILayout.Width(90)))
                Plugin.Defer(() => { Tracker.Cands = new List<Cand>(); Tracker.Info = "Cleared."; _status = "Cleared"; });
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Text contains", GUILayout.Width(90));
            _huntText = GUILayout.TextField(_huntText);
            if (GUILayout.Button("Text", GUILayout.Width(60)))
            {
                string tx = _huntText;
                Plugin.Defer(() => { Tracker.FilterText(tx); _status = Tracker.Info; });
            }
            GUILayout.Label("Timer on screen", GUILayout.Width(110));
            _huntTime = GUILayout.TextField(_huntTime, GUILayout.Width(90));
            if (GUILayout.Button("Time", GUILayout.Width(60)))
            {
                double secs; int dec;
                if (Tracker.TryParseTime(_huntTime, out secs, out dec))
                    Plugin.Defer(() => { Tracker.FilterTime(secs, dec); _status = Tracker.Info; });
                else _status = "Type the timer as shown, e.g. 12:34.56 or 754.5";
            }
            GUILayout.EndHorizontal();

            GUILayout.Label(Tracker.Info + "   Candidates: " + Tracker.Cands.Count +
                            (Tracker.Cands.Count > 100 ? " (showing the first 100 - keep filtering)" : ""));

            int shown = 0;
            foreach (var c in Tracker.Cands)
            {
                if (++shown > 100) break;

                string text;
                if (c.Kind == CandKind.Ref)
                {
                    object ro;
                    text = c.Display + " = " + (Tracker.ReadObj(c, out ro) ? Cand.Describe(ro) : "n/a");
                }
                else
                {
                    float v;
                    string cur = Tracker.Read(c, out v) ? c.Format(v) : "n/a";
                    text = c.Display + " = " + cur + "   (start " + c.Format(c.Start) + ")";
                }

                GUILayout.BeginHorizontal();
                GUILayout.Label(text, _clip, GUILayout.Width(300));
                string spec = c.Spec, root = c.RootSpec;
                if (c.Kind == CandKind.Number)
                {
                    if (Btn("HP")) Bind(Features.HealthE, spec, false, "");
                    if (Btn("Max")) Bind(Features.MaxHealthE, spec, false, "");
                    if (Btn("Pt")) Bind(Features.PaintE, spec, false, "");
                    if (Btn("MaxPt")) Bind(Features.MaxPaintE, spec, false, "");
                    if (Btn("Tm"))
                    {
                        float units = c.TimeScale;      // set by the Time search; 0 = unknown
                        Plugin.Defer(() =>
                        {
                            Features.Assign(Features.TimerE, spec, false);
                            if (units > 0f) Features.SetTimerUnits(units);
                            _status = "Timer bound: " + spec + (units > 0f ? "  (" + units.ToString("0.###", CultureInfo.InvariantCulture) + " units per second)" : "  (check the units on the Tools tab)");
                        });
                    }
                    if (Btn("Frz")) { var rt = c.RootType; Plugin.Defer(() => { _status = Features.AddFreezeClasses(new[] { rt }); }); }
                }
                else if (c.Kind == CandKind.Ref)
                {
                    if (Btn("Room")) Bind(Features.RoomE, spec, false, "");
                }
                if (Btn("Inspect")) Plugin.Defer(() => { _typeName = root; _tab = 6; LoadType(root); });
                if (Btn("Copy")) { GUIUtility.systemCopyBuffer = spec; _status = "Copied " + spec; }
                GUILayout.EndHorizontal();
            }
        }

        // ------------------------------------------------------------------ Discover

        void DiscoverTab()
        {
            GUILayout.Label("Searches the game's own code for names containing any keyword. Buttons bind a result:  " +
                            "HP/Max = health, Pt/MaxPt = paint, Tm = in-game timer, Room = current room, " +
                            "Rm = room-change method, Blk = skip while noclip is on, Frz = only run on stepped frames. Method scans also match the class name. " +
                            "The full result list is also written to BepInEx/LogOutput.log.");
            _kw = GUILayout.TextField(_kw);

            GUILayout.BeginHorizontal();
            _kind = GUILayout.Toolbar(_kind, new[] { "Fields", "Methods", "Types" });
            if (GUILayout.Button("Scan", GUILayout.Width(80)))
            {
                string kw = _kw; int k = _kind;
                Plugin.Defer(() =>
                {
                    _hits = Discovery.Scan(kw, (HitKind)k);
                    if (_hits.Count == 0)
                    {
                        var names = string.Join(", ", Reflect.GameAssemblyNames.Take(6).ToArray());
                        _status = "0 results. Searched " + Reflect.GameTypes.Count + " types in " +
                                  Reflect.GameAssemblyNames.Count + " assemblies (" + names + ")";
                    }
                    else
                        _status = _hits.Count + " result(s)" + (_hits.Count > 150 ? " (showing 150, narrow the keywords)" : "");
                });
            }
            GUILayout.EndHorizontal();

            int shown = 0;
            foreach (var h in _hits)
            {
                if (++shown > 150) break;
                var spec = h.Spec;
                GUILayout.BeginHorizontal();
                GUILayout.Label(h.Spec + "   " + h.Detail, _clip, GUILayout.Width(280));

                switch (h.Kind)
                {
                    case HitKind.Field:
                        if (Btn("HP")) Bind(Features.HealthE, spec, false, "");
                        if (Btn("Max")) Bind(Features.MaxHealthE, spec, false, "");
                        if (Btn("Pt")) Bind(Features.PaintE, spec, false, "");
                        if (Btn("MaxPt")) Bind(Features.MaxPaintE, spec, false, "");
                        if (Btn("Tm")) Bind(Features.TimerE, spec, false, "");
                        if (Btn("Room")) Bind(Features.RoomE, spec, false, "");
                        break;
                    case HitKind.Method:
                        if (Btn("Rm")) Bind(Features.RoomMethodE, spec, false, "");
                        if (Btn("Blk")) Bind(Features.BlockMethodsE, spec, true, "");
                        if (Btn("Frz")) Bind(Features.FreezeMethodsE, spec, true, "");
                        break;
                    case HitKind.Type:
                        if (Btn("Inspect")) Plugin.Defer(() => { _typeName = spec; _tab = 6; LoadType(spec); });
                        break;
                }
                if (Btn("Copy")) { GUIUtility.systemCopyBuffer = spec; _status = "Copied " + spec; }
                GUILayout.EndHorizontal();
            }
        }

        static bool Btn(string text) { return GUILayout.Button(text, GUILayout.Width(text.Length > 4 ? 56 : 38)); }

        void Bind(ConfigEntry<string> entry, string spec, bool append, string suffix)
        {
            Plugin.Defer(() =>
            {
                Features.Assign(entry, spec + suffix, append);
                _status = (append ? "Added " : "Bound ") + entry.Definition.Key + " -> " + spec + suffix;
            });
        }

        // ------------------------------------------------------------------ Inspector

        void InspectorTab()
        {
            GUILayout.Label("Live view of one class: shows its fields/properties and lets you edit them. " +
                            "Open a class from Hunt / Discover, or type its name (Type or Type[ObjectName]) here.");
            GUILayout.BeginHorizontal();
            GUILayout.Label("Type", GUILayout.Width(40));
            _typeName = GUILayout.TextField(_typeName);
            if (GUILayout.Button("Load", GUILayout.Width(60))) { var n = _typeName; Plugin.Defer(() => LoadType(n)); }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Filter", GUILayout.Width(40));
            _filter = GUILayout.TextField(_filter);
            GUILayout.EndHorizontal();

            // Recompute the visible list only on Layout so it stays identical across the events of one frame.
            if (Event.current.type == EventType.Layout)
            {
                var f = _filter ?? "";
                _view = _rows.Where(r => f.Length == 0 || r.Name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).Take(150).ToList();
            }

            if (_inspectType != null)
            {
                if (_inspectPath.Count > 0)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Inside: " + _inspectType.Name + "." + string.Join(".", _inspectPath.ToArray()), _clip, GUILayout.Width(480));
                    if (GUILayout.Button("Up", GUILayout.Width(60))) Plugin.Defer(() => { _inspectPath.RemoveAt(_inspectPath.Count - 1); RebuildRows(); });
                    if (GUILayout.Button("Root", GUILayout.Width(60))) Plugin.Defer(() => { _inspectPath.Clear(); RebuildRows(); });
                    GUILayout.EndHorizontal();
                }

                var inst = Reflect.Instance(_inspectType, _inspectName);
                GUILayout.Label(inst != null ? "Live instance: " + inst : "No live instance found - only static members can be read.");

                if (typeof(UnityEngine.Object).IsAssignableFrom(_inspectType))
                {
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("Use as player object", GUILayout.Width(170)))
                    {
                        string rs = _inspectType.FullName + (_inspectName != null ? "[" + _inspectName + "]" : "");
                        Plugin.Defer(() => { Features.Assign(Features.PlayerObjectE, rs, false); _status = "Player object = " + rs; });
                    }
                    if (GUILayout.Button("List instances", GUILayout.Width(130))) Plugin.Defer(RefreshInstances);
                    if (GUILayout.Button("Frz class", GUILayout.Width(100)))
                    {
                        var ty = _inspectType;
                        Plugin.Defer(() => { _status = Features.AddFreezeClasses(new[] { ty }); });
                    }
                    GUILayout.EndHorizontal();

                    foreach (var n in _instanceNames)
                    {
                        string nm = n, tn = _inspectType.FullName;
                        if (GUILayout.Button("select object: " + nm)) Plugin.Defer(() => { _typeName = tn + "[" + nm + "]"; LoadType(_typeName); });
                    }
                }
            }

            SourceResults();

            foreach (var b in _view) InspectorRow(b);
        }

        /// <summary>The fields a calculated value was found to depend on, each usable as the timer.</summary>
        void SourceResults()
        {
            if (_srcFor.Length == 0) return;

            GUILayout.BeginVertical("box");
            GUILayout.Label("Fields that " + _srcFor + " is calculated from:   " + SourceFinder.Status);
            int shown = 0;
            foreach (var h in _srcHits)
            {
                if (++shown > 20) break;
                var hit = h;
                GUILayout.BeginHorizontal();
                GUILayout.Label(h.Path + " : " + h.TypeName + " = " + h.Current + "    (x " + h.Scale.ToString("0.#####", CultureInfo.InvariantCulture) + ")",
                                _clip, GUILayout.Width(500));
                if (GUILayout.Button("Use as timer", GUILayout.Width(100)))
                    Plugin.Defer(() => { Features.Assign(Features.TimerE, hit.VirtualSpec, false); _status = "Timer set through " + hit.Path + " - check the units on the Tools tab"; });
                if (Btn("Copy")) { GUIUtility.systemCopyBuffer = hit.VirtualSpec; _status = "Copied " + hit.VirtualSpec; }
                GUILayout.EndHorizontal();
            }
            GUILayout.EndVertical();
        }

        static bool IsSimple(Type t) { return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal); }
        static bool IsEditable(Type t) { return IsSimple(t) || t == typeof(TimeSpan); }

        static string Short(object v)
        {
            string s = Reflect.SafeText(v);
            return s.Length > 70 ? s.Substring(0, 70) + "..." : s;
        }

        void InspectorRow(Binding b)
        {
            GUILayout.BeginHorizontal();
            var vt = b.ValueType;
            GUILayout.Label(b.Name + " : " + vt.Name + (b.CanWrite ? "" : "  (read-only)"), _clip, GUILayout.Width(260));

            object v;
            if (!b.TryGet(out v)) GUILayout.Label("n/a");
            else if (v is bool)
            {
                bool cur = (bool)v;
                bool nv = GUILayout.Toggle(cur, cur ? "true" : "false");
                if (nv != cur && b.CanWrite) b.TrySet(nv);
            }
            else if (v is ICollection) GUILayout.Label("Count = " + ((ICollection)v).Count);
            else if (v == null) GUILayout.Label("null");
            else if (IsEditable(vt) && b.CanWrite)
            {
                string key = b.Spec, shown;
                if (!_buf.TryGetValue(key, out shown)) shown = v.ToString() ?? "";
                string nt = GUILayout.TextField(shown, GUILayout.Width(150));
                if (nt != shown) _buf[key] = nt;
                if (GUILayout.Button("Set", GUILayout.Width(40)))
                {
                    bool ok = b.TrySet(nt);
                    if (ok) _buf.Remove(key);
                    _status = b.Name + (ok ? " = " + nt : " could not be set");
                }
                float nf;
                if (Reflect.TryFloat(v, out nf))
                {
                    string sp = b.Spec;
                    if (Btn("Tm")) Bind(Features.TimerE, sp, false, "");     // then set / detect the units on the Tools tab
                }
            }
            else if (IsEditable(vt))
            {
                // read-only number: it can still be bound as the timer (frame-step mode then only reads it)
                GUILayout.Label(Reflect.SafeText(v), _clip, GUILayout.Width(150));
                float nf;
                if (Reflect.TryFloat(v, out nf))
                {
                    string sp = b.Spec;
                    if (Btn("Tm")) Bind(Features.TimerE, sp, false, "");
                    if (Btn("Src")) Plugin.Defer(() => { _srcFor = sp; _srcHits = SourceFinder.Find(new Binding(sp)); _status = SourceFinder.Status; });
                }
            }
            else
            {
                // a struct / object: open it to see what it is made of (a TimeSpan has _ticks, a Stopwatch has its counters ...)
                GUILayout.Label(Short(v), _clip, GUILayout.Width(190));
                if (GUILayout.Button("Open", GUILayout.Width(55))) { string nm = b.Name; Plugin.Defer(() => { _inspectPath.Add(nm); RebuildRows(); }); }
            }

            if (GUILayout.Button("Copy", GUILayout.Width(50))) { GUIUtility.systemCopyBuffer = b.Spec; _status = "Copied " + b.Spec; }
            GUILayout.EndHorizontal();
        }

        void RefreshInstances()
        {
            _instanceNames.Clear();
            if (_inspectType == null || !typeof(UnityEngine.Object).IsAssignableFrom(_inspectType)) return;
            var all = UnityEngine.Object.FindObjectsByType(_inspectType, FindObjectsSortMode.None);
            var seen = new HashSet<string>();
            foreach (var o in all)
                if (o != null && seen.Add(o.name) && _instanceNames.Count < 15) _instanceNames.Add(o.name);
            _status = all.Length + " instance(s) of " + _inspectType.Name + (all.Length > 15 ? " (showing 15 names)" : "");
        }

        void LoadType(string name)
        {
            _instanceNames.Clear();
            _inspectPath.Clear();

            // "Type[ObjectName]" selects one specific Unity object.
            string objName = null;
            int lb = name.IndexOf('['), rb = name.IndexOf(']');
            if (lb > 0 && rb > lb)
            {
                objName = name.Substring(lb + 1, rb - lb - 1);
                name = name.Substring(0, lb);
            }
            _inspectName = objName;
            _inspectType = Reflect.FindType(name);
            if (_inspectType == null) { _rows.Clear(); _status = "Type not found: " + name; return; }

            _inspectRootSpec = _inspectType.FullName + (objName != null ? "[" + objName + "]" : "");
            RebuildRows();
        }

        /// <summary>Lists every field and property (any type) of the class, or of the member opened below it.</summary>
        void RebuildRows()
        {
            _rows.Clear();
            _buf.Clear();

            var cur = _inspectType;
            bool broken = false;
            for (int i = 0; i < _inspectPath.Count; i++)
            {
                var f = Reflect.FindField(cur, _inspectPath[i]);
                var p = f == null ? Reflect.FindProperty(cur, _inspectPath[i]) : null;
                var next = f != null ? f.FieldType : p != null ? p.PropertyType : null;
                if (next == null) { broken = true; break; }
                cur = next;
            }
            if (broken) { _inspectPath.Clear(); cur = _inspectType; }

            string prefix = _inspectRootSpec + (_inspectPath.Count > 0 ? "." + string.Join(".", _inspectPath.ToArray()) : "");
            var seen = new HashSet<string>();
            for (var c = cur; c != null && c != typeof(object) && c != typeof(ValueType); c = c.BaseType)
            {
                if (c != cur && (c.Namespace ?? "").StartsWith("UnityEngine")) break;

                FieldInfo[] fs;
                try { fs = c.GetFields(Reflect.Declared); } catch { continue; }
                foreach (var f in fs)
                    if (!f.Name.Contains("k__BackingField") && seen.Add(f.Name))
                        _rows.Add(new Binding(prefix + "." + f.Name));

                PropertyInfo[] ps;
                try { ps = c.GetProperties(Reflect.Declared); } catch { continue; }
                foreach (var p in ps)
                    if (p.GetIndexParameters().Length == 0 && p.GetGetMethod(true) != null && seen.Add(p.Name))
                        _rows.Add(new Binding(prefix + "." + p.Name));
            }
            _status = _inspectType.Name + (_inspectPath.Count > 0 ? "." + string.Join(".", _inspectPath.ToArray()) : "") + ": " + _rows.Count + " member(s)";
        }

    }
}
