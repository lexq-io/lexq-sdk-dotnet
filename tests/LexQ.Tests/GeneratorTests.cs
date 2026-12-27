namespace LexQ.Tests;

public sealed class GeneratorTests
{
    private static readonly string s_values = Repository.Read("spec/values.json");

    [Fact]
    public void ContractCsIsWhatTheGeneratorWrites() =>
        Assert.True(GenerateContract.Render(s_values) == Repository.Read("src/LexQ/Contract.cs"), "Run dotnet run scripts/GenerateContract.cs from the root of the repository");

    [Theory]
    [InlineData("a default that the generator does not list", "\"maxAttempts\": 4,", "\"maxAttempts\": 4, \"maxTries\": 4,", "does not list the default maxTries")]
    [InlineData("a missing default", "\"maxAttempts\": 4,", "", "maxAttempts is missing")]
    [InlineData("a number that is zero", "\"maxAttempts\": 4,", "\"maxAttempts\": 0,", "maxAttempts is missing or has another form")]
    [InlineData("a number that is a string", "\"maxAttempts\": 4,", "\"maxAttempts\": \"4\",", "maxAttempts is missing or has another form")]
    [InlineData("a base URL without https", "\"https://api.lexq.io\"", "\"http://api.lexq.io\"", "baseUrl is missing or has another form")]
    [InlineData("a range that ends before it starts", "\"maxMs\": 100", "\"maxMs\": 10", "backoff is missing or has another form")]
    [InlineData("a missing constant", "\"MAX_REQUEST_NESTING_DEPTH\": 32,", "", "MAX_REQUEST_NESTING_DEPTH is missing")]
    public void ValuesOfAnotherFormFail(string name, string from, string to, string message)
    {
        Assert.True(s_values.Split(from).Length == 2, $"spec/values.json does not hold {from} once, for {name}");
        var error = Assert.Throws<InvalidDataException>(() => GenerateContract.Render(s_values.Replace(from, to, StringComparison.Ordinal)));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }
}
