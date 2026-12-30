using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace DynAddinManager.Core.Loading;

/// <summary>
/// Summary of public API shape and Dynamo-relevant extension roles across one or more assemblies.
/// </summary>
public sealed record ApiSignatureResult(
    string Hash,
    bool HasNodeModels,
    bool HasViewExtensions,
    bool HasExtensions,
    bool HasNodeViewCustomizations);

/// <summary>
/// Computes a deterministic SHA-256 signature of an assembly set's public API surface so the orchestrator
/// can distinguish body-only edits (Fast Reload) from structural/API changes (Full Reload).
/// </summary>
public static class ApiSignatureHasher
{
    private const string NodeModelBaseTypeName = "Dynamo.Graph.Nodes.NodeModel";
    private const string ViewExtensionInterfaceName = "Dynamo.Wpf.Extensions.IViewExtension";
    private const string ExtensionInterfaceName = "Dynamo.Extensions.IExtension";
    private const string NodeViewCustomizationGenericName = "Dynamo.Wpf.INodeViewCustomization`1";

    /// <summary>
    /// Computes the API signature hash and role flags across the given assemblies.
    /// </summary>
    public static ApiSignatureResult Compute(IEnumerable<Assembly> assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);

        var sb = new StringBuilder(1024);
        var hasNodeModels = false;
        var hasViewExtensions = false;
        var hasExtensions = false;
        var hasCustomizations = false;

        foreach (var asm in assemblies.OrderBy(a => a.GetName().Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append("ASM:").Append(asm.GetName().Name).Append('\n');

            var types = GetLoadableTypes(asm)
                .Where(t => t.IsPublic || t.IsNestedPublic)
                .OrderBy(t => t.FullName, StringComparer.Ordinal);

            foreach (var type in types)
            {
                if (InheritsFromTypeName(type, NodeModelBaseTypeName) && !type.IsAbstract)
                {
                    hasNodeModels = true;
                }

                if (ImplementsInterfaceName(type, ViewExtensionInterfaceName) && !type.IsAbstract)
                {
                    hasViewExtensions = true;
                }

                if (ImplementsInterfaceName(type, ExtensionInterfaceName) && !type.IsAbstract)
                {
                    hasExtensions = true;
                }

                if (ImplementsGenericInterfaceName(type, NodeViewCustomizationGenericName) && !type.IsAbstract)
                {
                    hasCustomizations = true;
                }

                sb.Append("T:").Append(type.FullName)
                    .Append("|B:").Append(type.BaseType?.FullName ?? "-")
                    .Append("|A:").Append(FormatDynamoTypeAttributes(type))
                    .Append('\n');

                foreach (var iface in type.GetInterfaces().OrderBy(i => i.FullName, StringComparer.Ordinal))
                {
                    sb.Append("  I:").Append(iface.FullName).Append('\n');
                }

                foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                             .OrderBy(FormatMethodKey, StringComparer.Ordinal))
                {
                    sb.Append("  C:").Append(FormatMethodKey(ctor)).Append('\n');
                }

                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                             .OrderBy(FormatMethodKey, StringComparer.Ordinal))
                {
                    sb.Append("  M:").Append(method.IsStatic ? "S:" : "I:")
                        .Append(FormatType(method.ReturnType)).Append(' ')
                        .Append(FormatMethodKey(method))
                        .Append("|A:").Append(FormatDynamoMemberAttributes(method))
                        .Append('\n');
                }

                foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                             .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    sb.Append("  P:").Append(FormatType(prop.PropertyType)).Append(' ').Append(prop.Name)
                        .Append("|G:").Append(prop.GetMethod?.IsPublic == true)
                        .Append("|S:").Append(prop.SetMethod?.IsPublic == true)
                        .Append("|A:").Append(FormatDynamoMemberAttributes(prop))
                        .Append('\n');
                }

                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                             .OrderBy(f => f.Name, StringComparer.Ordinal))
                {
                    sb.Append("  F:").Append(field.IsStatic ? "S:" : "I:")
                        .Append(FormatType(field.FieldType)).Append(' ').Append(field.Name)
                        .Append(field.IsLiteral ? $"={field.GetRawConstantValue()}" : string.Empty)
                        .Append('\n');
                }
            }
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        return new ApiSignatureResult(hash, hasNodeModels, hasViewExtensions, hasExtensions, hasCustomizations);
    }

    /// <summary>Returns all loadable types from an assembly even if a subset cannot resolve optional host types.</summary>
    public static Type[] GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
        }
    }

    /// <summary>Returns true if <paramref name="type"/> derives from a base class matching <paramref name="baseFullName"/>.</summary>
    public static bool InheritsFromTypeName(Type type, string baseFullName)
    {
        var current = type.BaseType;
        while (current is not null)
        {
            if (string.Equals(current.FullName, baseFullName, StringComparison.Ordinal))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    /// <summary>Returns true if <paramref name="type"/> implements an interface matching <paramref name="interfaceFullName"/>.</summary>
    public static bool ImplementsInterfaceName(Type type, string interfaceFullName)
    {
        return type.GetInterfaces().Any(i => string.Equals(i.FullName, interfaceFullName, StringComparison.Ordinal));
    }

    /// <summary>Returns true if <paramref name="type"/> implements a generic interface matching <paramref name="genericFullName"/>.</summary>
    public static bool ImplementsGenericInterfaceName(Type type, string genericFullName)
    {
        return type.GetInterfaces().Any(i =>
            i.IsGenericType &&
            string.Equals(i.GetGenericTypeDefinition().FullName, genericFullName, StringComparison.Ordinal));
    }

    private static string FormatMethodKey(MethodBase method)
    {
        var parameters = method.GetParameters()
            .Select(p =>
            {
                var defaultVal = p.HasDefaultValue ? $"={p.DefaultValue ?? "null"}" : string.Empty;
                return $"{FormatType(p.ParameterType)} {p.Name}{defaultVal}";
            });
        return $"{method.Name}({string.Join(",", parameters)})";
    }

    private static string FormatType(Type type)
    {
        if (type.IsGenericType)
        {
            var args = string.Join(",", type.GetGenericArguments().Select(FormatType));
            return $"{type.GetGenericTypeDefinition().FullName}<{args}>";
        }

        return type.FullName ?? type.Name;
    }

    private static string FormatDynamoTypeAttributes(Type type)
    {
        return FormatCustomAttributes(type.CustomAttributes);
    }

    private static string FormatDynamoMemberAttributes(MemberInfo member)
    {
        return FormatCustomAttributes(member.CustomAttributes);
    }

    private static string FormatCustomAttributes(IEnumerable<CustomAttributeData> attrs)
    {
        var relevant = attrs
            .Where(a =>
            {
                var n = a.AttributeType.Name;
                return n.Contains("IsVisibleInDynamoLibrary", StringComparison.Ordinal) ||
                       n.Contains("SupressImportIntoVM", StringComparison.Ordinal) ||
                       n.Contains("MultiReturn", StringComparison.Ordinal) ||
                       n.Contains("DefaultArgument", StringComparison.Ordinal) ||
                       n.Contains("NodeCategory", StringComparison.Ordinal) ||
                       n.Contains("NodeName", StringComparison.Ordinal) ||
                       n.Contains("NodeDescription", StringComparison.Ordinal) ||
                       n.Contains("CanUpdatePeriodically", StringComparison.Ordinal) ||
                       n.Contains("IsDesignScriptCompatible", StringComparison.Ordinal);
            })
            .Select(a =>
            {
                var ctorArgs = string.Join(",", a.ConstructorArguments.Select(arg => arg.Value?.ToString() ?? "null"));
                return $"{a.AttributeType.Name}({ctorArgs})";
            })
            .OrderBy(s => s, StringComparer.Ordinal);

        return string.Join(";", relevant);
    }
}
