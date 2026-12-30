using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ROS2;

internal static partial class Program
{
    private static void TerminalNodeLeavesExecutorAndIsReportedOnShutdown()
    {
        using var core = new ROS2UnityCore();
        ROS2Node failed = core.CreateNode("release_failure");
        ROS2Node live = core.CreateNode("still_owned");
        ROS2Node directlyDisposed = core.CreateNode("direct_dispose_failure");
        INode failedNative = failed.NativeNode;
        INode directNative = directlyDisposed.NativeNode;
        Ros2cs.NodeOutcome = native => ReferenceEquals(native, failedNative) || ReferenceEquals(native, directNative)
            ? NativeReleaseResult.TerminalFailure
            : NativeReleaseResult.Succeeded;

        try
        {
            directlyDisposed.Dispose();
            throw new InvalidOperationException("First Dispose did not report the terminal failure");
        }
        catch (InvalidOperationException error) when (ReferenceEquals(error.InnerException, Ros2cs.NodeError))
        {
        }
        directlyDisposed.Dispose();
        Check(!directlyDisposed.TryDispose() && Ros2cs.RemoveNodeCalls == 1,
            "Repeated Dispose attempted native release or lost the terminal status");

        Check(!core.TryRemoveNode(failed), "Reported terminal node release as successful");
        failed.Dispose();
        Check(failed.IsDisposed && !failed.TryDispose() && !core.TryRemoveNode(failed),
            "Repeated disposal lost the terminal node outcome");
        var capture = typeof(ROS2UnityCore).GetMethod("CaptureSnapshot",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var snapshot = (ROS2ExecutorSnapshot)capture.Invoke(core, null);
        Check(!snapshot.Nodes.Contains(failedNative) && !snapshot.Nodes.Contains(directNative) && snapshot.Nodes.Contains(live.NativeNode),
            "Executor snapshot retained the terminal node or lost the live node");

        int shutdownCalls = Ros2cs.ShutdownCalls;
        int resetCalls = Ros2ForUnityNativePluginBootstrap.ResetCalls;
        core.Dispose();
        Check(Ros2cs.RemoveNodeCalls == 3 && Ros2cs.ShutdownCalls == shutdownCalls + 1,
            "Teardown retried the terminal node or failed to release remaining resources");
        Check(Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls + 1,
            "Node failure prevented cleanup of a successfully released Context");
        CheckNodeShutdownErrors(2);
        using var next = new ROS2ForUnity();
        Check(next.Ok(), "Node release failure prevented the next Context from initializing");
    }

#if TEST_UNITY_COMPONENT
    private static void ComponentRejectsNodeDisposedDuringCreation()
    {
        WithComponent(component =>
            CheckNodeCreationRejectsDisposedNode(component, component.CreateNode, disposeDuringClockCreation: false));
    }

    private static void ComponentRejectsNodeDisposedBeforePublication()
    {
        WithComponent(component =>
            CheckNodeCreationRejectsDisposedNode(component, component.CreateNode, disposeDuringClockCreation: true));
    }

    private static void ComponentReleasesNodeDisposedAfterPublication()
    {
        WithComponent(component => CheckNodeDisposedAfterPublicationIsReleased(
            component, component.CreateNode, node => component.TryRemoveNode(node)));
    }

    private static void ComponentBacksOffSpinGateTimeoutPerSpin()
    {
        WithComponent(component =>
        {
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            ROS2Node first = component.CreateNode("spin_backoff_component_1");
            ROS2Node second = component.CreateNode("spin_backoff_component_2");
            // Keep one node registered so the executor enters a second spin after the two removals are queued.
            component.CreateNode("spin_backoff_component_keepalive");
            var startExecutor = typeof(ROS2UnityComponent).GetMethod("StartExecutor", flags);
            var retryPending = typeof(ROS2UnityComponent).GetMethod("RetryPendingNodeDisposals", flags);
            var executor = (ROS2ExecutorLifecycle)typeof(ROS2UnityComponent).GetField("executor", flags).GetValue(component);

            CheckSpinGateTimeoutBackoff(
                first,
                second,
                executor,
                minInitialNodes: 3,
                start: () => startExecutor.Invoke(component, null),
                queueForRetry: () =>
                {
                    Check(component.TryRemoveNode(first), "Component did not accept deferred removal of first node");
                    Check(component.TryRemoveNode(second), "Component did not accept deferred removal of second node");
                },
                tryReleaseAllOnce: () => retryPending.Invoke(component, null));
        });
    }

    private static void WithComponent(Action<ROS2UnityComponent> test)
    {
        var component = new ROS2UnityComponent();
        try
        {
            test(component);
        }
        finally
        {
            typeof(ROS2UnityComponent).GetMethod("OnDestroy",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Invoke(component, null);
        }
    }

    private static void DeferredComponentNodeReleasePreservesTerminalFailure()
    {
        var component = new ROS2UnityComponent();
        object InvokeComponentMethod(string name) => typeof(ROS2UnityComponent)
            .GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Invoke(component, null);

        try
        {
            ROS2Node failed = component.CreateNode("deferred_failure");
            ROS2Node live = component.CreateNode("still_owned");
            INode failedNativeNode = failed.NativeNode;
            var inFlight = (ROS2ExecutorSnapshot)InvokeComponentMethod("CaptureSnapshot");
            Check(inFlight.Nodes.Contains(failedNativeNode), "Target node was not in the in-flight snapshot");
            Check(component.TryRemoveNode(failed) && Ros2cs.RemoveNodeCalls == 0,
                "Deferred removal did not accept the request without releasing the in-flight node");

            InvokeComponentMethod("SnapshotFinished");
            int attempts = 0;
            Ros2cs.NodeOutcome = native => !ReferenceEquals(native, failedNativeNode)
                ? NativeReleaseResult.Succeeded
                : ++attempts == 1 ? NativeReleaseResult.RetryableFailure : NativeReleaseResult.TerminalFailure;

            InvokeComponentMethod("RetryPendingNodeDisposals");
            Check(!failed.IsDisposed && attempts == 1, "Retryable release did not retain the pending node");
            InvokeComponentMethod("RetryPendingNodeDisposals");
            InvokeComponentMethod("RetryPendingNodeDisposals");
            Check(failed.IsDisposed && !failed.TryDispose() && attempts == 2,
                "Terminal release lost its outcome or was retried");

            var next = (ROS2ExecutorSnapshot)InvokeComponentMethod("CaptureSnapshot");
            Check(!next.Nodes.Contains(failedNativeNode) && next.Nodes.Contains(live.NativeNode),
                "The next snapshot retained the failed node or lost the live node");
            InvokeComponentMethod("SnapshotFinished");
            InvokeComponentMethod("OnDestroy");
            Check(Ros2cs.RemoveNodeCalls == 3 && Ros2cs.ShutdownCalls == 1,
                "Component teardown did not release the remaining node and native Context exactly once");
            CheckNodeShutdownErrors(1);
            using var nextContext = new ROS2ForUnity();
            Check(nextContext.Ok(), "Deferred Node failure prevented the next Context from initializing");
        }
        finally
        {
            InvokeComponentMethod("OnDestroy");
        }
    }
#endif

    private static void CoreRejectsNodeDisposedDuringCreation()
    {
        using var core = new ROS2UnityCore();
        CheckNodeCreationRejectsDisposedNode(core, core.CreateNode, disposeDuringClockCreation: false);
    }

    private static void CoreRejectsNodeDisposedBeforePublication()
    {
        using var core = new ROS2UnityCore();
        CheckNodeCreationRejectsDisposedNode(core, core.CreateNode, disposeDuringClockCreation: true);
    }

    private static void CoreReleasesNodeDisposedAfterPublication()
    {
        using var core = new ROS2UnityCore();
        CheckNodeDisposedAfterPublicationIsReleased(core, core.CreateNode, node => core.TryRemoveNode(node));
    }


    // disposeDuringClockCreation models a Shutdown on another thread that runs after the constructor
    // check and before the owner publishes the node.
    private static void CheckNodeCreationRejectsDisposedNode(
        object owner, Func<string, ROS2Node> createNode, bool disposeDuringClockCreation)
    {
        const string name = "disposed_during_creation";
        int disposedClocks = 0;
        int nativeRemovals = Ros2cs.RemoveNodeCalls;
        ROS2Clock.OnDispose = () => disposedClocks++;
        Ros2cs.NodeOutcome = ReleaseLikeRos2cs;
        Ros2cs.OnNodeCreated = node =>
        {
            if (disposeDuringClockCreation)
            {
                ROS2Clock.OnCreate = () => node.IsDisposed = true;
            }
            else
            {
                node.IsDisposed = true;
            }
        };
        try
        {
            createNode(name);
            throw new InvalidOperationException("CreateNode returned a node already disposed by ros2cs");
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            Ros2cs.OnNodeCreated = null;
            ROS2Clock.OnCreate = null;
            ROS2Clock.OnDispose = null;
            Ros2cs.NodeOutcome = _ => NativeReleaseResult.Succeeded;
        }

        // The constructor rejects before the clock exists. A later rejection releases the facade,
        // which asks ros2cs once and receives AlreadyReleased.
        int expectedReleases = disposeDuringClockCreation ? 1 : 0;
        Check(disposedClocks == expectedReleases, "Rejected creation did not release its clock exactly once");
        Check(Ros2cs.RemoveNodeCalls - nativeRemovals == expectedReleases,
            "Rejected creation did not report the native release recorded by ros2cs");
        Check(NativeNodeCount(owner) == 0, "A rejected node reached the executor");
        Check(createNode(name) != null, "A rejected node must leave its name available");
        Check(NativeNodeCount(owner) == 1, "The executor did not register the next node");
    }

    // A Shutdown can still dispose the native node after the owner published it. The owner then
    // releases the node like any node of a context that shut down.
    private static void CheckNodeDisposedAfterPublicationIsReleased(
        object owner, Func<string, ROS2Node> createNode, Func<ROS2Node, bool> removeNode)
    {
        const string name = "disposed_after_publication";
        ROS2Node node = createNode(name);
        Check(NativeNodeCount(owner) == 1, "The executor did not register the node");

        int disposedClocks = 0;
        int nativeRemovals = Ros2cs.RemoveNodeCalls;
        ((Ros2cs.NativeNode)node.NativeNode).IsDisposed = true;
        ROS2Clock.OnDispose = () => disposedClocks++;
        Ros2cs.NodeOutcome = ReleaseLikeRos2cs;
        try
        {
            Check(removeNode(node), "The owner did not release a node disposed after publication");
        }
        finally
        {
            ROS2Clock.OnDispose = null;
            Ros2cs.NodeOutcome = _ => NativeReleaseResult.Succeeded;
        }

        Check(node.IsReleasedSuccessfully, "The facade did not record a successful release");
        Check(disposedClocks == 1, "The released node did not dispose its clock exactly once");
        Check(Ros2cs.RemoveNodeCalls - nativeRemovals == 1, "The owner did not ask ros2cs for the native outcome");
        Check(NativeNodeCount(owner) == 0, "The released node stayed in the executor");
        Check(createNode(name) != null, "A released node must leave its name available");
    }

    private static void SuccessfulInitClearsPriorNodeReleaseErrors()
    {
        using (var core = new ROS2UnityCore())
        {
            ROS2Node node = core.CreateNode("first_generation_failure");
            Ros2cs.NodeOutcome = _ => NativeReleaseResult.TerminalFailure;
            Check(!core.TryRemoveNode(node) && core.Ok(), "Node release failure did not preserve the running Context");
        }

        CheckNodeShutdownErrors(1);
        Ros2cs.NodeOutcome = _ => NativeReleaseResult.Succeeded;
        using (var next = new ROS2UnityCore())
        {
            Check(next.Ok() && ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.AlreadyReleased
                && ROS2UnityCore.LastContextShutdownError == null, "Successful Init retained previous shutdown evidence");
            next.CreateNode("second_generation_node");
        }

        Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.Succeeded
            && ROS2UnityCore.LastContextShutdownError == null, "The next Context shutdown inherited the previous Node failure");
    }

    private static void LateNodeReleaseErrorsStayWithTheirGeneration()
    {
        using var owner = new ROS2ForUnity();
        using var bothReleasing = new CountdownEvent(2);
        using var finishBeforeInit = new ManualResetEventSlim();
        using var finishAfterInit = new ManualResetEventSlim();
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        Ros2cs.NodeOutcome = _ => NativeReleaseResult.TerminalFailure;

        Task ReleaseDetachedNode(string name, ManualResetEventSlim finish) => Task.Run(() =>
        {
            ROS2Node node;
            using (var core = new ROS2UnityCore())
            {
                node = core.CreateNode(name);
                core.DetachNode(node);
            }

            ROS2Clock.OnDispose = () =>
            {
                bothReleasing.Signal();
                Check(finish.Wait(timeout), "Timed out while delaying a detached Node error");
            };
            try
            {
                Check(!node.TryDispose(), "Detached Node lost its native failure");
            }
            finally
            {
                ROS2Clock.OnDispose = null;
            }
        });

        Task before = ReleaseDetachedNode("late_node_before_init", finishBeforeInit);
        Task after = ReleaseDetachedNode("late_node_after_init", finishAfterInit);
        try
        {
            Check(bothReleasing.Wait(timeout), "Detached Nodes did not reach clock disposal");
            owner.Dispose();
            Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.Succeeded,
                "The first Context did not shut down before either Node error arrived");

            finishBeforeInit.Set();
            Check(before.Wait(timeout), "First detached Node release did not finish");
            CheckNodeShutdownErrors(1);

            using (var next = new ROS2ForUnity())
            {
                Check(next.Ok(), "Late Node failure blocked Context initialization");
                finishAfterInit.Set();
                Check(after.Wait(timeout), "Second detached Node release did not finish");
                Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.AlreadyReleased
                    && ROS2UnityCore.LastContextShutdownError == null, "The active generation received a stale Node error");
            }

            Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.Succeeded
                && ROS2UnityCore.LastContextShutdownError == null, "The next shutdown reported a stale Node error");
        }
        finally
        {
            finishBeforeInit.Set();
            finishAfterInit.Set();
            Task.WaitAll([before, after], timeout);
        }
    }

}
