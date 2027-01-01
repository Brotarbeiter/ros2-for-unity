using System;
using System.Diagnostics;
using System.Threading;
using ROS2;

internal static partial class Program
{
    private sealed class StubAction : IActionDefinition<Message, Message, Message> { }

    private static void CoreActionRemovalsShareSpinGateBackoffAndSucceedAfterRelease()
    {
        using var core = new ROS2UnityCore();
        ROS2Node node = core.CreateNode("action_spin_gate");
        TimeSpan waitTimeout = TimeSpan.FromSeconds(5);
        int clientRemoved = 0;
        int serverRemoved = 0;
        var stubClient = new ActionClient<StubAction, Message, Message, Message>();
        var stubServer = new ActionServer<StubAction, Message, Message, Message>();
        var stubAsyncServer = new ActionServer<StubAction, Message, Message, Message>();
        using var goalQos = new QualityOfServiceProfile(QosPresetProfile.DEFAULT);
        using var resultQos = new QualityOfServiceProfile(QosPresetProfile.DEFAULT);
        using var cancelQos = new QualityOfServiceProfile(QosPresetProfile.DEFAULT);
        using var feedbackQos = new QualityOfServiceProfile(QosPresetProfile.SENSOR_DATA);
        using var statusQos = new QualityOfServiceProfile(QosPresetProfile.SENSOR_DATA);
        Func<ActionUuid, Message, ActionGoalResponse> goalCb = (_, _) => ActionGoalResponse.AcceptAndExecute;
        Action<ServerGoalHandle<StubAction, Message, Message, Message>> syncExecCb = _ => { };
        Func<ServerGoalHandle<StubAction, Message, Message, Message>, System.Threading.Tasks.Task> asyncExecCb =
            async _ => { await System.Threading.Tasks.Task.CompletedTask; };
        Func<ServerGoalHandle<StubAction, Message, Message, Message>, ActionCancelResponse> cancelCb =
            _ => ActionCancelResponse.Accept;
        var timeout = TimeSpan.FromSeconds(42);
        int clientCreateCalls = 0, syncCreateCalls = 0, asyncCreateCalls = 0;
        using var spinEntered = new ManualResetEventSlim();
        using var releaseSpin = new ManualResetEventSlim();

        Ros2cs.OnCreateActionClientWithArgs = (name, g, r, c, fb, st) =>
        {
            clientCreateCalls++;
            Check(name == "/fib" && ReferenceEquals(g, goalQos) && ReferenceEquals(r, resultQos)
                && ReferenceEquals(c, cancelQos) && ReferenceEquals(fb, feedbackQos) && ReferenceEquals(st, statusQos),
                "CreateActionClient forwarded unexpected arguments");
            return stubClient;
        };
        Ros2cs.OnCreateActionServerSync = (name, gcb, ecb, ccb, rt, g, r, c, fb, st) =>
        {
            syncCreateCalls++;
            Check(name == "/fib" && ReferenceEquals(gcb, goalCb) && ReferenceEquals(ecb, syncExecCb)
                && ReferenceEquals(ccb, cancelCb) && rt == timeout
                && ReferenceEquals(g, goalQos) && ReferenceEquals(r, resultQos)
                && ReferenceEquals(c, cancelQos) && ReferenceEquals(fb, feedbackQos) && ReferenceEquals(st, statusQos),
                "Sync CreateActionServer forwarded unexpected arguments");
            return stubServer;
        };
        Ros2cs.OnCreateActionServerAsync = (name, gcb, ecb, ccb, rt, g, r, c, fb, st) =>
        {
            asyncCreateCalls++;
            Check(name == "/fib_async" && ReferenceEquals(gcb, goalCb) && ReferenceEquals(ecb, asyncExecCb)
                && ReferenceEquals(ccb, cancelCb) && rt == timeout
                && ReferenceEquals(g, goalQos) && ReferenceEquals(r, resultQos)
                && ReferenceEquals(c, cancelQos) && ReferenceEquals(fb, feedbackQos) && ReferenceEquals(st, statusQos),
                "Async CreateActionServer forwarded unexpected arguments");
            return stubAsyncServer;
        };
        Ros2cs.OnRemoveActionClient = value =>
        {
            Check(ReferenceEquals(value, stubClient), "RemoveActionClient forwarded wrong client");
            clientRemoved++;
            return true;
        };
        Ros2cs.OnRemoveActionServer = value =>
        {
            Check(ReferenceEquals(value, stubServer), "RemoveActionServer forwarded wrong server");
            serverRemoved++;
            return true;
        };
        Ros2cs.OnSpinOnce = (nodes, _) =>
        {
            if (nodes.Count == 0)
                return;
            spinEntered.Set();
            releaseSpin.Wait(waitTimeout);
        };

        try
        {
            var createdClient = node.CreateActionClient<StubAction, Message, Message, Message>(
                "/fib", goalQos, resultQos, cancelQos, feedbackQos, statusQos);
            var createdServer = node.CreateActionServer<StubAction, Message, Message, Message>(
                "/fib", goalCb, syncExecCb, cancelCb, timeout, goalQos, resultQos, cancelQos, feedbackQos, statusQos);
            var createdAsyncServer = node.CreateActionServer<StubAction, Message, Message, Message>(
                "/fib_async", goalCb, asyncExecCb, cancelCb, timeout, goalQos, resultQos, cancelQos, feedbackQos, statusQos);
            Check(ReferenceEquals(createdClient, stubClient), "CreateActionClient returned wrong instance");
            Check(ReferenceEquals(createdServer, stubServer), "CreateActionServer returned wrong instance");
            Check(ReferenceEquals(createdAsyncServer, stubAsyncServer), "Async CreateActionServer returned wrong instance");
            Check(clientCreateCalls == 1 && syncCreateCalls == 1 && asyncCreateCalls == 1,
                $"Unexpected action create call counts: client={clientCreateCalls}, sync={syncCreateCalls}, async={asyncCreateCalls}");

            Check(spinEntered.Wait(waitTimeout), "Blocked spin did not start");
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 3; i++)
            {
                Check(!node.RemoveActionClient(createdClient), "Client removal succeeded while spin held spinGate");
                Check(!node.RemoveActionServer(createdServer), "Server removal succeeded while spin held spinGate");
            }
            watch.Stop();
            Check(watch.Elapsed < TimeSpan.FromSeconds(1),
                $"Action removals exceeded single spin-gate timeout budget: {watch.ElapsedMilliseconds} ms");
            Check(clientRemoved == 0 && serverRemoved == 0, "Action removal ran while spin held spinGate");

            releaseSpin.Set();
            WaitFor(() => node.RemoveActionClient(createdClient), "Client removal failed after spin release");
            WaitFor(() => node.RemoveActionServer(createdServer), "Server removal failed after spin release");
            Check(clientRemoved == 1 && serverRemoved == 1,
                $"Expected one removal each, got client={clientRemoved}, server={serverRemoved}");
        }
        finally
        {
            releaseSpin.Set();
            Ros2cs.OnSpinOnce = null;
            Ros2cs.OnCreateActionClient = _ => throw new NotSupportedException();
            Ros2cs.OnCreateActionServer = _ => throw new NotSupportedException();
            Ros2cs.OnCreateActionClientWithArgs = null;
            Ros2cs.OnCreateActionServerSync = null;
            Ros2cs.OnCreateActionServerAsync = null;
            Ros2cs.OnRemoveActionClient = _ => throw new NotSupportedException();
            Ros2cs.OnRemoveActionServer = _ => throw new NotSupportedException();
        }
    }

    private static void CoreActionsRejectPlainNodeWithoutIActionNode()
    {
        using var core = new ROS2UnityCore();
        ROS2Node node = core.CreateNode("plain_node_actions");
        node.node = new Ros2cs.PlainNativeNode();

        CheckThrowsNotSupported(() => node.CreateActionClient<StubAction, Message, Message, Message>("/fib"));
        CheckThrowsNotSupported(() => node.CreateActionServer<StubAction, Message, Message, Message>(
            "/fib",
            (_, _) => ActionGoalResponse.Reject,
            _ => { }));
        CheckThrowsNotSupported(() => node.CreateActionServer<StubAction, Message, Message, Message>(
            "/fib_async",
            (_, _) => ActionGoalResponse.Reject,
            async _ => { await System.Threading.Tasks.Task.CompletedTask; }));
        CheckThrowsNotSupported(() => node.RemoveActionClient(new ActionClient<StubAction, Message, Message, Message>()));
        CheckThrowsNotSupported(() => node.RemoveActionServer(new ActionServer<StubAction, Message, Message, Message>()));
        node.node = new Ros2cs.NativeNode();
    }

    private static void CoreActionRemovalsReturnFalseAfterDispose()
    {
        int calls = 0;
        Ros2cs.OnRemoveActionClient = _ => { calls++; return true; };
        Ros2cs.OnRemoveActionServer = _ => { calls++; return true; };
        try
        {
            using var core = new ROS2UnityCore();
            ROS2Node node = core.CreateNode("disposed_action_node");
            Check(node.TryDispose(), "Node did not dispose cleanly");
            Check(!node.RemoveActionClient(new ActionClient<StubAction, Message, Message, Message>()),
                "RemoveActionClient succeeded after node disposal");
            Check(!node.RemoveActionServer(new ActionServer<StubAction, Message, Message, Message>()),
                "RemoveActionServer succeeded after node disposal");
            Check(calls == 0, "Disposed node invoked native action removal hooks");
        }
        finally
        {
            Ros2cs.OnRemoveActionClient = _ => throw new NotSupportedException();
            Ros2cs.OnRemoveActionServer = _ => throw new NotSupportedException();
        }
    }

    private static void CoreActionRemovalsReturnFalseDuringConcurrentDispose()
    {
        int calls = 0;
        using var removeNodeEntered = new ManualResetEventSlim();
        Ros2cs.OnRemoveActionClient = _ => { Interlocked.Increment(ref calls); return true; };
        Ros2cs.OnRemoveActionServer = _ => { Interlocked.Increment(ref calls); return true; };
        try
        {
            using var core = new ROS2UnityCore();
            ROS2Node node = core.CreateNode("racing_action_node");
            var client = new ActionClient<StubAction, Message, Message, Message>();
            var server = new ActionServer<StubAction, Message, Message, Message>();

            using var clientStarted = new ManualResetEventSlim();
            using var serverStarted = new ManualResetEventSlim();
            Thread clientThread = null;
            Thread serverThread = null;
            System.Threading.Tasks.Task<bool> removeClientTask = null;
            System.Threading.Tasks.Task<bool> removeServerTask = null;
            Ros2cs.NodeOutcome = _ =>
            {
                removeNodeEntered.Set();
                var clientTcs = new System.Threading.Tasks.TaskCompletionSource<bool>(
                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                var serverTcs = new System.Threading.Tasks.TaskCompletionSource<bool>(
                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                removeClientTask = clientTcs.Task;
                removeServerTask = serverTcs.Task;
                clientThread = new Thread(() =>
                {
                    clientStarted.Set();
                    try { clientTcs.SetResult(node.RemoveActionClient(client)); }
                    catch (Exception ex) { clientTcs.SetException(ex); }
                }) { IsBackground = true };
                serverThread = new Thread(() =>
                {
                    serverStarted.Set();
                    try { serverTcs.SetResult(node.RemoveActionServer(server)); }
                    catch (Exception ex) { serverTcs.SetException(ex); }
                }) { IsBackground = true };
                clientThread.Start();
                serverThread.Start();
                WaitFor(() => clientStarted.IsSet && serverStarted.IsSet, "Background action removal threads did not start");
                WaitFor(() =>
                    (clientThread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0
                    && (serverThread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                    "Background action removal threads did not block on spinGate");
                return NativeReleaseResult.Succeeded;
            };
            Check(node.TryDispose(), "Node did not dispose cleanly during concurrent action removals");
            Check(removeNodeEntered.IsSet, "TryRemoveNode hook did not run");
            Check(!removeClientTask.GetAwaiter().GetResult(), "Concurrent RemoveActionClient did not return false");
            Check(!removeServerTask.GetAwaiter().GetResult(), "Concurrent RemoveActionServer did not return false");
            Check(calls == 0, "Concurrent action removal invoked native removal during/after disposal");
        }
        finally
        {
            Ros2cs.NodeOutcome = _ => NativeReleaseResult.Succeeded;
            Ros2cs.OnRemoveActionClient = _ => throw new NotSupportedException();
            Ros2cs.OnRemoveActionServer = _ => throw new NotSupportedException();
        }
    }

    private static void CheckThrowsNotSupported(Action action)
    {
        try
        {
            action();
        }
        catch (NotSupportedException)
        {
            return;
        }
        throw new InvalidOperationException("Expected NotSupportedException for plain INode without IActionNode");
    }
}
