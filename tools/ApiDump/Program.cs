using System;
using System.Linq;
using System.Reflection;

var core = typeof(ClassIsland.Core.Abstractions.PluginBase).Assembly;
var appBase = core.GetType("ClassIsland.Core.AppBase")!;
Console.WriteLine($"== {appBase.FullName} ==");
foreach (var p in appBase.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
    Console.WriteLine($"  prop {(p.GetMethod?.IsPublic == true ? "public" : "nonpub")} {(p.GetMethod?.IsStatic == true ? "static " : "")}{p.PropertyType.Name} {p.Name}");
foreach (var e in appBase.GetEvents(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
    Console.WriteLine($"  event {e.EventHandlerType?.Name} {e.Name}");
foreach (var m in appBase.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Where(m => !m.IsSpecialName))
    Console.WriteLine($"  meth {(m.IsPublic ? "public" : "nonpub")} {(m.IsStatic ? "static " : "")}{m.ReturnType.Name} {m.Name}({string.Join(",", m.GetParameters().Select(x => x.ParameterType.Name))})");

var pluginInfo = core.GetType("ClassIsland.Core.Models.Plugin.PluginInfo")!;
Console.WriteLine($"\n== {pluginInfo.FullName} 全部属性（含继承） ==");
foreach (var p in pluginInfo.GetProperties(BindingFlags.Public | BindingFlags.Instance))
    Console.WriteLine($"  {p.PropertyType.Name} {p.Name}  (declaredin={p.DeclaringType?.Name})");
