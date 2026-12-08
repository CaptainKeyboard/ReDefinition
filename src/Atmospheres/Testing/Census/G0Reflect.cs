using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

namespace ReDefinition.Atmospheres
{
    // One member of a foreign type as the installed assembly declares it (census items 3 and 4, C15: read in the installed build, never
    // assumed from a source tree).
    internal sealed class G0MemberRow
    {
        internal string Type = "", Member = "", Kind = "", Access = "", Signature = "";
        internal bool Static;

        public override string ToString()
        {
            return Type + "." + Member + " " + Kind + " " + Access + (Static ? " static" : "") + " " + Signature;
        }
    }

    // Read-only reflection over foreign assemblies: types by name, members by name through the base types, every declared member. Nothing
    // is set, called or bound here; a member that is missing is an empty list, never an exception.
    internal static class G0Reflect
    {
        private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
                                              | BindingFlags.DeclaredOnly;

        // The types of an assembly that can be loaded (a type whose dependency is missing is left out).
        internal static Type[] TypesOf(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                var list = new List<Type>();
                foreach (Type t in e.Types)
                {
                    if (t != null) list.Add(t);
                }
                return list.ToArray();
            }
            catch (Exception)
            {
                return new Type[0];
            }
        }

        // Every type of the assemblies whose full name or short name is the name (a generic type also by its name without the arity).
        internal static List<Type> FindTypes(IEnumerable<Assembly> assemblies, string name)
        {
            var found = new List<Type>();
            foreach (Assembly a in assemblies)
            {
                foreach (Type t in TypesOf(a))
                {
                    if (t.FullName == name || t.Name == name || ShortName(t) == name) found.Add(t);
                }
            }
            return found;
        }

        // A type's name without the generic arity (GenericEVEManager`1 -> GenericEVEManager).
        internal static string ShortName(Type t)
        {
            int tick = t.Name.IndexOf('`');
            return tick < 0 ? t.Name : t.Name.Substring(0, tick);
        }

        // The members of that name declared by the type or any of its base types, nearest first.
        internal static List<G0MemberRow> Members(Type type, string name)
        {
            var rows = new List<G0MemberRow>();
            for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (MemberInfo m in t.GetMembers(Declared))
                {
                    if (m.Name == name) rows.Add(Row(t, m));
                }
            }
            return rows;
        }

        // Every member the type itself declares (compiler-generated ones left out).
        internal static List<G0MemberRow> AllDeclared(Type type)
        {
            var rows = new List<G0MemberRow>();
            foreach (MemberInfo m in type.GetMembers(Declared))
            {
                if (m.Name.IndexOf('<') >= 0) continue;
                rows.Add(Row(type, m));
            }
            return rows;
        }

        // The chain of base types, nearest first, as names.
        internal static string BaseChain(Type type)
        {
            var sb = new StringBuilder();
            for (Type t = type.BaseType; t != null && t != typeof(object); t = t.BaseType)
            {
                if (sb.Length > 0) sb.Append(" < ");
                sb.Append(TypeName(t));
            }
            return sb.ToString();
        }

        internal static G0MemberRow Row(Type owner, MemberInfo m)
        {
            var row = new G0MemberRow { Type = TypeName(owner), Member = m.Name, Kind = m.MemberType.ToString() };
            var f = m as FieldInfo;
            var p = m as PropertyInfo;
            var mb = m as MethodBase;
            var e = m as EventInfo;
            if (f != null)
            {
                row.Static = f.IsStatic;
                row.Access = f.IsPublic ? "public" : f.IsFamily ? "protected" : f.IsAssembly ? "internal" : f.IsFamilyOrAssembly ? "protected internal" : "private";
                row.Signature = TypeName(f.FieldType) + (f.IsLiteral ? " const" : f.IsInitOnly ? " readonly" : "");
            }
            else if (p != null)
            {
                MethodInfo get = p.GetGetMethod(true), set = p.GetSetMethod(true);
                MethodInfo any = get ?? set;
                row.Static = any != null && any.IsStatic;
                row.Access = any == null ? "?" : Access(any);
                row.Signature = TypeName(p.PropertyType) + (get != null ? " get" : "") + (set != null ? " set" : "");
            }
            else if (mb != null)
            {
                row.Static = mb.IsStatic;
                row.Access = Access(mb);
                var sb = new StringBuilder();
                var mi = mb as MethodInfo;
                if (mi != null) sb.Append(TypeName(mi.ReturnType)).Append(' ');
                sb.Append('(');
                ParameterInfo[] ps = mb.GetParameters();
                for (int i = 0; i < ps.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(TypeName(ps[i].ParameterType));
                }
                sb.Append(')');
                if (mb.IsVirtual && !mb.IsFinal) sb.Append(" virtual");
                if (mb.IsAbstract) sb.Append(" abstract");
                row.Signature = sb.ToString();
            }
            else if (e != null)
            {
                MethodInfo add = e.GetAddMethod(true);
                row.Static = add != null && add.IsStatic;
                row.Access = add == null ? "?" : Access(add);
                row.Signature = TypeName(e.EventHandlerType);
            }
            else
            {
                var nested = m as Type;
                row.Access = nested != null ? (nested.IsNestedPublic ? "public" : "nonpublic") : "";
                row.Signature = nested != null ? (nested.IsSubclassOf(typeof(Delegate)) ? "delegate" : nested.IsEnum ? "enum" : "type") : "";
            }
            return row;
        }

        private static string Access(MethodBase m)
        {
            return m.IsPublic ? "public" : m.IsFamily ? "protected" : m.IsAssembly ? "internal" : m.IsFamilyOrAssembly ? "protected internal" : "private";
        }

        // A readable type name, generic arguments included (List<String>).
        internal static string TypeName(Type t)
        {
            if (t == null) return "?";
            if (!t.IsGenericType) return t.FullName ?? t.Name;
            var sb = new StringBuilder(ShortName(t));
            if (t.Namespace != null) sb.Insert(0, t.Namespace + ".");
            sb.Append('<');
            Type[] args = t.GetGenericArguments();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(args[i].IsGenericParameter ? args[i].Name : TypeName(args[i]));
            }
            sb.Append('>');
            return sb.ToString();
        }
    }
}
