using System.Reflection;
using System.Runtime.Loader;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: PatchProbe <game-data-directory> <mod-directory>");
    return 2;
}

string gameData = Path.GetFullPath(args[0]);
string modDirectory = Path.GetFullPath(args[1]);
string modPath = Path.Combine(modDirectory, "sts2_relay_optimizer.dll");
if (!File.Exists(modPath))
{
    Console.Error.WriteLine($"mod not found: {modPath}");
    return 2;
}

AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    string candidate = Path.Combine(gameData, name.Name + ".dll");
    return File.Exists(candidate)
        ? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate)
        : null;
};

try
{
    Assembly game = AssemblyLoadContext.Default.LoadFromAssemblyPath(
        Path.Combine(gameData, "sts2.dll"));
    Assembly harmonyAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(
        Path.Combine(gameData, "0Harmony.dll"));
    Assembly mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(modPath);
    Type harmonyType = harmonyAssembly.GetType("HarmonyLib.Harmony", throwOnError: true)!;
    object harmony = Activator.CreateInstance(harmonyType, "sts2-relay-optimizer-probe")!;
    MethodInfo patchAll = harmonyType.GetMethod(
        "PatchAll",
        BindingFlags.Instance | BindingFlags.Public,
        binder: null,
        types: new[] { typeof(Assembly) },
        modifiers: null)!;

    patchAll.Invoke(harmony, new object[] { mod });

    Type harmonyLib = harmonyAssembly.GetType("HarmonyLib.Harmony", throwOnError: true)!;
    MethodInfo getAllPatchedMethods = harmonyLib.GetMethod(
        "GetAllPatchedMethods",
        BindingFlags.Static | BindingFlags.Public)!;
    int count = ((System.Collections.IEnumerable)getAllPatchedMethods.Invoke(null, null)!).Cast<object>().Count();
    Console.WriteLine($"PASS: mod assembly loaded against sts2 {game.GetName().Version}; target methods patched={count}");
    return count > 0 ? 0 : 1;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}

