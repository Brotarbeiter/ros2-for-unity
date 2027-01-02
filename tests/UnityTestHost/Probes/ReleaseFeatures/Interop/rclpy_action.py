"""Bidirectional rclpy peer for the packaged C# Fibonacci action interop probe."""
import sys
import threading
import time

from action_msgs.msg import GoalStatus
from example_interfaces.action import Fibonacci
import rclpy
from rclpy.action import ActionClient, ActionServer, CancelResponse, GoalResponse
from rclpy.callback_groups import ReentrantCallbackGroup
from rclpy.executors import MultiThreadedExecutor
from std_msgs.msg import Int32

EXPECTED_FEEDBACK = [
    [0, 1, 1],
    [0, 1, 1, 2],
    [0, 1, 1, 2, 3],
    [0, 1, 1, 2, 3, 5],
]
EXPECTED_RESULT = [0, 1, 1, 2, 3, 5]


def run_server(action_name: str, ready_file: str) -> None:
    node = rclpy.create_node("rv_rclpy_server")
    group = ReentrantCallbackGroup()
    done_count = 0
    ack_count = 0
    lock = threading.Lock()
    ack_done = threading.Event()

    def on_ack(msg: Int32) -> None:
        nonlocal ack_count
        with lock:
            if msg.data > ack_count:
                ack_count = msg.data
            if ack_count >= len(EXPECTED_FEEDBACK):
                ack_done.set()

    node.create_subscription(Int32, action_name + "_fb_ack", on_ack, 10, callback_group=group)

    def execute(goal_handle):
        nonlocal done_count
        fb = Fibonacci.Feedback()
        fb.sequence = [0, 1]
        for i in range(1, goal_handle.request.order):
            if goal_handle.is_cancel_requested:
                goal_handle.canceled()
                res = Fibonacci.Result()
                res.sequence = list(fb.sequence)
                with lock:
                    done_count += 1
                return res
            fb.sequence.append(fb.sequence[i] + fb.sequence[i - 1])
            goal_handle.publish_feedback(fb)
            if goal_handle.request.order > 10:
                time.sleep(0.08)
        if goal_handle.request.order <= 10:
            # Wait until the client explicitly acknowledges all feedbacks before sending terminal status.
            assert ack_done.wait(timeout=10.0), f"client acked {ack_count}/{len(EXPECTED_FEEDBACK)} feedbacks"
        goal_handle.succeed()
        res = Fibonacci.Result()
        res.sequence = list(fb.sequence)
        with lock:
            done_count += 1
        return res

    ActionServer(
        node,
        Fibonacci,
        action_name,
        execute_callback=execute,
        callback_group=group,
        goal_callback=lambda _: GoalResponse.ACCEPT,
        cancel_callback=lambda _: CancelResponse.ACCEPT,
    )
    executor = MultiThreadedExecutor(num_threads=4)
    executor.add_node(node)
    if ready_file:
        with open(ready_file, "w", encoding="utf-8") as f:
            f.write("ready")
    # Allow slow WSL2/DrvFs Unity Linux Player startup (~40-55s) before the client connects.
    deadline = time.monotonic() + 120.0
    while time.monotonic() < deadline:
        executor.spin_once(timeout_sec=0.05)
        with lock:
            if done_count >= 2:
                break
    tail = time.monotonic() + 1.0
    while time.monotonic() < tail:
        executor.spin_once(timeout_sec=0.05)
    node.destroy_node()
    assert done_count >= 2, f"expected 2 goals, got {done_count}"
    print("RCLPY_SERVER_DONE", flush=True)


def run_client(action_name: str) -> None:
    node = rclpy.create_node("rv_rclpy_client")
    ack_pub = node.create_publisher(Int32, action_name + "_fb_ack", 10)
    client = ActionClient(node, Fibonacci, action_name)
    assert client.wait_for_server(timeout_sec=15.0), "C# action server unavailable"
    fbs = []
    fb_done = threading.Event()

    def publish_ack(count: int) -> None:
        msg = Int32()
        msg.data = count
        ack_pub.publish(msg)

    def on_feedback(msg) -> None:
        fbs.append(list(msg.feedback.sequence))
        publish_ack(len(fbs))
        if len(fbs) >= len(EXPECTED_FEEDBACK):
            fb_done.set()

    goal = Fibonacci.Goal()
    goal.order = 5
    fut = client.send_goal_async(goal, feedback_callback=on_feedback)
    rclpy.spin_until_future_complete(node, fut, timeout_sec=15.0)
    gh = fut.result()
    assert gh is not None and gh.accepted, "goal rejected by C#"
    rfut = gh.get_result_async()
    result_deadline = time.monotonic() + 15.0
    last_ack = 0.0
    while not rfut.done() and time.monotonic() < result_deadline:
        rclpy.spin_once(node, timeout_sec=0.05)
        if fb_done.is_set() and (time.monotonic() - last_ack) >= 0.1:
            publish_ack(len(fbs))
            last_ack = time.monotonic()
    assert rfut.done(), "timed out waiting for result"
    rr = rfut.result()
    assert rr.status == GoalStatus.STATUS_SUCCEEDED, f"bad status {rr.status}"
    assert list(rr.result.sequence) == EXPECTED_RESULT, f"bad seq {list(rr.result.sequence)}"
    # Validate feedback completion independently from the result future.
    fb_deadline = time.monotonic() + 5.0
    while not fb_done.is_set() and time.monotonic() < fb_deadline:
        rclpy.spin_once(node, timeout_sec=0.05)
    assert fb_done.is_set(), f"timed out waiting for feedbacks ({len(fbs)}/{len(EXPECTED_FEEDBACK)})"
    assert fbs == EXPECTED_FEEDBACK, f"bad feedbacks {fbs}"
    print("RCLPY_CLIENT_CS_SERVER_ROUNDTRIP_PASS", flush=True)

    cgoal = Fibonacci.Goal()
    cgoal.order = 50
    cfut = client.send_goal_async(cgoal)
    rclpy.spin_until_future_complete(node, cfut, timeout_sec=15.0)
    cgh = cfut.result()
    assert cgh is not None and cgh.accepted
    time.sleep(0.15)
    cancel_fut = cgh.cancel_goal_async()
    rclpy.spin_until_future_complete(node, cancel_fut, timeout_sec=15.0)
    assert len(cancel_fut.result().goals_canceling) == 1, "C# did not accept cancel"
    crfut = cgh.get_result_async()
    rclpy.spin_until_future_complete(node, crfut, timeout_sec=15.0)
    assert crfut.result().status == GoalStatus.STATUS_CANCELED, f"bad cancel status {crfut.result().status}"
    print("RCLPY_CLIENT_CS_SERVER_CANCEL_PASS", flush=True)
    node.destroy_node()


def main() -> int:
    mode = sys.argv[1]
    action_name = sys.argv[2]
    ready_file = sys.argv[3] if len(sys.argv) > 3 else ""
    rclpy.init()
    try:
        if mode == "server":
            run_server(action_name, ready_file)
        elif mode == "client":
            run_client(action_name)
        else:
            raise ValueError(f"Unknown mode: {mode}")
    finally:
        rclpy.shutdown()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
