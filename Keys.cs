using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ConstanceDebug
{
    /// <summary>
    /// Key state for hotkeys and noclip movement. Tries the legacy Input Manager and the new Input System
    /// (both via reflection, so no compile-time dependency); if neither works it falls back to IMGUI key events.
    /// </summary>
    internal static class Keys
    {
        // legacy Input Manager
        static MethodInfo _getKey, _getKeyDown;
        static bool _legacyFailed;

        // new Input System
        static PropertyInfo _kbCurrent, _pressedProp, _isPressedProp;
        static bool _isInit, _isFailed;
        static readonly Dictionary<KeyCode, PropertyInfo> KeyProps = new Dictionary<KeyCode, PropertyInfo>();

        // IMGUI fallback
        static readonly HashSet<KeyCode> GuiHeld = new HashSet<KeyCode>();
        static readonly HashSet<KeyCode> GuiPressed = new HashSet<KeyCode>();

        static bool UseGui { get { return _legacyFailed && _isFailed; } }

        public static void OnGUIEvent(Event e)
        {
            if (e.keyCode == KeyCode.None) return;
            if (e.type == EventType.KeyDown) { if (GuiHeld.Add(e.keyCode)) GuiPressed.Add(e.keyCode); }
            else if (e.type == EventType.KeyUp) GuiHeld.Remove(e.keyCode);
        }

        /// <summary>True on the frame the key went down.</summary>
        public static bool Down(KeyCode k)
        {
            if (Legacy(k, true) || InputSystem(k, true)) return true;
            return UseGui && GuiPressed.Remove(k);
        }

        /// <summary>True while the key is held.</summary>
        public static bool Held(KeyCode k)
        {
            if (Legacy(k, false) || InputSystem(k, false)) return true;
            return UseGui && GuiHeld.Contains(k);
        }

        static bool Legacy(KeyCode k, bool down)
        {
            if (_legacyFailed) return false;
            try
            {
                if (_getKey == null)
                {
                    var t = Type.GetType("UnityEngine.Input, UnityEngine.InputLegacyModule")
                            ?? Type.GetType("UnityEngine.Input, UnityEngine");
                    if (t == null) { _legacyFailed = true; return false; }
                    _getKey = t.GetMethod("GetKey", new[] { typeof(KeyCode) });
                    _getKeyDown = t.GetMethod("GetKeyDown", new[] { typeof(KeyCode) });
                    if (_getKey == null || _getKeyDown == null) { _legacyFailed = true; return false; }
                }
                return (bool)(down ? _getKeyDown : _getKey).Invoke(null, new object[] { k });
            }
            catch
            {
                // Throws when the game only enables the new Input System.
                _legacyFailed = true;
                return false;
            }
        }

        static bool InputSystem(KeyCode k, bool down)
        {
            if (_isFailed) return false;
            try
            {
                if (!_isInit)
                {
                    _isInit = true;
                    var kbType = Type.GetType("UnityEngine.InputSystem.Keyboard, Unity.InputSystem");
                    if (kbType != null) _kbCurrent = kbType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                    if (_kbCurrent == null) { _isFailed = true; return false; }
                }

                var kb = _kbCurrent.GetValue(null, null);
                if (kb == null) return false;

                PropertyInfo kp;
                if (!KeyProps.TryGetValue(k, out kp))
                {
                    string n = PropName(k);
                    kp = n == null ? null : kb.GetType().GetProperty(n);
                    KeyProps[k] = kp;
                }
                if (kp == null) return false;

                var control = kp.GetValue(kb, null);
                if (control == null) return false;
                if (_pressedProp == null)
                {
                    _pressedProp = control.GetType().GetProperty("wasPressedThisFrame");
                    _isPressedProp = control.GetType().GetProperty("isPressed");
                }
                var pi = down ? _pressedProp : _isPressedProp;
                return pi != null && (bool)pi.GetValue(control, null);
            }
            catch
            {
                _isFailed = true;
                return false;
            }
        }

        /// <summary>KeyCode.F6 -> Keyboard.f6Key, KeyCode.LeftShift -> leftShiftKey, KeyCode.Alpha1 -> digit1Key ...</summary>
        static string PropName(KeyCode k)
        {
            string n = k.ToString();
            if (n.StartsWith("Alpha")) return "digit" + n.Substring(5) + "Key";
            if (k == KeyCode.Return) return "enterKey";
            return char.ToLowerInvariant(n[0]) + n.Substring(1) + "Key";
        }
    }
}
