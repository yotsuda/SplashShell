using Microsoft.Extensions.Configuration;

namespace SplashShell.Tests;

/// <summary>
/// Tests for the MCP server's host builder (#32): no configuration source
/// may be a file, since a file source with reloadOnChange watches the
/// client's whole workspace recursively and .NET's watcher can end the
/// process from its callback.
/// </summary>
public static class ServerHostTests
{
    public static void Run()
    {
        Console.WriteLine("=== ServerHost Tests ===");
        var pass = 0;
        var fail = 0;
        void Assert(bool condition, string name)
        {
            if (condition) { pass++; Console.WriteLine($"  PASS: {name}"); }
            else { fail++; Console.Error.WriteLine($"  FAIL: {name}"); }
        }

        var builder = SplashShell.Program.CreateServerBuilder();
        IConfigurationBuilder configuration = builder.Configuration;
        var fileSources = configuration.Sources.OfType<FileConfigurationSource>().ToList();
        Assert(fileSources.Count == 0,
            "host builder: no file configuration source (none to watch the working directory)");

        Console.WriteLine($"  Total: {pass} passed, {fail} failed");
        if (fail > 0) Environment.Exit(1);
    }
}
