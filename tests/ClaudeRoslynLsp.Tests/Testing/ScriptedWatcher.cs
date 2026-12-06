using System.Text;

using ClaudeRoslynLsp.Testing;

namespace ClaudeRoslynLsp.Tests.Testing;

/// <summary>
/// One <c>workspace/didChangeWatchedFiles</c> registration on a test's own workspace, for a scripted backend
/// whose owner must watch real files.
/// </summary>
/// <remarks>
/// The 5.12 startup registers the watchers of the WP0 machine, whose bases the bridge drops as outside the
/// root (C32), so a scripted session watches nothing by default. This step registers <c>**/*.cs</c> under
/// the given root once the solution is opened, which is when the real server registers its own.
/// </remarks>
internal static class ScriptedWatcher
{
    /// <summary>The step to add to a script's <c>Steps</c>.</summary>
    /// <param name="root">The workspace root, as a local path.</param>
    internal static FakeRoslynStep Registration(string root)
    {
        var baseUri = new Uri(root + Path.DirectorySeparatorChar).AbsoluteUri.TrimEnd('/');

        return new FakeRoslynStep(
            "solution/open",
            TimeSpan.Zero,
            Encoding.UTF8.GetBytes(
                $$$"""
                {"jsonrpc":"2.0","id":991,"method":"client/registerCapability","params":{"registrations":[{"id":"test-watcher","method":"workspace/didChangeWatchedFiles","registerOptions":{"watchers":[{"globPattern":{"baseUri":"{{{baseUri}}}","pattern":"**/*.cs"}}]}}]}}
                """));
    }
}
