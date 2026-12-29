using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static LexQ.Tests.RawServer;

namespace LexQ.Tests;

public sealed partial class ReadmeTests
{
    /// <summary>The version of the package, which its project file sets.</summary>
    internal static string Version { get; } = XDocument.Parse(Repository.Read("src/LexQ/LexQ.csproj")).Descendants("Version").Single().Value;

    private static readonly string s_readme = Repository.Read("README.md");

    private static string Example => Regex.Matches(s_readme, "```csharp\n(.*?)```", RegexOptions.Singleline).Single().Groups[1].Value;

    /// <summary>The namespaces that a new project of the .NET SDK uses in every file.</summary>
    private const string ImplicitUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    /// <summary>Compiles the code as a new project would, and returns it with what the compiler says about it.</summary>
    private static (byte[] Assembly, string[] Diagnostics) Compile(string code)
    {
        IEnumerable<MetadataReference> references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(file => MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create(
            "Example",
            [CSharpSyntaxTree.ParseText(ImplicitUsings), CSharpSyntaxTree.ParseText(code)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        using var assembly = new MemoryStream();
        IEnumerable<Diagnostic> diagnostics = compilation.Emit(assembly).Diagnostics.Where(each => each.Severity >= DiagnosticSeverity.Warning);
        return (assembly.ToArray(), [.. diagnostics.Select(each => $"{each.Id}: {each.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}")]);
    }

    /// <summary>Returns a call of the method in the compiled example.</summary>
    private static Func<Task<(LexqDecimal Charge, bool Blocked)>> ChargeAsync(byte[] assembly, LexqClient client)
    {
        Type checkout = Assembly.Load(assembly).GetType("Checkout")!;
        object instance = Activator.CreateInstance(checkout, client)!;
        return () => (Task<(LexqDecimal, bool)>)checkout.GetMethod("ChargeAsync")!.Invoke(instance, ["group-1", "42", "customer-1", 150000m, CancellationToken.None])!;
    }

    [Fact]
    public async Task TheExample()
    {
        (byte[] assembly, string[] diagnostics) = Compile(Example);
        Assert.Empty(diagnostics);

        const string Decision = """{"result":"SUCCESS","data":{"traceId":"t","executedAt":"now","totalProcessingTimeMs":1""";
        string answer = "";
        using var server = new RawServer(request => request.AnswerAsync(Http(200, answer)));
        using LexqClient client = server.Connect();
        Func<Task<(LexqDecimal Charge, bool Blocked)>> chargeAsync = ChargeAsync(assembly, client);
        foreach ((string sent, string charge, bool blocked) in new[]
        {
            (Decision + "}}", "150000", false),
            (Decision + ""","mutatedFacts":{"paymentAmount":135000.00}}}""", "135000.00", false),
            (Decision + ""","generatedVariables":{"isBlocked":true}}}""", "150000", true),
            (Decision + ""","mutatedFacts":{"isBlocked":true}}}""", "150000", true),
            (Decision + ""","inputFacts":{"isBlocked":true}}}""", "150000", true),
            (Decision + ""","inputFacts":{"isBlocked":false}}}""", "150000", false),
            ("""{"result":"ERROR","errorCode":"P-015"}""", "150000", false),
        })
        {
            answer = sent;
            (LexqDecimal amount, bool isBlocked) = await chargeAsync();
            Assert.Equal((charge, blocked), (amount.ToString(), isBlocked));
        }
        Assert.All(server.Requests, request =>
        {
            Assert.Equal("checkout-42", request.Header("Idempotency-Key"));
            Assert.Equal("""{"facts":{"paymentAmount":150000,"customerTier":"VIP"},"contexts":{"trafficKey":"customer-1"}}""", request.Body);
        });
    }

    [Fact]
    public void WithoutItsFallbackTheExampleDoesNotCompile()
    {
        string[] lines = Example.Split('\n');
        string[] rest = [.. lines.Where(line => line.Trim() != "error => amount,")];
        Assert.Equal(lines.Length - 1, rest.Length);
        (_, string[] diagnostics) = Compile(string.Join('\n', rest));
        Assert.Contains("ExecuteAsync", Assert.Single(diagnostics), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("decimal (error) => throw error")]
    [InlineData("async Task<decimal> (error) => { await LogAsync(error); throw error; }")]
    public async Task AFallbackThatOnlyThrowsNeedsItsReturnType(string fallback)
    {
        static string With(string fallback) => $$"""
            using static Log;
            {{Example.Replace("error => amount,", fallback + ",", StringComparison.Ordinal)}}
            public static class Log { public static Task LogAsync(Exception error) => Task.CompletedTask; }
            """;

        Assert.Contains($"`{fallback}`", s_readme, StringComparison.Ordinal);
        (byte[] assembly, string[] diagnostics) = Compile(With(fallback));
        Assert.Empty(diagnostics);
        using var server = new RawServer(request => request.AnswerAsync(Http(400, "")));
        using LexqClient client = server.Connect();
        await Assert.ThrowsAsync<LexqException>(ChargeAsync(assembly, client));

        string untyped = Regex.Replace(fallback, @"\S+ \(error\)", "error");
        Assert.NotEqual(fallback, untyped);
        Assert.NotEmpty(Compile(With(untyped)).Diagnostics);
    }

    // The next four patterns are for the README's links. A line can start with quote and list markers.
    private const string Markers = @"^(?:[ \t>]|[-+*][ \t]|\d{1,9}[.)][ \t])*";

    /// <summary>
    /// A blob, tree, raw, or blame URL of this repository, in a link or not, and the tag or branch it
    /// names.
    /// </summary>
    [GeneratedRegex("""(?:github\.com/lexq-io/lexq-sdk-dotnet/(?:blob|tree|raw|blame)|raw\.githubusercontent\.com/lexq-io/lexq-sdk-dotnet)(?:/refs/(?:tags|heads))?/([^/\s#?)\]|<>"']+)""", RegexOptions.IgnoreCase)]
    private static partial Regex FileUrl { get; }

    /// <summary>A block of code or a code span, which can go on to the next line of its paragraph.</summary>
    [GeneratedRegex(Markers + @"(```|~~~)[\s\S]*?^[ \t>]*\1|``[\s\S]*?``|`(?:[^`\n]|\n(?![ \t>]*\n))*`", RegexOptions.Multiline)]
    private static partial Regex Code { get; }

    /// <summary>
    /// The target of a link: an inline one, a reference definition that is not a footnote, or an
    /// attribute in HTML.
    /// </summary>
    [GeneratedRegex(@"\]\(\s*<?(?<target>[^)\s>]+)|" + Markers + @"\[[^\]^][^\]]*\]:\s*<?(?<target>[^\s>]+)|(?:href|src)\s*=\s*[""']?(?<target>[^""'\s>]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex Link { get; }

    [GeneratedRegex("^(?:[a-z][a-z0-9+.-]*:|#)", RegexOptions.IgnoreCase)]
    private static partial Regex AbsoluteOrInPage { get; }

    [Fact]
    public void ItsLinksWorkOutsideTheRepository()
    {
        // NuGet shows the README of each version as that version's page, where a link relative to the
        // repository leads nowhere, and a link to a file on main shows later versions of it. GitHub
        // leaves trailing punctuation out of a bare URL.
        string[] references = [.. FileUrl.Matches(s_readme).Select(match => match.Groups[1].Value.TrimEnd('?', '!', '.', ',', ':', '*', '_', '~'))];
        Assert.NotEmpty(references);
        Assert.All(references, reference => Assert.Equal("v" + Version, reference));

        // Code is not a link, even where it looks like one, as in d["k"](1). A code span becomes a word,
        // so that a label such as [`Execute`] stays a label.
        string[] targets = [.. Link.Matches(Code.Replace(s_readme, "code")).Select(match => match.Groups["target"].Value)];
        Assert.True(targets.Length > 10);
        Assert.All(targets, target => Assert.Matches(AbsoluteOrInPage, target));
    }
}
