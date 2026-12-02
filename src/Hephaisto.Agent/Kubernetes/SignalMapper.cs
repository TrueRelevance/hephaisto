using k8s.Models;

using Hephaisto.Core.Classification;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Fingerprinting;

namespace Hephaisto.Agent.Kubernetes;

/// <summary>
/// What the watcher remembers about a pod between two observations, reduced to the one
/// number that cannot be read off a single snapshot.
/// </summary>
/// <remarks>
/// A restart count of 40 says nothing on its own - it may have been 40 for a week. What
/// matters is how many of those happened recently, and a snapshot cannot know that. The
/// watcher keeps the window; the mapper stays a pure function of what it is handed.
/// </remarks>
public readonly record struct PodTrend(int RestartsInWindow)
{
    /// <summary>For a first observation, a relist, or any caller with no history.</summary>
    public static PodTrend None => default;
}

/// <summary>
/// The counts at which a trend becomes a signal. Passed in rather than read from options so
/// the mapper has no configuration dependency and a test can state the threshold it means.
/// </summary>
/// <param name="HealedAfter">
/// How long a container has to run, ready and without a restart, before the fault it had is
/// over (#158). The same period decides when an incident's workload has healed.
/// </param>
public sealed record SignalThresholds(int RestartStormCount = 3, TimeSpan? HealedAfter = null)
{
    public TimeSpan Healed => HealedAfter ?? TimeSpan.FromMinutes(10);

    public static SignalThresholds Default { get; } = new();
}

/// <summary>
/// Turns a Kubernetes object into a <see cref="Signal"/>. Pure: every input is a fact the
/// caller already fetched, and nothing here opens a connection.
/// </summary>
/// <remarks>
/// <para>
/// Classification order is the substance of this file, not an implementation detail. An
/// OOMKilled container is <b>also</b> in CrashLoopBackOff - the kubelet backs it off like any
/// other repeated failure - so a mapper that tests the waiting reason first labels every
/// memory problem a crash loop. That sends the investigation to the wrong runbook, which
/// tells it to read the previous container's logs, and an OOMKilled process wrote none
/// because the kernel killed it without warning. The investigation then concludes "no logs,
/// unknown cause". The OomKilled runbook calls this out as the single most common
/// misdiagnosis; the ordering below is the fix.
/// </para>
/// <para>
/// Every returned signal is fingerprinted here, because a signal without one cannot be
/// deduped and a caller that forgets is indistinguishable from a caller with a genuinely new
/// problem every few seconds.
/// </para>
/// </remarks>
public static class SignalMapper
{
    private const string OomKilledReason = "OOMKilled";
    private const string EvictedReason = "Evicted";

    /// <summary>
    /// Classifies a pod snapshot. Returns null when nothing is wrong, which is the common
    /// case - the watcher sees every pod update, not only the broken ones.
    /// </summary>
    public static Signal? FromPod(
        V1Pod pod,
        string cluster,
        DateTimeOffset now,
        PodTrend trend,
        OwnerLookup? lookup = null,
        SignalThresholds? thresholds = null)
    {
        ArgumentNullException.ThrowIfNull(pod);

        thresholds ??= SignalThresholds.Default;

        var statuses = ContainerStatuses(pod);
        var classified = Classify(pod, statuses, trend, thresholds, now);
        if (classified is not { } outcome)
        {
            return null;
        }

        var target = PodTarget(pod, lookup);
        var labels = PodLabels(pod, statuses, outcome.Container);

        return Finish(
            new Signal
            {
                Source = SignalSource.KubernetesWatch,
                Kind = outcome.Kind,
                Severity = SeverityFor(outcome.Kind),
                Target = target,
                Reason = outcome.Reason,
                Message = outcome.Message,
                FirstSeen = Timestamp(pod.Metadata?.CreationTimestamp) ?? now,
                LastSeen = now,
                Labels = labels,
            },
            cluster);
    }

    /// <summary>
    /// A node's own conditions. Node signals matter out of proportion to their count: the
    /// correlation logic absorbs pod signals on a pressured node into this one, so the pods
    /// evicted as a consequence do not each open an incident of their own.
    /// </summary>
    public static Signal? FromNode(V1Node node, string cluster, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(node);

        var conditions = node.Status?.Conditions;
        if (conditions is null)
        {
            return null;
        }

        string? reason = null;
        string message = string.Empty;

        foreach (var condition in conditions)
        {
            var pressure = condition.Type is "MemoryPressure" or "DiskPressure" or "PIDPressure"
                && IsTrue(condition.Status);

            // Ready=Unknown is the kubelet having stopped reporting, which is worse than
            // Ready=False, not better - the node may still be running workloads nobody can see.
            var notReady = condition.Type == "Ready" && !IsTrue(condition.Status);

            if (!pressure && !notReady)
            {
                continue;
            }

            reason = pressure ? condition.Type : "NodeNotReady";
            message = $"{condition.Type}={condition.Status}: {condition.Reason} {condition.Message}".Trim();
            break;
        }

        if (reason is null)
        {
            return null;
        }

        var name = node.Metadata?.Name ?? "unknown";

        return Finish(
            new Signal
            {
                Source = SignalSource.KubernetesWatch,
                Kind = SignalKind.NodePressure,
                Severity = Severity.Critical,
                Target = new TargetRef
                {
                    Namespace = string.Empty,
                    Kind = "Node",
                    Name = name,
                    Uid = node.Metadata?.Uid,
                    NodeName = name,
                },
                Reason = reason,
                Message = message,
                FirstSeen = Timestamp(node.Metadata?.CreationTimestamp) ?? now,
                LastSeen = now,
                Labels = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["node"] = name,
                    ["condition"] = reason,
                },
            },
            cluster);
    }

    /// <summary>
    /// A Job that exhausted its backoffLimit. The Job object records only that it failed -
    /// the JobFailed runbook sends the investigation to a failed pod's previous logs for why.
    /// </summary>
    /// <param name="notBefore">
    /// A Job that failed before this is dropped (#323). A failed Job object stays for its
    /// CronJob's failedJobsHistoryLimit, and every ten-minute relist handed it in again: one
    /// failure opened an incident every ten minutes, and an incident that healed was reopened by
    /// the next relist. As with events, the failure is reported when it happens.
    /// </param>
    public static Signal? FromJob(
        V1Job job,
        string cluster,
        DateTimeOffset now,
        OwnerLookup? lookup = null,
        DateTimeOffset? notBefore = null)
    {
        ArgumentNullException.ThrowIfNull(job);

        var failed = job.Status?.Conditions?.FirstOrDefault(c => c.Type == "Failed" && IsTrue(c.Status));
        if (failed is null)
        {
            return null;
        }

        if (notBefore is { } cutoff && Timestamp(failed.LastTransitionTime) is { } failedAt && failedAt < cutoff)
        {
            return null;
        }

        var ns = job.Metadata?.NamespaceProperty ?? string.Empty;
        var name = job.Metadata?.Name ?? "unknown";

        var target = new TargetRef
        {
            Namespace = ns,
            Kind = "Job",
            Name = name,
            Uid = job.Metadata?.Uid,
        };

        // A CronJob child resolves up to the CronJob, so a run of nightly failures is one
        // incident with a rising count rather than one per night.
        Apply(target, OwnerWalker.TopController(job.Metadata, ns, lookup));

        return Finish(
            new Signal
            {
                Source = SignalSource.KubernetesWatch,
                Kind = SignalKind.JobFailed,
                Severity = Severity.Warning,
                Target = target,
                Reason = string.IsNullOrEmpty(failed.Reason) ? "JobFailed" : failed.Reason,
                Message = $"{failed.Message} (failed={job.Status?.Failed ?? 0}, "
                    + $"succeeded={job.Status?.Succeeded ?? 0}, backoffLimit={job.Spec?.BackoffLimit?.ToString() ?? "?"})",
                FirstSeen = Timestamp(job.Status?.StartTime) ?? now,
                LastSeen = now,
                Labels = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["namespace"] = ns,
                    ["job_name"] = name,
                },
            },
            cluster);
    }

    /// <summary>
    /// Warning events. The scheduler's refusal reason exists <b>only</b> here - no metric
    /// carries it - which is why events are watched at all rather than inferred from pod
    /// status. Normal-type events are ignored: they are the majority and none of them is a
    /// problem.
    /// </summary>
    /// <param name="notBefore">
    /// Events last seen before this are dropped (#158). A relist returns everything inside the
    /// API server's retention, about an hour, so after an agent restart a warning about a pod
    /// that has since healed would reopen the incident its healing closed.
    /// </param>
    /// <param name="isGone">
    /// Whether the object an event is about is known not to exist any more. Such an event is
    /// dropped: it is a warning about something that cannot be looked at, acted on or seen to
    /// heal. An event outlives its object - a pod that crash-looped and was deleted by a rollout
    /// leaves its BackOff warnings behind for the retention - and a restarted agent is handed
    /// all of them again. Without this each became an incident filed under the POD's own name
    /// (its owner can no longer be asked for), which matches no workload, is never seen to heal,
    /// and is investigated and escalated all the same. "Not known" is not "gone": an object that
    /// could not be read is treated as before.
    /// </param>
    public static Signal? FromEvent(
        Corev1Event kubeEvent,
        string cluster,
        OwnerLookup? lookup = null,
        DateTimeOffset? notBefore = null,
        Func<string, string, string, bool>? isGone = null)
    {
        ArgumentNullException.ThrowIfNull(kubeEvent);

        if (!string.Equals(kubeEvent.Type, "Warning", StringComparison.Ordinal))
        {
            return null;
        }

        var reason = kubeEvent.Reason ?? string.Empty;
        var message = kubeEvent.Message ?? string.Empty;

        if (EventKind(reason, message) is not { } kind)
        {
            return null;
        }

        var last = Timestamp(kubeEvent.LastTimestamp)
            ?? Timestamp(kubeEvent.EventTime)
            ?? Timestamp(kubeEvent.FirstTimestamp)
            ?? DateTimeOffset.UtcNow;

        if (last < notBefore)
        {
            return null;
        }

        var involved = kubeEvent.InvolvedObject;
        var ns = involved?.NamespaceProperty ?? kubeEvent.Metadata?.NamespaceProperty ?? string.Empty;

        var target = new TargetRef
        {
            Namespace = ns,
            Kind = involved?.Kind ?? "Unknown",
            Name = involved?.Name ?? "unknown",
            Uid = involved?.Uid,
        };

        // An event carries only a reference, not the object, so the involved object has to be
        // fetched before its ownerReferences can be walked at all. That matters more here than
        // anywhere else: the involved object is usually a Pod, and a pod name is exactly what
        // must not reach the fingerprint. With no lookup the owner stays null and WorkloadKey
        // falls back to the pod itself, so a caller that has an API to hand should supply one.
        var involvedMeta = lookup?.Invoke(target.Kind, ns, target.Name);

        if (involvedMeta is null && isGone?.Invoke(target.Kind, ns, target.Name) == true)
        {
            return null;
        }

        Apply(target, OwnerWalker.TopController(involvedMeta, ns, lookup));

        return Finish(
            new Signal
            {
                Source = SignalSource.KubernetesWatch,
                Kind = kind,
                Severity = SeverityFor(kind),
                Target = target,
                Reason = reason,
                Message = message,
                FirstSeen = Timestamp(kubeEvent.FirstTimestamp) ?? last,
                LastSeen = last,

                // The event's own count is carried through: one event row can already stand
                // for a hundred occurrences, and discarding that understates the problem.
                Count = kubeEvent.Count is > 0 ? kubeEvent.Count.Value : 1,
                Labels = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["namespace"] = ns,
                    ["involved_kind"] = target.Kind,
                    ["involved_name"] = target.Name,
                    ["reason"] = reason,
                },
            },
            cluster);
    }

    // ------------------------------------------------------------------
    // Pod classification
    // ------------------------------------------------------------------

    private readonly record struct Outcome(SignalKind Kind, string Reason, string Message, string? Container);

    private static Outcome? Classify(
        V1Pod pod,
        IReadOnlyList<V1ContainerStatus> statuses,
        PodTrend trend,
        SignalThresholds thresholds,
        DateTimeOffset now)
    {
        // 1. OOMKilled, before anything else. See the remarks on this class: the same
        //    container is simultaneously in CrashLoopBackOff, and whichever test runs first
        //    decides the runbook.
        foreach (var status in statuses)
        {
            var terminated = status.LastState?.Terminated ?? status.State?.Terminated;
            if (terminated is null || !string.Equals(terminated.Reason, OomKilledReason, StringComparison.Ordinal))
            {
                continue;
            }

            // lastState keeps the kill for the life of the pod. A container that has run
            // cleanly since is not being OOMKilled, and reporting it at every relist kept its
            // incident open for as long as the pod lived (#158).
            if (RunsCleanly(status, now, thresholds.Healed))
            {
                continue;
            }

            return new Outcome(
                SignalKind.OomKilled,
                OomKilledReason,
                $"container {status.Name} was OOMKilled (exitCode {terminated.ExitCode}, "
                    + $"restartCount {status.RestartCount}); memory limit "
                    + $"{Limit(status, "memory") ?? "not set"}",
                status.Name);
        }

        // 2. Eviction is a node-level story wearing a pod's clothes. Calling it a pod problem
        //    invites a restart, and the NodePressure runbook is explicit that restarting one
        //    evicted pod while the node is out of memory treats a symptom on the wrong object.
        if (string.Equals(pod.Status?.Reason, EvictedReason, StringComparison.Ordinal))
        {
            return new Outcome(
                SignalKind.NodePressure,
                EvictedReason,
                pod.Status?.Message ?? "pod was evicted",
                null);
        }

        foreach (var status in statuses)
        {
            var waiting = status.State?.Waiting;
            if (waiting?.Reason is not { Length: > 0 } waitingReason)
            {
                continue;
            }

            // 3-5. The container state reason is the discriminator, not the message. The
            //      ImagePullBackOff and ConfigError runbooks both say so, because the three
            //      look identical from outside: Waiting, no logs, no restarts.
            var kind = waitingReason switch
            {
                "CrashLoopBackOff" => SignalKind.CrashLoopBackOff,
                "ImagePullBackOff" or "ErrImagePull" => SignalKind.ImagePullBackOff,
                "CreateContainerConfigError" => SignalKind.ConfigError,
                _ => (SignalKind?)null,
            };

            if (kind is not { } resolved)
            {
                continue;
            }

            var detail = resolved == SignalKind.CrashLoopBackOff
                ? Termination(status)
                : waiting.Message ?? string.Empty;

            return new Outcome(
                resolved,
                waitingReason,
                $"container {status.Name}: {waitingReason}. {detail}".TrimEnd(),
                status.Name);
        }

        // 6. Pending with the scheduler having refused. The message enumerates every node and
        //    why each was rejected; it is the whole diagnosis and is carried through verbatim.
        if (string.Equals(pod.Status?.Phase, "Pending", StringComparison.Ordinal))
        {
            var unschedulable = pod.Status?.Conditions?.FirstOrDefault(c =>
                string.Equals(c.Reason, "Unschedulable", StringComparison.Ordinal));

            if (unschedulable is not null)
            {
                return new Outcome(
                    SignalKind.Unschedulable,
                    "Unschedulable",
                    unschedulable.Message ?? "pod cannot be scheduled",
                    null);
            }
        }

        // 7. Restarting fast without currently sitting in CrashLoopBackOff - the container
        //    starts successfully each time, so the kubelet never backs it off, and only the
        //    rate gives it away.
        if (trend.RestartsInWindow >= thresholds.RestartStormCount)
        {
            return new Outcome(
                SignalKind.RestartStorm,
                "RestartStorm",
                $"{trend.RestartsInWindow} restarts observed in the trend window "
                    + $"(total {statuses.Sum(s => s.RestartCount)})",
                null);
        }

        // No readiness detector. The watcher used to raise ReadinessFlapping from Ready
        // transitions and from Unhealthy events; both fire on every rollout of a slow starter
        // (a Mimir upgrade opened one per component) and were most of production's incidents.
        // A pod stuck not-ready is the KubePodNotReady rule's, as PodNotReady (backlog #159).

        return null;
    }

    /// <summary>
    /// Whether a pod the watcher reported is healthy again: running, every container ready and
    /// none restarted inside <paramref name="quiet"/> (#158).
    /// </summary>
    /// <remarks>
    /// A pod being deleted is not healed, and neither is one with no container status yet.
    /// A finished pod (Succeeded) is not either: this answers for workloads that keep running.
    /// </remarks>
    public static bool IsHealed(V1Pod pod, DateTimeOffset now, TimeSpan quiet)
    {
        ArgumentNullException.ThrowIfNull(pod);

        return pod.Metadata?.DeletionTimestamp is null
            && string.Equals(pod.Status?.Phase, "Running", StringComparison.Ordinal)
            && pod.Status?.ContainerStatuses is { Count: > 0 } statuses
            && statuses.All(s => RunsCleanly(s, now, quiet));
    }

    /// <summary>
    /// Whether the workload an incident is about has healed, in words for the audit trail, or
    /// null when it has not or cannot be said (#158).
    /// </summary>
    /// <remarks>
    /// <paramref name="pods"/> are the pods of the target's namespace. A workload with an owner
    /// is every pod that owner controls, so a crash-looping pod that a rollout replaced counts as
    /// healed and one healthy replica beside a broken one does not. No pod at all is not healed:
    /// the workload was deleted or scaled to nothing, which is the sweeper's to expire. A bare Job
    /// is never healed here, because its pods finish rather than keep running. A CronJob's is
    /// once its newest finished run succeeded (#323): the failure was followed by a good run,
    /// while a CronJob that fails again keeps its incident.
    /// </remarks>
    public static string? HealedWorkload(
        TargetRef target,
        IEnumerable<V1Pod> pods,
        OwnerLookup? lookup,
        DateTimeOffset now,
        TimeSpan quiet)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(pods);

        var owned = target.OwnerKind is { Length: > 0 } && target.OwnerName is { Length: > 0 };

        if (!owned && !string.Equals(target.Kind, "Pod", StringComparison.Ordinal))
        {
            return null;
        }

        var its = pods
            .Where(p => owned
                ? OwnerWalker.TopController(p.Metadata, target.Namespace, lookup) is { } top
                    && string.Equals(top.Kind, target.OwnerKind, StringComparison.Ordinal)
                    && string.Equals(top.Name, target.OwnerName, StringComparison.Ordinal)
                : string.Equals(p.Metadata?.Name, target.Name, StringComparison.Ordinal))
            .ToList();

        if (owned && string.Equals(target.OwnerKind, "CronJob", StringComparison.Ordinal))
        {
            return NewestRunSucceeded(target, its);
        }

        if (its.Count == 0 || !its.TrueForAll(p => IsHealed(p, now, quiet)))
        {
            return null;
        }

        return $"{its.Count} pod(s) of {target.WorkloadKey} running and ready, none restarted for {quiet}";
    }

    /// <summary>
    /// A CronJob's runs finish, so "running cleanly" cannot be asked. Its newest finished pod
    /// answers instead: Succeeded means a run after the failure went through. A run still in
    /// progress says nothing yet, and no finished pod at all is not healed.
    /// </summary>
    private static string? NewestRunSucceeded(TargetRef target, List<V1Pod> pods)
    {
        var newest = pods
            .Where(p => p.Metadata?.DeletionTimestamp is null
                && p.Status?.Phase is "Succeeded" or "Failed")
            .MaxBy(p => p.Metadata?.CreationTimestamp ?? DateTime.MinValue);

        return newest is not null && string.Equals(newest.Status?.Phase, "Succeeded", StringComparison.Ordinal)
            ? $"the newest finished run of CronJob {target.OwnerName} ({newest.Metadata?.Name}) succeeded"
            : null;
    }

    private static bool RunsCleanly(V1ContainerStatus status, DateTimeOffset now, TimeSpan quiet) =>
        status.Ready
        && Timestamp(status.State?.Running?.StartedAt) is { } started
        && now - started >= quiet;

    private static IReadOnlyList<V1ContainerStatus> ContainerStatuses(V1Pod pod)
    {
        var main = pod.Status?.ContainerStatuses;
        var init = pod.Status?.InitContainerStatuses;

        if (init is null || init.Count == 0)
        {
            return main is null ? [] : [.. main];
        }

        // Init containers first: a pod whose init container cannot pull its image never
        // reaches the app container at all, so the init failure is the story.
        return [.. init, .. main ?? []];
    }

    private static string Termination(V1ContainerStatus status)
    {
        var terminated = status.LastState?.Terminated;
        if (terminated is null)
        {
            return $"restartCount {status.RestartCount}";
        }

        return $"last exit code {terminated.ExitCode}"
            + (string.IsNullOrEmpty(terminated.Reason) ? string.Empty : $" ({terminated.Reason})")
            + $", restartCount {status.RestartCount}";
    }

    private static string? Limit(V1ContainerStatus status, string resource) =>
        status.Resources?.Limits is { } limits && limits.TryGetValue(resource, out var quantity)
            ? quantity.ToString()
            : null;

    private static TargetRef PodTarget(V1Pod pod, OwnerLookup? lookup)
    {
        var ns = pod.Metadata?.NamespaceProperty ?? string.Empty;

        var target = new TargetRef
        {
            Namespace = ns,
            Kind = "Pod",
            Name = pod.Metadata?.Name ?? "unknown",
            Uid = pod.Metadata?.Uid,
            NodeName = pod.Spec?.NodeName,
        };

        Apply(target, OwnerWalker.TopController(pod.Metadata, ns, lookup));

        return target;
    }

    private static Dictionary<string, string> PodLabels(
        V1Pod pod,
        IReadOnlyList<V1ContainerStatus> statuses,
        string? container)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["namespace"] = pod.Metadata?.NamespaceProperty ?? string.Empty,
            ["pod"] = pod.Metadata?.Name ?? string.Empty,
            ["phase"] = pod.Status?.Phase ?? string.Empty,
            ["restart_count"] = statuses.Sum(s => s.RestartCount).ToString(),
        };

        if (pod.Spec?.NodeName is { Length: > 0 } node)
        {
            labels["node"] = node;
        }

        if (container is { Length: > 0 })
        {
            labels["container"] = container;

            // The image tag is what an ImagePullBackOff diagnosis is about, and it is also
            // the identifier a hybrid history search matches on exactly.
            if (statuses.FirstOrDefault(s => s.Name == container)?.Image is { Length: > 0 } image)
            {
                labels["image"] = image;
            }
        }

        return labels;
    }

    // ------------------------------------------------------------------
    // Event and alert vocabularies
    // ------------------------------------------------------------------

    private static SignalKind? EventKind(string reason, string message) => reason switch
    {
        "FailedScheduling" => SignalKind.Unschedulable,
        "OOMKilling" or OomKilledReason => SignalKind.OomKilled,
        EvictedReason or "NodeHasMemoryPressure" or "NodeHasDiskPressure" or "NodeHasPIDPressure"
            or "EvictionThresholdMet" or "FreeDiskSpaceFailed" => SignalKind.NodePressure,
        "BackOff" => SignalKind.CrashLoopBackOff,
        "ErrImageNeverPull" or "InspectFailed" => SignalKind.ImagePullBackOff,
        "CreateContainerConfigError" => SignalKind.ConfigError,

        // FailedMount is nearly always a ConfigMap or Secret reference that does not resolve,
        // which is the same diagnosis and the same escalation as CreateContainerConfigError.
        "FailedMount" => SignalKind.ConfigError,
        "BackoffLimitExceeded" or "DeadlineExceeded" => SignalKind.JobFailed,

        // "Failed" is overloaded: the kubelet uses it for image pulls and for container
        // creation alike, so it is the one reason where the message has to be read.
        "Failed" when message.Contains("ImagePull", StringComparison.OrdinalIgnoreCase)
            || message.Contains("ErrImagePull", StringComparison.OrdinalIgnoreCase) => SignalKind.ImagePullBackOff,
        "Failed" when message.Contains("CreateContainerConfigError", StringComparison.OrdinalIgnoreCase)
            => SignalKind.ConfigError,

        // Everything else is a warning about something Hephaisto has no runbook for.
        // Ingesting it would add cost and noise without adding a diagnosis.
        _ => null,
    };

    // ------------------------------------------------------------------
    // Shared
    // ------------------------------------------------------------------

    /// <summary>
    /// Severity by kind rather than by source. It is a statement about what the failure does
    /// to traffic: a crash loop and an OOM kill are serving nothing, while a pull or config
    /// error is a pod that never started - equally broken, but almost always a fresh deploy
    /// that has not taken over from a working one.
    /// </summary>
    private static Severity SeverityFor(SignalKind kind) => AlertClassifier.SeverityFor(kind);

    private static void Apply(TargetRef target, OwnerRef? owner)
    {
        if (owner is not { } resolved)
        {
            return;
        }

        target.OwnerKind = resolved.Kind;
        target.OwnerName = resolved.Name;
    }

    private static Signal Finish(Signal signal, string cluster)
    {
        // The watcher only ever sees the cluster it runs in.
        signal.Target.Cluster = cluster;
        signal.Fingerprint = SignalFingerprinter.Compute(signal, cluster);
        return signal;
    }

    private static bool IsTrue(string? status) => string.Equals(status, "True", StringComparison.Ordinal);

    /// <summary>
    /// The generated models expose timestamps as <see cref="DateTime"/> with an unspecified
    /// kind even though the API server only ever sends UTC. Without the explicit kind the
    /// conversion silently applies this machine's offset, and every window measured from the
    /// result is wrong by hours in a way nothing surfaces.
    /// </summary>
    private static DateTimeOffset? Timestamp(DateTime? value) =>
        value is null ? null : new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc));
}
