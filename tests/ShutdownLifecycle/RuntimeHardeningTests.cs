using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using ROS2;

internal static partial class Program
{
    private static void CoreRollsBackNativeNodeWhenClockCreationThrows()
    {
        using var core = new ROS2UnityCore();
        CheckNodeRollsBackWhenClockCreationThrows(core, core.CreateNode);
    }

    private static void CoreClockFailureTerminalRollbackIsRecordedOnShutdown()
    {
        using (var core = new ROS2UnityCore())
        {
            var clockError = new InvalidOperationException("Injected clock constructor failure");
            int baseRemovals = Ros2cs.RemoveNodeCalls;
            ROS2Clock.OnCreate = () => throw clockError;
            Ros2cs.NodeOutcome = _ => NativeReleaseResult.TerminalFailure;
            try
            {
                core.CreateNode("clock_ctor_terminal_rollback");
                throw new InvalidOperationException("CreateNode succeeded when ROS2Clock threw");
            }
            catch (InvalidOperationException ex) when (ReferenceEquals(ex, clockError))
            {
            }
            finally
            {
                ROS2Clock.OnCreate = null;
                Ros2cs.NodeOutcome = _ => NativeReleaseResult.Succeeded;
            }

            Check(Ros2cs.RemoveNodeCalls - baseRemovals == 1,
                "Failed ROS2Clock creation did not attempt to roll back the native node");
            Check(NativeNodeCount(core) == 0,
                "Failed ROS2Node creation registered the node in the executor");
        }

        CheckNodeShutdownErrors(1);
    }

    private static void CheckNodeRollsBackWhenClockCreationThrows(object owner, Func<string, ROS2Node> createNode)
    {
        const string name = "clock_ctor_failure";
        var clockError = new InvalidOperationException("Injected clock constructor failure");
        int baseRemovals = Ros2cs.RemoveNodeCalls;
        ROS2Clock.OnCreate = () => throw clockError;
        try
        {
            createNode(name);
            throw new InvalidOperationException("CreateNode succeeded when ROS2Clock threw");
        }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, clockError))
        {
        }
        finally
        {
            ROS2Clock.OnCreate = null;
        }

        Check(Ros2cs.RemoveNodeCalls - baseRemovals == 1,
            "Failed ROS2Clock creation leaked its native node instead of calling TryRemoveNode");
        Check(NativeNodeCount(owner) == 0,
            "Failed ROS2Node creation registered the node in the executor");
        Check(createNode(name) != null,
            "Failed ROS2Node creation did not leave the node name available");
        Check(NativeNodeCount(owner) == 1,
            "Follow-up CreateNode did not register in the executor");
    }

    private static void CoreParticipantRemovalsUseSpinGateBackoff()
    {
        using var core = new ROS2UnityCore();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        ROS2Node node = core.CreateNode("participant_removal_backoff");
        var executor = (ROS2ExecutorLifecycle)typeof(ROS2UnityCore).GetField("executor", flags).GetValue(core);

        TimeSpan waitTimeout = TimeSpan.FromSeconds(5);
        int spinCount = 0;
        int subRemovals = 0;
        int svcRemovals = 0;
        int cliRemovals = 0;
        using var spinEntered = new ManualResetEventSlim();
        using var releaseSpin = new ManualResetEventSlim();
        bool executorStopped = false;

        Ros2cs.OnRemoveSubscription = _ => { Interlocked.Increment(ref subRemovals); return true; };
        Ros2cs.OnRemoveService = _ => { Interlocked.Increment(ref svcRemovals); return true; };
        Ros2cs.OnRemoveClient = _ => { Interlocked.Increment(ref cliRemovals); return true; };
        Ros2cs.OnSpinOnce = (nodes, _) =>
        {
            if (nodes.Count == 0)
                return;
            if (Interlocked.Increment(ref spinCount) == 1)
            {
                spinEntered.Set();
                releaseSpin.Wait(waitTimeout);
            }
        };

        try
        {
            Check(spinEntered.Wait(waitTimeout), "Blocked spin did not start");

            var watch = System.Diagnostics.Stopwatch.StartNew();
            Check(!node.RemoveSubscription(null), "RemoveSubscription succeeded while spin gate was held");
            Check(!node.RemoveSubscription<Message>(null), "Generic RemoveSubscription succeeded while spin gate was held");
            Check(!node.RemoveService(null), "RemoveService succeeded while spin gate was held");
            Check(!node.RemoveClient(null), "RemoveClient succeeded while spin gate was held");
            watch.Stop();

            Check(watch.Elapsed >= TimeSpan.FromMilliseconds(150),
                $"Blocked participant removals returned too quickly ({watch.Elapsed.TotalMilliseconds:F0} ms)");
            Check(watch.Elapsed < TimeSpan.FromSeconds(1),
                $"Blocked participant removals waited repeatedly ({watch.Elapsed.TotalMilliseconds:F0} ms for 4 calls)");
            Check(subRemovals == 0 && svcRemovals == 0 && cliRemovals == 0,
                "Native participant removal ran while spin gate was held");

            releaseSpin.Set();
            Check(executor.Stop(), "Executor did not stop");
            executorStopped = true;

            Check(node.RemoveSubscription(null), "RemoveSubscription failed after executor stopped");
            Check(node.RemoveSubscription<Message>(null), "Generic RemoveSubscription failed after executor stopped");
            Check(node.RemoveService(null), "RemoveService failed after executor stopped");
            Check(node.RemoveClient(null), "RemoveClient failed after executor stopped");
            Check(subRemovals == 2 && svcRemovals == 1 && cliRemovals == 1,
                $"Unexpected native participant removal counts (sub={subRemovals}, svc={svcRemovals}, cli={cliRemovals})");

            Check(core.TryRemoveNode(node), "Node release failed");
            Check(!node.RemoveSubscription(null) && !node.RemoveService(null) && !node.RemoveClient(null),
                "Disposed node did not short-circuit participant removals");
            Check(subRemovals == 2 && svcRemovals == 1 && cliRemovals == 1,
                "Disposed node invoked native participant removals");
        }
        finally
        {
            releaseSpin.Set();
            if (!executorStopped)
            {
                try { executor.Stop(); } catch { }
            }
            Ros2cs.OnSpinOnce = null;
            Ros2cs.OnRemoveSubscription = _ => throw new NotSupportedException();
            Ros2cs.OnRemoveService = _ => throw new NotSupportedException();
            Ros2cs.OnRemoveClient = _ => throw new NotSupportedException();
        }
    }

    private static void LazyPathLookupRecoversAfterTransientError()
    {
        int calls = 0;
        var simulatedMainThreadError = new InvalidOperationException("Simulated off-main-thread Application.dataPath access");
        string realDataPath = UnityEngine.Application.dataPath;
        UnityEngine.Application.OnGetDataPath = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw simulatedMainThreadError;
            }
            return realDataPath;
        };

        try
        {
            try
            {
                _ = ROS2ForUnity.GetRos2ForUnityPath();
                throw new InvalidOperationException("First GetRos2ForUnityPath call did not propagate simulated error");
            }
            catch (InvalidOperationException ex) when (ReferenceEquals(ex, simulatedMainThreadError))
            {
            }

            string recoveredAssetPath = ROS2ForUnity.GetRos2ForUnityPath();
            string recoveredPluginPath = ROS2ForUnity.GetPluginPath();
            Check(!string.IsNullOrEmpty(recoveredAssetPath) && recoveredAssetPath.Contains("Ros2ForUnity"),
                "GetRos2ForUnityPath did not recover after a transient initialization error");
            Check(!string.IsNullOrEmpty(recoveredPluginPath) && recoveredPluginPath.Contains("Plugins"),
                "GetPluginPath did not recover after a transient initialization error");
        }
        finally
        {
            UnityEngine.Application.OnGetDataPath = null;
        }
    }

    [DllImport("ucrtbase.dll", EntryPoint = "_wgetenv", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern IntPtr WindowsGetEnv(string name);

    [DllImport("libc.so.6", EntryPoint = "getenv", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern IntPtr LinuxGetEnv(string name);

    private static void ValidateProcessArchitectureRejectsNonX64Targets()
    {
        ROS2ForUnity.ValidateProcessArchitecture("jazzy", true, Architecture.X64);
        ROS2ForUnity.ValidateProcessArchitecture("lyrical", false, Architecture.X64);
        ROS2ForUnity.ValidateProcessArchitecture("jazzy", false, Architecture.X86);
        ROS2ForUnity.ValidateProcessArchitecture("jazzy", false, Architecture.Arm64);

        foreach (var (distro, standalone) in new[] { ("jazzy", true), ("lyrical", false), ("lyrical", true) })
        {
            foreach (Architecture badArch in new[] { Architecture.X86, Architecture.Arm64 })
            {
                bool threw = false;
                try
                {
                    ROS2ForUnity.ValidateProcessArchitecture(distro, standalone, badArch);
                }
                catch (PlatformNotSupportedException)
                {
                    threw = true;
                }
                Check(threw, $"Expected PlatformNotSupportedException for distro={distro}, standalone={standalone}, arch={badArch}");
            }
        }
    }

    private static void SetProcessEnvironmentVariableMirrorsNativeEnvironment()
    {
        string key = "R2FU_ENV_SYNC_TEST_" + Guid.NewGuid().ToString("N");
        UnityEngine.RuntimePlatform previousPlatform = UnityEngine.Application.platform;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                UnityEngine.Application.platform = UnityEngine.RuntimePlatform.WindowsEditor;
                const string expected = "win_value_ü";
                ROS2ForUnity.SetProcessEnvironmentVariable(key, expected);
                IntPtr ptr = WindowsGetEnv(key);
                Check(ptr != IntPtr.Zero && Marshal.PtrToStringUni(ptr) == expected,
                    "Windows UCRT _wgetenv did not observe SetProcessEnvironmentVariable value");
            }
            else if (OperatingSystem.IsLinux())
            {
                UnityEngine.Application.platform = UnityEngine.RuntimePlatform.LinuxEditor;
                const string expected = "linux_value_123";
                ROS2ForUnity.SetProcessEnvironmentVariable(key, expected);
                IntPtr ptr = LinuxGetEnv(key);
                Check(ptr != IntPtr.Zero && Marshal.PtrToStringUTF8(ptr) == expected,
                    "Linux glibc getenv did not observe SetProcessEnvironmentVariable value");

                ROS2ForUnity.SetProcessEnvironmentVariable(key, null);
                Check(LinuxGetEnv(key) == IntPtr.Zero,
                    "Linux glibc getenv still observed env var after null unset");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
            if (OperatingSystem.IsWindows())
            {
                UnityEngine.Application.platform = UnityEngine.RuntimePlatform.WindowsEditor;
                ROS2ForUnity.SetProcessEnvironmentVariable(key, "");
            }
            else if (OperatingSystem.IsLinux())
            {
                UnityEngine.Application.platform = UnityEngine.RuntimePlatform.LinuxEditor;
                ROS2ForUnity.SetProcessEnvironmentVariable(key, null);
            }
            UnityEngine.Application.platform = previousPlatform;
        }
    }

    private static void PostInstallCopiesShareFallbackOnlyWhenStreamingAssetsShareMissing()
    {
        string root = Path.Combine(Path.GetTempPath(), "r2fu_postinstall_" + Guid.NewGuid().ToString("N"));
        try
        {
            string sourcePlugins = Path.Combine(root, "source_plugins");
            string sourceIndex = Path.Combine(sourcePlugins, "share", "ament_index", "resource_index", "packages");
            string sourceRmwTs = Path.Combine(sourcePlugins, "share", "ament_index", "resource_index", "rmw_typesupport");
            Directory.CreateDirectory(sourceIndex);
            Directory.CreateDirectory(sourceRmwTs);
            File.WriteAllText(Path.Combine(sourceIndex, "rmw_implementation"), "ok");
            File.WriteAllText(Path.Combine(sourceIndex, "rmw_implementation.meta"), "skip");
            File.WriteAllText(Path.Combine(sourceIndex, "removed_pkg"), "v1");
            File.WriteAllText(Path.Combine(sourceRmwTs, "rmw_fastrtps_cpp"), "ok");
            File.WriteAllText(Path.Combine(sourcePlugins, "runtime-manifest.json"), "{}");

            string dataNoSa = Path.Combine(root, "player_no_sa_Data");
            string nativeNoSa = Path.Combine(dataNoSa, "Plugins");
            string thirdPartyFile = Path.Combine(nativeNoSa, "share", "third_party_plugin", "keep.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(thirdPartyFile));
            File.WriteAllText(thirdPartyFile, "keep");
            Check(PostInstall.CopyShareFallbackIfNeeded(sourcePlugins, dataNoSa, nativeNoSa),
                "Expected fallback copy when StreamingAssets/Ros2ForUnity/share is absent");
            Check(File.Exists(Path.Combine(nativeNoSa, "share", "ament_index", "resource_index", "packages", "rmw_implementation")),
                "Fallback share index file was not copied");
            Check(!File.Exists(Path.Combine(nativeNoSa, "share", "ament_index", "resource_index", "packages", "rmw_implementation.meta")),
                "Fallback share copy did not skip .meta file");
            Check(File.Exists(Path.Combine(nativeNoSa, "runtime-manifest.json")),
                "Fallback runtime-manifest.json was not copied");

            string dataWithSa = Path.Combine(root, "player_with_sa_Data");
            string saShare = Path.Combine(dataWithSa, "StreamingAssets", "Ros2ForUnity", "share");
            string saIndex = Path.Combine(saShare, "ament_index", "resource_index", "packages");
            string saRmwTs = Path.Combine(saShare, "ament_index", "resource_index", "rmw_typesupport");
            string nativeWithSa = Path.Combine(dataWithSa, "Plugins");
            Directory.CreateDirectory(saIndex);
            Directory.CreateDirectory(saRmwTs);
            File.WriteAllText(Path.Combine(saIndex, "rmw_implementation"), "ok");
            File.WriteAllText(Path.Combine(saRmwTs, "rmw_fastrtps_cpp"), "ok");
            Directory.CreateDirectory(nativeWithSa);
            Check(!PostInstall.CopyShareFallbackIfNeeded(sourcePlugins, dataWithSa, nativeWithSa),
                "Expected fallback copy to skip when complete StreamingAssets/Ros2ForUnity/share exists");
            Check(!Directory.Exists(Path.Combine(nativeWithSa, "share")),
                "Fallback share directory should not be created when complete StreamingAssets share exists");
            Check(!File.Exists(Path.Combine(nativeWithSa, "runtime-manifest.json")),
                "Fallback runtime-manifest.json should not be copied when complete StreamingAssets share exists");

            // Sentinel present but rmw_typesupport missing must still trigger fallback.
            string dataIncompleteSa = Path.Combine(root, "player_incomplete_sa_Data");
            string incompleteIdx = Path.Combine(dataIncompleteSa, "StreamingAssets", "Ros2ForUnity", "share", "ament_index", "resource_index", "packages");
            Directory.CreateDirectory(incompleteIdx);
            File.WriteAllText(Path.Combine(incompleteIdx, "rmw_implementation"), "ok");
            string nativeIncompleteSa = Path.Combine(dataIncompleteSa, "Plugins");
            Directory.CreateDirectory(nativeIncompleteSa);
            Check(PostInstall.CopyShareFallbackIfNeeded(sourcePlugins, dataIncompleteSa, nativeIncompleteSa),
                "Expected fallback copy when StreamingAssets lacks rmw_typesupport index");
            Check(File.Exists(Path.Combine(nativeIncompleteSa, "share", "ament_index", "resource_index", "rmw_typesupport", "rmw_fastrtps_cpp")),
                "Fallback share was not copied for StreamingAssets missing rmw_typesupport");

            // Repeated fallback build removes stale ROS2ForUnity files, preserves third-party files, and syncs manifest.
            File.Delete(Path.Combine(sourceIndex, "removed_pkg"));
            File.WriteAllText(Path.Combine(sourcePlugins, "runtime-manifest.json"), "{\"v\":2}");
            Check(PostInstall.CopyShareFallbackIfNeeded(sourcePlugins, dataNoSa, nativeNoSa),
                "Expected repeated fallback sync to succeed");
            Check(!File.Exists(Path.Combine(nativeNoSa, "share", "ament_index", "resource_index", "packages", "removed_pkg")),
                "Repeated fallback build retained stale ROS2ForUnity share file");
            Check(File.Exists(thirdPartyFile) && File.ReadAllText(thirdPartyFile) == "keep",
                "Repeated fallback build deleted unrelated third-party plugin share file");
            Check(File.ReadAllText(Path.Combine(nativeNoSa, "runtime-manifest.json")) == "{\"v\":2}",
                "Repeated fallback build did not overwrite runtime-manifest.json");
            File.Delete(Path.Combine(sourcePlugins, "runtime-manifest.json"));
            Check(PostInstall.CopyShareFallbackIfNeeded(sourcePlugins, dataNoSa, nativeNoSa),
                "Expected fallback sync to succeed when source manifest is removed");
            Check(!File.Exists(Path.Combine(nativeNoSa, "runtime-manifest.json")),
                "Repeated fallback build retained stale runtime-manifest.json");

            // Runtime sentinel validates RMW-specific typesupport and both Zenoh config files.
            Check(ROS2ForUnity.HasUsableShareSentinel(saShare, "rmw_fastrtps_cpp"), "Complete Fast DDS share sentinel rejected");
            Check(!ROS2ForUnity.HasUsableShareSentinel(Path.Combine(dataIncompleteSa, "StreamingAssets", "Ros2ForUnity", "share"), "rmw_fastrtps_cpp"),
                "Incomplete StreamingAssets share missing typesupport accepted");
            Check(!ROS2ForUnity.HasUsableShareSentinel(saShare, "rmw_cyclonedds_cpp"),
                "Share missing rmw_cyclonedds_cpp resources accepted");
            string zenohShare = Path.Combine(root, "zenoh_share");
            Directory.CreateDirectory(Path.Combine(zenohShare, "ament_index", "resource_index", "packages"));
            Directory.CreateDirectory(Path.Combine(zenohShare, "ament_index", "resource_index", "rmw_typesupport"));
            Directory.CreateDirectory(Path.Combine(zenohShare, "rmw_zenoh_cpp", "config"));
            File.WriteAllText(Path.Combine(zenohShare, "ament_index", "resource_index", "packages", "rmw_implementation"), "ok");
            File.WriteAllText(Path.Combine(zenohShare, "ament_index", "resource_index", "rmw_typesupport", "rmw_zenoh_cpp"), "ok");
            File.WriteAllText(Path.Combine(zenohShare, "rmw_zenoh_cpp", "config", "DEFAULT_RMW_ZENOH_SESSION_CONFIG.json5"), "{}");
            Check(!ROS2ForUnity.HasUsableShareSentinel(zenohShare, "rmw_zenoh_cpp"),
                "Zenoh share missing router config accepted");
            File.WriteAllText(Path.Combine(zenohShare, "rmw_zenoh_cpp", "config", "DEFAULT_RMW_ZENOH_ROUTER_CONFIG.json5"), "{}");
            Check(ROS2ForUnity.HasUsableShareSentinel(zenohShare, "rmw_zenoh_cpp"),
                "Complete Zenoh share sentinel rejected");

            // Build-time validation must catch RMW bundled in source plugins even when StreamingAssets has Fast DDS.
            string cyclonePlugins = Path.Combine(root, "cyclone_source_plugins");
            Directory.CreateDirectory(Path.Combine(cyclonePlugins, "share", "ament_index", "resource_index", "packages"));
            Directory.CreateDirectory(Path.Combine(cyclonePlugins, "share", "ament_index", "resource_index", "rmw_typesupport"));
            File.WriteAllText(Path.Combine(cyclonePlugins, "rmw_cyclonedds_cpp.dll"), "");
            File.WriteAllText(Path.Combine(cyclonePlugins, "share", "ament_index", "resource_index", "packages", "rmw_implementation"), "ok");
            File.WriteAllText(Path.Combine(cyclonePlugins, "share", "ament_index", "resource_index", "packages", "rmw_cyclonedds_cpp"), "ok");
            File.WriteAllText(Path.Combine(cyclonePlugins, "share", "ament_index", "resource_index", "rmw_typesupport", "rmw_fastrtps_cpp"), "ok");
            File.WriteAllText(Path.Combine(cyclonePlugins, "share", "ament_index", "resource_index", "rmw_typesupport", "rmw_cyclonedds_cpp"), "ok");
            string prevRmw = Environment.GetEnvironmentVariable("RMW_IMPLEMENTATION");
            try
            {
                Environment.SetEnvironmentVariable("RMW_IMPLEMENTATION", "rmw_fastrtps_cpp");
                Check(PostInstall.CopyShareFallbackIfNeeded(cyclonePlugins, dataWithSa, nativeWithSa),
                    "Expected fallback when source deploys Cyclone DDS but StreamingAssets only has Fast DDS");
                Check(File.Exists(Path.Combine(nativeWithSa, "share", "ament_index", "resource_index", "packages", "rmw_cyclonedds_cpp")),
                    "Cyclone fallback index was not copied");
            }
            finally { Environment.SetEnvironmentVariable("RMW_IMPLEMENTATION", prevRmw); }

            // Tampered receipt entries outside share/ or traversal/linked paths must never be deleted.
            string outsideFile = Path.Combine(dataNoSa, "outside.txt");
            string siblingDll = Path.Combine(nativeNoSa, "keep_me.dll");
            string externalDir = Path.Combine(root, "external_target");
            Directory.CreateDirectory(externalDir);
            string externalFile = Path.Combine(externalDir, "secret.txt");
            string linkDir = Path.Combine(nativeNoSa, "share", "linked_sub");
            File.WriteAllText(outsideFile, "safe");
            File.WriteAllText(siblingDll, "safe");
            File.WriteAllText(externalFile, "safe");
            bool linkCreated = TryCreateDirectoryLink(linkDir, externalDir);
            File.AppendAllLines(Path.Combine(nativeNoSa, ".ros2forunity-fallback-files.txt"),
                new[] { "../outside.txt", "keep_me.dll", "share/linked_sub/secret.txt" });
            Check(PostInstall.CopyShareFallbackIfNeeded(sourcePlugins, dataNoSa, nativeNoSa),
                "Expected fallback sync with tampered receipt to succeed");
            Check(File.Exists(outsideFile) && File.Exists(siblingDll),
                "Tampered receipt deleted file outside ROS2ForUnity fallback scope");
            if (linkCreated)
            {
                Check(File.Exists(externalFile), "Fallback cleanup deleted file through symbolic link or junction");
                Directory.Delete(linkDir, false);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetDir)
    {
        if (OperatingSystem.IsWindows())
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            proc?.WaitForExit(5000);
            return proc != null && proc.ExitCode == 0;
        }
        Directory.CreateSymbolicLink(linkPath, targetDir);
        return true;
    }

#if TEST_UNITY_COMPONENT
    private static void ComponentRollsBackNativeNodeWhenClockCreationThrows()
    {
        WithComponent(component => CheckNodeRollsBackWhenClockCreationThrows(component, component.CreateNode));
    }

    private static void ComponentDetachClearsAndRejectsDeferredParticipantRemovals()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        FieldInfo pendingField = typeof(ROS2UnityComponent).GetField("pendingParticipantRemovals", flags);
        MethodInfo onDestroy = typeof(ROS2UnityComponent).GetMethod("OnDestroy", flags);
        MethodInfo retryRemovals = typeof(ROS2UnityComponent).GetMethod("RetryPendingParticipantRemovals", flags);

        // Case 1: Detach clears queued removals and subsequent DeferParticipantRemoval calls are ignored.
        var component = new ROS2UnityComponent();
        component.CreateNode("defer_clear_test");
        component.DeferParticipantRemoval(() => false);
        var pending = (List<Func<bool>>)pendingField.GetValue(component);
        Check(pending.Count == 1, "Deferred participant removal was not queued before detach");

        onDestroy.Invoke(component, null);
        Check(pending.Count == 0,
            $"TryDetachRuntimeState left {pending.Count} stale deferred participant removal(s)");

        component.DeferParticipantRemoval(() => false);
        Check(pending.Count == 0,
            "DeferParticipantRemoval accepted a new delegate after component disposal");

        // Case 2: A removal delegate returning false after the component disposes during retry is not re-queued.
        var reenqueueComponent = new ROS2UnityComponent();
        reenqueueComponent.CreateNode("defer_reenqueue_test");
        var reenqueuePending = (List<Func<bool>>)pendingField.GetValue(reenqueueComponent);
        reenqueueComponent.DeferParticipantRemoval(() =>
        {
            onDestroy.Invoke(reenqueueComponent, null);
            return false;
        });
        retryRemovals.Invoke(reenqueueComponent, null);
        Check(reenqueuePending.Count == 0,
            "RetryPendingParticipantRemovals re-enqueued a delegate after component disposal");
    }
#endif
}
