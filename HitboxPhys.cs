using System;
using System.Linq.Expressions;
using System.Reflection;
using UnityEngine;

namespace ConstanceDebug
{
    /// <summary>Compiled property / method accessors: reading a property of thousands of colliders every frame must be cheap.</summary>
    internal static class Acc
    {
        static T Convert<T>(object v)
        {
            if (v == null) return default(T);
            if (typeof(T) == typeof(int) && v is Enum) return (T)(object)System.Convert.ToInt32(v);
            return (T)v;
        }

        /// <summary>A getter for a public instance property, or null if the type has no such property.</summary>
        public static Func<object, T> Prop<T>(Type type, string name)
        {
            if (type == null) return null;
            PropertyInfo p = null;
            try { p = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance); } catch { }
            if (p == null || !p.CanRead || p.GetIndexParameters().Length > 0) return null;

            try
            {
                var o = Expression.Parameter(typeof(object), "o");
                Expression body = Expression.Property(Expression.Convert(o, type), p);
                if (p.PropertyType != typeof(T)) body = Expression.Convert(body, typeof(T));
                return Expression.Lambda<Func<object, T>>(body, o).Compile();
            }
            catch
            {
                // no expression compiler available: plain reflection (slower, but works)
                var pi = p;
                return o => Convert<T>(pi.GetValue(o, null));
            }
        }

        /// <summary>R Name(int)</summary>
        public static Func<object, int, R> Call1<R>(Type type, string name)
        {
            if (type == null) return null;
            MethodInfo m = null;
            try { m = type.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null); } catch { }
            if (m == null) return null;
            try
            {
                var o = Expression.Parameter(typeof(object), "o");
                var i = Expression.Parameter(typeof(int), "i");
                Expression body = Expression.Call(Expression.Convert(o, type), m, i);
                if (m.ReturnType != typeof(R)) body = Expression.Convert(body, typeof(R));
                return Expression.Lambda<Func<object, int, R>>(body, o, i).Compile();
            }
            catch
            {
                var mi = m;
                return (o, i) => (R)mi.Invoke(o, new object[] { i });
            }
        }

        /// <summary>int Name(int, Vector2[])</summary>
        public static Func<object, int, Vector2[], int> CallPath(Type type, string name)
        {
            if (type == null) return null;
            MethodInfo m = null;
            try { m = type.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(Vector2[]) }, null); } catch { }
            if (m == null) return null;
            try
            {
                var o = Expression.Parameter(typeof(object), "o");
                var i = Expression.Parameter(typeof(int), "i");
                var a = Expression.Parameter(typeof(Vector2[]), "a");
                Expression body = Expression.Call(Expression.Convert(o, type), m, i, a);
                if (m.ReturnType != typeof(int)) body = Expression.Convert(body, typeof(int));
                return Expression.Lambda<Func<object, int, Vector2[], int>>(body, o, i, a).Compile();
            }
            catch
            {
                var mi = m;
                return (o, i, a) => System.Convert.ToInt32(mi.Invoke(o, new object[] { i, a }));
            }
        }
    }

    /// <summary>The Unity physics types and the members of them the hitbox overlay reads. Everything may be null (module missing).</summary>
    internal static class Phys
    {
        static bool _init;

        public static Type Collider2D, Box2D, Circle2D, Capsule2D, Polygon2D, Edge2D, Composite2D, Collider3D;
        public static Type AttackCollision2D, EntityHitBox2D, ConstanceCollider2D;

        // 2D collider members
        public static Func<object, Bounds> Bounds2D;
        public static Func<object, bool> Trigger2D, Enabled2D, UsedByComposite, Simulated2D;
        public static Func<object, Vector2> Offset, BoxSize, CapsuleSize;
        public static Func<object, float> CircleRadius;
        public static Func<object, int> CapsuleDirection, PolygonPathCount, CompositePathCount, BodyType;
        public static Func<object, int, Vector2[]> PolygonPath;
        public static Func<object, Vector2[]> EdgePoints;
        public static Func<object, int, int> CompositePointCount;
        public static Func<object, int, Vector2[], int> CompositePath;
        public static Func<object, object> Body2D;

        // 3D collider members (bounds only)
        public static Func<object, Bounds> Bounds3D;
        public static Func<object, bool> Trigger3D, Enabled3D, Kinematic3D, DetectCollisions3D;
        public static Func<object, object> Body3D;
        public static Func<object, bool> AttackCollisionEnabled, EntityHitBoxEnabled, ConstanceColliderSimulated;
        public static Func<object, object> ConstanceColliderCollider;

        /// <summary>A Unity type by full name, whatever module it lives in.</summary>
        public static Type Find(string fullName)
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (a.IsDynamic) continue;
                    var t = a.GetType(fullName, false);
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }

        public static void Init()
        {
            if (_init) return;
            _init = true;

            Collider2D = Find("UnityEngine.Collider2D");
            Box2D = Find("UnityEngine.BoxCollider2D");
            Circle2D = Find("UnityEngine.CircleCollider2D");
            Capsule2D = Find("UnityEngine.CapsuleCollider2D");
            Polygon2D = Find("UnityEngine.PolygonCollider2D");
            Edge2D = Find("UnityEngine.EdgeCollider2D");
            Composite2D = Find("UnityEngine.CompositeCollider2D");
            Collider3D = Find("UnityEngine.Collider");
            var rb2d = Find("UnityEngine.Rigidbody2D");
            var rb3d = Find("UnityEngine.Rigidbody");
            AttackCollision2D = Find("Constance.CConAttackOnCollision");
            EntityHitBox2D = Find("Constance.CConEntityHitBox");
            ConstanceCollider2D = Find("Constance.CConCollider");
            if (AttackCollision2D != null)
                AttackCollisionEnabled = Acc.Prop<bool>(AttackCollision2D, "enabled");
            if (EntityHitBox2D != null)
                EntityHitBoxEnabled = Acc.Prop<bool>(EntityHitBox2D, "enabled");
            if (ConstanceCollider2D != null)
            {
                ConstanceColliderCollider = Acc.Prop<object>(ConstanceCollider2D, "Collider");
                ConstanceColliderSimulated = Acc.Prop<bool>(ConstanceCollider2D, "IsSimulated");
            }

            if (Collider2D != null)
            {
                Bounds2D = Acc.Prop<Bounds>(Collider2D, "bounds");
                Trigger2D = Acc.Prop<bool>(Collider2D, "isTrigger");
                Enabled2D = Acc.Prop<bool>(Collider2D, "enabled");
                UsedByComposite = Acc.Prop<bool>(Collider2D, "usedByComposite");
                Offset = Acc.Prop<Vector2>(Collider2D, "offset");
                Body2D = Acc.Prop<object>(Collider2D, "attachedRigidbody");
            }
            if (rb2d != null)
            {
                BodyType = Acc.Prop<int>(rb2d, "bodyType");                       // 0 dynamic, 1 kinematic, 2 static
                Simulated2D = Acc.Prop<bool>(rb2d, "simulated");
            }

            BoxSize = Acc.Prop<Vector2>(Box2D, "size");
            CircleRadius = Acc.Prop<float>(Circle2D, "radius");
            CapsuleSize = Acc.Prop<Vector2>(Capsule2D, "size");
            CapsuleDirection = Acc.Prop<int>(Capsule2D, "direction");               // 0 vertical, 1 horizontal
            PolygonPathCount = Acc.Prop<int>(Polygon2D, "pathCount");
            PolygonPath = Acc.Call1<Vector2[]>(Polygon2D, "GetPath");
            EdgePoints = Acc.Prop<Vector2[]>(Edge2D, "points");
            CompositePathCount = Acc.Prop<int>(Composite2D, "pathCount");
            CompositePointCount = Acc.Call1<int>(Composite2D, "GetPathPointCount");
            CompositePath = Acc.CallPath(Composite2D, "GetPath");

            if (Collider3D != null)
            {
                Bounds3D = Acc.Prop<Bounds>(Collider3D, "bounds");
                Trigger3D = Acc.Prop<bool>(Collider3D, "isTrigger");
                Enabled3D = Acc.Prop<bool>(Collider3D, "enabled");
                Body3D = Acc.Prop<object>(Collider3D, "attachedRigidbody");
            }
            if (rb3d != null)
            {
                Kinematic3D = Acc.Prop<bool>(rb3d, "isKinematic");
                DetectCollisions3D = Acc.Prop<bool>(rb3d, "detectCollisions");
            }
            Plugin.Log.LogInfo("[Hitboxes] physics types: 2D " + (Collider2D != null ? "yes" : "no") + ", 3D " + (Collider3D != null ? "yes" : "no"));
            if (AttackCollision2D == null)
                Plugin.Log.LogWarning("[Hitboxes] Constance attack collision type not found; game attack state cannot be checked");
            else if (AttackCollisionEnabled == null)
                Plugin.Log.LogWarning("[Hitboxes] cannot read CConAttackOnCollision.enabled");
            if (EntityHitBox2D == null)
                Plugin.Log.LogWarning("[Hitboxes] Constance entity hitbox type not found; game hitbox state cannot be checked");
            else if (EntityHitBoxEnabled == null)
                Plugin.Log.LogWarning("[Hitboxes] cannot read CConEntityHitBox.enabled");
            if (ConstanceCollider2D == null)
                Plugin.Log.LogWarning("[Hitboxes] Constance collider type not found; game physics-layer state cannot be checked");
            else if (ConstanceColliderCollider == null || ConstanceColliderSimulated == null)
                Plugin.Log.LogWarning("[Hitboxes] cannot read CConCollider.Collider / IsSimulated");
        }
    }
}
