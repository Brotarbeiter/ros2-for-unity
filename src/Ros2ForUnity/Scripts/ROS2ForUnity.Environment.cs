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

using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif
using System.Xml;

namespace ROS2
{

internal partial class ROS2ForUnity
{
    /// <summary>
    /// Function responsible for setting up of environment paths for standalone builds
    /// </summary>
    /// <remarks>
    /// Note that on Linux, LD_LIBRARY_PATH as used for dlopen() is determined on process start and this change won't
    /// affect it. Ros2 looks for rmw implementation based on this variable (independently) and the change
    /// is effective for this process, however rmw implementation's dependencies itself are loaded by dynamic linker
    /// anyway so setting it for Linux is pointless.
    /// </remarks>
    private static void SetEnvPathVariable()
    {
        string currentPath = GetEnvPathVariableValue();
        string pluginPath = GetPluginPath();

        char envPathSep = ':';
        if (GetOS() == Platform.Windows)
        {
            envPathSep = ';';
        }

        if (String.IsNullOrEmpty(currentPath))
        {
            SetProcessEnvironmentVariable(GetEnvPathVariableName(), pluginPath);
            pathConfigured = true;
            return;
        }

        StringComparison comparison = GetOS() == Platform.Windows
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (string entry in currentPath.Split(envPathSep))
        {
            if (String.Equals(entry.Trim(), pluginPath, comparison))
            {
                pathConfigured = true;
                return;
            }
        }

        SetProcessEnvironmentVariable(GetEnvPathVariableName(), pluginPath + envPathSep + currentPath);
        pathConfigured = true;
    }

    private static bool IsSafeRmwPackageName(string name)
    {
        if (String.IsNullOrEmpty(name)) return false;
        foreach (char ch in name)
        {
            if (!((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_'))
                return false;
        }
        return true;
    }

    internal static bool HasUsableShareSentinel(string shareDir, string rmwImplementation = null)
    {
        if (String.IsNullOrEmpty(shareDir)
            || !File.Exists(Path.Combine(shareDir, "ament_index", "resource_index", "packages", "rmw_implementation")))
            return false;
        string rmw = String.IsNullOrWhiteSpace(rmwImplementation)
            ? Environment.GetEnvironmentVariable("RMW_IMPLEMENTATION")
            : rmwImplementation;
        rmw = String.IsNullOrWhiteSpace(rmw) ? "rmw_fastrtps_cpp" : rmw.Trim();
        if (!IsSafeRmwPackageName(rmw)
            || !File.Exists(Path.Combine(shareDir, "ament_index", "resource_index", "rmw_typesupport", rmw)))
            return false;
        if (String.Equals(rmw, "rmw_cyclonedds_cpp", StringComparison.Ordinal)
            && !File.Exists(Path.Combine(shareDir, "ament_index", "resource_index", "packages", "rmw_cyclonedds_cpp")))
            return false;
        return !String.Equals(rmw, "rmw_zenoh_cpp", StringComparison.Ordinal)
            || (File.Exists(Path.Combine(shareDir, "ament_index", "resource_index", "packages", "rmw_zenoh_cpp"))
                && File.Exists(Path.Combine(shareDir, "rmw_zenoh_cpp", "config", "DEFAULT_RMW_ZENOH_SESSION_CONFIG.json5"))
                && File.Exists(Path.Combine(shareDir, "rmw_zenoh_cpp", "config", "DEFAULT_RMW_ZENOH_ROUTER_CONFIG.json5")));
    }

    private static void SetStandalonePrefixPath()
    {
        string prefixPath = GetRos2ForUnityPath();
        string prefixSource = "asset root";
        string streamingAssetsPrefixPath = Path.Combine(Application.streamingAssetsPath, ros2ForUnityAssetFolderName);
        string streamingAssetsShare = Path.Combine(streamingAssetsPrefixPath, "share");
        string pluginPrefixPath = GetPluginPath();
        string pluginShare = Path.Combine(pluginPrefixPath, "share");
        // 1. StreamingAssets: preferred when complete (contains the rmw_implementation ament index).
        if (HasUsableShareSentinel(streamingAssetsShare))
        {
            prefixPath = streamingAssetsPrefixPath;
            prefixSource = "StreamingAssets";
        }
        // 2. Plugins dir: fallback layout populated by PostInstall or compact standalone bundles.
        else if (HasUsableShareSentinel(pluginShare))
        {
            if (Directory.Exists(streamingAssetsShare))
            {
                Debug.LogWarning("StreamingAssets share directory is incomplete (missing rmw_implementation index); falling back to plugin directory: " + streamingAssetsShare);
            }
            prefixPath = pluginPrefixPath;
            prefixSource = "plugin directory";
        }
        else if (Directory.Exists(streamingAssetsShare))
        {
            Debug.LogWarning("StreamingAssets share directory is missing rmw_implementation index: " + streamingAssetsShare);
            prefixPath = streamingAssetsPrefixPath;
            prefixSource = "StreamingAssets (incomplete)";
        }
        else if (Directory.Exists(pluginShare))
        {
            Debug.LogWarning("Plugin share directory is missing rmw_implementation index: " + pluginShare);
            prefixPath = pluginPrefixPath;
            prefixSource = "plugin directory (incomplete)";
        }
        // 3. Asset root: Editor or non-standalone fallback.
        else if (!Directory.Exists(Path.Combine(prefixPath, "share")))
        {
            Debug.LogWarning("Standalone AMENT_PREFIX_PATH fallback has no share directory: " + prefixPath);
        }
        string currentPrefixPath = Environment.GetEnvironmentVariable("AMENT_PREFIX_PATH");
        char envPathSep = GetOS() == Platform.Windows ? ';' : ':';

        if (String.IsNullOrEmpty(currentPrefixPath))
        {
            SetProcessEnvironmentVariable("AMENT_PREFIX_PATH", prefixPath);
            Debug.Log("AMENT_PREFIX_PATH set to: " + prefixPath + " (source: " + prefixSource + ")");
            return;
        }

        StringComparison comparison = GetOS() == Platform.Windows
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (string entry in currentPrefixPath.Split(envPathSep))
        {
            if (String.Equals(entry.Trim(), prefixPath, comparison))
            {
                Debug.Log("AMENT_PREFIX_PATH already contains: " + prefixPath + " (source: " + prefixSource + ")");
                return;
            }
        }

        SetProcessEnvironmentVariable("AMENT_PREFIX_PATH", prefixPath + envPathSep + currentPrefixPath);
        Debug.Log("AMENT_PREFIX_PATH prepended with: " + prefixPath + " (source: " + prefixSource + ")");
    }

    private static void SetStandaloneRmwImplementation()
    {
        if (String.IsNullOrEmpty(Environment.GetEnvironmentVariable("RMW_IMPLEMENTATION")))
        {
            // Fast-RTPS is the bundled standalone RMW; callers may override before ROS2ForUnity initializes.
            SetProcessEnvironmentVariable("RMW_IMPLEMENTATION", "rmw_fastrtps_cpp");
        }
    }

    private static void SetStandaloneRosDistro(string ros2Codename)
    {
        if (String.IsNullOrEmpty(Environment.GetEnvironmentVariable("ROS_DISTRO")))
        {
            SetProcessEnvironmentVariable("ROS_DISTRO", ros2Codename);
            Environment.SetEnvironmentVariable(StandaloneDistroOwnerEnvVar, GetCurrentProcessId());
        }
    }

    private static string GetCurrentProcessId()
    {
        using (var process = System.Diagnostics.Process.GetCurrentProcess())
        {
            return process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static void SetStandaloneRos2csSpinFallback(string ros2Codename)
    {
        if (!String.Equals(ros2Codename, "lyrical", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (String.IsNullOrEmpty(Environment.GetEnvironmentVariable(Ros2csSpinFallbackEnvVar)))
        {
            // "direct" tells ros2cs to avoid the wait-set executor path. Lyrical preview needs it
            // because repeated rcl_wait/context cycling has shown instability in standalone players.
            SetProcessEnvironmentVariable(Ros2csSpinFallbackEnvVar, "direct");
            Debug.Log("ROS2CS spin fallback enabled for Lyrical standalone runtime.");
        }
    }

    private static void WarnIfLyricalSpinFallbackUnset(string ros2Codename, bool standalone)
    {
        if (standalone || !String.Equals(ros2Codename, "lyrical", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (String.IsNullOrEmpty(Environment.GetEnvironmentVariable(Ros2csSpinFallbackEnvVar)))
        {
            Debug.LogWarning("Lyrical detected in non-standalone mode. Set " + Ros2csSpinFallbackEnvVar + "=direct before launching Unity.");
        }
    }

    private static void SetStandaloneRcutilsConsoleMode()
    {
        if (String.IsNullOrEmpty(Environment.GetEnvironmentVariable("RCUTILS_COLORIZED_OUTPUT")))
        {
            // Disable ANSI color codes; Windows Player consoles can render them as raw escape sequences.
            SetProcessEnvironmentVariable("RCUTILS_COLORIZED_OUTPUT", "0");
        }
    }

    /// <summary>
    /// Returns whether the package metadata describes a standalone build with bundled ROS 2 libraries.
    /// </summary>
    public bool IsStandalone()
    {
        return ParseMetadataBool(GetMetadataValue(ros2csMetadata, "/ros2cs/standalone"), "/ros2cs/standalone");
    }

    /// <summary>
    /// Returns the effective ROS 2 distro, preferring a sourced environment over packaged metadata.
    /// </summary>
    public string GetROSVersion()
    {
        string ros2SourcedCodename = GetROSVersionSourced();
        string ros2FromRos4UMetadata = GetMetadataValue(ros2ForUnityMetadata, "/ros2_for_unity/ros2");

        //  Sourced ROS2 libs takes priority
        if (string.IsNullOrEmpty(ros2SourcedCodename)) {
            return ros2FromRos4UMetadata;
        }

        return ros2SourcedCodename;
    }

    /// <summary>
    /// Checks if both ros2cs and ros2-for-unity were build for the same ros version as well as
    /// the current sourced ros version matches ros2cs binaries.
    /// </summary>
    public void CheckIntegrity()
    {
        string ros2SourcedCodename = GetROSVersionSourced();
        string ros2FromRos2csMetadata = GetMetadataValue(ros2csMetadata, "/ros2cs/ros2");
        string ros2FromRos4UMetadata = GetMetadataValue(ros2ForUnityMetadata, "/ros2_for_unity/ros2");

        if (ros2FromRos4UMetadata != ros2FromRos2csMetadata) {
            string errMessage =
                "ROS2 versions in 'ros2cs' and 'ros2-for-unity' metadata files are not the same. " +
                "This is caused by mixing versions/builds.";
            FailIntegrity(errMessage);
        }

        if(!IsStandalone() && ros2SourcedCodename != ros2FromRos2csMetadata) {
            string errMessage =
                "ROS2 version in 'ros2cs' metadata doesn't match currently sourced version. " +
                "This is caused by mixing versions/builds.";
            FailIntegrity(errMessage);
        }

        if (IsStandalone() && !string.IsNullOrEmpty(ros2SourcedCodename)
            && (ros2SourcedCodename != ros2FromRos4UMetadata
                || Environment.GetEnvironmentVariable(StandaloneDistroOwnerEnvVar) != GetCurrentProcessId()))
        {
            string errMessage = "You should not source ROS2 in 'ros2-for-unity' standalone build.";
            FailIntegrity(errMessage);
        }

        try
        {
            ValidateProcessArchitecture(ros2FromRos2csMetadata, IsStandalone(), RuntimeInformation.ProcessArchitecture);
        }
        catch (PlatformNotSupportedException e)
        {
            Debug.LogError(e.Message);
#if UNITY_EDITOR
            EditorApplication.isPlaying = false;
#else
            const int ROS_UNSUPPORTED_ARCH_ERROR_CODE = 36;
            Application.Quit(ROS_UNSUPPORTED_ARCH_ERROR_CODE);
#endif
            throw;
        }
    }

    internal static void ValidateProcessArchitecture(string ros2Codename, bool isStandalone, Architecture architecture)
    {
        if ((isStandalone || String.Equals(ros2Codename, "lyrical", StringComparison.OrdinalIgnoreCase))
            && architecture != Architecture.X64)
        {
            throw new PlatformNotSupportedException(
                "ROS 2 native runtime binaries for '" + ros2Codename +
                "' require an x86_64 process (detected architecture: " + architecture + ").");
        }
    }

    private static void FailIntegrity(string errMessage)
    {
        Debug.LogError(errMessage);
#if UNITY_EDITOR
        EditorApplication.isPlaying = false;
        throw new InvalidOperationException(errMessage);
#else
        const int ROS_METADATA_MISMATCH_ERROR_CODE = 35;
        Application.Quit(ROS_METADATA_MISMATCH_ERROR_CODE);
        throw new InvalidOperationException(errMessage);
#endif
    }

    /// <summary>
    /// Returns the sourced ROS_DISTRO value, or null when Unity was launched without a sourced ROS 2 environment.
    /// </summary>
    public string GetROSVersionSourced()
    {
        return Environment.GetEnvironmentVariable("ROS_DISTRO");
    }

    /// <summary>
    /// Check if the ros version is supported, only applicable to non-standalone plugin versions
    /// (i. e. without ros2 libraries included in the plugin).
    /// </summary>
    private void CheckROSSupport(string ros2Codename)
    {
        if (string.IsNullOrEmpty(ros2Codename))
        {
            string errMessage = "No ROS environment sourced. You need to source your ROS2 " + supportedVersionsString
              + " environment before launching Unity (ROS_DISTRO env variable not found)";
            Debug.LogError(errMessage);
#if UNITY_EDITOR
            EditorApplication.isPlaying = false;
            throw new System.InvalidOperationException(errMessage);
#else
            const int ROS_NOT_SOURCED_ERROR_CODE = 33;
            Application.Quit(ROS_NOT_SOURCED_ERROR_CODE);
            throw new System.InvalidOperationException(errMessage);
#endif
        }

        if (!supportedVersions.Contains(ros2Codename))
        {
            string errMessage = "Currently sourced ROS version differs from supported one. Sourced: " + ros2Codename
              + ", supported: " + supportedVersionsString + ".";
            Debug.LogError(errMessage);
#if UNITY_EDITOR
            EditorApplication.isPlaying = false;
            throw new System.NotSupportedException(errMessage);
#else
            const int ROS_BAD_VERSION_CODE = 34;
            Application.Quit(ROS_BAD_VERSION_CODE);
            throw new System.NotSupportedException(errMessage);
#endif
        } else if (ros2Codename.Equals("foxy") || ros2Codename.Equals("galactic")) {
            Debug.LogWarning("You are using ROS2 " + ros2Codename + ", which has reached end of life.");
        } else if (ros2Codename.Equals("rolling") ) {
            Debug.LogWarning("You are using ROS2 rolling version. Bleeding edge version might not work correctly.");
        }
    }

    private void RegisterCtrlCHandler()
    {
#if ENABLE_MONO
        // Il2CPP build does not support Console.CancelKeyPress currently
        if (consoleCancelHandler == null)
        {
            consoleCancelHandler = (sender, eventArgs) => {
                eventArgs.Cancel = true;
                ShutdownShared();
            };
            Console.CancelKeyPress += consoleCancelHandler;
        }
#endif
    }

    private void ConnectLoggers()
    {
        Ros2csLogger.setCallback(LogLevel.ERROR, Debug.LogError);
        Ros2csLogger.setCallback(LogLevel.WARNING, Debug.LogWarning);
        Ros2csLogger.setCallback(LogLevel.INFO, Debug.Log);
        Ros2csLogger.setCallback(LogLevel.DEBUG, Debug.Log);
        Ros2csLogger.LogLevel = LogLevel.WARNING;
    }

    private string GetMetadataValue(XmlDocument doc, string valuePath)
    {
        if (doc.DocumentElement == null)
        {
            throw new InvalidOperationException("Metadata document is empty while reading " + valuePath);
        }

        XmlNode node = doc.DocumentElement.SelectSingleNode(valuePath);
        if (node == null || node.InnerText == null)
        {
            throw new InvalidOperationException("Metadata value missing: " + valuePath);
        }

        return node.InnerText;
    }

    private bool ParseMetadataBool(string value, string valuePath)
    {
        string normalized = value.Trim();
        if (normalized == "1")
        {
            return true;
        }
        if (normalized == "0")
        {
            return false;
        }
        if (bool.TryParse(normalized, out bool parsed))
        {
            return parsed;
        }

        throw new InvalidOperationException("Metadata value is not a boolean: " + valuePath + " = " + value);
    }

    private void LoadMetadata()
    {
        char separator = Path.DirectorySeparatorChar;
        try
        {
            string ros2csMetadataPath = GetPluginPath() + separator + "metadata_ros2cs.xml";
            string ros2ForUnityMetadataPath = GetRos2ForUnityPath() + separator + "metadata_ros2_for_unity.xml";
            ros2csMetadata.Load(ros2csMetadataPath);
            ros2ForUnityMetadata.Load(ros2ForUnityMetadataPath);
        }
        catch (System.IO.FileNotFoundException e)
        {
#if UNITY_EDITOR
            var errMessage = "Could not find metadata files: " + e.Message;
            EditorApplication.isPlaying = false;
            throw new System.IO.FileNotFoundException(errMessage, e);
#else
            const int NO_METADATA = 1;
            Application.Quit(NO_METADATA);
            throw;
#endif
        }
        catch (XmlException e)
        {
            string errMessage = "Could not parse ros2-for-unity metadata: " + e.Message;
#if UNITY_EDITOR
            EditorApplication.isPlaying = false;
#else
            const int BAD_METADATA = 2;
            Application.Quit(BAD_METADATA);
#endif
            throw new InvalidOperationException(errMessage, e);
        }
    }

}

}  // namespace ROS2
