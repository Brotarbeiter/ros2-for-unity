using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using example_interfaces.action;
using ROS2;

// Edge-case self checks (reject, remove-active, resultTimeout) and bidirectional rclpy interop modes.
public sealed partial class ReleaseActionPlayerProbe
{
    private static void RunRejectAndRemoveActiveCheck(ROS2Node serverNode, ROS2Node clientNode, string actionName)
    {
        using var execEntered = new ManualResetEventSlim(false);
        using var releaseExec = new ManualResetEventSlim(false);
        using var execFinished = new ManualResetEventSlim(false);
        ServerGoalHandle<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback> activeHandle = null;

        var srv = serverNode.CreateActionServer<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(
            actionName,
            (id, goal) => goal.Order < 0 ? ActionGoalResponse.Reject : ActionGoalResponse.AcceptAndExecute,
            handle =>
            {
                activeHandle = handle;
                execEntered.Set();
                releaseExec.Wait(TimeSpan.FromSeconds(10));
                try
                {
                    if (handle.IsActive)
                    {
                        using var res = new Fibonacci_Result { Sequence = new[] { 0, 1 } };
                        handle.Abort(res);
                    }
                }
                catch (Exception)
                {
                    // Expected if the server was removed while the goal was executing.
                }
                finally
                {
                    execFinished.Set();
                }
            });
        var cli = clientNode.CreateActionClient<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(actionName);
        if (!cli.WaitForActionServer(TimeSpan.FromSeconds(10))) throw new Exception("edge server unavailable");

        // 1. Negative order goal must be rejected.
        var rg = cli.SendGoalAsync(new Fibonacci_Goal { Order = -1 });
        WaitUntil(() => rg.IsCompleted, "reject goal");
        if (rg.GetAwaiter().GetResult().Accepted) throw new Exception("negative order goal was unexpectedly accepted");
        UnityEngine.Debug.Log("RV_ACTION_REJECT_PASS");

        // 2. Removing the server while a goal is active must clear handle.IsActive.
        var hg = cli.SendGoalAsync(new Fibonacci_Goal { Order = 3 });
        WaitUntil(() => hg.IsCompleted, "active goal accept");
        WaitUntil(() => execEntered.IsSet, "active goal execute entered", 10000);
        if (activeHandle == null || !activeHandle.IsActive)
            throw new Exception("expected active handle.IsActive == true before RemoveActionServer");
        if (!serverNode.RemoveActionServer(srv))
            throw new Exception("failed to remove active action server");
        if (activeHandle.IsActive)
            throw new Exception("expected active handle.IsActive == false after RemoveActionServer");
        releaseExec.Set();
        WaitUntil(() => execFinished.IsSet, "active goal callback exited", 10000);
        if (!clientNode.RemoveActionClient(cli))
            throw new Exception("failed to remove edge action client");
        UnityEngine.Debug.Log("RV_ACTION_REMOVE_ACTIVE_PASS");
    }

    private static void RunResultTimeoutCheck(ROS2Node serverNode, ROS2Node clientNode, string actionName)
    {
        using var goalDone = new ManualResetEventSlim(false);
        var srv = serverNode.CreateActionServer<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(
            actionName,
            (id, goal) => ActionGoalResponse.AcceptAndExecute,
            handle =>
            {
                using var res = new Fibonacci_Result { Sequence = new[] { 0, 1, 1 } };
                handle.Succeed(res);
                goalDone.Set();
            },
            resultTimeout: TimeSpan.FromMilliseconds(200));
        var cli = clientNode.CreateActionClient<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(actionName);
        if (!cli.WaitForActionServer(TimeSpan.FromSeconds(10))) throw new Exception("timeout server unavailable");

        var gt = cli.SendGoalAsync(new Fibonacci_Goal { Order = 2 });
        WaitUntil(() => gt.IsCompleted, "timeout goal accept");
        var gh = gt.GetAwaiter().GetResult();
        if (!gh.Accepted) throw new Exception("timeout goal unexpectedly rejected");
        WaitUntil(() => goalDone.IsSet, "timeout goal finished on server", 10000);
        // Wait 6x resultTimeout (200 ms) so rcl_action expires the finished goal while executor spins.
        Thread.Sleep(1200);
        var rt = gh.GetResultAsync();
        WaitUntil(() => rt.IsCompleted, "expired get_result", 10000);
        var rr = rt.GetAwaiter().GetResult();
        if (rr.Status != ActionGoalStatus.Unknown)
            throw new Exception("expected expired goal status Unknown, got " + rr.Status);
        if (rr.Result.Sequence != null && rr.Result.Sequence.Length != 0)
            throw new Exception("expected empty result sequence for expired goal, got length " + rr.Result.Sequence.Length);
        if (!clientNode.RemoveActionClient(cli) || !serverNode.RemoveActionServer(srv))
            throw new Exception("failed to remove timeout action entities");
        UnityEngine.Debug.Log("RV_ACTION_TIMEOUT_PASS");
    }

    private static void RunInteropClient(ROS2Node clientNode, string actionName)
    {
        var ackPub = clientNode.CreatePublisher<std_msgs.msg.Int32>(actionName + "_fb_ack");
        var client = clientNode.CreateActionClient<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(actionName);
        if (!client.WaitForActionServer(TimeSpan.FromSeconds(15)))
            throw new Exception("rclpy action server unavailable");

        var fbs = new List<int[]>();
        using var fbDone = new ManualResetEventSlim(false);
        var gt = client.SendGoalAsync(new Fibonacci_Goal { Order = 5 }, fb =>
        {
            int count;
            lock (fbs)
            {
                fbs.Add((int[])fb.Sequence.Clone());
                count = fbs.Count;
            }
            ackPub.Publish(new std_msgs.msg.Int32 { Data = count });
            if (count >= ExpectedOrder5Feedback.Length) fbDone.Set();
        });
        WaitUntil(() => gt.IsCompleted, "interop client goal resp");
        var gh = gt.GetAwaiter().GetResult();
        if (!gh.Accepted) throw new Exception("goal rejected by rclpy");
        var rt = gh.GetResultAsync();
        var watch = Stopwatch.StartNew();
        long lastAckMs = -1000;
        while (!rt.IsCompleted && watch.ElapsedMilliseconds < 20000)
        {
            if (fbDone.IsSet && watch.ElapsedMilliseconds - lastAckMs >= 100)
            {
                int count;
                lock (fbs) { count = fbs.Count; }
                ackPub.Publish(new std_msgs.msg.Int32 { Data = count });
                lastAckMs = watch.ElapsedMilliseconds;
            }
            Thread.Sleep(15);
        }
        if (!rt.IsCompleted) throw new TimeoutException("Timed out waiting for interop result resp");
        var rr = rt.GetAwaiter().GetResult();
        if (rr.Status != ActionGoalStatus.Succeeded)
            throw new Exception("unexpected interop roundtrip status: " + rr.Status);
        AssertEqual(rr.Result.Sequence, ExpectedOrder5Result, "interop result", (a, b) => a == b);
        WaitUntil(() => fbDone.IsSet, "all interop feedbacks", 5000);
        lock (fbs) { AssertFeedbacks(fbs, ExpectedOrder5Feedback, "interop client"); }
        UnityEngine.Debug.Log("RV_PLAYER_RCLPY_CLIENT_ROUNDTRIP_PASS");

        var cgt = client.SendGoalAsync(new Fibonacci_Goal { Order = 50 });
        WaitUntil(() => cgt.IsCompleted, "interop cancel goal resp");
        var cgh = cgt.GetAwaiter().GetResult();
        var crt = cgh.GetResultAsync();
        Thread.Sleep(150);
        var ct = cgh.CancelGoalAsync();
        WaitUntil(() => ct.IsCompleted, "interop cancel resp");
        if (ct.GetAwaiter().GetResult().ReturnCode != ActionCancelErrorCode.None)
            throw new Exception("rclpy rejected cancel");
        WaitUntil(() => crt.IsCompleted, "interop cancel terminal result");
        if (crt.GetAwaiter().GetResult().Status != ActionGoalStatus.Canceled)
            throw new Exception("expected Canceled status from rclpy");
        clientNode.RemoveActionClient(client);
        UnityEngine.Debug.Log("RV_PLAYER_RCLPY_CLIENT_CANCEL_PASS");
    }

    private static void RunInteropServer(ROS2Node serverNode, string actionName, string readyFile)
    {
        int doneCount = 0;
        int ackCount = 0;
        using var ackDone = new ManualResetEventSlim(false);
        serverNode.CreateSubscription<std_msgs.msg.Int32>(actionName + "_fb_ack", msg =>
        {
            int cur;
            do
            {
                cur = Volatile.Read(ref ackCount);
                if (msg.Data <= cur) break;
            } while (Interlocked.CompareExchange(ref ackCount, msg.Data, cur) != cur);
            if (Volatile.Read(ref ackCount) >= ExpectedOrder5Feedback.Length) ackDone.Set();
        });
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
                    throw new TimeoutException("rclpy client acked " + Volatile.Read(ref ackCount) + "/" + ExpectedOrder5Feedback.Length + " feedbacks");
                }
                handle.Succeed(new Fibonacci_Result { Sequence = seq.ToArray() });
                Interlocked.Increment(ref doneCount);
            },
            handle => ActionCancelResponse.Accept);
        if (!string.IsNullOrEmpty(readyFile))
            File.WriteAllText(readyFile, "ready");
        WaitUntil(() => Volatile.Read(ref doneCount) >= 2, "two rclpy goals finished", 30000);
        // Allow executor to flush the final result response before shutting down.
        Thread.Sleep(1000);
        serverNode.RemoveActionServer(srv);
        UnityEngine.Debug.Log("RV_PLAYER_RCLPY_SERVER_PASS");
    }
}
