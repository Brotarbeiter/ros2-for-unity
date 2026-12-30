using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ROS2;

internal static partial class Program
{
    private static void CoreAdvancesSpinGenerationBeforeWaitingForSpinGate()
    {
        using var core = new ROS2UnityCore();
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        ROS2Node node = core.CreateNode("spin_generation_handoff");
        var executor = (ROS2ExecutorLifecycle)typeof(ROS2UnityCore).GetField("executor", flags).GetValue(core);

        TimeSpan waitTimeout = TimeSpan.FromSeconds(5);
        int spinCount = 0;
        using var spin1Entered = new ManualResetEventSlim();
        using var releaseSpin1 = new ManualResetEventSlim();
        using var holderWaiting = new ManualResetEventSlim();
        using var holderAcquired = new ManualResetEventSlim();
        using var releaseHolder = new ManualResetEventSlim();
        using var removeStarted = new ManualResetEventSlim();
        bool executorStopped = false;

        Ros2cs.OnRemovePublisher = _ => true;
        Ros2cs.OnSpinOnce = (nodes, _) =>
        {
            if (nodes.Count == 0)
                return;

            if (Interlocked.Increment(ref spinCount) == 1)
            {
                spin1Entered.Set();
                releaseSpin1.Wait(waitTimeout);
            }
        };

        try
        {
            // Step 1: exhaust spin 1's wait budget while SpinOnce is blocked.
            Check(spin1Entered.Wait(waitTimeout), "First blocked spin did not start");
            Check(!node.RemovePublisher(null), "Removal succeeded while spin 1 held the spin gate");

            // Step 2: park a holder on spinGate before releasing spin 1 so it acquires the lock before spin 2.
            var holderTask = Task.Run(() =>
            {
                holderWaiting.Set();
                lock (executor.SpinGate)
                {
                    holderAcquired.Set();
                    releaseHolder.Wait(waitTimeout);
                }
            });
            Check(holderWaiting.Wait(waitTimeout), "Holder thread did not start waiting");
            Thread.Sleep(20);
            releaseSpin1.Set();
            Check(holderAcquired.Wait(waitTimeout), "Holder thread did not acquire spinGate");
            Check(Volatile.Read(ref spinCount) == 1,
                $"Executor entered spin {Volatile.Read(ref spinCount)} before the holder acquired spinGate");

            // Step 3: let the executor finish its loop delay and block on lock (spinGate) for spin 2.
            Thread.Sleep(100);

            // Step 4: remove while the holder keeps spinGate, then release after ~40 ms.
            var removeTask = Task.Run(() =>
            {
                removeStarted.Set();
                return node.RemovePublisher(null);
            });
            Check(removeStarted.Wait(waitTimeout), "Removal thread did not start");
            Thread.Sleep(40);
            releaseHolder.Set();

            Check(holderTask.Wait(waitTimeout), "Holder thread did not finish");
            Check(removeTask.Wait(waitTimeout), "Removal thread did not finish");
            Check(removeTask.Result,
                "Removal returned false without waiting after the executor advanced to the next spin");

            Check(executor.Stop(), "Executor did not stop");
            executorStopped = true;
        }
        finally
        {
            releaseSpin1.Set();
            releaseHolder.Set();
            if (!executorStopped)
            {
                try { executor.Stop(); } catch { }
            }
            Ros2cs.OnSpinOnce = null;
            Ros2cs.OnRemovePublisher = _ => throw new NotSupportedException();
        }
    }

    private static void CoreConcurrentRemovalsShareOneWaitBudget()
    {
        using var core = new ROS2UnityCore();
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        ROS2Node first = core.CreateNode("spin_shared_budget_1");
        ROS2Node second = core.CreateNode("spin_shared_budget_2");
        var executor = (ROS2ExecutorLifecycle)typeof(ROS2UnityCore).GetField("executor", flags).GetValue(core);

        TimeSpan waitTimeout = TimeSpan.FromSeconds(5);
        int blockedSpin = 0;
        using var spin1Entered = new ManualResetEventSlim();
        using var releaseSpin1 = new ManualResetEventSlim();
        using var spin2Entered = new ManualResetEventSlim();
        using var releaseSpin2 = new ManualResetEventSlim();
        using var firstStarted = new ManualResetEventSlim();
        using var bothReadyForShortSpin = new CountdownEvent(2);
        bool executorStopped = false;

        Ros2cs.OnRemovePublisher = _ => true;
        Ros2cs.OnSpinOnce = (nodes, _) =>
        {
            if (Volatile.Read(ref blockedSpin) == 0 && nodes.Count < 2)
                return;

            int spin = Interlocked.Increment(ref blockedSpin);
            if (spin == 1)
            {
                spin1Entered.Set();
                releaseSpin1.Wait(waitTimeout);
            }
            else if (spin == 2)
            {
                spin2Entered.Set();
                releaseSpin2.Wait(waitTimeout);
            }
        };

        try
        {
            Check(spin1Entered.Wait(waitTimeout), "First blocked spin did not start");

            // Start the first removal, wait 150 ms while it is inside the 250 ms wait, then start a second removal
            // on another thread. Both must share the same ~250 ms deadline instead of waiting 250 ms each.
            var firstWatch = new System.Diagnostics.Stopwatch();
            var firstTask = Task.Run(() =>
            {
                firstStarted.Set();
                firstWatch.Start();
                bool removed = first.RemovePublisher(null);
                firstWatch.Stop();
                return removed;
            });

            Check(firstStarted.Wait(waitTimeout), "First concurrent removal did not start");
            Thread.Sleep(150);
            var secondWatch = System.Diagnostics.Stopwatch.StartNew();
            bool secondResult = second.RemovePublisher(null);
            secondWatch.Stop();

            Check(firstTask.Wait(waitTimeout), "First concurrent removal did not finish");
            Check(!firstTask.Result && !secondResult,
                "Concurrent removals succeeded while the spin gate was still held");
            Check(secondWatch.Elapsed < TimeSpan.FromMilliseconds(200),
                $"Second concurrent removal did not share the first wait budget ({secondWatch.Elapsed.TotalMilliseconds:F0} ms; first {firstWatch.Elapsed.TotalMilliseconds:F0} ms)");

            // After the shared budget expires, a follow-up attempt during the same spin returns immediately.
            secondWatch.Restart();
            Check(!first.RemovePublisher(null), "Follow-up removal succeeded while the spin gate was held");
            secondWatch.Stop();
            Check(secondWatch.Elapsed < TimeSpan.FromMilliseconds(100),
                $"Follow-up removal waited after the shared budget expired ({secondWatch.Elapsed.TotalMilliseconds:F0} ms)");

            // During a short spin, both concurrent removals must wait briefly and succeed rather than spuriously failing.
            releaseSpin1.Set();
            Check(spin2Entered.Wait(waitTimeout), "Second spin did not start");
            var shortFirst = Task.Run(() =>
            {
                bothReadyForShortSpin.Signal();
                return first.RemovePublisher(null);
            });
            var shortSecond = Task.Run(() =>
            {
                bothReadyForShortSpin.Signal();
                return second.RemovePublisher(null);
            });
            Check(bothReadyForShortSpin.Wait(waitTimeout), "Short-spin concurrent removals did not start");
            Thread.Sleep(40);
            releaseSpin2.Set();

            Check(Task.WhenAll(shortFirst, shortSecond).Wait(waitTimeout),
                "Short-spin concurrent removals did not finish");
            Check(shortFirst.Result && shortSecond.Result,
                $"Concurrent removals spuriously failed during a short spin (first={shortFirst.Result}, second={shortSecond.Result})");

            Check(executor.Stop(), "Executor did not stop");
            executorStopped = true;
        }
        finally
        {
            releaseSpin1.Set();
            releaseSpin2.Set();
            if (!executorStopped)
            {
                try { executor.Stop(); } catch { }
            }
            Ros2cs.OnSpinOnce = null;
            Ros2cs.OnRemovePublisher = _ => throw new NotSupportedException();
        }
    }

    private static void CoreBacksOffSpinGateTimeoutPerSpin()
    {
        using var core = new ROS2UnityCore();
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        ROS2Node first = core.CreateNode("spin_backoff_core_1");
        ROS2Node second = core.CreateNode("spin_backoff_core_2");
        var executor = (ROS2ExecutorLifecycle)typeof(ROS2UnityCore).GetField("executor", flags).GetValue(core);

        CheckSpinGateTimeoutBackoff(
            first,
            second,
            executor,
            minInitialNodes: 2,
            start: null,
            queueForRetry: null,
            tryReleaseAllOnce: () =>
            {
                Check(!core.TryRemoveNode(first) || first.IsReleasedSuccessfully,
                    "Unexpected first node removal result");
                Check(!core.TryRemoveNode(second) || second.IsReleasedSuccessfully,
                    "Unexpected second node removal result");
            });
    }

    private static void CheckSpinGateTimeoutBackoff(
        ROS2Node first,
        ROS2Node second,
        ROS2ExecutorLifecycle executor,
        int minInitialNodes,
        Action start,
        Action queueForRetry,
        Action tryReleaseAllOnce)
    {
        TimeSpan waitTimeout = TimeSpan.FromSeconds(5);
        TimeSpan singleWaitUpperBound = TimeSpan.FromSeconds(1);
        TimeSpan singleWaitLowerBound = TimeSpan.FromMilliseconds(150);
        int baseRemovals = Ros2cs.RemoveNodeCalls;
        int blockedSpin = 0;
        using var spin1Entered = new ManualResetEventSlim();
        using var releaseSpin1 = new ManualResetEventSlim();
        using var spin2Entered = new ManualResetEventSlim();
        using var releaseSpin2 = new ManualResetEventSlim();
        bool executorStopped = false;

        Ros2cs.OnSpinOnce = (nodes, _) =>
        {
            if (Volatile.Read(ref blockedSpin) == 0 && nodes.Count < minInitialNodes)
                return;

            int spin = Interlocked.Increment(ref blockedSpin);
            if (spin == 1)
            {
                spin1Entered.Set();
                releaseSpin1.Wait(waitTimeout);
            }
            else if (spin == 2)
            {
                spin2Entered.Set();
                releaseSpin2.Wait(waitTimeout);
            }
        };

        try
        {
            start?.Invoke();
            Check(spin1Entered.Wait(waitTimeout), "First blocked spin did not start");
            queueForRetry?.Invoke();

            // Ten release attempts across two nodes during one blocked spin must wait at most once.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 5; i++)
            {
                tryReleaseAllOnce();
            }
            watch.Stop();
            Check(watch.Elapsed >= singleWaitLowerBound,
                $"Blocked spin 1 returned too quickly ({watch.Elapsed.TotalMilliseconds:F0} ms); expected one wait");
            Check(watch.Elapsed < singleWaitUpperBound,
                $"Blocked spin 1 waited repeatedly ({watch.Elapsed.TotalMilliseconds:F0} ms for 10 attempts)");
            Check(!first.IsDisposed && !second.IsDisposed && Ros2cs.RemoveNodeCalls == baseRemovals,
                "Nodes were released while spin 1 still held the spin gate");

            // Releasing spin 1 lets spin 2 enter and acquire a fresh timeout budget.
            releaseSpin1.Set();
            Check(spin2Entered.Wait(waitTimeout), "Second blocked spin did not start");

            watch.Restart();
            for (int i = 0; i < 3; i++)
            {
                tryReleaseAllOnce();
            }
            watch.Stop();
            Check(watch.Elapsed >= singleWaitLowerBound,
                $"Blocked spin 2 did not allow a fresh wait ({watch.Elapsed.TotalMilliseconds:F0} ms)");
            Check(watch.Elapsed < singleWaitUpperBound,
                $"Blocked spin 2 waited repeatedly ({watch.Elapsed.TotalMilliseconds:F0} ms for 6 attempts)");
            Check(!first.IsDisposed && !second.IsDisposed && Ros2cs.RemoveNodeCalls == baseRemovals,
                "Nodes were released while spin 2 still held the spin gate");

            // Stop the executor immediately after spin 2 ends so no third spin starts; even though
            // the last spin timed out, TryEnter(0) must succeed without waiting.
            var quittingField = typeof(ROS2ExecutorLifecycle)
                .GetField("quitting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var stopTask = Task.Run(() => Check(executor.Stop(), "Executor did not stop after releasing spin"));
            WaitFor(() => stopTask.IsCompleted || (bool)quittingField.GetValue(executor), "Executor stop did not begin");
            releaseSpin2.Set();
            Check(stopTask.Wait(waitTimeout), "Executor stop did not complete");
            executorStopped = true;

            watch.Restart();
            tryReleaseAllOnce();
            watch.Stop();
            Check(watch.Elapsed < TimeSpan.FromMilliseconds(150),
                $"Release after executor stop waited unnecessarily ({watch.Elapsed.TotalMilliseconds:F0} ms)");
            Check(first.IsReleasedSuccessfully && second.IsReleasedSuccessfully,
                "Nodes did not release after executor stopped");
            Check(Ros2cs.RemoveNodeCalls - baseRemovals == 2,
                "Each node must be released natively exactly once");
        }
        finally
        {
            releaseSpin1.Set();
            releaseSpin2.Set();
            if (!executorStopped)
            {
                try { executor.Stop(); } catch { }
            }
            Ros2cs.OnSpinOnce = null;
        }
    }

}
