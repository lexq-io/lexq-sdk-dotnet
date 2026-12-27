using System.Reflection;

namespace LexQ.Tests;

/// <summary>The files of the repository that the tests read.</summary>
internal static class Repository
{
    /// <summary>The folder of the repository, which the build writes into the test assembly.</summary>
    internal static string Root { get; } = typeof(Repository).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(entry => entry.Key == "Repository").Value!;

    internal static string Read(string name) => File.ReadAllText(Path.Combine(Root, name));
}
