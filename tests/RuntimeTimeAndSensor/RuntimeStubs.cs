using System;
using System.Threading;

namespace builtin_interfaces.msg
{
    public sealed class Time
    {
        public int Sec { get; set; }
        public uint Nanosec { get; set; }
    }
}

namespace rosgraph_msgs.msg
{
    public sealed class Clock
    {
        public builtin_interfaces.msg.Time Clock_ { get; set; } = new builtin_interfaces.msg.Time();
    }
}

namespace ROS2
{
    public interface Message : IDisposable
    {
    }

    public interface MessageWithHeader : Message
    {
        void UpdateHeaderTime(int sec, uint nanosec);
        void SetHeaderFrame(string frameId);
    }

    public interface IPublisherBase
    {
        bool IsDisposed { get; }
    }

    public sealed class Publisher<T> : IPublisherBase where T : Message, new()
    {
        public bool IsDisposed { get; set; }
        public void Publish(T message) { }
    }

    public sealed class ROS2Node
    {
        public bool IsDisposed { get; set; }
        public Publisher<T> CreateSensorPublisher<T>(string topicName) where T : Message, new() => new Publisher<T>();
        public bool RemovePublisher(IPublisherBase publisher) => true;
        public bool TryUpdateROSTimestamp(ref MessageWithHeader message) => true;
    }

    public sealed class ROS2UnityComponent
    {
        public bool Ok() => true;
        public void RegisterExecutable(Action action) { }
        public void UnregisterExecutable(Action action) { }
        internal void DeferParticipantRemoval(Func<bool> removal) { }
    }

    public struct RosTime
    {
        public int sec;
        public uint nanosec;
        public double Seconds => sec + (nanosec / 1_000_000_000.0);
    }

    internal static class Ros2cs
    {
        internal static bool IsOk = true;
        internal static bool Ok() => IsOk;
    }

    public sealed class Clock : IDisposable
    {
        internal static int CreatedCount;
        internal static int DisposedCount;
        internal static int ActiveCount;
        internal static Func<RosTime> NowProvider = () => new RosTime { sec = 100, nanosec = 250 };

        private int disposed;

        public Clock()
        {
            Interlocked.Increment(ref CreatedCount);
            Interlocked.Increment(ref ActiveCount);
        }

        public RosTime Now
        {
            get
            {
                if (Volatile.Read(ref disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(Clock));
                }

                return NowProvider();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                Interlocked.Increment(ref DisposedCount);
                Interlocked.Decrement(ref ActiveCount);
            }
        }

        internal static void ResetCounters()
        {
            Volatile.Write(ref CreatedCount, 0);
            Volatile.Write(ref DisposedCount, 0);
            Volatile.Write(ref ActiveCount, 0);
            NowProvider = () => new RosTime { sec = 100, nanosec = 250 };
        }
    }
}

namespace UnityEngine
{
    public class MonoBehaviour
    {
    }

    internal static class Time
    {
        internal static float fixedDeltaTime = 0.02f;
        internal static float timeScale = 1.0f;
        internal static double timeAsDouble = 10.0;
    }

    internal static class Debug
    {
        internal static void Log(string message) { }
        internal static void LogWarning(string message) { }
        internal static void LogError(string message) { }
        internal static void LogException(Exception exception) { }
    }
}
