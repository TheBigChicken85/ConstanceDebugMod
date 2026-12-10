using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;

namespace ConstanceDebug
{
    /// <summary>
    /// Holds the configured bindings (which game field is "health", "paint", ...) and the toggles.
    /// Bindings live in BepInEx/config/community.constance.debugmenu.cfg and can be set from the Discover tab.
    /// </summary>
    internal static class Features
    {
        static ConfigFile _cfg;

        public static ConfigEntry<string> HealthE, MaxHealthE, PaintE, MaxPaintE;
        public static ConfigEntry<string> PlayerObjectE, BlockMethodsE, FreezeMethodsE, TimerE;
        public static ConfigEntry<string> RoomE, RoomMethodE, AfterTeleportE, ExtraRoomsE;
        public static ConfigEntry<string> CollectMethodE, CollectablesE, CollectTypeE, LevelNameTemplateE;
        public static ConfigEntry<bool> SnapCameraE;
        public static ConfigEntry<int> ReapplyFramesE;
        public static ConfigEntry<float> TimerUnitsE;

        public static Binding Health = new Binding(""), MaxHealth = new Binding("");
        public static Binding Paint = new Binding(""), MaxPaint = new Binding("");
        public static Binding Timer = new Binding("");
        public static Binding Room = new Binding("");
        public static float TimerUnits = 1f;

        /// <summary>Wanted game speed. Applied every frame while the game is running (not while paused / frozen).</summary>
        public static float GameSpeed = 1f;

        /// <summary>Keep the in-game timer in step with GameSpeed (see SpeedTimer).</summary>
        public static bool TimerFollowsSpeed = true;

        public static bool LockHealth, LockPaint, PauseWhileOpen;

        const string DefaultCollectMethod = "Constance.CConSceneRegistry.Inventory.Collect";
        const string DefaultCollectables = "Constance.CConSceneRegistry.Collectables";

        public static void Init(ConfigFile cfg)
        {
            _cfg = cfg;
            const string S = "Bindings";
            HealthE = cfg.Bind(S, "Health", "", "Current health, as Type.Member (e.g. SomeClass.currentHealth)");
            MaxHealthE = cfg.Bind(S, "MaxHealth", "", "Maximum health, as Type.Member");
            PaintE = cfg.Bind(S, "Paint", "", "Current paint, as Type.Member");
            MaxPaintE = cfg.Bind(S, "MaxPaint", "", "Maximum paint, as Type.Member");
            PlayerObjectE = cfg.Bind(S, "PlayerObject", "", "Player object for noclip: Type or Type[ObjectName]. Empty = auto-detect (tag 'Player', then the owner of the health value)");
            TimerE = cfg.Bind(S, "Timer", "", "The in-game timer value, as Type.Member. Frame-step mode holds it still and advances it by one frame per step");
            TimerUnitsE = cfg.Bind(S, "TimerUnitsPerSecond", 1f, "Units of the timer field per second: 1 = seconds, 1000 = milliseconds, 60 = frames");
            BlockMethodsE = cfg.Bind(S, "NoclipBlockMethods", "", "Semicolon-separated Type.Method entries that are skipped while noclip is on (e.g. the respawn routine)");
            FreezeMethodsE = cfg.Bind(S, "FreezeMethods", "", "Semicolon-separated Type.Method entries that only run on the stepped frame in frame-step mode (e.g. a real-time timer's Update)");
            RoomE = cfg.Bind(S, "CurrentRoom", "", "Member that holds the room the player is in (text or scene object), as Type.Member. Used to learn warp points");
            RoomMethodE = cfg.Bind(S, "RoomChangeMethod", "", "The game's method that switches rooms (screen transition), as Type.Method. Its last call is replayed after warping (older fallback)");
            AfterTeleportE = cfg.Bind(S, "AfterTeleportActions", "", "Semicolon-separated Type.Method(args) calls run after warping (e.g. a camera snap)");
            SnapCameraE = cfg.Bind(S, "SnapCameraAfterTeleport", true, "Move the main camera onto the player after warping");
            ExtraRoomsE = cfg.Bind(S, "ExtraRooms", "", "Semicolon-separated room IDs that are not on the built-in map list, e.g. V29;C92");
            LevelNameTemplateE = cfg.Bind(S, "LevelNameTemplate", "", "How the game names a level, with {id} for the room id, e.g. Prod_{id}. Empty = worked out from the loaded scenes");
            CollectMethodE = cfg.Bind(S, "CollectMethod", DefaultCollectMethod, "The game's collect call: <path to the inventory>.<method>(player, item)");
            CollectablesE = cfg.Bind(S, "CollectablesPath", DefaultCollectables, "Where the named collectables live (only used to show their SceneRegistry.Collectables.xyz names)");
            CollectTypeE = cfg.Bind(S, "CollectableTypeFilter", "SConCollectable_", "Unlocks tab: ScriptableObjects whose type name contains this text are listed (SConCollectable_ = all, SConCollectable_InspirationDrawing = inspirations)");
            // settings from older versions pointed at a class name that does not exist
            var version = cfg.Bind("General", "ConfigVersion", 0, "Internal: used to update settings of older versions");
            if (version.Value < 2)
            {
                CollectMethodE.Value = DefaultCollectMethod;
                CollectablesE.Value = DefaultCollectables;
                version.Value = 2;
                cfg.Save();
            }

            ReapplyFramesE = cfg.Bind(S, "ReapplyPositionFrames", 45, "After a load / warp the player's position is re-applied for this many frames, in case the room transition moves the player");
        }

        public static void Reload()
        {
            Plugin.Defer(() => { _cfg.Reload(); Rebuild(); });
        }

        /// <summary>Re-resolves every binding from the config and re-applies the Harmony patches.</summary>
        public static void Rebuild()
        {
            Health = new Binding(HealthE.Value);
            MaxHealth = new Binding(MaxHealthE.Value);
            Paint = new Binding(PaintE.Value);
            Timer = new Binding(TimerE.Value);
            Room = new Binding(RoomE.Value);
            TimerUnits = Math.Max(1e-6f, TimerUnitsE.Value);
            MaxPaint = new Binding(MaxPaintE.Value);
            PlayerLocator.Reset();
            Patches.Apply(BlockMethodsE.Value, FreezeMethodsE.Value, RoomMethodE.Value);
            FrameStep.ResyncTimer();
        }

        public static void Assign(ConfigEntry<string> entry, string spec, bool append)
        {
            entry.Value = append && !string.IsNullOrEmpty(entry.Value) ? entry.Value + ";" + spec : spec;
            _cfg.Save();
            Rebuild();
        }

        public static void Remove(ConfigEntry<string> entry, string spec)
        {
            var rest = entry.Value.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0 && x != spec).ToArray();
            entry.Value = string.Join(";", rest);
            _cfg.Save();
            Rebuild();
        }

        /// <summary>
        /// Adds the Update / LateUpdate of the given classes to the freeze list, so their real-time logic
        /// (for example an in-game timer) only advances on the frame that a step lets run.
        /// </summary>
        public static string AddFreezeClasses(IEnumerable<Type> types)
        {
            var existing = (FreezeMethodsE.Value ?? "").Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            var have = new HashSet<string>(existing);
            int added = 0, none = 0;

            foreach (var t in types.Distinct())
            {
                bool any = false;
                foreach (var name in new[] { "Update", "LateUpdate" })
                {
                    if (!Reflect.FindMethods(t, name).Any(m => m.DeclaringType == t)) continue;
                    any = true;
                    string spec = t.FullName + "." + name;
                    if (have.Add(spec)) { existing.Add(spec); added++; }
                }
                if (!any) none++;
            }

            if (added > 0)
            {
                FreezeMethodsE.Value = string.Join(";", existing.ToArray());
                _cfg.Save();
                Rebuild();
            }
            return "Freeze list: added " + added + " method(s)" +
                   (none > 0 ? "; " + none + " class(es) have no Update/LateUpdate of their own (use Discover > Methods and Frz)" : "");
        }

        public static void SetTimerUnits(float v)
        {
            TimerUnitsE.Value = Math.Max(1e-6f, v);
            _cfg.Save();
            TimerUnits = TimerUnitsE.Value;
        }


        /// <summary>Called every frame, even when the menu is closed.</summary>
        public static void Tick()
        {
            if (LockHealth) KeepAtMax(Health, MaxHealth);
            if (LockPaint) KeepAtMax(Paint, MaxPaint);
        }

        static void KeepAtMax(Binding cur, Binding max)
        {
            float c, m;
            if (cur.TryGetFloat(out c) && max.TryGetFloat(out m) && c < m) cur.TrySet(m);
        }
    }
}
