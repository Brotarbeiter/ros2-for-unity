using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using example_interfaces.action;
using NUnit.Framework;
using ROS2;

// Formal release feature tests stored outside Assets/ and copied into a disposable host project
// by run_release_verification.py. Covers Actions, WakeSpin, fixed arrays, and WStrings.
public class ReleaseActionWakeEditModeTests
{
    private static readonly int[][] ExpectedOrder5Feedback =
    {
        new[] { 0, 1, 1 }, new[] { 0, 1, 1, 2 }, new[] { 0, 1, 1, 2, 3 }, new[] { 0, 1, 1, 2, 3, 5 }
    };
    private static readonly int[][] ExpectedOrder4Feedback =
    {
        new[] { 0, 1, 1 }, new[] { 0, 1, 1, 2 }, new[] { 0, 1, 1, 2, 3 }
    };

    private static void WaitUntil(Func<bool> predicate, string what, int timeoutMs = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return;
            Thread.Sleep(15);
        }
        Assert.Fail("Timed out waiting for: " + what);
    }

    private static void AssertFeedbackSequence(List<int[]> actual, int[][] expected, string label)
    {
        Assert.That(actual.Count, Is.EqualTo(expected.Length), label + " feedback count mismatch");
        for (int i = 0; i < expected.Length; i++)
            Assert.That(actual[i], Is.EqualTo(expected[i]), label + " feedback[" + i + "] mismatch");
    }

    [Test]
    public void Ros2NodeActionSyncAsyncAndCancel()
    {
        var core = new ROS2UnityCore();
        Assert.That(core.Ok(), Is.True);
        try
        {
            string suffix = Guid.NewGuid().ToString("N");
            var serverNode = core.CreateNode("rv_em_srv_" + suffix);
            var clientNode = core.CreateNode("rv_em_cli_" + suffix);
            try
            {
                RunSyncFibonacci(serverNode, clientNode, "/rv_em_sync_" + suffix);
                RunAsyncAndCancelFibonacci(serverNode, clientNode, "/rv_em_async_" + suffix);
            }
            finally
            {
                core.RemoveNode(clientNode);
                core.RemoveNode(serverNode);
            }
        }
        finally
        {
            core.DestroyNow();
        }
    }

    private static void RunSyncFibonacci(ROS2Node serverNode, ROS2Node clientNode, string actionName)
    {
        using var allFeedbacks = new ManualResetEventSlim(false);
        var srv = serverNode.CreateActionServer<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(
            actionName,
            (id, goal) => ActionGoalResponse.AcceptAndExecute,
            handle =>
            {
                var seq = new List<int> { 0, 1 };
                for (int i = 1; i < handle.Goal.Order; i++)
                {
                    seq.Add(seq[i] + seq[i - 1]);
                    handle.PublishFeedback(new Fibonacci_Feedback { Sequence = seq.ToArray() });
                }
                if (!allFeedbacks.Wait(TimeSpan.FromSeconds(10)))
                {
                    using var abortRes = new Fibonacci_Result { Sequence = seq.ToArray() };
                    handle.Abort(abortRes);
                    return;
                }
                using var res = new Fibonacci_Result { Sequence = seq.ToArray() };
                handle.Succeed(res);
            });
        var cli = clientNode.CreateActionClient<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(actionName);
        Assert.That(cli.WaitForActionServer(TimeSpan.FromSeconds(10)), Is.True, "sync server unavailable");
        var feedbacks = new List<int[]>();
        var goalTask = cli.SendGoalAsync(new Fibonacci_Goal { Order = 5 }, fb =>
        {
            lock (feedbacks)
            {
                feedbacks.Add((int[])fb.Sequence.Clone());
                if (feedbacks.Count >= ExpectedOrder5Feedback.Length) allFeedbacks.Set();
            }
        });
        WaitUntil(() => goalTask.IsCompleted, "sync goal accepted");
        var gh = goalTask.GetAwaiter().GetResult();
        Assert.That(gh.Accepted, Is.True);
        var resTask = gh.GetResultAsync();
        WaitUntil(() => resTask.IsCompleted, "sync goal result");
        var resResp = resTask.GetAwaiter().GetResult();
        Assert.That(resResp.Status, Is.EqualTo(ActionGoalStatus.Succeeded));
        Assert.That(resResp.Result.Sequence, Is.EqualTo(new[] { 0, 1, 1, 2, 3, 5 }));
        WaitUntil(() => allFeedbacks.IsSet, "sync feedbacks", 5000);
        lock (feedbacks) { AssertFeedbackSequence(feedbacks, ExpectedOrder5Feedback, "sync"); }
        Assert.That(clientNode.RemoveActionClient(cli), Is.True);
        Assert.That(serverNode.RemoveActionServer(srv), Is.True);
    }

    private static void RunAsyncAndCancelFibonacci(ROS2Node serverNode, ROS2Node clientNode, string actionName)
    {
        using var allFeedbacks = new ManualResetEventSlim(false);
        var srv = serverNode.CreateActionServer<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(
            actionName,
            (id, goal) => ActionGoalResponse.AcceptAndExecute,
            async handle =>
            {
                var seq = new List<int> { 0, 1 };
                for (int i = 1; i < handle.Goal.Order; i++)
                {
                    if (handle.IsCancelRequested)
                    {
                        handle.Canceled(new Fibonacci_Result { Sequence = seq.ToArray() });
                        return;
                    }
                    seq.Add(seq[i] + seq[i - 1]);
                    handle.PublishFeedback(new Fibonacci_Feedback { Sequence = seq.ToArray() });
                    if (handle.Goal.Order > 10) await Task.Delay(50).ConfigureAwait(false);
                }
                if (handle.Goal.Order <= 10 && !allFeedbacks.Wait(TimeSpan.FromSeconds(10)))
                {
                    handle.Abort(new Fibonacci_Result { Sequence = seq.ToArray() });
                    return;
                }
                handle.Succeed(new Fibonacci_Result { Sequence = seq.ToArray() });
            },
            handle => ActionCancelResponse.Accept);
        var cli = clientNode.CreateActionClient<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(actionName);
        Assert.That(cli.WaitForActionServer(TimeSpan.FromSeconds(10)), Is.True, "async server unavailable");

        var feedbacks = new List<int[]>();
        var okGoalTask = cli.SendGoalAsync(new Fibonacci_Goal { Order = 4 }, fb =>
        {
            lock (feedbacks)
            {
                feedbacks.Add((int[])fb.Sequence.Clone());
                if (feedbacks.Count >= ExpectedOrder4Feedback.Length) allFeedbacks.Set();
            }
        });
        WaitUntil(() => okGoalTask.IsCompleted, "async ok goal accepted");
        var okResTask = okGoalTask.GetAwaiter().GetResult().GetResultAsync();
        WaitUntil(() => okResTask.IsCompleted, "async ok goal result");
        Assert.That(okResTask.GetAwaiter().GetResult().Status, Is.EqualTo(ActionGoalStatus.Succeeded));
        Assert.That(okResTask.GetAwaiter().GetResult().Result.Sequence, Is.EqualTo(new[] { 0, 1, 1, 2, 3 }));
        WaitUntil(() => allFeedbacks.IsSet, "async feedbacks", 5000);
        lock (feedbacks) { AssertFeedbackSequence(feedbacks, ExpectedOrder4Feedback, "async"); }

        var cGoalTask = cli.SendGoalAsync(new Fibonacci_Goal { Order = 50 });
        WaitUntil(() => cGoalTask.IsCompleted, "cancel goal accepted");
        var cHandle = cGoalTask.GetAwaiter().GetResult();
        var cResTask = cHandle.GetResultAsync();
        Thread.Sleep(80);
        var cancelTask = cHandle.CancelGoalAsync();
        WaitUntil(() => cancelTask.IsCompleted, "cancel response");
        Assert.That(cancelTask.GetAwaiter().GetResult().ReturnCode, Is.EqualTo(ActionCancelErrorCode.None));
        WaitUntil(() => cResTask.IsCompleted, "cancel terminal result");
        Assert.That(cResTask.GetAwaiter().GetResult().Status, Is.EqualTo(ActionGoalStatus.Canceled));
        Assert.That(clientNode.RemoveActionClient(cli), Is.True);
        Assert.That(serverNode.RemoveActionServer(srv), Is.True);
    }

    [Test]
    public void FixedArraysValidationAndRoundtrip()
    {
        using var arrays = new test_msgs.msg.Arrays();
        var nestedEx = Assert.Throws<InvalidOperationException>(() => arrays.WriteNativeMessage());
        Assert.That(nestedEx.Message, Does.Contain("basic_types_values[0]"));
        arrays.ReadNativeMessage();
        arrays.Int32_values = new[] { 1, 2 };
        Assert.That(Assert.Throws<InvalidOperationException>(() => arrays.WriteNativeMessage()).Message, Does.Contain("int32_values"));
        arrays.Int32_values = new[] { 10, 20, 30 };
        arrays.WriteNativeMessage();
        arrays.Int32_values = null;
        Assert.That(Assert.Throws<InvalidOperationException>(() => arrays.WriteNativeMessage()).Message, Does.Contain("int32_values"));
        arrays.ReadNativeMessage();
        Assert.That(arrays.Int32_values, Is.EqualTo(new[] { 10, 20, 30 }));
    }

    [Test]
    public void WStringsReuseAndEmojiRoundtrip()
    {
        using var ws = new test_msgs.msg.WStrings();
        string[] fixedVals = { "äöü 中文 \U0001F680", "", "日本語" };
        string[][] steps =
        {
            new[] { "first \U0001F680", "第二", "troisième" },
            Array.Empty<string>(),
            new[] { "solo \U0001F389" },
            new[] { "a", "b \U0001F600", "c 世界" }
        };
        ws.Array_of_wstrings = fixedVals;
        foreach (var step in steps)
        {
            ws.Bounded_sequence_of_wstrings = step;
            ws.Unbounded_sequence_of_wstrings = step;
            ws.WriteNativeMessage();
            ws.Array_of_wstrings = new[] { "", "", "" };
            ws.Bounded_sequence_of_wstrings = new[] { "stale" };
            ws.Unbounded_sequence_of_wstrings = new[] { "stale", "extra" };
            ws.ReadNativeMessage();
            Assert.That(ws.Array_of_wstrings, Is.EqualTo(fixedVals));
            Assert.That(ws.Bounded_sequence_of_wstrings, Is.EqualTo(step));
            Assert.That(ws.Unbounded_sequence_of_wstrings, Is.EqualTo(step));
        }
    }

    [Test]
    public void WakeSpinInterruptsWaitPromptly()
    {
        var core = new ROS2UnityCore();
        Assert.That(core.Ok(), Is.True);
        try
        {
            using var node = Ros2cs.CreateNode("rv_wake_node_" + Guid.NewGuid().ToString("N"));
            node.CreateSubscription<std_msgs.msg.String>("/rv_wake_" + Guid.NewGuid().ToString("N"), _ => { });
            // Warm up lazy native wait-set initialization before starting the blocking wait.
            Ros2cs.SpinOnce(node, 0.05);
            using var enteringSpin = new ManualResetEventSlim(false);
            var spinTask = Task.Run(() =>
            {
                enteringSpin.Set();
                return Ros2cs.SpinOnce(node, 5.0);
            });
            try
            {
                Assert.That(enteringSpin.Wait(TimeSpan.FromSeconds(5)), Is.True, "spin worker did not start");
                Thread.Sleep(250);
                Assert.That(spinTask.IsCompleted, Is.False, "SpinOnce returned before WakeSpin was called");
                var sw = Stopwatch.StartNew();
                Ros2cs.WakeSpin();
                Assert.That(spinTask.Wait(TimeSpan.FromMilliseconds(2000)), Is.True, "WakeSpin did not interrupt SpinOnce promptly");
                sw.Stop();
                Assert.That(spinTask.Result, Is.True);
                Assert.That(sw.ElapsedMilliseconds, Is.LessThan(2000), "WakeSpin took " + sw.ElapsedMilliseconds + "ms");
            }
            finally
            {
                if (!spinTask.IsCompleted)
                {
                    Ros2cs.WakeSpin();
                    spinTask.Wait(TimeSpan.FromSeconds(2));
                }
            }
        }
        finally
        {
            core.DestroyNow();
        }
    }
}
