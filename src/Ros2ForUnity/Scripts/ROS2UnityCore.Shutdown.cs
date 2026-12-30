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

    public partial class ROS2UnityCore
    {
        private bool RequestStopForRosShutdown()
        {
            lock (mutex)
            {
                if (disposed)
                {
                    return true;
                }

                disposeRequested = true;
            }

            if (IsLifecycleOwnerThread())
            {
                return RetryPendingShutdown();
            }

            SynchronizationContext context = lifecycleSynchronizationContext;
            if (context == null)
            {
                Volatile.Write(ref shutdownRetryPending, 1);
                return false;
            }

            Volatile.Write(ref shutdownRetryPending, 1);
            if (Interlocked.Exchange(ref shutdownDispatchScheduled, 1) != 0)
            {
                return false;
            }

            try
            {
                context.Post(_ =>
                {
                    Volatile.Write(ref shutdownDispatchScheduled, 0);
                    if (IsLifecycleOwnerThread())
                    {
                        RetryPendingShutdown();
                        ROS2ForUnity.RetryPendingShutdown();
                    }
                    else
                    {
                        Volatile.Write(ref shutdownRetryPending, 1);
                    }
                }, null);
            }
            catch
            {
                Volatile.Write(ref shutdownDispatchScheduled, 0);
                Volatile.Write(ref shutdownRetryPending, 1);
                return false;
            }

            return false;
        }

        internal bool RetryPendingShutdown()
        {
            if (!IsLifecycleOwnerThread())
            {
                Volatile.Write(ref shutdownRetryPending, 1);
                return false;
            }

            bool completed = StopForRosShutdown();
            Volatile.Write(ref shutdownRetryPending, completed ? 0 : 1);
            return completed;
        }

        private bool HasPendingShutdownRetry =>
            Volatile.Read(ref shutdownRetryPending) != 0;

        private void ScheduleShutdownRetry()
        {
            Volatile.Write(ref shutdownRetryPending, 1);
            SynchronizationContext context = lifecycleSynchronizationContext;
            if (context == null || Interlocked.Exchange(ref shutdownDispatchScheduled, 1) != 0)
                return;

            try
            {
                context.Post(
                    _ =>
                    {
                        Volatile.Write(ref shutdownDispatchScheduled, 0);
                        if (disposeRequested && IsLifecycleOwnerThread())
                        {
                            RetryPendingShutdown();
                            ROS2ForUnity.RetryPendingShutdown();
                        }
                        else if (disposeRequested)
                        {
                            Volatile.Write(ref shutdownRetryPending, 1);
                        }
                    },
                    null);
            }
            catch
            {
                Volatile.Write(ref shutdownDispatchScheduled, 0);
                Volatile.Write(ref shutdownRetryPending, 1);
            }
        }

        private bool StopForRosShutdown()
        {
            if (!IsLifecycleOwnerThread())
            {
                return false;
            }

            lock (mutex)
            {
                if (disposed)
                {
                    Volatile.Write(ref shutdownRetryPending, 0);
                    return true;
                }
                disposeRequested = true;
            }

            bool executorStopped = StopExecutor();
            if (!executorStopped || !DisposeNodes())
            {
                ScheduleShutdownRetry();
                return false;
            }

            ROS2ForUnity instance = null;
            if (!TryDetachRuntimeState(executorStopped, out instance))
            {
                ScheduleShutdownRetry();
                return false;
            }

            if (instance != null)
            {
                instance.DestroyROS2ForUnity();
            }

            Volatile.Write(ref shutdownRetryPending, 0);
            return true;
        }

        /// <summary>Gets the shutdown outcome, including pending retries and Node release failures. Successful Init resets it to AlreadyReleased; a failed Init reports the release of its own rollback.</summary>
        public static NativeReleaseResult LastContextShutdownResult => ROS2ForUnity.LastContextShutdownResult;

        /// <summary>Gets the pending native shutdown error or the completed shutdown error. Successful Init clears it.</summary>
        public static Exception LastContextShutdownError => ROS2ForUnity.LastContextShutdownError;

        /// <summary>Schedules another bounded retry of pending native Context shutdown.</summary>
        /// <returns>True when a retry was scheduled.</returns>
        public static bool RetryPendingContextShutdown()
        {
            return ROS2ForUnity.RetryPendingNativeShutdown();
        }

        public void DestroyNow()
        {
            Dispose();
        }

        public void Dispose()
        {
            EnsureNotExecutorThread();
            disposeRequested = true;
            bool executorStopped = StopExecutor();
            if (!executorStopped)
            {
                Debug.LogError(
                    "ROS2UnityCore executor thread timed out during dispose; " +
                    "native ownership remains active until the executor stops.");
                QuarantineNodesAfterExecutorTimeout();
                ScheduleShutdownRetry();
                return;
            }

            if (!DisposeNodes())
            {
                Debug.LogError(
                    "ROS2UnityCore could not dispose every node; native ownership remains active for retry.");
                ScheduleShutdownRetry();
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

        private bool StopExecutor()
        {
            ROS2ExecutorLifecycle lifecycle = executor;
            if (lifecycle == null)
            {
                return true;
            }

            if (lifecycle.IsExecutorThread)
            {
                Debug.LogError(
                    "ROS2UnityCore cannot stop or dispose from its executor thread.");
                return false;
            }

            if (!lifecycle.Stop())
            {
                Debug.LogWarning("ROS2UnityCore executor thread did not stop within 2 seconds");
                return false;
            }

            return true;
        }

        private bool TryDetachRuntimeState(bool executorStopped, out ROS2ForUnity instance)
        {
            instance = null;
            var lockTaken = false;
            if (!executorStopped && !Monitor.TryEnter(mutex, TimeSpan.FromMilliseconds(250)))
            {
                Debug.LogError("ROS2UnityCore could not acquire state lock after executor timeout; ROS2 lifecycle owner remains active.");
                return false;
            }

            try
            {
                if (executorStopped)
                {
                    Monitor.Enter(mutex, ref lockTaken);
                }
                else
                {
                    lockTaken = true;
                }

                if (disposed)
                {
                    return false;
                }

                disposed = true;
                cachedOk = false;
                instance = ros2forUnity;
                ros2forUnity = null;
                executableActions = null;
                executableActionSet = null;
                nodes = null;
                ros2csNodes = null;
                cachedSnapshot = null;
                ROS2ExecutorLifecycle lifecycle = executor;
                executor = null;
                collectionVersion++;
                snapshotVersion = collectionVersion;
                lock (instancesMutex)
                {
                    instances.Remove(this);
                }
                lifecycle.DisposeLifecycle();
                return true;
            }
            finally
            {
                if (lockTaken)
                    Monitor.Exit(mutex);
            }
        }

        private bool DisposeNodes()
        {
            List<ROS2Node> nodesToDispose = null;
            lock (mutex)
            {
                if (nodes != null)
                {
                    nodesToDispose = new List<ROS2Node>(nodes);
                }
            }

            if (nodesToDispose == null)
            {
                return true;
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
                    if (nodes != null && nodes.Remove(node))
                    {
                        ros2csNodes.Remove(nativeNode);
                        collectionVersion++;
                    }
                }
            }

            return allDisposed;
        }

        private bool IsLifecycleOwnerThread()
        {
            return Environment.CurrentManagedThreadId == lifecycleOwnerThreadId
                && (executor == null || executor.IsLifecycleOwnerThread);
        }

        private void EnsureNotExecutorThread()
        {
            if (Environment.CurrentManagedThreadId != lifecycleOwnerThreadId
                || (executor != null && executor.IsExecutorThread))
            {
                throw new InvalidOperationException(
                    "ROS2UnityCore lifecycle operations must be requested from the lifecycle owner thread.");
            }
        }

        private void QuarantineNodesAfterExecutorTimeout()
        {
            if (!Monitor.TryEnter(mutex, TimeSpan.FromMilliseconds(250)))
            {
                Debug.LogError("ROS2UnityCore could not acquire node lock after executor timeout; nodes remain quarantined by the stuck executor.");
                return;
            }

            try
            {
                if (nodes != null)
                {
                    cachedOk = false;
                }
            }
            finally
            {
                Monitor.Exit(mutex);
            }
        }

        private void ThrowIfDisposed()
        {
            if (disposeRequested || disposed)
            {
                throw new ObjectDisposedException(nameof(ROS2UnityCore));
            }
        }

    }

}  // namespace ROS2
