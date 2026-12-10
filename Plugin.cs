using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace ConstanceDebug
{
    [BepInPlugin(PluginGuid, "Constance Debug Menu", "0.1.1")]
    public class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "community.constance.debugmenu";

        internal static ManualLogSource Log;
        internal static ConfigEntry<KeyCode> ToggleKey;
        internal static ConfigEntry<float> UIScale;
        internal static ConfigEntry<KeyCode> NoclipKey, FrameStepKey, StepKey, NoclipTriggerKey;
        internal static ConfigEntry<KeyCode> WarpKey, HitboxKey, ZoomInKey, ZoomOutKey, ZoomResetKey;

        /// <summary>True while any of the debug windows is open.</summary>
        internal static bool MenuOpen;
        internal static bool WarpWindowOpen;
        internal static Plugin Self;

        internal static void ToggleWarpWindow() { WarpWindowOpen = !WarpWindowOpen; }

        // Work that changes the GUI layout is queued here and run in Update(),
        // never in the middle of an OnGUI pass (avoids IMGUI layout errors).
        static readonly Queue<Action> Deferred = new Queue<Action>();
        internal static void Defer(Action a) { Deferred.Enqueue(a); }

        static float _prevScale = 1f;
        bool _open, _wasPaused, _prevVisible, _guiLogged, _speedApplied;
        int _lastToggleFrame = -1;
        CursorLockMode _prevLock;
        DebugWindow _window;
        WarpWindow _warpWindow;

        void Awake()
        {
            Log = Logger;
            Self = this;
            gameObject.hideFlags = HideFlags.HideAndDontSave; // survive scene loads

            ToggleKey = Config.Bind("General", "ToggleKey", KeyCode.F6, "Key that shows / hides the debug menu.");
            UIScale = Config.Bind("General", "UIScale", 1f, "Scale factor of the menu (try 1.5 on high-res screens).");

            NoclipKey = Config.Bind("Hotkeys", "NoclipKey", KeyCode.F7, "Toggles noclip.");
            FrameStepKey = Config.Bind("Hotkeys", "FrameStepKey", KeyCode.F8, "Toggles frame-step mode (freezes the game).");
            StepKey = Config.Bind("Hotkeys", "StepKey", KeyCode.F9, "Advances one frame in frame-step mode (hold to repeat).");

            NoclipTriggerKey = Config.Bind("Hotkeys", "NoclipTriggerKey", KeyCode.LeftControl,
                "Noclip mode 'physics body off': hold this key to switch physics back on so room transitions fire.");

            WarpKey = Config.Bind("Hotkeys", "WarpKey", KeyCode.F3, "Opens / closes the quick-warp window.");
            HitboxKey = Config.Bind("Hotkeys", "HitboxKey", KeyCode.F10, "Shows / hides the colour-coded hitboxes.");
            ZoomInKey = Config.Bind("Hotkeys", "ZoomInKey", KeyCode.J, "Zooms the game camera in (hold).");
            ZoomOutKey = Config.Bind("Hotkeys", "ZoomOutKey", KeyCode.K, "Zooms the game camera out (hold).");
            ZoomResetKey = Config.Bind("Hotkeys", "ZoomResetKey", KeyCode.L, "Resets the zoom.");

            Features.Init(Config);
            Warps.Load();
            Hitboxes.Init(Config);
            ZoomView.Hook();
            _window = new DebugWindow();
            _warpWindow = new WarpWindow();

            // Resolve bindings + apply patches on the first frame, when the game's assemblies are surely loaded.
            Defer(Features.Rebuild);
            Log.LogInfo("Constance Debug Menu loaded. Press " + ToggleKey.Value + " in game.");
        }

        void Update()
        {
            while (Deferred.Count > 0)
            {
                try { Deferred.Dequeue()(); }
                catch (Exception e) { Log.LogError(e); }
            }

            // Polling fallbacks: works with the legacy Input Manager and with the new Input System.
            if (PollLegacy() || PollInputSystem()) ToggleMenu("Update");

            RefreshOpen();
            GameTeleport.Tick();
            Features.Tick();

            if (MenuOpen)
            {
                // Games often hide / lock the cursor every frame, so re-assert it while a window is open.
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }

            // Pause while a window is open - except while the game plays a transition (a teleport):
            // it must not be paused or frozen then, or it never finishes.
            bool transitioning = GameTeleport.Busy;
            if (GameTeleport.Busy && FrameStep.Active) FrameStep.RequestStep();

            bool pauseNow = MenuOpen && Features.PauseWhileOpen && !FrameStep.Active;
            if (pauseNow)
            {
                if (transitioning) { if (Time.timeScale <= 0f) Time.timeScale = _prevScale > 0f ? _prevScale : 1f; }
                else Time.timeScale = 0f;
            }

            // Game speed: the slider sets a wanted speed that is applied while the game is actually running
            // (not while the game, a window or frame-step mode has it paused).
            bool paused = FrameStep.Active || (pauseNow && !transitioning);
            if (!paused && Time.timeScale > 0f)
            {
                if (Math.Abs(Features.GameSpeed - 1f) > 1e-3f) { Time.timeScale = Features.GameSpeed; _speedApplied = true; }
                else if (_speedApplied) { Time.timeScale = 1f; _speedApplied = false; }
            }

            // Tools. Frame-step runs last so it has the final say over Time.timeScale.
            if (Keys.Down(NoclipKey.Value)) NoClip.Toggle();
            if (Keys.Down(FrameStepKey.Value)) FrameStep.Toggle();
            if (Keys.Down(WarpKey.Value)) ToggleWarpWindow();
            if (Keys.Down(HitboxKey.Value)) Hitboxes.Toggle();
            Hitboxes.Tick();
            ZoomView.Tick();
            FrameStep.PollStepKey(StepKey.Value);
            FrameStep.Tick();
        }

        // Runs after all Update() calls of the frame, so noclip has the last word on the position.
        void LateUpdate()
        {
            Rooms.LateTick();
            NoClip.LateTick();
            FrameStep.LateTick();
            SpeedTimer.LateTick();
        }

        void OnGUI()
        {
            if (!_guiLogged) { _guiLogged = true; Log.LogInfo("OnGUI is running (IMGUI works in this game)."); }

            var e = Event.current;
            Keys.OnGUIEvent(e);
            if (e.type == EventType.KeyDown && e.keyCode == ToggleKey.Value)
            {
                ToggleMenu("OnGUI");
                e.Use();
            }
            Hitboxes.Draw();                      // first: the windows are drawn on top of the hitboxes
            if (_open) _window.Draw();
            if (WarpWindowOpen) _warpWindow.Draw();
        }

        void OnDestroy()
        {
            _open = false;
            WarpWindowOpen = false;
            Hitboxes.Shutdown();
            ZoomView.Unhook();
            RefreshOpen();
        }

        // ---------------------------------------------------------------- toggling

        void ToggleMenu(string source)
        {
            if (Time.frameCount == _lastToggleFrame) return; // OnGUI + Update fired for the same key press
            _lastToggleFrame = Time.frameCount;
            SetOpen(!_open);
            Log.LogInfo("Menu " + (_open ? "opened" : "closed") + " (key detected via " + source + ")");
        }

        void SetOpen(bool open)
        {
            _open = open;
            RefreshOpen();
        }

        /// <summary>Cursor and pause handling when the first window opens / the last one closes.</summary>
        void RefreshOpen()
        {
            bool any = _open || WarpWindowOpen;
            if (any == MenuOpen) return;

            if (any)
            {
                _wasPaused = Time.timeScale == 0f;
                if (!_wasPaused) _prevScale = Time.timeScale;
                _prevVisible = Cursor.visible;
                _prevLock = Cursor.lockState;
            }
            else
            {
                if (Features.PauseWhileOpen && !_wasPaused && !FrameStep.Active) Time.timeScale = _prevScale;
                Cursor.visible = _prevVisible;
                Cursor.lockState = _prevLock;
            }
            MenuOpen = any;
        }

        internal static void OnPauseToggled(bool on)
        {
            if (on) { if (Time.timeScale > 0f) _prevScale = Time.timeScale; Time.timeScale = 0f; }
            else Time.timeScale = _prevScale > 0f ? _prevScale : 1f;
        }

        // ---------------------------------------------------------------- input polling (via reflection)

        static MethodInfo _legacyGetKeyDown;
        static bool _legacyFailed;

        static bool PollLegacy()
        {
            if (_legacyFailed) return false;
            try
            {
                if (_legacyGetKeyDown == null)
                {
                    var t = Type.GetType("UnityEngine.Input, UnityEngine.InputLegacyModule")
                            ?? Type.GetType("UnityEngine.Input, UnityEngine");
                    if (t != null) _legacyGetKeyDown = t.GetMethod("GetKeyDown", new[] { typeof(KeyCode) });
                    if (_legacyGetKeyDown == null) { _legacyFailed = true; return false; }
                }
                return (bool)_legacyGetKeyDown.Invoke(null, new object[] { ToggleKey.Value });
            }
            catch
            {
                // Throws when the game only enables the new Input System; stop trying.
                _legacyFailed = true;
                return false;
            }
        }

        static PropertyInfo _kbCurrent, _kbKeyProp, _pressedProp;
        static bool _inputSystemFailed;

        static bool PollInputSystem()
        {
            if (_inputSystemFailed) return false;
            try
            {
                if (_kbCurrent == null)
                {
                    var kbType = Type.GetType("UnityEngine.InputSystem.Keyboard, Unity.InputSystem");
                    if (kbType == null) { _inputSystemFailed = true; return false; }
                    _kbCurrent = kbType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);

                    // KeyCode.F6 -> Keyboard.f6Key
                    string n = ToggleKey.Value.ToString();
                    _kbKeyProp = kbType.GetProperty(char.ToLower(n[0]) + n.Substring(1) + "Key");
                    if (_kbCurrent == null || _kbKeyProp == null) { _inputSystemFailed = true; return false; }
                }

                var kb = _kbCurrent.GetValue(null, null);
                if (kb == null) return false;
                var control = _kbKeyProp.GetValue(kb, null);
                if (control == null) return false;
                if (_pressedProp == null) _pressedProp = control.GetType().GetProperty("wasPressedThisFrame");
                return _pressedProp != null && (bool)_pressedProp.GetValue(control, null);
            }
            catch
            {
                _inputSystemFailed = true;
                return false;
            }
        }
    }
}
