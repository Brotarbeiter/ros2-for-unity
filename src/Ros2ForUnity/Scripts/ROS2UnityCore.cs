// Copyright 2019-2022 Robotec.ai.
// Modifications Copyright (c) 2026 Jianbin Liu.
// R2FU lifecycle hardening keeps executor shutdown bounded and preserves nodes when the executor cannot stop cleanly.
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
using ROS2;

namespace ROS2
{

    /// <summary>
    /// The principal class for handling ros2 nodes and executables.
    /// Use this to create ros2 node, check ros2 status.
    /// Spins and executes actions (e. g. clock, sensor publish triggers) in a dedicated thread
    /// TODO: this is meant to be used as a one-of (a singleton). Enforce. However, things should work
    /// anyway with more than one since the underlying library can handle multiple init and shutdown calls,
    /// and does node name uniqueness check independently.
    /// </summary>
    public partial class ROS2UnityCore : IDisposable
    {
        private static readonly object instancesMutex = new object();
        private static readonly HashSet<ROS2UnityCore> instances = new HashSet<ROS2UnityCore>();
        private ROS2ForUnity ros2forUnity;
        private List<ROS2Node> nodes;
        private List<INode> ros2csNodes; // For performance in spinning
        private List<Action> executableActions;
        private HashSet<Action> executableActionSet;
        private int collectionVersion = 0;
        private int snapshotVersion = -1;
        private ROS2ExecutorSnapshot cachedSnapshot;
        private volatile bool disposeRequested = false;
        private bool cachedOk = false;
        private bool disposed = false;
        private ROS2ExecutorLifecycle executor;
        private object mutex = new object();
        private readonly int lifecycleOwnerThreadId;
        private readonly SynchronizationContext lifecycleSynchronizationContext;
        private int shutdownDispatchScheduled;
        private int shutdownRetryPending;

        public bool Ok()
        {
            lock (mutex)
            {
                if (disposeRequested || disposed || nodes == null || ros2forUnity == null)
                {
                    cachedOk = false;
                    return false;
                }

                if (cachedOk)
                    return true;

                cachedOk = ros2forUnity.Ok();
                return cachedOk;
            }
        }

        public ROS2UnityCore()
        {
            lifecycleOwnerThreadId = Environment.CurrentManagedThreadId;
            lifecycleSynchronizationContext = SynchronizationContext.Current;
            ROS2ForUnity.PrewarmUnityMainThreadPaths();
            lock (mutex)
            {
                nodes = new List<ROS2Node>();
                ros2csNodes = new List<INode>();
                executableActions = new List<Action>();
                executableActionSet = new HashSet<Action>();
                executor = new ROS2ExecutorLifecycle(
                    CaptureSnapshot,
                    SnapshotFinished,
                    OnExecutorStopped,
                    ReportExecutorException,
                    2,
                    0.0001);
            }

            try
            {
                ros2forUnity = ROS2ForUnity.AcquireContextOwner(context =>
                {
                    ros2forUnity = context;
                    lock (instancesMutex)
                    {
                        instances.Add(this);
                    }

                    try
                    {
                        executor.Start();
                    }
                    catch
                    {
                        lock (instancesMutex)
                        {
                            instances.Remove(this);
                        }
                        throw;
                    }
                });
            }
            catch
            {
                ROS2ForUnity failedInstance;
                lock (mutex)
                {
                    failedInstance = ros2forUnity;
                    ros2forUnity = null;
                    cachedOk = false;
                }
                lock (instancesMutex)
                {
                    instances.Remove(this);
                }
                try
                {
                    failedInstance?.DestroyROS2ForUnity();
                }
                catch (Exception cleanupException)
                {
                    Debug.LogException(cleanupException);
                }
                executor.DisposeLifecycle();
                throw;
            }
        }

        internal static bool StopAllExecutorsForRosShutdown()
        {
            List<ROS2UnityCore> snapshot;
            lock (instancesMutex)
            {
                snapshot = new List<ROS2UnityCore>(instances);
            }

            bool allStopped = true;
            foreach (ROS2UnityCore core in snapshot)
            {
                if (core == null || !core.RequestStopForRosShutdown())
                {
                    allStopped = false;
                }
            }

            return allStopped;
        }

        internal static bool RetryPendingShutdownsOnCurrentThread()
        {
            List<ROS2UnityCore> snapshot;
            lock (instancesMutex)
            {
                snapshot = new List<ROS2UnityCore>(instances);
            }

            bool allCompleted = true;
            foreach (ROS2UnityCore core in snapshot)
            {
                if (core == null || !core.HasPendingShutdownRetry)
                    continue;

                if (!core.RetryPendingShutdown())
                    allCompleted = false;
            }

            return allCompleted;
        }

        /// <summary>
        /// Creates a node and registers it with this core's executor.
        /// </summary>
        /// <exception cref="ObjectDisposedException">A ros2cs shutdown disposed the native node before
        /// registration. The name stays available. A shutdown after registration is handled like any
        /// context shutdown of a registered node.</exception>
        public ROS2Node CreateNode(string name)
        {
            EnsureNotExecutorThread();
            lock (mutex)
            {
                ThrowIfDisposed();
                foreach (ROS2Node n in nodes)
                {  // Assumed to be a rare operation on rather small (<1k) list
                    if (n.name == name)
                    {
                        throw new InvalidOperationException("Cannot create node " + name + ". A node with this name already exists!");
                    }
                }
                ROS2Node node = new ROS2Node(ros2forUnity.Generation, name);
                try
                {
                    node.ThrowIfNativeNodeDisposed();
                }
                catch
                {
                    // The executor has not seen the node, so release it without its spin gate.
                    node.TryDispose();
                    throw;
                }
                node.spinGate = executor.SpinGate;
                node.spinExecutor = executor;
                nodes.Add(node);
                ros2csNodes.Add(node.NativeNode);
                collectionVersion++;
                return node;
            }
        }

        public void RemoveNode(ROS2Node node)
        {
            TryRemoveNode(node, true);
        }

        public void DetachNode(ROS2Node node)
        {
            TryRemoveNode(node, false);
        }

        public bool TryRemoveNode(ROS2Node node, bool dispose = true)
        {
            if (dispose)
                EnsureNotExecutorThread();

            if (node == null)
            {
                return false;
            }

            int nodeIndex = -1;
            int nativeIndex = -1;
            lock (mutex)
            {
                if (nodes == null || ros2csNodes == null)
                {
                    return false;
                }

                nodeIndex = nodes.IndexOf(node);
                nativeIndex = ros2csNodes.IndexOf(node.NativeNode);
                if (nodeIndex < 0 && nativeIndex < 0)
                {
                    return node.IsReleasedSuccessfully;
                }

                nodes.Remove(node);
                ros2csNodes.Remove(node.NativeNode);
                collectionVersion++;
            }

            if (!dispose)
            {
                return true;
            }

            NativeReleaseResult result = node.TryRelease();
            if (result != NativeReleaseResult.RetryableFailure)
            {
                return result != NativeReleaseResult.TerminalFailure;
            }

            lock (mutex)
            {
                if (nodes != null && !nodes.Contains(node))
                {
                    int insertAt = Math.Min(nodeIndex < 0 ? nodes.Count : nodeIndex, nodes.Count);
                    nodes.Insert(insertAt, node);
                }

                if (ros2csNodes != null && !ros2csNodes.Contains(node.NativeNode))
                {
                    int insertAt = Math.Min(nativeIndex < 0 ? ros2csNodes.Count : nativeIndex, ros2csNodes.Count);
                    ros2csNodes.Insert(insertAt, node.NativeNode);
                }

                collectionVersion++;
            }
            return false;
        }

        public void RemoveNode(ROS2Node node, bool dispose)
        {
            TryRemoveNode(node, dispose);
        }

        /// <summary>
        /// Works as a simple executor registration analogue. These functions will be called with each Tick()
        /// Actions need to take care of correct call resolution by checking in their body (TODO)
        /// Make sure actions are lightweight (TODO - separate out threads for spinning and executables?)
        /// Executor ticks run from a versioned snapshot outside the registration lock; after
        /// UnregisterExecutable returns, an action that was already captured may run once more.
        /// </summary>
        public void RegisterExecutable(Action executable)
        {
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
                        collectionVersion++;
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
                    return null;
                }

                if (cachedSnapshot == null || snapshotVersion != collectionVersion)
                {
                    cachedSnapshot = new ROS2ExecutorSnapshot(
                        executableActions.ToArray(),
                        new List<INode>(ros2csNodes));
                    snapshotVersion = collectionVersion;
                }

                return cachedSnapshot;
            }
        }

        private void SnapshotFinished()
        {
        }

        private void OnExecutorStopped()
        {
            if (disposeRequested)
            {
                ScheduleShutdownRetry();
            }
            ROS2ForUnity.RetryPendingShutdown();
        }

        private static void ReportExecutorException(Exception exception)
        {
            Debug.LogException(exception);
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
