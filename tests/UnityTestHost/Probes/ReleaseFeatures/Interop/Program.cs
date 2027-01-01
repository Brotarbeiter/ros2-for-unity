using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using example_interfaces.action;
using ROS2;

// Bidirectional rclpy <-> packaged C# Fibonacci action interop probe.
internal static class Program
{
    private static readonly int[][] ExpectedFeedback =
    {
        new[] { 0, 1, 1 },
        new[] { 0, 1, 1, 2 },
        new[] { 0, 1, 1, 2, 3 },
        new[] { 0, 1, 1, 2, 3, 5 }
    };

    private static readonly int[] ExpectedResult = { 0, 1, 1, 2, 3, 5 };

    private static void SpinUntil(INode node, Func<bool> predicate, string what, int timeoutMs = 20000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return;
            Ros2cs.SpinOnce(node, 0.05);
        }
        throw new TimeoutException("Timed out waiting for: " + what);
    }

    private static void AssertSequence(int[] actual, int[] expected, string label)
    {
        if (actual == null || actual.Length != expected.Length)
            throw new Exception($"{label} length mismatch");
        for (int i = 0; i < expected.Length; i++)
        {
            if (actual[i] != expected[i])
                throw new Exception($"{label}[{i}] mismatch: {actual[i]} != {expected[i]}");
        }
    }

    private static int Main(string[] args)
    {
        string mode = args[0];
        string actionName = args[1];
        string readyFile = args.Length > 2 ? args[2] : "";
        Ros2cs.Init();
        try
        {
            using var node = Ros2cs.CreateNode("rv_interop_" + mode + "_" + Guid.NewGuid().ToString("N"));
            if (mode == "client") return RunClient(node, actionName);
            if (mode == "server") return RunServer(node, actionName, readyFile);
            throw new ArgumentException("Unknown mode: " + mode);
        }
        finally
        {
            if (Ros2cs.Ok()) Ros2cs.Shutdown();
        }
    }

    private static int RunClient(INode node, string actionName)
    {
        var ackPub = node.CreatePublisher<std_msgs.msg.Int32>(actionName + "_fb_ack");
        var client = ((IActionNode)node).CreateActionClient<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(actionName);
        if (!client.WaitForActionServer(TimeSpan.FromSeconds(15)))
            throw new Exception("rclpy action server unavailable");

        var fbs = new List<int[]>();
        var fbDone = new ManualResetEventSlim(false);
        var gt = client.SendGoalAsync(new Fibonacci_Goal { Order = 5 }, fb =>
        {
            int count;
            lock (fbs)
            {
                fbs.Add((int[])fb.Sequence.Clone());
                count = fbs.Count;
            }
            ackPub.Publish(new std_msgs.msg.Int32 { Data = count });
            if (count >= ExpectedFeedback.Length) fbDone.Set();
        });
        SpinUntil(node, () => gt.IsCompleted, "goal resp");
        var gh = gt.GetAwaiter().GetResult();
        if (!gh.Accepted) throw new Exception("goal rejected by rclpy");
        var rt = gh.GetResultAsync();
        var resultWatch = Stopwatch.StartNew();
        long lastAckMs = -1000;
        while (!rt.IsCompleted && resultWatch.ElapsedMilliseconds < 20000)
        {
            Ros2cs.SpinOnce(node, 0.05);
            if (fbDone.IsSet && resultWatch.ElapsedMilliseconds - lastAckMs >= 100)
            {
                int count;
                lock (fbs) { count = fbs.Count; }
                ackPub.Publish(new std_msgs.msg.Int32 { Data = count });
                lastAckMs = resultWatch.ElapsedMilliseconds;
            }
        }
        if (!rt.IsCompleted) throw new TimeoutException("Timed out waiting for: result resp");
        var rr = rt.GetAwaiter().GetResult();
        if (rr.Status != ActionGoalStatus.Succeeded)
            throw new Exception($"unexpected roundtrip status: {rr.Status}");
        AssertSequence(rr.Result.Sequence, ExpectedResult, "result");
        // Verify feedback completion independently from the result task.
        SpinUntil(node, () => fbDone.IsSet, "all roundtrip feedbacks", 5000);
        lock (fbs)
        {
            if (fbs.Count != ExpectedFeedback.Length)
                throw new Exception($"feedback count mismatch: {fbs.Count} != {ExpectedFeedback.Length}");
            for (int i = 0; i < ExpectedFeedback.Length; i++)
                AssertSequence(fbs[i], ExpectedFeedback[i], $"feedback[{i}]");
        }
        Console.WriteLine("CS_CLIENT_RCLPY_SERVER_ROUNDTRIP_PASS");

        var cgt = client.SendGoalAsync(new Fibonacci_Goal { Order = 50 });
        SpinUntil(node, () => cgt.IsCompleted, "cancel goal resp");
        var cgh = cgt.GetAwaiter().GetResult();
        var crt = cgh.GetResultAsync();
        Thread.Sleep(150);
        var ct = cgh.CancelGoalAsync();
        SpinUntil(node, () => ct.IsCompleted, "cancel resp");
        if (ct.GetAwaiter().GetResult().ReturnCode != ActionCancelErrorCode.None)
            throw new Exception("rclpy rejected cancel");
        SpinUntil(node, () => crt.IsCompleted, "cancel terminal result");
        if (crt.GetAwaiter().GetResult().Status != ActionGoalStatus.Canceled)
            throw new Exception("expected Canceled status from rclpy");
        Console.WriteLine("CS_CLIENT_RCLPY_SERVER_CANCEL_PASS");
        return 0;
    }

    private static int RunServer(INode node, string actionName, string readyFile)
    {
        int doneCount = 0;
        int ackCount = 0;
        var ackDone = new ManualResetEventSlim(false);
        node.CreateSubscription<std_msgs.msg.Int32>(actionName + "_fb_ack", msg =>
        {
            int cur;
            do
            {
                cur = Volatile.Read(ref ackCount);
                if (msg.Data <= cur) break;
            } while (Interlocked.CompareExchange(ref ackCount, msg.Data, cur) != cur);
            if (Volatile.Read(ref ackCount) >= ExpectedFeedback.Length) ackDone.Set();
        });
        ((IActionNode)node).CreateActionServer<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(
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
                        Interlocked.Increment(ref doneCount);
                        return;
                    }
                    seq.Add(seq[i] + seq[i - 1]);
                    handle.PublishFeedback(new Fibonacci_Feedback { Sequence = seq.ToArray() });
                    if (handle.Goal.Order > 10) await Task.Delay(80).ConfigureAwait(false);
                }
                if (handle.Goal.Order <= 10 && !ackDone.Wait(TimeSpan.FromSeconds(10)))
                {
                    handle.Abort(new Fibonacci_Result { Sequence = seq.ToArray() });
                    throw new TimeoutException($"rclpy client acked {Volatile.Read(ref ackCount)}/{ExpectedFeedback.Length} feedbacks");
                }
                handle.Succeed(new Fibonacci_Result { Sequence = seq.ToArray() });
                Interlocked.Increment(ref doneCount);
            },
            handle => ActionCancelResponse.Accept);
        if (!string.IsNullOrEmpty(readyFile))
            System.IO.File.WriteAllText(readyFile, "ready");
        SpinUntil(node, () => Volatile.Read(ref doneCount) >= 2, "two rclpy goals finished", 30000);
        var tail = Stopwatch.StartNew();
        while (tail.ElapsedMilliseconds < 1000) Ros2cs.SpinOnce(node, 0.05);
        Console.WriteLine("CS_SERVER_RCLPY_CLIENT_PASS");
        return 0;
    }
}
