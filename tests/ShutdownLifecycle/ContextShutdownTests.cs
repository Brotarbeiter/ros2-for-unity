using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ROS2;

internal static partial class Program
{
    private static void WaitsForNotification()
    {
        using var owner = new ROS2ForUnity();
        int attempts = 0;
        int shutdownCalls = Ros2cs.ShutdownCalls;
        ShutdownTestHooks.StopAll = () => ++attempts == 2;
        owner.Dispose();
        Check(attempts == 1 && Ros2cs.ShutdownCalls == shutdownCalls, "Retried without a notification");

        ROS2ForUnity.RetryPendingShutdown();
        Check(attempts == 2 && Ros2cs.ShutdownCalls == shutdownCalls + 1, "Later notification did not complete shutdown");
    }

    private static void ConsumesNotificationDuringAttempt()
    {
        using var owner = new ROS2ForUnity();
        int attempts = 0;
        int shutdownCalls = Ros2cs.ShutdownCalls;
        ShutdownTestHooks.StopAll = () =>
        {
            if (++attempts == 2)
            {
                return true;
            }

            Check(Task.Run(ROS2ForUnity.RetryPendingShutdown).Wait(TimeSpan.FromSeconds(5)),
                "Concurrent notification blocked on the active scan");
            Check(attempts == 1, "Started a second scan while the first scan was active");
            return false;
        };

        owner.Dispose();
        Check(attempts == 2 && Ros2cs.ShutdownCalls == shutdownCalls + 1, "In-flight notification was lost");
    }

    private static void SchedulesNotificationAtBudgetLimit()
    {
        using var owner = new ROS2ForUnity();
        using var shutdown = new ManualResetEventSlim();
        int initiatingThread = Environment.CurrentManagedThreadId;
        int synchronousAttempts = 0;
        int attempts = 0;
        int shutdownCalls = Ros2cs.ShutdownCalls;
        ShutdownTestHooks.StopAll = () =>
        {
            if (Environment.CurrentManagedThreadId == initiatingThread)
            {
                synchronousAttempts++;
            }

            if (Interlocked.Increment(ref attempts) == 3)
            {
                return true;
            }

            ROS2ForUnity.RetryPendingShutdown();
            return false;
        };
        Ros2cs.OnShutdown = shutdown.Set;
        try
        {
            owner.Dispose();
            Check(synchronousAttempts == 2, "The synchronous attempt budget is not two");
            Check(shutdown.Wait(TimeSpan.FromSeconds(5)), "Notification at the budget limit did not schedule a follow-up");
            Check(!owner.Ok(), "The old context is still active");
            Check(attempts == 3 && Ros2cs.ShutdownCalls == shutdownCalls + 1, "Expected one deferred scan and one native shutdown");
        }
        finally
        {
            Ros2cs.OnShutdown = () => { };
        }
    }

    private static void LastOwnerReleaseCompletesPendingShutdown()
    {
        SynchronizationContext previousContext = SynchronizationContext.Current;
        Func<bool> previousStopAll = ShutdownTestHooks.StopAll;
        SynchronizationContext.SetSynchronizationContext(null);
        ShutdownTestHooks.StopAll = ROS2UnityCore.StopAllExecutorsForRosShutdown;
        try
        {
            using var owner = new ROS2UnityCore();
            int shutdownCalls = Ros2cs.ShutdownCalls;

            Check(Task.Run(UnityEditor.EditorApplication.ExitPlayMode).Wait(TimeSpan.FromSeconds(5)),
                "Global shutdown did not return from the non-owner thread");
            Check(!owner.Ok() && Ros2cs.Ok() && Ros2cs.ShutdownCalls == shutdownCalls,
                "Global shutdown was not left pending with the Core registered");

            owner.Dispose();
            Check(!Ros2cs.Ok() && Ros2cs.ShutdownCalls == shutdownCalls + 1,
                "Last Core release did not complete native shutdown exactly once");

            owner.Dispose();
            Check(Ros2cs.ShutdownCalls == shutdownCalls + 1, "Repeated Core release called native shutdown again");

            using var next = new ROS2UnityCore();
            Check(next.Ok(), "Core could not start again after the pending shutdown completed");
        }
        finally
        {
            ShutdownTestHooks.StopAll = previousStopAll;
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private static void NativeFailureBlocksFurtherShutdownAndInit()
    {
        using var owner = new ROS2ForUnity();
        int shutdownCalls = Ros2cs.ShutdownCalls;
        int resetCalls = Ros2ForUnityNativePluginBootstrap.ResetCalls;
        var failure = new InvalidOperationException("Injected native shutdown failure");
        ShutdownTestHooks.StopAll = () => true;
        Ros2cs.OnShutdown = () =>
        {
            ROS2ForUnity.RetryPendingShutdown();
            throw failure;
        };

        UnityEditor.EditorApplication.ExitPlayMode();
        Check(Ros2cs.ShutdownCalls == shutdownCalls + 1, "Retried native shutdown immediately");
        Check(ReferenceEquals(UnityEngine.Debug.LastException, failure), "The native failure diagnostic was lost");

        owner.Dispose();
        ROS2ForUnity.RetryPendingShutdown();
        ROS2ForUnity.RetryPendingShutdown();
        Check(Ros2cs.ShutdownCalls == shutdownCalls + 1, "Owner release or a later notification retried native shutdown");
        Check(Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls, "Unsealed registration after failed native shutdown");
        Check(!owner.Ok(), "The failed context is still reported as operational");

        try
        {
            using var next = new ROS2ForUnity();
        }
        catch (InvalidOperationException e) when (e.Message.Contains("shutdown failed"))
        {
            return;
        }

        throw new InvalidOperationException("Allowed reinitialization after failed native shutdown");
    }

    private static void StandaloneContextReinitializes()
    {
        ShutdownTestHooks.StopAll = () => true;
        string metadataPath = Path.Combine(ROS2ForUnity.GetPluginPath(), "metadata_ros2cs.xml");
        string originalMetadata = File.ReadAllText(metadataPath);
        const string ownerVariable = "R2FU_STANDALONE_ROS_DISTRO_OWNER_PID";
        string originalOwner = Environment.GetEnvironmentVariable(ownerVariable);
        try
        {
            File.WriteAllText(metadataPath, originalMetadata.Replace("<standalone>false", "<standalone>true"));
            Environment.SetEnvironmentVariable(ownerVariable, "0");
            RejectContextInit("should not source ROS2");
            Environment.SetEnvironmentVariable("ROS_DISTRO", null);

            using (var first = new ROS2ForUnity())
                Check(first.Ok(), "Standalone Context did not initialize");

            Check(Environment.GetEnvironmentVariable(ownerVariable) == Environment.ProcessId.ToString(),
                "Standalone initialization did not record ownership for this process");
            using (var second = new ROS2ForUnity())
                Check(second.Ok(), "Standalone Context did not reinitialize");

            Environment.SetEnvironmentVariable("ROS_DISTRO", "humble");
            RejectContextInit("should not source ROS2");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROS_DISTRO", "jazzy");
            Environment.SetEnvironmentVariable(ownerVariable, originalOwner);
            File.WriteAllText(metadataPath, originalMetadata);
        }
    }

    private static void RetryBudgetExhaustionAllowsExplicitRecovery()
    {
        using var owner = new ROS2ForUnity();
        using var exhausted = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        int attempts = 0;
        int resetCalls = Ros2ForUnityNativePluginBootstrap.ResetCalls;
        ShutdownTestHooks.StopAll = () => true;
        Ros2cs.ShutdownOutcome = () =>
        {
            int attempt = Interlocked.Increment(ref attempts);
            if (attempt == 3)
                exhausted.Set();
            if (attempt < 4)
                return NativeReleaseResult.RetryableFailure;
            released.Set();
            return NativeReleaseResult.Succeeded;
        };

        owner.Dispose();
        Check(exhausted.Wait(TimeSpan.FromSeconds(5)), "Native shutdown did not exhaust its three-attempt budget");
        Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.RetryableFailure
            && ReferenceEquals(ROS2UnityCore.LastContextShutdownError, Ros2cs.RetryableError),
            "Pending Context shutdown did not expose the last retryable failure");
        RejectContextInit("shutting down");
        ROS2ForUnity.RetryPendingShutdown();
        Check(attempts == 3 && Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls,
            "Executor notification consumed a native retry or reset native ownership");

        Check(ROS2UnityCore.RetryPendingContextShutdown(), "Explicit shutdown request was rejected");
        Check(released.Wait(TimeSpan.FromSeconds(5)), "Explicit shutdown request did not resume native shutdown");
        Check(!owner.Ok(), "The released Context still reports ready");
        Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.Succeeded
            && ROS2UnityCore.LastContextShutdownError == null, "Successful recovery did not clear the pending outcome");
        Check(attempts == 4 && Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls + 1,
            "Native shutdown did not complete exactly once after explicit retry");
        Ros2cs.ShutdownOutcome = () => NativeReleaseResult.Succeeded;
        using var next = new ROS2ForUnity();
        Check(next.Ok(), "Context did not initialize after successful native shutdown");
    }

    private static void LastNativeResultWins()
    {
        using var owner = new ROS2ForUnity();
        using var terminal = new ManualResetEventSlim();
        int attempts = 0;
        int resetCalls = Ros2ForUnityNativePluginBootstrap.ResetCalls;
        Ros2cs.ShutdownOutcome = () =>
        {
            if (Interlocked.Increment(ref attempts) < 3)
                return NativeReleaseResult.RetryableFailure;
            terminal.Set();
            return NativeReleaseResult.TerminalFailure;
        };

        owner.Dispose();
        Check(terminal.Wait(TimeSpan.FromSeconds(5)), "Native shutdown never reached the terminal attempt");
        RejectContextInit("shutdown failed");
        ROS2ForUnity.RetryPendingShutdown();
        UnityEditor.EditorApplication.ExitPlayMode();
        Check(attempts == 3 && Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls,
            "Earlier attempts hid the terminal result or caused another release");
        Check(ReferenceEquals(UnityEngine.Debug.LastException, Ros2cs.TerminalError), "Lost the final native error");
        Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.TerminalFailure
            && ReferenceEquals(ROS2UnityCore.LastContextShutdownError, Ros2cs.TerminalError),
            "The public shutdown outcome did not retain the Context error");
    }

    private static void InitRollbackPreservesPendingShutdown()
    {
        using var retryStarted = new ManualResetEventSlim();
        using var releaseRetry = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        int attempts = 0;
        int resetCalls = Ros2ForUnityNativePluginBootstrap.ResetCalls;
        Ros2cs.OnGetRmwImplementation = () => throw new InvalidOperationException("Injected RMW lookup failure");
        Ros2cs.ShutdownOutcome = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return NativeReleaseResult.RetryableFailure;
            retryStarted.Set();
            Check(releaseRetry.Wait(TimeSpan.FromSeconds(5)), "Rollback test did not release the retry");
            released.Set();
            return NativeReleaseResult.Succeeded;
        };

        try
        {
            RejectContextInit("Injected RMW lookup failure");
            Check(retryStarted.Wait(TimeSpan.FromSeconds(5)), "Init rollback did not schedule native shutdown retry");
            Check(Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls, "Init rollback reset registration while native shutdown was pending");
        }
        finally
        {
            Ros2cs.OnGetRmwImplementation = () => "test";
            releaseRetry.Set();
        }

        Check(released.Wait(TimeSpan.FromSeconds(5)), "Init rollback did not reach native shutdown success");
        Ros2cs.ShutdownOutcome = () => NativeReleaseResult.Succeeded;
        using var next = new ROS2ForUnity();
        Check(next.Ok() && Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls + 1,
            "Init rollback did not recover the Context and native registration");
    }

    private static void CleanInitRollbackAllowsInit()
    {
        ROS2ForUnity.ContextGeneration previous = ShutDownGeneration();
        int resetCalls = Ros2ForUnityNativePluginBootstrap.ResetCalls;
        Ros2cs.InitRollback = NativeReleaseResult.Succeeded;
        try
        {
            Check(ReferenceEquals(FailContextInit(), Ros2cs.InitError), "Clean rollback did not rethrow the original Init error");
        }
        finally
        {
            Ros2cs.InitRollback = null;
        }

        Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.Succeeded
            && ROS2UnityCore.LastContextShutdownError == null, "Clean rollback was not reported as released");
        Check(previous.NativeShutdownResult == NativeReleaseResult.Succeeded && previous.NativeShutdownError == null,
            "Failed Init changed the previous generation");
        Check(Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls + 1, "Clean rollback did not reset native registration");
        using var next = new ROS2ForUnity();
        Check(next.Ok(), "Context did not initialize after a clean Init rollback");
    }

    private static void RetryableInitRollbackKeepsContextOwned()
    {
        ROS2ForUnity.ContextGeneration previous = ShutDownGeneration();
        using var retryStarted = new ManualResetEventSlim();
        using var releaseRetry = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        int attempts = 0;
        int resetCalls = Ros2ForUnityNativePluginBootstrap.ResetCalls;
        Ros2cs.InitRollback = NativeReleaseResult.RetryableFailure;
        Ros2cs.ShutdownOutcome = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return NativeReleaseResult.RetryableFailure;
            retryStarted.Set();
            Check(releaseRetry.Wait(TimeSpan.FromSeconds(5)), "Rollback test did not release the retry");
            released.Set();
            return NativeReleaseResult.Succeeded;
        };

        try
        {
            var error = FailContextInit() as AggregateException;
            Check(error != null && ReferenceEquals(error.InnerExceptions[0], Ros2cs.InitError),
                "Retryable rollback lost the original Init error");
            Check(retryStarted.Wait(TimeSpan.FromSeconds(5)), "Pending rollback did not schedule a native shutdown retry");
            // The retry holds the lifecycle lock while it waits here, so Init rejection is checked in the budget test.
            Check(Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls, "Pending rollback reset native registration");
            Check(previous.NativeShutdownResult == NativeReleaseResult.Succeeded && previous.NativeShutdownError == null,
                "Pending rollback was recorded in the previous generation");
        }
        finally
        {
            Ros2cs.InitRollback = null;
            releaseRetry.Set();
        }

        Check(released.Wait(TimeSpan.FromSeconds(5)), "Pending rollback did not reach native shutdown success");
        WaitFor(() => Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls + 1, "Released rollback did not reset native registration");
        Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.Succeeded
            && ROS2UnityCore.LastContextShutdownError == null, "Released rollback kept the retryable outcome");
        Ros2cs.ShutdownOutcome = () => NativeReleaseResult.Succeeded;
        using var next = new ROS2ForUnity();
        Check(next.Ok(), "Context did not initialize after the pending rollback was released");
    }

    private static void InitRollbackRetryBudgetAllowsExplicitRecovery()
    {
        using var exhausted = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        int attempts = 0;
        int resetCalls = Ros2ForUnityNativePluginBootstrap.ResetCalls;
        Ros2cs.InitRollback = NativeReleaseResult.RetryableFailure;
        Ros2cs.ShutdownOutcome = () =>
        {
            int attempt = Interlocked.Increment(ref attempts);
            if (attempt == 3)
                exhausted.Set();
            if (attempt < 4)
                return NativeReleaseResult.RetryableFailure;
            released.Set();
            return NativeReleaseResult.Succeeded;
        };

        try
        {
            Check(FailContextInit() is AggregateException, "Retryable rollback did not report the rollback error");
        }
        finally
        {
            Ros2cs.InitRollback = null;
        }

        Check(exhausted.Wait(TimeSpan.FromSeconds(5)), "Rollback did not exhaust its three-attempt budget");
        Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.RetryableFailure
            && ReferenceEquals(ROS2UnityCore.LastContextShutdownError, Ros2cs.RetryableError),
            "Exhausted rollback did not expose the retryable outcome");
        RejectContextInit("shutting down");
        Thread.Sleep(200);
        Check(attempts == 3 && Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls,
            "Exhausted rollback retried on its own or reset native registration");
        // The last attempt clears the in-progress flag after it returns, so poll until the request is accepted.
        WaitFor(ROS2UnityCore.RetryPendingContextShutdown, "Explicit retry was not accepted after the budget ran out");
        Check(released.Wait(TimeSpan.FromSeconds(5)), "Explicit retry did not resume the rollback");
        WaitFor(() => Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls + 1, "Recovered rollback did not reset native registration");
        Check(attempts == 4 && ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.Succeeded,
            "Recovered rollback kept the retryable outcome or released more than once");
        Ros2cs.ShutdownOutcome = () => NativeReleaseResult.Succeeded;
        using var next = new ROS2ForUnity();
        Check(next.Ok(), "Context did not initialize after explicit rollback recovery");
    }

    private static void TerminalInitRollbackFailsShutdown()
    {
        ROS2ForUnity.ContextGeneration previous = ShutDownGeneration();
        int resetCalls = Ros2ForUnityNativePluginBootstrap.ResetCalls;
        Ros2cs.InitRollback = NativeReleaseResult.TerminalFailure;
        try
        {
            var error = FailContextInit() as AggregateException;
            Check(error != null && ReferenceEquals(error.InnerExceptions[0], Ros2cs.InitError),
                "Terminal rollback lost the original Init error");
        }
        finally
        {
            Ros2cs.InitRollback = null;
        }

        Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.TerminalFailure
            && ReferenceEquals(ROS2UnityCore.LastContextShutdownError, Ros2cs.TerminalError),
            "Terminal rollback did not report the rollback error");
        Check(previous.NativeShutdownResult == NativeReleaseResult.Succeeded && previous.NativeShutdownError == null,
            "Terminal rollback was recorded in the previous generation");
        Check(Ros2ForUnityNativePluginBootstrap.ResetCalls == resetCalls, "Terminal rollback reset native registration");
        Check(!ROS2UnityCore.RetryPendingContextShutdown(), "Terminal rollback scheduled another native release");
        RejectContextInit("shutdown failed");
    }

}
