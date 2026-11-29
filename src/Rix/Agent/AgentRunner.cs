using Rix.CodingAgents;
using Rix.Api;
using Rix.Artifacts;
using Rix.Process;
using Rix.Repository;
using System.Diagnostics;
using System.Text.Json.Serialization;

namespace Rix.Agent;

[JsonSerializable(typeof(IAgentResult))]
[JsonSerializable(typeof(AgentSuccess))]
[JsonSerializable(typeof(AgentFailure))]
[JsonSerializable(typeof(SetupFailure))]
[JsonSerializable(typeof(PendingPr))]
[JsonSerializable(typeof(PendingPush))]
internal partial class AgentJsonContext : JsonSerializerContext { }

internal static class AgentRunner
{
    /// <summary>Runs the agent, leaves its output in <see cref="AgentConfig.OutputDir"/>, and writes
    /// the result to <see cref="ILog.WriteResult"/>. The writes happen here rather than in the caller
    /// because <c>result.json</c> and <c>transcript.md</c> are the run's product (see
    /// <see cref="AgentArtifacts"/>), and because every way the run can end - including a setup
    /// failure before the agent started - has to leave the same artifacts behind. The result line
    /// is written even when <c>result.json</c> was not, and is then the only copy of the outcome
    /// left.
    ///
    /// What the caller adds is a CLI's own: choosing an exit code - which is why what comes back is
    /// a <see cref="AgentOutcome"/> and not just the result: the exit code depends on whether
    /// <c>result.json</c> got there, and only this knows.</summary>
    internal static async Task<AgentOutcome> RunAsync
    (
        AgentConfig config,
        AgentContext context,
        CancellationToken cancellationToken
    )
    {
        var transcript = new List<string>();
        var result = await RunCoreAsync(config, context, transcript, cancellationToken);
        var resultFile = await AgentArtifacts.WriteAsync(config, context, result, transcript);
        context.Log.WriteResult(AgentArtifacts.Serialize(result));
        return new AgentOutcome(result, resultFile);
    }

    /// <summary>The run itself, in one method so each way it can end is a plain <c>return</c> and
    /// the artifacts are written once, by <see cref="RunAsync"/>, whichever one it took. Appends
    /// whatever the agent said to <paramref name="transcript"/> as it streams.</summary>
    private static async Task<IAgentResult> RunCoreAsync
    (
        AgentConfig config,
        AgentContext context,
        List<string> transcript,
        CancellationToken cancellationToken
    )
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(config.TimeoutMinutes.Value));
        var ct = timeoutCts.Token;

        var stopwatch = Stopwatch.StartNew();

        using var cloneDir = TempDirectory.Create(context.FileSystem, config.WorkDir, "rix-clone");
        var setupFailure = await SetUpAsync(config, context, cloneDir.Path, ct);
        if (setupFailure is not null)
            return setupFailure;

        await using var apiServer = await LocalApiServer.StartAsync
        (
            context.Git, config.Repo, cloneDir.Path, ct, context.Log,
            allowedPushBranches: config.AllowedPushBranches
        );

        var systemPrompt = BuildSystemPrompt(apiServer.BaseUrl, config.AllowedPushBranches);
        var (agentResult, costUsd) = await RunAgentAsync(config, context, transcript, systemPrompt, cloneDir.Path, ct);

        if (agentResult is ProcessFailure agentFailure)
        {
            stopwatch.Stop();
            var detail = agentFailure.Reason;
            if (!string.IsNullOrWhiteSpace(agentFailure.Diagnostic))
                detail = $"{agentFailure.Reason}: {agentFailure.Diagnostic}";
            return new AgentFailure
            (
                $"agent failed: {detail}",
                0m,
                stopwatch.Elapsed
            );
        }

        var delivery = await BundlePendingAsync(config, context, apiServer.GetQueuedPrRequests(), apiServer.GetQueuedPushRequests(), cloneDir.Path, ct);

        stopwatch.Stop();

        return delivery switch
        {
            Delivered { PendingPrs: var pendingPrs, PendingPushes: var pendingPushes }
                => new AgentSuccess(pendingPrs, pendingPushes, CostUsd: costUsd, Duration: stopwatch.Elapsed),
            DeliveryFailed { Branch: var branch }
                => new AgentFailure($"git bundle failed for branch {branch}", CostUsd: costUsd, stopwatch.Elapsed),
            _ => throw new NotSupportedException($"Unexpected delivery outcome: {delivery.GetType()}"),
        };
    }

    /// <summary>Installs the agent, clones the run's repo into <paramref name="cloneDir"/> and puts
    /// the agent home files in place. Returns the <see cref="SetupFailure"/> to end the run with, or
    /// <c>null</c> once everything is ready.</summary>
    private static async Task<SetupFailure?> SetUpAsync(AgentConfig config, AgentContext context, string cloneDir, CancellationToken ct)
    {
        // Scoped to setup: the factory repo needn't sit in the work dir for the whole run.
        using var agentHomeCheckout = CreateAgentHomeCheckout(config, context);

        // The install and both clones are mostly network waits and touch nothing the others do,
        // so they overlap. Failures are still reported in this order, whichever finishes first.
        var install = context.Agent.EnsureInstalledAsync
        (
            context.ProcessRunner, config.WorkDir, line => context.Log.WriteLine(line), ct
        );
        var clone = CloneAsync(config, context, cloneDir, ct);
        var agentHomeFetch = FetchAgentHomeAsync(config, context, agentHomeCheckout, ct);
        await Task.WhenAll(install, clone, agentHomeFetch);

        if (await install is InstallFailed installFailed)
            return new SetupFailure($"agent install failed: {installFailed.Reason}");
        if (await clone is { } cloneFailure)
            return cloneFailure;
        if (await agentHomeFetch is { } fetchFailure)
            return fetchFailure;
        // Only once the install is done, as before this overlapped: the install may write into the
        // runner's home too, and the copy keeps whatever it finds there.
        return CopyAgentHome(config, context, agentHomeCheckout);
    }

    /// <summary>Clones the run's repo and sets the commit identity before the agent starts, so it
    /// can commit without guessing author metadata. Returns the <see cref="SetupFailure"/> to end
    /// the run with, or <c>null</c> once the clone is ready.</summary>
    private static async Task<SetupFailure?> CloneAsync(AgentConfig config, AgentContext context, string cloneDir, CancellationToken ct)
    {
        try
        {
            await context.Git.CloneAsync(config.Repo, cloneDir, ct);
            await context.Git.ConfigureIdentityAsync(cloneDir, ct);
            return null;
        }
        catch (RepoHostException ex)
        {
            return new SetupFailure(ex.Message);
        }
    }

    /// <summary>The directory the agent home files are fetched into, or <c>null</c> when the run
    /// has none configured.</summary>
    private static TempDirectory? CreateAgentHomeCheckout(AgentConfig config, AgentContext context)
    {
        if (config.AgentHome is null)
            return null;
        return TempDirectory.Create(context.FileSystem, config.WorkDir, "rix-agent-home");
    }

    /// <summary>Fetches the operator-supplied agent home files into <paramref name="checkout"/>:
    /// a sparse clone of just the requested directory of the factory repo, read with the run's own
    /// credential. Returns the <see cref="SetupFailure"/> to end the run with, or <c>null</c> once
    /// the files are there or when the run has none configured.</summary>
    private static async Task<SetupFailure?> FetchAgentHomeAsync
    (
        AgentConfig config, AgentContext context, TempDirectory? checkout, CancellationToken ct
    )
    {
        if (config.AgentHome is not { } agentHome || checkout is null)
            return null;

        try
        {
            await context.Git.SparseCloneAsync(agentHome.Repo, checkout.Path, agentHome.SourcePath, ct);
        }
        catch (RepoHostException ex)
        {
            return new SetupFailure($"agent home fetch failed: {ex.Message}");
        }

        if (!context.FileSystem.DirectoryExists(Path.Combine(checkout.Path, agentHome.SourcePath.Value)))
            return new SetupFailure($"agent home fetch failed: agent home path not found in {agentHome.Repo.Value}: {agentHome.SourcePath.Value}");
        return null;
    }

    /// <summary>Copies the fetched agent home files over the runner's user home before the agent
    /// starts, so its config/context files are in place when the agent first reads them. Returns
    /// the <see cref="SetupFailure"/> to end the run with, or <c>null</c> once the files are in
    /// place or when the run has none configured.</summary>
    private static SetupFailure? CopyAgentHome(AgentConfig config, AgentContext context, TempDirectory? checkout)
    {
        if (config.AgentHome is not { } agentHome || checkout is null)
            return null;

        try
        {
            DirectoryMerge.CopySkippingExisting(context.FileSystem, Path.Combine(checkout.Path, agentHome.SourcePath.Value), agentHome.Home.Value);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SetupFailure($"agent home copy into {agentHome.Home} failed: {ex.Message}");
        }
    }

    /// <summary>Runs the coding agent in the cloned repo and returns its raw process result with the
    /// cost it reported, appending every transcript line it recognizes to
    /// <paramref name="transcript"/>. Every stdout line is offered to
    /// <see cref="ICodingAgent.ParseCost"/> and what they report is summed: where in the stream the
    /// cost rides, and on how many lines, is the agent's business.</summary>
    private static async Task<AgentRun> RunAgentAsync
    (
        AgentConfig config, AgentContext context, List<string> transcript, string systemPrompt, string cloneDir,
        CancellationToken ct
    )
    {
        var costUsd = 0m;
        var invocation = context.Agent.BuildInvocation(config, systemPrompt);
        var result = await context.ProcessRunner.RunAsync
        (
            invocation.FileName,
            invocation.Arguments,
            cloneDir,
            WithApiKey(invocation.EnvironmentOverrides, config.Agent),
            ReadOutputLine,
            // Prefixed because both streams land in one log, and only here: which of the two a line
            // came from is a fact about this log's layout, not about running a process. Not
            // transcribed - the transcript is what the agent said, and this is what it complained
            // about on the way.
            line => context.Log.WriteLine($"[stderr] {line}"),
            ct
        );
        return new AgentRun(result, costUsd);

        void ReadOutputLine(string line)
        {
            context.Log.WriteLine(line);
            costUsd += context.Agent.ParseCost(line) ?? 0m;
            if (context.Agent.ParseTranscriptLine(line) is { } transcriptLine)
                transcript.Add(transcriptLine);
        }
    }

    /// <summary>What <see cref="RunAgentAsync"/> hands back: the agent process's outcome and the
    /// cost it reported, <c>0</c> when it reported none.</summary>
    private sealed record AgentRun(ProcessResult Result, decimal CostUsd);

    /// <summary>Adds the resolved agent credential (see <see cref="AgentCredential.Resolve"/>)
    /// to the agent's own environment overrides, under whichever single env var name it was resolved
    /// to. This is the only place the credential is exported under that resolved provider-specific
    /// name — rix's own process environment never carries it under that name, even though rix's
    /// process does receive the raw key itself (via --agent-api-key or AGENT_API_KEY) in order to
    /// resolve it in the first place.</summary>
    private static IReadOnlyDictionary<string, string> WithApiKey
    (
        IReadOnlyDictionary<string, string> environmentOverrides, CodingAgentConfig agent
    )
    {
        if (agent.Credential is not { } credential)
            return environmentOverrides;

        return new Dictionary<string, string>(environmentOverrides) { [credential.EnvName] = credential.Key };
    }

    /// <summary>
    /// Creates a git bundle for each queued PR and each queued push. Returns
    /// <see cref="Delivered"/> with the bundled PRs and pushes, or — if a bundle fails —
    /// <see cref="DeliveryFailed"/> naming the branch, so the caller can map it to a
    /// <see cref="AgentFailure"/> while preserving the accumulated cost. PRs and pushes share one
    /// dedup set: the same branch must not be bundled twice in a single run, no matter which
    /// queue it was queued from.
    /// </summary>
    private static async Task<DeliveryOutcome> BundlePendingAsync
    (
        AgentConfig config,
        AgentContext context,
        IEnumerable<QueuedPr> queuedPrs,
        IEnumerable<QueuedPush> queuedPushes,
        string cloneDir,
        CancellationToken ct
    )
    {
        var pendingPrs = new List<PendingPr>();
        var pendingPushes = new List<PendingPush>();
        var seenBranches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var req in queuedPrs)
        {
            var request = new BundleRequest(req.Branch, req.BaseBranch, "PR");
            switch (await BundleBranchAsync(config, context, cloneDir, request, seenBranches, ct))
            {
                case BundleSkipped:
                    continue;
                case BundleFailed:
                    return new DeliveryFailed(req.Branch.Value);
                case Bundled(var bundleFile):
                    pendingPrs.Add(new PendingPr(req.Branch, req.BaseBranch, req.Title, req.Body, BundleFile: bundleFile));
                    break;
            }
        }

        foreach (var push in queuedPushes)
        {
            var request = new BundleRequest(push.Branch, push.BaseBranch, "push");
            switch (await BundleBranchAsync(config, context, cloneDir, request, seenBranches, ct))
            {
                case BundleSkipped:
                    continue;
                case BundleFailed:
                    return new DeliveryFailed(push.Branch.Value);
                case Bundled(var bundleFile):
                    pendingPushes.Add(new PendingPush(push.Branch, push.BaseBranch, bundleFile));
                    break;
            }
        }

        return new Delivered(pendingPrs, pendingPushes);
    }

    /// <summary>A queued branch to bundle, stripped down to what <see cref="BundleBranchAsync"/>
    /// needs: identity (<paramref name="Branch"/>/<paramref name="BaseBranch"/>) plus
    /// <paramref name="Kind"/> ("PR" or "push") for the skip log line.</summary>
    private readonly record struct BundleRequest(BranchName Branch, BranchName BaseBranch, string Kind);

    /// <summary>Dedups <paramref name="request"/>'s branch against <paramref name="seenBranches"/>
    /// (shared across the PR and push queues, so the same branch is never bundled twice in one run)
    /// and, if new, creates its git bundle.</summary>
    private static async Task<BundleOutcome> BundleBranchAsync
    (
        AgentConfig config,
        AgentContext context,
        string cloneDir,
        BundleRequest request,
        HashSet<string> seenBranches,
        CancellationToken ct
    )
    {
        // Two requests queued in one run can name the same branch; their bundle file names would
        // collide and the second would overwrite the first. Keep the first and skip the rest.
        if (!seenBranches.Add(request.Branch.Value))
        {
            context.Log.WriteLine($"skipping duplicate queued {request.Kind} for branch {request.Branch.Value}");
            return new BundleSkipped();
        }

        var safeName = Uri.EscapeDataString(request.Branch.Value).Replace('%', '_');
        var bundleFile = $"{safeName}.bundle";
        var bundlePath = Path.Combine(config.OutputDir.Value, bundleFile);

        try
        {
            await context.Git.CreateBundleAsync(cloneDir, bundlePath, request.BaseBranch, request.Branch, ct);
        }
        catch (RepoHostException)
        {
            return new BundleFailed();
        }

        return new Bundled(bundleFile);
    }

    /// <summary>The result of bundling one queued branch: bundled, skipped as a same-run duplicate,
    /// or failed.</summary>
    private abstract record BundleOutcome
    {
        private protected BundleOutcome() { }
    }
    private sealed record Bundled(string BundleFile) : BundleOutcome;
    private sealed record BundleSkipped : BundleOutcome;
    private sealed record BundleFailed : BundleOutcome;

    /// <summary>The result of bundling the queued requests: either all were turned into
    /// deliverables, or one failed (identified by its branch).</summary>
    private abstract record DeliveryOutcome
    {
        private protected DeliveryOutcome() { }
    }
    private sealed record Delivered(IReadOnlyList<PendingPr> PendingPrs, IReadOnlyList<PendingPush> PendingPushes) : DeliveryOutcome;
    private sealed record DeliveryFailed(string Branch) : DeliveryOutcome;

    private static string BuildSystemPrompt(Uri apiBaseUrl, IReadOnlyList<BranchName> allowedPushBranches)
    {
        var specUri = new Uri(apiBaseUrl, "/openapi.json");
        return $$"""
        You are `rix agent`, an autonomous coding agent and part of the `rix` autonomous software factory.

        A local API is available at {{apiBaseUrl}}
        Its full OpenAPI 3 specification — every endpoint, request body, and usage note — is served at
        {{specUri}}. Fetch that document first and treat it as the source of truth for how to call the API.

        In short: do your work on one or more branches named rix/<short-description>, commit locally on
        each, then queue it — POST /pr to open a pull request, or POST /push to add commits to a branch
        that already exists on the remote. Split unrelated changes into separate PRs. You can list (GET)
        or cancel (DELETE) a queued request any time before the run ends.

        No user will read or answer messages during this run, so make the calls yourself. Record your
        assumptions and open questions in the description of each PR they affect. End the run without
        queuing any PR only if you are truly blocked.

        {{AllowedPushBranchesPrompt(allowedPushBranches)}}
        """;
    }

    /// <summary>Renders the push restriction as instructions the agent must follow, so it learns
    /// what /push will accept from the prompt instead of only from rejected requests. /push denies
    /// every branch unless the operator explicitly allowed some, so the empty case still needs a
    /// sentence — silence there would read as "unrestricted" to the agent.</summary>
    private static string AllowedPushBranchesPrompt(IReadOnlyList<BranchName> allowedPushBranches)
    => allowedPushBranches.Count switch
    {
        0 => "This run has not allowed any push branches, so /push will reject every request; use /pr for all changes.",
        _ => $"This run's push endpoint is restricted: you may only push onto the branches: {string.Join(", ", allowedPushBranches.Select(b => b.Value))}.",
    };
}
