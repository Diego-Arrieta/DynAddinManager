using System.Collections;
using System.Reflection;
using Dynamo.Engine;
using Dynamo.Graph.Nodes;
using Dynamo.Graph.Nodes.NodeLoaders;
using Dynamo.Graph.Workspaces;
using Dynamo.Models;
using Dynamo.Search;
using Dynamo.Search.SearchElements;
using Dynamo.ViewModels;
using Dynamo.Wpf;
using Dynamo.Wpf.Extensions;
using ProtoFFI;

namespace DynAddinManager.DynamoIntegration;

/// <summary>
/// Snapshot of the active Dynamo workspace serialized in memory for NodeModel / API-breaking reloads.
/// </summary>
public sealed record WorkspaceSnapshot(
    string Json,
    string FileName,
    bool HasUnsavedChanges);

/// <summary>
/// Encapsulates reflection-based cache eviction, library import, customization refresh, and workspace
/// snapshot/restore operations against Dynamo 3.x internals.
/// </summary>
public sealed class DynamoReflectionBridge
{
    private const BindingFlags AllInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags AllStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private readonly Action<string> _logInfo;
    private readonly Action<string> _logWarn;
    private readonly Action<string, Exception?> _logError;

    /// <summary>Initializes a new bridge with structured logging callbacks.</summary>
    public DynamoReflectionBridge(
        Action<string> logInfo,
        Action<string> logWarn,
        Action<string, Exception?> logError)
    {
        _logInfo = logInfo;
        _logWarn = logWarn;
        _logError = logError;
    }

    /// <summary>
    /// Evicts stale entries for the given assemblies and shadow paths from ProtoFFI static/singleton caches.
    /// Never calls <c>CLRModuleType.ClearTypes()</c> globally.
    /// </summary>
    public void EvictProtoFfiCaches(
        IReadOnlyCollection<Assembly> assemblies,
        IReadOnlyCollection<string> shadowPaths)
    {
        var asmSet = new HashSet<Assembly>(assemblies);
        var pathSet = BuildPathMatchSet(shadowPaths);

        // 1. ProtoFFI.DLLFFIHandler.Modules (static Dictionary<string, DLLModule>)
        TryRun("Evict DLLFFIHandler.Modules", () =>
        {
            var field = typeof(DLLFFIHandler).GetField("Modules", AllStatic);
            if (field?.GetValue(null) is IDictionary dict)
            {
                RemoveMatchingModuleEntries(dict, asmSet, pathSet);
            }
        });

        // 2. ProtoFFI.CSModuleHelper.mModules (instance Dictionary<string, DLLModule>)
        TryRun("Evict CSModuleHelper.mModules", () =>
        {
            var helper = DLLFFIHandler.GetModuleHelper(FFILanguage.CSharp);
            if (helper is null)
            {
                return;
            }

            var field = helper.GetType().GetField("mModules", AllInstance);
            if (field?.GetValue(helper) is IDictionary dict)
            {
                RemoveMatchingModuleEntries(dict, asmSet, pathSet);
            }
        });

        // 3. ProtoFFI.CLRModuleType static caches (selective eviction by Assembly)
        TryRun("Evict CLRModuleType caches", () =>
        {
            var clrModuleType = typeof(CLRModuleType);

            RemoveMatchingDictionary(clrModuleType.GetField("mTypes", AllStatic)?.GetValue(null) as IDictionary,
                (key, val) => IsFromAssemblies(key, asmSet) || IsClrModuleTypeFromAssemblies(val, asmSet));

            RemoveMatchingDictionary(clrModuleType.GetField("mTypeNames", AllStatic)?.GetValue(null) as IDictionary,
                (key, val) => IsClrModuleTypeFromAssemblies(val, asmSet) || IsFromAssemblies(val, asmSet) || IsFromAssemblies(key, asmSet));

            RemoveMatchingDictionary(clrModuleType.GetField("mTypeMaps", AllStatic)?.GetValue(null) as IDictionary,
                (key, val) => IsFromAssemblies(key, asmSet) || IsFromAssemblies(val, asmSet));

            RemoveMatchingDictionary(clrModuleType.GetField("mTypeAttributeMaps", AllStatic)?.GetValue(null) as IDictionary,
                (key, val) => IsFromAssemblies(key, asmSet));
        });

        // 4. Additional ProtoCore / ProtoFFI static type/marshaler caches (using recursive generic/array Type check)
        TryRun("Evict additional ProtoCore static caches", () =>
        {
            var protoAsm = typeof(DLLFFIHandler).Assembly;

            var typeSystemType = protoAsm.GetType("ProtoCore.TypeSystem");
            RemoveMatchingDictionary(
                typeSystemType?.GetField("clrToDSTypeMap", AllStatic)?.GetValue(null) as IDictionary,
                (key, val) => IsFromAssemblies(key, asmSet) || IsFromAssemblies(val, asmSet));

            var marshalerType = protoAsm.GetType("ProtoFFI.CLRObjectMarshaler");
            RemoveMatchingDictionary(
                marshalerType?.GetField("mObjectMarshlers", AllStatic)?.GetValue(null) as IDictionary,
                (key, val) => IsFromAssemblies(key, asmSet) || IsFromAssemblies(val, asmSet));

            var graphicType = protoAsm.GetType("ProtoCore.Mirror.GraphicDataProvider");
            RemoveMatchingDictionary(
                graphicType?.GetField("mGraphicTypes", AllStatic)?.GetValue(null) as IDictionary,
                (key, val) => IsFromAssemblies(key, asmSet) || IsFromAssemblies(val, asmSet));
            RemoveMatchingDictionary(
                graphicType?.GetField("mDataProviders", AllStatic)?.GetValue(null) as IDictionary,
                (key, val) => IsFromAssemblies(key, asmSet) || IsFromAssemblies(val, asmSet));
        });

        // 5. ProtoFFI.ExtensionAppLoader (mAssemblies / mExtensionApps) & FFIExecutionManager.mSessions
        TryRun("Evict ExtensionAppLoader and FFIExecutionManager sessions", () =>
        {
            var protoAsm = typeof(DLLFFIHandler).Assembly;
            var execMgrType = protoAsm.GetType("ProtoFFI.FFIExecutionManager");
            var execMgr = execMgrType?.GetField("mSelf", AllStatic)?.GetValue(null)
                          ?? execMgrType?.GetProperty("Instance", AllStatic)?.GetValue(null);

            object? appLoader = execMgr is not null
                ? execMgrType?.GetField("mApploader", AllInstance)?.GetValue(execMgr)
                : null;

            if (appLoader is null)
            {
                var loaderType = protoAsm.GetType("ProtoFFI.ExtensionAppLoader");
                var lazyObj = loaderType?.GetField("lazy", AllStatic)?.GetValue(null);
                if (lazyObj is not null)
                {
                    var isCreated = lazyObj.GetType().GetProperty("IsValueCreated", AllInstance)?.GetValue(lazyObj) as bool? ?? false;
                    if (isCreated)
                    {
                        appLoader = lazyObj.GetType().GetProperty("Value", AllInstance)?.GetValue(lazyObj);
                    }
                }
            }

            if (appLoader is not null)
            {
                var loaderType = appLoader.GetType();
                RemoveMatchingDictionary(
                    loaderType.GetField("mAssemblies", AllInstance)?.GetValue(appLoader) as IDictionary,
                    (key, val) =>
                        (key is string ks && MatchesPath(ks, pathSet)) ||
                        (key is Assembly ka && asmSet.Contains(ka)) ||
                        (val is string vs && MatchesPath(vs, pathSet)) ||
                        (val is Assembly va && asmSet.Contains(va)) ||
                        IsFromAssemblies(key, asmSet) ||
                        IsFromAssemblies(val, asmSet));

                RemoveMatchingDictionary(
                    loaderType.GetField("mExtensionApps", AllInstance)?.GetValue(appLoader) as IDictionary,
                    (key, val) =>
                        (key is string ks && MatchesPath(ks, pathSet)) ||
                        (key is Assembly ka && asmSet.Contains(ka)) ||
                        (val is Assembly va && asmSet.Contains(va)) ||
                        IsFromAssemblies(key, asmSet) ||
                        IsFromAssemblies(val, asmSet) ||
                        (val is not null && asmSet.Contains(val.GetType().Assembly)));
            }

            if (execMgr is not null &&
                execMgrType?.GetField("mSessions", AllInstance)?.GetValue(execMgr) is IDictionary sessions)
            {
                foreach (DictionaryEntry entry in sessions)
                {
                    var session = entry.Value;
                    if (session is null)
                    {
                        continue;
                    }

                    if (session.GetType().GetField("extensionapps", AllInstance)?.GetValue(session) is IList extApps)
                    {
                        for (var i = extApps.Count - 1; i >= 0; i--)
                        {
                            var app = extApps[i];
                            if (app is not null && asmSet.Contains(app.GetType().Assembly))
                            {
                                extApps.RemoveAt(i);
                            }
                        }
                    }
                }
            }
        });
    }

    /// <summary>
    /// Evicts stale library entries, imported function groups, ProtoCore ClassTable definitions,
    /// and LibraryCustomizationServices cache entries for the given paths and assemblies.
    /// </summary>
    public void EvictLibraryServicesCaches(
        LibraryServices libraryServices,
        IReadOnlyCollection<string> shadowPaths,
        IReadOnlyCollection<Assembly> assemblies)
    {
        var pathSet = BuildPathMatchSet(shadowPaths);
        var asmNames = new HashSet<string>(
            assemblies.Select(a => a.GetName().Name ?? string.Empty).Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        var lsType = typeof(LibraryServices);

        TryRun("Evict LibraryServices.importedLibraries", () =>
        {
            if (lsType.GetField("importedLibraries", AllInstance)?.GetValue(libraryServices) is IList list)
            {
                RemoveMatchingStrings(list, pathSet);
            }
        });

        TryRun("Evict LibraryServices.packagedLibraries", () =>
        {
            if (lsType.GetField("packagedLibraries", AllInstance)?.GetValue(libraryServices) is IList list)
            {
                RemoveMatchingStrings(list, pathSet);
            }
        });

        TryRun("Evict LibraryServices.importedFunctionGroups", () =>
        {
            if (lsType.GetField("importedFunctionGroups", AllInstance)?.GetValue(libraryServices) is IDictionary dict)
            {
                RemoveMatchingDictionary(dict, (key, _) => key is string s && MatchesPath(s, pathSet));
            }
        });

        TryRun("Evict LibraryServices.LibraryManagementCore.ClassTable", () =>
        {
            var core = libraryServices.LibraryManagementCore;
            if (core?.ClassTable is null)
            {
                return;
            }

            var classTable = core.ClassTable;
            var classNodesField = classTable.GetType().GetField("classNodes", AllInstance);
            var symbolTableField = classTable.GetType().GetField("symbolTable", AllInstance);

            if (classNodesField?.GetValue(classTable) is not IList classNodes)
            {
                return;
            }

            var evictedClassNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var evictedIds = new HashSet<int>();

            for (var i = 0; i < classNodes.Count; i++)
            {
                var cn = classNodes[i];
                if (cn is null)
                {
                    continue;
                }

                var externLib = cn.GetType().GetProperty("ExternLib", AllInstance)?.GetValue(cn) as string;
                var name = cn.GetType().GetProperty("Name", AllInstance)?.GetValue(cn) as string;
                if (!string.IsNullOrWhiteSpace(externLib) && MatchesPath(externLib, pathSet))
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        evictedClassNames.Add(name);
                    }

                    evictedIds.Add(i);
                    // Preserve ClassTable index stability by neutralizing the stale node's name and ExternLib
                    // rather than shifting subsequent ClassTable indices used by unrelated built-in types.
                    SetBackingFieldOrProperty(cn, "ExternLib", string.Empty);
                    SetBackingFieldOrProperty(cn, "Name", $"__dynaddin_evicted_{Guid.NewGuid():N}");
                }
            }

            // Remove evicted class symbols from ClassTable.symbolTable (ProtoCore.Namespace.SymbolTable).
            var nsSymbolTable = symbolTableField?.GetValue(classTable);
            if (nsSymbolTable is not null && evictedClassNames.Count > 0)
            {
                var innerDict = nsSymbolTable.GetType().GetField("symbolTable", AllInstance)?.GetValue(nsSymbolTable) as IDictionary;
                if (innerDict is not null)
                {
                    var keysToRemove = new List<object>();
                    foreach (DictionaryEntry entry in innerDict)
                    {
                        if (entry.Key is string keyStr &&
                            evictedClassNames.Any(cn =>
                                string.Equals(keyStr, cn, StringComparison.OrdinalIgnoreCase) ||
                                keyStr.EndsWith("." + cn, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(keyStr, cn.Split('.').Last(), StringComparison.OrdinalIgnoreCase)))
                        {
                            if (entry.Value is IList listVal)
                            {
                                RemoveMatchingSymbols(listVal, evictedClassNames);
                            }
                            else if (entry.Value is IEnumerable enumVal)
                            {
                                var removeMethod = entry.Value.GetType().GetMethod("Remove", AllInstance);
                                var toRemove = new List<object>();
                                foreach (var sym in enumVal)
                                {
                                    var fullName = sym?.GetType().GetProperty("FullName", AllInstance)?.GetValue(sym) as string
                                                   ?? sym?.ToString();
                                    if (fullName is not null && evictedClassNames.Contains(fullName))
                                    {
                                        toRemove.Add(sym!);
                                    }
                                }

                                foreach (var sym in toRemove)
                                {
                                    removeMethod?.Invoke(entry.Value, [sym]);
                                }

                                if (entry.Value is ICollection col && col.Count == 0)
                                {
                                    keysToRemove.Add(entry.Key);
                                }
                            }
                        }
                    }

                    foreach (var k in keysToRemove)
                    {
                        innerDict.Remove(k);
                    }
                }
            }

            // Also evict any top-level procedures in CodeBlockList[0].procedureTable belonging to the evicted lib.
            if (core.CodeBlockList is { Count: > 0 })
            {
                var procTable = core.CodeBlockList[0].procedureTable;
                var procs = procTable?.Procedures;
                if (procs is not null)
                {
                    for (var i = 0; i < procs.Count; i++)
                    {
                        var proc = procs[i];
                        var isImported = proc.GetType().GetProperty("IsImported", AllInstance)?.GetValue(proc) as bool? ?? false;
                        if (!isImported)
                        {
                            continue;
                        }

                        var classScope = proc.ClassID;
                        if (evictedIds.Contains(classScope))
                        {
                            SetBackingFieldOrProperty(proc, "Name", $"__dynaddin_evicted_proc_{Guid.NewGuid():N}");
                        }
                    }
                }
            }

            if (evictedClassNames.Count > 0)
            {
                _logInfo($"Evicted {evictedClassNames.Count} ClassTable definition(s).");
            }
        });

        // Clear LibraryCustomizationServices static triedPaths and cache so *_DynamoCustomization.xml reloads.
        TryRun("Evict LibraryCustomizationServices caches", () =>
        {
            var customType = typeof(LibraryServices).Assembly.GetType("Dynamo.Engine.LibraryCustomizationServices");
            if (customType is null)
            {
                return;
            }

            RemoveMatchingDictionary(customType.GetField("triedPaths", AllStatic)?.GetValue(null) as IDictionary,
                (key, _) => key is string s && (MatchesPath(s, pathSet) || asmNames.Any(n => s.Contains(n, StringComparison.OrdinalIgnoreCase))));
            RemoveMatchingDictionary(customType.GetField("cache", AllStatic)?.GetValue(null) as IDictionary,
                (key, _) => key is string s && (MatchesPath(s, pathSet) || asmNames.Any(n => s.Contains(n, StringComparison.OrdinalIgnoreCase))));
        });

        // Clear DocumentationServices and XmlDocumentationExtensions caches so XML doc tooltips reload.
        TryRun("Evict DocumentationServices and XmlDocumentationExtensions caches", () =>
        {
            var dynAsm = typeof(LibraryServices).Assembly;
            var docSvcType = dynAsm.GetType("Dynamo.Engine.DocumentationServices");
            if (docSvcType is not null)
            {
                RemoveMatchingDictionary(docSvcType.GetField("_triedPaths", AllStatic)?.GetValue(null) as IDictionary,
                    (key, _) => key is string s && (MatchesPath(s, pathSet) || asmNames.Any(n => s.Contains(n, StringComparison.OrdinalIgnoreCase))));
                RemoveMatchingDictionary(docSvcType.GetField("_cached", AllStatic)?.GetValue(null) as IDictionary,
                    (key, _) => key is string s && (MatchesPath(s, pathSet) || asmNames.Any(n => s.Contains(n, StringComparison.OrdinalIgnoreCase))));
            }

            var xmlDocType = dynAsm.GetType("Dynamo.Engine.XmlDocumentationExtensions");
            if (xmlDocType is not null)
            {
                RemoveMatchingDictionary(xmlDocType.GetField("documentNodes", AllStatic)?.GetValue(null) as IDictionary,
                    (key, _) => key is string s && (MatchesPath(s, pathSet) || asmNames.Any(n => s.Contains(n, StringComparison.OrdinalIgnoreCase))));
            }
        });
    }

    /// <summary>
    /// Updates <c>LibraryServices.importedLibraries</c> and <c>importedFunctionGroups</c> keys in place
    /// during a Fast Reload so the new shadow path replaces the old one cleanly.
    /// </summary>
    public void RemapLibraryServicesPaths(
        LibraryServices libraryServices,
        IReadOnlyDictionary<string, string> oldToNewShadowPath)
    {
        if (oldToNewShadowPath.Count == 0)
        {
            return;
        }

        var lsType = typeof(LibraryServices);

        TryRun("Remap LibraryServices.importedLibraries", () =>
        {
            if (lsType.GetField("importedLibraries", AllInstance)?.GetValue(libraryServices) is IList list)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i] is string current && oldToNewShadowPath.TryGetValue(NormalizePath(current), out var next))
                    {
                        list[i] = next;
                    }
                }
            }
        });

        TryRun("Remap LibraryServices.importedFunctionGroups", () =>
        {
            if (lsType.GetField("importedFunctionGroups", AllInstance)?.GetValue(libraryServices) is IDictionary dict)
            {
                var replacements = new List<(object OldKey, string NewKey, object? Value)>();
                foreach (DictionaryEntry entry in dict)
                {
                    if (entry.Key is string keyStr && oldToNewShadowPath.TryGetValue(NormalizePath(keyStr), out var next))
                    {
                        replacements.Add((entry.Key, next, entry.Value));
                    }
                }

                foreach (var (oldKey, newKey, value) in replacements)
                {
                    dict.Remove(oldKey);
                    dict[newKey] = value;
                }
            }
        });
    }

    /// <summary>
    /// Removes all search entries originating from the given shadow paths or assemblies.
    /// Raises <c>EntryRemoved</c> on <see cref="NodeSearchModel"/> automatically.
    /// </summary>
    public int EvictSearchModelEntries(
        NodeSearchModel searchModel,
        IReadOnlyCollection<string> shadowPaths,
        IReadOnlyCollection<Assembly> assemblies)
    {
        var pathSet = BuildPathMatchSet(shadowPaths);
        var asmNames = new HashSet<string>(
            assemblies.Select(a => a.GetName().Name ?? string.Empty).Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var removed = 0;
        TryRun("Evict NodeSearchModel entries", () =>
        {
            var removeMethod = searchModel.GetType().BaseType?.BaseType?.GetMethod(
                "Remove",
                AllInstance,
                binder: null,
                types: [typeof(Func<NodeSearchElement, bool>)],
                modifiers: null);

            if (removeMethod is not null)
            {
                Func<NodeSearchElement, bool> predicate = entry => EntryMatches(entry, pathSet, asmNames);
                removed = removeMethod.Invoke(searchModel, [predicate]) is int count ? count : 0;
            }

            if (removed > 0)
            {
                _logInfo($"Removed {removed} entry/entries from NodeSearchModel.");
            }
        });
        return removed;
    }

    /// <summary>
    /// Evicts NodeModel loader, NodeFactory, AlsoKnownAs, and NodeViewCustomizationLibrary entries
    /// belonging to <paramref name="assemblies"/>.
    /// </summary>
    public void EvictNodeModelCaches(
        DynamoModel model,
        object? customizationLib,
        IReadOnlyCollection<Assembly> assemblies)
    {
        var asmSet = new HashSet<Assembly>(assemblies);
        var asmNames = new HashSet<string>(
            assemblies.Select(a => a.GetName().Name ?? string.Empty).Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        TryRun("Evict NodeModelAssemblyLoader", () =>
        {
            var loader = model.Loader;
            if (loader is null)
            {
                return;
            }

            if (loader.GetType().GetField("loadedAssemblies", AllInstance)?.GetValue(loader) is IEnumerable loadedSet)
            {
                var removeMethod = loadedSet.GetType().GetMethod("Remove", AllInstance);
                var toRemove = loadedSet.Cast<object>().Where(o => o is Assembly a && asmSet.Contains(a)).ToList();
                foreach (var item in toRemove)
                {
                    removeMethod?.Invoke(loadedSet, [item]);
                }
            }

            if (loader.GetType().GetField("LoadedAssemblyNames", AllInstance)?.GetValue(loader) is IEnumerable nameSet)
            {
                var removeMethod = nameSet.GetType().GetMethod("Remove", AllInstance);
                var toRemove = nameSet.Cast<object>()
                    .Where(o => o is string s && asmNames.Any(n => s.StartsWith(n + ",", StringComparison.OrdinalIgnoreCase) || string.Equals(s, n, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                foreach (var item in toRemove)
                {
                    removeMethod?.Invoke(nameSet, [item]);
                }
            }
        });

        TryRun("Evict NodeFactory", () =>
        {
            var factory = model.NodeFactory;
            if (factory is null)
            {
                return;
            }

            var ft = typeof(NodeFactory);
            RemoveMatchingDictionary(ft.GetField("nodeFactories", AllInstance)?.GetValue(factory) as IDictionary,
                (key, _) => IsFromAssemblies(key, asmSet));
            RemoveMatchingDictionary(ft.GetField("nodeLoaders", AllInstance)?.GetValue(factory) as IDictionary,
                (key, _) => IsFromAssemblies(key, asmSet));
            RemoveMatchingDictionary(ft.GetField("alsoKnownAsMappings", AllInstance)?.GetValue(factory) as IDictionary,
                (_, val) => IsFromAssemblies(val, asmSet));
        });

        if (customizationLib is not null)
        {
            TryRun("Evict NodeViewCustomizationLibrary", () =>
            {
                RemoveMatchingDictionary(
                    customizationLib.GetType().GetField("lookupDict", AllInstance)?.GetValue(customizationLib) as IDictionary,
                    (key, val) => IsFromAssemblies(key, asmSet));
            });
        }

        TryRun("Evict MigrationManager", () =>
        {
            var mm = model.MigrationManager;
            if (mm is null)
            {
                return;
            }

            var mmType = mm.GetType();
            if (mmType.GetProperty("MigrationTargets", AllInstance)?.GetValue(mm) is IList targets)
            {
                for (var i = targets.Count - 1; i >= 0; i--)
                {
                    var item = targets[i];
                    if (item is Type t && asmSet.Contains(t.Assembly))
                    {
                        targets.RemoveAt(i);
                    }
                    else if (item is not null && asmSet.Contains(item.GetType().Assembly))
                    {
                        targets.RemoveAt(i);
                    }
                }
            }

            RemoveMatchingDictionary(
                mmType.GetField("nodeMigrationLookup", AllInstance)?.GetValue(mm) as IDictionary,
                (key, val) =>
                    IsFromAssemblies(key, asmSet) ||
                    IsFromAssemblies(val, asmSet) ||
                    (val is not null && asmSet.Contains(val.GetType().Assembly)));
        });
    }

    /// <summary>
    /// Calls Dynamo's internal <c>LibraryServices.ImportLibrary(string, bool)</c> method.
    /// </summary>
    public void ImportZeroTouchLibrary(LibraryServices libraryServices, string shadowDllPath)
    {
        var method = typeof(LibraryServices).GetMethod(
            "ImportLibrary",
            AllInstance,
            binder: null,
            types: [typeof(string), typeof(bool)],
            modifiers: null)
            ?? throw new MissingMethodException("Dynamo.Engine.LibraryServices.ImportLibrary(string, bool) was not found.");

        method.Invoke(libraryServices, [shadowDllPath, true]);
    }

    /// <summary>
    /// Registers NodeModel types and optional <c>INodeViewCustomization&lt;T&gt;</c> implementations from <paramref name="assembly"/>.
    /// </summary>
    public void LoadNodeModelAssembly(
        DynamoModel model,
        object? customizationLib,
        Assembly assembly)
    {
        TryRun($"Load NodeModel assembly '{assembly.GetName().Name}'", () =>
        {
            var loadNodeLib = typeof(DynamoModel).GetMethod(
                "LoadNodeLibrary",
                AllInstance,
                binder: null,
                types: [typeof(Assembly), typeof(bool)],
                modifiers: null);

            if (loadNodeLib is null)
            {
                throw new MissingMethodException("Dynamo.Models.DynamoModel.LoadNodeLibrary(Assembly, bool) was not found.");
            }

            // suppressZeroTouchLibraryLoad = true because ZeroTouch is imported explicitly via ImportLibrary.
            loadNodeLib.Invoke(model, [assembly, true]);
        });

        if (customizationLib is not null)
        {
            TryRun($"Load NodeViewCustomizations from '{assembly.GetName().Name}'", () =>
            {
                var loaderMethod = typeof(NodeModelAssemblyLoader).GetMethod("GetCustomizationTypesUsingReflection", AllStatic);
                if (loaderMethod?.Invoke(null, [assembly]) is not IEnumerable customTypes)
                {
                    return;
                }

                var custLibType = customizationLib.GetType();
                var addMethod = custLibType.GetMethods(AllInstance)
                    .FirstOrDefault(m => m.Name == "Add" && m.GetParameters().Length == 1);

                var helperType = custLibType.Assembly.GetType("Dynamo.Wpf.NodeViewCustomizations");

                foreach (Type t in customTypes)
                {
                    if (t.IsAbstract || t.GetConstructor(Type.EmptyTypes) is null)
                    {
                        continue;
                    }

                    var instance = Activator.CreateInstance(t);
                    if (instance is null)
                    {
                        continue;
                    }

                    if (helperType is not null && addMethod is not null)
                    {
                        var readMethod = helperType.GetMethod("Load", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (readMethod is not null)
                        {
                            var wrapped = readMethod.Invoke(null, [instance]);
                            addMethod.Invoke(customizationLib, [wrapped]);
                        }
                    }
                }
            });
        }
    }

    /// <summary>
    /// Refreshes Dynamo's WebView2 library sidebar if loaded.
    /// </summary>
    public void RefreshLibrarySidebarUi(object? viewExtensionManager)
    {
        if (viewExtensionManager is null)
        {
            return;
        }

        TryRun("Refresh LibraryViewController", () =>
        {
            var viewExtsProp = viewExtensionManager.GetType().GetProperty("ViewExtensions", AllInstance);
            if (viewExtsProp?.GetValue(viewExtensionManager) is not IEnumerable viewExts)
            {
                return;
            }

            foreach (var ext in viewExts)
            {
                if (ext is null)
                {
                    continue;
                }

                var extType = ext.GetType();
                if (!extType.Name.Contains("LibraryViewExtension", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var field in extType.GetFields(AllInstance))
                {
                    var val = field.GetValue(ext);
                    if (val is null || !val.GetType().Name.Contains("LibraryViewController", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var browserField = val.GetType().GetField("browser", AllInstance);
                    var browser = browserField?.GetValue(val);
                    var refreshMethod = val.GetType().GetMethod("RefreshLibraryView", AllInstance);
                    if (refreshMethod is not null && browser is not null)
                    {
                        refreshMethod.Invoke(val, [browser]);
                        _logInfo("Refreshed LibraryViewController sidebar.");
                        return;
                    }
                }
            }
        });
    }

    /// <summary>
    /// Extracts Dynamo's internal <c>NodeViewCustomizationLibrary</c> from <c>DynamoView</c>.
    /// </summary>
    public static object? GetNodeViewCustomizationLibrary(object? dynamoView)
    {
        return dynamoView?.GetType()
            .GetField("nodeViewCustomizationLibrary", AllInstance)
            ?.GetValue(dynamoView);
    }

    /// <summary>
    /// Extracts Dynamo's internal <c>ViewExtensionManager</c> from <c>DynamoView</c>.
    /// </summary>
    public static object? GetViewExtensionManager(object? dynamoView)
    {
        return dynamoView?.GetType()
            .GetField("viewExtensionManager", AllInstance)
            ?.GetValue(dynamoView);
    }

    /// <summary>
    /// Checks whether the given workspace currently contains any node originating from <paramref name="assemblies"/>.
    /// </summary>
    public static bool WorkspaceUsesAssemblies(WorkspaceModel? workspace, IReadOnlyCollection<Assembly> assemblies)
    {
        if (workspace is null || assemblies.Count == 0)
        {
            return false;
        }

        var asmSet = new HashSet<Assembly>(assemblies);
        var asmNames = new HashSet<string>(
            assemblies.Select(a => a.GetName().Name ?? string.Empty).Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        foreach (var node in workspace.Nodes)
        {
            if (asmSet.Contains(node.GetType().Assembly))
            {
                return true;
            }

            if (node is Dynamo.Graph.Nodes.ZeroTouch.DSFunctionBase dsFunc)
            {
                var asmName = typeof(Dynamo.Graph.Nodes.ZeroTouch.DSFunctionBase)
                    .GetMethod("GetNameOfAssemblyReferencedByNode", AllInstance)
                    ?.Invoke(dsFunc, null) as AssemblyName;

                if (asmName?.Name is not null && asmNames.Contains(asmName.Name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Serializes the active workspace to JSON in memory without modifying files on disk.
    /// </summary>
    public WorkspaceSnapshot? SnapshotWorkspace(WorkspaceViewModel workspaceViewModel, EngineController engineController)
    {
        try
        {
            var method = typeof(WorkspaceViewModel).GetMethod(
                "GetJsonRepresentation",
                AllInstance,
                binder: null,
                types: [typeof(EngineController)],
                modifiers: null);

            var jObj = method?.Invoke(workspaceViewModel, [engineController]);
            var json = jObj?.ToString();
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return new WorkspaceSnapshot(
                json,
                workspaceViewModel.Model.FileName ?? string.Empty,
                workspaceViewModel.Model.HasUnsavedChanges);
        }
        catch (Exception ex)
        {
            _logError("Failed to snapshot active workspace to JSON.", ex);
            return null;
        }
    }

    /// <summary>
    /// Restores a previously snapshotted workspace JSON while preserving its file path and dirty flag.
    /// </summary>
    public void RestoreWorkspace(DynamoModel model, WorkspaceSnapshot snapshot)
    {
        TryRun("Restore workspace from JSON snapshot", () =>
        {
            model.OpenFileFromJson(snapshot.Json, forceManualExecutionMode: true);
            if (model.CurrentWorkspace is not null)
            {
                if (!string.IsNullOrWhiteSpace(snapshot.FileName))
                {
                    model.CurrentWorkspace.FileName = snapshot.FileName;
                }

                model.CurrentWorkspace.HasUnsavedChanges = snapshot.HasUnsavedChanges;
            }
        });
    }

    /// <summary>
    /// Instantiates and registers <see cref="IViewExtension"/> implementations from <paramref name="assemblies"/>.
    /// </summary>
    public List<IViewExtension> LoadViewExtensions(
        object? vem,
        ViewStartupParams startupParams,
        ViewLoadedParams loadedParams,
        IReadOnlyCollection<Assembly> assemblies)
    {
        var loaded = new List<IViewExtension>();
        if (vem is null)
        {
            return loaded;
        }

        var addMethod = vem.GetType().GetMethod("Add", AllInstance, null, [typeof(IViewExtension)], null);

        foreach (var asm in assemblies)
        {
            foreach (var type in Core.Loading.ApiSignatureHasher.GetLoadableTypes(asm))
            {
                if (type.IsAbstract || !typeof(IViewExtension).IsAssignableFrom(type))
                {
                    continue;
                }

                if (type.GetConstructor(Type.EmptyTypes) is null)
                {
                    continue;
                }

                TryRun($"Load ViewExtension '{type.FullName}'", () =>
                {
                    if (Activator.CreateInstance(type) is not IViewExtension ext)
                    {
                        return;
                    }

                    addMethod?.Invoke(vem, [ext]);
                    ext.Startup(startupParams);
                    ext.Loaded(loadedParams);
                    loaded.Add(ext);
                    _logInfo($"Loaded ViewExtension '{ext.Name}'.");
                });
            }
        }

        return loaded;
    }

    /// <summary>
    /// Unloads and disposes previously loaded <see cref="IViewExtension"/> instances.
    /// </summary>
    public void UnloadViewExtensions(object? vem, IEnumerable<IViewExtension> extensions)
    {
        var removeMethod = vem?.GetType().GetMethod("Remove", AllInstance, null, [typeof(IViewExtension)], null);

        foreach (var ext in extensions)
        {
            TryRun($"Unload ViewExtension '{ext.Name}'", () =>
            {
                removeMethod?.Invoke(vem, [ext]);
                ext.Shutdown();
                ext.Dispose();
                _logInfo($"Unloaded ViewExtension '{ext.Name}'.");
            });
        }
    }

    private void TryRun(string stepName, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logError($"Reflection bridge step failed: {stepName}.", ex);
        }
    }

    private static HashSet<string> BuildPathMatchSet(IReadOnlyCollection<string> paths)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p))
            {
                continue;
            }

            set.Add(NormalizePath(p));
            var fileName = Path.GetFileName(p);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                set.Add(fileName);
            }
        }

        return set;
    }

    private static bool MatchesPath(string candidate, HashSet<string> matchSet)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var normalized = NormalizePath(candidate);
        if (matchSet.Contains(normalized))
        {
            return true;
        }

        var fileName = Path.GetFileName(normalized);
        return !string.IsNullOrWhiteSpace(fileName) && matchSet.Contains(fileName);
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return path.Trim();
        }
    }

    private static bool IsFromAssemblies(object? candidate, HashSet<Assembly> asmSet)
    {
        return candidate is Type t && IsTypeFromAssemblies(t, asmSet);
    }

    private static bool IsTypeFromAssemblies(Type? type, HashSet<Assembly> asmSet)
    {
        if (type is null)
        {
            return false;
        }

        if (asmSet.Contains(type.Assembly))
        {
            return true;
        }

        if (type.HasElementType && IsTypeFromAssemblies(type.GetElementType(), asmSet))
        {
            return true;
        }

        if (type.IsGenericType)
        {
            foreach (var arg in type.GetGenericArguments())
            {
                if (IsTypeFromAssemblies(arg, asmSet))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsClrModuleTypeFromAssemblies(object? candidate, HashSet<Assembly> asmSet)
    {
        if (candidate is null)
        {
            return false;
        }

        var clrType = candidate.GetType().GetProperty("CLRType", AllInstance)?.GetValue(candidate) as Type;
        return IsTypeFromAssemblies(clrType, asmSet);
    }

    private static void RemoveMatchingModuleEntries(IDictionary dict, HashSet<Assembly> asmSet, HashSet<string> pathSet)
    {
        RemoveMatchingDictionary(dict, (key, val) =>
        {
            if (key is string ks && MatchesPath(ks, pathSet))
            {
                return true;
            }

            if (val is not null)
            {
                var asm = val.GetType().GetProperty("Assembly", AllInstance)?.GetValue(val) as Assembly;
                if (asm is not null && asmSet.Contains(asm))
                {
                    return true;
                }
            }

            return false;
        });
    }

    private static void RemoveMatchingDictionary(IDictionary? dict, Func<object, object?, bool> predicate)
    {
        if (dict is null)
        {
            return;
        }

        var keysToRemove = new List<object>();
        foreach (DictionaryEntry entry in dict)
        {
            if (predicate(entry.Key, entry.Value))
            {
                keysToRemove.Add(entry.Key);
            }
        }

        foreach (var key in keysToRemove)
        {
            dict.Remove(key);
        }
    }

    private static void RemoveMatchingStrings(IList list, HashSet<string> pathSet)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i] is string s && MatchesPath(s, pathSet))
            {
                list.RemoveAt(i);
            }
        }
    }

    private static void RemoveMatchingSymbols(IList list, HashSet<string> evictedClassNames)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var fullName = list[i]?.GetType().GetProperty("FullName", AllInstance)?.GetValue(list[i]) as string;
            if (fullName is not null && evictedClassNames.Contains(fullName))
            {
                list.RemoveAt(i);
            }
        }
    }

    private static void SetBackingFieldOrProperty(object target, string propertyName, object? value)
    {
        var type = target.GetType();
        var prop = type.GetProperty(propertyName, AllInstance);
        if (prop is not null && prop.CanWrite)
        {
            var setter = prop.GetSetMethod(nonPublic: true);
            if (setter is not null)
            {
                setter.Invoke(target, [value]);
                return;
            }
        }

        var field = type.GetField($"<{propertyName}>k__BackingField", AllInstance);
        field?.SetValue(target, value);
    }

    private static bool EntryMatches(NodeSearchElement entry, HashSet<string> pathSet, HashSet<string> asmNames)
    {
        if (entry is ZeroTouchSearchElement zt)
        {
            var fd = zt.GetType().GetField("functionDescriptor", AllInstance)?.GetValue(zt) as FunctionDescriptor
                     ?? zt.GetType().GetProperty("Descriptor", AllInstance)?.GetValue(zt) as FunctionDescriptor;
            var asmPath = fd?.Assembly;
            if (!string.IsNullOrWhiteSpace(asmPath) && MatchesPath(asmPath, pathSet))
            {
                return true;
            }
        }

        var assemblyProp = entry.GetType().GetProperty("Assembly", AllInstance)?.GetValue(entry) as string;
        if (!string.IsNullOrWhiteSpace(assemblyProp))
        {
            if (MatchesPath(assemblyProp, pathSet))
            {
                return true;
            }

            if (asmNames.Any(n => string.Equals(n, Path.GetFileNameWithoutExtension(assemblyProp), StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        var creationName = entry.CreationName;
        if (!string.IsNullOrWhiteSpace(creationName))
        {
            foreach (var name in asmNames)
            {
                if (creationName.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
