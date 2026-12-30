using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ROS2;

internal static class Program
{
    private static void Main()
    {
        Action[] tests =
        [
            ROS2TimeSource_GetTimeAfterDispose_ReturnsFalseWithoutRecreatingClock,
            ROS2TimeSource_DisposeBeforeFirstGetTime_PreventsClockCreation,
            ROS2TimeSource_ConcurrentGetTimeAndDispose_NeverLeaksNativeClock,
            ROS2ScalableTimeSource_GetTimeAfterDispose_ReturnsFalseWithoutRecreatingClock,
            ROS2ScalableTimeSource_DisposeAfterTimeScaleChange_NeverLeaksNativeClock,
            ROS2ScalableTimeSource_ConcurrentGetTimeAndDispose_NeverLeaksNativeClock,
            ROS2Clock_NullTimeSource_ThrowsArgumentNullException,
            ROS2Clock_ConcurrentGetTimeAndDispose_NeverThrowsNullReferenceAndDisposesOnce,
            Sensor_CalculateFrameTime_ClampsNaNAndBoundaryFrequencies
        ];

        int failures = 0;
        foreach (Action test in tests)
        {
            Clock.ResetCounters();
            Ros2cs.IsOk = true;
            UnityEngine.Time.fixedDeltaTime = 0.02f;
            UnityEngine.Time.timeScale = 1.0f;
            UnityEngine.Time.timeAsDouble = 10.0;
            try
            {
                test();
                Console.WriteLine("PASS " + test.Method.Name);
            }
            catch (Exception failure)
            {
                Console.Error.WriteLine("FAIL " + test.Method.Name + ": " + failure);
                failures++;
            }
        }

        Environment.ExitCode = failures == 0 ? 0 : 1;
    }

    private static void ROS2TimeSource_GetTimeAfterDispose_ReturnsFalseWithoutRecreatingClock()
    {
        var source = new ROS2TimeSource();
        Check(source.GetTime(out int sec, out uint nanosec) && sec == 100 && nanosec == 250,
            "Initial ROS2TimeSource.GetTime did not return the expected ROS timestamp");
        Check(Volatile.Read(ref Clock.CreatedCount) == 1 && Volatile.Read(ref Clock.ActiveCount) == 1,
            "ROS2TimeSource did not create exactly one native clock");

        source.Dispose();
        Check(Volatile.Read(ref Clock.ActiveCount) == 0 && Volatile.Read(ref Clock.DisposedCount) == 1,
            "ROS2TimeSource.Dispose did not release its native clock");

        bool acquiredAfterDispose = source.GetTime(out sec, out nanosec);
        Check(!acquiredAfterDispose && sec == 0 && nanosec == 0,
            "ROS2TimeSource.GetTime succeeded after Dispose");
        Check(Volatile.Read(ref Clock.CreatedCount) == 1 && Volatile.Read(ref Clock.ActiveCount) == 0,
            "ROS2TimeSource.GetTime recreated a leaked native clock after Dispose");
    }

    private static void ROS2TimeSource_DisposeBeforeFirstGetTime_PreventsClockCreation()
    {
        var source = new ROS2TimeSource();
        source.Dispose();
        source.Dispose();

        bool acquired = source.GetTime(out int sec, out uint nanosec);
        Check(!acquired && sec == 0 && nanosec == 0,
            "ROS2TimeSource.GetTime succeeded after pre-use Dispose");
        Check(Volatile.Read(ref Clock.CreatedCount) == 0 && Volatile.Read(ref Clock.ActiveCount) == 0,
            "ROS2TimeSource created a native clock after pre-use Dispose");
    }

    private static void ROS2TimeSource_ConcurrentGetTimeAndDispose_NeverLeaksNativeClock()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        for (int round = 0; round < 120; round++)
        {
            var source = new ROS2TimeSource();
            using var start = new ManualResetEventSlim();
            Task reader1 = Task.Run(() =>
            {
                start.Wait(timeout);
                for (int i = 0; i < 10; i++)
                {
                    source.GetTime(out _, out _);
                }
            });
            Task reader2 = Task.Run(() =>
            {
                start.Wait(timeout);
                for (int i = 0; i < 10; i++)
                {
                    source.GetTime(out _, out _);
                }
            });
            Task disposer = Task.Run(() =>
            {
                start.Wait(timeout);
                source.Dispose();
            });

            start.Set();
            Check(Task.WhenAll(reader1, reader2, disposer).Wait(timeout),
                "Concurrent ROS2TimeSource GetTime/Dispose timed out");
            Check(Volatile.Read(ref Clock.ActiveCount) == 0,
                $"Concurrent ROS2TimeSource GetTime/Dispose leaked {Volatile.Read(ref Clock.ActiveCount)} native clock(s) in round {round}");
            Check(!source.GetTime(out _, out _),
                "ROS2TimeSource returned true after concurrent Dispose completed");
            Check(Volatile.Read(ref Clock.ActiveCount) == 0,
                "Post-dispose ROS2TimeSource.GetTime leaked a native clock");
        }
    }

    private static void ROS2ScalableTimeSource_GetTimeAfterDispose_ReturnsFalseWithoutRecreatingClock()
    {
        var source = new ROS2ScalableTimeSource();
        Check(source.GetTime(out int sec, out uint nanosec) && sec == 100 && nanosec == 250,
            "Initial ROS2ScalableTimeSource.GetTime did not return the expected ROS timestamp");
        Check(Volatile.Read(ref Clock.CreatedCount) == 1 && Volatile.Read(ref Clock.ActiveCount) == 1,
            "ROS2ScalableTimeSource did not create exactly one native clock");

        source.Dispose();
        Check(Volatile.Read(ref Clock.ActiveCount) == 0,
            "ROS2ScalableTimeSource.Dispose did not release its native clock");

        bool acquiredAfterDispose = source.GetTime(out sec, out nanosec);
        Check(!acquiredAfterDispose && sec == 0 && nanosec == 0,
            "ROS2ScalableTimeSource.GetTime succeeded after Dispose");
        Check(Volatile.Read(ref Clock.CreatedCount) == 1 && Volatile.Read(ref Clock.ActiveCount) == 0,
            "ROS2ScalableTimeSource.GetTime recreated a leaked native clock after Dispose");
    }

    private static void ROS2ScalableTimeSource_DisposeAfterTimeScaleChange_NeverLeaksNativeClock()
    {
        // Case 1: Disposed before offset acquisition after timeScale changes.
        var unacquired = new ROS2ScalableTimeSource();
        UnityEngine.Time.timeScale = 0.5f;
        UnityEngine.Time.timeAsDouble = 12.0;
        unacquired.Dispose();

        Check(!unacquired.GetTime(out int sec, out uint nanosec) && sec == 0 && nanosec == 0,
            "Disposed ROS2ScalableTimeSource returned true on timeScale-changed offset acquisition");
        Check(Volatile.Read(ref Clock.CreatedCount) == 0 && Volatile.Read(ref Clock.ActiveCount) == 0,
            "Disposed ROS2ScalableTimeSource created a leaked clock while acquiring timeScale offset");

        // Case 2: Disposed after offset is already acquired.
        UnityEngine.Time.timeScale = 1.0f;
        UnityEngine.Time.timeAsDouble = 10.0;
        var acquired = new ROS2ScalableTimeSource();
        UnityEngine.Time.timeScale = 2.0f;
        UnityEngine.Time.timeAsDouble = 11.5;
        Check(acquired.GetTime(out sec, out nanosec) && sec == 100,
            "ROS2ScalableTimeSource failed to acquire timeScale-adjusted timestamp before Dispose");
        Check(Volatile.Read(ref Clock.ActiveCount) == 1,
            "ROS2ScalableTimeSource should hold one clock before Dispose");

        acquired.Dispose();
        Check(Volatile.Read(ref Clock.ActiveCount) == 0,
            "ROS2ScalableTimeSource did not release its clock on Dispose");
        Check(!acquired.GetTime(out sec, out nanosec) && sec == 0 && nanosec == 0,
            "ROS2ScalableTimeSource continued returning scaled timestamps after Dispose");
        Check(Volatile.Read(ref Clock.ActiveCount) == 0,
            "ROS2ScalableTimeSource leaked a clock after Dispose");
    }

    private static void ROS2ScalableTimeSource_ConcurrentGetTimeAndDispose_NeverLeaksNativeClock()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        for (int round = 0; round < 120; round++)
        {
            UnityEngine.Time.timeScale = 1.0f;
            UnityEngine.Time.timeAsDouble = 10.0;
            var source = new ROS2ScalableTimeSource();
            if ((round & 1) == 1)
            {
                UnityEngine.Time.timeScale = 0.5f;
                UnityEngine.Time.timeAsDouble = 11.0;
            }

            using var start = new ManualResetEventSlim();
            Task reader = Task.Run(() =>
            {
                start.Wait(timeout);
                for (int i = 0; i < 10; i++)
                {
                    source.GetTime(out _, out _);
                }
            });
            Task disposer = Task.Run(() =>
            {
                start.Wait(timeout);
                source.Dispose();
            });

            start.Set();
            Check(Task.WhenAll(reader, disposer).Wait(timeout),
                "Concurrent ROS2ScalableTimeSource GetTime/Dispose timed out");
            Check(Volatile.Read(ref Clock.ActiveCount) == 0,
                $"Concurrent ROS2ScalableTimeSource leaked {Volatile.Read(ref Clock.ActiveCount)} native clock(s) in round {round}");
            Check(!source.GetTime(out _, out _),
                "ROS2ScalableTimeSource returned true after concurrent Dispose");
        }
    }

    private static void ROS2Clock_NullTimeSource_ThrowsArgumentNullException()
    {
        try
        {
            _ = new ROS2Clock(null);
            throw new InvalidOperationException("ROS2Clock accepted a null ITimeSource without throwing");
        }
        catch (ArgumentNullException)
        {
        }
    }

    private sealed class CountingTimeSource : ITimeSource, IDisposable
    {
        private int disposed;
        internal int DisposeCalls;

        public bool GetTime(out int seconds, out uint nanoseconds)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                seconds = 0;
                nanoseconds = 0;
                return false;
            }

            seconds = 42;
            nanoseconds = 7;
            return true;
        }

        public void Dispose()
        {
            Interlocked.Increment(ref DisposeCalls);
            Volatile.Write(ref disposed, 1);
        }
    }

    private static void ROS2Clock_ConcurrentGetTimeAndDispose_NeverThrowsNullReferenceAndDisposesOnce()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        for (int round = 0; round < 200; round++)
        {
            var source = new CountingTimeSource();
            var clock = new ROS2Clock(source);
            using var start = new ManualResetEventSlim();
            Exception unexpected = null;

            Task reader = Task.Run(() =>
            {
                var timeMsg = new builtin_interfaces.msg.Time();
                start.Wait(timeout);
                for (int i = 0; i < 40; i++)
                {
                    try
                    {
                        clock.UpdateROSClockTime(timeMsg);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref unexpected, ex, null);
                        return;
                    }
                }
            });

            Task disposer1 = Task.Run(() =>
            {
                start.Wait(timeout);
                clock.Dispose();
            });
            Task disposer2 = Task.Run(() =>
            {
                start.Wait(timeout);
                clock.Dispose();
            });

            start.Set();
            Check(Task.WhenAll(reader, disposer1, disposer2).Wait(timeout),
                "Concurrent ROS2Clock Update/Dispose timed out");
            Check(unexpected == null, "Concurrent ROS2Clock threw unexpected exception: " + unexpected);
            Check(Volatile.Read(ref source.DisposeCalls) == 1,
                $"Expected underlying time source Dispose exactly once, got {Volatile.Read(ref source.DisposeCalls)}");

            try
            {
                clock.UpdateROSClockTime(new builtin_interfaces.msg.Time());
                throw new InvalidOperationException("Disposed ROS2Clock did not throw ObjectDisposedException");
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private sealed class TestHeaderMessage : MessageWithHeader
    {
        public void UpdateHeaderTime(int sec, uint nanosec) { }
        public void SetHeaderFrame(string frameId) { }
        public void Dispose() { }
    }

    private sealed class ProbeSensor : Sensor<TestHeaderMessage>
    {
        internal double ExposedDesiredFrameTime => desiredFrameTime;
        protected override TestHeaderMessage AcquireValue() => null;
        protected override bool HasNewData() => false;

        internal void InvokeOnValidate() => OnValidate();
    }

    private static void Sensor_CalculateFrameTime_ClampsNaNAndBoundaryFrequencies()
    {
        UnityEngine.Time.fixedDeltaTime = 0.02f; // maxFrameFreq = 50 Hz
        var sensor = new ProbeSensor();

        sensor.desiredUpdateFreq = Double.NaN;
        sensor.InvokeOnValidate();
        Check(!Double.IsNaN(sensor.desiredUpdateFreq) && Math.Abs(sensor.desiredUpdateFreq - 0.001) < 1e-12,
            $"NaN desiredUpdateFreq was not clamped to minimum (got {sensor.desiredUpdateFreq})");
        Check(!Double.IsNaN(sensor.ExposedDesiredFrameTime) && Math.Abs(sensor.ExposedDesiredFrameTime - 1000.0) < 1e-6,
            $"NaN desiredUpdateFreq produced invalid desiredFrameTime ({sensor.ExposedDesiredFrameTime})");

        double expectedMaxFreq = 1.0 / UnityEngine.Time.fixedDeltaTime;
        sensor.desiredUpdateFreq = Double.PositiveInfinity;
        sensor.InvokeOnValidate();
        Check(Math.Abs(sensor.desiredUpdateFreq - expectedMaxFreq) < 1e-9
              && Math.Abs(sensor.ExposedDesiredFrameTime - UnityEngine.Time.fixedDeltaTime) < 1e-9,
            $"PositiveInfinity desiredUpdateFreq was not clamped to physics rate ({sensor.desiredUpdateFreq})");

        sensor.desiredUpdateFreq = Double.NegativeInfinity;
        sensor.InvokeOnValidate();
        Check(Math.Abs(sensor.desiredUpdateFreq - 0.001) < 1e-12,
            $"NegativeInfinity desiredUpdateFreq was not clamped to minimum ({sensor.desiredUpdateFreq})");

        sensor.desiredUpdateFreq = 25.0;
        sensor.InvokeOnValidate();
        Check(Math.Abs(sensor.ExposedDesiredFrameTime - 0.04) < 1e-9,
            $"Valid desiredUpdateFreq did not produce expected frame time ({sensor.ExposedDesiredFrameTime})");

        // Verify RefreshDesiredFrameTimeIfNeeded recovers from NaN as well.
        MethodInfo refreshMethod = typeof(Sensor<TestHeaderMessage>)
            .GetMethod("RefreshDesiredFrameTimeIfNeeded", BindingFlags.Instance | BindingFlags.NonPublic);
        sensor.desiredUpdateFreq = Double.NaN;
        refreshMethod.Invoke(sensor, null);
        Check(!Double.IsNaN(sensor.ExposedDesiredFrameTime) && Math.Abs(sensor.ExposedDesiredFrameTime - 1000.0) < 1e-6,
            $"RefreshDesiredFrameTimeIfNeeded cached NaN desiredFrameTime ({sensor.ExposedDesiredFrameTime})");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
