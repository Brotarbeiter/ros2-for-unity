using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using ROS2;
using UnityEditor;
using UnityEngine.TestTools;

// Release domain-reload probe stored outside Assets/ so ordinary EditMode runs exclude it.
// Each phase waits for an out-of-process rclpy observer to confirm ROS graph state via signal
// files in R2FU_F12_SIGNAL_DIR, avoiding timing-dependent assertions.
public class B6CrossProcessReloadProbe
{
    private const string Topic = "/r2fu_reload_graph_topic";

    [UnityTest]
    public IEnumerator ReloadWithLiveContextIsCleanAcrossProcesses()
    {
        Assert.That(SignalDir(), Is.Not.Null.And.Not.Empty, "R2FU_F12_SIGNAL_DIR is not set");
        var live = new ROS2UnityCore();
        bool pre;
        try
        {
            Assert.That(live.Ok(), Is.True);
            live.CreateNode("r2fu_reload_graph").CreatePublisher<std_msgs.msg.String>(Topic);
            live.CreateNode("r2fu_reload_graph_control").CreatePublisher<std_msgs.msg.String>(Topic);
            Signal("pre_ready");
            pre = WaitFor("observer_saw_pre", 60);
        }
        catch
        {
            live.DestroyNow();
            throw;
        }
        if (!pre)
        {
            live.DestroyNow();
            Assert.Fail("observer did not see both pre-reload publishers");
        }
        // Trigger domain reload while the ROS context is still live.
        Signal("reloading");
        EditorUtility.RequestScriptReload();
        yield return new WaitForDomainReload();

        Signal("reloaded");
        Assert.That(WaitFor("observer_saw_zero", 60), Is.True, "pre-reload endpoints were still visible after the reload");
        var after = new ROS2UnityCore();
        try
        {
            Assert.That(after.Ok(), Is.True);
            ROS2Node node = after.CreateNode("r2fu_reload_graph");
            using (node.CreatePublisher<std_msgs.msg.String>(Topic))
            {
                Signal("post_ready");
                Assert.That(WaitFor("observer_saw_post", 60), Is.True, "observer did not confirm exactly one publisher after the reload");
                Assert.That(File.Exists(Path.Combine(SignalDir(), "observer_saw_extra")), Is.False, "observer saw a leftover publisher");
            }
        }
        finally
        {
            after.DestroyNow();
        }
        Signal("done");
    }

    private static string SignalDir()
    {
        return Environment.GetEnvironmentVariable("R2FU_F12_SIGNAL_DIR");
    }

    private static void Signal(string name)
    {
        File.WriteAllText(Path.Combine(SignalDir(), name), DateTime.UtcNow.ToString("o"));
        UnityEngine.Debug.Log("R2FU_F12_SIGNAL " + name);
    }

    private static bool WaitFor(string name, int seconds)
    {
        var watch = Stopwatch.StartNew();
        string path = Path.Combine(SignalDir(), name);
        while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            if (File.Exists(path))
            {
                return true;
            }
            System.Threading.Thread.Sleep(50);
        }
        return false;
    }
}
