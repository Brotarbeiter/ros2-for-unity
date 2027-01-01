// Copyright 2019-2021 Robotec.ai.
// Modifications Copyright (c) 2026 Jianbin Liu.
//
// Modifications by Jianbin Liu:
// - Added Jazzy/Lyrical distro support and Lyrical ROS2CS_SPIN_FALLBACK setup.
// - Added Unicode Windows CRT and Linux libc environment writes for standalone native getenv callers.
// - Added reference-counted init/shutdown, editor shutdown hooks, and standalone runtime path probing.
// - Sealed custom native plugin registration before ros2cs initialization.
// - Registered the Windows runtime plugin directory with ros2cs before initialization.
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
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif
using System.Xml;

namespace ROS2
{

/// <summary>
/// Handles ROS2cs validation, initialization, and shutdown for R2FU.
/// Wraps reference-counted init/shutdown so multiple callers can share one ROS 2 context.
/// </summary>
internal partial class ROS2ForUnity : IDisposable
{
    private enum LifecycleState
    {
        Uninitialized,
        Initialized,
        ShuttingDown,
        ShutdownPending,
        NativeShutdownPending,
        /// <summary>Terminal native Context failure. Restart the process or reload the Editor domain before initializing again.</summary>
        ShutdownFailed
    }

    private const int ShutdownAttemptsPerBatch = 2;
    private const int NativeShutdownAttemptsPerBatch = 3;
    private const int NativeShutdownRetryDelayMilliseconds = 50;
    private const string StandaloneDistroOwnerEnvVar = "R2FU_STANDALONE_ROS_DISTRO_OWNER_PID";
    private static readonly object initMutex = new object();
    private static LifecycleState lifecycleState = LifecycleState.Uninitialized;
    private static bool shutdownCompletionInProgress = false;
    private static bool shutdownCompletionPending = false;
    private static int referenceCount = 0;
    internal sealed class ContextGeneration
    {
        internal readonly List<Exception> NodeReleaseErrors = new List<Exception>();
        internal NativeReleaseResult NativeShutdownResult = NativeReleaseResult.AlreadyReleased;
        internal Exception NativeShutdownError;
    }

    private static ContextGeneration contextGeneration = new ContextGeneration();
    internal ContextGeneration Generation { get; }
    // Prevents repeatedly prepending the plugin path across multiple ROS2ForUnity instances.
    private static bool pathConfigured = false;
    private static string ros2ForUnityAssetFolderName = "Ros2ForUnity";
    private static readonly string[] supportedVersionsOrdered = { "foxy", "galactic", "humble", "jazzy", "lyrical", "rolling" };
    private static readonly HashSet<string> supportedVersions = new HashSet<string>(supportedVersionsOrdered);
    private static readonly string supportedVersionsString = String.Join(", ", supportedVersionsOrdered);
    // PublicationOnly avoids caching transient off-main-thread Unity API exceptions before prewarm runs.
    private static readonly Lazy<string> ros2ForUnityPath =
        new Lazy<string>(ComputeRos2ForUnityPath, LazyThreadSafetyMode.PublicationOnly);
    private static readonly Lazy<string> pluginPath =
        new Lazy<string>(ComputePluginPath, LazyThreadSafetyMode.PublicationOnly);
    // Kept as a field so the exact delegate instance can be unregistered during shutdown.
    private static ConsoleCancelEventHandler consoleCancelHandler;
    private const string Ros2csSpinFallbackEnvVar = "ROS2CS_SPIN_FALLBACK";

    // Windows standalone ROS 2 libraries read getenv() through UCRT, so mirror managed env writes there.
    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int _wputenv_s(string name, string value);

    // Linux native ROS 2 libraries read getenv() through glibc, so mirror managed env writes there too.
    [DllImport("libc.so.6", EntryPoint = "setenv", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern int LinuxSetEnv(string name, string value, int overwrite);

    [DllImport("libc.so.6", EntryPoint = "unsetenv", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern int LinuxUnsetEnv(string name);

#if UNITY_EDITOR
    // Unity editor domain reloads can construct this class repeatedly; avoid duplicate global handlers.
    private static bool editorHandlersRegistered = false;
#endif
    // Metadata files are local package files; disable external XML resolution defensively.
    private XmlDocument ros2csMetadata = new XmlDocument { XmlResolver = null };
    private XmlDocument ros2ForUnityMetadata = new XmlDocument { XmlResolver = null };
    private bool ownsReference = false;

    /// <summary>
    /// Runtime platform families supported by this Unity package.
    /// </summary>
    public enum Platform
    {
        Windows,
        Linux
    }

    /// <summary>
    /// Returns the supported platform family for the current Unity runtime.
    /// </summary>
    public static Platform GetOS()
    {
        if (Application.platform == RuntimePlatform.LinuxEditor || Application.platform == RuntimePlatform.LinuxPlayer)
        {
            return Platform.Linux;
        }
        else if (Application.platform == RuntimePlatform.WindowsEditor || Application.platform == RuntimePlatform.WindowsPlayer)
        {
            return Platform.Windows;
        }
        throw new System.NotSupportedException("Only Linux and Windows are supported");
    }

    private static bool InEditor() {
        return Application.isEditor;
    }

    private static string GetOSName()
    {
        switch (GetOS())
        {
            case Platform.Linux:
                return "Linux";
            case Platform.Windows:
                return "Windows";
            default:
                throw new System.NotSupportedException("Only Linux and Windows are supported");
        }
    }

    private static string GetEnvPathVariableName()
    {
      string envVariable = "LD_LIBRARY_PATH";
      if (GetOS() == Platform.Windows)
      {
          envVariable = "PATH";
      }
      return envVariable;
    }

    private static string GetEnvPathVariableValue()
    {
        return Environment.GetEnvironmentVariable(GetEnvPathVariableName());
    }

    internal static void SetProcessEnvironmentVariable(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        if (GetOS() == Platform.Windows)
        {
            // ROS 2 Windows binaries use the dynamic UCRT, so update the CRT environment
            // as well as the managed process environment for native getenv callers.
            int result = _wputenv_s(name, value);
            if (result != 0)
            {
                throw new InvalidOperationException(
                    "Failed to set Windows CRT environment variable '" + name + "' (ucrtbase _wputenv_s returned " + result + ")");
            }
        }
        else if (GetOS() == Platform.Linux)
        {
            int result = value == null ? LinuxUnsetEnv(name) : LinuxSetEnv(name, value, 1);
            if (result != 0)
            {
                int errno = Marshal.GetLastWin32Error();
                throw new InvalidOperationException(
                    "Failed to set Linux libc environment variable '" + name + "' (errno=" + errno + ")");
            }
        }
    }

    /// <summary>
    /// Returns the root Ros2ForUnity asset path for the current Editor or Player layout.
    /// </summary>
    public static string GetRos2ForUnityPath()
    {
        return ros2ForUnityPath.Value;
    }

    internal static void PrewarmUnityMainThreadPaths()
    {
        _ = ros2ForUnityPath.Value;
        _ = pluginPath.Value;
    }

    private static string ComputeRos2ForUnityPath()
    {
        char separator = Path.DirectorySeparatorChar;
        string appDataPath = Application.dataPath;
        string path = appDataPath;

        if (InEditor()) {
            path += separator + ros2ForUnityAssetFolderName;
        }
        return path;
    }

    /// <summary>
    /// Returns the platform-specific plugin path that contains native ROS 2 libraries.
    /// </summary>
    public static string GetPluginPath()
    {
        return pluginPath.Value;
    }

    private static string ComputePluginPath()
    {
        char separator = Path.DirectorySeparatorChar;
        string ros2ForUnityPath = GetRos2ForUnityPath();
        string path = ros2ForUnityPath;

        // Editor: Assets/Ros2ForUnity/Plugins/<OS>/x86_64
        // Windows Player: <App>_Data/Plugins/x86_64
        // Linux Player: <App>_Data/Plugins

        path += separator + "Plugins";

        if (InEditor()) {
            path += separator + GetOSName();
        }

        if (InEditor() || GetOS() == Platform.Windows)
        {
           path += separator + "x86_64";
        }

        if (GetOS() == Platform.Windows)
        {
           path = path.Replace("/", "\\");
        }

        return path;
    }

    /// <summary>
    /// Acquires a context reference and invokes registration while holding the lifecycle admission lock.
    /// </summary>
    internal static ROS2ForUnity AcquireContextOwner(Action<ROS2ForUnity> onAcquired)
    {
        lock (initMutex)
        {
            ROS2ForUnity instance = new ROS2ForUnity();
            onAcquired(instance);
            return instance;
        }
    }

    /// <summary>
    /// Creates or shares the process-wide ROS2cs context and configures runtime paths.
    /// </summary>
    internal ROS2ForUnity()
    {
        lock (initMutex)
        {
            if (lifecycleState == LifecycleState.ShuttingDown
                || lifecycleState == LifecycleState.ShutdownPending
                || lifecycleState == LifecycleState.NativeShutdownPending)
            {
                throw new InvalidOperationException("Ros2 For Unity is shutting down and cannot create a new context reference.");
            }

            if (lifecycleState == LifecycleState.ShutdownFailed)
            {
                throw new InvalidOperationException("Ros2 For Unity shutdown failed and cannot create a new context reference.");
            }

            if (lifecycleState == LifecycleState.Initialized)
            {
                Generation = contextGeneration;
                referenceCount++;
                ownsReference = true;
                return;
            }

            // Load metadata
            LoadMetadata();
            string currentRos2Version = GetROSVersion();
            string standalone = IsStandalone() ? "standalone" : "non-standalone";

            // Self checks
            CheckROSSupport(currentRos2Version);
            CheckIntegrity();
            bool standaloneBuild = IsStandalone();
            WarnIfLyricalSpinFallbackUnset(currentRos2Version, standaloneBuild);

            // Library loading
            if (standaloneBuild)
            {
                // For standalone, currentRos2Version comes from metadata, not ROS_DISTRO.
                // SetStandaloneRosDistro must stay after CheckROSSupport/CheckIntegrity.
                SetStandaloneRosDistro(currentRos2Version);
                SetStandaloneRos2csSpinFallback(currentRos2Version);
                SetStandalonePrefixPath();
                SetStandaloneRmwImplementation();
                SetStandaloneRcutilsConsoleMode();
            }
            if (GetOS() == Platform.Windows) {
                // Windows version can run standalone, modifies PATH to ensure all plugins visibility.
                if (!pathConfigured)
                {
                    // pathConfigured is intentionally not reset on shutdown; the process PATH
                    // persists across Play/Stop when Unity domain reload is disabled.
                    SetEnvPathVariable();
                }
                Ros2ForUnityNativePluginBootstrap.RegisterRuntimePluginDirectory();
            } else {
                // For foxy, it is necessary to use modified version of librcpputils to resolve custom msgs packages.
                ROS2.GlobalVariables.absolutePath = GetPluginPath() + "/";
                if (currentRos2Version == "foxy") {
                    ROS2.GlobalVariables.preloadLibrary = true;
                    ROS2.GlobalVariables.preloadLibraryName = "librcpputils.so";
                }
            }

            // Initialize
            ConnectLoggers();
            Ros2ForUnityNativePluginBootstrap.SealNativeLibraryRegistration();
            // Each attempt gets its own generation, so a failed Init never records its rollback in the previous one.
            contextGeneration = new ContextGeneration();
            try
            {
                Ros2cs.Init();
                RegisterCtrlCHandler();

                string rmwImpl = Ros2cs.GetRMWImplementation();

                Debug.Log("ROS2 version: " + currentRos2Version + ". Build type: " + standalone + ". RMW: " + rmwImpl);

#if UNITY_EDITOR
                RegisterEditorHandlers();
#endif
                Generation = contextGeneration;
                lifecycleState = LifecycleState.Initialized;
                referenceCount = 1;
                ownsReference = true;
            }
            catch
            {
                // A failed Ros2cs.Init can still own the native context while its rollback is pending, so the
                // native result decides the state: released ends Uninitialized, retryable stays
                // NativeShutdownPending with registration sealed, terminal ends ShutdownFailed.
                CompleteNativeShutdownLocked();
                throw;
            }
        }
    }

    private static void ThrowIfUninitialized(string callContext)
    {
        if (lifecycleState != LifecycleState.Initialized)
        {
            throw new InvalidOperationException("Ros2 For Unity is not initialized, can't " + callContext);
        }
    }

    /// <summary>
    /// Check if ROS2 module is properly initialized and no shutdown was called yet
    /// </summary>
    /// <returns>The state of ROS2 module. Should be checked before attempting to create or use pubs/subs</returns>
    public bool Ok()
    {
        lock (initMutex)
        {
            if (lifecycleState != LifecycleState.Initialized)
            {
                return false;
            }
            return Ros2cs.Ok();
        }
    }

    /// <summary>
    /// Releases this instance's reference to the shared ROS2cs context and shuts it down when last owner exits.
    /// </summary>
    internal void DestroyROS2ForUnity()
    {
        bool shouldNotify = false;
        lock (initMutex)
        {
            if (!ownsReference)
            {
                return;
            }

            ownsReference = false;
            if (referenceCount > 0)
            {
                referenceCount--;
            }

            if (lifecycleState == LifecycleState.ShuttingDown
                || lifecycleState == LifecycleState.ShutdownPending)
            {
                shouldNotify = true;
            }
            else if (referenceCount == 0)
            {
                shouldNotify = TryBeginShutdownLocked();
            }
        }

        if (shouldNotify)
        {
            RetryPendingShutdown();
        }
    }

    /// <summary>
    /// Releases this instance's shared ROS2cs context reference.
    /// </summary>
    public void Dispose()
    {
        DestroyROS2ForUnity();
        GC.SuppressFinalize(this);
    }

}

}  // namespace ROS2
