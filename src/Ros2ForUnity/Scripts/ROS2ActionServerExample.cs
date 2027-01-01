// Copyright (c) 2026 Jianbin Liu.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System.Collections.Generic;
using System.Threading.Tasks;
using example_interfaces.action;
using UnityEngine;

namespace ROS2
{

/// <summary>
/// Hosts an <c>example_interfaces/action/Fibonacci</c> action server named <c>fibonacci</c>.
/// Call it with <c>ros2 action send_goal --feedback /fibonacci example_interfaces/action/Fibonacci "{order: 5}"</c>.
/// Goals with negative order are rejected, and active goals respond to cancellation requests.
/// </summary>
public class ROS2ActionServerExample : MonoBehaviour
{
    public string actionName = "fibonacci";
    public int feedbackDelayMs = 50;

    private ROS2UnityComponent ros2Unity;
    private ROS2Node ros2Node;
    private ActionServer<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback> fibonacciServer;

    void Start()
    {
        ros2Unity = GetComponent<ROS2UnityComponent>();
        if (ros2Unity == null)
        {
            Debug.LogError("ROS2ActionServerExample requires ROS2UnityComponent on the same GameObject.");
        }
    }

    void Update()
    {
        if (ros2Unity == null || !ros2Unity.Ok())
        {
            return;
        }

        if (ros2Node == null)
        {
            ros2Node = ros2Unity.CreateNode("ROS2UnityActionServer");
        }

        if (ros2Node != null && fibonacciServer == null)
        {
            fibonacciServer = ros2Node.CreateActionServer<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback>(
                actionName,
                HandleGoal,
                ExecuteAsync,
                HandleCancel);
        }
    }

    private ActionGoalResponse HandleGoal(ActionUuid goalId, Fibonacci_Goal goal)
    {
        if (goal.Order < 0)
        {
            Debug.Log("Rejecting Fibonacci goal with negative order=" + goal.Order);
            return ActionGoalResponse.Reject;
        }
        return ActionGoalResponse.AcceptAndExecute;
    }

    private ActionCancelResponse HandleCancel(
        ServerGoalHandle<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback> goalHandle)
    {
        return ActionCancelResponse.Accept;
    }

    private async Task ExecuteAsync(
        ServerGoalHandle<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback> goalHandle)
    {
        var sequence = new List<int> { 0, 1 };
        int order = goalHandle.Goal.Order;
        int delayMs = Mathf.Max(0, feedbackDelayMs);

        for (int i = 1; i < order; i++)
        {
            if (!goalHandle.IsActive)
            {
                return;
            }
            if (goalHandle.IsCancelRequested)
            {
                FinishCanceled(goalHandle, sequence);
                return;
            }

            sequence.Add(sequence[i] + sequence[i - 1]);
            using (var feedback = new Fibonacci_Feedback { Sequence = sequence.ToArray() })
            {
                goalHandle.PublishFeedback(feedback);
            }

            if (delayMs > 0)
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                if (!goalHandle.IsActive)
                {
                    return;
                }
            }
        }

        if (!goalHandle.IsActive)
        {
            return;
        }
        if (goalHandle.IsCancelRequested)
        {
            FinishCanceled(goalHandle, sequence);
            return;
        }

        using (var result = new Fibonacci_Result { Sequence = sequence.ToArray() })
        {
            goalHandle.Succeed(result);
        }
    }

    private static void FinishCanceled(
        ServerGoalHandle<Fibonacci, Fibonacci_Goal, Fibonacci_Result, Fibonacci_Feedback> goalHandle,
        List<int> sequence)
    {
        using (var canceledResult = new Fibonacci_Result { Sequence = sequence.ToArray() })
        {
            goalHandle.Canceled(canceledResult);
        }
    }

    void OnDestroy()
    {
        if (ros2Unity != null && ros2Node != null)
        {
            // RemoveNode disposes action servers owned by the node.
            ros2Unity.RemoveNode(ros2Node);
        }
        fibonacciServer = null;
        ros2Node = null;
    }
}

}  // namespace ROS2
