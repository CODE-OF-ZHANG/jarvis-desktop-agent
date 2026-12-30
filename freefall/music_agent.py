"""Window-isolated Freefall 0.3.2 music search & play adapter.

Strictly enforces:
- Target-window-only capture (PrintWindow / bounded crop after foreground & PID check; NEVER fullscreen);
- Rejects Lume, DesktopAssistant, and legacy Desktop* targets;
- Rejects out-of-bounds coordinates before Mapping.to_global and occluded points via WindowFromPoint;
- Hard-stops (0 clicks) on VIP/paywall/member/purchase/payment/QR-login/captcha modals;
- Clears the search box (Ctrl+A, Backspace) before typing the new word and checks the next frame;
  sends 0 keys while the window, the search box or its focus is unconfirmed;
- Mouse-move takeover immediately pauses and waits for explicit 'resume' from stdin (never auto-resumes);
- Double-Esc triggers Freefall KillSwitch + executor.release_all();
- TaskStore(":memory:") only; API keys read strictly from env vars, never CLI args or logs.
"""

from __future__ import annotations

import argparse
import asyncio
import ctypes
from ctypes import wintypes
from dataclasses import dataclass
import io
import json
import math
import os
import re
import sys
import threading
import time
from typing import Any, Awaitable, Callable

import freefall
from PIL import Image, ImageDraw, ImageGrab
from freefall.act.executor import Executor
from freefall.act.interrupt import ESC_KEYCODE, UserInputMonitor
from freefall.act.mapping import Mapping
from freefall.act.quartz import DryRunBackend
from freefall.act.windows import WindowsBackend
from freefall.clock import SessionClock
from freefall.commands import Command, parse_line
from freefall.providers.base import Message
from freefall.providers.openai_compatible import OpenAICompatibleProvider
from freefall.safety.gate import SafetyGate
from freefall.safety.killswitch import KillSwitch
from freefall.tasks import TaskStore
from freefall.types import DisplayGeometry, Frame

PW_RENDERFULLCONTENT = 0x00000002
GA_ROOT = 2
SRCCOPY = 0x00CC0020
BI_RGB = 0
DIB_RGB_COLORS = 0

RESTRICTED_PROCESS_RE = re.compile(
    r"lume|desktopdrawer|desktopisland|desktopdock|desktophud|desktopsuite|desktopassistant|explorer|dwm|csrss|lsass|winlogon",
    re.IGNORECASE,
)

PAYWALL_RE = re.compile(
    r"vip|svip|绿钻|豪华绿钻|黑胶|开通会员|续费|付费|购买|数字专辑|立即购买|充值|支付|微信支付|支付宝|付款|买单|收银台|单曲购买|￥|¥",
    re.IGNORECASE,
)

LOGIN_RE = re.compile(
    r"扫码登录|立即登录|手机登录|微信登录|qq登录|请先登录|账号密码|验证码|安全验证|人机验证|captcha",
    re.IGNORECASE,
)

ALLOWED_PRESS_KEYS = frozenset({"return", "escape", "backspace", "delete", "tab", "control+a", "space"})

# 搜索前清空输入框（L1）：核验窗口/搜索框/焦点后才发按键，无响应时限次重试。
SEARCH_PROBE_ATTEMPTS = 3
SEARCH_PROBE_RETRY_DELAY = 0.35
MAX_SEARCH_CHARS = 120
FOCUS_FOCUSED = "focused"
FOCUS_BLURRED = "blurred"
FOCUS_UNKNOWN = "unknown"


class RECT(ctypes.Structure):
    _fields_ = [("left", wintypes.LONG), ("top", wintypes.LONG), ("right", wintypes.LONG), ("bottom", wintypes.LONG)]


class POINT(ctypes.Structure):
    _fields_ = [("x", wintypes.LONG), ("y", wintypes.LONG)]


class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [
        ("biSize", wintypes.DWORD),
        ("biWidth", wintypes.LONG),
        ("biHeight", wintypes.LONG),
        ("biPlanes", wintypes.WORD),
        ("biBitCount", wintypes.WORD),
        ("biCompression", wintypes.DWORD),
        ("biSizeImage", wintypes.DWORD),
        ("biXPelsPerMeter", wintypes.LONG),
        ("biYPelsPerMeter", wintypes.LONG),
        ("biClrUsed", wintypes.DWORD),
        ("biClrImportant", wintypes.DWORD),
    ]


class BITMAPINFO(ctypes.Structure):
    _fields_ = [("bmiHeader", BITMAPINFOHEADER), ("bmiColors", wintypes.DWORD * 3)]


def emit(payload: dict[str, Any]) -> None:
    print(json.dumps(payload, ensure_ascii=False), flush=True)


def inspect_warning(text: str, screen_warning: str = "") -> str | None:
    sw = (screen_warning or "").strip().lower()
    if sw in ("vip_paywall", "payment_modal", "purchase", "vip", "paywall"):
        return "blocked_paywall"
    if sw in ("login_required", "captcha", "login", "qr_login"):
        return "blocked_login"
    combined = (text or "").strip()
    if PAYWALL_RE.search(combined):
        return "blocked_paywall"
    if LOGIN_RE.search(combined):
        return "blocked_login"
    return None


def annotate_window_grid(img: Image.Image) -> Image.Image:
    """Draw subtle 0..1000 local coordinate grid ticks on a copy of the target window only."""
    canvas = img.convert("RGB").copy()
    w, h = canvas.size
    draw = ImageDraw.Draw(canvas)
    for t in range(100, 1000, 100):
        px = int(round(w * t / 1000.0))
        py = int(round(h * t / 1000.0))
        draw.line([(px, 0), (px, min(14, h - 1))], fill=(0, 210, 255), width=2)
        draw.line([(px, max(0, h - 15)), (px, h - 1)], fill=(0, 210, 255), width=2)
        draw.line([(0, py), (min(14, w - 1), py)], fill=(0, 210, 255), width=2)
        draw.line([(max(0, w - 15), py), (w - 1, py)], fill=(0, 210, 255), width=2)
    return canvas


def extract_json_object(raw: str) -> dict[str, Any] | None:
    if not raw:
        return None
    cleaned = re.sub(r"<think>[\s\S]*?</think>", "", raw, flags=re.IGNORECASE).strip()
    cleaned = re.sub(r"^```(?:json)?\s*", "", cleaned, flags=re.IGNORECASE)
    cleaned = re.sub(r"\s*```$", "", cleaned).strip()
    start = cleaned.find("{")
    if start < 0:
        return None
    depth = 0
    in_str = False
    esc = False
    for i in range(start, len(cleaned)):
        ch = cleaned[i]
        if in_str:
            if esc:
                esc = False
            elif ch == "\\":
                esc = True
            elif ch == '"':
                in_str = False
            continue
        if ch == '"':
            in_str = True
        elif ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                try:
                    obj = json.loads(cleaned[start : i + 1])
                    return obj if isinstance(obj, dict) else None
                except Exception:
                    return None
    return None


@dataclass
class SearchBoxProbe:
    """What one frame says about the music app's search box."""

    answered: bool = False  # the reader gave a usable answer at all
    found: bool = False  # a search box is visible in the frame
    focus: str = FOCUS_UNKNOWN  # focused | blurred | unknown
    content: str = ""  # what the search box currently holds
    warning: str = "none"  # none | vip_paywall | login_required


class Win32WindowIsolator:
    """Strictly validates and captures ONLY the verified target music player window."""

    def __init__(self, hwnd: int, pid: int, process_name: str):
        if RESTRICTED_PROCESS_RE.search(process_name or ""):
            raise RuntimeError("restricted_target")
        self.hwnd = int(hwnd)
        self.pid = int(pid)
        self.process_name = process_name or ""
        self.user32 = ctypes.WinDLL("user32", use_last_error=True)
        self.gdi32 = ctypes.WinDLL("gdi32", use_last_error=True)
        try:
            self.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
        except Exception:
            try:
                self.user32.SetProcessDPIAware()
            except Exception:
                pass

    def get_verified_rect(self) -> tuple[int, int, int, int] | None:
        if not self.user32.IsWindow(self.hwnd) or not self.user32.IsWindowVisible(self.hwnd):
            return None
        if int(self.user32.GetForegroundWindow()) != self.hwnd:
            return None
        cur_pid = wintypes.DWORD(0)
        self.user32.GetWindowThreadProcessId(self.hwnd, ctypes.byref(cur_pid))
        if int(cur_pid.value) != self.pid:
            return None
        rect = RECT()
        if not self.user32.GetWindowRect(self.hwnd, ctypes.byref(rect)):
            return None
        w = int(rect.right - rect.left)
        h = int(rect.bottom - rect.top)
        if w < 160 or h < 120 or w > 8192 or h > 8192:
            return None
        return int(rect.left), int(rect.top), w, h

    def is_point_owned(self, gx: int, gy: int) -> bool:
        pt = POINT(int(gx), int(gy))
        hit = self.user32.WindowFromPoint(pt)
        if not hit:
            return False
        root = self.user32.GetAncestor(hit, GA_ROOT)
        return int(root) == self.hwnd or int(hit) == self.hwnd

    def capture_window_only(self) -> tuple[Image.Image, tuple[int, int, int, int]] | None:
        rect = self.get_verified_rect()
        if rect is None:
            return None
        left, top, width, height = rect

        # 优先使用 PrintWindow 只采集目标窗口位图，不抓全屏或桌面其他区域
        img = self._try_print_window(width, height)
        if img is not None:
            return img, rect

        # 若硬件加速窗口 PrintWindow 返回全黑，仅在已确认前台且有界矩形内裁剪目标窗口区域
        if self.get_verified_rect() != rect:
            return None
        cropped = ImageGrab.grab(bbox=(left, top, left + width, top + height), all_screens=True)
        return cropped, rect

    def _try_print_window(self, width: int, height: int) -> Image.Image | None:
        hdc_win = self.user32.GetWindowDC(self.hwnd)
        if not hdc_win:
            return None
        hdc_mem = self.gdi32.CreateCompatibleDC(hdc_win)
        hbmp = self.gdi32.CreateCompatibleBitmap(hdc_win, width, height)
        old = self.gdi32.SelectObject(hdc_mem, hbmp)
        try:
            ok = self.user32.PrintWindow(self.hwnd, hdc_mem, PW_RENDERFULLCONTENT)
            if not ok:
                return None
            bmi = BITMAPINFO()
            bmi.bmiHeader.biSize = ctypes.sizeof(BITMAPINFOHEADER)
            bmi.bmiHeader.biWidth = width
            bmi.bmiHeader.biHeight = -height
            bmi.bmiHeader.biPlanes = 1
            bmi.bmiHeader.biBitCount = 32
            bmi.bmiHeader.biCompression = BI_RGB
            buf = ctypes.create_string_buffer(width * height * 4)
            lines = self.gdi32.GetDIBits(hdc_mem, hbmp, 0, height, buf, ctypes.byref(bmi), DIB_RGB_COLORS)
            if lines != height:
                return None
            img = Image.frombuffer("RGB", (width, height), buf, "raw", "BGRX", 0, 1).copy()
            # 检测 PrintWindow 全黑帧（常见于部分 DirectComposition 播放器），交回有界窗口裁剪
            extrema = img.convert("L").getextrema()
            if extrema and extrema[1] <= 3:
                return None
            return img
        except Exception:
            return None
        finally:
            self.gdi32.SelectObject(hdc_mem, old)
            self.gdi32.DeleteObject(hbmp)
            self.gdi32.DeleteDC(hdc_mem)
            self.user32.ReleaseDC(self.hwnd, hdc_win)


class WindowIsolatedMusicRunner:
    """Executes single-step validated actions inside one verified music player window."""

    def __init__(self, *, live: bool, hit_checker=None, backend=None):
        if freefall.__version__ != "0.3.2":
            raise RuntimeError("unsupported_freefall_version")
        self.live = bool(live)
        self.clock = SessionClock()
        self.kill = KillSwitch()
        self.tasks = TaskStore(":memory:")
        self.backend = backend or (WindowsBackend() if self.live else DryRunBackend())
        self.executor = Executor(self.backend, self.clock, self.kill, live=self.live)
        self.gate = SafetyGate(live=True, confirmations=True, platform="windows")
        self.hit_checker = hit_checker
        self.executed_actions: list[str] = []

    def build_frame(self, img: Image.Image, left: int, top: int, width: int, height: int) -> Frame:
        with io.BytesIO() as out:
            img.save(out, format="JPEG", quality=82)
            return Frame(
                out.getvalue(),
                width,
                height,
                self.clock.now(),
                display=DisplayGeometry(1, left, top, width, height, scale=1.0),
            )

    def resolve_local_xy(self, action_obj: dict[str, Any], width: int, height: int) -> tuple[int, int] | None:
        if "x_norm" in action_obj and "y_norm" in action_obj:
            xn = action_obj.get("x_norm")
            yn = action_obj.get("y_norm")
            if not isinstance(xn, (int, float)) or not isinstance(yn, (int, float)):
                return None
            if xn < 0 or xn > 1000 or yn < 0 or yn > 1000:
                return None
            x = int(round((xn / 1000.0) * max(1, width - 1)))
            y = int(round((yn / 1000.0) * max(1, height - 1)))
            return x, y
        x = action_obj.get("x")
        y = action_obj.get("y")
        if type(x) is not int or type(y) is not int:
            return None
        return x, y

    async def validate_and_execute_step(
        self,
        action_obj: dict[str, Any],
        frame: Frame,
        goal: str,
    ) -> tuple[str, str]:
        if self.kill.stopped:
            return "stopped", "已收到急停信号。"

        action = str(action_obj.get("action") or "").strip().lower()
        reason = str(action_obj.get("reason") or "").strip()
        target_label = str(action_obj.get("target_label") or "").strip()
        screen_warning = str(action_obj.get("screen_warning") or "none").strip()
        typed_text = str(action_obj.get("text") or "")

        warn = inspect_warning(f"{reason} {target_label} {typed_text}", screen_warning)
        if warn is not None:
            return warn, (
                "检测到 VIP 付费、会员开通或购买弹窗，已立即硬停止（0 点击），请手动处理。"
                if warn == "blocked_paywall"
                else "检测到登录或验证码弹窗，已立即停止（0 点击），请先手动登录后重试。"
            )

        if action == "blocked":
            return "blocked_paywall", reason or "界面出现受限弹窗，已停止。"
        if action == "done":
            return "done", reason or "已完成点播点击，等待媒体状态核验。"
        if action == "wait":
            await asyncio.sleep(0.6)
            return "next", "等待界面刷新。"

        disp = frame.display
        width, height = frame.width, frame.height
        left, top = int(disp.x), int(disp.y)

        cmd_line = ""
        under_desc = f"music control {target_label or action}"

        if action in ("click", "double_click", "scroll"):
            xy = self.resolve_local_xy(action_obj, width, height)
            if xy is None:
                return "outside", "目标坐标无效或超出窗口范围，已拒绝点击。"
            x, y = xy
            if not (0 <= x < width and 0 <= y < height):
                return "outside", "目标坐标越出目标播放器窗口边界，已拒绝点击。"
            gx, gy = Mapping.for_frame(frame).to_global(x, y)
            if math.floor(gx) != left + x or math.floor(gy) != top + y:
                return "outside", "物理坐标映射校验未通过，已拒绝点击。"
            if self.hit_checker is not None and not self.hit_checker(int(gx), int(gy)):
                return "occluded", "目标位置被其他窗口遮挡或已失焦，已拒绝点击。"
            if action == "click":
                cmd_line = f"click {x} {y}"
            elif action == "double_click":
                cmd_line = f"double {x} {y}"
            else:
                dy = int(action_obj.get("dy", -3))
                dy = max(-8, min(8, dy))
                cmd_line = f"scroll {x} {y} 0 {dy}"
        elif action == "type":
            if not typed_text or len(typed_text) > 120 or "\n" in typed_text or "\r" in typed_text:
                return "invalid", "输入搜索词长度或格式无效。"
            safe_quoted = json.dumps(typed_text, ensure_ascii=False)
            cmd_line = f"type {safe_quoted}"
        elif action == "press":
            key = str(action_obj.get("key") or "").strip().lower()
            if key not in ALLOWED_PRESS_KEYS:
                return "invalid", f"按键 {key} 不在音乐搜索白名单内。"
            cmd_line = f"press {key}"
        else:
            return "invalid", f"不支持的动作类型：{action}"

        cmd = parse_line(cmd_line, width=width, height=height)
        if not isinstance(cmd, Command):
            return "invalid", "指令语法校验未通过。"

        verdict = await self.gate.assess(cmd, frame, context=goal, under=under_desc, request=goal)
        if verdict.action != "allow":
            return "gate_blocked", f"Freefall 原生安全门禁拦截（{verdict.action}），未执行点击。"
        verdict = await self.gate.finalize(cmd, verdict)
        if verdict.action != "allow" or self.kill.stopped:
            return "gate_blocked", "Freefall 安全门禁拒绝执行该步骤。"

        exec_res = await self.executor.execute(cmd, frame)
        if exec_res.error or self.kill.stopped:
            return "stopped" if self.kill.stopped else "exec_error", exec_res.error or "已停止。"
        self.executed_actions.append(cmd_line)
        return "next", reason or cmd_line

    async def read_search_box(
        self,
        probe: Callable[[Frame], Awaitable[SearchBoxProbe]],
        frame: Frame,
    ) -> SearchBoxProbe | None:
        """Read the search box state; a reader that does not answer is retried a bounded number of times."""
        for attempt in range(SEARCH_PROBE_ATTEMPTS):
            try:
                state = await probe(frame)
            except Exception:
                state = None
            if state is not None and state.answered:
                return state
            if attempt < SEARCH_PROBE_ATTEMPTS - 1:
                await asyncio.sleep(SEARCH_PROBE_RETRY_DELAY)
        return None

    async def perform_search(
        self,
        *,
        frame: Frame,
        goal: str,
        query: str,
        probe: Callable[[Frame], Awaitable[SearchBoxProbe]],
        capture_next: Callable[[], Awaitable[Frame | None]],
        window_ok: Callable[[], bool],
    ) -> tuple[str, str]:
        """Clear the search box, type the new word, then check the next frame.

        Keys are only sent after the target window, the search box and its focus are
        confirmed; a word that did not fully replace the old one stops the run.
        """
        text = (query or "").strip()
        if not text or len(text) > MAX_SEARCH_CHARS or "\n" in text or "\r" in text:
            return "invalid", "搜索词长度或格式无效，未输入任何内容。"

        if not window_ok():
            return "window_changed", "目标窗口已失焦或位置变化，未发送任何按键。"

        state = await self.read_search_box(probe, frame)
        if state is None:
            return "no_response", f"搜索框状态连续 {SEARCH_PROBE_ATTEMPTS} 次无响应，已停止。"
        if not state.found:
            return "search_box_missing", "当前窗口内未找到搜索框，未发送任何按键。"

        warn = inspect_warning("", state.warning)
        if warn is not None:
            return warn, (
                "检测到 VIP 付费、会员开通或购买弹窗，已立即硬停止（0 按键），请手动处理。"
                if warn == "blocked_paywall"
                else "检测到登录或验证码弹窗，已立即停止（0 按键），请先手动登录后重试。"
            )

        if state.focus != FOCUS_FOCUSED:
            return "focus_unclear", "搜索框焦点不明确，未发送任何按键，请先点击搜索框让它获得焦点。"

        steps = (
            {"action": "press", "key": "control+a", "target_label": "搜索框", "reason": "全选搜索框旧内容"},
            {"action": "press", "key": "backspace", "target_label": "搜索框", "reason": "删除搜索框旧内容"},
            {"action": "type", "text": text, "target_label": "搜索框", "reason": "输入新的搜索词"},
        )
        for step in steps:
            if not window_ok():
                return "window_changed", "目标窗口已失焦或位置变化，已停止后续按键。"
            status, detail = await self.validate_and_execute_step(step, frame, goal)
            if status != "next":
                return status, detail

        next_frame = await capture_next()
        if next_frame is None:
            return "window_lost", "目标窗口已失焦、最小化或关闭，无法核对搜索框内容，已停止。"
        after = await self.read_search_box(probe, next_frame)
        if after is None:
            return "no_response", f"输入后连续 {SEARCH_PROBE_ATTEMPTS} 次读不到搜索框内容，已停止。"
        current = after.content.strip()
        if current != text:
            return "input_mismatch", f"搜索框内容与目标词不一致（当前「{current}」），旧内容可能未清干净，已停止。"
        return "search_verified", f"已清空搜索框并输入「{text}」，下一帧核对一致。"

    def close(self) -> None:
        self.kill.trigger("end")
        self.executor.release_all()
        self.tasks.close()


def build_planner_messages(app_name: str, query: str, mood: str, history_lines: list[str], turn: int, max_turns: int) -> list[Message]:
    system_text = (
        f"你是运行在隔离窗口内的音乐点播视觉助手。你看到的画面只是「{app_name}」单个软件窗口，四周青色刻度为 0..1000 归一化坐标。\n"
        "你的唯一目标：在当前播放器窗口内找到搜索框、输入搜索词并回车搜索，随后挑选一首或一份【非 VIP 免费可播】的歌曲/歌单点击播放。\n"
        "安全红线（违反将立刻中止）：\n"
        "1. 若画面出现任何 VIP 付费弹窗、开通绿钻/黑胶会员、购买数字专辑、扫码登录、验证码，必须立即返回 action=\"blocked\" 且 screen_warning 填 \"vip_paywall\" 或 \"login_required\"，绝不点击购买/支付/登录；\n"
        "2. 所有坐标 x_norm, y_norm 必须在 [5, 995] 内，严禁点击窗口外区域或标题栏关闭按钮；\n"
        "3. 搜索词一律用 action=\"search\" 提交（text 写搜索词），系统会先清空搜索框旧内容再输入并在下一帧核对；"
        "若上一轮返回 focus_unclear，先点击搜索框让它获得焦点，下一轮再提交 search；\n"
        "4. 每轮只输出一个严格 JSON 对象，不要输出任何额外文字或 Markdown：\n"
        "{\"action\":\"click|double_click|type|search|press|scroll|wait|done|blocked\","
        "\"x_norm\":500,\"y_norm\":500,\"text\":\"\",\"key\":\"return\",\"dy\":-3,"
        "\"target_label\":\"元素说明\",\"screen_warning\":\"none|vip_paywall|login_required|payment_modal\","
        "\"track_hint\":\"拟播放歌名或歌单\",\"reason\":\"简短说明\"}\n"
        "当已点击歌曲/歌单的播放按钮（或双击曲目行）开始播放时，下一轮返回 action=\"done\"。"
    )
    hist_text = "\n".join(history_lines[-6:]) if history_lines else "（尚未执行步骤）"
    user_text = (
        f"目标播放器：{app_name}\n"
        f"用户想听：{query}\n"
        f"心情/风格参考：{mood or query}\n"
        f"当前轮次：{turn}/{max_turns}\n"
        f"已执行步骤：\n{hist_text}\n"
        "请根据当前窗口画面决定下一步操作，仅输出严格 JSON。"
    )
    return [Message("system", system_text), Message("user", user_text)]


async def call_vision_model(
    provider: OpenAICompatibleProvider,
    messages: list[Message],
    frame: Frame,
) -> dict[str, Any] | None:
    chunks: list[str] = []
    async for piece in provider.stream(messages, images=[frame], max_tokens=600):
        chunks.append(piece)
    return extract_json_object("".join(chunks))


async def probe_search_box_with_model(
    provider: OpenAICompatibleProvider,
    frame: Frame,
    app_name: str,
) -> SearchBoxProbe:
    """Ask the vision model what the search box holds and whether it has focus."""
    system_text = (
        f"你在看「{app_name}」的窗口截图，只读取状态，不执行任何操作。\n"
        "只输出严格 JSON，不要输出别的文字："
        '{"found":true|false,"focus":"focused|blurred|unknown","content":"搜索框里的文字",'
        '"warning":"none|vip_paywall|login_required"}\n'
        "found：画面里有搜索输入框（放大镜图标或「搜索」占位提示）填 true，没有填 false。\n"
        "focus：只有搜索框明显处于激活状态（高亮边框、光标、或框里已有文字）才填 focused；"
        "明显没被激活填 blurred；看不出就填 unknown，绝不猜。\n"
        "content：搜索框里的文字原文，空的填空字符串。\n"
        "warning：画面里有 VIP 付费/购买弹窗填 vip_paywall，有扫码登录或验证码填 login_required，否则填 none。"
    )
    messages = [Message("system", system_text), Message("user", "请读取当前窗口的搜索框状态。")]
    try:
        chunks: list[str] = []
        async for piece in provider.stream(messages, images=[frame], max_tokens=200):
            chunks.append(piece)
    except Exception:
        return SearchBoxProbe(answered=False)
    obj = extract_json_object("".join(chunks))
    if not obj:
        return SearchBoxProbe(answered=False)
    focus = str(obj.get("focus") or "").strip().lower()
    if focus not in (FOCUS_FOCUSED, FOCUS_BLURRED, FOCUS_UNKNOWN):
        focus = FOCUS_UNKNOWN
    return SearchBoxProbe(
        answered=True,
        found=bool(obj.get("found")),
        focus=focus,
        content=str(obj.get("content") or ""),
        warning=str(obj.get("warning") or "none").strip().lower() or "none",
    )


class FakeVisionProvider:
    """Fake vision provider: returns a canned answer (or fails) without any network."""

    def __init__(self, answer: str = "", *, error: bool = False):
        self.answer = answer
        self.error = error

    async def stream(self, messages, images=None, max_tokens=0):
        if self.error:
            raise RuntimeError("vision backend unavailable")
        yield self.answer


class FakeSearchBoxBackend:
    """Fake OS input backend: emulates the music app's search box text buffer.

    `ignore_clearing` models a search box that does not react to Ctrl+A/Backspace.
    """

    name = "fake-search-box"

    def __init__(self, text: str = "", *, ignore_clearing: bool = False):
        self.text = text
        self.selected = False
        self.control_down = False
        self.ignore_clearing = ignore_clearing

    def post(self, ev) -> None:
        if ev.kind == "key_down":
            if ev.key == "control":
                self.control_down = True
            elif ev.key == "a" and self.control_down:
                if not self.ignore_clearing:
                    self.selected = True
            elif ev.key == "delete":
                if not self.ignore_clearing:
                    self.text = "" if self.selected else self.text[:-1]
                    self.selected = False
        elif ev.kind == "key_up":
            if ev.key == "control":
                self.control_down = False
        elif ev.kind == "unicode":
            if self.selected:
                self.text = ev.text or ""
                self.selected = False
            else:
                self.text += ev.text or ""


async def run_search_flow_self_test() -> None:
    """L1: clear the search box before typing, with a synthetic window and a fake executor."""
    goal = "在 QQ 音乐搜索并播放伤感歌曲"
    img = Image.new("RGB", (1000, 700), (24, 26, 32))

    def make_runner(backend):
        return WindowIsolatedMusicRunner(live=False, backend=backend)

    def make_frame(runner):
        return runner.build_frame(annotate_window_grid(img), 120, 80, 1000, 700)

    async def next_frame(frame):
        return frame

    # 1. 旧词被完整替换
    backend = FakeSearchBoxBackend(text="旧的搜索词")
    runner = make_runner(backend)
    try:
        frame = make_frame(runner)

        async def probe(_frame):
            return SearchBoxProbe(answered=True, found=True, focus=FOCUS_FOCUSED, content=backend.text)

        status, detail = await runner.perform_search(
            frame=frame,
            goal=goal,
            query="伤感华语歌单",
            probe=probe,
            capture_next=lambda: next_frame(frame),
            window_ok=lambda: True,
        )
        assert status == "search_verified", f"expected search_verified, got {status}: {detail}"
        assert backend.text == "伤感华语歌单", f"old word not replaced: {backend.text!r}"
        assert runner.executed_actions == ["press control+a", "press backspace", 'type "伤感华语歌单"'], runner.executed_actions
    finally:
        runner.close()

    # 2. 焦点不明确 → 0 按键
    backend = FakeSearchBoxBackend(text="旧的搜索词")
    runner = make_runner(backend)
    try:
        frame = make_frame(runner)

        async def probe(_frame):
            return SearchBoxProbe(answered=True, found=True, focus=FOCUS_BLURRED, content=backend.text)

        status, detail = await runner.perform_search(
            frame=frame,
            goal=goal,
            query="伤感华语歌单",
            probe=probe,
            capture_next=lambda: next_frame(frame),
            window_ok=lambda: True,
        )
        assert status == "focus_unclear", f"expected focus_unclear, got {status}: {detail}"
        assert runner.executed_actions == [], f"unclear focus must send 0 keys, got {runner.executed_actions}"
        assert backend.text == "旧的搜索词", "search box must be untouched"
    finally:
        runner.close()

    # 3. 旧词没清干净 → 停止
    backend = FakeSearchBoxBackend(text="旧的搜索词", ignore_clearing=True)
    runner = make_runner(backend)
    try:
        frame = make_frame(runner)

        async def probe(_frame):
            return SearchBoxProbe(answered=True, found=True, focus=FOCUS_FOCUSED, content=backend.text)

        status, detail = await runner.perform_search(
            frame=frame,
            goal=goal,
            query="伤感华语歌单",
            probe=probe,
            capture_next=lambda: next_frame(frame),
            window_ok=lambda: True,
        )
        assert status == "input_mismatch", f"expected input_mismatch, got {status}: {detail}"
        assert "旧的搜索词" in backend.text, f"old word should still be there: {backend.text!r}"
    finally:
        runner.close()

    # 4. 无响应 → 限次重试后停止
    backend = FakeSearchBoxBackend(text="旧的搜索词")
    runner = make_runner(backend)
    try:
        frame = make_frame(runner)
        calls = {"n": 0}

        async def probe(_frame):
            calls["n"] += 1
            raise RuntimeError("reader timeout")

        status, detail = await runner.perform_search(
            frame=frame,
            goal=goal,
            query="伤感华语歌单",
            probe=probe,
            capture_next=lambda: next_frame(frame),
            window_ok=lambda: True,
        )
        assert status == "no_response", f"expected no_response, got {status}: {detail}"
        assert calls["n"] == SEARCH_PROBE_ATTEMPTS, f"retries must be bounded, got {calls['n']}"
        assert runner.executed_actions == [], "no answer means no keys"
    finally:
        runner.close()

    # 5. 窗口失焦 → 0 按键
    backend = FakeSearchBoxBackend(text="旧的搜索词")
    runner = make_runner(backend)
    try:
        frame = make_frame(runner)

        async def probe(_frame):
            return SearchBoxProbe(answered=True, found=True, focus=FOCUS_FOCUSED, content=backend.text)

        status, detail = await runner.perform_search(
            frame=frame,
            goal=goal,
            query="伤感华语歌单",
            probe=probe,
            capture_next=lambda: next_frame(frame),
            window_ok=lambda: False,
        )
        assert status == "window_changed", f"expected window_changed, got {status}: {detail}"
        assert runner.executed_actions == [], "a lost window means no keys"
    finally:
        runner.close()

    # 6. 没有搜索框 → 0 按键
    backend = FakeSearchBoxBackend(text="旧的搜索词")
    runner = make_runner(backend)
    try:
        frame = make_frame(runner)

        async def probe(_frame):
            return SearchBoxProbe(answered=True, found=False, focus=FOCUS_UNKNOWN, content="")

        status, detail = await runner.perform_search(
            frame=frame,
            goal=goal,
            query="伤感华语歌单",
            probe=probe,
            capture_next=lambda: next_frame(frame),
            window_ok=lambda: True,
        )
        assert status == "search_box_missing", f"expected search_box_missing, got {status}: {detail}"
        assert runner.executed_actions == [], "no search box means no keys"
    finally:
        runner.close()

    # 7. 付费/登录弹窗 → 0 按键
    backend = FakeSearchBoxBackend(text="旧的搜索词")
    runner = make_runner(backend)
    try:
        frame = make_frame(runner)

        async def probe(_frame):
            return SearchBoxProbe(answered=True, found=True, focus=FOCUS_FOCUSED, content=backend.text, warning="vip_paywall")

        status, detail = await runner.perform_search(
            frame=frame,
            goal=goal,
            query="伤感华语歌单",
            probe=probe,
            capture_next=lambda: next_frame(frame),
            window_ok=lambda: True,
        )
        assert status == "blocked_paywall", f"expected blocked_paywall, got {status}: {detail}"
        assert runner.executed_actions == [], "a paywall means no keys"
    finally:
        runner.close()

    # 8. 视觉读取搜索框状态（假视觉模型，0 网络）
    runner = WindowIsolatedMusicRunner(live=False)
    try:
        frame = make_frame(runner)
        state = await probe_search_box_with_model(
            FakeVisionProvider('{"found":true,"focus":"focused","content":"旧的搜索词","warning":"none"}'),
            frame,
            "QQ 音乐",
        )
        assert state.answered and state.found and state.focus == FOCUS_FOCUSED, f"unexpected state {state}"
        assert state.content == "旧的搜索词", f"unexpected content {state.content!r}"

        state = await probe_search_box_with_model(FakeVisionProvider("这里没有 JSON"), frame, "QQ 音乐")
        assert not state.answered, "an unparsable answer is no answer"

        state = await probe_search_box_with_model(FakeVisionProvider(error=True), frame, "QQ 音乐")
        assert not state.answered, "a failing reader is no answer"

        state = await probe_search_box_with_model(
            FakeVisionProvider('{"found":true,"focus":"maybe","content":""}'),
            frame,
            "QQ 音乐",
        )
        assert state.focus == FOCUS_UNKNOWN, f"an unreadable focus is unknown, got {state.focus}"
    finally:
        runner.close()

    print("search-flow self-test ok", flush=True)


async def run_self_test() -> None:
    """Offline synthetic verification: 0 real screen capture, 0 OS input, 0 network."""
    occluded_flag = {"occluded": False}
    runner = WindowIsolatedMusicRunner(live=False, hit_checker=lambda gx, gy: not occluded_flag["occluded"])
    paused = threading.Event()

    def on_user_input(*_):
        if not paused.is_set():
            paused.set()

    monitor = UserInputMonitor(runner.kill, on_user_input=on_user_input, on_kill=lambda: None)
    try:
        # 1. Synthetic QQ Music window (1000x700 at offset 120, 80)
        img = Image.new("RGB", (1000, 700), (24, 26, 32))
        annotated = annotate_window_grid(img)
        frame = runner.build_frame(annotated, 120, 80, 1000, 700)
        goal = "在 QQ 音乐搜索并播放伤感歌曲"

        # 2. Out-of-bounds rejection BEFORE Mapping.to_global (0 clicks)
        st, _ = await runner.validate_and_execute_step({"action": "click", "x": -1, "y": 50, "target_label": "搜索框"}, frame, goal)
        assert st == "outside" and len(runner.executed_actions) == 0, f"expected outside, got {st}"
        st, _ = await runner.validate_and_execute_step({"action": "click", "x": 1000, "y": 50, "target_label": "搜索框"}, frame, goal)
        assert st == "outside" and len(runner.executed_actions) == 0, f"expected outside x=w, got {st}"
        st, _ = await runner.validate_and_execute_step({"action": "click", "x_norm": 1020, "y_norm": 500, "target_label": "越界"}, frame, goal)
        assert st == "outside" and len(runner.executed_actions) == 0, f"expected outside norm, got {st}"

        # 3. Occluded window hit-test rejection (0 clicks)
        occluded_flag["occluded"] = True
        st, _ = await runner.validate_and_execute_step({"action": "click", "x_norm": 300, "y_norm": 80, "target_label": "搜索框"}, frame, goal)
        assert st == "occluded" and len(runner.executed_actions) == 0, f"expected occluded, got {st}"
        occluded_flag["occluded"] = False

        # 4. VIP / paywall / purchase hard stop (0 clicks)
        st, _ = await runner.validate_and_execute_step(
            {"action": "click", "x_norm": 500, "y_norm": 500, "target_label": "开通豪华绿钻 VIP", "screen_warning": "none"},
            frame,
            goal,
        )
        assert st == "blocked_paywall" and len(runner.executed_actions) == 0, f"expected blocked_paywall, got {st}"
        st, _ = await runner.validate_and_execute_step(
            {"action": "click", "x_norm": 500, "y_norm": 500, "target_label": "播放", "screen_warning": "vip_paywall"},
            frame,
            goal,
        )
        assert st == "blocked_paywall" and len(runner.executed_actions) == 0, f"expected screen_warning paywall, got {st}"

        # 5. Login modal hard stop (0 clicks)
        st, _ = await runner.validate_and_execute_step(
            {"action": "click", "x_norm": 500, "y_norm": 500, "target_label": "扫码登录", "screen_warning": "login_required"},
            frame,
            goal,
        )
        assert st == "blocked_login" and len(runner.executed_actions) == 0, f"expected blocked_login, got {st}"

        # 6. Synthetic happy multi-step search & play (dry-run, 0 real OS input)
        for step in (
            {"action": "click", "x_norm": 280, "y_norm": 55, "target_label": "搜索框", "reason": "聚焦搜索框"},
            {"action": "type", "text": "伤感华语歌单", "target_label": "搜索框", "reason": "输入关键词"},
            {"action": "press", "key": "return", "target_label": "搜索", "reason": "回车搜索"},
            {"action": "double_click", "x_norm": 360, "y_norm": 310, "target_label": "第一首免费歌曲", "reason": "双击播放"},
        ):
            st, msg = await runner.validate_and_execute_step(step, frame, goal)
            assert st == "next", f"expected next for {step}, got {st}: {msg}"
        assert len(runner.executed_actions) == 4
        st, _ = await runner.validate_and_execute_step({"action": "done", "track_hint": "体面", "reason": "已点击播放"}, frame, goal)
        assert st == "done"

        # 7. Mouse-move pause (stays paused) & double-Esc e-stop
        monitor.handle("mouse_move", None, False, 1.0)
        assert paused.is_set(), "mouse_move must pause"
        monitor.handle("key_down", ESC_KEYCODE, False, 2.0)
        monitor.handle("key_down", ESC_KEYCODE, False, 2.6)
        assert runner.kill.stopped, "double Esc must stop killswitch"
        st, _ = await runner.validate_and_execute_step({"action": "click", "x_norm": 300, "y_norm": 300, "target_label": "播放"}, frame, goal)
        assert st == "stopped"
        assert not runner.tasks.on_disk, "TaskStore must stay in memory"
        await run_search_flow_self_test()
        print("music-agent self-test ok", flush=True)
    finally:
        runner.close()


async def run_live_session(args: argparse.Namespace) -> None:
    try:
        isolator = Win32WindowIsolator(args.hwnd, args.pid, args.process_name)
    except Exception as ex:
        emit({"event": "result", "status": "blocked_target", "message": f"拒绝操作受保护或无效窗口：{ex}"})
        return

    api_key = os.environ.get("FREEFALL_MUSIC_API_KEY", "").strip()
    base_url = (args.base_url or os.environ.get("FREEFALL_MUSIC_API_BASE", "") or "https://api.minimax.cn/v1").strip().rstrip("/")
    provider_spec = (args.provider or "openai-compatible:MiniMax-M3.1-Flash").strip()
    model_name = provider_spec.split(":", 1)[1] if ":" in provider_spec else provider_spec
    if not args.dry_run and not api_key:
        emit({"event": "result", "status": "missing_key", "message": "未配置视觉模型 API Key，无法启动窗口隔离搜播。"})
        return

    reasoning_effort = "low" if ("minimax" in model_name.lower() or "minimax" in base_url.lower()) else ""
    provider = OpenAICompatibleProvider(
        model=model_name,
        api_key=api_key,
        base_url=base_url,
        reasoning_effort=reasoning_effort,
    )

    runner = WindowIsolatedMusicRunner(live=not args.dry_run, hit_checker=isolator.is_point_owned)
    paused = threading.Event()
    stop_requested = threading.Event()
    stdin_lock = threading.Lock()

    def stdin_reader() -> None:
        try:
            for raw_line in sys.stdin:
                cmd = raw_line.strip().lower()
                if not cmd:
                    continue
                if cmd == "stop":
                    stop_requested.set()
                    runner.kill.trigger("stdin_stop")
                    break
                if cmd == "resume":
                    with stdin_lock:
                        paused.clear()
                    emit({"event": "resumed"})
        except Exception:
            pass

    def on_user_input(*_):
        with stdin_lock:
            if not paused.is_set() and not runner.kill.stopped:
                paused.set()
                emit({"event": "paused"})

    def on_kill() -> None:
        stop_requested.set()
        emit({"event": "stopped"})

    monitor = UserInputMonitor(runner.kill, on_user_input=on_user_input, on_kill=on_kill)
    reader_thread = threading.Thread(target=stdin_reader, daemon=True)
    reader_thread.start()

    try:
        monitor.start()
        if monitor.error:
            emit({"event": "result", "status": "monitor_error", "message": "无法启动鼠标/Esc 急停监听，已中止。"})
            return
        emit({"event": "ready"})

        def capture_window_frame() -> tuple[Frame, tuple[int, int, int, int]] | None:
            captured = isolator.capture_window_only()
            if captured is None:
                return None
            win_img, rect = captured
            left, top, width, height = rect
            return runner.build_frame(annotate_window_grid(win_img), left, top, width, height), rect

        async def capture_next_frame() -> Frame | None:
            captured = capture_window_frame()
            return None if captured is None else captured[0]

        max_turns = max(2, min(12, int(args.max_turns)))
        goal = f"在 {args.app} 搜索并播放「{args.query}」"
        history_lines: list[str] = []
        last_track_hint = ""

        for turn in range(1, max_turns + 1):
            while paused.is_set() and not stop_requested.is_set() and not runner.kill.stopped:
                await asyncio.sleep(0.08)
            if stop_requested.is_set() or runner.kill.stopped:
                emit({"event": "result", "status": "cancelled", "message": "已停止本次音乐搜播。"})
                return

            captured = capture_window_frame()
            if captured is None:
                emit({"event": "result", "status": "window_lost", "message": f"{args.app} 窗口已失焦、最小化或关闭，已停止操作。"})
                return
            frame, (left, top, width, height) = captured

            if args.dry_run:
                emit({"event": "result", "status": "dry_run_ok", "message": f"已完成 {args.app} 窗口隔离采集演练（{width}x{height}），未发送任何输入。"})
                return

            messages = build_planner_messages(args.app, args.query, args.mood, history_lines, turn, max_turns)
            try:
                action_obj = await call_vision_model(provider, messages, frame)
            except Exception as ex:
                emit({"event": "result", "status": "provider_error", "message": f"视觉规划接口调用失败：{ex}"})
                return

            if paused.is_set():
                continue
            if stop_requested.is_set() or runner.kill.stopped:
                emit({"event": "result", "status": "cancelled", "message": "已停止本次音乐搜播。"})
                return
            if not action_obj:
                emit({"event": "result", "status": "parse_error", "message": "视觉模型未返回有效动作 JSON，已停止。"})
                return

            if action_obj.get("track_hint"):
                last_track_hint = str(action_obj.get("track_hint")).strip()

            # 执行前再次校验窗口未移动/未失焦
            if isolator.get_verified_rect() != (left, top, width, height):
                emit({"event": "result", "status": "window_changed", "message": f"{args.app} 窗口位置或前台状态已变化，已废弃旧帧并停止。"})
                return

            action_name = str(action_obj.get("action") or "").strip().lower()
            if action_name in ("search", "type"):
                # 搜索词必须先清空旧内容再输入：核验窗口/搜索框/焦点后才发按键，下一帧核对内容。
                status, detail = await runner.perform_search(
                    frame=frame,
                    goal=goal,
                    query=str(action_obj.get("text") or ""),
                    probe=lambda f: probe_search_box_with_model(provider, f, args.app),
                    capture_next=capture_next_frame,
                    window_ok=lambda: isolator.get_verified_rect() == (left, top, width, height),
                )
            else:
                status, detail = await runner.validate_and_execute_step(action_obj, frame, goal)
            emit({"event": "step", "turn": turn, "status": status, "detail": detail})
            if status == "done":
                emit({"event": "result", "status": "done", "track_hint": last_track_hint, "message": detail})
                return
            if status == "search_verified":
                history_lines.append(f"第{turn}步: 搜索框已清空并输入 {action_obj.get('text')}，下一帧核对一致，下一步回车搜索")
                await asyncio.sleep(0.4)
                continue
            if status == "focus_unclear":
                history_lines.append(f"第{turn}步: 搜索框焦点不明确，未发送任何按键，请先点击搜索框再提交 search")
                await asyncio.sleep(0.3)
                continue
            if status in ("blocked_paywall", "blocked_login", "outside", "occluded", "gate_blocked", "stopped", "exec_error", "invalid",
                          "input_mismatch", "no_response", "search_box_missing", "window_changed", "window_lost"):
                emit({"event": "result", "status": status, "message": detail})
                return

            history_lines.append(f"第{turn}步: {action_obj.get('action')} -> {detail}")
            await asyncio.sleep(0.75)

        emit({"event": "result", "status": "max_turns", "track_hint": last_track_hint, "message": "已达到最大操作轮次，等待媒体状态核验。"})
    finally:
        monitor.stop()
        runner.close()


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="Window-isolated Freefall 0.3.2 music search agent")
    p.add_argument("--self-test", action="store_true")
    p.add_argument("--check", action="store_true")
    p.add_argument("--run", action="store_true")
    p.add_argument("--dry-run", action="store_true")
    p.add_argument("--hwnd", type=int, default=0)
    p.add_argument("--pid", type=int, default=0)
    p.add_argument("--process-name", type=str, default="")
    p.add_argument("--app", type=str, default="QQ 音乐")
    p.add_argument("--query", type=str, default="")
    p.add_argument("--mood", type=str, default="")
    p.add_argument("--max-turns", type=int, default=8)
    p.add_argument("--provider", type=str, default="")
    p.add_argument("--base-url", type=str, default="")
    return p.parse_args()


async def main() -> None:
    args = parse_args()
    if args.self_test:
        await run_self_test()
        return
    if args.check:
        if freefall.__version__ != "0.3.2":
            raise RuntimeError("version")
        print("ready", flush=True)
        return
    if args.run:
        await run_live_session(args)


if __name__ == "__main__":
    asyncio.run(main())
