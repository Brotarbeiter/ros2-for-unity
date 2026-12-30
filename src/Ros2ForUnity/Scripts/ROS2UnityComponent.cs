// Copyright 2019-2021 Robotec.ai.
// Modifications Copyright (c) 2026 Jianbin Liu.
// Local patch: keep executor shutdown bounded and preserve nodes when the executor cannot stop cleanly.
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
/// The principal MonoBehaviour class for handling ros2 nodes and executables.
/// Use this to create ros2 node, check ros2 status.
/// Spins and executes actions (e. g. clock, sensor publish triggers) in a dedicated thread
/// TODO: this is meant to be used as a one-of (a singleton). Enforce. However, things should work
/// anyway with more than one since the underlying library can handle multiple init and shutdown calls,
/// and does node name uniqueness check independently.
/// </summary>
[DefaultExecutionOrder(-100)]
[DisallowMultipleComponent]
public partial class ROS2UnityComponent : MonoBehaviour
{
    private static readonly HashSet<ROS2UnityComponent> instances = new HashSet<ROS2UnityComponent>();
    private static readonly object instancesMutex = new object();

    private ROS2ForUnity ros2forUnity;
    private List<ROS2Node> nodes;
    private List<INode> ros2csNodes; // For performance in spinning
    private List<Action> executableActions;
    private HashSet<Action> executableActionSet;
    private readonly List<ROS2Node> pendingNodeDisposals = new List<ROS2Node>();
    private readonly List<Func<bool>> pendingParticipantRemovals = new List<Func<bool>>();
    private int collectionVersion = 0;
    private int snapshotVersion = -1;
    private ROS2ExecutorSnapshot cachedSnapshot;
    private ROS2ExecutorSnapshot executingSnapshot;
    private bool nodeSnapshotInFlight = false;
    private bool initialized = false;
    private volatile bool cachedOk = false;
    private volatile bool runtimeShutdownRequested = false;
    private volatile bool shutdownRequested = false;
    private int shutdownInProgress = 0;
    private bool disposed = false;
    private ROS2ExecutorLifecycle executor;
    private int lifecycleOwnerThreadId;
    private SynchronizationContext lifecycleSynchronizationContext;
    private int shutdownDispatchScheduled;
    private object mutex = new object();

    public bool Ok()
    {
        bool needsConstruct;
        lock (mutex)
        {
            if (shutdownRequested || disposed)
                return false;

            if (initialized && cachedOk && nodes != null && ros2forUnity != null)
                return true;

            needsConstruct = ros2forUnity == null;
        }

        if (needsConstruct)
        {
            try
            {
                EnsureNotExecutorThread();
                LazyConstruct();
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        lock (mutex)
        {
            if (shutdownRequested || disposed || nodes == null || ros2forUnity == null)
            {
                cachedOk = false;
                return false;
            }

            if (initialized && cachedOk)
                return true;

            cachedOk = ros2forUnity.Ok();
            return cachedOk;
        }
    }

    private void LazyConstruct()
    {
        lock (mutex)
        {
            ThrowIfDisposed();
            if (runtimeShutdownRequested)
            {
                throw new ObjectDisposedException(nameof(ROS2UnityComponent));
            }

            if (ros2forUnity != null)
                return;

            int currentThreadId = Environment.CurrentManagedThreadId;
            int observedOwnerThreadId = Interlocked.CompareExchange(
                ref lifecycleOwnerThreadId,
                currentThreadId,
                0);
            int ownerThreadId = observedOwnerThreadId == 0
                ? currentThreadId
                : observedOwnerThreadId;
            if (ownerThreadId != currentThreadId)
            {
                throw new InvalidOperationException(
                    "ROS2UnityComponent lifecycle construction must run on the lifecycle owner thread.");
            }
            if (lifecycleSynchronizationContext == null)
            {
                lifecycleSynchronizationContext = SynchronizationContext.Current;
            }

            runtimeShutdownRequested = false;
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

            ros2forUnity = ROS2ForUnity.AcquireContextOwner(context =>
            {
                ros2forUnity = context;
                lock (instancesMutex)
                {
                    instances.Add(this);
                }
            });
        }
    }

    public static bool StopAllExecutorsForRosShutdown()
    {
        bool allStopped = ROS2UnityCore.StopAllExecutorsForRosShutdown();
        List<ROS2UnityComponent> snapshot;
        lock (instancesMutex)
        {
            snapshot = new List<ROS2UnityComponent>(instances);
        }

        foreach (ROS2UnityComponent component in snapshot)
        {
            if (ReferenceEquals(component, null))
                continue;

            if (!component.StopForRosShutdown())
                allStopped = false;
        }

        return allStopped;
    }

    void Awake()
    {
        int currentThreadId = Environment.CurrentManagedThreadId;
        int observedOwnerThreadId = Interlocked.CompareExchange(
            ref lifecycleOwnerThreadId,
            currentThreadId,
            0);
        if (observedOwnerThreadId != 0 && observedOwnerThreadId != currentThreadId)
        {
            throw new InvalidOperationException(
                "ROS2UnityComponent lifecycle owner was established on another thread.");
        }
        lifecycleSynchronizationContext = SynchronizationContext.Current;
        ROS2ForUnity.PrewarmUnityMainThreadPaths();
    }

    void Start()
    {
        LazyConstruct();
    }

    /// <summary>
    /// Creates a node and registers it with this component's executor.
    /// </summary>
    /// <exception cref="ObjectDisposedException">A ros2cs shutdown disposed the native node before
    /// registration. The name stays available. A shutdown after registration is handled like any
    /// context shutdown of a registered node.</exception>
    public ROS2Node CreateNode(string name)
    {
        EnsureNotExecutorThread();
        LazyConstruct();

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

    /// <returns>True if removed from execution or accepted for deferred release, false if removal failed.</returns>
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
                return node.IsReleasedSuccessfully;
            }

            nodeIndex = nodes.IndexOf(node);
            nativeIndex = ros2csNodes.IndexOf(node.NativeNode);
            if (dispose && !node.IsDisposed && nodeSnapshotInFlight
                && executingSnapshot != null
                && executingSnapshot.Nodes.Contains(node.NativeNode))
            {
                nodes.Remove(node);
                ros2csNodes.Remove(node.NativeNode);
                collectionVersion++;
                if (!pendingNodeDisposals.Contains(node))
                    pendingNodeDisposals.Add(node);
                return true;
            }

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

}

}  // namespace ROS2
