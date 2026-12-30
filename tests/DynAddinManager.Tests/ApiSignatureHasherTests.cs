using System.Runtime.CompilerServices;
using DynAddinManager.Core.Loading;
using Xunit;

namespace DynAddinManager.Tests;

public sealed class ApiSignatureHasherTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "DynAddinManagerSig_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void BodyOnlyEdit_ProducesIdenticalHash_SignatureChange_ProducesDifferentHash()
    {
        var v1 = Path.Combine(_tempRoot, "v1", "SigSample.dll");
        var v2 = Path.Combine(_tempRoot, "v2", "SigSample.dll");
        var v3 = Path.Combine(_tempRoot, "v3", "SigSample.dll");

        TestAssemblyCompiler.CompileDll(v1, "SigSample", """
            namespace SigSample;
            public static class Calc
            {
                public static int Compute(int x) => x + 1;
            }
            """);

        TestAssemblyCompiler.CompileDll(v2, "SigSample", """
            namespace SigSample;
            public static class Calc
            {
                public static int Compute(int x) => x * 42;
            }
            """);

        TestAssemblyCompiler.CompileDll(v3, "SigSample", """
            namespace SigSample;
            public static class Calc
            {
                public static int Compute(int x) => x * 42;
                public static int Extra(int x) => x - 1;
            }
            """);

        var h1 = ComputeHashInCollectibleAlc(v1);
        var h2 = ComputeHashInCollectibleAlc(v2);
        var h3 = ComputeHashInCollectibleAlc(v3);

        Assert.Equal(h1, h2);
        Assert.NotEqual(h2, h3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ComputeHashInCollectibleAlc(string dllPath)
    {
        var alc = new CollectibleTargetLoadContext("SigTest", Path.GetDirectoryName(dllPath)!);
        var asm = alc.LoadPrimaryAssembly(dllPath);
        var hash = ApiSignatureHasher.Compute([asm]).Hash;
        alc.Unload();
        return hash;
    }

    public void Dispose()
    {
        ShadowCopyManager.TryDeleteDirectory(_tempRoot);
    }
}
