using System.Diagnostics;

namespace LexQ.Tests;

/// <summary>
/// Runs a test in a process of its own, for what .NET reads once per process or what all calls of a
/// process share. Such a test is explicit, so no other run includes it.
/// </summary>
internal static class AnotherProcess
{
    /// <summary>Runs the test and fails unless it passes.</summary>
    /// <param name="test">The class of the test.</param>
    /// <param name="method">Its name.</param>
    /// <param name="environment">The variables to set for the process, or to remove where the value is null.</param>
    internal static async Task RunAsync(Type test, string method, params (string Name, string? Value)[] environment)
    {
        string program = Environment.ProcessPath!;
        string[] run = Path.GetFileNameWithoutExtension(program) == "dotnet" ? ["exec", test.Assembly.Location] : [];
        var start = new ProcessStartInfo(program, [.. run, "-noLogo", "-explicit", "only", "-method", $"{test.FullName}.{method}"])
        {
            RedirectStandardOutput = true,
        };
        foreach ((string name, string? value) in environment)
        {
            start.Environment[name] = value;
        }
        using Process other = Process.Start(start)!;
        string output = await other.StandardOutput.ReadToEndAsync();
        await other.WaitForExitAsync();
        Assert.True(other.ExitCode == 0, output);
    }
}
