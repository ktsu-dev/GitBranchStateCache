// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitBranchStateCache.Configuration;

using ktsu.GitBranchStateCache.Mirrors;
using ktsu.GitBranchStateCache.Upstreams;
using Microsoft.Extensions.Options;

/// <summary>
/// Validates <see cref="GitBranchStateCacheOptions"/> at startup.
/// </summary>
/// <remarks>
/// Every problem is collected rather than reported one at a time, because an operator fixing
/// configuration by trial and error across restarts is a poor use of their afternoon. Mirror root
/// writability is checked separately, since touching the filesystem from an options validator runs at
/// an awkward point in the host lifetime.
/// </remarks>
public sealed class GitBranchStateCacheOptionsValidator : IValidateOptions<GitBranchStateCacheOptions>
{
	/// <summary>
	/// The longest duration <see cref="CancellationTokenSource"/>, <see cref="Task.WaitAsync(TimeSpan)"/>
	/// and <see cref="PeriodicTimer"/> accept: <c>uint.MaxValue - 1</c> milliseconds, about 49.7 days.
	/// </summary>
	internal static readonly TimeSpan MaxTimerDuration = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, GitBranchStateCacheOptions options)
	{
		Ensure.NotNull(options);

		List<string> failures = [];

		ValidateUpstreams(options, failures);
		ValidateMirror(options, failures);
		ValidateTimings(options, failures);
		ValidateLimits(options, failures);

		return failures.Count == 0
			? ValidateOptionsResult.Success
			: ValidateOptionsResult.Fail(failures);
	}

	private static void ValidateUpstreams(GitBranchStateCacheOptions options, List<string> failures)
	{
		if (options.Upstreams.Count == 0)
		{
			failures.Add($"{GitBranchStateCacheOptions.SectionName}:Upstreams must contain at least one upstream.");
		}

		foreach ((string key, UpstreamOptions upstream) in options.Upstreams)
		{
			if (!IsAbsoluteHttpUrl(upstream.BaseUrl))
			{
				failures.Add(
					$"{GitBranchStateCacheOptions.SectionName}:Upstreams:{key}:BaseUrl must be an absolute http or https URL, but was '{upstream.BaseUrl}'.");
			}

			// Request routing lowercases the key before the mirror store sees it, so it is checked that way.
			if (!MirrorStore.IsSafeSegment(key.ToLowerInvariant()))
			{
				failures.Add(
					$"{GitBranchStateCacheOptions.SectionName}:Upstreams:{key} is not a usable upstream key: it becomes a directory "
					+ "name under MirrorRoot, so it may contain only ASCII letters, digits, '.', '_' and '-', "
					+ "and may not start with '.' or '-'.");
			}

			ValidateRepositories(key, upstream, failures);
		}
	}

	/// <summary>
	/// Requires each upstream to say which repositories it may mirror.
	/// </summary>
	/// <remarks>
	/// Required rather than defaulting to everything, and unlike <c>ktsu.GitLfsCache</c> there is no
	/// wildcard meaning everything. The object cache's worst case for an unlisted repository is cache
	/// warmth spent on content nobody wanted; this service's worst case is a permanent clone of a
	/// repository it was never deployed for, created by a single request and never evicted. That is
	/// why the message names a concrete example rather than an escape hatch: there is none.
	/// </remarks>
	private static void ValidateRepositories(string key, UpstreamOptions upstream, List<string> failures)
	{
		string setting = $"{GitBranchStateCacheOptions.SectionName}:Upstreams:{key}:Repositories";

		if (upstream.Repositories.Count == 0)
		{
			failures.Add(
				$"{setting} must contain at least one repository path pattern, for example 'studio/game.git'. "
				+ "There is no pattern meaning every repository: one request creates a permanent mirror clone.");
			return;
		}

		for (int index = 0; index < upstream.Repositories.Count; index++)
		{
			if (!RepositoryPattern.TryParse(upstream.Repositories[index], out _, out string? failure))
			{
				failures.Add($"{setting}[{index}] {failure}, but was '{upstream.Repositories[index]}'.");
			}
			else if (FirstSegmentNoMirrorCanHave(upstream.Repositories[index]) is string segment)
			{
				failures.Add(
					$"{setting}[{index}] names the path segment '{segment}', which this service cannot lay out as a mirror "
					+ "directory, so every request for a repository it matches would be refused. A segment may contain only "
					+ $"ASCII letters, digits, '.', '_' and '-', and may not start with '.' or '-'. The pattern was '{upstream.Repositories[index]}'.");
			}
		}
	}

	/// <summary>
	/// Finds the first segment of an allow-list pattern that no repository path it matches could be
	/// mirrored under.
	/// </summary>
	/// <remarks>
	/// The mirror store refuses any path segment outside a small character set, which keeps every
	/// mirror readable on the volume and keeps traversal out of the filesystem. Without this check a
	/// pattern such as <c>My Project/_git/game</c>, which an Azure DevOps project name produces,
	/// passed startup validation, and then every request for it was answered 404. A literal segment is
	/// checked as it stands. A wildcard segment is checked for its literal characters only, since every
	/// segment it matches contains them.
	/// </remarks>
	/// <param name="pattern">The allow-list pattern, already accepted by <see cref="RepositoryPattern.TryParse(string?, out RepositoryPattern?, out string?)"/>.</param>
	/// <returns>The offending segment, or <see langword="null"/> when every segment can be laid out.</returns>
	private static string? FirstSegmentNoMirrorCanHave(string pattern)
	{
		foreach (string segment in pattern.Trim('/').Split('/'))
		{
			bool usable = segment.Contains('*', StringComparison.Ordinal)
				? segment.All(character => character == '*' || MirrorStore.IsSafeSegmentCharacter(character))
				: MirrorStore.IsSafeSegment(segment);

			if (!usable)
			{
				return segment;
			}
		}

		return null;
	}

	private static void ValidateMirror(GitBranchStateCacheOptions options, List<string> failures)
	{
		if (string.IsNullOrWhiteSpace(options.MirrorRoot))
		{
			failures.Add(
				$"{GitBranchStateCacheOptions.SectionName}:MirrorRoot must be set to an absolute directory path.");
		}
		else if (!Path.IsPathFullyQualified(options.MirrorRoot))
		{
			// Caught here rather than left to the mirror store, so a mistyped path becomes a startup
			// message naming the setting and showing the value rather than a constructor exception.
			failures.Add(
				$"{GitBranchStateCacheOptions.SectionName}:MirrorRoot must be a fully qualified absolute path for this platform, but was '{options.MirrorRoot}'.");
		}

		if (string.IsNullOrWhiteSpace(options.GitExecutable))
		{
			failures.Add($"{GitBranchStateCacheOptions.SectionName}:GitExecutable must not be empty.");
		}

		if (string.IsNullOrWhiteSpace(options.RemoteName)
			|| options.RemoteName.Contains('/', StringComparison.Ordinal))
		{
			failures.Add(
				$"{GitBranchStateCacheOptions.SectionName}:RemoteName must be a single path segment such as 'origin', but was '{options.RemoteName}'.");
		}
	}

	private static void ValidateTimings(GitBranchStateCacheOptions options, List<string> failures)
	{
		RequirePositive(options.RefsTtl, "RefsTtl", failures);
		RequirePositive(options.AdmissionTtl, "AdmissionTtl", failures);
		RequirePositiveTimerDuration(options.FetchTimeout, "FetchTimeout", failures);
		RequirePositiveTimerDuration(options.DiffTimeout, "DiffTimeout", failures);
		RequirePositiveTimerDuration(options.ProbeTimeout, "ProbeTimeout", failures);
		RequirePositiveTimerDuration(options.MaintenanceInterval, "MaintenanceInterval", failures);

		// Refs older than the authorization proving they may be read would mean serving state that
		// outlives the only evidence the caller was ever allowed to see it.
		if (options.RefsTtl > options.AdmissionTtl)
		{
			failures.Add(
				$"{GitBranchStateCacheOptions.SectionName}:RefsTtl ({options.RefsTtl}) must not exceed AdmissionTtl ({options.AdmissionTtl}), or branch state could outlive the authorization that permits reading it.");
		}

		// Zero turns serving stale refs off. A window reaching past AdmissionTtl is not refused, because
		// the fetcher caps it there, and refusing it would stop a deployment that already runs RefsTtl
		// close to AdmissionTtl from starting after the upgrade that introduced the default.
		if (options.RefsServeStaleFor < TimeSpan.Zero)
		{
			failures.Add(
				$"{GitBranchStateCacheOptions.SectionName}:RefsServeStaleFor must not be negative. Use zero to make every request past RefsTtl wait on its fetch.");
		}

		// Zero is the documented way to keep every mirror indefinitely, so only a negative value is a
		// mistake.
		if (options.MirrorIdleMaxAge < TimeSpan.Zero)
		{
			failures.Add(
				$"{GitBranchStateCacheOptions.SectionName}:MirrorIdleMaxAge must not be negative. Use zero to keep every mirror indefinitely.");
		}
	}

	private static void ValidateLimits(GitBranchStateCacheOptions options, List<string> failures)
	{
		if (options.MaxCachedDiffs <= 0)
		{
			failures.Add($"{GitBranchStateCacheOptions.SectionName}:MaxCachedDiffs must be greater than zero.");
		}

		if (options.MaxCachedMergeBases <= 0)
		{
			failures.Add($"{GitBranchStateCacheOptions.SectionName}:MaxCachedMergeBases must be greater than zero.");
		}

		if (options.MaxConcurrentBranchQueries <= 0)
		{
			failures.Add($"{GitBranchStateCacheOptions.SectionName}:MaxConcurrentBranchQueries must be greater than zero.");
		}

		if (options.MaxPathsPerRequest <= 0)
		{
			failures.Add($"{GitBranchStateCacheOptions.SectionName}:MaxPathsPerRequest must be greater than zero.");
		}

		if (options.MaxBranchPatternsPerRequest <= 0)
		{
			failures.Add($"{GitBranchStateCacheOptions.SectionName}:MaxBranchPatternsPerRequest must be greater than zero.");
		}
	}

	private static void RequirePositive(TimeSpan value, string setting, List<string> failures)
	{
		if (value <= TimeSpan.Zero)
		{
			failures.Add($"{GitBranchStateCacheOptions.SectionName}:{setting} must be greater than zero.");
		}
	}

	/// <summary>
	/// Requires a setting that is handed to a .NET timer to be positive and within
	/// <see cref="MaxTimerDuration"/>.
	/// </summary>
	/// <remarks>
	/// Without the upper bound, a value such as <c>365.00:00:00</c> meant as "effectively no timeout"
	/// passed validation and then threw <see cref="ArgumentOutOfRangeException"/> at startup or on every
	/// request that needed a fetch or a diff, rather than producing a message naming the setting.
	/// </remarks>
	private static void RequirePositiveTimerDuration(TimeSpan value, string setting, List<string> failures)
	{
		RequirePositive(value, setting, failures);
		if (value > MaxTimerDuration)
		{
			failures.Add(
				$"{GitBranchStateCacheOptions.SectionName}:{setting} ({value}) must not exceed {MaxTimerDuration}, the longest timeout .NET timers accept.");
		}
	}

	/// <summary>
	/// Reports whether a bound URL is absolute and addressable over HTTP.
	/// </summary>
	/// <remarks>
	/// The configuration binder accepts almost any string as a relative URI, so a typo lands here as a
	/// relative value rather than failing during binding. That is deliberate: it means the operator
	/// gets this message, naming the setting, rather than a binder exception.
	/// </remarks>
	private static bool IsAbsoluteHttpUrl(Uri? candidate) =>
		candidate is not null
		&& candidate.IsAbsoluteUri
		&& (candidate.Scheme == Uri.UriSchemeHttp || candidate.Scheme == Uri.UriSchemeHttps);
}
