// usage: RefCheck PLUGIN.dll SERVERDIR...
// For each server: loads the plugin and the server's assemblies in one context (framework
// assemblies from the runtime, as in the server), then resolves every type, member and method
// instantiation the plugin references, runs GetTypes() as PluginManager.LoadAssemblies does, and
// JIT-compiles every method body, which binds every call, field and type each one uses.
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

var plugin = Path.GetFullPath(args[0]);
using var pe = new PEReader(File.OpenRead(plugin));
var md = pe.GetMetadataReader();
var total = 0;
foreach (var dir in args.Skip(1))
{
    var context = new ServerContext(Path.GetFullPath(dir));
    var problems = new List<string>();
    var checkedCount = 0;
    void Try(string what, Action action)
    {
        checkedCount++;
        try { action(); }
        catch (Exception e) { problems.Add($"{what}: {e.GetType().Name}: {e.Message}"); }
    }

    var assembly = context.LoadFromAssemblyPath(plugin);
    var module = assembly.ManifestModule;
    foreach (var h in md.TypeReferences)
    {
        var r = md.GetTypeReference(h);
        Try($"type {md.GetString(r.Namespace)}.{md.GetString(r.Name)}", () => module.ResolveType(MetadataTokens.GetToken(h)));
    }

    for (var i = 1; i <= md.GetTableRowCount(TableIndex.TypeSpec); i++)
    {
        var token = MetadataTokens.GetToken(MetadataTokens.TypeSpecificationHandle(i));
        Try($"type spec {token:X8}", () => module.ResolveType(token));
    }

    foreach (var h in md.MemberReferences)
    {
        var r = md.GetMemberReference(h);
        var parent = r.Parent.Kind == HandleKind.TypeReference ? md.GetString(md.GetTypeReference((TypeReferenceHandle)r.Parent).Name) : r.Parent.Kind.ToString();
        Try($"member {parent}.{md.GetString(r.Name)}", () => module.ResolveMember(MetadataTokens.GetToken(h)));
    }

    var methodSpecs = md.GetTableRowCount(TableIndex.MethodSpec);
    for (var i = 1; i <= methodSpecs; i++)
    {
        var token = MetadataTokens.GetToken(MetadataTokens.MethodSpecificationHandle(i));
        Try($"method spec {token:X8}", () => module.ResolveMethod(token));
    }

    Type[] types = [];
    Try("GetTypes()", () => types = assembly.GetTypes());
    var compiled = 0;
    const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    foreach (var type in types.Where(t => !t.ContainsGenericParameters))
    {
        foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
        {
            if (method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() is null)
            {
                continue;
            }

            compiled++;
            Try($"JIT {type.FullName}::{method.Name}", () => RuntimeHelpers.PrepareMethod(method.MethodHandle));
        }
    }

    Console.WriteLine($"{dir}: {checkedCount} checks ({md.TypeReferences.Count} type refs, {md.MemberReferences.Count} member refs, {methodSpecs} method specs, {types.Length} types, {compiled} methods compiled), {problems.Count} problem(s)");
    foreach (var p in problems)
    {
        Console.WriteLine("  " + p);
    }

    var controller = context.Assemblies.FirstOrDefault(a => a.GetName().Name == "MediaBrowser.Controller");
    Console.WriteLine($"  MediaBrowser.Controller bound: {controller?.GetName().Version} from {controller?.Location}");
    total += problems.Count;
    context.Unload();
}

return total == 0 ? 0 : 1;

/// <summary>The server's assemblies; the framework's come from this runtime, as in the server.</summary>
internal sealed class ServerContext(string dir) : AssemblyLoadContext(isCollectible: true)
{
    private static readonly HashSet<string> Platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Select(Path.GetFileNameWithoutExtension)
        .OfType<string>()
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    protected override Assembly? Load(AssemblyName name)
    {
        if (Platform.Contains(name.Name!))
        {
            return null;
        }

        var path = Path.Combine(dir, name.Name + ".dll");
        return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
    }
}
