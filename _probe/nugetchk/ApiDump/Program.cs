using System;
using System.Linq;
using System.Reflection;

class P
{
    static void Dump(Type t)
    {
        Console.WriteLine("== " + t.FullName + "  abstract=" + t.IsAbstract + " sealed=" + t.IsSealed + " iface=" + t.IsInterface);
        foreach (var c in t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            Console.WriteLine("  ctor(" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")");
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  " + (m.IsStatic ? "static " : "") + m.ReturnType.Name + " " + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")");
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            Console.WriteLine("  prop " + p.PropertyType.Name + " " + p.Name + " get=" + (p.GetMethod != null) + " set=" + (p.SetMethod != null) + " setPublic=" + (p.SetMethod != null && p.SetMethod.IsPublic));
        foreach (var i in t.GetInterfaces())
            Console.WriteLine("  implements " + i.FullName);
    }

    static void Main()
    {
        var asm = Assembly.LoadFrom(@"D:\Portable Application\ArchiveMounter\_probe\nugetchk\pkg\lib\net8.0\DokanNet.dll");
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            var n = new AssemblyName(e.Name).Name;
            var f = System.IO.Path.Combine(@"D:\Portable Application\ArchiveMounter\_probe\nugetchk\pkg\lib\net8.0", n + ".dll");
            return System.IO.File.Exists(f) ? Assembly.LoadFrom(f) : null;
        };
        foreach (var n in new[] { "DokanNet.DokanFileInfo", "DokanNet.IDokanFileInfo", "DokanNet.DokanInstanceBuilder", "DokanNet.DokanInstance" })
        {
            var t = asm.GetType(n);
            if (t == null) { Console.WriteLine("== " + n + " NOT FOUND"); continue; }
            Dump(t);
        }
    }
}
