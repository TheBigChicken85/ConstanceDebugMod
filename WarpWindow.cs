using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ConstanceDebug
{
    /// <summary>
    /// Quick warp (F3). The rooms are the ones on the world map, grouped by area colour:
    /// P blue, V teal, F orange, J magenta, A purple, C red, VD dark.
    /// </summary>
    internal class WarpWindow
    {
        const int Cols = 6;

        Rect _rect = new Rect(90, 70, 720, 640);
        GUIStyle _clip;
        int _area;                       // 0 = all, 1.. = RoomData.Areas[_area - 1]
        string _search = "", _custom = "", _checkpoint = "", _status = "", _template, _previewText = "", _previewFor = "";
        float _previewAt = -99f;
        Vector2 _scroll;
        List<RoomInfo> _view = new List<RoomInfo>();

        public void Draw()
        {
            if (_clip == null) _clip = new GUIStyle(GUI.skin.label) { wordWrap = false, clipping = TextClipping.Clip };

            float s = Mathf.Clamp(Plugin.UIScale.Value, 0.5f, 3f);
            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1f));
            _rect = GUI.Window(0xC0E0, _rect, Window, "Quick warp   [" + Plugin.WarpKey.Value + " to close]");
            GUI.matrix = old;
        }

        void Window(int id)
        {
            // ---- the result of the last action, where it cannot be missed
            if (!string.IsNullOrEmpty(_status)) GUILayout.Label(">> " + _status);

            // ---- what the warp needs, and what is still missing
            string room = Features.Room.IsBound ? (Rooms.CurrentText() ?? "?") : "not bound";
            GUILayout.Label("Current room: " + room + "      Known positions: " + Warps.Points.Count +
                            "      Room-change calls seen: " + Rooms.Calls);
            string why;
            bool teleport = GameTeleport.Available(out why);
            if (teleport)
            {
                GUILayout.Label("   Using the game's own teleport: it plays the game's transition and unloads the previous level.");
            }
            else
            {
                GUILayout.Label("   The game's teleport was not found (" + why + "), so a warp moves the player to a remembered position instead.");
                if (!Features.Room.IsBound)
                    GUILayout.Label("   Positions are learned automatically once the game's current-room value is bound " +
                                    "(Hunt: tick the references box, Snapshot, 'Text' search for the room you are in, then 'Room').");
                if (string.IsNullOrWhiteSpace(Features.RoomMethodE.Value))
                    GUILayout.Label("   No room-change method set: the screen transition is not played. Find the method in the Trace tab and press 'Rm'.");
            }

            // ---- area filter + search
            var areas = new List<string> { "All" };
            areas.AddRange(RoomData.Areas);
            _area = GUILayout.Toolbar(_area, areas.ToArray());

            GUILayout.BeginHorizontal();
            GUILayout.Label("Search", GUILayout.Width(50));
            _search = GUILayout.TextField(_search);
            GUILayout.EndHorizontal();

            // the list is rebuilt on Layout only, so it stays identical for all events of one frame
            if (Event.current.type == EventType.Layout)
            {
                string area = _area == 0 ? null : RoomData.Areas[_area - 1];
                string q = (_search ?? "").Trim();
                _view = RoomData.WithExtras()
                    .Where(r => area == null || r.Area == area)
                    .Where(r => q.Length == 0 || r.Id.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (r.Label != null && r.Label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                    .ToList();
            }

            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));
            for (int i = 0; i < _view.Count; i += Cols)
            {
                GUILayout.BeginHorizontal();
                for (int c = 0; c < Cols; c++)
                {
                    if (i + c >= _view.Count) { GUILayout.Label("", GUILayout.Width(106)); continue; }

                    var r = _view[i + c];
                    bool known = Warps.Points.ContainsKey(r.Id);
                    string label = r.Id + (known ? "  *" : "") + (r.Label != null ? "  (" + r.Label + ")" : "");
                    if (GUILayout.Button(new GUIContent(label, r.Id + ": " + Warps.Describe(r.Id)), GUILayout.Width(106)))
                    {
                        string rid = r.Id;
                        Plugin.Defer(() =>
                        {
                            try { _status = Warps.Warp(rid); }
                            catch (Exception ex) { _status = "Warp failed: " + GameTeleport.Where(ex); Plugin.Log.LogError(ex); }
                        });
                    }
                }
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();
            GUILayout.Label(GUI.tooltip ?? "");

            // ---- save a position by hand
            GUILayout.BeginHorizontal();
            GUILayout.Label("Room ID", GUILayout.Width(60));
            _custom = GUILayout.TextField(_custom, GUILayout.Width(70));
            if (GUILayout.Button("Save here", GUILayout.Width(90)))
            {
                string rid = (_custom ?? "").Trim().ToUpperInvariant();
                if (rid.Length >= 2) Plugin.Defer(() => { _status = Warps.SaveHere(rid); });
                else _status = "Type a room ID such as A01 first.";
            }
            if (GUILayout.Button("Forget", GUILayout.Width(70)))
            {
                string rid = (_custom ?? "").Trim().ToUpperInvariant();
                Plugin.Defer(() => { Warps.Forget(rid); _status = "Forgot " + rid; });
            }
            if (GUILayout.Button("Use current room", GUILayout.Width(130)))
            {
                string cur = Rooms.CurrentId();
                if (cur != null) _custom = cur; else _status = "The current room value is not bound or not a map ID.";
            }
            GUILayout.EndHorizontal();

            // how the game names its levels (a wrong name leaves the game on its loading screen)
            if (_template == null) _template = Features.LevelNameTemplateE.Value ?? "";
            GUILayout.BeginHorizontal();
            GUILayout.Label("Level name", GUILayout.Width(80));
            _template = GUILayout.TextField(_template, GUILayout.Width(180));
            if (GUILayout.Button("Apply", GUILayout.Width(60)))
            {
                Features.LevelNameTemplateE.Value = (_template ?? "").Trim();
                _previewAt = -99f;
                _status = string.IsNullOrWhiteSpace(_template) ? "Level names are worked out from the loaded scenes." : "Level name template: " + _template.Trim();
            }
            GUILayout.Label("(e.g. Prod_{id}; empty = worked out from the loaded scenes)");
            GUILayout.EndHorizontal();

            // what a warp would send (recomputed once a second, not every frame)
            string previewId = (_custom ?? "").Trim().Length > 0 ? _custom : (Rooms.CurrentId() ?? "A01");
            if (previewId != _previewFor || Time.realtimeSinceStartup - _previewAt > 1f)
            {
                _previewFor = previewId;
                _previewAt = Time.realtimeSinceStartup;
                _previewText = GameTeleport.Describe(previewId);
            }
            if (_previewText.Length > 0) GUILayout.Label("   " + _previewText);
            if (!string.IsNullOrEmpty(GameTeleport.Warning)) GUILayout.Label("   " + GameTeleport.Warning);

            GameTeleport.ForceReload = GUILayout.Toggle(GameTeleport.ForceReload, "Force reload (the game ignores a teleport to the level you are already in; this is done automatically then)");
            GameTeleport.TraceReaction = GUILayout.Toggle(GameTeleport.TraceReaction, "Trace the game's reaction for 6 s after a teleport (shows which of the game's transition methods ran)");
            if (!string.IsNullOrEmpty(GameTeleport.TraceSummary))
            {
                GUILayout.Label("   " + GameTeleport.TraceSummary);
                if (GUILayout.Button("Copy this", GUILayout.Width(100))) GUIUtility.systemCopyBuffer = GameTeleport.TraceSummary;
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Check only (no teleport)", GUILayout.Width(200)))
            {
                string rid = ((_custom ?? "").Trim().Length > 0 ? _custom : (Rooms.CurrentId() ?? "A01")).Trim().ToUpperInvariant();
                Plugin.Defer(() => { string m; GameTeleport.DryRunLevel(rid, RoomData.LabelOf(rid), out m); _status = m; });
            }
            GUILayout.Label("builds the call and shows what would be sent to the game, without teleporting");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Checkpoint", GUILayout.Width(80));
            _checkpoint = GUILayout.TextField(_checkpoint, GUILayout.Width(180));
            if (GUILayout.Button("Teleport to checkpoint", GUILayout.Width(170)))
            {
                string cp = (_checkpoint ?? "").Trim();
                if (cp.Length == 0) _status = "Type a checkpoint id first.";
                else Plugin.Defer(() => { string m; GameTeleport.ToCheckpoint(cp, out m); _status = m; });
            }
            GUILayout.EndHorizontal();

            if (Rooms.Reapplying) GUILayout.Label("Placing the player ...");
            if (GameTeleport.Busy) GUILayout.Label("The game is playing its transition (the game is not paused while it does).");
            if (!string.IsNullOrEmpty(GameTeleport.LastCall))
            {
                GUILayout.Label("Last call: " + GameTeleport.LastCall, _clip);
                if (GUILayout.Button("Copy the last call", GUILayout.Width(150))) GUIUtility.systemCopyBuffer = GameTeleport.LastCall;
            }
            GUILayout.Label("A room button uses the game's teleport (level id such as A01). * = a position is known: only used when the game's teleport " +
                            "is not available. 'Teleport to checkpoint' uses the game's checkpoint teleport (its id also names the level).");

            GUI.DragWindow(new Rect(0, 0, 10000, 20));
        }
    }
}
