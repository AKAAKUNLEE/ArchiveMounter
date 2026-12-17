using System;
using System.Linq;
using System.Reflection;
class P {
  static void Main() {
    var asm = Assembly.LoadFrom(@"C:\Users\lenovo\.nuget\packages\dokannet\1.5.0\lib\netstandard2.0\DokanNet.dll");
    var mock = asm.GetType("DokanNet.MockDokanFileInfo");
    Console.WriteLine("--- MockDokanFileInfo props");
    foreach (var pi in mock.GetProperties()) Console.WriteLine(pi.Name + " get=" + (pi.GetSetMethod() != null) + " set=" + (pi.GetSetMethod() != null) + " canWrite=" + pi.CanWrite);
    Console.WriteLine("--- FileInformation methods");
    foreach (var mi in asm.GetType("DokanNet.FileInformation").GetMethods(BindingFlags.Public|BindingFlags.Instance|BindingFlags.Static|BindingFlags.DeclaredOnly))
      Console.WriteLine(mi.ReturnType.Name + " " + mi.Name + "(" + string.Join(",", mi.GetParameters().Select(x => x.ParameterType.Name)) + ")");
    Console.WriteLine("--- Dokan version/driver props");
    foreach (var pi in asm.GetType("DokanNet.Dokan").GetProperties(BindingFlags.Public|BindingFlags.Static))
      Console.WriteLine(pi.PropertyType.Name + " " + pi.Name);
    Console.WriteLine("--- IDokanOperationsUnsafe");
    foreach (var mi in asm.GetType("DokanNet.IDokanOperationsUnsafe").GetMethods()) Console.WriteLine(mi.Name);
  }
}
