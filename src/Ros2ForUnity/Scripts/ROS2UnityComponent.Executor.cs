// Copyright 2019-2022 Robotec.ai.
// Modifications Copyright (c) 2026 Jianbin Liu.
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

using UnityEngine;
using System;
using System.Collections.Generic;
using System.Threading;

namespace ROS2
{

public partial class ROS2UnityComponent
{
    /// <summary>
    /// Works as a simple executor registration analogue. These functions will be called with each Tick()
    /// Actions need to take care of correct call resolution by checking in their body (TODO)
    /// Make sure actions are lightweight (TODO - separate out threads for spinning and executables?)
    /// Executor ticks run from a versioned snapshot outside the registration lock; after
    /// UnregisterExecutable returns, an action that was already captured may run once more.
    /// </summary>
    public void RegisterExecutable(Action executable)
    {
        LazyConstruct();

        lock (mutex)
        {
            ThrowIfDisposed();
            if (executableActionSet.Add(executable))
            {
                executableActions.Add(executable);
                collectionVersion++;
            }
        }
    }

    public void UnregisterExecutable(Action executable)
    {
        lock (mutex)
        {
            if (executableActions != null)
            {
                if (executableActionSet != null)
                {
                    executableActionSet.Remove(executable);
                }
                if (executableActions.Remove(executable))
                {
                    collectionVersion++;
                }
            }
        }
    }

    private ROS2ExecutorSnapshot CaptureSnapshot()
    {
        lock (mutex)
        {
            PruneDisposedNodesLocked();
            bool canRun = !disposed
                && ros2forUnity != null
                && nodes != null
                && executableActions != null
                && ros2csNodes != null
                && ros2forUnity.Ok();

            cachedOk = canRun;
            if (!canRun)
            {
                nodeSnapshotInFlight = false;
                executingSnapshot = null;
                return null;
            }

            if (cachedSnapshot == null || snapshotVersion != collectionVersion)
            {
                cachedSnapshot = new ROS2ExecutorSnapshot(
                    executableActions.ToArray(),
                    new List<INode>(ros2csNodes));
                snapshotVersion = collectionVersion;
            }

            executingSnapshot = cachedSnapshot;
            nodeSnapshotInFlight = cachedSnapshot.Nodes.Count > 0;
            return cachedSnapshot;
        }
    }

    private void SnapshotFinished()
    {
        lock (mutex)
        {
            nodeSnapshotInFlight = false;
            executingSnapshot = null;
            Monitor.PulseAll(mutex);
        }

        // The executor keeps running while this component is disabled and gets no Update(), so it also drives the
        // pending removals here, after SpinOnce has released the spin gate.
        RetryPendingParticipantRemovals();
    }

    private void OnExecutorStopped()
    {
        if (runtimeShutdownRequested)
        {
            ScheduleShutdownRetry();
        }
        ROS2ForUnity.RetryPendingShutdown();
    }

    private static void ReportExecutorException(Exception exception)
    {
        Debug.LogException(exception);
    }

    private void RetryPendingNodeDisposals()
    {
        List<ROS2Node> pending;
        lock (mutex)
        {
            if (pendingNodeDisposals.Count == 0)
                return;
            pending = new List<ROS2Node>(pendingNodeDisposals);
            pendingNodeDisposals.Clear();
        }

        foreach (ROS2Node node in pending)
        {
            NativeReleaseResult result;
            try
            {
                result = node.TryRelease();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                result = NativeReleaseResult.RetryableFailure;
            }

            if (result == NativeReleaseResult.RetryableFailure)
            {
                lock (mutex)
                {
                    if (!pendingNodeDisposals.Contains(node))
                        pendingNodeDisposals.Add(node);
                }
            }
        }
    }

    /// <summary>
    /// Keeps retrying a participant removal from Update() and from the executor thread until it returns true, for
    /// owners such as a disabled or destroyed Sensor that no longer get Update() themselves. Disposing the nodes also
    /// ends the removal.
    /// </summary>
    internal void DeferParticipantRemoval(Func<bool> removal)
    {
        if (removal == null)
        {
            return;
        }

        lock (mutex)
        {
            if (disposed)
            {
                return;
            }
            pendingParticipantRemovals.Add(removal);
        }
    }

    private void RetryPendingParticipantRemovals()
    {
        List<Func<bool>> pending;
        lock (mutex)
        {
            if (pendingParticipantRemovals.Count == 0)
                return;
            pending = new List<Func<bool>>(pendingParticipantRemovals);
            pendingParticipantRemovals.Clear();
        }

        foreach (Func<bool> removal in pending)
        {
            bool removed;
            try
            {
                removed = removal();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                removed = false;
            }

            if (!removed)
            {
                lock (mutex)
                {
                    if (!disposed)
                    {
                        pendingParticipantRemovals.Add(removal);
                    }
                }
            }
        }
    }

    void Update()
    {
        if (IsLifecycleOwnerThread())
        {
            RetryPendingNodeDisposals();
            RetryPendingParticipantRemovals();
        }

        ROS2UnityCore.RetryPendingShutdownsOnCurrentThread();
        if (runtimeShutdownRequested && IsLifecycleOwnerThread())
        {
            StopForRosShutdown();
            ROS2ForUnity.RetryPendingShutdown();
            return;
        }

        if (executor == null || executor.IsRunning)
        {
            return;
        }

        StartExecutor();
    }

    private void StartExecutor()
    {
        lock (mutex)
        {
            if (initialized || executor == null || executor.IsRunning || shutdownRequested || disposed || runtimeShutdownRequested || ros2forUnity == null || nodes == null)
            {
                return;
            }

            initialized = true;
        }

        try
        {
            executor.Start();
        }
        catch
        {
            lock (mutex)
            {
                initialized = false;
                cachedOk = false;
            }
            throw;
        }
    }


    private void PruneDisposedNodesLocked()
    {
        if (nodes == null || ros2csNodes == null)
        {
            return;
        }

        for (int index = nodes.Count - 1; index >= 0; index--)
        {
            ROS2Node candidate = nodes[index];
            if (!candidate.IsDisposed)
            {
                continue;
            }

            nodes.RemoveAt(index);
            if (index < ros2csNodes.Count && ReferenceEquals(ros2csNodes[index], candidate.NativeNode))
            {
                ros2csNodes.RemoveAt(index);
            }
            else
            {
                ros2csNodes.Remove(candidate.NativeNode);
            }
            collectionVersion++;
        }
    }

}

}  // namespace ROS2
