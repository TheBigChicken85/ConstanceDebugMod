using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ConstanceDebug
{
    internal enum HitKind { Field = 0, Method = 1, Type = 2 }

    internal struct Hit
    {
        public HitKind Kind;
        public string Spec;    // Type.Member, Type.Method or Type
        public string Detail;  // value type / signature
    }

    /// <summary>Searches the game's own code for names containing keywords, so you can bind them in-game.</summary>
    internal static class Discovery
    {
        public const int MaxHits = 600;

        public static List<Hit> Scan(string keywords, HitKind kind)
        {
            var kws = (keywords ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var hits = new List<Hit>();
            if (kws.Length == 0) return hits;

            foreach (var t in Reflect.GameTypes)
            {
                if (hits.Count >= MaxHits) break;
                if (t.Name.Contains("<") || t.IsGenericTypeDefinition) continue;
                var typeName = t.FullName;

                try
                {
                    switch (kind)
                    {
                        case HitKind.Type:
                            if (Match(t.Name, kws)) hits.Add(new Hit { Kind = kind, Spec = typeName, Detail = t.BaseType != null ? ": " + t.BaseType.Name : "" });
                            break;

                        case HitKind.Field:
                            foreach (var f in t.GetFields(Reflect.Declared))
                                if (!f.Name.Contains("<") && Match(f.Name, kws))
                                    hits.Add(new Hit { Kind = kind, Spec = typeName + "." + f.Name, Detail = f.FieldType.Name });
                            foreach (var p in t.GetProperties(Reflect.Declared))
                                if (p.GetIndexParameters().Length == 0 && Match(p.Name, kws))
                                    hits.Add(new Hit { Kind = kind, Spec = typeName + "." + p.Name, Detail = p.PropertyType.Name + " (prop)" });
                            break;

                        case HitKind.Method:
                            foreach (var m in t.GetMethods(Reflect.Declared))
                                if (!m.IsSpecialName && !m.Name.Contains("<") && (Match(m.Name, kws) || Match(t.Name, kws)))
                                {
                                    var ps = string.Join(", ", m.GetParameters().Select(x => x.ParameterType.Name + " " + x.Name).ToArray());
                                    hits.Add(new Hit { Kind = kind, Spec = typeName + "." + m.Name, Detail = m.ReturnType.Name + " (" + ps + ")" });
                                }
                            break;
                    }
                }
                catch { /* some types can't be reflected on; skip */ }
            }

            hits = hits.OrderBy(h => h.Spec).ToList();

            // Full dump to BepInEx/LogOutput.log so you can read it in an editor.
            var sb = new StringBuilder();
            sb.AppendLine("[Discovery] searched " + Reflect.GameTypes.Count + " types in " + Reflect.GameAssemblyNames.Count +
                          " assemblies: " + string.Join(", ", Reflect.GameAssemblyNames.ToArray()));
            sb.AppendLine("[Discovery] '" + keywords + "' (" + kind + "): " + hits.Count + " hit(s)");
            foreach (var h in hits) sb.AppendLine("  " + h.Spec + "   " + h.Detail);
            Plugin.Log.LogInfo(sb.ToString());
            return hits;
        }

        static bool Match(string name, string[] kws)
        {
            foreach (var k in kws)
                if (name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
    }
}
