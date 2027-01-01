#if TEST_UNITY_COMPONENT
using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using example_interfaces.action;
using ROS2;

namespace example_interfaces.action
{
    public class Fibonacci : IActionDefinition<Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback> { }

    public class Fibonacci_Goal : Message, IDisposable
    {
        public int Order { get; set; }
        public void Dispose() { }
    }

    public class Fibonacci_Result : Message, IDisposable
    {
        public int[] Sequence { get; set; }
        public void Dispose() { }
    }

    public class Fibonacci_Feedback : Message, IDisposable
    {
        public int[] Sequence { get; set; }
        public void Dispose() { }
    }
}

internal static partial class Program
{
    private sealed class RecordingGoalHandle
        : ServerGoalHandle<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>
    {
        internal int FeedbackCount { get; private set; }
        internal int[] SucceededSequence { get; private set; }
        internal int[] CanceledSequence { get; private set; }
        internal Action<int> OnFeedbackPublished { get; set; }

        public override void PublishFeedback(Fibonacci_Feedback feedback)
        {
            FeedbackCount++;
            OnFeedbackPublished?.Invoke(FeedbackCount);
        }

        public override void Succeed(Fibonacci_Result result) =>
            SucceededSequence = result.Sequence?.ToArray();

        public override void Canceled(Fibonacci_Result result) =>
            CanceledSequence = result.Sequence?.ToArray();
    }

    private static Task InvokeExampleExecuteAsync(
        ROS2ActionServerExample example,
        ServerGoalHandle<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback> goalHandle)
    {
        MethodInfo method = typeof(ROS2ActionServerExample).GetMethod(
            "ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Check(method != null, "ROS2ActionServerExample.ExecuteAsync method not found");
        return (Task)method.Invoke(example, [goalHandle]);
    }

    private static void ActionServerExampleCancelsAfterFinalFeedbackDelay()
    {
        var example = new ROS2ActionServerExample { feedbackDelayMs = 20 };
        var handle = new RecordingGoalHandle { Goal = new Fibonacci_Goal { Order = 3 } };
        handle.OnFeedbackPublished = count =>
        {
            // Simulate a cancel arriving after the last feedback while Task.Delay is still pending.
            if (count == 2)
                handle.IsCancelRequested = true;
        };

        InvokeExampleExecuteAsync(example, handle).GetAwaiter().GetResult();

        Check(handle.FeedbackCount == 2, $"Expected 2 feedbacks, got {handle.FeedbackCount}");
        Check(handle.SucceededSequence == null, "Goal succeeded despite cancel after final feedback");
        Check(handle.CanceledSequence != null && handle.CanceledSequence.SequenceEqual([0, 1, 1, 2]),
            "Expected canceled sequence [0, 1, 1, 2]");
    }

    private static void ActionServerExampleStopsAfterDeactivationDuringDelay()
    {
        var example = new ROS2ActionServerExample { feedbackDelayMs = 20 };
        var handle = new RecordingGoalHandle { Goal = new Fibonacci_Goal { Order = 10 } };
        handle.OnFeedbackPublished = count =>
        {
            if (count == 1)
                handle.IsActive = false;
        };

        InvokeExampleExecuteAsync(example, handle).GetAwaiter().GetResult();

        Check(handle.FeedbackCount == 1, $"Expected execution to stop after deactivation, got {handle.FeedbackCount} feedbacks");
        Check(handle.SucceededSequence == null, "Inactive goal unexpectedly called Succeed");
        Check(handle.CanceledSequence == null, "Inactive goal unexpectedly called Canceled");
    }

    private static void ActionServerExampleStopsBeforeFeedbackWhenInactive()
    {
        var example = new ROS2ActionServerExample { feedbackDelayMs = 0 };
        var handle = new RecordingGoalHandle { Goal = new Fibonacci_Goal { Order = 5 }, IsActive = false };

        InvokeExampleExecuteAsync(example, handle).GetAwaiter().GetResult();

        Check(handle.FeedbackCount == 0, $"Expected 0 feedbacks for inactive goal, got {handle.FeedbackCount}");
        Check(handle.SucceededSequence == null, "Inactive goal unexpectedly called Succeed");
        Check(handle.CanceledSequence == null, "Inactive goal unexpectedly called Canceled");
    }

    private static void ActionServerExampleRespectsZeroLoopCancellation()
    {
        var example = new ROS2ActionServerExample { feedbackDelayMs = 0 };
        var handle = new RecordingGoalHandle { Goal = new Fibonacci_Goal { Order = 1 }, IsCancelRequested = true };

        InvokeExampleExecuteAsync(example, handle).GetAwaiter().GetResult();

        Check(handle.FeedbackCount == 0, $"Expected 0 feedbacks for order=1, got {handle.FeedbackCount}");
        Check(handle.SucceededSequence == null, "Order=1 canceled goal unexpectedly called Succeed");
        Check(handle.CanceledSequence != null && handle.CanceledSequence.SequenceEqual([0, 1]),
            "Expected canceled sequence [0, 1]");
    }
}
#endif
