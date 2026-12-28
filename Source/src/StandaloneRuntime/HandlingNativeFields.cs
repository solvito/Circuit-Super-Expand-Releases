using System;
using System.IO;
using System.Reflection;

namespace CircuitSuperExpand.StandaloneRuntime
{
    /// <summary>Allowlisted schema paths, including copy-back through nested native value-type blocks.</summary>
    internal static class HandlingNativeFields
    {
        private static MemberInfo Member(Type type, string name)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            return (MemberInfo)type.GetField(name, flags) ?? type.GetProperty(name, flags)
                ?? throw new MissingMemberException(type.FullName, name);
        }
        private static object Get(object root, MemberInfo member)
        { return member is FieldInfo ? ((FieldInfo)member).GetValue(root) : ((PropertyInfo)member).GetValue(root, null); }
        private static void Set(object root, MemberInfo member, object value)
        {
            if (member is FieldInfo) ((FieldInfo)member).SetValue(root, value);
            else ((PropertyInfo)member).SetValue(root, value, null);
        }
        internal static float Read(object component, string path)
        {
            object value = component;
            foreach (string part in path.Split('.')) value = Get(value, Member(value.GetType(), part));
            if (!(value is float)) throw new InvalidDataException("Native handling field is not a float: " + path);
            return (float)value;
        }
        internal static void Write(object component, string path, float value)
        { WriteMember(component, path.Split('.'), 0, value); }
        private static void WriteMember(object root, string[] path, int index, float value)
        {
            var member = Member(root.GetType(), path[index]);
            if (index == path.Length - 1) { Set(root, member, value); return; }
            var nested = Get(root, member);
            WriteMember(nested, path, index + 1, value);
            Set(root, member, nested);
        }
    }
}
