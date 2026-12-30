using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace DynAddinManager.Tests;

internal static class TestAssemblyCompiler
{
    public static string CompileDll(string outputPath, string assemblyName, string sourceCode, IEnumerable<string>? extraReferencePaths = null)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);
        var references = BuildReferences(extraReferencePaths);

        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Debug));

        var pdbPath = Path.ChangeExtension(outputPath, ".pdb");
        using var dllStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var pdbStream = new FileStream(pdbPath, FileMode.Create, FileAccess.Write, FileShare.None);

        var emitResult = compilation.Emit(
            dllStream,
            pdbStream,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));

        if (!emitResult.Success)
        {
            var diagnostics = string.Join(Environment.NewLine, emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            throw new InvalidOperationException($"Failed to compile test assembly '{assemblyName}':{Environment.NewLine}{diagnostics}");
        }

        return outputPath;
    }

    private static List<MetadataReference> BuildReferences(IEnumerable<string>? extraReferencePaths)
    {
        var refs = new List<MetadataReference>();
        var trustedAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrWhiteSpace(trustedAssemblies))
        {
            foreach (var path in trustedAssemblies.Split(Path.PathSeparator))
            {
                if (File.Exists(path))
                {
                    refs.Add(MetadataReference.CreateFromFile(path));
                }
            }
        }

        if (extraReferencePaths is not null)
        {
            foreach (var path in extraReferencePaths)
            {
                if (File.Exists(path))
                {
                    refs.Add(MetadataReference.CreateFromFile(path));
                }
            }
        }

        return refs;
    }
}
