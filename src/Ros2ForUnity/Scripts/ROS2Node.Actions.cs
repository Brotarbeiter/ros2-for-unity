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

using System;
using System.Threading.Tasks;

namespace ROS2
{
public partial class ROS2Node
{
    private static IActionNode RequireActionNode(INode liveNode)
    {
        if (liveNode is IActionNode actionNode)
        {
            return actionNode;
        }

        throw new NotSupportedException("Underlying ros2cs node does not support ROS 2 actions.");
    }

    /// <inheritdoc cref="IActionNode.CreateActionClient{TAction, TGoal, TResult, TFeedback}"/>
    public ActionClient<TAction, TGoal, TResult, TFeedback> CreateActionClient<TAction, TGoal, TResult, TFeedback>(
        string actionName,
        QualityOfServiceProfile goalServiceQos = null,
        QualityOfServiceProfile resultServiceQos = null,
        QualityOfServiceProfile cancelServiceQos = null,
        QualityOfServiceProfile feedbackTopicQos = null,
        QualityOfServiceProfile statusTopicQos = null)
        where TAction : IActionDefinition<TGoal, TResult, TFeedback>, new()
        where TGoal : Message, new()
        where TResult : Message, new()
        where TFeedback : Message, new()
    {
        return WithLiveNode(
            "create action client",
            liveNode => RequireActionNode(liveNode).CreateActionClient<TAction, TGoal, TResult, TFeedback>(
                actionName,
                goalServiceQos,
                resultServiceQos,
                cancelServiceQos,
                feedbackTopicQos,
                statusTopicQos));
    }

    /// <inheritdoc cref="IActionNode.RemoveActionClient"/>
    public bool RemoveActionClient(IActionClientBase actionClient)
    {
        if (disposed)
            return false;

        return WithSpinGate(() =>
        {
            lock (mutex)
            {
                if (disposed || disposing || node == null)
                    return false;

                ThrowIfUninitializedLocked("remove action client");
                return RequireActionNode(node).RemoveActionClient(actionClient);
            }
        });
    }

    /// <inheritdoc cref="IActionNode.CreateActionServer{TAction, TGoal, TResult, TFeedback}(string, Func{ActionUuid, TGoal, ActionGoalResponse}, Action{ServerGoalHandle{TAction, TGoal, TResult, TFeedback}}, Func{ServerGoalHandle{TAction, TGoal, TResult, TFeedback}, ActionCancelResponse}, TimeSpan?, QualityOfServiceProfile, QualityOfServiceProfile, QualityOfServiceProfile, QualityOfServiceProfile, QualityOfServiceProfile)"/>
    public ActionServer<TAction, TGoal, TResult, TFeedback> CreateActionServer<TAction, TGoal, TResult, TFeedback>(
        string actionName,
        Func<ActionUuid, TGoal, ActionGoalResponse> goalCallback,
        Action<ServerGoalHandle<TAction, TGoal, TResult, TFeedback>> executeCallback,
        Func<ServerGoalHandle<TAction, TGoal, TResult, TFeedback>, ActionCancelResponse> cancelCallback = null,
        TimeSpan? resultTimeout = null,
        QualityOfServiceProfile goalServiceQos = null,
        QualityOfServiceProfile resultServiceQos = null,
        QualityOfServiceProfile cancelServiceQos = null,
        QualityOfServiceProfile feedbackTopicQos = null,
        QualityOfServiceProfile statusTopicQos = null)
        where TAction : IActionDefinition<TGoal, TResult, TFeedback>, new()
        where TGoal : Message, new()
        where TResult : Message, new()
        where TFeedback : Message, new()
    {
        return WithLiveNode(
            "create action server",
            liveNode => RequireActionNode(liveNode).CreateActionServer<TAction, TGoal, TResult, TFeedback>(
                actionName,
                goalCallback,
                executeCallback,
                cancelCallback,
                resultTimeout,
                goalServiceQos,
                resultServiceQos,
                cancelServiceQos,
                feedbackTopicQos,
                statusTopicQos));
    }

    /// <inheritdoc cref="IActionNode.CreateActionServer{TAction, TGoal, TResult, TFeedback}(string, Func{ActionUuid, TGoal, ActionGoalResponse}, Func{ServerGoalHandle{TAction, TGoal, TResult, TFeedback}, Task}, Func{ServerGoalHandle{TAction, TGoal, TResult, TFeedback}, ActionCancelResponse}, TimeSpan?, QualityOfServiceProfile, QualityOfServiceProfile, QualityOfServiceProfile, QualityOfServiceProfile, QualityOfServiceProfile)"/>
    public ActionServer<TAction, TGoal, TResult, TFeedback> CreateActionServer<TAction, TGoal, TResult, TFeedback>(
        string actionName,
        Func<ActionUuid, TGoal, ActionGoalResponse> goalCallback,
        Func<ServerGoalHandle<TAction, TGoal, TResult, TFeedback>, Task> executeCallback,
        Func<ServerGoalHandle<TAction, TGoal, TResult, TFeedback>, ActionCancelResponse> cancelCallback = null,
        TimeSpan? resultTimeout = null,
        QualityOfServiceProfile goalServiceQos = null,
        QualityOfServiceProfile resultServiceQos = null,
        QualityOfServiceProfile cancelServiceQos = null,
        QualityOfServiceProfile feedbackTopicQos = null,
        QualityOfServiceProfile statusTopicQos = null)
        where TAction : IActionDefinition<TGoal, TResult, TFeedback>, new()
        where TGoal : Message, new()
        where TResult : Message, new()
        where TFeedback : Message, new()
    {
        return WithLiveNode(
            "create action server",
            liveNode => RequireActionNode(liveNode).CreateActionServer<TAction, TGoal, TResult, TFeedback>(
                actionName,
                goalCallback,
                executeCallback,
                cancelCallback,
                resultTimeout,
                goalServiceQos,
                resultServiceQos,
                cancelServiceQos,
                feedbackTopicQos,
                statusTopicQos));
    }

    /// <inheritdoc cref="IActionNode.RemoveActionServer"/>
    public bool RemoveActionServer(IActionServerBase actionServer)
    {
        if (disposed)
            return false;

        return WithSpinGate(() =>
        {
            lock (mutex)
            {
                if (disposed || disposing || node == null)
                    return false;

                ThrowIfUninitializedLocked("remove action server");
                return RequireActionNode(node).RemoveActionServer(actionServer);
            }
        });
    }
}
}  // namespace ROS2
