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
    private bool StopForRosShutdown()
    {
        if (!IsLifecycleOwnerThread())
        {
            MarkRuntimeShutdownPendingExecutor();
            return false;
        }

        lock (mutex)
        {
            if (disposed)
                return true;
        }

        bool executorStopped = StopExecutor();
        if (!executorStopped)
        {
            MarkRuntimeShutdownPendingExecutor();
            Debug.LogError(
                "ROS2UnityComponent executor is still active during ROS shutdown; " +
                "native ownership remains active.");
            return false;
        }

        if (!DisposeNodes())
        {
            MarkRuntimeShutdownPendingExecutor();
            Debug.LogError(
                "ROS2UnityComponent could not dispose every node during ROS shutdown; " +
                "native ownership remains active for retry.");
            return false;
        }

        ROS2ForUnity instance;
        if (!TryDetachRuntimeState(true, out instance))
            return false;

        if (instance != null)
            instance.DestroyROS2ForUnity();
        return true;
    }

    private void MarkRuntimeShutdown()
    {
        lock (mutex)
        {
            ros2forUnity = null;
            cachedOk = false;
            runtimeShutdownRequested = true;
        }
    }

    private void MarkRuntimeShutdownPendingExecutor()
    {
        shutdownRequested = true;
        runtimeShutdownRequested = true;
        cachedOk = false;
        ScheduleShutdownRetry();
    }

    private void ScheduleShutdownRetry()
    {
        SynchronizationContext context = Volatile.Read(ref lifecycleSynchronizationContext);
        if (context == null || Interlocked.Exchange(ref shutdownDispatchScheduled, 1) != 0)
        {
            return;
        }

        try
        {
            context.Post(_ =>
            {
                Volatile.Write(ref shutdownDispatchScheduled, 0);
                if (IsLifecycleOwnerThread())
                {
                    if (runtimeShutdownRequested)
                        StopForRosShutdown();
                    ROS2ForUnity.RetryPendingShutdown();
                }
            }, null);
        }
        catch
        {
            Volatile.Write(ref shutdownDispatchScheduled, 0);
        }
    }

    private bool StopExecutor()
    {
        if (executor == null)
        {
            lock (mutex)
            {
                initialized = false;
                cachedOk = false;
            }
            return true;
        }

        if (executor.IsExecutorThread)
        {
            Debug.LogError(
                "ROS2UnityComponent cannot stop or dispose from its executor thread.");
            return false;
        }

        if (!executor.Stop())
        {
            Debug.LogWarning("ROS2UnityComponent executor thread did not stop within 2 seconds");
            return false;
        }

        lock (mutex)
        {
            initialized = false;
            cachedOk = false;
        }
        return true;
    }

    private bool DisposeNodes()
    {
        var nodesToDispose = new List<ROS2Node>();
        lock (mutex)
        {
            if (nodes != null)
                nodesToDispose.AddRange(nodes);
            foreach (ROS2Node pending in pendingNodeDisposals)
            {
                if (!nodesToDispose.Contains(pending))
                    nodesToDispose.Add(pending);
            }
        }

        bool allDisposed = true;
        foreach (ROS2Node node in nodesToDispose)
        {
            var nativeNode = node.NativeNode;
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
                allDisposed = false;
                continue;
            }

            lock (mutex)
            {
                if (nodes != null)
                    nodes.Remove(node);
                if (ros2csNodes != null)
                    ros2csNodes.Remove(nativeNode);
                pendingNodeDisposals.Remove(node);
                collectionVersion++;
            }
        }

        lock (mutex)
            return allDisposed && pendingNodeDisposals.Count == 0;
    }

    private void Shutdown()
    {
        EnsureNotExecutorThread();
        if (Interlocked.CompareExchange(ref shutdownInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            lock (mutex)
            {
                if (disposed)
                {
                    return;
                }

                shutdownRequested = true;
                cachedOk = false;
            }

            bool executorStopped = StopExecutor();
            if (!executorStopped)
            {
                MarkRuntimeShutdownPendingExecutor();
                Debug.LogError(
                    "ROS2UnityComponent executor thread timed out during shutdown; " +
                    "native ownership remains active until the executor stops.");
                QuarantineNodesAfterExecutorTimeout();
                return;
            }

            if (!DisposeNodes())
            {
                MarkRuntimeShutdownPendingExecutor();
                Debug.LogError(
                    "ROS2UnityComponent could not dispose every node; native ownership remains active for retry.");
                return;
            }

            ROS2ForUnity instance = null;
            if (!TryDetachRuntimeState(executorStopped, out instance))
            {
                return;
            }

            if (instance != null)
            {
                instance.DestroyROS2ForUnity();
            }
        }
        finally
        {
            Volatile.Write(ref shutdownInProgress, 0);
        }
    }

    private bool TryDetachRuntimeState(bool executorStopped, out ROS2ForUnity instance)
    {
        instance = null;
        if (!executorStopped)
        {
            Debug.LogError("ROS2UnityComponent executor is still active; native ownership remains active.");
            return false;
        }

        lock (mutex)
        {
            if (disposed)
            {
                return false;
            }

            disposed = true;
            shutdownRequested = true;
            initialized = false;
            cachedOk = false;
            instance = ros2forUnity;
            ros2forUnity = null;
            executableActions = null;
            executableActionSet = null;
            nodes = null;
            ros2csNodes = null;
            cachedSnapshot = null;
            executingSnapshot = null;
            pendingParticipantRemovals.Clear();
            ROS2ExecutorLifecycle lifecycle = executor;
            executor = null;
            nodeSnapshotInFlight = false;
            collectionVersion++;
            snapshotVersion = -1;
            if (lifecycle != null)
            {
                lifecycle.DisposeLifecycle();
            }

        }

        lock (instancesMutex)
        {
            instances.Remove(this);
        }

        return true;
    }

    private void ThrowIfDisposed()
    {
        if (shutdownRequested || disposed)
        {
            throw new ObjectDisposedException(nameof(ROS2UnityComponent));
        }
    }

    private bool IsLifecycleOwnerThread()
    {
        int ownerThread = Volatile.Read(ref lifecycleOwnerThreadId);
        return ownerThread != 0
            && Environment.CurrentManagedThreadId == ownerThread
            && (executor == null || executor.IsLifecycleOwnerThread);
    }

    private void EnsureNotExecutorThread()
    {
        int currentThreadId = Environment.CurrentManagedThreadId;
        int observedOwnerThreadId = Interlocked.CompareExchange(
            ref lifecycleOwnerThreadId,
            currentThreadId,
            0);
        int ownerThread = observedOwnerThreadId == 0
            ? currentThreadId
            : observedOwnerThreadId;
        if (ownerThread != currentThreadId
            || (executor != null && executor.IsExecutorThread))
        {
            throw new InvalidOperationException(
                "ROS2UnityComponent lifecycle operations must be requested from the lifecycle owner thread.");
        }
    }

    private void QuarantineNodesAfterExecutorTimeout()
    {
        if (!Monitor.TryEnter(mutex, TimeSpan.FromMilliseconds(250)))
        {
            Debug.LogError("ROS2UnityComponent could not acquire node lock after executor timeout; nodes remain quarantined by the stuck executor.");
            return;
        }

        try
        {
            cachedOk = false;
        }
        finally
        {
            Monitor.Exit(mutex);
        }
    }


    void OnApplicationQuit()
    {
        Shutdown();
    }

    void OnDestroy()
    {
        if (disposed)
        {
            return;
        }

        Shutdown();
    }
}

}  // namespace ROS2
