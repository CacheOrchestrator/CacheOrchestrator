using CacheOrchestrator.Analyzers;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

namespace CacheOrchestrator.Analyzers.UnitTests;

public sealed class DuplicateCacheIdentityHttpMethodAnalyzerTests
{
    private const string AttributeStubs = """
        namespace CacheOrchestrator.Identity
        {
            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
            public sealed class CacheIdentityAttribute : System.Attribute
            {
                public CacheIdentityAttribute(string[] methods, string contractName)
                {
                }
            }

            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
            public sealed class ContentHashCacheIdentityAttribute : System.Attribute
            {
                public ContentHashCacheIdentityAttribute(string[] methods)
                {
                }
            }
        }
        """;

    [Fact]
    public async Task NoDuplicate_Ok()
    {
        await RunAsync("""
            using CacheOrchestrator.Identity;

            class C
            {
                [CacheIdentity(new[] { "GET", "HEAD" }, "a")]
                [ContentHashCacheIdentity(new[] { "POST" })]
                void M() { }
            }
            """);
    }

    [Fact]
    public async Task DuplicateOnSameAttributeList_Fails()
    {
        await RunAsync(
            """
            using CacheOrchestrator.Identity;

            class C
            {
                [CacheIdentity(new[] { "GET" }, "a")]
                [{|#0:CacheIdentity(new[] { "GET" }, "b")|}]
                void M() { }
            }
            """,
            DiagnosticResult
                .CompilerError(DuplicateCacheIdentityHttpMethodAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("GET", "C.M"));
    }

    [Fact]
    public async Task GetOnClassAndGetOnMethod_Fails()
    {
        await RunAsync(
            """
            using CacheOrchestrator.Identity;

            [CacheIdentity(new[] { "GET" }, "a")]
            class C
            {
                [{|#0:CacheIdentity(new[] { "GET" }, "b")|}]
                void M() { }
            }
            """,
            DiagnosticResult
                .CompilerError(DuplicateCacheIdentityHttpMethodAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("GET", "C.M"));
    }

    [Fact]
    public async Task GetOnClassAndPostOnMethod_Ok()
    {
        await RunAsync("""
            using CacheOrchestrator.Identity;

            [CacheIdentity(new[] { "GET" }, "a")]
            class C
            {
                [ContentHashCacheIdentity(new[] { "POST" })]
                void M() { }
            }
            """);
    }

    [Fact]
    public async Task CaseInsensitivePostDuplicate_Fails()
    {
        await RunAsync(
            """
            using CacheOrchestrator.Identity;

            class C
            {
                [CacheIdentity(new[] { "POST" }, "a")]
                [{|#0:ContentHashCacheIdentity(new[] { "post" })|}]
                void M() { }
            }
            """,
            DiagnosticResult
                .CompilerError(DuplicateCacheIdentityHttpMethodAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("POST", "C.M"));
    }

    [Fact]
    public async Task UnrelatedShortNames_AreIgnoredEvenAlongsideActualIdentity()
    {
        await RunAsync("""
            using CacheOrchestrator.Identity;
            namespace Other
            {
                [System.AttributeUsage(System.AttributeTargets.Method, AllowMultiple = true)]
                public sealed class CacheIdentityAttribute : System.Attribute
                {
                    public CacheIdentityAttribute(string[] methods) { }
                }
                [System.AttributeUsage(System.AttributeTargets.Method, AllowMultiple = true)]
                public sealed class ContentHashCacheIdentityAttribute : System.Attribute
                {
                    public ContentHashCacheIdentityAttribute(string[] methods) { }
                }
            }
            class C
            {
                [CacheIdentity(new[] { "GET" }, "url")]
                [Other.CacheIdentity(new[] { "GET", "GET" })]
                [Other.ContentHashCacheIdentity(new[] { "GET", "GET" })]
                void M() { }
            }
            """);
    }

    [Fact]
    public async Task AliasedActualAttribute_StillReportsDuplicates()
    {
        await RunAsync("""
            using Identity = CacheOrchestrator.Identity.CacheIdentityAttribute;
            class C
            {
                [Identity(new[] { "GET" }, "a")]
                [{|#0:Identity(new[] { "get" }, "b")|}]
                void M() { }
            }
            """, DiagnosticResult.CompilerError(DuplicateCacheIdentityHttpMethodAnalyzer.DiagnosticId)
                .WithLocation(0).WithArguments("GET", "C.M"));
    }

    [Fact]
    public async Task InheritedAction_ReportsConflictAtDerivedBinding()
    {
        await RunAsync("""
            using CacheOrchestrator.Identity;
            abstract class Parent
            {
                [CacheIdentity(new[] { "GET" }, "url")]
                public string Item(int id) => "ok";
            }
            class Middle : Parent { }
            [{|#0:ContentHashCacheIdentity(new[] { "get" })|}]
            sealed class ChildController : Middle
            {
                public string Item(string name) => name;
            }
            """, DiagnosticResult.CompilerError(DuplicateCacheIdentityHttpMethodAnalyzer.DiagnosticId)
                .WithLocation(0).WithArguments("GET", "ChildController.Item"));
    }

    [Fact]
    public async Task Override_IsReportedOnce()
    {
        await RunAsync("""
            using CacheOrchestrator.Identity;
            abstract class Parent
            {
                [{|#0:CacheIdentity(new[] { "GET" }, "url")|}]
                public virtual string Item() => "ok";
            }
            [CacheIdentity(new[] { "GET" }, "url")]
            sealed class ChildController : Parent
            {
                public override string Item() => "ok";
            }
            """, DiagnosticResult.CompilerError(DuplicateCacheIdentityHttpMethodAnalyzer.DiagnosticId)
                .WithLocation(0).WithArguments("GET", "ChildController.Item"));
    }

    [Fact]
    public async Task InheritedActions_IgnoreHiddenNonActionsAndDistinctMethods()
    {
        await RunAsync("""
            using CacheOrchestrator.Identity;
            namespace Microsoft.AspNetCore.Mvc { public sealed class NonActionAttribute : System.Attribute { } }
            abstract class Parent
            {
                [CacheIdentity(new[] { "GET" }, "url")]
                public string Item() => "ok";
                [Microsoft.AspNetCore.Mvc.NonAction, CacheIdentity(new[] { "GET" }, "url")]
                public void Helper() { }
                [ContentHashCacheIdentity(new[] { "POST" })]
                public void Save() { }
            }
            [CacheIdentity(new[] { "GET" }, "url")]
            sealed class ChildController : Parent
            {
                public new string Item() => "new";
            }
            """);
    }

    [Fact]
    public async Task NullAndEmptyMethodArrays_DoNotCrashAnalyzer()
    {
        await RunAsync("""
            using CacheOrchestrator.Identity;
            [CacheIdentity(null, "url")]
            class C
            {
                [ContentHashCacheIdentity(null)]
                [CacheIdentity(new string[] { }, "url")]
                public void Item() { }
            }
            """);
    }

    private static async Task RunAsync(string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<DuplicateCacheIdentityHttpMethodAnalyzer, DefaultVerifier>
        {
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
            TestState =
            {
                Sources = { AttributeStubs, source },
            },
        };

        test.ExpectedDiagnostics.AddRange(expected);
        await test.RunAsync(TestContext.Current.CancellationToken);
    }
}
