using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using example_interfaces.action;
using ROS2;
using UnityEngine;

// Player probe for release Action, fixed-array, and WStrings verification (Mono and IL2CPP).
public sealed class ReleaseActionPlayerProbe : MonoBehaviour
{
    private static readonly int[][] ExpectedOrder5Feedback =
    {
        new[] { 0, 1, 1 },
        new[] { 0, 1, 1, 2 },
        new[] { 0, 1, 1, 2, 3 },
        new[] { 0, 1, 1, 2, 3, 5 }
    };

    private static readonly int[][] ExpectedOrder4Feedback =
    {
        new[] { 0, 1, 1 },
        new[] { 0, 1, 1, 2 },
        new[] { 0, 1, 1, 2, 3 }
    };

    private ROS2UnityComponent ros2Unity;
    private bool started;
    private volatile int pendingExitCode = -1;

    private void Start()
    {
        UnityEngine.Debug.Log("RV_PLAYER_PROBE_START");
        ros2Unity = gameObject.AddComponent<ROS2UnityComponent>();
    }

    private void Update()
    {
        int code = pendingExitCode;
        if (code >= 0)
        {
            enabled = false;
            Application.Quit(code);
            return;
        }
        if (started || !ros2Unity.Ok()) return;
        started = true;
        var serverNode = ros2Unity.CreateNode("rv_pl_srv_" + Guid.NewGuid().ToString("N"));
        var clientNode = ros2Unity.CreateNode("rv_pl_cli_" + Guid.NewGuid().ToString("N"));
        Task.Run(() => RunChecks(serverNode, clientNode));
    }

    private static void WaitUntil(Func<bool> predicate, string what, int timeoutMs = 20000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return;
            Thread.Sleep(15);
        }
        throw new TimeoutException("Timed out waiting for: " + what);
    }

    private static void AssertSequenceEqual(int[] actual, int[] expected, string label)
    {
        if (actual == null || actual.Length != expected.Length)
            throw new Exception(label + " length mismatch");
        for (int i = 0; i < expected.Length; i++)
        {
            if (actual[i] != expected[i])
                throw new Exception(label + " element[" + i + "] mismatch: " + actual[i] + " != " + expected[i]);
        }
    }

    private static void AssertStringSequenceEqual(string[] actual, string[] expected, string label)
    {
        if (actual == null || actual.Length != expected.Length)
            throw new Exception(label + " length mismatch");
        for (int i = 0; i < expected.Length; i++)
        {
            if (!string.Equals(actual[i], expected[i], StringComparison.Ordinal))
                throw new Exception(label + " element[" + i + "] mismatch: '" + actual[i] + "' != '" + expected[i] + "'");
        }
    }

    private static void AssertFeedbacks(List<int[]> actual, int[][] expected, string label)
    {
        if (actual.Count != expected.Length)
            throw new Exception(label + " feedback count mismatch: " + actual.Count + " != " + expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            AssertSequenceEqual(actual[i], expected[i], label + " feedback[" + i + "]");
        }
    }

    private void RunChecks(ROS2Node serverNode, ROS2Node clientNode)
    {
        try
        {
            string suffix = Guid.NewGuid().ToString("N");
            RunSyncCheck(serverNode, clientNode, "/rv_pl_sync_" + suffix);
            RunAsyncAndCancelCheck(serverNode, clientNode, "/rv_pl_async_" + suffix);
            RunArraysAndWStringsCheck();
            UnityEngine.Debug.Log("RV_PLAYER_PROBE_ALL_PASS");
            pendingExitCode = 0;
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogException(ex);
            pendingExitCode = 2;
        }
    }

    private static void RunSyncCheck(ROS2Node serverNode, ROS2Node clientNode, string actionName)
    {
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
                    Thread.Sleep(10);
                }
                using (var res = new Fibonacci_Result { Sequence = seq.ToArray() })
                {
                    handle.Succeed(res);
                }
            });
        var cli = clientNode.CreateActionClient<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(actionName);
        if (!cli.WaitForActionServer(TimeSpan.FromSeconds(10))) throw new Exception("sync server unavailable");
        var fbs = new List<int[]>();
        var gt = cli.SendGoalAsync(new Fibonacci_Goal { Order = 5 }, fb =>
        {
            lock (fbs) { fbs.Add((int[])fb.Sequence.Clone()); }
        });
        WaitUntil(() => gt.IsCompleted, "sync goal");
        var rt = gt.GetAwaiter().GetResult().GetResultAsync();
        WaitUntil(() => rt.IsCompleted, "sync result");
        var rr = rt.GetAwaiter().GetResult();
        if (rr.Status != ActionGoalStatus.Succeeded) throw new Exception("sync status mismatch: " + rr.Status);
        AssertSequenceEqual(rr.Result.Sequence, new[] { 0, 1, 1, 2, 3, 5 }, "sync result");
        lock (fbs) { AssertFeedbacks(fbs, ExpectedOrder5Feedback, "sync"); }
        if (!clientNode.RemoveActionClient(cli) || !serverNode.RemoveActionServer(srv))
            throw new Exception("failed to remove sync action entities");
        UnityEngine.Debug.Log("RV_ACTION_SYNC_PASS");
    }

    private static void RunAsyncAndCancelCheck(ROS2Node serverNode, ROS2Node clientNode, string actionName)
    {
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
                    await Task.Delay(handle.Goal.Order > 10 ? 50 : 10).ConfigureAwait(false);
                }
                handle.Succeed(new Fibonacci_Result { Sequence = seq.ToArray() });
            },
            handle => ActionCancelResponse.Accept);
        var cli = clientNode.CreateActionClient<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(actionName);
        if (!cli.WaitForActionServer(TimeSpan.FromSeconds(10))) throw new Exception("async server unavailable");

        var fbs = new List<int[]>();
        var ag = cli.SendGoalAsync(new Fibonacci_Goal { Order = 4 }, fb =>
        {
            lock (fbs) { fbs.Add((int[])fb.Sequence.Clone()); }
        });
        WaitUntil(() => ag.IsCompleted, "async goal");
        var ar = ag.GetAwaiter().GetResult().GetResultAsync();
        WaitUntil(() => ar.IsCompleted, "async result");
        var arr = ar.GetAwaiter().GetResult();
        if (arr.Status != ActionGoalStatus.Succeeded) throw new Exception("async status mismatch: " + arr.Status);
        AssertSequenceEqual(arr.Result.Sequence, new[] { 0, 1, 1, 2, 3 }, "async result");
        lock (fbs) { AssertFeedbacks(fbs, ExpectedOrder4Feedback, "async"); }
        UnityEngine.Debug.Log("RV_ACTION_ASYNC_PASS");

        var cg = cli.SendGoalAsync(new Fibonacci_Goal { Order = 50 });
        WaitUntil(() => cg.IsCompleted, "cancel goal");
        var ch = cg.GetAwaiter().GetResult();
        var cr = ch.GetResultAsync();
        Thread.Sleep(80);
        var cancelTask = ch.CancelGoalAsync();
        WaitUntil(() => cancelTask.IsCompleted, "cancel resp");
        if (cancelTask.GetAwaiter().GetResult().ReturnCode != ActionCancelErrorCode.None)
            throw new Exception("cancel rejected");
        WaitUntil(() => cr.IsCompleted, "cancel result");
        if (cr.GetAwaiter().GetResult().Status != ActionGoalStatus.Canceled)
            throw new Exception("cancel status mismatch");
        if (!clientNode.RemoveActionClient(cli) || !serverNode.RemoveActionServer(srv))
            throw new Exception("failed to remove async action entities");
        UnityEngine.Debug.Log("RV_ACTION_CANCEL_PASS");
    }

    private static void RunArraysAndWStringsCheck()
    {
        using (var arrays = new test_msgs.msg.Arrays())
        {
            bool nestedThrew = false;
            try { arrays.WriteNativeMessage(); }
            catch (InvalidOperationException ex) { nestedThrew = ex.Message.Contains("basic_types_values[0]"); }
            if (!nestedThrew) throw new Exception("fresh Arrays nested null check did not throw");
            arrays.ReadNativeMessage();
            arrays.Int32_values = new[] { 1, 2 };
            bool lenThrew = false;
            try { arrays.WriteNativeMessage(); }
            catch (InvalidOperationException ex) { lenThrew = ex.Message.Contains("int32_values"); }
            if (!lenThrew) throw new Exception("wrong-length fixed array did not throw");
            arrays.Int32_values = new[] { 10, 20, 30 };
            arrays.WriteNativeMessage();
            arrays.Int32_values = null;
            bool nullThrew = false;
            try { arrays.WriteNativeMessage(); }
            catch (InvalidOperationException ex) { nullThrew = ex.Message.Contains("int32_values"); }
            if (!nullThrew) throw new Exception("null fixed array did not throw");
            arrays.ReadNativeMessage();
            AssertSequenceEqual(arrays.Int32_values, new[] { 10, 20, 30 }, "fixed array roundtrip");
        }
        using (var ws = new test_msgs.msg.WStrings())
        {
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
                AssertStringSequenceEqual(ws.Array_of_wstrings, fixedVals, "array_of_wstrings");
                AssertStringSequenceEqual(ws.Bounded_sequence_of_wstrings, step, "bounded_sequence_of_wstrings");
                AssertStringSequenceEqual(ws.Unbounded_sequence_of_wstrings, step, "unbounded_sequence_of_wstrings");
            }
        }
        UnityEngine.Debug.Log("RV_ARRAY_WSTRING_PASS");
    }
}
