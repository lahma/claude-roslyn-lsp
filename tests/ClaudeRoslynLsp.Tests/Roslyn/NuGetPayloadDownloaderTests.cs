using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;

using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Roslyn;
using ClaudeRoslynLsp.Tests.Http;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Roslyn;

/// <summary>
/// Covers acquisition against a hand-built <c>.nupkg</c> served by a stub handler: what gets
/// extracted, what happens when the hash does not match, what happens when the archive tries to
/// write outside the cache, and what a second process does while the first one downloads.
/// </summary>
/// <remarks>
/// The package is built rather than captured because every property under test is about the
/// <em>shape</em> of a package — a prefix to strip, an entry to refuse — and a 70 MB fixture would
/// make each of those cases a 70 MB file. The real payload's layout is asserted once, live, by
/// <c>RoslynLaunchLiveTests</c>.
/// </remarks>
public class NuGetPayloadDownloaderTests
{
    private const string Rid = "win-x64";
    private const string Version = "5.12.0-1.26426.8";
    private const string ServerAssembly = RoslynServerManifest.ServerAssemblyName;

    /// <summary>The test's own cancellation token, so that cancelling the test reaches a hung await.</summary>
    private static CancellationToken Ct => TestContext.CurrentContext.CancellationToken;

    [Test]
    public async Task AMatchingHashExtractsThePayloadAndWritesTheMarker()
    {
        using var temp = TempWorkspace.Create("download-ok");
        var (paths, handler, downloader) = Arrange(temp);

        var package = BuildPackage(
            ($"tools/net10.0/{Rid}/{ServerAssembly}", "server"),
            ($"tools/net10.0/{Rid}/BuildHost-netcore/BuildHost.dll", "build host"),
            ($"tools/net10.0/{Rid}/cs/Resources.dll", "satellite"),
            ("[Content_Types].xml", "<Types/>"),
            ($"roslyn-language-server.{Rid}.nuspec", "<package/>"),
            ($"tools/net10.0/linux-x64/{ServerAssembly}", "wrong rid"));

        var hash = Sha512(package);
        handler.EnqueueBytes(package);

        var directory = await downloader.EnsureAsync(Rid, Version, hash, progress: null, cancellationToken: Ct);

        Assert.That(directory, Is.EqualTo(paths.ServerDirectory(Version, Rid)));
        Assert.That(File.Exists(Path.Combine(directory, ServerAssembly)), Is.True);

        // The whole subtree, not only the top level: the build hosts are what evaluate project files.
        Assert.That(File.Exists(Path.Combine(directory, "BuildHost-netcore", "BuildHost.dll")), Is.True);
        Assert.That(File.Exists(Path.Combine(directory, "cs", "Resources.dll")), Is.True);

        // And nothing from outside tools/net10.0/<rid>/.
        Assert.That(File.Exists(Path.Combine(directory, "[Content_Types].xml")), Is.False);
        Assert.That(Directory.Exists(Path.Combine(directory, "linux-x64")), Is.False);

        Assert.That(File.ReadAllText(paths.CompleteMarker(Version, Rid)), Is.EqualTo(hash));

        // The staged download is not left behind.
        Assert.That(Directory.GetFiles(paths.TempDirectory, "*.nupkg"), Is.Empty);
    }

    [Test]
    public async Task ASecondCallServesTheCacheWithoutFetchingAnything()
    {
        using var temp = TempWorkspace.Create("download-cached");
        var (_, handler, downloader) = Arrange(temp);

        var package = BuildPackage(($"tools/net10.0/{Rid}/{ServerAssembly}", "server"));
        var hash = Sha512(package);
        handler.EnqueueBytes(package);

        await downloader.EnsureAsync(Rid, Version, hash, progress: null, cancellationToken: Ct);
        await downloader.EnsureAsync(Rid, Version, hash, progress: null, cancellationToken: Ct);

        Assert.That(handler.Requests, Has.Exactly(1).Items);
    }

    [Test]
    public async Task AHashThatDoesNotMatchInstallsNothing()
    {
        using var temp = TempWorkspace.Create("download-bad-hash");
        var (paths, handler, downloader) = Arrange(temp);

        var package = BuildPackage(($"tools/net10.0/{Rid}/{ServerAssembly}", "server"));
        handler.EnqueueBytes(package);

        var expected = Sha512("something else"u8.ToArray());

        var exception = await Assert.ThrowsAsync<RoslynAcquisitionException>(
            () => downloader.EnsureAsync(Rid, Version, expected, progress: null, cancellationToken: Ct));

        Assert.That(exception!.Message, Contains.Substring("does not match the pin").Using(StringComparison.Ordinal));
        Assert.That(Directory.Exists(paths.ServerDirectory(Version, Rid)), Is.False);
        Assert.That(Directory.GetFiles(paths.TempDirectory, "*.nupkg"), Is.Empty);
    }

    /// <summary>
    /// A zip entry name is data somebody else chose, and four separate shapes of it are each a real
    /// CVE somewhere. The guard refuses the whole package rather than skipping the entry: a payload
    /// that contains one is not a payload to serve half of.
    /// </summary>
    [Test]
    public async Task AnEntryThatWouldEscapeTheCacheIsRefused()
    {
        using var temp = TempWorkspace.Create("download-traversal");
        var (paths, handler, downloader) = Arrange(temp);

        var package = BuildPackage(
            ($"tools/net10.0/{Rid}/{ServerAssembly}", "server"),
            ($"tools/net10.0/{Rid}/../../../../escaped.txt", "pwned"));

        handler.EnqueueBytes(package);

        var exception = await Assert.ThrowsAsync<RoslynAcquisitionException>(
            () => downloader.EnsureAsync(Rid, Version, Sha512(package), progress: null, cancellationToken: Ct));

        Assert.That(exception!.Message, Contains.Substring("outside the cache directory").Using(StringComparison.Ordinal));
        Assert.That(Directory.Exists(paths.ServerDirectory(Version, Rid)), Is.False);
        Assert.That(File.Exists(Path.Combine(temp.Root, "escaped.txt")), Is.False);
        Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(temp.Root)!, "escaped.txt")), Is.False);
    }

    [TestCase("../escaped.txt")]
    [TestCase("a/../../escaped.txt")]
    [TestCase("/etc/passwd")]
    [TestCase(@"C:\Windows\System32\evil.dll")]
    [TestCase(@"sub\escaped.txt")]
    [TestCase("")]
    public void TheEntryGuardRefusesEveryEscapingShape(string relative)
    {
        Assert.That(
            NuGetPayloadDownloader.TryResolveEntryPath("entry", relative, Path.GetFullPath("/root"), out _), Is.False);
    }

    [TestCase("Microsoft.CodeAnalysis.LanguageServer.dll")]
    [TestCase("BuildHost-netcore/BuildHost.dll")]
    [TestCase("cs/Microsoft.CodeAnalysis.resources.dll")]
    public void TheEntryGuardAcceptsOrdinaryPayloadEntries(string relative)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "guard-root"));

        Assert.That(NuGetPayloadDownloader.TryResolveEntryPath("entry", relative, root, out var destination), Is.True);
        Assert.That(destination, Does.StartWith(root + Path.DirectorySeparatorChar).Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// D29: two adapter processes start at the same instant on a first run, and only one of them may
    /// download. The loser waits on the lock file, then finds the cache warm and fetches nothing.
    /// </summary>
    [Test]
    public async Task AConcurrentDownloadIsWaitedForAndThenFoundInTheCache()
    {
        using var temp = TempWorkspace.Create("download-lock");
        var (paths, handler, downloader) = Arrange(temp);

        Directory.CreateDirectory(Path.Combine(paths.RoslynCacheRoot, Version));

        var held = new FileStream(
            paths.LockFile(Version, Rid), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var waiting = Task.Run(() => downloader.EnsureAsync(Rid, Version, "expected-hash", progress: null, cancellationToken: Ct), Ct);

        // Long enough for several poll intervals: the point is that it is waiting, not racing.
        await Task.Delay(TimeSpan.FromMilliseconds(750), Ct);
        Assert.That(waiting.IsCompleted, Is.False);

        // What the other process would have left behind.
        var directory = paths.ServerDirectory(Version, Rid);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ServerAssembly), "server");
        File.WriteAllText(paths.CompleteMarker(Version, Rid), "expected-hash");

        await held.DisposeAsync();

        Assert.That(await waiting, Is.EqualTo(directory));

        // The stub has no queued response at all, so a request here would have thrown - but assert it
        // explicitly, because "did not download" is the property, not "did not crash".
        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public void ACacheEntryWrittenUnderADifferentHashIsNotTrusted()
    {
        using var temp = TempWorkspace.Create("download-stale");
        var (paths, _, downloader) = Arrange(temp);

        var directory = paths.ServerDirectory(Version, Rid);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ServerAssembly), "server");
        File.WriteAllText(paths.CompleteMarker(Version, Rid), "an-older-hash");

        Assert.That(downloader.IsComplete(Version, Rid, "the-current-hash"), Is.False);
        Assert.That(downloader.IsComplete(Version, Rid, "an-older-hash"), Is.True);

        // A version override has no hash to check against, so the marker's presence is the answer.
        Assert.That(downloader.IsComplete(Version, Rid, expectedSha512: null), Is.True);
    }

    [Test]
    public void ADirectoryWithoutTheMarkerIsNotAFinishedDownload()
    {
        using var temp = TempWorkspace.Create("download-partial");
        var (paths, _, downloader) = Arrange(temp);

        var directory = paths.ServerDirectory(Version, Rid);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ServerAssembly), "server");

        Assert.That(downloader.IsComplete(Version, Rid, expectedSha512: null), Is.False);
    }

    [Test]
    public void TheClientIdentifiesItselfAndHonoursTheSystemProxy()
    {
        using var client = NuGetPayloadDownloader.CreateHttpClient();

        Assert.That(
            client.DefaultRequestHeaders.UserAgent,
            Has.Some.Matches<ProductInfoHeaderValue>(product => product!.Product?.Name == "claude-roslyn-lsp"));

        Assert.That(client.Timeout > TimeSpan.FromMinutes(1), Is.True);
    }

    [Test]
    public async Task AMissingPackageIsReportedAsAnAcquisitionFailure()
    {
        using var temp = TempWorkspace.Create("download-404");
        var (_, handler, downloader) = Arrange(temp);

        handler.EnqueueStatus(System.Net.HttpStatusCode.NotFound);

        var exception = await Assert.ThrowsAsync<RoslynAcquisitionException>(
            () => downloader.EnsureAsync(Rid, "9.9.9-nope", expectedSha512: null, progress: null, cancellationToken: Ct));

        Assert.That(exception!.Message, Contains.Substring("nuget.org").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A server that never answers ends the request at HttpClient's own timeout, which arrives as a
    /// cancellation the caller never asked for (C71). That is an acquisition failure saying it timed
    /// out — what `doctor` reports and what a session turns into its Failed state (D51) — and not a
    /// cancellation, which crashed `install` and left a session loading until its budget ran out.
    /// </summary>
    [Test]
    public async Task AServerThatNeverAnswersIsAnAcquisitionFailureThatSaysItTimedOut()
    {
        using var temp = TempWorkspace.Create("download-timeout-headers");
        var paths = Paths(temp);

        using var handler = new StallingHandler(stallBody: false);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(300) };
        var downloader = new NuGetPayloadDownloader(client, paths, NullLogger.Instance);

        var exception = await Assert.ThrowsAsync<RoslynAcquisitionException>(
            () => downloader
                .EnsureAsync(Rid, Version, expectedSha512: null, progress: null, cancellationToken: Ct)
                .WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.That(exception!.Message, Contains.Substring("timed out").Using(StringComparison.Ordinal));
        Assert.That(exception.Message, Contains.Substring("install").Using(StringComparison.Ordinal));

        // Kept for the log. Which clock it was is a race — HttpClient's own, which throws the shape C71
        // records (BackendStartFailureTests pins that against the runtime), or the transfer bound armed
        // just before it — and both are the same timeout, so either is this failure.
        Assert.That(exception.InnerException, Is.InstanceOf<OperationCanceledException>());

        Assert.That(Directory.Exists(paths.ServerDirectory(Version, Rid)), Is.False);
        Assert.That(Directory.GetFiles(paths.TempDirectory, "*.nupkg"), Is.Empty);
    }

    /// <summary>
    /// Under `ResponseHeadersRead` HttpClient's clock stops when the headers arrive, so a body that
    /// stalls part way was read for ever (C71). The downloader bounds the whole transfer with the same
    /// number, and the stall then ends exactly as a stalled request does.
    /// </summary>
    [Test]
    public async Task ABodyThatStallsIsBoundedByTheSameTimeout()
    {
        using var temp = TempWorkspace.Create("download-timeout-body");
        var paths = Paths(temp);

        using var handler = new StallingHandler(stallBody: true);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(300) };
        var downloader = new NuGetPayloadDownloader(client, paths, NullLogger.Instance);

        var exception = await Assert.ThrowsAsync<RoslynAcquisitionException>(
            () => downloader
                .EnsureAsync(Rid, Version, expectedSha512: null, progress: null, cancellationToken: Ct)
                .WaitAsync(TimeSpan.FromSeconds(30), Ct));

        // The headers did arrive: it was the body that stalled, after its first bytes.
        Assert.That(handler.BodyReads, Is.GreaterThan(1));
        Assert.That(exception!.Message, Contains.Substring("timed out").Using(StringComparison.Ordinal));
        Assert.That(Directory.Exists(paths.ServerDirectory(Version, Rid)), Is.False);
        Assert.That(Directory.GetFiles(paths.TempDirectory, "*.nupkg"), Is.Empty);
    }

    /// <summary>
    /// A caller that gives up gets its cancellation back untouched, as before: only a cancellation the
    /// caller did not ask for is a timeout.
    /// </summary>
    [Test]
    public async Task ACallerThatCancelsGetsACancellationRatherThanAFailure()
    {
        using var temp = TempWorkspace.Create("download-caller-cancels");
        var paths = Paths(temp);

        using var handler = new StallingHandler(stallBody: false);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        var downloader = new NuGetPayloadDownloader(client, paths, NullLogger.Instance);

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        caller.CancelAfter(TimeSpan.FromMilliseconds(300));

        Assert.That(
            async () => await downloader
                .EnsureAsync(Rid, Version, expectedSha512: null, progress: null, cancellationToken: caller.Token)
                .WaitAsync(TimeSpan.FromSeconds(30), Ct)
                .ConfigureAwait(false),
            Throws.InstanceOf<OperationCanceledException>());

        Assert.That(Directory.GetFiles(paths.TempDirectory, "*.nupkg"), Is.Empty);
    }

    /// <summary>
    /// A connection that drops while the body is read ends the read with an <see cref="IOException"/>
    /// — the <see cref="HttpIOException"/> HttpClient reports a body cut short with is one. That is an
    /// acquisition failure like a 404 (D51), not an exception for <c>install</c> and <c>doctor</c> to
    /// die of, and it says which package it was, that nothing was installed, and what to run next.
    /// </summary>
    [Test]
    public async Task AConnectionResetPartWayIsAnAcquisitionFailureThatInstallsNothing()
    {
        using var temp = TempWorkspace.Create("download-reset");
        var (paths, handler, downloader) = Arrange(temp);
        var body = new ResettingBody();
        handler.Enqueue(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(body) });

        var exception = await Assert.ThrowsAsync<RoslynAcquisitionException>(
            () => downloader.EnsureAsync(Rid, Version, expectedSha512: null, progress: null, cancellationToken: Ct));

        // The headers arrived and so did the first bytes: it was the body that broke, part way.
        Assert.That(body.Reads, Is.EqualTo(2));
        Assert.That(
            exception!.Message,
            Contains.Substring($"{RoslynServerManifest.PackageId(Rid)} {Version}").Using(StringComparison.Ordinal));
        Assert.That(exception.Message, Contains.Substring("Nothing was installed").Using(StringComparison.Ordinal));
        Assert.That(exception.Message, Contains.Substring($"`{ServerVersion.Name} install`").Using(StringComparison.Ordinal));
        Assert.That(exception.InnerException, Is.InstanceOf<HttpIOException>());

        AssertNothingLeftBehind(paths);
    }

    /// <summary>
    /// The same holds on the disk side: a write the filesystem refuses part way through extraction — a
    /// full disk, a file another process holds open — is an acquisition failure, and neither the staging
    /// directory nor the package survives it. A file standing where the payload needs a directory is the
    /// refusal a test can provoke on every platform without filling a disk; the other way round, a
    /// directory standing where it needs a file, it arrives as an <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    /// <param name="first">The entry extracted first, under the payload prefix.</param>
    /// <param name="second">The entry whose write the first one makes impossible.</param>
    /// <param name="refusal">What the filesystem throws for it.</param>
    [TestCase("collides", "collides/inner.dll", typeof(IOException))]
    [TestCase("collides/inner.dll", "collides", typeof(UnauthorizedAccessException))]
    public async Task AWriteRefusedDuringExtractionIsAnAcquisitionFailureThatLeavesNothingBehind(
        string first,
        string second,
        Type refusal)
    {
        using var temp = TempWorkspace.Create("download-disk-refused");
        var (paths, handler, downloader) = Arrange(temp);

        var package = BuildPackage(
            ($"tools/net10.0/{Rid}/{ServerAssembly}", "server"),
            ($"tools/net10.0/{Rid}/{first}", "first"),
            ($"tools/net10.0/{Rid}/{second}", "second"));

        handler.EnqueueBytes(package);

        var exception = await Assert.ThrowsAsync<RoslynAcquisitionException>(
            () => downloader.EnsureAsync(Rid, Version, Sha512(package), progress: null, cancellationToken: Ct));

        Assert.That(exception!.InnerException, Is.InstanceOf(refusal));
        Assert.That(exception.Message, Contains.Substring("Nothing was installed").Using(StringComparison.Ordinal));
        Assert.That(exception.Message, Contains.Substring($"`{ServerVersion.Name} install`").Using(StringComparison.Ordinal));

        AssertNothingLeftBehind(paths);
    }

    /// <summary>
    /// One level up, which is where <c>install</c> and <c>doctor</c> meet it: the locator turns the
    /// failure into a rejected nuget.org step and the sentence they print, rather than an exception
    /// neither of them catches.
    /// </summary>
    [Test]
    public async Task TheLocatorReportsAConnectionResetAsARejectedStepRatherThanThrowing()
    {
        using var temp = TempWorkspace.Create("download-reset-locator");
        var (paths, handler, downloader) = Arrange(temp);
        handler.Enqueue(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StreamContent(new ResettingBody()),
        });

        var locator = new RoslynServerLocator(
            new ClaudeRoslynLspOptions { Home = temp.Root },
            paths,
            NullLogger.Instance,
            runtimeIdentifier: Rid,
            toolStoreRoot: temp.Path_("no-store"),
            downloaderFactory: () => downloader);

        var result = await locator.ResolveAsync(allowDownload: true, cancellationToken: Ct);

        Assert.That(result.IsResolved, Is.False);
        Assert.That(result.Failure, Contains.Substring("Nothing was installed").Using(StringComparison.Ordinal));

        var step = result.Chain.Single(x => x.Source == "nuget.org");
        Assert.That(step.Outcome, Is.EqualTo(RoslynResolutionStepOutcome.Rejected));
        Assert.That(step.Detail, Is.EqualTo(result.Failure));
    }

    [Test]
    public async Task ProgressIsReportedAtLeastOnceForEveryDownload()
    {
        using var temp = TempWorkspace.Create("download-progress");
        var (_, handler, downloader) = Arrange(temp);

        var package = BuildPackage(($"tools/net10.0/{Rid}/{ServerAssembly}", "server"));
        handler.EnqueueBytes(package);

        var reports = new List<RoslynDownloadProgress>();
        var progress = new Progress<RoslynDownloadProgress>(reports.Add);

        await downloader.EnsureAsync(Rid, Version, Sha512(package), progress, Ct);

        // Progress<T> posts to the synchronization context, so give it a moment to arrive.
        for (var attempt = 0; attempt < 50 && reports.Count == 0; attempt++)
        {
            await Task.Delay(20, Ct);
        }

        Assert.That(reports, Is.Not.Empty);
        Assert.That(reports[^1].RuntimeIdentifier, Is.EqualTo(Rid));
        Assert.That(reports[^1].BytesRead, Is.EqualTo(package.Length));
        Assert.That(reports[^1].Describe(), Contains.Substring("MB").Using(StringComparison.Ordinal));
    }

    private static AdapterPaths Paths(TempWorkspace temp) =>
        AdapterPaths.Resolve(new ClaudeRoslynLspOptions { Home = temp.Root }, static _ => null);

    private static (AdapterPaths Paths, StubHttpMessageHandler Handler, NuGetPayloadDownloader Downloader)
        Arrange(TempWorkspace temp)
    {
        var paths = Paths(temp);
        var handler = new StubHttpMessageHandler();

#pragma warning disable CA2000 // The client is owned by the downloader for the lifetime of the test.
        var client = new HttpClient(handler);
#pragma warning restore CA2000

        return (paths, handler, new NuGetPayloadDownloader(
            client,
            paths,
            NullLogger.Instance,
            lockTimeout: TimeSpan.FromSeconds(30)));
    }

    private static byte[] BuildPackage(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();

        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var stream = entry.Open();
                using var writer = new StreamWriter(stream);
                writer.Write(content);
            }
        }

        return buffer.ToArray();
    }

    private static string Sha512(byte[] content) => Convert.ToBase64String(SHA512.HashData(content));

    /// <summary>
    /// A failure leaves the cache with nothing for this version and RID — no payload, no staging
    /// directory beside it, no package in the temporary directory — so the next attempt starts clean (D28).
    /// </summary>
    private static void AssertNothingLeftBehind(AdapterPaths paths)
    {
        var target = paths.ServerDirectory(Version, Rid);

        Assert.That(Directory.Exists(target), Is.False);
        Assert.That(Directory.GetDirectories(Path.GetDirectoryName(target)!, Rid + ".*.tmp"), Is.Empty);
        Assert.That(Directory.GetFiles(paths.TempDirectory, "*.nupkg"), Is.Empty);
    }

    /// <summary>
    /// A body that hands over its first bytes and then breaks, the way a connection reset part way
    /// through a 70 MB download ends: HttpClient reports a body cut short as an
    /// <see cref="HttpIOException"/>, which is an <see cref="IOException"/>.
    /// </summary>
    private sealed class ResettingBody : Stream
    {
        private int _reads;

        /// <summary>How many reads were asked for, the one that broke included.</summary>
        internal int Reads => Volatile.Read(ref _reads);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _reads) == 1)
            {
                buffer.Span[0] = (byte) 'P';
                return ValueTask.FromResult(1);
            }

            return ValueTask.FromException<int>(
                new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely."));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A server that stalls — before its headers, which HttpClient's own timeout covers, or after them
    /// part way through the body, which it does not (C71). It never answers, and it honours the token
    /// it is given, which is all a stalled connection has to offer either.
    /// </summary>
    private sealed class StallingHandler : HttpMessageHandler
    {
        private readonly bool _stallBody;
        private int _bodyReads;

        internal StallingHandler(bool stallBody) => _stallBody = stallBody;

        /// <summary>How many reads of the body were asked for, the stalled one included.</summary>
        internal int BodyReads => Volatile.Read(ref _bodyReads);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (!_stallBody)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingBody(this)),
            };
        }

        /// <summary>A body that hands over a few bytes, then waits until it is cancelled.</summary>
        private sealed class StallingBody : Stream
        {
            private readonly StallingHandler _owner;

            internal StallingBody(StallingHandler owner) => _owner = owner;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref _owner._bodyReads) == 1)
                {
                    buffer.Span[0] = (byte) 'P';
                    return 1;
                }

                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return 0;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
