using DotNetCoverageMcp.Services;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;

namespace DotNetCoverageMcp.Tests.Unit;

public class CodeInserterTests : IDisposable
{
    private readonly string _tempDir;
    private readonly FileService _realFileService;
    private readonly CodeInserter _sut;

    public CodeInserterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _realFileService = new FileService(new Mock<ILogger<FileService>>().Object);
        _sut = new CodeInserter(_realFileService, new Mock<ILogger<CodeInserter>>().Object);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    // --- TryRoslynInsert (static) ---

    [Fact]
    public void TryRoslynInsert_AppendsToLastClass_NoAnchor()
    {
        var content = @"
namespace Test
{
    public class MyTests
    {
        public void Existing() { }
    }
}";
        var code = @"
    [Fact]
    public void NewTest() { }";

        var success = CodeInserter.TryRoslynInsert(content, code, null, out var result, out _);

        success.Should().BeTrue();
        result.Should().Contain("NewTest");
        result.Should().Contain("Existing");
    }

    [Fact]
    public void TryRoslynInsert_InsertsAfterAnchorMethod()
    {
        var content = @"
public class MyTests
{
    public void First() { }
    public void Second() { }
}";
        var code = "public void Inserted() { }";

        var success = CodeInserter.TryRoslynInsert(content, code, "void First()", out var result, out _);

        success.Should().BeTrue();
        var firstIdx = result.IndexOf("First");
        var insertedIdx = result.IndexOf("Inserted");
        var secondIdx = result.IndexOf("Second");
        insertedIdx.Should().BeGreaterThan(firstIdx);
        insertedIdx.Should().BeLessThan(secondIdx);
    }

    [Fact]
    public void TryRoslynInsert_PreservesLineEndings_CrLf()
    {
        var content = "public class Foo\r\n{\r\n    public void A() { }\r\n}\r\n";
        var code = "public void B() { }";

        var success = CodeInserter.TryRoslynInsert(content, code, null, out var result, out _);

        success.Should().BeTrue();
        result.Replace("\r\n", "").Should().NotContain("\n", "every line break stays CRLF");
    }

    // --- Layout of the inserted code ---

    [Fact]
    public void InsertedCode_GetsTheMembersIndentationAndTheFilesLineEndings()
    {
        // Regression: the member arrived as the agent sent it, so a CRLF file got LF lines
        // at column 0 after two blank lines.
        const string content = "public class CalcTests\r\n{\r\n    [Fact]\r\n    public void Adds()\r\n    {\r\n        Assert.Equal(2, 1 + 1);\r\n    }\r\n}\r\n";
        const string code = "[Fact]\npublic void Subtracts()\n{\n    Assert.Equal(0, 1 - 1);\n}";

        CodeInserter.TryRoslynInsert(content, code, null, out var result, out _).Should().BeTrue();

        result.Should().Be("public class CalcTests\r\n{\r\n    [Fact]\r\n    public void Adds()\r\n    {\r\n        Assert.Equal(2, 1 + 1);\r\n    }\r\n" +
                           "\r\n    [Fact]\r\n    public void Subtracts()\r\n    {\r\n        Assert.Equal(0, 1 - 1);\r\n    }\r\n}\r\n");
    }

    [Fact]
    public void InsertedCode_IsMovedToTheClassIndentation_KeepingItsOwnNesting()
    {
        // Block-scoped namespace: members sit at 8 spaces; the agent sent the code at 12.
        const string content = "namespace App\n{\n    public class T\n    {\n        public void A() { }\n    }\n}\n";
        const string code = "            public void B()\n            {\n                Run();\n            }\n";

        CodeInserter.TryRoslynInsert(content, code, null, out var result, out _).Should().BeTrue();

        result.Should().Be("namespace App\n{\n    public class T\n    {\n        public void A() { }\n\n" +
                           "        public void B()\n        {\n            Run();\n        }\n    }\n}\n");
    }

    [Fact]
    public void InsertedCode_InAnEmptyClass_IsOneLevelInWithTheFilesIndentCharacter()
    {
        const string content = "public class Other\n{\n\tpublic void X() { }\n}\n\npublic class T\n{\n}\n";

        CodeInserter.TryRoslynInsert(content, "public void B() { }", null, out var result, out _, targetClass: "T").Should().BeTrue();

        result.Should().EndWith("public class T\n{\n\tpublic void B() { }\n}\n");
    }

    [Fact]
    public void InsertedCode_AfterAnAnchor_HasOneBlankLineOnEachSide()
    {
        const string content = "public class T\n{\n    public void First() { }\n\n    public void Second() { }\n}\n";

        CodeInserter.TryRoslynInsert(content, "public void Inserted() { }", "void First()", out var result, out _).Should().BeTrue();

        result.Should().Be("public class T\n{\n    public void First() { }\n\n    public void Inserted() { }\n\n    public void Second() { }\n}\n");
    }

    [Fact]
    public void InsertedCode_LeavesMultiLineStringLiteralsAsWritten()
    {
        // The literal's text is what the test compares against: re-indenting it or turning its
        // LF into CRLF would change the expected value.
        const string content = "public class T\r\n{\r\n    public void A() { }\r\n}\r\n";
        const string code = "[Fact]\npublic void Json()\n{\n    var s = @\"{\n  \"\"a\"\": 1\n}\";\n    var r = \"\"\"\n        raw\n        \"\"\";\n}";

        CodeInserter.TryRoslynInsert(content, code, null, out var result, out _).Should().BeTrue();

        result.Should().Contain("\r\n        var s = @\"{\n  \"\"a\"\": 1\n}\";\r\n");
        result.Should().Contain("\r\n        var r = \"\"\"\n        raw\n        \"\"\";\r\n");
        result.Should().Contain("\r\n    public void Json()\r\n    {\r\n");
    }

    [Fact]
    public void InsertedCode_WithUsings_KeepsTheFilesLineEndings()
    {
        const string content = "using Xunit;\r\n\r\npublic class T\r\n{\r\n    public void A() { }\r\n}\r\n";
        const string code = "using System.Linq;\n[Fact]\npublic void L() { }";

        CodeInserter.TryRoslynInsert(content, code, null, out var result, out _).Should().BeTrue();

        result.Should().StartWith("using Xunit;\r\nusing System.Linq;\r\n");
        result.Replace("\r\n", "").Should().NotContain("\n");
    }

    [Fact]
    public void TryRoslynInsert_PreservesLineEndings_Lf()
    {
        var content = "public class Foo\n{\n    public void A() { }\n}\n";
        var code = "public void B() { }";

        var success = CodeInserter.TryRoslynInsert(content, code, null, out var result, out _);

        success.Should().BeTrue();
        result.Should().NotContain("\r\n");
    }

    [Fact]
    public void TryRoslynInsert_FailsWhenNoTypeDeclaration()
    {
        var content = "using System;\n// no class here";

        var success = CodeInserter.TryRoslynInsert(content, "public void M() { }", null, out _, out var reason);

        success.Should().BeFalse();
        reason.Should().Contain("no type declaration");
    }

    [Fact]
    public void TryRoslynInsert_FailsWhenCodeHasSyntaxErrors()
    {
        var content = "public class Foo { }";
        var code = "public void Bad( { }"; // syntax error

        var success = CodeInserter.TryRoslynInsert(content, code, null, out _, out var reason);

        success.Should().BeFalse();
        reason.Should().Contain("syntax error");
    }

    [Fact]
    public void TryRoslynInsert_FailsWhenAnchorNotFound()
    {
        var content = "public class Foo { public void A() { } }";

        var success = CodeInserter.TryRoslynInsert(content, "public void B() { }", "NonExistentMethod", out _, out var reason);

        success.Should().BeFalse();
        reason.Should().Contain("anchor not found");
    }

    [Fact]
    public void TryRoslynInsert_AnchorMatchesViaWhitespaceNormalization()
    {
        var content = "public class Foo\n{\n    public void   Method1()   { }\n}";

        var success = CodeInserter.TryRoslynInsert(content, "public void B() { }", "void Method1()", out var result, out _);

        success.Should().BeTrue();
        result.Should().Contain("B()");
    }

    [Fact]
    public void TryRoslynInsert_MultipleClasses_UsesLastClass()
    {
        var content = @"
public class First { }
public class Second { public void Existing() { } }";

        var success = CodeInserter.TryRoslynInsert(content, "public void Added() { }", null, out var result, out _);

        success.Should().BeTrue();
        // "Added" should be in Second, not First
        var secondIdx = result.IndexOf("class Second");
        var addedIdx = result.IndexOf("Added");
        addedIdx.Should().BeGreaterThan(secondIdx);
    }

    // Name of the type that ends up holding the method named `method`.
    private static string ClassHolding(string code, string method) =>
        CSharpSyntaxTree.ParseText(code).GetCompilationUnitRoot()
            .DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.Text == method)
            .Ancestors().OfType<TypeDeclarationSyntax>().First()
            .Identifier.Text;

    [Fact]
    public void TryRoslynInsert_NestedTypeLast_InsertsIntoOuterTestClass()
    {
        // Regression: the last type in document order is the nested fixture, which used to
        // receive the tests.
        const string content = """
            namespace N;
            public class OrderTests
            {
                [Fact] public void Existing() { }

                private sealed class FakeClock { public DateTime Now => DateTime.MinValue; }
            }
            """;

        CodeInserter.TryRoslynInsert(content, "[Fact] public void Added() { }", null, out var result, out _)
            .Should().BeTrue();

        ClassHolding(result, "Added").Should().Be("OrderTests");
    }

    [Fact]
    public void TryRoslynInsert_TrailingHelperAndRecord_InsertsIntoTestClass()
    {
        const string content = """
            namespace N
            {
                [TestFixture]
                public class OrderTests { [Test] public void Existing() { } }

                internal static class TestData { public static int Value() => 1; }
                public record OrderRow(int Id);
            }
            """;

        CodeInserter.TryRoslynInsert(content, "[Test] public void Added() { }", null, out var result, out _)
            .Should().BeTrue();

        ClassHolding(result, "Added").Should().Be("OrderTests");
    }

    [Theory]
    [InlineData("[TestMethod] public void Existing() { }", "")]          // MSTest method attribute
    [InlineData("public void Existing() { }", "[TestClass]")]            // MSTest class attribute
    [InlineData("[Xunit.FactAttribute] public void Existing() { }", "")] // qualified, with suffix
    public void TryRoslynInsert_RecognisesTestAttributeSpellings(string member, string classAttribute)
    {
        var content = $"{classAttribute} public class RealTests {{ {member} }}\npublic class Helper {{ }}";

        CodeInserter.TryRoslynInsert(content, "public void Added() { }", null, out var result, out _)
            .Should().BeTrue();

        ClassHolding(result, "Added").Should().Be("RealTests");
    }

    [Fact]
    public void TryRoslynInsert_TargetClass_InsertsIntoNamedNestedClass()
    {
        const string content = "public class Outer { [Fact] public void A() { } public class Inner { } }";

        CodeInserter.TryRoslynInsert(content, "public void Added() { }", null, out var result, out _, targetClass: "Inner")
            .Should().BeTrue();

        ClassHolding(result, "Added").Should().Be("Inner");
    }

    [Fact]
    public void TryRoslynInsert_TargetClassMissing_FailsWithReason()
    {
        CodeInserter.TryRoslynInsert("public class A { }", "public void Added() { }", null, out _, out var reason, targetClass: "Nope")
            .Should().BeFalse();

        reason.Should().Contain("'Nope'");
    }

    [Fact]
    public void TryRoslynInsert_AnchorInOtherClass_InsertsNextToAnchorInThatClass()
    {
        // The anchor used to be searched only in the last type, so this fell back to string insertion.
        const string content = """
            public class OrderTests { [Fact] public void PlacesOrder() { } [Fact] public void Other() { } }
            public class Helper { public void Assist() { } }
            """;

        CodeInserter.TryRoslynInsert(content, "[Fact] public void Added() { }", "void PlacesOrder()", out var result, out _)
            .Should().BeTrue();

        ClassHolding(result, "Added").Should().Be("OrderTests");
        result.IndexOf("Added").Should().BeLessThan(result.IndexOf("void Other"), "it goes right after the anchor member");
    }

    [Fact]
    public void TryRoslynInsert_AnchorInsideNestedClass_InsertsInsideNestedClass()
    {
        const string content = "public class Outer { public class Inner { public void Target() { } } [Fact] public void A() { } }";

        CodeInserter.TryRoslynInsert(content, "public void Added() { }", "void Target()", out var result, out _)
            .Should().BeTrue();

        ClassHolding(result, "Added").Should().Be("Inner");
    }

    [Fact]
    public async Task InsertCodeAsync_TargetClassMissing_ThrowsAndDoesNotFallBack()
    {
        var path = Path.Combine(_tempDir, "Target.cs");
        const string original = "public class A { }";
        File.WriteAllText(path, original);

        var act = () => _sut.InsertCodeAsync(path, "public void Added() { }", null, targetClass: "Nope");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'Nope'*");
        File.ReadAllText(path).Should().Be(original);
    }

    // --- NormalizeWhitespace (static) ---

    [Fact]
    public void NormalizeWhitespace_CollapsesSpacesAndTabs()
    {
        CodeInserter.NormalizeWhitespace("a  \t b").Should().Be("a b");
    }

    [Fact]
    public void NormalizeWhitespace_CollapsesNewlines()
    {
        CodeInserter.NormalizeWhitespace("a\n\n b").Should().Be("a b");
    }

    [Fact]
    public void NormalizeWhitespace_TrimsLeadingAndTrailing()
    {
        CodeInserter.NormalizeWhitespace("  hello  ").Should().Be("hello");
    }

    [Fact]
    public void NormalizeWhitespace_EmptyString()
    {
        CodeInserter.NormalizeWhitespace("").Should().Be("");
    }

    [Fact]
    public void NormalizeWhitespace_UnicodeWhitespace()
    {
        // \u00A0 = non-breaking space, \u2003 = em space
        CodeInserter.NormalizeWhitespace("a\u00A0\u2003b").Should().Be("a b");
    }

    // --- MapNormalizedPosition (static) ---

    [Fact]
    public void MapNormalizedPosition_MapsCorrectlyWithExtraSpaces()
    {
        var original = "hello   world";
        // normalized: "hello world" (idx 0-10)
        // "world" starts at normalized idx 6
        var idx = CodeInserter.MapNormalizedPosition(original, 6, 5, out var matchLen);

        idx.Should().Be(8); // "world" starts at position 8 in original
        matchLen.Should().Be(5);
    }

    [Fact]
    public void MapNormalizedPosition_OutOfRangeReturnsMinusOne()
    {
        var original = "short";
        var idx = CodeInserter.MapNormalizedPosition(original, 999, 1, out _);
        idx.Should().Be(-1);
    }

    [Fact]
    public void MapNormalizedPosition_NegativeStartReturnsMinusOne()
    {
        var idx = CodeInserter.MapNormalizedPosition("text", -1, 1, out _);
        idx.Should().Be(-1);
    }

    // --- InsertCodeAsync (integration of lock + Roslyn + fallback) ---

    [Fact]
    public async Task InsertCodeAsync_UsesRoslynWhenPossible()
    {
        var path = Path.Combine(_tempDir, "Test.cs");
        File.WriteAllText(path, "public class Foo { public void A() { } }");

        var result = await _sut.InsertCodeAsync(path, "public void B() { }", null);

        result.Method.Should().Be(InsertionMethod.RoslynAst);
        File.ReadAllText(path).Should().Contain("B()");
    }

    [Fact]
    public async Task InsertCodeAsync_FallsBackToStringWhenRoslynFails()
    {
        var path = Path.Combine(_tempDir, "Bad.cs");
        // Malformed C# that Roslyn can't handle cleanly
        File.WriteAllText(path, "this is not valid C# { }");

        var result = await _sut.InsertCodeAsync(path, "public void B() { }", null);

        result.Method.Should().Be(InsertionMethod.Appended);
    }

    [Theory]
    [InlineData("public void Bad( { }")]                                // unbalanced parens
    [InlineData("[Fact] public void T() { Assert.True(x) }")]            // missing semicolon
    [InlineData("namespace N { public class C { } }")]                  // namespace is not a member
    [InlineData("if (true) { return; }")]                               // a statement, not a member
    [InlineData("// only a comment")]                                   // nothing to insert
    // A stray '}' closes the wrapper early; the class after it used to vanish while the insert
    // reported success (reproduced against 2.0.6).
    [InlineData("[Fact]\npublic void Kept() { }\n}\npublic class Smuggled\n{\n    public void Hidden() { }")]
    public async Task InsertCodeAsync_InvalidCode_ThrowsAndLeavesFileUntouched(string code)
    {
        // Regression: Roslyn rejected these, then the string fallback wrote them anyway.
        var path = Path.Combine(_tempDir, "Target.cs");
        const string original = "public class Foo { public void A() { } }";
        File.WriteAllText(path, original);

        var act = () => _sut.InsertCodeAsync(path, code, null);

        await act.Should().ThrowAsync<CodeSyntaxException>();
        File.ReadAllText(path).Should().Be(original);
    }

    [Theory]
    [InlineData("[Fact]\npublic void A_Works() { Assert.True(true); }")]
    [InlineData("using Moq;\n\n[Fact]\npublic void UsesMoq() { }")]     // leading usings are hoisted
    [InlineData("private readonly int _x = 1;\n[Fact] public async Task B() { await Task.Yield(); }")]
    [InlineData("public class NestedHelper { }")]                       // nested type is a member
    public void FindSyntaxError_ValidMemberCode_ReturnsNull(string code)
    {
        CodeInserter.FindSyntaxError(code).Should().BeNull();
    }

    [Fact]
    public void FindSyntaxError_QuotesOffendingLine()
    {
        var error = CodeInserter.FindSyntaxError("[Fact]\npublic void T()\n{\n    Assert.Equal(1, 2)\n}");

        error.Should().Contain("CS1002").And.Contain("Near: `Assert.Equal(1, 2)`");
    }

    [Fact]
    public async Task InsertCodeAsync_StringFallback_ExactAnchorMatch()
    {
        var path = Path.Combine(_tempDir, "Fallback.cs");
        // Content with no type declaration at all — Roslyn can parse it but TryRoslynInsert
        // returns false because there's no class/struct to insert into
        File.WriteAllText(path, "// just comments and a marker\nvoid Anchor() { }\n// end");

        var result = await _sut.InsertCodeAsync(path, "void New() { }", "void Anchor() { }");

        result.Method.Should().Be(InsertionMethod.StringFallback);
        File.ReadAllText(path).Should().Contain("New()");
    }

    [Fact]
    public async Task InsertCodeAsync_FallbackThatWouldBreakTheFile_FailsAndLeavesItUntouched()
    {
        // Regression: an anchor spanning two members made Roslyn give up, and the text fallback
        // then inserted after "public void B()", between the signature and its body, wrote the
        // broken file and reported success.
        var path = Path.Combine(_tempDir, "Spanning.cs");
        const string original = "public class Foo\n{\n    public void A() { }\n\n    public void B() { }\n}\n";
        File.WriteAllText(path, original);

        var act = () => _sut.InsertCodeAsync(path, "public void New() { }", "A() { }\n\n    public void B()");

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("syntax error").And.Contain("targetClass");
        File.ReadAllText(path).Should().Be(original);
    }

    [Fact]
    public async Task InsertCodeAsync_StringFallback_KeepsCrLf()
    {
        var path = Path.Combine(_tempDir, "FallbackCrLf.cs");
        File.WriteAllText(path, "// marker\r\nvoid Anchor() { }\r\n// end\r\n");

        var result = await _sut.InsertCodeAsync(path, "void New()\n{\n}", "void Anchor() { }");

        result.Method.Should().Be(InsertionMethod.StringFallback);
        File.ReadAllText(path).Replace("\r\n", "").Should().NotContain("\n").And.Contain("void New()");
    }

    [Fact]
    public async Task InsertCodeAsync_ThrowsKeyNotFound_WhenAnchorMissing()
    {
        var path = Path.Combine(_tempDir, "NoAnchor.cs");
        File.WriteAllText(path, "broken class Foo { }");

        var act = () => _sut.InsertCodeAsync(path, "void New() { }", "NonExistent");

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    // --- FindInnermostTypeClosingBrace (regression guard for namespace-scoped fallback) ---

    [Fact]
    public void FindInnermostTypeClosingBrace_BlockNamespace_ReturnsClassBrace()
    {
        var content = "namespace N\n{\n    class C\n    {\n    }\n}\n";
        var pos = CodeInserter.FindInnermostTypeClosingBrace(content);
        // Should point at the class's `}`, not the namespace's `}`
        var openClass = content.IndexOf("class C");
        pos.Should().BeGreaterThan(openClass);
        pos.Should().BeLessThan(content.LastIndexOf('}'));
        content[pos].Should().Be('}');
    }

    [Fact]
    public void FindInnermostTypeClosingBrace_FileScopedNamespace_ReturnsClassBrace()
    {
        var content = "namespace N;\n\nclass C\n{\n}\n";
        var pos = CodeInserter.FindInnermostTypeClosingBrace(content);
        pos.Should().Be(content.LastIndexOf('}'));
    }

    [Fact]
    public void FindInnermostTypeClosingBrace_EmptyContent_ReturnsMinusOne()
    {
        CodeInserter.FindInnermostTypeClosingBrace("").Should().Be(-1);
    }

    [Fact]
    public async Task InsertCodeAsync_FallbackInsertsInsideClass_NotAfterNamespace()
    {
        // Force the fallback path by writing syntactically invalid-but-recoverable code.
        // Use a file where Roslyn CAN parse — Roslyn path will insert correctly too.
        // Here we verify the END result: new method is inside the class braces.
        var path = Path.Combine(_tempDir, "Scoped.cs");
        var original = "namespace Ns\n{\n    public class T\n    {\n        public void A() { }\n    }\n}\n";
        File.WriteAllText(path, original);

        await _sut.InsertCodeAsync(path, "public void B() { }", insertAfterAnchor: null);

        var after = File.ReadAllText(path);
        var classOpen = after.IndexOf("class T");
        var namespaceClose = after.LastIndexOf('}');
        var newMethod = after.IndexOf("public void B");
        newMethod.Should().BeGreaterThan(classOpen);
        newMethod.Should().BeLessThan(namespaceClose);
    }

    [Fact]
    public void HoistUsingsIntoContent_TreatsUsingAndUsingStaticAsDistinct()
    {
        // `using System.Math;` and `using static System.Math;` bind different things;
        // the dedup key must not collapse them, or one of them silently drops out.
        var content = "using System.Math;\n\nnamespace N { class C {} }\n";
        var toAdd = new List<string> { "using static System.Math;" };

        var result = CodeInserter.HoistUsingsIntoContent(content, toAdd);

        result.Should().Contain("using static System.Math;");
        result.Should().Contain("using System.Math;");
    }

    [Fact]
    public void HoistUsingsIntoContent_DedupsIdenticalStaticImports()
    {
        var content = "using static System.Math;\n\nnamespace N { class C {} }\n";
        var toAdd = new List<string> { "using static System.Math;" };

        var result = CodeInserter.HoistUsingsIntoContent(content, toAdd);

        var count = System.Text.RegularExpressions.Regex.Matches(result, @"using static System\.Math;").Count;
        count.Should().Be(1);
    }

    [Fact]
    public void TryRoslynInsert_PreservesBothAliasedAndPlainUsingForSameNamespace()
    {
        // Regression: MergeUsings previously keyed only on u.Name, so a plain `using X;`
        // would mask an aliased `using M = X;` (and vice versa) and drop one of them.
        var content = @"using System.Math;
namespace N { public class T {} }";
        var code = @"using M = System.Math;
public void X() { }";

        var success = CodeInserter.TryRoslynInsert(content, code, null, out var result, out _);

        success.Should().BeTrue();
        result.Should().Contain("using System.Math;");
        result.Should().Contain("using M = System.Math;");
    }

    [Fact]
    public void HoistUsingsIntoContent_SkipsUsingDeclarationsInsideMethods()
    {
        // Regression: `using var scope = _scope;` matched the using-line pattern, and the new
        // directive was spliced into the method body after it.
        var content = "using Xunit;\n\npublic class T\n{\n    public void A()\n    {\n        using var scope = _scope;\n    }\n}\n";

        var result = CodeInserter.HoistUsingsIntoContent(content, ["using Moq;"]);

        result.Should().StartWith("using Xunit;\nusing Moq;\n");
        result.IndexOf("using Moq;").Should().BeLessThan(result.IndexOf("public class T"));
    }

    [Theory]
    [InlineData("using Pair = (int, int);")]
    [InlineData("using S = global::System.String;")]
    [InlineData("using Ints = int[];")]
    public void SplitLeadingUsings_ExtractsCSharp12Aliases(string alias)
    {
        // The pattern allowed only names, so these stayed in the member code and failed as syntax errors.
        var (usings, remainder) = CodeInserter.SplitLeadingUsings($"{alias}\npublic void X() {{ }}");

        usings.Should().ContainSingle().Which.Should().Be(alias);
        remainder.Trim().Should().Be("public void X() { }");
    }

    [Fact]
    public void TryRoslynInsert_AddsAliasOfATupleType()
    {
        // MergeUsings skipped directives without a Name, which a tuple alias does not have.
        var success = CodeInserter.TryRoslynInsert("namespace N { public class T {} }",
            "using Pair = (int, int);\npublic Pair X() => (1, 2);", null, out var result, out _);

        success.Should().BeTrue();
        result.Should().Contain("using Pair = (int, int);");
    }

    [Fact]
    public void SplitLeadingUsings_LeavesAUsingDeclarationInTheCode()
    {
        var (usings, remainder) = CodeInserter.SplitLeadingUsings("using var x = Make();\npublic void X() { }");

        usings.Should().BeEmpty();
        remainder.Should().StartWith("using var x");
    }

    [Fact]
    public void SplitLeadingUsings_ExtractsUsingAfterLineComment()
    {
        var code = "// header comment\nusing System;\npublic void X() { }";

        var (usings, remainder) = CodeInserter.SplitLeadingUsings(code);

        usings.Should().ContainSingle().Which.Should().Be("using System;");
        remainder.Should().Contain("// header comment");
        remainder.Should().NotContain("using System;");
        remainder.Should().Contain("public void X()");
    }

    [Fact]
    public void SplitLeadingUsings_ExtractsGlobalUsing()
    {
        var code = "global using System.Text;\npublic void X() { }";

        var (usings, remainder) = CodeInserter.SplitLeadingUsings(code);

        usings.Should().ContainSingle().Which.Should().StartWith("global using System.Text;");
        remainder.Should().NotContain("global using");
        remainder.Should().Contain("public void X()");
    }

    [Fact]
    public void HoistUsingsIntoContent_DedupsAliasedImportIgnoringWhitespace()
    {
        // `using M=System.Math;` and `using M = System.Math;` are the same directive;
        // the regex-path key must split alias from name so internal whitespace doesn't
        // produce two distinct keys and allow a duplicate through.
        var content = "using M=System.Math;\n\nnamespace N { class C {} }\n";
        var toAdd = new List<string> { "using M = System.Math;" };

        var result = CodeInserter.HoistUsingsIntoContent(content, toAdd);

        var count = System.Text.RegularExpressions.Regex
            .Matches(result, @"using M\s*=\s*System\.Math;").Count;
        count.Should().Be(1);
    }

    [Fact]
    public void SplitLeadingUsings_HandlesBlockCommentAndMultipleUsings()
    {
        var code = "/* file-level doc */\nusing System;\n// comment\nusing System.Linq;\npublic void X() { }";

        var (usings, _) = CodeInserter.SplitLeadingUsings(code);

        usings.Should().HaveCount(2);
        usings[0].Should().Be("using System;");
        usings[1].Should().Be("using System.Linq;");
    }

    // --- Duplicate members ---

    private string WriteTestFile(string content)
    {
        var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.cs");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task InsertCodeAsync_SameCodeTwice_InsertsItOnce()
    {
        // Regression: a repeated call inserted the test again, and the next build failed with CS0111.
        var path = WriteTestFile("public class CalcTests\n{\n    [Fact]\n    public void Adds() { }\n}\n");
        const string code = "[Fact]\npublic void Subtracts()\n{\n    Assert.Equal(0, 1 - 1);\n}";

        (await _sut.InsertCodeAsync(path, code, null)).Method.Should().Be(InsertionMethod.RoslynAst);
        var once = await File.ReadAllTextAsync(path);
        var again = await _sut.InsertCodeAsync(path, code, null);

        again.Method.Should().Be(InsertionMethod.AlreadyPresent);
        (await File.ReadAllTextAsync(path)).Should().Be(once);
    }

    [Fact]
    public async Task InsertCodeAsync_ExistingNameWithOtherCode_IsRefusedAndTheFileKept()
    {
        const string content = "public class CalcTests\n{\n    [Fact]\n    public void Adds() { Assert.True(true); }\n}\n";
        var path = WriteTestFile(content);

        var act = () => _sut.InsertCodeAsync(path, "[Fact]\npublic void Adds() { Assert.False(false); }", null);

        (await act.Should().ThrowAsync<DuplicateMemberException>())
            .Which.Message.Should().Contain("Adds()").And.Contain("different code");
        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Fact]
    public async Task InsertCodeAsync_RepeatMixedWithNewCode_IsRefusedNamingTheRepeat()
    {
        const string content = "public class CalcTests\n{\n    public void Adds() { }\n}\n";
        var path = WriteTestFile(content);

        var act = () => _sut.InsertCodeAsync(path, "public void Adds() { }\npublic void Subtracts() { }", null);

        (await act.Should().ThrowAsync<DuplicateMemberException>())
            .Which.Message.Should().Contain("Adds()").And.Contain("the same code");
        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Theory]
    [InlineData("public void Adds(int a) { }", "an overload")]
    [InlineData("public void Adds<T>() { }", "a generic overload")]
    [InlineData("public int Adds2 { get; set; }", "another name")]
    public async Task InsertCodeAsync_OverloadsAndOtherNames_AreInserted(string code, string what)
    {
        var path = WriteTestFile("public class CalcTests\n{\n    public void Adds() { }\n}\n");

        (await _sut.InsertCodeAsync(path, code, null)).Method.Should().Be(InsertionMethod.RoslynAst, what);
    }

    [Theory]
    [InlineData("public void Adds(int x) { }", "public void Adds(int y) { }", true)]            // parameter names don't count
    [InlineData("public void Adds(ref int x) { }", "public void Adds(int x) { }", false)]
    [InlineData("private int _count;", "private int _count = 1;", true)]
    [InlineData("public CalcTests(int a) { }", "public CalcTests(int b) { }", true)]
    [InlineData("partial void Hook();", "partial void Hook() { }", false)]                    // declaration + implementation
    public void SignatureKey_MatchesWhatTheCompilerCallsADuplicate(string existing, string added, bool clash)
    {
        MemberDeclarationSyntax Parse(string member) =>
            CSharpSyntaxTree.ParseText($"partial class CalcTests {{ {member} }}").GetCompilationUnitRoot()
                .DescendantNodes().OfType<TypeDeclarationSyntax>().Single().Members.Single();

        var (a, b) = (CodeInserter.SignatureKey(Parse(existing)), CodeInserter.SignatureKey(Parse(added)));

        (a != null && a == b).Should().Be(clash);
    }
}
