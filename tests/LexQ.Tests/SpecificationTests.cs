using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace LexQ.Tests;

public sealed partial class SpecificationTests
{
    /// <summary>A version as CONTRACT.md writes it, such as v1.2.3.</summary>
    [GeneratedRegex(@"\bv[0-9]+\.[0-9]+\.[0-9]+\b")]
    private static partial Regex Version { get; }

    /// <summary>
    /// Returns what is wrong with spec/ in a folder and with the version that its CONTRACT.md names, or
    /// null when nothing is.
    /// </summary>
    private static string? Check(string root)
    {
        FileSystemInfo[] entries = [.. new DirectoryInfo(Path.Combine(root, "spec")).GetFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal)];
        if (entries.FirstOrDefault(entry => entry is not FileInfo { LinkTarget: null }) is { } other)
        {
            return $"spec/{other.Name} is not a regular file";
        }
        string names = string.Join(' ', entries.Select(entry => entry.Name));
        if (names != "SPEC.md spec.lock values.json")
        {
            return $"spec/ holds {names}";
        }
        using JsonDocument spec = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "spec/spec.lock")));
        foreach (string name in new[] { "SPEC.md", "values.json" })
        {
            string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, "spec", name))));
            if (hash != spec.RootElement.GetProperty("files").GetProperty(name).GetProperty("sha256").GetString())
            {
                return $"spec/{name} is not the copy that spec/spec.lock records";
            }
        }
        string named = string.Join(' ', Version.Matches(File.ReadAllText(Path.Combine(root, "CONTRACT.md"))).Select(match => match.Value));
        return named == spec.RootElement.GetProperty("version").GetString() ? null : $"CONTRACT.md names {named}";
    }

    [Fact]
    public void TheSpecificationIsTheCopyThatContractMdNames() => Assert.Null(Check(Repository.Root));

    private static void ChangeOneByte(string file)
    {
        byte[] content = File.ReadAllBytes(file);
        content[0] ^= 1;
        File.WriteAllBytes(file, content);
    }

    private static readonly string s_version = JsonNode.Parse(Repository.Read("spec/spec.lock"))!["version"]!.GetValue<string>();

    private static readonly Dictionary<string, Action<string>> s_changes = new()
    {
        ["spec/SPEC.md is not the copy that spec/spec.lock records"] = root => ChangeOneByte(root + "/spec/SPEC.md"),
        ["spec/values.json is not the copy that spec/spec.lock records"] = root => ChangeOneByte(root + "/spec/values.json"),
        ["spec/SPEC.md is not a regular file"] = root =>
        {
            File.Move(root + "/spec/SPEC.md", root + "/SPEC.md");
            File.CreateSymbolicLink(root + "/spec/SPEC.md", root + "/SPEC.md");
        },
        ["spec/more is not a regular file"] = root => Directory.CreateDirectory(root + "/spec/more"),
        ["spec/ holds SPEC.md notes.md spec.lock values.json"] = root => File.WriteAllText(root + "/spec/notes.md", ""),
        ["spec/ holds SPEC.md spec.lock"] = root => File.Delete(root + "/spec/values.json"),
        ["CONTRACT.md names "] = root => File.WriteAllText(root + "/CONTRACT.md", ""),
        ["CONTRACT.md names v9.9.9"] = root => File.WriteAllText(root + "/CONTRACT.md", "It follows v9.9.9."),
        [$"CONTRACT.md names {s_version} {s_version}"] = root => File.WriteAllText(root + "/CONTRACT.md", $"{s_version}, {s_version}"),
    };

    public static TheoryData<string> Changes => [.. s_changes.Keys];

    [Theory]
    [MemberData(nameof(Changes))]
    public void AChangedCopyFailsTheCheck(string problem)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() && problem.Contains("SPEC.md is not a regular", StringComparison.Ordinal), "Windows can keep a program from making a link");
        DirectoryInfo root = Directory.CreateTempSubdirectory("lexq-");
        try
        {
            Directory.CreateDirectory(root + "/spec");
            foreach (string name in new[] { "spec/SPEC.md", "spec/spec.lock", "spec/values.json", "CONTRACT.md" })
            {
                File.Copy(Path.Combine(Repository.Root, name), Path.Combine(root.FullName, name));
            }
            Assert.Null(Check(root.FullName));
            s_changes[problem](root.FullName);
            Assert.Equal(problem, Check(root.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void TheClientKnowsOnlyCodesOfTheSpecification()
    {
        using JsonDocument values = JsonDocument.Parse(Repository.Read("spec/values.json"));
        string?[] codes = [.. values.RootElement.GetProperty("errorCodes").EnumerateArray().Select(each => each.GetProperty("code").GetString())];
        Assert.Subset(codes.ToHashSet(), new HashSet<string?> { Retry.KeyInUse, Retry.KeySpent, Retry.QuotaExceeded, Retry.ActionFailed });
    }

    [Fact]
    public void ThereIsAWaitBetweenEveryTwoAttempts() => Assert.Equal(Contract.MaxAttempts - 1, Contract.Backoff.Length);

    /// <summary>What a comment has besides its words: the slashes of each line, and its tags.</summary>
    [GeneratedRegex(@"^[ \t]*///?|</?c>", RegexOptions.Multiline)]
    private static partial Regex CommentMarks { get; }

    /// <summary>Space between two words, which can hold the end of a line.</summary>
    [GeneratedRegex(@"\s+")]
    private static partial Regex Space { get; }

    /// <summary>A status and an error code that go together, such as `400` (`P-015`).</summary>
    [GeneratedRegex(@"`(?<status>[0-9]{3})` (?:\(|with )`(?<code>[A-Z]+-[0-9]{3})`")]
    private static partial Regex StatusOfACode { get; }

    [Fact]
    public void TheDocumentationStatesTheValuesOfTheClient()
    {
        using JsonDocument values = JsonDocument.Parse(Repository.Read("spec/values.json"));
        JsonElement constants = values.RootElement.GetProperty("constants");
        int keyLength = constants.GetProperty("IDEMPOTENCY_KEY_MAX_LENGTH").GetInt32();
        int hours = constants.GetProperty("REPLAY_RETENTION_HOURS").GetInt32();
        int megabytes = constants.GetProperty("MAX_REQUEST_BODY_BYTES").GetInt32() / 1024 / 1024;
        int deadline = (int)Contract.DefaultDeadline.TotalSeconds;
        int attempt = (int)Contract.DefaultAttemptTimeout.TotalSeconds;
        int cooldown = (int)Contract.DefaultBreakerCooldown.TotalSeconds;
        int unused = (int)Sender.LongestUnused.TotalSeconds;
        string characters = LexqDecimal.MostCharacters.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        Assert.All(new (string File, string Statement)[]
        {
            ("src/LexQ/Options.cs", $"The URL that calls go to, {Contract.DefaultBaseUrl} by default"),
            ("src/LexQ/Options.cs", $"How long a call can take, {deadline} seconds by default"),
            ("src/LexQ/Options.cs", $"How long one attempt can take while retries are on, {attempt} seconds by default"),
            ("src/LexQ/Options.cs", $"How many counted calls in a row open the circuit breaker, {Contract.DefaultBreakerThreshold} by default"),
            ("src/LexQ/Options.cs", $"before it lets a trial call through, {cooldown} seconds by default"),
            ("src/LexQ/Options.cs", $"LexQ takes up to {keyLength} of them"),
            ("src/LexQ/LexqClient.cs", $"repeating the call with the same key within {hours} hours"),
            ("src/LexQ/LexqDecimal.cs", $"reads one of at most {characters} characters"),
            ("src/LexQ/LexqDecimal.cs", $"or it is longer than {characters} characters"),
            ("README.md", $"the limit of {Contract.MaxAttempts} attempts"),
            ("README.md", $"a call has a {deadline}-second deadline and {attempt} seconds per attempt"),
            ("README.md", $"after {Contract.DefaultBreakerThreshold} counted calls in a row, calls go straight to the fallback for {cooldown} seconds"),
            ("README.md", $"closes it when no call uses it for {unused} seconds"),
            ("README.md", $"LexQ takes up to {keyLength} of them"),
            ("README.md", $"repeating the call within {hours} hours"),
            ("README.md", $"repeating the call with that key within {hours} hours"),
            ("CONTRACT.md", $"at most {Sender.MostHeaderKilobytes / 1024} MiB of headers"),
            ("CONTRACT.md", $"LexQ takes a body of at most {megabytes} MB"),
            ("CONTRACT.md", $"a text of at most {characters} characters, as many as the client reads in a number"),
            ("CONTRACT.md", $"nest the request body more than {Contract.MaxRequestNestingDepth} levels deep"),
            ("CONTRACT.md", $"keeps up to {Sender.MostKept} connections open between calls. It closes one that no call uses for {unused} seconds, and sends no new request on one that is {(int)Sender.Lifetime.TotalMinutes} minutes old"),
        }, each => Assert.Contains(each.Statement, Space.Replace(CommentMarks.Replace(Repository.Read(each.File), ""), " "), StringComparison.Ordinal));

        var statuses = values.RootElement.GetProperty("errorCodes").EnumerateArray().ToDictionary(
            each => each.GetProperty("code").GetString()!, each => each.GetProperty("httpStatus").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture));
        MatchCollection stated = StatusOfACode.Matches(Space.Replace(Repository.Read("README.md"), " "));
        Assert.NotEmpty(stated);
        Assert.All(stated, each => Assert.Equal(statuses[each.Groups["code"].Value], each.Groups["status"].Value));
    }

    [Fact]
    public void TheDocumentationAndCINameTheOldestVersionOfNet()
    {
        string framework = XDocument.Parse(Repository.Read("Directory.Build.props")).Descendants("TargetFramework").Single().Value;
        string oldest = Regex.Match(framework, @"^net([0-9]+)\.0$").Groups[1].Value;
        Assert.NotEmpty(oldest);
        Assert.All(new (string File, string Statement)[]
        {
            ("README.md", $"It needs .NET {oldest} or later"),
            ("README.md", $"The tests need the .NET {oldest} SDK or later"),
            (".github/workflows/ci.yml", $"dotnet: [\"{oldest}\", "),
        }, each => Assert.Contains(each.Statement, Space.Replace(Repository.Read(each.File), " "), StringComparison.Ordinal));
    }
}
