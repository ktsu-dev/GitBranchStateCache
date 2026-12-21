// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitBranchStateCache.Tests.Fakes;

using Microsoft.Extensions.Logging;

/// <summary>
/// A logger provider that records every formatted message any of its loggers is given.
/// </summary>
/// <param name="messages">Where the messages go.</param>
internal sealed class ListLoggerProvider(List<string> messages) : ILoggerProvider
{
	public ILogger CreateLogger(string categoryName) => new ListLogger<ListLoggerProvider>(messages);

	public void Dispose()
	{
	}
}
