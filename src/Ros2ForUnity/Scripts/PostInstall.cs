// Copyright 2019-2022 Robotec.ai.
// Modifications Copyright (c) 2026 Jianbin Liu.
//
// Fork modifications:
// - Validates metadata XML before copying it into Unity Player output.
// - Copies versioned Linux native libraries that Unity's default asset pipeline skips.
// - Keeps ros2cs metadata beside platform plugin libraries after each Player build.
// - Selects the source plugin folder from the build target, so cross-platform
//   builds (Linux Player from a Windows Editor) copy the target's files, and
//   fails the build when a source file is missing or the target is not
//   StandaloneWindows64 or StandaloneLinux64.
// - Copies Plugins/<OS>/x86_64/share (excluding .meta files) and optional
//   runtime-manifest.json into the Player output only when
//   StreamingAssets/Ros2ForUnity/share is absent.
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

#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using UnityEngine;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace ROS2
{

/// <summary>
/// An internal class responsible for installing ros2-for-unity metadata files 
/// </summary>
internal class PostInstall : IPostprocessBuildWithReport
{
    // 0 = default priority; this step currently has no dependency on other post-build processors.
    public int callbackOrder { get { return 0; } }

    private static void ValidateMetadataXml(string path)
    {
        try {
            var metadata = new XmlDocument { XmlResolver = null };
            metadata.Load(path);
        } catch (Exception e) {
            throw new BuildFailedException("Cannot copy ROS2 metadata after build. Invalid XML: " + path + ". " + e.Message);
        }
    }

    internal static string TargetPluginFolder(BuildTarget target)
    {
        switch (target) {
            case BuildTarget.StandaloneWindows64:
                return "Windows";
            case BuildTarget.StandaloneLinux64:
                return "Linux";
            default:
                throw new BuildFailedException(
                    "ROS2ForUnity does not support build target " + target +
                    ". Supported targets: StandaloneWindows64, StandaloneLinux64.");
        }
    }

    private static void CopyFileReplacing(string source, string destination)
    {
        if (File.Exists(destination)) {
            File.Delete(destination);
        }
        FileUtil.CopyFileOrDirectory(source, destination);
    }

    private static void CopyDirectoryExcludingMeta(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), true);
        }
        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryExcludingMeta(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }
    }

    internal static bool CopyShareFallbackIfNeeded(string sourcePluginDir, string dataDir, string targetNativeDir)
    {
        string streamingAssetsShare = Path.Combine(dataDir, "StreamingAssets", "Ros2ForUnity", "share");
        if (ROS2ForUnity.HasUsableShareSentinel(streamingAssetsShare))
        {
            return false;
        }
        if (Directory.Exists(streamingAssetsShare))
        {
            Debug.LogWarning(
                "StreamingAssets share directory is incomplete (missing rmw_implementation index); syncing fallback from plugin directory: " +
                streamingAssetsShare);
        }

        bool copiedAny = false;
        string sourceShare = Path.Combine(sourcePluginDir, "share");
        string destinationShare = Path.Combine(targetNativeDir, "share");
        // Synchronize only ROS2ForUnity's fallback share directory so repeated builds remove stale entries.
        if (Directory.Exists(destinationShare))
        {
            Directory.Delete(destinationShare, true);
        }
        if (Directory.Exists(sourceShare))
        {
            CopyDirectoryExcludingMeta(sourceShare, destinationShare);
            copiedAny = true;
        }

        string sourceManifest = Path.Combine(sourcePluginDir, "runtime-manifest.json");
        string targetManifest = Path.Combine(targetNativeDir, "runtime-manifest.json");
        if (File.Exists(sourceManifest))
        {
            Directory.CreateDirectory(targetNativeDir);
            File.Copy(sourceManifest, targetManifest, true);
            copiedAny = true;
        }
        else if (File.Exists(targetManifest))
        {
            File.Delete(targetManifest);
        }

        return copiedAny;
    }

    /// <summary>
    /// Copies ROS 2 metadata XML and versioned native libraries to the Player output.
    /// Unity's asset pipeline does not copy these runtime support files automatically.
    /// </summary>
    public void OnPostprocessBuild(BuildReport report)
    {
        var r2fuMetadataName = "metadata_ros2_for_unity.xml";
        var r2csMetadataName = "metadata_ros2cs.xml";

        // GetPluginPath() follows the Editor's host OS; the Player needs the build target's plugin folder.
        var targetPluginFolder = TargetPluginFolder(report.summary.platform);
        var targetIsLinux = report.summary.platform == BuildTarget.StandaloneLinux64;
        var targetPluginPath = ROS2ForUnity.GetRos2ForUnityPath() + "/Plugins/" + targetPluginFolder + "/x86_64";

        // FileUtil.CopyFileOrDirectory: All file separators should be forward ones "/".
        var r2fuMeta = ROS2ForUnity.GetRos2ForUnityPath() + "/" + r2fuMetadataName;
        var r2csMeta = targetPluginPath + "/" + r2csMetadataName;
        var outputDir = Directory.GetParent(report.summary.outputPath);
        if (outputDir == null) {
            throw new InvalidOperationException(
                "Cannot copy ROS2 metadata after build. Build output has no parent directory: " +
                report.summary.outputPath);
        }
        var execFilename = Path.GetFileNameWithoutExtension(report.summary.outputPath);
        // Unity Player output layout: <ExeName>_Data/ for managed assets and <ExeName>_Data/Plugins/ for plugin libraries.
        var dataDir = outputDir + "/" + execFilename + "_Data";
        var pluginsDir = dataDir + "/Plugins";
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(pluginsDir);
        if (!File.Exists(r2fuMeta) || !File.Exists(r2csMeta)) {
            throw new BuildFailedException(
                "Cannot copy ROS2 metadata after build. Missing source: " +
                (!File.Exists(r2fuMeta) ? r2fuMeta : r2csMeta));
        }
        ValidateMetadataXml(r2fuMeta);
        ValidateMetadataXml(r2csMeta);

        CopyFileReplacing(
            r2fuMeta, dataDir + "/" + r2fuMetadataName);
        if (targetIsLinux) {
            CopyFileReplacing(
                r2csMeta, pluginsDir + "/" + r2csMetadataName);

            // Copy versioned libraries (Unity skips them)
            Regex soWithVersionReg = new Regex(@".*\.so(\.[0-9]+)+$");
            var versionedLibs = new List<String>(Directory.GetFiles(targetPluginPath))
                                    .Where(path => soWithVersionReg.IsMatch(path))
                                    .ToList();
            foreach (var libPath in versionedLibs) {
                CopyFileReplacing(
                    libPath, pluginsDir + "/" + Path.GetFileName(libPath));
            }
            CopyShareFallbackIfNeeded(targetPluginPath, dataDir, pluginsDir);
        } else {
            var windowsPluginsDir = pluginsDir + "/x86_64";
            Directory.CreateDirectory(windowsPluginsDir);
            CopyFileReplacing(
                r2csMeta, windowsPluginsDir + "/" + r2csMetadataName);
            CopyShareFallbackIfNeeded(targetPluginPath, dataDir, windowsPluginsDir);
        }
    }

}

}
#endif
