using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ROS2;

internal static partial class Program
{
    private static void Main(string[] args)
    {
        string dataPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string assetPath = Path.Combine(dataPath, "Ros2ForUnity");
        string pluginOs = OperatingSystem.IsWindows() ? "Windows" : "Linux";
        string pluginPath = Path.Combine(assetPath, "Plugins", pluginOs, "x86_64");
        Directory.CreateDirectory(pluginPath);
        File.WriteAllText(Path.Combine(assetPath, "metadata_ros2_for_unity.xml"),
            "<ros2_for_unity><ros2>jazzy</ros2></ros2_for_unity>");
        File.WriteAllText(Path.Combine(pluginPath, "metadata_ros2cs.xml"),
            "<ros2cs><ros2>jazzy</ros2><standalone>false</standalone></ros2cs>");
        UnityEngine.Application.dataPath = dataPath;
        Environment.SetEnvironmentVariable("ROS_DISTRO", "jazzy");

        int failures = 0;
        try
        {
#if TEST_UNITY_COMPONENT
            Action[] tests = [DeferredComponentNodeReleasePreservesTerminalFailure,
                ComponentRejectsNodeDisposedDuringCreation, ComponentRejectsNodeDisposedBeforePublication,
                ComponentReleasesNodeDisposedAfterPublication,
                ComponentBacksOffSpinGateTimeoutPerSpin,
                ComponentRollsBackNativeNodeWhenClockCreationThrows,
                ComponentDetachClearsAndRejectsDeferredParticipantRemovals,
                ActionServerExampleCancelsAfterFinalFeedbackDelay,
                ActionServerExampleStopsAfterDeactivationDuringDelay,
                ActionServerExampleStopsBeforeFeedbackWhenInactive,
                ActionServerExampleRespectsZeroLoopCancellation];
#else
            Action[] tests = args.Length == 0
                ? [CoreRejectsNodeDisposedDuringCreation, CoreRejectsNodeDisposedBeforePublication,
                    CoreReleasesNodeDisposedAfterPublication, CoreBacksOffSpinGateTimeoutPerSpin,
                    CoreConcurrentRemovalsShareOneWaitBudget,
                    CoreAdvancesSpinGenerationBeforeWaitingForSpinGate,
                    CoreRollsBackNativeNodeWhenClockCreationThrows,
                    CoreParticipantRemovalsUseSpinGateBackoff,
                    WaitsForNotification, ConsumesNotificationDuringAttempt,
                    SchedulesNotificationAtBudgetLimit, LastOwnerReleaseCompletesPendingShutdown,
                    StandaloneContextReinitializes, NativeFailureBlocksFurtherShutdownAndInit]
                : args[0] switch
                {
                    "retry-recovery" => [RetryBudgetExhaustionAllowsExplicitRecovery],
                    "retry-terminal" => [LastNativeResultWins],
                    "init-rollback" => [InitRollbackPreservesPendingShutdown],
                    "init-throws" => [CleanInitRollbackAllowsInit, RetryableInitRollbackKeepsContextOwned,
                        InitRollbackRetryBudgetAllowsExplicitRecovery],
                    "init-throws-terminal" => [TerminalInitRollbackFailsShutdown],
                    "node-terminal" => [TerminalNodeLeavesExecutorAndIsReportedOnShutdown],
                    "node-next-generation" => [SuccessfulInitClearsPriorNodeReleaseErrors],
                    "node-late-error" => [LateNodeReleaseErrorsStayWithTheirGeneration],
                    "node-clock-terminal" => [CoreClockFailureTerminalRollbackIsRecordedOnShutdown],
                    "lazy-path-recovery" => [LazyPathLookupRecoversAfterTransientError],
                    "batch1-hardening" => [
                        ValidateProcessArchitectureRejectsNonX64Targets,
                        SetProcessEnvironmentVariableMirrorsNativeEnvironment,
                        PostInstallCopiesShareFallbackOnlyWhenStreamingAssetsShareMissing],
                    "batch3-actions" => [
                        CoreActionRemovalsShareSpinGateBackoffAndSucceedAfterRelease,
                        CoreActionsRejectPlainNodeWithoutIActionNode,
                        CoreActionRemovalsReturnFalseAfterDispose,
                        CoreActionRemovalsReturnFalseDuringConcurrentDispose],
                    _ => throw new ArgumentException("Unknown scenario: " + args[0])
                };
#endif
            foreach (Action test in tests)
            {
                try
                {
                    test();
                    Console.WriteLine("PASS " + test.Method.Name);
                }
                catch (Exception failure)
                {
                    Console.Error.WriteLine("FAIL " + test.Method.Name + ": " + failure.Message);
                    failures++;
                    ShutdownTestHooks.StopAll = () => true;
                    Ros2cs.OnShutdown = () => { };
                    ROS2ForUnity.RetryPendingShutdown();
                }
            }
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }

        Environment.ExitCode = failures == 0 ? 0 : 1;
    }

    // Initializes and shuts down one Context and returns its generation, for checks that a later Init leaves it alone.
    private static ROS2ForUnity.ContextGeneration ShutDownGeneration()
    {
        ROS2ForUnity.ContextGeneration generation;
        using (var owner = new ROS2ForUnity())
            generation = owner.Generation;
        Check(generation.NativeShutdownResult == NativeReleaseResult.Succeeded, "Setup Context did not shut down");
        return generation;
    }

    private static Exception FailContextInit()
    {
        try
        {
            using var unexpected = new ROS2ForUnity();
        }
        catch (Exception error)
        {
            return error;
        }

        throw new InvalidOperationException("Context initialization did not fail");
    }

    private static void WaitFor(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Check(DateTime.UtcNow < deadline, message);
            Thread.Sleep(10);
        }
    }


    /// <summary>
    /// ros2cs reports an already released node as AlreadyReleased from TryRemoveNode.
    /// </summary>
    private static NativeReleaseResult ReleaseLikeRos2cs(INode native) =>
        native.IsDisposed ? NativeReleaseResult.AlreadyReleased : NativeReleaseResult.Succeeded;

    private static int NativeNodeCount(object owner) =>
        ((System.Collections.Generic.List<INode>)owner.GetType()
            .GetField("ros2csNodes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .GetValue(owner)).Count;


    private static void CheckNodeShutdownErrors(int expectedCount)
    {
        Check(ROS2UnityCore.LastContextShutdownResult == NativeReleaseResult.TerminalFailure,
            "The final outcome did not preserve the Node failure");
        var error = ROS2UnityCore.LastContextShutdownError as AggregateException;
        Check(error != null && error.InnerExceptions.Count == expectedCount,
            "The final error did not aggregate every Node release failure");
        foreach (Exception nodeError in error.InnerExceptions)
            Check(ReferenceEquals(nodeError, Ros2cs.NodeError), "The final error lost the original Node exception");
    }

    private static void RejectContextInit(string expectedMessage)
    {
        try
        {
            using var unexpected = new ROS2ForUnity();
        }
        catch (InvalidOperationException error) when (error.Message.Contains(expectedMessage))
        {
            return;
        }

        throw new InvalidOperationException("Context initialization did not report: " + expectedMessage);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
