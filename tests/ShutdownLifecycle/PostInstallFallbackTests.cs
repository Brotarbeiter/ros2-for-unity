using System;
using System.IO;
using ROS2;

internal static partial class Program
{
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
            Check(!ROS2ForUnity.HasUsableShareSentinel(zenohShare, "rmw_zenoh_cpp"),
                "Zenoh share missing packages/rmw_zenoh_cpp index accepted");
            File.WriteAllText(Path.Combine(zenohShare, "ament_index", "resource_index", "packages", "rmw_zenoh_cpp"), "ok");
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
            CheckReceiptSymlinkOrJunctionRejected(sourcePlugins, dataNoSa, root);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    private static void CheckReceiptSymlinkOrJunctionRejected(string sourcePlugins, string dataDir, string root)
    {
        string targetFile = Path.Combine(root, "receipt_target.txt");
        File.WriteAllText(targetFile, "untouched");
        string symNative = Path.Combine(root, "sym_receipt_plugins");
        Directory.CreateDirectory(symNative);
        string receiptPath = Path.Combine(symNative, ".ros2forunity-fallback-files.txt");
        bool fileLinkCreated = false;
        try { File.CreateSymbolicLink(receiptPath, targetFile); fileLinkCreated = true; }
        catch (IOException) when (OperatingSystem.IsWindows()) { }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { }
        if (fileLinkCreated)
        {
            ExpectBuildFailed(() => PostInstall.CopyShareFallbackIfNeeded(sourcePlugins, dataDir, symNative),
                "Symlinked fallback receipt was not rejected");
            Check(File.ReadAllText(targetFile) == "untouched", "Symlinked fallback receipt target was modified");
        }
        string linkedNative = Path.Combine(root, "linked_native_plugins");
        string realNative = Path.Combine(root, "real_native_plugins");
        Directory.CreateDirectory(realNative);
        if (TryCreateDirectoryLink(linkedNative, realNative))
        {
            try
            {
                ExpectBuildFailed(() => PostInstall.CopyShareFallbackIfNeeded(sourcePlugins, dataDir, linkedNative),
                    "Junction/symlink native directory was not rejected for fallback receipt");
            }
            finally { Directory.Delete(linkedNative, false); }
        }
    }

    private static void ExpectBuildFailed(Action action, string message)
    {
        try { action(); }
        catch (UnityEditor.Build.BuildFailedException) { return; }
        throw new InvalidOperationException(message);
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

}
