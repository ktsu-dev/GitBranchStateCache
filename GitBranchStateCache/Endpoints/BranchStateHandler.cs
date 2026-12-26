// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitBranchStateCache.Endpoints;

using System.Text;
using System.Text.Json;
using ktsu.GitBranchStateCache.Admission;
using ktsu.GitBranchStateCache.Configuration;
using ktsu.GitBranchStateCache.Diffs;
using ktsu.GitBranchStateCache.Git;
using ktsu.GitBranchStateCache.Mirrors;
using ktsu.GitBranchStateCache.Observability;
using ktsu.GitBranchStateCache.Refs;
using ktsu.GitBranchStateCache.Upstreams;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Answers the branch state and branch listing endpoints.
/// </summary>
/// <remarks>
/// The order of the checks at the top of every request is the safety property, and it is worth
/// stating because reordering any of it changes what this service is:
/// <list type="number">
/// <item>The upstream must be one this deployment is configured for.</item>
/// <item>The repository must be allow-listed. This runs <em>before</em> anything reaches the forge,
/// so an unlisted repository produces no upstream call at all and this service cannot be used as an
/// oracle for which repositories a credential can read.</item>
/// <item>The caller's own credential must be proven against the forge, with no path that admits
/// without a successful upstream call.</item>
/// <item>Only then is a mirror created, fetched, or read.</item>
/// </list>
/// </remarks>
/// <param name="registry">Resolves upstream keys.</param>
/// <param name="allowList">Decides which repositories may be mirrored.</param>
/// <param name="mirrors">Locates mirrors.</param>
/// <param name="fetcher">Creates and refreshes mirrors.</param>
/// <param name="queries">Answers commit questions against a mirror.</param>
/// <param name="refs">Reads a mirror's branches.</param>
/// <param name="diffs">Computes and caches diffs.</param>
/// <param name="admission">Proves credentials against the upstream.</param>
/// <param name="metrics">Service counters.</param>
/// <param name="options">The configured options.</param>
/// <param name="logger">Logger.</param>
internal sealed class BranchStateHandler(
	IUpstreamRegistry registry,
	IRepositoryAllowList allowList,
	IMirrorStore mirrors,
	IMirrorFetcher fetcher,
	IMirrorQueries queries,
	IRefResolver refs,
	IDiffCache diffs,
	IAdmissionGate admission,
	BranchStateMetrics metrics,
	IOptions<GitBranchStateCacheOptions> options,
	ILogger<BranchStateHandler> logger)
{
	/// <summary>
	/// Answers one request.
	/// </summary>
	/// <param name="context">The request.</param>
	/// <returns>What to send back.</returns>
	public async Task<IResult> HandleAsync(HttpContext context)
	{
		Ensure.NotNull(context);

		StateRoute route = StateRouteParser.Parse(context.Request.Path.Value);

		if (route.Kind == StateRouteKind.Unknown)
		{
			return NotFound("no-such-route", "This is not a route this service serves.");
		}

		if (!IsExpectedMethod(route.Kind, context.Request.Method))
		{
			return Failure(
				StatusCodes.Status405MethodNotAllowed,
				"method-not-allowed",
				$"'{route.Kind}' is not addressed with {context.Request.Method}.");
		}

		if (Resolve(route) is not ResolvedRepository repository)
		{
			// One answer for an unknown upstream, an unlisted repository, and a repository path that
			// cannot be laid out on disk. They are different mistakes, and telling them apart would let
			// a caller enumerate what this deployment is configured for.
			return NotFound("no-such-repository", "This service does not serve that repository.");
		}

		string? authorization = context.Request.Headers.Authorization.ToString();
		CancellationToken cancellationToken = context.RequestAborted;

		AdmissionOutcome admitted = await admission.AdmitAsync(
			repository.Key.Upstream,
			repository.Key.RepositoryPath,
			repository.RepositoryUrl,
			repository.UpstreamBase,
			authorization,
			cancellationToken).ConfigureAwait(false);

		if (!admitted.Admitted)
		{
			return Failure(admitted.StatusCode, "not-admitted", admitted.Reason!);
		}

		return route.Kind == StateRouteKind.State
			? await HandleStateAsync(context, repository, authorization, cancellationToken).ConfigureAwait(false)
			: await HandleBranchesAsync(context, repository, authorization, cancellationToken).ConfigureAwait(false);
	}

	private async Task<IResult> HandleStateAsync(
		HttpContext context,
		ResolvedRepository repository,
		string? authorization,
		CancellationToken cancellationToken)
	{
		metrics.RecordStateRequest(repository.Key.Upstream);

		StateRequest? request;

		try
		{
			request = await JsonSerializer
				.DeserializeAsync(context.Request.Body, BranchStateJsonContext.Default.StateRequest, cancellationToken)
				.ConfigureAwait(false);
		}
		catch (JsonException failure)
		{
			return BadRequest($"The request body is not valid JSON: {failure.Message}");
		}

		if (request is null)
		{
			return BadRequest("The request body is empty.");
		}

		if (!ObjectId.IsValid(request.Base))
		{
			return BadRequest(
				"'base' must be a full git object id. Send the latest ancestor of HEAD that has been pushed, "
				+ "which 'git rev-parse @{upstream}' produces without touching the network.");
		}

		if (!TryParsePatterns(
			request.BranchPatterns,
			options.Value.MaxBranchPatternsPerRequest,
			out List<BranchPattern> patterns,
			out string? patternFailure))
		{
			return BadRequest(patternFailure!);
		}

		int limit = options.Value.MaxPathsPerRequest;

		if (request.Paths is not null && request.Paths.Count > limit)
		{
			return BadRequest($"'paths' named {request.Paths.Count} paths, and at most {limit} may be sent.");
		}

		if (!TryValidatePaths(request.Paths, out string? pathFailure))
		{
			return BadRequest(pathFailure!);
		}

		MirrorFetchResult mirror = await fetcher.EnsureCurrentAsync(
			repository.Key,
			repository.Directory,
			repository.RepositoryUrl,
			repository.UpstreamBase,
			authorization,
			cancellationToken).ConfigureAwait(false);

		if (mirror.Status == MirrorFetchStatus.Unavailable)
		{
			return Failure(StatusCodes.Status503ServiceUnavailable, "no-mirror", mirror.Failure!);
		}

		mirrors.MarkUsed(repository.Directory);

		if (await refs.ListAsync(repository.Directory, cancellationToken).ConfigureAwait(false)
			is not IReadOnlyList<BranchRef> everyBranch)
		{
			EndpointLog.RefsUnreadable(logger, repository.Key.RepositoryPath);
			return Failure(StatusCodes.Status502BadGateway, "refs-unreadable", "The mirror's refs could not be read.");
		}

		// Read once, into local variables. Everything below names these object ids explicitly and never
		// a branch, so a fetch landing mid-request cannot tear this answer.
		IReadOnlyList<BranchRef> matched = RefResolver.Match(everyBranch, patterns);

		if (!await queries.ContainsCommitAsync(repository.Directory, request.Base!, cancellationToken)
			.ConfigureAwait(false))
		{
			metrics.RecordUnknownBase(repository.Key.Upstream);
			EndpointLog.UnknownBase(logger, request.Base!, repository.Key.RepositoryPath);

			return Failure(
				StatusCodes.Status409Conflict,
				"unknown-base",
				"The mirror does not hold that commit, so no merge base can be computed against it. "
				+ "Fall back to the local computation for this cycle.",
				Summarize(matched));
		}

		try
		{
			return await BuildStateAsync(repository, request, matched, mirror, cancellationToken)
				.ConfigureAwait(false);
		}
		catch (DiffFormatException failure)
		{
			// The one per-branch problem that fails the whole request. Output this service cannot read
			// means it does not know what it is looking at, and answering anything from that position
			// risks reporting a path as unchanged because its record could not be parsed.
			EndpointLog.DiffUnreadable(logger, failure, repository.Key.RepositoryPath);

			return Failure(
				StatusCodes.Status502BadGateway,
				"diff-unreadable",
				"git produced diff output this service could not read, so no answer is given rather than "
				+ "an answer that might be missing a path.");
		}
	}

	private async Task<IResult> BuildStateAsync(
		ResolvedRepository repository,
		StateRequest request,
		IReadOnlyList<BranchRef> branches,
		MirrorFetchResult mirror,
		CancellationToken cancellationToken)
	{
		HashSet<string>? wanted = request.Paths is not null
			? new HashSet<string>(request.Paths, StringComparer.Ordinal)
			: null;

		Dictionary<string, List<PathChange>> collected = new(StringComparer.Ordinal);
		List<BranchState> answered = [];
		int limit = options.Value.MaxPathsPerRequest;
		bool partial = false;
		bool truncated = false;

		BranchWork[] work = await WorkOnAllAsync(repository, request.Base!, branches, cancellationToken)
			.ConfigureAwait(false);

		for (int index = 0; index < branches.Count; index++)
		{
			BranchRef branch = branches[index];
			string? mergeBase = work[index].MergeBase;

			if (mergeBase is null)
			{
				partial = true;
				answered.Add(new BranchState(branch.Name, branch.Tip, null, "no-merge-base"));
				EndpointLog.BranchFailed(logger, branch.Name, repository.Key.RepositoryPath, "no merge base");
				continue;
			}

			DiffOutcome diff = work[index].Diff!;

			if (!diff.Succeeded)
			{
				partial = true;
				// A fixed code, never the failure text: a client decides "retry later" against "something
				// is broken" by comparing it, and git's stderr names mirror paths and changes with the git
				// version. The text goes to the log instead (#126).
				answered.Add(new BranchState(branch.Name, branch.Tip, mergeBase, diff.TimedOut ? "timeout" : "diff-failed"));
				EndpointLog.BranchFailed(logger, branch.Name, repository.Key.RepositoryPath, diff.Failure!);
				continue;
			}

			answered.Add(new BranchState(branch.Name, branch.Tip, mergeBase, null));
			truncated |= Collect(diff.Entries!, branch.Name, wanted, limit, collected);
		}

		if (truncated)
		{
			EndpointLog.ResponseTruncated(logger, repository.Key.RepositoryPath, limit);
		}

		metrics.RecordPathsReturned(repository.Key.Upstream, collected.Count);

		return Results.Json(
			new StateResponse(
				request.Base!,
				answered,
				collected.ToDictionary(
					pair => pair.Key,
					pair => (IReadOnlyList<PathChange>)pair.Value,
					StringComparer.Ordinal),
				mirror.RefsAsOf,
				partial,
				truncated),
			BranchStateJsonContext.Default.StateResponse);
	}

	/// <summary>
	/// Finds every branch's merge base and diff, several at a time.
	/// </summary>
	/// <remarks>
	/// Each branch's work is independent of every other's, and on a cold cache each step is a git
	/// process, so they run side by side. The results are indexed like the branches, so the answer is
	/// assembled in the order the branches matched however the work happened to finish.
	/// </remarks>
	private async Task<BranchWork[]> WorkOnAllAsync(
		ResolvedRepository repository,
		string clientBase,
		IReadOnlyList<BranchRef> branches,
		CancellationToken cancellationToken)
	{
		BranchWork[] work = new BranchWork[branches.Count];

		await Parallel.ForEachAsync(
			Enumerable.Range(0, branches.Count),
			new ParallelOptions
			{
				MaxDegreeOfParallelism = options.Value.MaxConcurrentBranchQueries,
				CancellationToken = cancellationToken,
			},
			async (index, token) => work[index] = await WorkOnAsync(repository, clientBase, branches[index], token)
				.ConfigureAwait(false)).ConfigureAwait(false);

		return work;
	}

	/// <summary>
	/// Finds one branch's merge base with the client's base, and its diff from there.
	/// </summary>
	private async Task<BranchWork> WorkOnAsync(
		ResolvedRepository repository,
		string clientBase,
		BranchRef branch,
		CancellationToken cancellationToken)
	{
		string? mergeBase = await queries
			.FindMergeBaseAsync(repository.Directory, clientBase, branch.Tip, cancellationToken)
			.ConfigureAwait(false);

		return mergeBase is null
			? new BranchWork(null, null)
			: new BranchWork(mergeBase, await ComputeAsync(repository, mergeBase, branch, cancellationToken).ConfigureAwait(false));
	}

	/// <summary>
	/// One branch's merge base, and its diff when there is a merge base to diff from.
	/// </summary>
	private readonly record struct BranchWork(string? MergeBase, DiffOutcome? Diff);

	/// <summary>
	/// Computes one branch's diff.
	/// </summary>
	/// <remarks>
	/// Unreadable output is deliberately not caught here. Every other per-branch failure leaves the
	/// client knowing that branch was not answered for, and is reported as such; output this service
	/// cannot read is not scoped to a branch, so it is allowed to reach the caller of this method and
	/// fail the request.
	/// </remarks>
	private Task<DiffOutcome> ComputeAsync(
		ResolvedRepository repository,
		string mergeBase,
		BranchRef branch,
		CancellationToken cancellationToken) =>
		diffs.GetAsync(
			new DiffKey(repository.Key.ToFlightKey(), mergeBase, branch.Tip),
			repository.Directory,
			cancellationToken);

	/// <summary>
	/// Folds one branch's changed paths into the response, and reports whether the limit was reached.
	/// </summary>
	private static bool Collect(
		IReadOnlyList<DiffEntry> entries,
		string branch,
		HashSet<string>? wanted,
		int limit,
		Dictionary<string, List<PathChange>> collected)
	{
		bool truncated = false;

		foreach (DiffEntry entry in entries)
		{
			if (wanted is not null && !wanted.Contains(entry.Path))
			{
				continue;
			}

			if (!collected.TryGetValue(entry.Path, out List<PathChange>? changes))
			{
				if (collected.Count >= limit)
				{
					// Stop naming new paths, but keep going: a path already in the response still wants
					// every branch that carries it, or a client would be told about one branch and not
					// another for the same asset.
					truncated = true;
					continue;
				}

				changes = [];
				collected[entry.Path] = changes;
			}

			changes.Add(new PathChange(branch, entry.Blob, entry.Status.ToString()));
		}

		return truncated;
	}

	private async Task<IResult> HandleBranchesAsync(
		HttpContext context,
		ResolvedRepository repository,
		string? authorization,
		CancellationToken cancellationToken)
	{
		metrics.RecordBranchRequest(repository.Key.Upstream);

		string[] requested =
		[
			.. context.Request.Query["pattern"]
				.Where(pattern => !string.IsNullOrWhiteSpace(pattern))
				.Select(pattern => pattern!)
		];

		if (!TryParsePatterns(
			requested,
			options.Value.MaxBranchPatternsPerRequest,
			out List<BranchPattern> patterns,
			out string? patternFailure))
		{
			return BadRequest(patternFailure!);
		}

		MirrorFetchResult mirror = await fetcher.EnsureCurrentAsync(
			repository.Key,
			repository.Directory,
			repository.RepositoryUrl,
			repository.UpstreamBase,
			authorization,
			cancellationToken).ConfigureAwait(false);

		if (mirror.Status == MirrorFetchStatus.Unavailable)
		{
			return Failure(StatusCodes.Status503ServiceUnavailable, "no-mirror", mirror.Failure!);
		}

		mirrors.MarkUsed(repository.Directory);

		if (await refs.ListAsync(repository.Directory, cancellationToken).ConfigureAwait(false)
			is not IReadOnlyList<BranchRef> everyBranch)
		{
			EndpointLog.RefsUnreadable(logger, repository.Key.RepositoryPath);
			return Failure(StatusCodes.Status502BadGateway, "refs-unreadable", "The mirror's refs could not be read.");
		}

		return Results.Json(
			new BranchesResponse(Summarize(RefResolver.Match(everyBranch, patterns)), mirror.RefsAsOf),
			BranchStateJsonContext.Default.BranchesResponse);
	}

	/// <summary>
	/// Resolves the upstream, the allow-list, the mirror location, and the upstream URL.
	/// </summary>
	/// <remarks>
	/// Every one of these has to pass before a single byte crosses the network, which is why they are
	/// together in one place rather than spread through the request path.
	/// </remarks>
	private ResolvedRepository? Resolve(StateRoute route)
	{
		if (!registry.TryResolve(route.Upstream, out Uri? upstreamBase))
		{
			EndpointLog.UnknownUpstream(logger, route.Upstream);
			return null;
		}

		if (!IsAscii(route.Upstream) || !IsAscii(route.RepositoryPath))
		{
			EndpointLog.NonAsciiRepositoryRefused(logger, route.RepositoryPath, route.Upstream);
			return null;
		}

		if (!allowList.IsAllowed(route.Upstream, route.RepositoryPath))
		{
			EndpointLog.RepositoryNotAllowed(logger, route.RepositoryPath, route.Upstream);
			return null;
		}

		MirrorKey key = new(Canonicalize(route.Upstream), WithoutGitSuffix(Canonicalize(route.RepositoryPath)));

		if (!mirrors.TryResolve(key, out string? directory))
		{
			EndpointLog.MirrorPathRefused(logger, route.RepositoryPath, route.Upstream);
			return null;
		}

		if (!UpstreamUrl.TryCombine(upstreamBase!, route.RepositoryPath, out Uri? repositoryUrl))
		{
			EndpointLog.UpstreamUrlRefused(logger, route.RepositoryPath, route.Upstream);
			return null;
		}

		return new ResolvedRepository(key, directory!, repositoryUrl!, upstreamBase!);
	}

	/// <summary>
	/// Reports whether a caller's upstream key or repository path is spelled entirely in ASCII.
	/// </summary>
	/// <remarks>
	/// <see cref="Canonicalize"/> and the allow-list fold more than ASCII case: <c>ToLowerInvariant</c>
	/// turns U+212A KELVIN SIGN into an ASCII <c>k</c>, and a case-insensitive invariant regex matches the
	/// two as well. The URL sent to the forge keeps the caller's spelling, so without this check
	/// <c>studio/bac&#x212A;end.git</c> passes an allow-list entry for <c>studio/backend.git</c>, is keyed
	/// as that repository's mirror, and is probed and cloned at the other spelling (#128). On a forge that
	/// treats the two as different repositories, that serves one repository's state to a caller who proved
	/// access only to the other, and a first request can clone the shared mirror from the wrong one.
	/// Refusing a non-ASCII spelling outright keeps the fold to the ASCII case differences
	/// <see cref="Canonicalize"/> exists for.
	/// </remarks>
	/// <param name="segment">The upstream key or repository path as the caller spelled it.</param>
	/// <returns><see langword="true"/> when every character is ASCII.</returns>
	private static bool IsAscii(string segment) => Ascii.IsValid(segment);

	/// <summary>
	/// Reduces one half of a <see cref="MirrorKey"/> — the upstream key or the repository path — to the
	/// one spelling this service knows it by.
	/// </summary>
	/// <remarks>
	/// This exists because the upstream resolution and the allow-list immediately above it both match
	/// case insensitively, deliberately and for good reasons of their own, while every identity derived
	/// from the key afterwards compares ordinally: the mirror directory on a case-sensitive volume, the
	/// coalescing key that keeps concurrent work on one repository to a single fetch, the diff cache key
	/// built from it, and the admission key. Pass the caller's literal spelling on and one repository
	/// addressed two ways is two mirrors on disk, fetched twice per heartbeat, diffed twice, and probed
	/// twice — which is the duplication this service exists to remove, reintroduced by a difference the
	/// checks above have already ruled irrelevant. So it is canonicalised once, here, at the only point
	/// that decides what a request is about. Removing this does not simplify anything; it silently
	/// doubles the cost of every repository whose callers do not agree on casing.
	/// <para>
	/// Both halves of the key go through this, and for the same reason. Canonicalising only the
	/// repository path leaves the identical duplication reachable through the upstream key instead,
	/// because <see cref="IUpstreamRegistry.TryResolve"/> and <see cref="IRepositoryAllowList.IsAllowed"/>
	/// accept <c>GitHub</c> and <c>github</c> as one configured upstream while everything downstream of
	/// them tells the two apart.
	/// </para>
	/// <para>
	/// Only this service's own bookkeeping is canonicalised. What is sent to the forge keeps the
	/// caller's spelling, because the forge is the authority on how it spells its own repository names
	/// and this service should not be rewriting a URL on its behalf. The upstream key never reaches the
	/// forge at all: the base URL comes from configuration, not from the caller's segment.
	/// </para>
	/// </remarks>
	/// <param name="segment">The upstream key or repository path as the caller spelled it.</param>
	/// <returns>The spelling this service records the request under.</returns>
	private static string Canonicalize(string segment) => segment.ToLowerInvariant();

	/// <summary>
	/// Drops a single trailing <c>.git</c> from a canonicalised repository path, so that
	/// <c>studio/game</c> and <c>studio/game.git</c> are recorded as the one repository they are.
	/// </summary>
	/// <remarks>
	/// Remotes are routinely cloned both ways, and a wildcard allow-list admits both, so this is the same
	/// duplication <see cref="Canonicalize"/> removes for casing, reached through a suffix instead: two
	/// mirrors, two fetches, two diff cache entries and two admission probes for one repository. Like
	/// casing, it is removed from this service's bookkeeping only; the URL sent to the forge keeps the
	/// caller's spelling. A path whose last segment is nothing but <c>.git</c> is left alone, because
	/// stripping it would leave an empty segment that names a different repository or none at all.
	/// </remarks>
	/// <param name="repositoryPath">The repository path, already canonicalised.</param>
	/// <returns>The path without its trailing <c>.git</c>, or the path unchanged if it has none.</returns>
	private static string WithoutGitSuffix(string repositoryPath)
	{
		const string Suffix = ".git";
		int stem = repositoryPath.Length - Suffix.Length;

		return stem > 0
			&& repositoryPath[stem - 1] != '/'
			&& repositoryPath.EndsWith(Suffix, StringComparison.Ordinal)
				? repositoryPath[..stem]
				: repositoryPath;
	}

	private static bool TryParsePatterns(
		IReadOnlyList<string>? requested,
		int limit,
		out List<BranchPattern> patterns,
		out string? failure)
	{
		patterns = [];
		failure = null;

		if (requested is null || requested.Count == 0)
		{
			failure = "At least one branch pattern is required.";
			return false;
		}

		if (requested.Count > limit)
		{
			failure = $"The request named {requested.Count} branch patterns, and at most {limit} may be sent.";
			return false;
		}

		foreach (string pattern in requested)
		{
			if (!BranchPattern.TryParse(pattern, out BranchPattern? parsed, out string? reason))
			{
				failure = $"'{pattern}' is not a usable branch pattern: {reason}.";
				return false;
			}

			patterns.Add(parsed!);
		}

		return true;
	}

	/// <summary>
	/// Refuses any requested path that is not in git's form, so it cannot be answered as unchanged.
	/// </summary>
	/// <remarks>
	/// Requested paths are matched exactly against what git diff-tree prints: repository-relative,
	/// forward slashes, no leading slash or "./". A path in any other form never matches, and would get
	/// the answer that means "unchanged on every queried branch", which is the silent stale-asset
	/// failure this service exists to prevent. Refusing beats normalising, because the server cannot
	/// know what the client's root is.
	/// </remarks>
	private static bool TryValidatePaths(IReadOnlyList<string>? requested, out string? failure)
	{
		failure = null;

		if (requested is null)
		{
			return true;
		}

		foreach (string? path in requested)
		{
			if (DescribeNonGitPath(path) is string reason)
			{
				failure = $"'paths' entry '{path}' {reason}. Send repository-relative paths with forward "
					+ "slashes, as git prints them (for example 'Content/Maps/Foo.umap'); matching is case-sensitive.";
				return false;
			}
		}

		return true;
	}

	private static string? DescribeNonGitPath(string? path)
	{
		if (string.IsNullOrEmpty(path))
		{
			return "is empty";
		}

		if (path.Contains('\\', StringComparison.Ordinal))
		{
			return "contains a backslash";
		}

		if (path[0] == '/')
		{
			return "starts with '/'";
		}

		if (path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]))
		{
			return "starts with a drive letter";
		}

		foreach (string segment in path.Split('/'))
		{
			if (segment.Length == 0)
			{
				return "has an empty segment";
			}

			if (segment is "." or "..")
			{
				return $"has a '{segment}' segment";
			}
		}

		return null;
	}

	private static IReadOnlyList<BranchSummary> Summarize(IReadOnlyList<BranchRef> branches) =>
		[.. branches.Select(branch => new BranchSummary(branch.Name, branch.Tip))];

	private static bool IsExpectedMethod(StateRouteKind kind, string method) => kind switch
	{
		StateRouteKind.State => HttpMethods.IsPost(method),
		StateRouteKind.Branches => HttpMethods.IsGet(method),
		_ => false,
	};

	private static IResult NotFound(string error, string message) =>
		Failure(StatusCodes.Status404NotFound, error, message);

	private static IResult BadRequest(string message) =>
		Failure(StatusCodes.Status400BadRequest, "bad-request", message);

	private static IResult Failure(
		int statusCode,
		string error,
		string message,
		IReadOnlyList<BranchSummary>? branches = null) =>
		Results.Json(
			new ErrorResponse(error, message, branches),
			BranchStateJsonContext.Default.ErrorResponse,
			statusCode: statusCode);
}
