"""Local Freefall 0.3.2 gate. No screen source, no network planner and no OS input backend."""
import asyncio
import io
import json
import math
import sys
import threading

import freefall
from PIL import Image, ImageDraw
from freefall.act.executor import Executor
from freefall.act.interrupt import UserInputMonitor, ESC_KEYCODE
from freefall.act.mapping import Mapping
from freefall.act.quartz import DryRunBackend
from freefall.brain import Brain, BrainConfig
from freefall.capture.ring import FrameRing
from freefall.clock import SessionClock
from freefall.commands import parse_line, Command
from freefall.providers.fake import FakeProvider
from freefall.safety.gate import SafetyGate
from freefall.safety.killswitch import KillSwitch
from freefall.tasks import TaskStore
from freefall.types import DisplayGeometry, Frame


class LocalGate:
    """Plan only on a synthetic image of a single verified UIA target, never a display."""
    def __init__(self):
        if freefall.__version__ != "0.3.2":
            raise RuntimeError("version")
        self.clock = SessionClock()
        self.kill = KillSwitch()
        self.tasks = TaskStore(":memory:")
        self.backend = DryRunBackend()
        self.brain = Brain(provider=FakeProvider(script=[]), decider=None, ring=FrameRing(1),
                           executor=Executor(self.backend, self.clock, self.kill, live=False),
                           gate=SafetyGate(live=True, confirmations=True, platform="windows"),
                           clock=self.clock, tasks=self.tasks, killswitch=self.kill,
                           config=BrainConfig(max_turns=1, max_seconds=5, dry_run=True),
                           printer=lambda message: None)

    async def check(self, data):
        if self.kill.stopped:
            return "stopped"
        x, y, width, height, left, top = [data[k] for k in ("x", "y", "width", "height", "left", "top")]
        if (any(type(n) is not int for n in (x, y, width, height, left, top))
                or not (0 <= x < width <= 8192 and 0 <= y < height <= 8192)):
            return "outside"
        target, goal = data["target"], data["goal"]
        if not target or not goal or len(target) > 120 or len(goal) > 120:
            return "invalid"
        # The only graphic is the proposed hit point. Its geometry matches the physical client area.
        image = Image.new("L", (width, height))
        try:
            ImageDraw.Draw(image).point((x, y), fill=255)
            with io.BytesIO() as out:
                image.save(out, "JPEG")
                frame = self.brain.ring.push(Frame(out.getvalue(), width, height, self.clock.now(),
                    display=DisplayGeometry(1, left, top, width, height, scale=1.0)))
        finally:
            image.close()
        gx, gy = Mapping.for_frame(frame).to_global(x, y)
        if math.floor(gx) != left + x or math.floor(gy) != top + y:
            return "outside"
        cmd = parse_line(f"click {x} {y}", width=width, height=height)
        if not isinstance(cmd, Command):
            return "invalid"
        verdict = await self.brain.gate.assess(cmd, frame, context=goal, under="button " + target, request=goal)
        if verdict.action != "allow":
            return verdict.action
        verdict = await self.brain.gate.finalize(cmd, verdict)
        if verdict.action != "allow" or self.kill.stopped:
            return "denied"
        result = await self.brain.executor.execute(cmd, frame)
        if result.injected or result.error or not result.events or self.kill.stopped:
            return "denied"
        return "checked"

    def close(self):
        self.kill.trigger("end")
        self.brain.executor.release_all()
        self.tasks.close()


def report(status):
    print(status, flush=True)


async def run():
    guard = LocalGate()
    paused = threading.Event()

    def interrupt(*_):
        if not paused.is_set():
            paused.set()
            report("paused")

    monitor = UserInputMonitor(guard.kill, on_user_input=interrupt, on_kill=lambda: report("stopped"))
    try:
        sample = dict(x=5, y=10, width=20, height=32, left=-1440, top=-30, target="像素", goal="切换样式 · 时钟 · 像素")
        assert await guard.check(sample) == "checked"
        assert await guard.check(dict(sample, x=-1)) == "outside"
        assert await guard.check(dict(sample, y=32)) == "outside"
        assert await guard.check(dict(sample, target="支付", goal="支付")) == "confirm"
        if sys.argv[1:] == ["--self-test"]:
            monitor.handle("mouse_move", None, False, 0)
            assert paused.is_set()
            monitor.handle("key_down", ESC_KEYCODE, False, 3)
            monitor.handle("key_down", ESC_KEYCODE, False, 3.99)
            assert await guard.check(sample) == "stopped"
            assert not guard.tasks.on_disk
            report("self-test ok")
            return
        if sys.argv[1:] == ["--check"]:
            report("ready")
            return
        if sys.argv[1:] != ["--monitor"]:
            return
        monitor.start()
        if monitor.error:
            report("failed")
            return
        report("ready")
        for line in sys.stdin:
            if guard.kill.stopped or line.strip() == "stop":
                break
            if line.strip() == "resume":
                paused.clear()
                report("resumed")
                continue
            if paused.is_set():
                report("stale")
                continue
            status = await guard.check(json.loads(line))
            report("stale" if paused.is_set() or guard.kill.stopped else status)
    finally:
        if sys.argv[1:] == ["--monitor"]:
            monitor.stop()
        guard.close()


if __name__ == "__main__":
    asyncio.run(run())
