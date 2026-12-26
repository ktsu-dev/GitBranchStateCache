// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitBranchStateCache.Tests.Deployment;

using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Checks the shipped Kubernetes manifest against the container image it runs.
/// </summary>
/// <remarks>
/// <c>deploy/container/Dockerfile</c> runs as <c>$APP_UID</c>, which the <c>aspnet:10.0-noble</c> image
/// sets to 1654. The image chowns the mirror root to that user, but the StatefulSet mounts a fresh
/// volume over it, and Kubernetes does not copy the image directory's ownership onto a volume. A
/// block-storage volume (EBS, PD, Azure Disk) comes up root-owned with mode 0755, so unless the pod
/// sets <c>fsGroup</c> the mirror startup check cannot write and the pod crash-loops. kind and
/// minikube hand out world-writable directories, so a local smoke test never shows it.
/// </remarks>
[TestClass]
public class StatefulSetManifestTests
{
	private const string ImageUserId = "1654";

	private static string[] ReadPodSecurityContext()
	{
		string manifest = Path.Combine(FindRepositoryRoot(), "deploy", "k8s", "statefulset.yaml");
		string[] lines = File.ReadAllLines(manifest);

		// The pod-level securityContext sits directly under the template's spec, at six spaces. The
		// container's own securityContext is deeper and does not count: fsGroup is pod-only.
		int start = Array.FindIndex(lines, line => line == "      securityContext:");
		Assert.IsGreaterThanOrEqualTo(0, start, "statefulset.yaml has no pod-level securityContext");

		return [.. lines
			.Skip(start + 1)
			.TakeWhile(line => line.StartsWith("        ", StringComparison.Ordinal))
			.Select(line => line.Trim())];
	}

	private static string FindRepositoryRoot()
	{
		for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
		{
			if (File.Exists(Path.Combine(directory.FullName, "GitBranchStateCache.slnx")))
			{
				return directory.FullName;
			}
		}

		throw new InvalidOperationException("Could not find GitBranchStateCache.slnx above the test output directory.");
	}

	[TestMethod]
	public void PodSecurityContext_SetsFsGroupToTheImageUser()
	{
		string[] context = ReadPodSecurityContext();

		CollectionAssert.Contains(context, $"fsGroup: {ImageUserId}");
	}

	[TestMethod]
	public void PodSecurityContext_NamesTheImageUserExplicitly()
	{
		string[] context = ReadPodSecurityContext();

		CollectionAssert.Contains(context, $"runAsUser: {ImageUserId}");
		CollectionAssert.Contains(context, $"runAsGroup: {ImageUserId}");
	}

	[TestMethod]
	public void PodSecurityContext_OnlyReownsTheVolumeWhenItsRootIsWrong()
	{
		string[] context = ReadPodSecurityContext();

		// Without this, kubelet re-chowns every file in every mirror on each pod start.
		CollectionAssert.Contains(context, "fsGroupChangePolicy: OnRootMismatch");
	}
}
