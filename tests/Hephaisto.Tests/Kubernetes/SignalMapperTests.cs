using k8s.Models;

using Hephaisto.Agent.Kubernetes;
using Hephaisto.Core.Domain;

namespace Hephaisto.Tests.Kubernetes;

public class SignalMapperTests
{
    // ------------------------------------------------------------------
    // The one that matters most
    // ------------------------------------------------------------------

    /// <summary>
    /// An OOMKilled container is simultaneously in CrashLoopBackOff, because the kubelet backs
    /// off any repeatedly-failing container. Classifying it as a crash loop sends the
    /// investigation to the CrashLoopBackOff runbook, whose first instruction is to read the
    /// previous container's logs - and an OOMKilled process wrote none, because the kernel
    /// killed it without warning. The investigation then concludes "no logs, unknown cause"
    /// while the actual answer, a memory limit, was in the container status all along.
    /// </summary>
    [Fact]
    public void OomKilled_wins_over_CrashLoopBackOff_when_both_are_present()
    {
        var pod = K8sFixtures.Pod(containers:
        [
            K8sFixtures.Container(
                ready: false,
                restartCount: 14,
                state: K8sFixtures.Waiting("CrashLoopBackOff", "back-off 5m0s restarting failed container"),
                lastState: K8sFixtures.Terminated(137, "OOMKilled")),
        ]);

        var signal = SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None);

        signal.Should().NotBeNull();
        signal!.Kind.Should().Be(SignalKind.OomKilled);
        signal.Kind.Should().NotBe(SignalKind.CrashLoopBackOff);
        signal.Reason.Should().Be("OOMKilled");
        signal.Message.Should().Contain("137").And.Contain("512Mi");
    }

    [Fact]
    public void CrashLoopBackOff_without_an_oom_kill_stays_a_crash_loop()
    {
        var pod = K8sFixtures.Pod(containers:
        [
            K8sFixtures.Container(
                ready: false,
                restartCount: 6,
                state: K8sFixtures.Waiting("CrashLoopBackOff"),
                lastState: K8sFixtures.Terminated(1, "Error")),
        ]);

        var signal = SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None);

        signal!.Kind.Should().Be(SignalKind.CrashLoopBackOff);
        signal.Message.Should().Contain("exit code 1");
    }

    // ------------------------------------------------------------------
    // Owner resolution
    // ------------------------------------------------------------------

    /// <summary>
    /// The walk must reach the Deployment. Stopping at the ReplicaSet means a rollout produces
    /// a new workload key, so cooldowns, budgets and oscillation detection - all keyed on the
    /// workload - silently stop applying at the exact moment a deploy breaks something.
    /// </summary>
    [Fact]
    public void Owner_walk_resolves_to_the_Deployment_not_the_ReplicaSet_or_the_Pod()
    {
        var pod = K8sFixtures.Pod(
            containers: [K8sFixtures.Container(ready: false, state: K8sFixtures.Waiting("CrashLoopBackOff"))],
            owners: [K8sFixtures.OwnedBy("ReplicaSet", "api-7d4c9f8b6")]);

        var lookup = K8sFixtures.LookupOf(
            K8sFixtures.Meta("api-7d4c9f8b6", K8sFixtures.OwnedBy("Deployment", "api")),
            K8sFixtures.Meta("api"));

        var signal = SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None, lookup);

        signal!.Target.OwnerKind.Should().Be("Deployment");
        signal.Target.OwnerName.Should().Be("api");
        signal.Target.Kind.Should().Be("Pod");
        signal.Target.Name.Should().Be("api-7d4c9f8b6-x2k9p");
        signal.Target.WorkloadKey.Should().Be($"{K8sFixtures.Namespace}/Deployment/api");
    }

    [Fact]
    public void Owner_walk_stops_at_the_deepest_link_it_can_resolve()
    {
        var pod = K8sFixtures.Pod(
            containers: [K8sFixtures.Container(ready: false, state: K8sFixtures.Waiting("CrashLoopBackOff"))],
            owners: [K8sFixtures.OwnedBy("ReplicaSet", "api-7d4c9f8b6")]);

        // No lookup at all: the ReplicaSet cannot be fetched, so the walk ends there. Coarse,
        // but still not keyed on the pod name.
        var signal = SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None);

        signal!.Target.OwnerKind.Should().Be("ReplicaSet");
        signal.Target.OwnerName.Should().Be("api-7d4c9f8b6");
    }

    /// <summary>
    /// The property the whole dedup pipeline rests on. Two pods of one Deployment - here from
    /// two different ReplicaSets, which is what a rollout produces - must fingerprint
    /// identically, or one broken Deployment becomes fifty incidents and fifty LLM bills.
    /// </summary>
    [Fact]
    public void Two_pods_of_one_Deployment_share_a_fingerprint()
    {
        var lookup = K8sFixtures.LookupOf(
            K8sFixtures.Meta("api-7d4c9f8b6", K8sFixtures.OwnedBy("Deployment", "api")),
            K8sFixtures.Meta("api-5c8b7d9f4", K8sFixtures.OwnedBy("Deployment", "api")),
            K8sFixtures.Meta("api"));

        var first = SignalMapper.FromPod(
            K8sFixtures.Pod(
                name: "api-7d4c9f8b6-x2k9p",
                containers: [K8sFixtures.Container(ready: false, state: K8sFixtures.Waiting("CrashLoopBackOff"))],
                owners: [K8sFixtures.OwnedBy("ReplicaSet", "api-7d4c9f8b6")]),
            K8sFixtures.Cluster,
            K8sFixtures.Now,
            PodTrend.None,
            lookup);

        var second = SignalMapper.FromPod(
            K8sFixtures.Pod(
                name: "api-5c8b7d9f4-qq81z",
                containers: [K8sFixtures.Container(ready: false, state: K8sFixtures.Waiting("CrashLoopBackOff"))],
                owners: [K8sFixtures.OwnedBy("ReplicaSet", "api-5c8b7d9f4")]),
            K8sFixtures.Cluster,
            K8sFixtures.Now,
            PodTrend.None,
            lookup);

        first!.Fingerprint.Should().Be(second!.Fingerprint);
        first.Fingerprint.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void A_different_cluster_produces_a_different_fingerprint()
    {
        var pod = K8sFixtures.Pod(
            containers: [K8sFixtures.Container(ready: false, state: K8sFixtures.Waiting("CrashLoopBackOff"))]);

        var here = SignalMapper.FromPod(pod, "prod-eu", K8sFixtures.Now, PodTrend.None);
        var there = SignalMapper.FromPod(pod, "staging-eu", K8sFixtures.Now, PodTrend.None);

        here!.Fingerprint.Should().NotBe(there!.Fingerprint);
    }

    // ------------------------------------------------------------------
    // The deliberately-similar pair: chaos fixtures C4 and C7
    // ------------------------------------------------------------------

    /// <summary>
    /// C4 (imagepull) and C7 (configerror) both leave the pod Waiting with no logs and no
    /// restarts. The container state <i>reason</i> is the only reliable discriminator - both
    /// runbooks say so explicitly - and the messages are close enough that inferring from them
    /// gets it wrong.
    /// </summary>
    [Theory]
    [InlineData("ImagePullBackOff", SignalKind.ImagePullBackOff)]
    [InlineData("ErrImagePull", SignalKind.ImagePullBackOff)]
    [InlineData("CreateContainerConfigError", SignalKind.ConfigError)]
    public void Waiting_reason_discriminates_image_pull_from_config_error(string reason, SignalKind expected)
    {
        var pod = K8sFixtures.Pod(
            phase: "Pending",
            containers:
            [
                K8sFixtures.Container(
                    ready: false,
                    state: K8sFixtures.Waiting(reason, "configmap \"app-config\" not found")),
            ]);

        var signal = SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None);

        signal!.Kind.Should().Be(expected);
        signal.Reason.Should().Be(reason);
    }

    [Fact]
    public void Image_pull_and_config_error_do_not_collapse_into_one_incident()
    {
        var pull = SignalMapper.FromPod(
            K8sFixtures.Pod(containers: [K8sFixtures.Container(ready: false, state: K8sFixtures.Waiting("ImagePullBackOff"))]),
            K8sFixtures.Cluster,
            K8sFixtures.Now,
            PodTrend.None);

        var config = SignalMapper.FromPod(
            K8sFixtures.Pod(containers: [K8sFixtures.Container(ready: false, state: K8sFixtures.Waiting("CreateContainerConfigError"))]),
            K8sFixtures.Cluster,
            K8sFixtures.Now,
            PodTrend.None);

        pull!.Fingerprint.Should().NotBe(config!.Fingerprint);
    }

    // ------------------------------------------------------------------
    // The rest of the pod vocabulary
    // ------------------------------------------------------------------

    [Fact]
    public void Pending_with_an_Unschedulable_condition_maps_to_Unschedulable()
    {
        var pod = K8sFixtures.Pod(
            phase: "Pending",
            node: string.Empty,
            containers: [],
            conditions:
            [
                new V1PodCondition
                {
                    Type = "PodScheduled",
                    Status = "False",
                    Reason = "Unschedulable",
                    Message = "0/1 nodes are available: 1 Insufficient memory.",
                },
            ]);

        var signal = SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None);

        signal!.Kind.Should().Be(SignalKind.Unschedulable);

        // The message enumerates every node and why each was rejected. It is the entire
        // diagnosis and must survive verbatim.
        signal.Message.Should().Be("0/1 nodes are available: 1 Insufficient memory.");
    }

    [Fact]
    public void An_evicted_pod_is_node_pressure_not_a_pod_problem()
    {
        var pod = K8sFixtures.Pod(
            phase: "Failed",
            reason: "Evicted",
            containers: []);

        var signal = SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None);

        signal!.Kind.Should().Be(SignalKind.NodePressure);
    }

    [Fact]
    public void A_healthy_pod_produces_no_signal()
    {
        SignalMapper.FromPod(K8sFixtures.Pod(), K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None)
            .Should().BeNull();
    }

    [Fact]
    public void Restarts_climbing_in_the_window_become_a_RestartStorm()
    {
        var pod = K8sFixtures.Pod(containers: [K8sFixtures.Container(restartCount: 9)]);

        var quiet = SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, new PodTrend(2));
        var storm = SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, new PodTrend(5));

        // A high total restart count with no recent restarts is history, not an incident.
        quiet.Should().BeNull();
        storm!.Kind.Should().Be(SignalKind.RestartStorm);
    }

    [Fact]
    public void A_pod_that_is_not_ready_but_running_produces_no_signal()
    {
        // Readiness is no longer the watcher's to judge: every rollout of a slow starter looked
        // like a flap. A pod that stays not-ready is the KubePodNotReady rule's (backlog #159).
        var pod = K8sFixtures.Pod(containers: [K8sFixtures.Container(ready: false)]);

        SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None)
            .Should().BeNull();
    }

    [Fact]
    public void An_init_container_failure_is_reported_ahead_of_the_app_container()
    {
        var pod = K8sFixtures.Pod(containers: [K8sFixtures.Container()]);
        pod.Status!.InitContainerStatuses =
        [
            K8sFixtures.Container(name: "wait-for-db", ready: false, state: K8sFixtures.Waiting("ImagePullBackOff")),
        ];

        var signal = SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None);

        signal!.Kind.Should().Be(SignalKind.ImagePullBackOff);
        signal.Labels["container"].Should().Be("wait-for-db");
    }

    // ------------------------------------------------------------------
    // Nodes, jobs, events, alerts
    // ------------------------------------------------------------------

    [Fact]
    public void A_node_under_memory_pressure_produces_a_node_scoped_signal()
    {
        var node = new V1Node
        {
            Metadata = new V1ObjectMeta { Name = "node-1", Uid = "uid-node-1" },
            Status = new V1NodeStatus
            {
                Conditions =
                [
                    new V1NodeCondition { Type = "Ready", Status = "True" },
                    new V1NodeCondition { Type = "MemoryPressure", Status = "True", Reason = "KubeletHasInsufficientMemory" },
                ],
            },
        };

        var signal = SignalMapper.FromNode(node, K8sFixtures.Cluster, K8sFixtures.Now);

        signal!.Kind.Should().Be(SignalKind.NodePressure);
        signal.Severity.Should().Be(Severity.Critical);
        signal.Target.Kind.Should().Be("Node");
        signal.Target.NodeName.Should().Be("node-1");
    }

    [Fact]
    public void A_ready_node_produces_no_signal()
    {
        var node = new V1Node
        {
            Metadata = new V1ObjectMeta { Name = "node-1" },
            Status = new V1NodeStatus { Conditions = [new V1NodeCondition { Type = "Ready", Status = "True" }] },
        };

        SignalMapper.FromNode(node, K8sFixtures.Cluster, K8sFixtures.Now).Should().BeNull();
    }

    /// <summary>
    /// A nightly CronJob that fails five nights running is one incident with a rising count,
    /// not five - which is only true if the Job resolves up to the CronJob above it.
    /// </summary>
    [Fact]
    public void A_failed_Job_resolves_to_its_CronJob()
    {
        var job = new V1Job
        {
            Metadata = K8sFixtures.Meta("nightly-import-29155680", K8sFixtures.OwnedBy("CronJob", "nightly-import")),
            Spec = new V1JobSpec { BackoffLimit = 4, Template = new V1PodTemplateSpec() },
            Status = new V1JobStatus
            {
                Failed = 5,
                StartTime = K8sFixtures.Now.AddMinutes(-30).UtcDateTime,
                Conditions =
                [
                    new V1JobCondition
                    {
                        Type = "Failed",
                        Status = "True",
                        Reason = "BackoffLimitExceeded",
                        Message = "Job has reached the specified backoff limit",
                    },
                ],
            },
        };

        var signal = SignalMapper.FromJob(
            job,
            K8sFixtures.Cluster,
            K8sFixtures.Now,
            K8sFixtures.LookupOf(K8sFixtures.Meta("nightly-import")));

        signal!.Kind.Should().Be(SignalKind.JobFailed);
        signal.Reason.Should().Be("BackoffLimitExceeded");
        signal.Target.OwnerKind.Should().Be("CronJob");
        signal.Target.OwnerName.Should().Be("nightly-import");
    }

    [Fact]
    public void A_running_Job_produces_no_signal()
    {
        var job = new V1Job
        {
            Metadata = K8sFixtures.Meta("importer"),
            Status = new V1JobStatus { Active = 1 },
        };

        SignalMapper.FromJob(job, K8sFixtures.Cluster, K8sFixtures.Now).Should().BeNull();
    }

    /// <summary>
    /// A failed Job stays for its CronJob's failedJobsHistoryLimit, and the ten-minute relist
    /// reported it every time: one failure opened an incident every ten minutes, and a healed one
    /// was reopened (#323).
    /// </summary>
    [Fact]
    public void A_Job_that_failed_before_the_quiet_period_is_dropped()
    {
        var job = new V1Job
        {
            Metadata = K8sFixtures.Meta("hourly-29935260", K8sFixtures.OwnedBy("CronJob", "hourly")),
            Status = new V1JobStatus
            {
                Failed = 1,
                Conditions =
                [
                    new V1JobCondition
                    {
                        Type = "Failed",
                        Status = "True",
                        Reason = "BackoffLimitExceeded",
                        LastTransitionTime = K8sFixtures.Now.AddMinutes(-30).UtcDateTime,
                    },
                ],
            },
        };

        SignalMapper.FromJob(job, K8sFixtures.Cluster, K8sFixtures.Now, notBefore: K8sFixtures.Now.AddMinutes(-10))
            .Should().BeNull();
        SignalMapper.FromJob(job, K8sFixtures.Cluster, K8sFixtures.Now, notBefore: K8sFixtures.Now.AddMinutes(-40))
            .Should().NotBeNull();
        SignalMapper.FromJob(job, K8sFixtures.Cluster, K8sFixtures.Now).Should().NotBeNull("no cut-off without healing");
    }

    [Fact]
    public void A_FailedScheduling_event_maps_to_Unschedulable()
    {
        var signal = SignalMapper.FromEvent(Event("Warning", "FailedScheduling", "0/1 nodes are available"), K8sFixtures.Cluster);

        signal!.Kind.Should().Be(SignalKind.Unschedulable);
        signal.Source.Should().Be(SignalSource.KubernetesWatch);
    }

    [Fact]
    public void Normal_events_are_ignored()
    {
        SignalMapper.FromEvent(Event("Normal", "Scheduled", "Successfully assigned"), K8sFixtures.Cluster)
            .Should().BeNull();
    }

    [Fact]
    public void Warning_events_with_no_runbook_are_ignored()
    {
        SignalMapper.FromEvent(Event("Warning", "SomeOperatorSpecificReason", "..."), K8sFixtures.Cluster)
            .Should().BeNull();
    }

    /// <summary>
    /// The kubelet reuses "Failed" for image pulls and for container creation alike, so it is
    /// the one event reason where the message has to be read.
    /// </summary>
    [Fact]
    public void A_generic_Failed_event_is_disambiguated_by_its_message()
    {
        SignalMapper.FromEvent(
            Event("Warning", "Failed", "Failed to pull image \"nope:1\": ErrImagePull"),
            K8sFixtures.Cluster)!
            .Kind.Should().Be(SignalKind.ImagePullBackOff);
    }

    [Fact]
    public void An_event_carries_its_own_occurrence_count()
    {
        var kubeEvent = Event("Warning", "BackOff", "Back-off restarting failed container");
        kubeEvent.Count = 214;

        SignalMapper.FromEvent(kubeEvent, K8sFixtures.Cluster)!.Count.Should().Be(214);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    [InlineData(500)]
    public void A_failing_readiness_probe_opens_nothing_however_often_it_fails(int count)
    {
        // The watcher used to call four of these a flap. Kubernetes keeps counting for the
        // event's whole life, so a slow rollout - a Mimir upgrade, one incident per component -
        // crossed it as easily as a sick pod did (backlog #159).
        SignalMapper.FromEvent(
            EventWithCount("Warning", "Unhealthy", "Readiness probe failed: HTTP probe failed with statuscode: 503", count),
            K8sFixtures.Cluster)
            .Should().BeNull();
    }

    [Fact]
    public void A_liveness_probe_failure_is_not_a_signal_either()
    {
        // Liveness failures lead to restarts, which CrashLoopBackOff and RestartStorm own.
        SignalMapper.FromEvent(
            EventWithCount("Warning", "Unhealthy", "Liveness probe failed: connection refused", count: 20),
            K8sFixtures.Cluster)
            .Should().BeNull();
    }

    // ------------------------------------------------------------------
    // Healed (#158)
    // ------------------------------------------------------------------

    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(10);

    private static V1ContainerState RunningSince(TimeSpan ago) =>
        new() { Running = new V1ContainerStateRunning { StartedAt = K8sFixtures.Now.Subtract(ago).UtcDateTime } };

    [Fact]
    public void A_pod_running_ready_and_unrestarted_for_the_quiet_period_is_healed()
    {
        var pod = K8sFixtures.Pod(containers: [K8sFixtures.Container(state: RunningSince(TimeSpan.FromMinutes(11)))]);

        SignalMapper.IsHealed(pod, K8sFixtures.Now, Quiet).Should().BeTrue();
    }

    [Fact]
    public void A_container_between_two_crashes_is_not_healed()
    {
        // Up for three minutes: a crash loop's back-off is up to five, so this proves nothing.
        var pod = K8sFixtures.Pod(containers: [K8sFixtures.Container(state: RunningSince(TimeSpan.FromMinutes(3)))]);

        SignalMapper.IsHealed(pod, K8sFixtures.Now, Quiet).Should().BeFalse();
    }

    [Fact]
    public void A_pod_that_is_not_ready_or_not_running_or_going_away_is_not_healed()
    {
        var old = RunningSince(TimeSpan.FromHours(1));

        var notReady = K8sFixtures.Pod(containers: [K8sFixtures.Container(ready: false, state: old)]);
        var pending = K8sFixtures.Pod(phase: "Pending", containers: [K8sFixtures.Container(state: old)]);
        var finished = K8sFixtures.Pod(phase: "Succeeded", containers: [K8sFixtures.Container(state: old)]);
        var noStatus = K8sFixtures.Pod(containers: []);
        var deleting = K8sFixtures.Pod(containers: [K8sFixtures.Container(state: old)]);
        deleting.Metadata.DeletionTimestamp = K8sFixtures.Now.UtcDateTime;

        foreach (var pod in new[] { notReady, pending, finished, noStatus, deleting })
        {
            SignalMapper.IsHealed(pod, K8sFixtures.Now, Quiet).Should().BeFalse();
        }
    }

    /// <summary>
    /// lastState keeps an OOMKill for the life of the pod, and every relist reported it again:
    /// the incident never went quiet, and closing it would have reopened it at the next relist.
    /// </summary>
    [Fact]
    public void An_old_OOMKill_on_a_container_that_has_run_cleanly_since_is_no_signal()
    {
        var pod = K8sFixtures.Pod(containers:
        [
            K8sFixtures.Container(
                restartCount: 1,
                state: RunningSince(TimeSpan.FromHours(3)),
                lastState: K8sFixtures.Terminated(137, "OOMKilled")),
        ]);

        SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None, thresholds: new(HealedAfter: Quiet))
            .Should().BeNull();
    }

    [Fact]
    public void An_OOMKill_minutes_ago_is_still_a_signal_while_the_container_runs()
    {
        var pod = K8sFixtures.Pod(containers:
        [
            K8sFixtures.Container(
                restartCount: 1,
                state: RunningSince(TimeSpan.FromMinutes(2)),
                lastState: K8sFixtures.Terminated(137, "OOMKilled")),
        ]);

        SignalMapper.FromPod(pod, K8sFixtures.Cluster, K8sFixtures.Now, PodTrend.None, thresholds: new(HealedAfter: Quiet))!
            .Kind.Should().Be(SignalKind.OomKilled);
    }

    [Fact]
    public void A_workload_is_healed_when_every_pod_its_owner_controls_is()
    {
        var replicaSet = K8sFixtures.Meta("api-7d4c9f8b6", K8sFixtures.OwnedBy("Deployment", "api"));
        var lookup = K8sFixtures.LookupOf(replicaSet);
        var target = new TargetRef { Namespace = K8sFixtures.Namespace, Kind = "Pod", Name = "api-7d4c9f8b6-gone", OwnerKind = "Deployment", OwnerName = "api" };

        V1Pod Replica(string name, TimeSpan up) => K8sFixtures.Pod(
            name,
            containers: [K8sFixtures.Container(state: RunningSince(up))],
            owners: [K8sFixtures.OwnedBy("ReplicaSet", "api-7d4c9f8b6")]);

        var stranger = K8sFixtures.Pod("other-1", containers: [K8sFixtures.Container(ready: false)]);

        // The pod the incident names is gone - a rollout replaced it - and its successors are fine.
        SignalMapper.HealedWorkload(
                target,
                [Replica("api-7d4c9f8b6-a", TimeSpan.FromHours(1)), Replica("api-7d4c9f8b6-b", TimeSpan.FromHours(1)), stranger],
                lookup, K8sFixtures.Now, Quiet)
            .Should().Contain("2 pod(s)");

        // One healthy replica beside one that restarted a minute ago is not a healed workload.
        SignalMapper.HealedWorkload(
                target,
                [Replica("api-7d4c9f8b6-a", TimeSpan.FromHours(1)), Replica("api-7d4c9f8b6-b", TimeSpan.FromMinutes(1))],
                lookup, K8sFixtures.Now, Quiet)
            .Should().BeNull();
    }

    [Fact]
    public void A_workload_with_no_pod_left_is_not_healed()
    {
        // Deleted or scaled to nothing. Nothing healed; that one is the sweeper's to expire.
        var target = new TargetRef { Namespace = K8sFixtures.Namespace, Kind = "Pod", Name = "api-x", OwnerKind = "Deployment", OwnerName = "api" };

        SignalMapper.HealedWorkload(target, [], null, K8sFixtures.Now, Quiet).Should().BeNull();
    }

    [Fact]
    public void A_bare_pod_is_judged_by_itself_and_a_Job_never()
    {
        var pod = K8sFixtures.Pod("solo", containers: [K8sFixtures.Container(state: RunningSince(TimeSpan.FromHours(1)))]);

        SignalMapper.HealedWorkload(
                new TargetRef { Namespace = K8sFixtures.Namespace, Kind = "Pod", Name = "solo" }, [pod], null, K8sFixtures.Now, Quiet)
            .Should().NotBeNull();

        SignalMapper.HealedWorkload(
                new TargetRef { Namespace = K8sFixtures.Namespace, Kind = "Job", Name = "nightly" }, [pod], null, K8sFixtures.Now, Quiet)
            .Should().BeNull();
    }

    /// <summary>
    /// A CronJob's pods finish, so they never "run cleanly": its JobFailed incidents stayed open
    /// after every later run succeeded (#323). Its newest finished run answers instead.
    /// </summary>
    [Fact]
    public void A_CronJob_is_healed_once_its_newest_finished_run_succeeded()
    {
        var lookup = K8sFixtures.LookupOf(
            K8sFixtures.Meta("hourly-1", K8sFixtures.OwnedBy("CronJob", "hourly")),
            K8sFixtures.Meta("hourly-2", K8sFixtures.OwnedBy("CronJob", "hourly")),
            K8sFixtures.Meta("hourly-3", K8sFixtures.OwnedBy("CronJob", "hourly")));
        var target = new TargetRef { Namespace = K8sFixtures.Namespace, Kind = "Job", Name = "hourly-1", OwnerKind = "CronJob", OwnerName = "hourly" };

        V1Pod Run(string job, string phase, int hoursAgo)
        {
            var pod = K8sFixtures.Pod($"{job}-x", phase: phase, owners: [K8sFixtures.OwnedBy("Job", job)]);
            pod.Metadata.CreationTimestamp = K8sFixtures.Now.AddHours(-hoursAgo).UtcDateTime;
            return pod;
        }

        var failed = Run("hourly-1", "Failed", 3);

        SignalMapper.HealedWorkload(target, [failed, Run("hourly-2", "Succeeded", 2)], lookup, K8sFixtures.Now, Quiet)
            .Should().Contain("hourly-2-x");

        // Failed again after a good run: still broken.
        SignalMapper.HealedWorkload(target, [failed, Run("hourly-2", "Succeeded", 2), Run("hourly-3", "Failed", 1)], lookup, K8sFixtures.Now, Quiet)
            .Should().BeNull();

        // A run in progress says nothing yet; only the failure has finished.
        SignalMapper.HealedWorkload(target, [failed, Run("hourly-2", "Running", 0)], lookup, K8sFixtures.Now, Quiet)
            .Should().BeNull();

        SignalMapper.HealedWorkload(target, [], lookup, K8sFixtures.Now, Quiet).Should().BeNull();
    }

    /// <summary>
    /// A relist returns an hour of events. After an agent restart a BackOff from before the pod
    /// healed would otherwise open the incident its healing closed.
    /// </summary>
    [Fact]
    public void An_event_last_seen_before_the_quiet_period_is_dropped()
    {
        var stale = Event("Warning", "BackOff", "Back-off restarting failed container");

        SignalMapper.FromEvent(stale, K8sFixtures.Cluster, notBefore: K8sFixtures.Now.AddMinutes(1)).Should().BeNull();
        SignalMapper.FromEvent(stale, K8sFixtures.Cluster, notBefore: K8sFixtures.Now.AddMinutes(-1)).Should().NotBeNull();
        SignalMapper.FromEvent(stale, K8sFixtures.Cluster).Should().NotBeNull();
    }

    /// <summary>
    /// An event outlives the object it is about. A pod that crash-looped and was deleted leaves
    /// its warnings behind, and an agent that restarts is handed them again - about a pod whose
    /// owner can no longer be asked for, so the incident was filed under the pod's own name.
    /// </summary>
    [Fact]
    public void A_warning_about_an_object_that_no_longer_exists_is_dropped()
    {
        var warning = Event("Warning", "BackOff", "Back-off restarting failed container");
        var asked = new List<string>();

        bool Gone(string kind, string ns, string name)
        {
            asked.Add($"{kind}/{ns}/{name}");
            return true;
        }

        SignalMapper.FromEvent(warning, K8sFixtures.Cluster, lookup: (_, _, _) => null, isGone: Gone).Should().BeNull();
        asked.Should().Equal($"Pod/{K8sFixtures.Namespace}/api-7d4c9f8b6-x2k9p");

        // Not known to be gone - never asked about, or the API server did not answer: as before,
        // a signal about the pod itself. "Could not be read" must not silence a warning.
        var unknown = SignalMapper.FromEvent(warning, K8sFixtures.Cluster, lookup: (_, _, _) => null, isGone: (_, _, _) => false);

        unknown.Should().NotBeNull();
        unknown!.Target.WorkloadKey.Should().Be($"{K8sFixtures.Namespace}/Pod/api-7d4c9f8b6-x2k9p");
        SignalMapper.FromEvent(warning, K8sFixtures.Cluster, lookup: (_, _, _) => null).Should().NotBeNull("nobody says it is gone");
    }

    [Fact]
    public void An_object_that_was_found_is_not_asked_whether_it_is_gone()
    {
        var warning = Event("Warning", "BackOff", "Back-off restarting failed container");
        var pod = new V1ObjectMeta { Name = "api-7d4c9f8b6-x2k9p", NamespaceProperty = K8sFixtures.Namespace };

        var signal = SignalMapper.FromEvent(
            warning,
            K8sFixtures.Cluster,
            lookup: (kind, _, _) => kind == "Pod" ? pod : null,
            isGone: (_, _, _) => throw new InvalidOperationException("it was found a moment ago"));

        signal.Should().NotBeNull();
    }

    private static Corev1Event EventWithCount(string type, string reason, string message, int? count)
    {
        var e = Event(type, reason, message);
        e.Count = count;
        return e;
    }

    private static Corev1Event Event(string type, string reason, string message) =>
        new()
        {
            Metadata = new V1ObjectMeta
            {
                Name = $"api.{reason}",
                NamespaceProperty = K8sFixtures.Namespace,
                Uid = $"uid-{reason}",
            },
            Type = type,
            Reason = reason,
            Message = message,
            LastTimestamp = K8sFixtures.Now.UtcDateTime,
            FirstTimestamp = K8sFixtures.Now.AddMinutes(-5).UtcDateTime,
            InvolvedObject = new V1ObjectReference
            {
                Kind = "Pod",
                Name = "api-7d4c9f8b6-x2k9p",
                NamespaceProperty = K8sFixtures.Namespace,
            },
        };
}
