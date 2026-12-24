// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitBranchStateCache.Diffs;

using System.Collections.Concurrent;
using System.Diagnostics;
using ktsu.GitBranchStateCache.Configuration;
using ktsu.GitBranchStateCache.Observability;
using Microsoft.Extensions.Options;

/// <summary>
/// An in-memory, least-recently-used cache of computed diffs.
/// </summary>
/// <remarks>
/// Keys are immutable commit ids, so an entry is never wrong and never needs invalidating. Bounded by
/// entry count rather than by memory, because the thing worth bounding is how many merge bases are
/// tracked at once and the size of any one diff is a property of the repository rather than of this
/// service.
/// <para>
/// Concurrent misses for the same key are coalesced. A whole team polling on the same thirty second
/// heartbeat and sharing one integration point is the expected load, so the first request after an
/// integration lands would otherwise start the same expensive computation once per client.
/// </para>
/// </remarks>
/// <param name="source">Computes a diff on a miss.</param>
/// <param name="metrics">Service counters.</param>
/// <param name="options">The configured options.</param>
public sealed class DiffCache(
	IDiffSource source,
	BranchStateMetrics metrics,
	IOptions<GitBranchStateCacheOptions> options) : IDiffCache
{
	/// <summary>
	/// The computation in flight for each key, completed with the leader's outcome, or with
	/// <see langword="null"/> when the leader was abandoned before it had one.
	/// </summary>
	/// <remarks>
	/// Its own coalescer rather than the <see cref="Coalescing.ISingleFlight"/> the mirror fetcher
	/// uses, because a follower here has to know why the leader failed, not only that it did. That
	/// ticket reports a bool, and a timeout reads the same as an abandoned leader through it, so every
	/// follower of a diff that had just timed out ran the same diff again (#63). Keeping the
	/// computations in a dictionary of its own also means a diff key and a repository key cannot
	/// collide however either is spelled.
	/// </remarks>
	private readonly ConcurrentDictionary<string, TaskCompletionSource<DiffOutcome?>> _inFlight =
		new(StringComparer.Ordinal);

	private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
	private readonly LinkedList<Entry> _recency = new();
	private readonly Lock _gate = new();

	/// <inheritdoc />
	public async Task<DiffOutcome> GetAsync(DiffKey key, string directory, CancellationToken cancellationToken)
	{
		Ensure.NotNull(key);

		string cacheKey = ToCacheKey(key);
		string upstream = UpstreamOf(key);

		if (TryRead(cacheKey) is IReadOnlyList<DiffEntry> cached)
		{
			metrics.RecordDiffCacheHit(upstream);
			return DiffOutcome.Success(cached);
		}

		TaskCompletionSource<DiffOutcome?> mine = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource<DiffOutcome?> flight = _inFlight.GetOrAdd(cacheKey, mine);

		if (!ReferenceEquals(flight, mine))
		{
			return await FollowAsync(flight, cacheKey, upstream, directory, key, cancellationToken)
				.ConfigureAwait(false);
		}

		try
		{
			DiffOutcome outcome = await ComputeAsync(cacheKey, upstream, directory, key, cancellationToken)
				.ConfigureAwait(false);

			mine.TrySetResult(outcome);
			return outcome;
		}
		finally
		{
			// A leader that never produced an outcome, because it was cancelled or threw, releases its
			// followers as abandoned rather than leaving them waiting for work that is no longer
			// happening. Only this flight's entry is removed, so a newer one for the key is untouched.
			mine.TrySetResult(null);
			_inFlight.TryRemove(new KeyValuePair<string, TaskCompletionSource<DiffOutcome?>>(cacheKey, mine));
		}
	}

	/// <summary>
	/// Waits for the leader of a computation and answers from what it found.
	/// </summary>
	/// <remarks>
	/// A leader that timed out has just shown that this exact diff does not fit the budget, so its
	/// followers report the timeout rather than each starting the same <c>git diff-tree</c> again.
	/// Recomputing there multiplied the load by the number of clients asking, and every one of them
	/// still timed out, after twice the budget. This is the decision the mirror fetcher already makes
	/// for a clone that did not finish.
	/// <para>
	/// Any other failure, a leader that was abandoned, and a leader that did not finish within the
	/// budget are still computed here. A follower that gave up in those cases would report a branch as
	/// failed that nothing had actually finished trying to answer for it.
	/// </para>
	/// </remarks>
	private async Task<DiffOutcome> FollowAsync(
		TaskCompletionSource<DiffOutcome?> flight,
		string cacheKey,
		string upstream,
		string directory,
		DiffKey key,
		CancellationToken cancellationToken)
	{
		DiffOutcome? leader;

		try
		{
			leader = await flight.Task
				.WaitAsync(options.Value.DiffTimeout, cancellationToken)
				.ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
			leader = null;
		}

		if (leader is { Succeeded: true })
		{
			metrics.RecordDiffCacheHit(upstream);
			return DiffOutcome.Success(TryRead(cacheKey) ?? leader.Entries!);
		}

		if (leader is { TimedOut: true })
		{
			metrics.RecordDiffFailure(upstream);
			return leader;
		}

		return await ComputeAsync(cacheKey, upstream, directory, key, cancellationToken)
			.ConfigureAwait(false);
	}

	private async Task<DiffOutcome> ComputeAsync(
		string cacheKey,
		string upstream,
		string directory,
		DiffKey key,
		CancellationToken cancellationToken)
	{
		long started = Stopwatch.GetTimestamp();

		DiffOutcome outcome = await source
			.ComputeAsync(directory, key.MergeBase, key.Tip, cancellationToken)
			.ConfigureAwait(false);

		if (!outcome.Succeeded)
		{
			metrics.RecordDiffFailure(upstream);
			return outcome;
		}

		metrics.RecordDiffComputed(upstream, Stopwatch.GetElapsedTime(started));
		Publish(cacheKey, outcome.Entries!);
		return outcome;
	}

	private IReadOnlyList<DiffEntry>? TryRead(string cacheKey)
	{
		lock (_gate)
		{
			if (!_entries.TryGetValue(cacheKey, out LinkedListNode<Entry>? node))
			{
				return null;
			}

			_recency.Remove(node);
			_recency.AddFirst(node);
			return node.Value.Paths;
		}
	}

	private void Publish(string cacheKey, IReadOnlyList<DiffEntry> paths)
	{
		lock (_gate)
		{
			if (_entries.TryGetValue(cacheKey, out LinkedListNode<Entry>? existing))
			{
				_recency.Remove(existing);
				_entries.Remove(cacheKey);
			}

			_entries[cacheKey] = _recency.AddFirst(new Entry(cacheKey, paths));

			while (_entries.Count > options.Value.MaxCachedDiffs && _recency.Last is LinkedListNode<Entry> oldest)
			{
				_recency.RemoveLast();
				_entries.Remove(oldest.Value.Key);
			}
		}
	}

	/// <summary>
	/// Renders a cache key.
	/// </summary>
	/// <remarks>
	/// The separator cannot appear in a repository path or an object id, so no two different triples
	/// can produce the same string.
	/// </remarks>
	private static string ToCacheKey(DiffKey key) => $"{key.Repository}\n{key.MergeBase}\n{key.Tip}";

	/// <summary>
	/// Recovers the upstream key from a repository identifier for metric tagging.
	/// </summary>
	/// <remarks>
	/// The repository identifier is the upstream key and the path joined, so the part before the first
	/// separator is the upstream. Only used as a metric tag, so an unexpected shape degrades to an
	/// unhelpful tag rather than to an error.
	/// </remarks>
	private static string UpstreamOf(DiffKey key)
	{
		int separator = key.Repository.IndexOf('\n', StringComparison.Ordinal);
		return separator > 0 ? key.Repository[..separator] : key.Repository;
	}

	private sealed record Entry(string Key, IReadOnlyList<DiffEntry> Paths);
}
