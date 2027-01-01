using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using example_interfaces.action;
using ROS2;
using UnityEngine;

// Player probe for release Action, fixed-array, and WStrings verification (Mono and IL2CPP).
// Supports -rvActionMode self|client|server (defaults to self).
public sealed partial class ReleaseActionPlayerProbe : MonoBehaviour
{
    private static readonly int[][] ExpectedOrder5Feedback =
    {
        new[] { 0, 1, 1 }, new[] { 0, 1, 1, 2 }, new[] { 0, 1, 1, 2, 3 }, new[] { 0, 1, 1, 2, 3, 5 }
    };
    private static readonly int[][] ExpectedOrder4Feedback =
    {
        new[] { 0, 1, 1 }, new[] { 0, 1, 1, 2 }, new[] { 0, 1, 1, 2, 3 }
    };
    private static readonly int[] ExpectedOrder5Result = { 0, 1, 1, 2, 3, 5 };

    private ROS2UnityComponent ros2Unity;
    private bool started;
    private volatile int pendingExitCode = -1;
    private string actionMode = "self";
    private string actionNameArg;
    private string readyFileArg;

    private static string GetArg(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name) return args[i + 1];
        }
        return null;
    }

    private void Start()
    {
        actionMode = (GetArg("-rvActionMode") ?? "self").Trim().ToLowerInvariant();
        actionNameArg = GetArg("-rvActionName");
        readyFileArg = GetArg("-rvReadyFile");
        UnityEngine.Debug.Log("RV_PLAYER_PROBE_START mode=" + actionMode);
        ros2Unity = gameObject.AddComponent<ROS2UnityComponent>();
    }

    private void Update()
    {
        int code = pendingExitCode;
        if (code >= 0) { enabled = false; Application.Quit(code); return; }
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

    private static void AssertEqual<T>(T[] actual, T[] expected, string label, Func<T, T, bool> eq)
    {
        if (actual == null || actual.Length != expected.Length)
            throw new Exception(label + " length mismatch");
        for (int i = 0; i < expected.Length; i++)
            if (!eq(actual[i], expected[i]))
                throw new Exception(label + " element[" + i + "] mismatch: '" + actual[i] + "' != '" + expected[i] + "'");
    }

    private static void AssertFeedbacks(List<int[]> actual, int[][] expected, string label)
    {
        if (actual.Count != expected.Length)
            throw new Exception(label + " feedback count mismatch: " + actual.Count + " != " + expected.Length);
        for (int i = 0; i < expected.Length; i++)
            AssertEqual(actual[i], expected[i], label + " feedback[" + i + "]", (a, b) => a == b);
    }

    private void RunChecks(ROS2Node serverNode, ROS2Node clientNode)
    {
        try
        {
            if (actionMode == "client")
            {
                if (string.IsNullOrEmpty(actionNameArg))
                    throw new ArgumentException("Missing -rvActionName for client mode");
                RunInteropClient(clientNode, actionNameArg);
                UnityEngine.Debug.Log("RV_PLAYER_PROBE_ALL_PASS");
                pendingExitCode = 0;
                return;
            }
            if (actionMode == "server")
            {
                if (string.IsNullOrEmpty(actionNameArg))
                    throw new ArgumentException("Missing -rvActionName for server mode");
                RunInteropServer(serverNode, actionNameArg, readyFileArg);
                UnityEngine.Debug.Log("RV_PLAYER_PROBE_ALL_PASS");
                pendingExitCode = 0;
                return;
            }
            if (actionMode != "self")
                throw new ArgumentException("Unknown -rvActionMode: " + actionMode);

            string suffix = Guid.NewGuid().ToString("N");
            RunSyncCheck(serverNode, clientNode, "/rv_pl_sync_" + suffix);
            RunAsyncAndCancelCheck(serverNode, clientNode, "/rv_pl_async_" + suffix);
            RunRejectAndRemoveActiveCheck(serverNode, clientNode, "/rv_pl_edge_" + suffix);
            RunResultTimeoutCheck(serverNode, clientNode, "/rv_pl_timeout_" + suffix);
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
        if (!cli.WaitForActionServer(TimeSpan.FromSeconds(10))) throw new Exception("sync server unavailable");
        var fbs = new List<int[]>();
        var gt = cli.SendGoalAsync(new Fibonacci_Goal { Order = 5 }, fb =>
        {
            lock (fbs)
            {
                fbs.Add((int[])fb.Sequence.Clone());
                if (fbs.Count >= ExpectedOrder5Feedback.Length) allFeedbacks.Set();
            }
        });
        WaitUntil(() => gt.IsCompleted, "sync goal");
        var rt = gt.GetAwaiter().GetResult().GetResultAsync();
        WaitUntil(() => rt.IsCompleted, "sync result");
        var rr = rt.GetAwaiter().GetResult();
        if (rr.Status != ActionGoalStatus.Succeeded) throw new Exception("sync status mismatch: " + rr.Status);
        AssertEqual(rr.Result.Sequence, new[] { 0, 1, 1, 2, 3, 5 }, "sync result", (a, b) => a == b);
        WaitUntil(() => allFeedbacks.IsSet, "sync feedbacks", 5000);
        lock (fbs) { AssertFeedbacks(fbs, ExpectedOrder5Feedback, "sync"); }
        if (!clientNode.RemoveActionClient(cli) || !serverNode.RemoveActionServer(srv))
            throw new Exception("failed to remove sync action entities");
        UnityEngine.Debug.Log("RV_ACTION_SYNC_PASS");
    }

    private static void RunAsyncAndCancelCheck(ROS2Node serverNode, ROS2Node clientNode, string actionName)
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
                    if (handle.IsCancelRequested) { handle.Canceled(new Fibonacci_Result { Sequence = seq.ToArray() }); return; }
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
        if (!cli.WaitForActionServer(TimeSpan.FromSeconds(10))) throw new Exception("async server unavailable");

        var fbs = new List<int[]>();
        var ag = cli.SendGoalAsync(new Fibonacci_Goal { Order = 4 }, fb =>
        {
            lock (fbs)
            {
                fbs.Add((int[])fb.Sequence.Clone());
                if (fbs.Count >= ExpectedOrder4Feedback.Length) allFeedbacks.Set();
            }
        });
        WaitUntil(() => ag.IsCompleted, "async goal");
        var ar = ag.GetAwaiter().GetResult().GetResultAsync();
        WaitUntil(() => ar.IsCompleted, "async result");
        var arr = ar.GetAwaiter().GetResult();
        if (arr.Status != ActionGoalStatus.Succeeded) throw new Exception("async status mismatch: " + arr.Status);
        AssertEqual(arr.Result.Sequence, new[] { 0, 1, 1, 2, 3 }, "async result", (a, b) => a == b);
        WaitUntil(() => allFeedbacks.IsSet, "async feedbacks", 5000);
        lock (fbs) { AssertFeedbacks(fbs, ExpectedOrder4Feedback, "async"); }
        UnityEngine.Debug.Log("RV_ACTION_ASYNC_PASS");

        var cg = cli.SendGoalAsync(new Fibonacci_Goal { Order = 50 });
        WaitUntil(() => cg.IsCompleted, "cancel goal");
        var ch = cg.GetAwaiter().GetResult();
        var cr = ch.GetResultAsync();
        Thread.Sleep(80);
        var cancelTask = ch.CancelGoalAsync();
        WaitUntil(() => cancelTask.IsCompleted, "cancel resp");
        if (cancelTask.GetAwaiter().GetResult().ReturnCode != ActionCancelErrorCode.None) throw new Exception("cancel rejected");
        WaitUntil(() => cr.IsCompleted, "cancel result");
        if (cr.GetAwaiter().GetResult().Status != ActionGoalStatus.Canceled) throw new Exception("cancel status mismatch");
        if (!clientNode.RemoveActionClient(cli) || !serverNode.RemoveActionServer(srv))
            throw new Exception("failed to remove async action entities");
        UnityEngine.Debug.Log("RV_ACTION_CANCEL_PASS");
    }

    private static void ExpectFieldError(Action action, string field, string label)
    {
        try { action(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(field)) { return; }
        throw new Exception(label + " did not throw with field '" + field + "'");
    }

    private static void RunArraysAndWStringsCheck()
    {
        using (var arrays = new test_msgs.msg.Arrays())
        {
            ExpectFieldError(() => arrays.WriteNativeMessage(), "basic_types_values[0]", "fresh Arrays nested null");
            arrays.ReadNativeMessage();
            arrays.Int32_values = new[] { 1, 2 };
            ExpectFieldError(() => arrays.WriteNativeMessage(), "int32_values", "wrong-length fixed array");
            arrays.Int32_values = new[] { 10, 20, 30 };
            arrays.WriteNativeMessage();
            arrays.Int32_values = null;
            ExpectFieldError(() => arrays.WriteNativeMessage(), "int32_values", "null fixed array");
            arrays.ReadNativeMessage();
            AssertEqual(arrays.Int32_values, new[] { 10, 20, 30 }, "fixed array roundtrip", (a, b) => a == b);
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
                AssertEqual(ws.Array_of_wstrings, fixedVals, "array_of_wstrings", (a, b) => string.Equals(a, b, StringComparison.Ordinal));
                AssertEqual(ws.Bounded_sequence_of_wstrings, step, "bounded_sequence_of_wstrings", (a, b) => string.Equals(a, b, StringComparison.Ordinal));
                AssertEqual(ws.Unbounded_sequence_of_wstrings, step, "unbounded_sequence_of_wstrings", (a, b) => string.Equals(a, b, StringComparison.Ordinal));
            }
        }
        UnityEngine.Debug.Log("RV_ARRAY_WSTRING_PASS");
    }
}
