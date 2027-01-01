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
        using var spinEntered = new ManualResetEventSlim();
        using var releaseSpin = new ManualResetEventSlim();

        Ros2cs.OnCreateActionClient = name => stubClient;
        Ros2cs.OnCreateActionServer = name => stubServer;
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
            var createdClient = node.CreateActionClient<StubAction, Message, Message, Message>("/fib");
            var createdServer = node.CreateActionServer<StubAction, Message, Message, Message>(
                "/fib",
                (_, _) => ActionGoalResponse.AcceptAndExecute,
                _ => { });
            var createdAsyncServer = node.CreateActionServer<StubAction, Message, Message, Message>(
                "/fib_async",
                (_, _) => ActionGoalResponse.AcceptAndExecute,
                async _ => { await System.Threading.Tasks.Task.CompletedTask; });
            Check(ReferenceEquals(createdClient, stubClient), "CreateActionClient returned wrong instance");
            Check(ReferenceEquals(createdServer, stubServer), "CreateActionServer returned wrong instance");
            Check(ReferenceEquals(createdAsyncServer, stubServer), "Async CreateActionServer returned wrong instance");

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
