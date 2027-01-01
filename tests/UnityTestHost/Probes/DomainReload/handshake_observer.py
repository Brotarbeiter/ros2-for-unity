"""Out-of-process rclpy observer for the F-12 domain-reload probe.

Phases, driven by signal files written by B6CrossProcessReloadProbe:
  pre_ready  -> wait for the two pre-reload publishers and record their endpoint GIDs,
                write observer_saw_pre
  reloaded   -> require 0 publishers and no r2fu_reload_graph* nodes continuously for 1.5 s,
                write observer_saw_zero
  post_ready -> require exactly one publisher with a new endpoint GID (none from pre_gids)
                continuously for 3 s, write observer_saw_post; any extra publisher or
                reappearing pre-reload GID writes observer_saw_extra
Every graph change is logged with a monotonic timestamp.
"""
import json
import os
import sys
import time

import rclpy

ZERO_STABLE_SECONDS = 1.5
POST_STABLE_SECONDS = 3.0

topic, signal_dir, out_path = sys.argv[1], sys.argv[2], sys.argv[3]
rclpy.init()
node = rclpy.create_node("r2fu_b6_graph_observer")
start = time.monotonic()
events, phases = [], {}
last = None


def has(name):
    return os.path.exists(os.path.join(signal_dir, name))


def signal(name):
    with open(os.path.join(signal_dir, name), "w", encoding="utf-8") as f:
        f.write(str(round(time.monotonic() - start, 2)))
    phases[name] = round(time.monotonic() - start, 2)
    print(f"t={phases[name]:7.2f} SIGNAL {name}", flush=True)


def sample():
    global last
    rclpy.spin_once(node, timeout_sec=0.0)
    pubs = sorted(
        (i.node_namespace.rstrip("/") + "/" + i.node_name, "".join("%02x" % b for b in i.endpoint_gid))
        for i in node.get_publishers_info_by_topic(topic)
    )
    nodes = sorted(
        ns.rstrip("/") + "/" + n
        for n, ns in node.get_node_names_and_namespaces()
        if n.startswith("r2fu_reload_graph")
    )
    if (pubs, nodes) != last:
        t = round(time.monotonic() - start, 2)
        events.append({"t": t, "publishers": pubs, "nodes": nodes})
        print(f"t={t:7.2f} publishers={len(pubs)} {[p[0] for p in pubs]} nodes={nodes}", flush=True)
        last = (pubs, nodes)
    return pubs, nodes


with open(os.path.join(signal_dir, "observer_ready"), "w", encoding="utf-8") as f:
    f.write("ready")
stage = "pre"
pre_gids = set()
post_gids = []
zero_stable_since = None
stable_since = None
deadline = start + 900
while time.monotonic() < deadline and not has("done") and not has("stop"):
    pubs, nodes = sample()
    names = sorted(p[0] for p in pubs)
    gids = {p[1] for p in pubs}
    if stage == "pre" and has("pre_ready"):
        if names == ["/r2fu_reload_graph", "/r2fu_reload_graph_control"] and len(gids) == 2 and all(gids):
            pre_gids = set(gids)
            signal("observer_saw_pre")
            stage = "zero"
    elif stage == "zero" and has("reloaded"):
        if not pubs and not nodes:
            zero_stable_since = zero_stable_since or time.monotonic()
            if time.monotonic() - zero_stable_since >= ZERO_STABLE_SECONDS:
                signal("observer_saw_zero")
                stage = "post"
        else:
            zero_stable_since = None
    elif stage == "post" and has("post_ready"):
        if len(pubs) > 1 or bool(gids & pre_gids):
            signal("observer_saw_extra")
        if names == ["/r2fu_reload_graph"] and nodes == ["/r2fu_reload_graph"] and len(gids) == 1 and not (gids & pre_gids):
            stable_since = stable_since or time.monotonic()
            if time.monotonic() - stable_since >= POST_STABLE_SECONDS:
                post_gids = sorted(gids)
                signal("observer_saw_post")
                stage = "finished"
        else:
            stable_since = None
    time.sleep(0.05)
for _ in range(40):
    sample()
    time.sleep(0.05)
max_after_reload = max(
    (len(e["publishers"]) for e in events if "observer_saw_zero" in phases and e["t"] >= phases["observer_saw_zero"]),
    default=None,
)
stale_gid_seen = any(
    bool({p[1] for p in e["publishers"]} & pre_gids)
    for e in events
    if "observer_saw_zero" in phases and e["t"] >= phases["observer_saw_zero"]
)
with open(out_path, "w", encoding="utf-8") as f:
    json.dump(
        {
            "topic": topic,
            "phases": phases,
            "preGids": sorted(pre_gids),
            "postGids": post_gids,
            "staleGidSeenAfterReload": stale_gid_seen,
            "events": events,
            "stage": stage,
            "maxPublishersAfterReload": max_after_reload,
        },
        f,
        indent=1,
    )
node.destroy_node()
rclpy.shutdown()
if stale_gid_seen:
    sys.exit(1)
