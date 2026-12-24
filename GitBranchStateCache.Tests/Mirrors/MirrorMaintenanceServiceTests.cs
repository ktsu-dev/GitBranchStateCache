// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitBranchStateCache.Tests.Mirrors;

using System.Diagnostics.Metrics;
using System.IO.Abstractions;
using ktsu.GitBranchStateCache.Coalescing;
using ktsu.GitBranchStateCache.Configuration;
using ktsu.GitBranchStateCache.Mirrors;
using ktsu.GitBranchStateCache.Observability;
using ktsu.GitBranchStateCache.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Testably.Abstractions.Testing;

[TestClass]
public class MirrorMaintenanceServiceTests
{
	/// <summary>Gets or sets the context MSTest supplies, used for the run's cancellation token.</summary>
	public TestContext TestContext { get; set; } = null!;

	private static readonly string Root = Path.Combine(
		Path.GetPathRoot(Path.GetTempPath()) ?? Path.DirectorySeparatorChar.ToString(),
		"gitbranchstatecache-sweep");

	private static (MirrorMaintenanceService Service, MirrorStore Store, MockFileSystem FileSystem, FakeTimeProvider Time)
		Build(TimeSpan? idleMaxAge = null, string? unreadable = null)
	{
		MockFileSystem fileSystem = new();
		fileSystem.Directory.CreateDirectory(Root);

		// What the service sees. The tests seed through the mock directly.
		IFileSystem seen = fileSystem;
		if (unreadable is not null)
		{
			fileSystem.Directory.CreateDirectory(unreadable);
			seen = UnreadableDirectoryFileSystem.Wrap(fileSystem, unreadable);
		}

		FakeTimeProvider time = new(new DateTimeOffset(2026, 8, 19, 9, 47, 0, TimeSpan.Zero));
		IOptions<GitBranchStateCacheOptions> options = Options.Create(new GitBranchStateCacheOptions
		{
			MirrorRoot = Root,
			MirrorIdleMaxAge = idleMaxAge ?? TimeSpan.FromDays(30),
		});

		MirrorStore store = new(seen, options, time);

		ServiceCollection services = new();
		services.AddMetrics();
		IMeterFactory meterFactory = services.BuildServiceProvider().GetRequiredService<IMeterFactory>();

		MirrorMaintenanceService service = new(
			store,
			seen,
			new BranchStateMetrics(meterFactory),
			options,
			time,
			NullLogger<MirrorMaintenanceService>.Instance);

		return (service, store, fileSystem, time);
	}

	/// <summary>
	/// Builds a fetcher sharing the sweep's store, filesystem and clock, so the two race for real.
	/// </summary>
	private static MirrorFetcher BuildFetcher(
		FakeGitRunner runner,
		MirrorStore store,
		MockFileSystem fileSystem,
		FakeTimeProvider time)
	{
		IOptions<GitBranchStateCacheOptions> options = Options.Create(new GitBranchStateCacheOptions
		{
			MirrorRoot = Root,
		});

		ServiceCollection services = new();
		services.AddMetrics();
		IMeterFactory meterFactory = services.BuildServiceProvider().GetRequiredService<IMeterFactory>();

		return new MirrorFetcher(
			runner,
			store,
			fileSystem,
			new SingleFlight(),
			new BranchStateMetrics(meterFactory),
			options,
			time,
			new FakeHostApplicationLifetime(),
			NullLogger<MirrorFetcher>.Instance);
	}

	private static string Seed(MirrorStore store, MockFileSystem fileSystem, string repositoryPath)
	{
		store.TryResolve(new MirrorKey("github", repositoryPath), out string? directory);
		fileSystem.Directory.CreateDirectory(fileSystem.Path.Combine(directory!, "objects"));
		fileSystem.File.WriteAllText(fileSystem.Path.Combine(directory!, "objects", "pack"), "some bytes");
		fileSystem.File.WriteAllText(fileSystem.Path.Combine(directory!, "HEAD"), "ref: refs/heads/main\n");
		return directory!;
	}

	[TestMethod]
	public void Sweep_AMirrorStillBeingQueried_IsKept()
	{
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.FromDays(30));

		string directory = Seed(store, fileSystem, "studio/game.git");
		store.MarkUsed(directory);
		time.Advance(TimeSpan.FromDays(29));

		service.Sweep();

		Assert.IsTrue(store.Exists(directory));
	}

	[TestMethod]
	public void Sweep_AMirrorNobodyHasQueriedForTooLong_IsRemoved()
	{
		// The allow-list bounds which repositories may ever be mirrored, but not for how long. Without
		// this, disk use only ever ratchets upwards.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.FromDays(30));

		string directory = Seed(store, fileSystem, "studio/game.git");
		store.MarkUsed(directory);
		time.Advance(TimeSpan.FromDays(31));

		service.Sweep();

		// Deleting is the cheapest possible way to be wrong: the next request clones it again.
		Assert.IsFalse(store.Exists(directory));
	}

	[TestMethod]
	public void Sweep_WithReapingDisabled_KeepsEverything()
	{
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.Zero);

		string directory = Seed(store, fileSystem, "studio/game.git");
		store.MarkUsed(directory);
		time.Advance(TimeSpan.FromDays(3650));

		service.Sweep();

		Assert.IsTrue(store.Exists(directory));
	}

	[TestMethod]
	public void Sweep_AMirrorWithNoMarkers_FallsBackToWhenItWasCreated()
	{
		// A mirror created by a deployment that predates the markers would otherwise look infinitely
		// old and be deleted on the first sweep after an upgrade.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, _) =
			Build(TimeSpan.FromDays(30));

		string directory = Seed(store, fileSystem, "studio/game.git");

		service.Sweep();

		Assert.IsTrue(store.Exists(directory));
	}

	[TestMethod]
	public async Task Sweep_WhileAFetchIsRunningAgainstAnIdleMirror_KeepsTheMirrorAndLetsTheFetchFinishAsync()
	{
		// A fetch of a large repository can run for the whole of FetchTimeout, and the sweep ticks on its
		// own schedule. If the mirror only records the fetch once it succeeds, a sweep landing in that
		// window reads the pre-fetch markers, judges the mirror idle, and recursively deletes the very
		// directory git has open as its working directory.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.FromDays(30));

		string directory = Seed(store, fileSystem, "studio/game.git");
		store.MarkUsed(directory);
		store.MarkFetched(directory);
		time.Advance(TimeSpan.FromDays(31));

		TaskCompletionSource fetchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource fetchMayFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);

		FakeGitRunner runner = new()
		{
			Before = async _ =>
			{
				fetchStarted.TrySetResult();
				await fetchMayFinish.Task.ConfigureAwait(false);
			},
		};

		MirrorFetcher fetcher = BuildFetcher(runner, store, fileSystem, time);

		Task<MirrorFetchResult> fetch = fetcher.EnsureCurrentAsync(
			new MirrorKey("github", "studio/game.git"),
			directory,
			new Uri("https://forge.example/studio/game.git"),
			new Uri("https://forge.example"),
			authorization: null,
			TestContext.CancellationTokenSource.Token);

		await fetchStarted.Task.ConfigureAwait(false);

		service.Sweep();

		// Checked while the fetch is still blocked, so what is seen is the sweep's doing and not
		// anything the fetch does once it finishes.
		bool survived = fileSystem.File.Exists(fileSystem.Path.Combine(directory, "objects", "pack"));

		fetchMayFinish.TrySetResult();
		MirrorFetchResult result = await fetch.ConfigureAwait(false);

		Assert.IsTrue(survived, "The sweep reaped a mirror that a fetch had open as its working directory.");
		Assert.AreEqual(MirrorFetchStatus.Current, result.Status);
		Assert.AreEqual(1, runner.CountOf("fetch"));
	}

	[TestMethod]
	public void Sweep_AMirrorFetchedRecentlyButNotYetRecordedAsUsed_IsKept()
	{
		// A request whose refs are already current returns without fetching and records its own use only
		// once it has been answered. In that window the fetch marker is fresh and the use marker is not,
		// so a sweep reading only the use marker reaps a mirror that is being read from right now.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.FromDays(30));

		string directory = Seed(store, fileSystem, "studio/game.git");
		store.MarkUsed(directory);
		time.Advance(TimeSpan.FromDays(31));
		store.MarkFetched(directory);

		service.Sweep();

		Assert.IsTrue(store.Exists(directory));
	}

	[TestMethod]
	public void Sweep_ARepositoryNamedMirrorStillBeingQueried_IsKept()
	{
		// studio/mirror is stored at studio/mirror.git/mirror.git. The outer directory never carries a
		// marker, so if it were treated as a mirror it would look idle from the day it was created and
		// be reaped along with the live mirror inside it.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.FromDays(30));

		string directory = Seed(store, fileSystem, "studio/mirror.git");

		// The mock filesystem stamps creation times from the real clock, so pin the path segment's to
		// the fake one or it never looks old enough to be reaped.
		fileSystem.Directory.SetCreationTimeUtc(fileSystem.Path.GetDirectoryName(directory)!, time.GetUtcNow().UtcDateTime);
		time.Advance(TimeSpan.FromDays(40));
		store.MarkFetched(directory);
		store.MarkUsed(directory);

		service.Sweep();

		Assert.IsTrue(store.Exists(directory));
	}

	[TestMethod]
	public void Sweep_AnIdleMirrorHoldingALiveMirror_IsKept()
	{
		// studio is mirrored at studio/mirror.git and studio/mirror inside it. Reaping the idle outer
		// mirror would delete the inner one too.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.FromDays(30));

		string outer = Seed(store, fileSystem, "studio");
		store.MarkUsed(outer);
		string inner = Seed(store, fileSystem, "studio/mirror.git");
		time.Advance(TimeSpan.FromDays(40));
		store.MarkUsed(inner);

		service.Sweep();

		Assert.IsTrue(store.Exists(outer));
		Assert.IsTrue(store.Exists(inner));
	}

	[TestMethod]
	public void Sweep_LeavesTheMirrorsThatAreStillWanted()
	{
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.FromDays(30));

		string idle = Seed(store, fileSystem, "studio/old.git");
		store.MarkUsed(idle);
		time.Advance(TimeSpan.FromDays(31));

		string busy = Seed(store, fileSystem, "studio/game.git");
		store.MarkUsed(busy);

		service.Sweep();

		Assert.IsFalse(store.Exists(idle));
		Assert.IsTrue(store.Exists(busy));
	}

	/// <summary>
	/// Leaves a clone's staging directory beside where its mirror would go, dated as the clone started.
	/// </summary>
	private static string SeedStaging(MirrorStore store, MockFileSystem fileSystem, string repositoryPath, DateTimeOffset startedAt)
	{
		store.TryResolve(new MirrorKey("github", repositoryPath), out string? directory);
		string staging = $"{directory}.tmp-{Guid.NewGuid():N}";
		fileSystem.Directory.CreateDirectory(fileSystem.Path.Combine(staging, "objects"));
		fileSystem.File.WriteAllText(fileSystem.Path.Combine(staging, "objects", "pack"), "partial clone");
		fileSystem.Directory.SetCreationTimeUtc(staging, startedAt.UtcDateTime);
		fileSystem.Directory.SetLastWriteTimeUtc(staging, startedAt.UtcDateTime);
		return staging;
	}

	[TestMethod]
	public void Sweep_AStagingDirectoryLeftByADeadClone_IsRemoved()
	{
		// A process killed mid-clone never runs the finally that discards its staging directory, and
		// nothing else would ever look for it.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build();

		string staging = SeedStaging(store, fileSystem, "studio/game.git", time.GetUtcNow());
		time.Advance(TimeSpan.FromDays(1));

		service.Sweep();

		Assert.IsFalse(fileSystem.Directory.Exists(staging));
	}

	[TestMethod]
	public void Sweep_WithReapingDisabled_StillRemovesADeadClonesStagingDirectory()
	{
		// Keeping every mirror is a choice about mirrors. A staging directory is not one.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.Zero);

		string staging = SeedStaging(store, fileSystem, "studio/game.git", time.GetUtcNow());
		time.Advance(TimeSpan.FromDays(1));

		service.Sweep();

		Assert.IsFalse(fileSystem.Directory.Exists(staging));
	}

	[TestMethod]
	public void Sweep_AStagingDirectoryOfACloneStillRunning_IsKept()
	{
		// A clone may run for the whole of FetchTimeout, so its staging directory is live until then.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build();

		string staging = SeedStaging(store, fileSystem, "studio/game.git", time.GetUtcNow());
		time.Advance(new GitBranchStateCacheOptions().FetchTimeout);

		service.Sweep();

		Assert.IsTrue(fileSystem.Directory.Exists(staging));
	}

	[TestMethod]
	public void Sweep_ARepositoryPathSegmentThatLooksLikeStaging_IsKept()
	{
		// Only the exact name a clone gives its staging directory counts. A repository path segment
		// that merely starts the same way holds a live mirror.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build();

		string directory = Seed(store, fileSystem, "studio/mirror.git.tmp-old/game.git");
		store.MarkUsed(directory);
		time.Advance(TimeSpan.FromDays(1));
		store.MarkUsed(directory);

		service.Sweep();

		Assert.IsTrue(store.Exists(directory));
	}

	[TestMethod]
	public void EnumerateStaging_FindsOnlyCloneStagingDirectories()
	{
		(_, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) = Build();

		string staging = SeedStaging(store, fileSystem, "studio/game.git", time.GetUtcNow());
		Seed(store, fileSystem, "studio/tools.git");
		Seed(store, fileSystem, "studio/mirror.git.tmp-notaguid/game.git");

		CollectionAssert.AreEqual(new[] { staging }, store.EnumerateStaging().ToArray());
	}

	[TestMethod]
	public void Sweep_AStagingNamedDirectoryHoldingAMirror_IsKept()
	{
		// However unlikely the name, a directory with a mirror inside it is a repository path segment,
		// and deleting it would take a live mirror with it.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build();

		string segment = $"mirror.git.tmp-{Guid.NewGuid():N}";
		string directory = Seed(store, fileSystem, $"studio/{segment}/game.git");
		string parent = fileSystem.Path.GetDirectoryName(directory)!;
		fileSystem.Directory.SetCreationTimeUtc(parent, time.GetUtcNow().UtcDateTime);
		fileSystem.Directory.SetLastWriteTimeUtc(parent, time.GetUtcNow().UtcDateTime);
		time.Advance(TimeSpan.FromDays(1));
		store.MarkUsed(directory);

		service.Sweep();

		Assert.IsTrue(store.Exists(directory));
	}

	/// <summary>
	/// Seeds a bare mirror whose upstream has a branch with the given name, stored as a loose ref.
	/// </summary>
	private static (string Mirror, string Ref) SeedMirrorWithBranch(MirrorStore store, MockFileSystem fileSystem, string branch, DateTimeOffset at)
	{
		string directory = Seed(store, fileSystem, "studio/game.git");
		fileSystem.File.WriteAllText(fileSystem.Path.Combine(directory, "HEAD"), "ref: refs/heads/main");
		string reference = fileSystem.Path.Combine([directory, "refs", "heads", .. branch.Split('/')]);
		fileSystem.Directory.CreateDirectory(fileSystem.Path.GetDirectoryName(reference)!);
		fileSystem.File.WriteAllText(reference, "0123456789abcdef0123456789abcdef01234567");

		for (string? parent = fileSystem.Path.GetDirectoryName(reference); parent is not null && parent != directory; parent = fileSystem.Path.GetDirectoryName(parent))
		{
			fileSystem.Directory.SetCreationTimeUtc(parent, at.UtcDateTime);
			fileSystem.Directory.SetLastWriteTimeUtc(parent, at.UtcDateTime);
		}

		return (directory, reference);
	}

	[TestMethod]
	public void Sweep_ABranchNamedLikeStaging_KeepsItsRef()
	{
		// #143: the staging sweep took refs/heads/mirror.git.tmp-<guid> for a dead clone's staging
		// directory and deleted the branch from the live mirror about 13 minutes after it arrived.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build();

		(string directory, string reference) = SeedMirrorWithBranch(
			store, fileSystem, "mirror.git.tmp-0123456789abcdef0123456789abcdef/feature", time.GetUtcNow());
		store.MarkFetched(directory);
		time.Advance(TimeSpan.FromMinutes(13));
		store.MarkUsed(directory);

		service.Sweep();

		Assert.IsTrue(fileSystem.File.Exists(reference));
	}

	[TestMethod]
	public void Sweep_ABranchNamedLikeAMirror_KeepsItsRef()
	{
		// #140: refs/heads/mirror.git was taken for an idle mirror with no markers and reaped.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build();

		(string directory, string reference) = SeedMirrorWithBranch(store, fileSystem, "mirror.git/feature", time.GetUtcNow());
		time.Advance(TimeSpan.FromDays(31));
		store.MarkUsed(directory);

		service.Sweep();

		Assert.IsTrue(fileSystem.File.Exists(reference));
	}

	[TestMethod]
	public void Sweep_AnIdleMirrorWithABranchNamedLikeAMirror_IsReaped()
	{
		// #140: the branch's directory counted as a mirror nested inside the real one, so the real
		// mirror was never reaped, however long it sat idle.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build();

		(string directory, _) = SeedMirrorWithBranch(store, fileSystem, "mirror.git/feature", time.GetUtcNow());
		store.MarkUsed(directory);
		time.Advance(TimeSpan.FromDays(31));

		service.Sweep();

		Assert.IsFalse(store.Exists(directory));
	}

	/// <summary>
	/// Seeds the mirror of <c>studio/mirror.git/refs/tools</c>, a repository whose path runs through
	/// a <c>mirror.git</c> segment followed by <c>refs</c>, as a bare repository, and dates the
	/// segment directories above it as created at <paramref name="at"/>.
	/// </summary>
	private static string SeedMirrorUnderAMirrorGitRefsSegment(MirrorStore store, MockFileSystem fileSystem, DateTimeOffset at)
	{
		string directory = Seed(store, fileSystem, "studio/mirror.git/refs/tools");
		fileSystem.File.WriteAllText(fileSystem.Path.Combine(directory, "HEAD"), "ref: refs/heads/main");

		for (string? parent = fileSystem.Path.GetDirectoryName(directory); parent is not null && parent.Length > Root.Length; parent = fileSystem.Path.GetDirectoryName(parent))
		{
			fileSystem.Directory.SetCreationTimeUtc(parent, at.UtcDateTime);
		}

		return directory;
	}

	[TestMethod]
	public void Sweep_ARepositoryPathThroughMirrorGitRefs_IsKeptWhileInUse()
	{
		// #163: the studio/mirror.git segment was taken for a mirror holding refs/tools/mirror.git as
		// a branch ref, so the live mirror was dropped, the segment was listed in its place, and
		// 30 days after the segment was created it was reaped with the live mirror inside.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.FromDays(30));

		string directory = SeedMirrorUnderAMirrorGitRefsSegment(store, fileSystem, time.GetUtcNow());
		time.Advance(TimeSpan.FromDays(40));
		store.MarkFetched(directory);
		store.MarkUsed(directory);

		service.Sweep();

		Assert.IsTrue(store.Exists(directory), "The live mirror was deleted by the sweep.");
		CollectionAssert.AreEqual(new[] { directory }, store.Enumerate().ToArray());
	}

	[TestMethod]
	public void Sweep_AStagingDirectoryBesideAMirrorUnderAMirrorGitRefsSegment_IsRemoved()
	{
		// #163: a dead clone's staging directory beside that mirror was taken for a branch ref of the
		// segment, so it was never swept.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build();

		string directory = SeedMirrorUnderAMirrorGitRefsSegment(store, fileSystem, time.GetUtcNow());
		string staging = SeedStaging(store, fileSystem, "studio/mirror.git/refs/tools", time.GetUtcNow());
		time.Advance(TimeSpan.FromDays(1));
		store.MarkUsed(directory);

		service.Sweep();

		Assert.IsFalse(fileSystem.Directory.Exists(staging));
		Assert.IsTrue(store.Exists(directory));
	}

	private static readonly string LostAndFound = Path.Combine(Root, "lost+found");

	[TestMethod]
	public void Sweep_WithAnUnreadableDirectoryUnderTheRoot_StillReapsIdleMirrorsAndDeadStaging()
	{
		// mkfs.ext4 leaves a root-only lost+found at the top of a dedicated volume. A service running
		// as another user can't list it, and that one directory must not stop every sweep.
		(MirrorMaintenanceService service, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) =
			Build(TimeSpan.FromDays(30), LostAndFound);

		string directory = Seed(store, fileSystem, "studio/game.git");
		store.MarkUsed(directory);
		string staging = SeedStaging(store, fileSystem, "studio/tools.git", time.GetUtcNow());
		time.Advance(TimeSpan.FromDays(31));

		service.Sweep();

		Assert.IsFalse(store.Exists(directory));
		Assert.IsFalse(fileSystem.Directory.Exists(staging));
	}

	[TestMethod]
	public void Enumerate_WithAnUnreadableDirectoryUnderTheRoot_FindsTheMirrorsItCanRead()
	{
		(_, MirrorStore store, MockFileSystem fileSystem, FakeTimeProvider time) = Build(unreadable: LostAndFound);

		string directory = Seed(store, fileSystem, "studio/game.git");
		string staging = SeedStaging(store, fileSystem, "studio/tools.git", time.GetUtcNow());

		CollectionAssert.AreEqual(new[] { directory }, store.Enumerate().ToArray());
		CollectionAssert.AreEqual(new[] { staging }, store.EnumerateStaging().ToArray());
	}
}
