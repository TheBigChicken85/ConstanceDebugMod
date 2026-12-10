using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace ConstanceDebug
{
    /// <summary>
    /// Zooms the game camera with the J / K keys.
    ///
    /// The zoom is applied while the camera renders (just before culling) and taken back right after, so the game's own camera
    /// scripts (Cinemachine, follow scripts, pixel-perfect helpers) never see a changed value and cannot fight it. Both the
    /// built-in pipeline (Camera.onPreCull / onPostRender) and a scriptable pipeline such as URP (beginCameraRendering /
    /// endCameraRendering) are hooked; whichever one the game uses is the one that fires.
    ///
    /// Orthographic cameras change their size, perspective cameras their field of view. The hitbox overlay uses ViewProj(),
    /// which applies the same zoom to the camera's projection, so the outlines stay on the things they belong to.
    /// </summary>
    internal static class ZoomView
    {
        public const float Min = 0.2f, Max = 8f;

        /// <summary>1 = as the game renders it; 2 = twice as close.</summary>
        public static float Factor = 1f;

        /// <summary>How fast a held key zooms: a factor of e^Speed per second.</summary>
        public static float Speed = 1.1f;

        /// <summary>How often the zoom was applied to the camera (a diagnostic: 0 while zoomed means no hook fires).</summary>
        public static int Applications;

        static Camera _target;
        static float _targetAt = -99f;
        static Camera _applied;
        static float _origSize, _origFov;
        static bool _hooked;

        public static Camera Target { get { return _target; } }
        public static bool Zoomed { get { return Math.Abs(Factor - 1f) > 0.001f; } }

        // ------------------------------------------------------------------ hooks

        public static void Hook()
        {
            if (_hooked) return;
            _hooked = true;
            Camera.onPreCull += OnPreCull;
            Camera.onPostRender += OnPostRender;
            RenderPipelineManager.beginCameraRendering += OnBegin;
            RenderPipelineManager.endCameraRendering += OnEnd;
        }

        public static void Unhook()
        {
            if (!_hooked) return;
            _hooked = false;
            Camera.onPreCull -= OnPreCull;
            Camera.onPostRender -= OnPostRender;
            RenderPipelineManager.beginCameraRendering -= OnBegin;
            RenderPipelineManager.endCameraRendering -= OnEnd;
            Restore();
        }

        static void OnPreCull(Camera cam) { Apply(cam); }
        static void OnPostRender(Camera cam) { Restore(cam); }
        static void OnBegin(ScriptableRenderContext context, Camera cam) { Apply(cam); }
        static void OnEnd(ScriptableRenderContext context, Camera cam) { Restore(cam); }

        /// <summary>Applies the zoom to the camera if it is the one we zoom. Safe to call twice (both pipelines may report).</summary>
        internal static void Apply(Camera cam)
        {
            if (!Zoomed || _applied != null || cam == null || cam != _target) return;

            if (cam.orthographic)
            {
                _origSize = cam.orthographicSize;
                cam.orthographicSize = _origSize / Factor;
            }
            else
            {
                _origFov = cam.fieldOfView;
                // zooming by F divides the tangent of half the field of view by F: the same scaling as an orthographic zoom
                cam.fieldOfView = 2f * Mathf.Atan(Mathf.Tan(_origFov * 0.5f * Mathf.Deg2Rad) / Factor) * Mathf.Rad2Deg;
            }
            _applied = cam;
            Applications++;
        }

        internal static void Restore(Camera cam)
        {
            if (_applied == null || cam != _applied) return;
            Restore();
        }

        /// <summary>Gives the camera back exactly what the game had set.</summary>
        internal static void Restore()
        {
            var cam = _applied;
            _applied = null;
            if (cam == null) return;                   // destroyed in the meantime
            if (cam.orthographic) cam.orthographicSize = _origSize;
            else cam.fieldOfView = _origFov;
        }

        // ------------------------------------------------------------------ per frame

        static int PopCount(int v)
        {
            int n = 0;
            while (v != 0) { n += v & 1; v = (int)((uint)v >> 1); }
            return n;
        }

        /// <summary>The camera that renders the world: the main camera, else the enabled camera that draws the most layers.</summary>
        static void PickTarget()
        {
            var main = Camera.main;
            if (main != null && main.enabled) { _target = main; return; }

            Camera best = null;
            int bestBits = -1;
            foreach (var c in Camera.allCameras)
            {
                if (c == null || !c.enabled) continue;
                int bits = PopCount(c.cullingMask);
                if (bits > bestBits) { best = c; bestBits = bits; }
            }
            _target = best;
        }

        /// <summary>Called from Update(): keys, and housekeeping.</summary>
        public static void Tick()
        {
            Restore();                                   // anything left from a frame that did not finish rendering

            float now = Time.realtimeSinceStartup;
            if (_target == null || now - _targetAt > 0.5f) { _targetAt = now; PickTarget(); }

            if (GUIUtility.keyboardControl != 0) return; // typing in a text field: J and K are letters then

            float dt = Time.unscaledDeltaTime;
            if (dt > 0.1f) dt = 0.1f;
            int dir = (Keys.Held(Plugin.ZoomInKey.Value) ? 1 : 0) - (Keys.Held(Plugin.ZoomOutKey.Value) ? 1 : 0);
            if (dir != 0) SetFactor(Factor * Mathf.Exp(dir * Speed * dt));
            if (Keys.Down(Plugin.ZoomResetKey.Value)) Factor = 1f;
        }

        public static void SetFactor(float f) { Factor = Mathf.Clamp(f, Min, Max); }

        // ------------------------------------------------------------------ for the overlay

        /// <summary>The camera's view-projection including the zoom, so overlay lines line up with the zoomed picture.</summary>
        public static Matrix4x4 ViewProj(Camera cam)
        {
            var m = cam.projectionMatrix * cam.worldToCameraMatrix;
            if (Zoomed)
            {
                var s = Matrix4x4.identity;
                s.m00 = Factor;                          // scaling x and y in clip space = zooming
                s.m11 = Factor;
                m = s * m;
            }
            return m;
        }
    }
}
