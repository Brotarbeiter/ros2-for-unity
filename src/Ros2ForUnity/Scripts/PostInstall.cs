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

    private const string FallbackReceiptFileName = ".ros2forunity-fallback-files.txt";
    private static readonly StringComparison PathComparison =
        Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer =
        Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool IsSafeChildPath(string rootDir, string candidatePath)
    {
        string normalizedRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string normalizedCandidate = Path.GetFullPath(candidatePath);
        return normalizedCandidate.StartsWith(normalizedRoot, PathComparison);
    }

    private static bool IsAllowedFallbackRelativePath(string rel)
    {
        if (String.IsNullOrEmpty(rel) || Path.IsPathRooted(rel) || rel[0] == '/' || rel[0] == '\\')
        {
            return false;
        }
        string[] parts = rel.Split(new[] { '/', '\\' }, StringSplitOptions.None);
        foreach (string part in parts)
        {
            if (String.IsNullOrEmpty(part) || part == "." || part == "..")
            {
                return false;
            }
        }
        if (parts.Length == 1)
        {
            return String.Equals(parts[0], "runtime-manifest.json", PathComparison);
        }
        return String.Equals(parts[0], "share", PathComparison);
    }

    private static bool HasReparsePointInPath(string rootDir, string fullCandidatePath)
    {
        string normalizedRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string current = Path.GetFullPath(fullCandidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (!String.IsNullOrEmpty(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            if (String.Equals(current, normalizedRoot, PathComparison))
            {
                break;
            }
            current = Path.GetDirectoryName(current);
        }
        return false;
    }

    private static bool HasUsableShareForDeployedRmws(string shareDir, string sourcePluginDir)
    {
        var requiredRmws = new HashSet<string>(StringComparer.Ordinal) { "rmw_fastrtps_cpp" };
        if (Directory.Exists(sourcePluginDir))
        {
            if (File.Exists(Path.Combine(sourcePluginDir, "rmw_cyclonedds_cpp.dll"))
                || File.Exists(Path.Combine(sourcePluginDir, "librmw_cyclonedds_cpp.so")))
            {
                requiredRmws.Add("rmw_cyclonedds_cpp");
            }
            if (File.Exists(Path.Combine(sourcePluginDir, "rmw_zenoh_cpp.dll"))
                || File.Exists(Path.Combine(sourcePluginDir, "librmw_zenoh_cpp.so")))
            {
                requiredRmws.Add("rmw_zenoh_cpp");
            }
            string sourceTsDir = Path.Combine(sourcePluginDir, "share", "ament_index", "resource_index", "rmw_typesupport");
            if (Directory.Exists(sourceTsDir))
            {
                foreach (string entry in Directory.GetFiles(sourceTsDir))
                {
                    string name = Path.GetFileName(entry);
                    if (name.StartsWith("rmw_", StringComparison.Ordinal) && !name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    {
                        requiredRmws.Add(name);
                    }
                }
            }
        }
        foreach (string rmw in requiredRmws)
        {
            if (!ROS2ForUnity.HasUsableShareSentinel(shareDir, rmw))
            {
                return false;
            }
        }
        return true;
    }

    private static void CopyDirectoryExcludingMeta(string sourceDir, string destinationDir, string targetNativeDir, HashSet<string> writtenFiles)
    {
        if (HasReparsePointInPath(targetNativeDir, destinationDir))
        {
            throw new BuildFailedException("Refusing to create or write fallback share directory through symbolic link or junction: " + destinationDir);
        }
        Directory.CreateDirectory(destinationDir);
        string baseRoot = Path.GetFullPath(targetNativeDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string destFile = Path.Combine(destinationDir, Path.GetFileName(file));
            if (HasReparsePointInPath(targetNativeDir, destFile))
            {
                throw new BuildFailedException("Refusing to write fallback share file through symbolic link or junction: " + destFile);
            }
            File.Copy(file, destFile, true);
            string fullDest = Path.GetFullPath(destFile);
            if (fullDest.StartsWith(baseRoot, PathComparison))
            {
                writtenFiles.Add(fullDest.Substring(baseRoot.Length));
            }
        }
        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryExcludingMeta(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)), targetNativeDir, writtenFiles);
        }
    }

    private static void RemoveStaleFallbackFiles(string targetNativeDir, string receiptPath, HashSet<string> writtenFiles)
    {
        if (HasReparsePointInPath(targetNativeDir, receiptPath))
        {
            throw new BuildFailedException("Refusing to access fallback receipt through symbolic link or junction: " + receiptPath);
        }
        if (!File.Exists(receiptPath))
        {
            return;
        }
        string shareRoot = Path.GetFullPath(Path.Combine(targetNativeDir, "share"));
        foreach (string rawLine in File.ReadAllLines(receiptPath))
        {
            string rel = rawLine.Trim();
            if (!IsAllowedFallbackRelativePath(rel) || writtenFiles.Contains(rel))
            {
                continue;
            }
            string stalePath = Path.Combine(targetNativeDir, rel);
            if (!IsSafeChildPath(targetNativeDir, stalePath) || HasReparsePointInPath(targetNativeDir, stalePath))
            {
                continue;
            }
            if (File.Exists(stalePath))
            {
                File.Delete(stalePath);
            }
            // Prune only now-empty directories strictly inside targetNativeDir/share without crossing links.
            string dir = Path.GetDirectoryName(stalePath);
            while (!String.IsNullOrEmpty(dir)
                && IsSafeChildPath(shareRoot, dir)
                && !HasReparsePointInPath(shareRoot, dir)
                && Directory.Exists(dir)
                && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir, false);
                dir = Path.GetDirectoryName(dir);
            }
        }
    }

    internal static bool CopyShareFallbackIfNeeded(string sourcePluginDir, string dataDir, string targetNativeDir)
    {
        string streamingAssetsShare = Path.Combine(dataDir, "StreamingAssets", "Ros2ForUnity", "share");
        // Validate against every RMW bundled in sourcePluginDir rather than the Editor's RMW_IMPLEMENTATION.
        if (HasUsableShareForDeployedRmws(streamingAssetsShare, sourcePluginDir))
        {
            return false;
        }
        if (Directory.Exists(streamingAssetsShare))
        {
            Debug.LogWarning(
                "StreamingAssets share directory is incomplete; syncing fallback from plugin directory: " +
                streamingAssetsShare);
        }

        string receiptPath = Path.Combine(targetNativeDir, FallbackReceiptFileName);
        if (HasReparsePointInPath(targetNativeDir, receiptPath))
        {
            throw new BuildFailedException("Refusing to access fallback receipt through symbolic link or junction: " + receiptPath);
        }
        var writtenFiles = new HashSet<string>(PathComparer);
        bool copiedAny = false;
        string sourceShare = Path.Combine(sourcePluginDir, "share");
        if (Directory.Exists(sourceShare))
        {
            CopyDirectoryExcludingMeta(sourceShare, Path.Combine(targetNativeDir, "share"), targetNativeDir, writtenFiles);
            copiedAny = true;
        }

        string sourceManifest = Path.Combine(sourcePluginDir, "runtime-manifest.json");
        string targetManifest = Path.Combine(targetNativeDir, "runtime-manifest.json");
        if (File.Exists(sourceManifest))
        {
            Directory.CreateDirectory(targetNativeDir);
            if (HasReparsePointInPath(targetNativeDir, targetManifest))
            {
                throw new BuildFailedException("Refusing to write runtime manifest through symbolic link or junction: " + targetManifest);
            }
            File.Copy(sourceManifest, targetManifest, true);
            writtenFiles.Add("runtime-manifest.json");
            copiedAny = true;
        }

        // Remove only files recorded by the previous ROS2ForUnity fallback receipt so third-party share files survive.
        RemoveStaleFallbackFiles(targetNativeDir, receiptPath, writtenFiles);
        if (HasReparsePointInPath(targetNativeDir, receiptPath))
        {
            throw new BuildFailedException("Refusing to access fallback receipt through symbolic link or junction: " + receiptPath);
        }
        if (writtenFiles.Count > 0)
        {
            Directory.CreateDirectory(targetNativeDir);
            File.WriteAllLines(receiptPath, writtenFiles.OrderBy(p => p, PathComparer));
        }
        else if (File.Exists(receiptPath))
        {
            File.Delete(receiptPath);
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
