using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

// Batchmode builder for ReleaseActionPlayerProbe. Stored outside Assets/ until run.
public static class ReleaseActionPlayerBuilder
{
    public static void Build()
    {
        string buildPath = GetArg("-rvBuildPath");
        string backendName = GetArg("-rvBackend") ?? "mono";
        string targetName = GetArg("-rvTarget") ?? "windows";
        if (string.IsNullOrEmpty(buildPath))
        {
            Debug.LogError("Missing -rvBuildPath");
            EditorApplication.Exit(10);
            return;
        }
        BuildTarget buildTarget;
        if (targetName == "windows")
        {
            buildTarget = BuildTarget.StandaloneWindows64;
        }
        else if (targetName == "linux")
        {
            buildTarget = BuildTarget.StandaloneLinux64;
        }
        else
        {
            Debug.LogError("Unsupported -rvTarget: " + targetName);
            EditorApplication.Exit(10);
            return;
        }
        var backend = backendName == "il2cpp" ? ScriptingImplementation.IL2CPP : ScriptingImplementation.Mono2x;
        string scenePath = "Assets/RVActionScene-" + Guid.NewGuid().ToString("N") + ".unity";
        var prev = PlayerSettings.GetScriptingBackend(NamedBuildTarget.Standalone);
        try
        {
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, backend);
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var go = new GameObject("RV Action Probe");
            go.AddComponent<ReleaseActionPlayerProbe>();
            EditorSceneManager.SaveScene(scene, scenePath);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(buildPath)));
            BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { scenePath },
                locationPathName = buildPath,
                target = buildTarget,
                options = BuildOptions.None
            });
            Debug.Log("RV_BUILD_RESULT " + report.summary.result + " target=" + targetName + " backend=" + backendName);
            EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 11);
        }
        finally
        {
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, prev);
            AssetDatabase.DeleteAsset(scenePath);
            AssetDatabase.SaveAssets();
        }
    }

    private static string GetArg(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name) return args[i + 1];
        }
        return null;
    }
}
