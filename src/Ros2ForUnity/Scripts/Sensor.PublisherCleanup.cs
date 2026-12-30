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

namespace ROS2
{

public abstract partial class Sensor<T>
{
    private void ReleaseRosParticipants()
    {
        ROS2UnityComponent componentToUnregister;
        lock (readingsMutex)
        {
            componentToUnregister = ros2UnityComponent;
            ros2UnityComponent = null;
        }
        publishing = false;

        if (componentToUnregister != null)
        {
            componentToUnregister.UnregisterExecutable(ExecutorThreadSensorPublishAction);
        }

        T readingToDispose;
        lock (readingsMutex)
        {
            readingToDispose = readings;
            readings = null;
            if (publisherOwnership != null)
            {
                retiredPublisherOwnerships.Add(publisherOwnership);
                publisherOwnership = null;
            }
        }

        DisposeReading(readingToDispose);
        RetryPendingPublisherRemovals();
        HandOffPendingPublisherRemovals(componentToUnregister);
    }

    // A disabled or destroyed sensor no longer gets Update(), so the longer-lived component keeps retrying.
    private void HandOffPendingPublisherRemovals(ROS2UnityComponent component)
    {
        if (component == null)
        {
            return;
        }

        lock (readingsMutex)
        {
            if (retiredPublisherOwnerships.Count == 0 || ReferenceEquals(publisherRemovalRetrier, component))
            {
                return;
            }
            publisherRemovalRetrier = component;
        }
        component.DeferParticipantRemoval(() => RetryHandedOffPublisherRemovals(component));
    }

    private bool RetryHandedOffPublisherRemovals(ROS2UnityComponent component)
    {
        RetryPendingPublisherRemovals();
        lock (readingsMutex)
        {
            if (retiredPublisherOwnerships.Count > 0)
            {
                return false;
            }
            if (ReferenceEquals(publisherRemovalRetrier, component))
            {
                publisherRemovalRetrier = null;
            }
            return true;
        }
    }

    private void CompletePublishCall(PublisherOwnership ownership)
    {
        bool retired;
        lock (readingsMutex)
        {
            ownership.ActiveCalls--;
            retired = !ReferenceEquals(publisherOwnership, ownership);
        }

        if (retired)
        {
            RetryPendingPublisherRemovals();
        }
    }

    private void RetryPendingPublisherRemovals()
    {
        while (true)
        {
            PublisherOwnership ownershipToRemove = null;
            lock (readingsMutex)
            {
                foreach (PublisherOwnership ownership in retiredPublisherOwnerships)
                {
                    if (ownership.ActiveCalls == 0 && !ownership.RemovalClaimed)
                    {
                        ownership.RemovalClaimed = true;
                        ownershipToRemove = ownership;
                        break;
                    }
                }
            }

            if (ownershipToRemove == null)
            {
                return;
            }

            bool removed = TryRemovePublisher(ownershipToRemove);
            lock (readingsMutex)
            {
                if (removed)
                {
                    retiredPublisherOwnerships.Remove(ownershipToRemove);
                }
                else
                {
                    // Keep it for the next retry; stop retrying in this call.
                    ownershipToRemove.RemovalClaimed = false;
                    return;
                }
            }
        }
    }

    // RemovePublisher also returns false when the spin gate times out, so only a disposed publisher or node counts
    // as removed; a publisher removed elsewhere is disposed by its node.
    private static bool TryRemovePublisher(PublisherOwnership ownership)
    {
        if (ownership.Node.IsDisposed || ownership.Publisher.IsDisposed)
        {
            return true;
        }

        try
        {
            return ownership.Node.RemovePublisher(ownership.Publisher) || ownership.Publisher.IsDisposed;
        }
        catch (Exception ex)
        {
            Debug.LogWarning("Failed to remove ROS2 sensor publisher during cleanup: " + ex.Message);
            return ownership.Node.IsDisposed || ownership.Publisher.IsDisposed;
        }
    }

    /// <summary>
    /// Sensor frequency is used to calculate frame time, based on desired frequency and the bounds.
    /// </summary>
    void CalculateFrameTime()
    {
        double maxFrameFreq = 1.0 / Time.fixedDeltaTime;
        if (Double.IsNaN(desiredUpdateFreq))
        {
            Debug.LogWarning("Desired frame rate cannot be NaN; minimum frequency of "
                             + MinimumFrequencyHz + " applied instead");
            desiredUpdateFreq = MinimumFrequencyHz;
        }
        if (desiredUpdateFreq > maxFrameFreq)
        {
            Debug.LogWarning("Desired frame rate of " + desiredUpdateFreq + " can't be met, "
                            + "physics frequency is " + maxFrameFreq);
            desiredUpdateFreq = maxFrameFreq;  //Can't go faster than physics
        }
        if (desiredUpdateFreq < MinimumFrequencyHz)
        {
            Debug.LogWarning("Minimum frequency of " + MinimumFrequencyHz
                             + " applied instead of " + desiredUpdateFreq);
            desiredUpdateFreq = MinimumFrequencyHz;
        }
        desiredFrameTime = 1.0 / desiredUpdateFreq;
        cachedDesiredUpdateFreq = desiredUpdateFreq;
    }

    private void RefreshDesiredFrameTimeIfNeeded()
    {
        if (!desiredUpdateFreq.Equals(cachedDesiredUpdateFreq))
        {
            CalculateFrameTime();
        }
    }
}

}  // namespace ROS2
