# -*- coding: utf-8 -*-
"""
DesktopAssistant 独立离线语音监听子进程（Stage A0+）
- 严禁读取或引用 Startup_Animation（小维）目录任何文件与模型
- 仅从本目录 ./lib 加载隔离依赖，从 ./models 加载独立 Paraformer + Silero VAD 模型
- 唤醒前音频纯内存处理并立即丢弃，绝不写盘、绝不上传云端
"""

import argparse
import ctypes
import json
import math
import os
import queue
import re
import struct
import sys
import threading
import time
import wave

BASE_DIR = os.path.dirname(os.path.abspath(__file__))
LIB_DIR = os.path.join(BASE_DIR, "lib")
MODELS_DIR = os.path.join(BASE_DIR, "models")

if os.path.isdir(LIB_DIR) and LIB_DIR not in sys.path:
    sys.path.insert(0, LIB_DIR)

if sys.platform == "win32":
    try:
        sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)
        sys.stderr.reconfigure(encoding="utf-8", line_buffering=True)
        sys.stdin.reconfigure(encoding="utf-8-sig")
    except Exception:
        pass

DEFAULT_WAKE_WORDS = [
    "嘿贾维斯",
    "嗨贾维斯",
    "你好贾维斯",
    "贾维斯",
    # 常见离线 ASR 谐音纠偏
    "黑贾维斯",
    "嘿加维斯",
    "嘿家维斯",
    "嘿嘉维斯",
    "嗨加维斯",
    "嗨家维斯",
    "嗨嘉维斯",
    "黑加维斯",
    "你好加维斯",
    "加维斯",
    "嘿夏维斯",
    "夏维斯",
    "嘿javvis",
    "javvis",
    "hey jarvis",
    "jarvis",
]

DISMISS_WORDS = [
    "好了",
    "退下",
    "没事了",
    "不用了",
    "结束",
    "关闭",
    "再见",
    "算了",
]

INTERRUPT_LEADING_FILLERS = [
    "好了",
    "行了",
    "先",
    "请",
    "麻烦",
    "给我",
    "帮我",
]

STOP_SPEECH_PHRASES = set(
    [
        "不用说了",
        "别说了",
        "不要说了",
        "不用再说了",
        "别再说了",
        "不用念了",
        "别念了",
        "不要念了",
        "不用读了",
        "别读了",
        "停止播报",
        "停播",
        "停止朗读",
        "停止说话",
        "停嘴",
        "闭嘴",
        "够了",
        "好了够了",
        "安静",
        "安静点",
        "闭嘴吧",
        "别说了吧",
        "不用说了吧",
    ]
)

CANCEL_TASK_PHRASES = set(
    [
        "取消任务",
        "停止任务",
        "终止任务",
        "中断任务",
        "取消操作",
        "停止操作",
        "停止执行",
        "取消执行",
        "停止组合",
        "别做了",
        "不要做了",
        "不用做了",
        "取消吧",
        "算了取消",
        "算了取消吧",
        "停止",
        "取消",
        "停下",
        "停下来",
    ]
)

PUNCT_RE = re.compile(r"[\s,，。\.!！\?？、;；:：\"'“”‘’\-—~·]+")


def emit(event_type, **payload):
    data = {"type": event_type}
    data.update(payload)
    sys.stdout.write(json.dumps(data, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def normalize_text(text):
    if not text:
        return ""
    return PUNCT_RE.sub("", text.strip().lower())


def match_wake_phrase(text, wake_words=None):
    """
    检查离线识别文本是否命中唤醒词，支持一口气连说拆分。
    返回 (triggered: bool, matched_wake: str, command: str)
    """
    if not text or not text.strip():
        return False, "", ""

    words = wake_words if wake_words else DEFAULT_WAKE_WORDS
    # 按归一化长度降序，确保“嘿贾维斯”优先于“贾维斯”
    norm_pairs = []
    for w in words:
        nw = normalize_text(w)
        if nw:
            norm_pairs.append((nw, w))
    norm_pairs.sort(key=lambda item: len(item[0]), reverse=True)

    raw = text.strip()
    # 建立归一化字符到原串下标的映射，便于保留命令原文标点/空格
    norm_chars = []
    index_map = []
    for idx, ch in enumerate(raw):
        if PUNCT_RE.match(ch):
            continue
        norm_chars.append(ch.lower())
        index_map.append(idx)
    norm_str = "".join(norm_chars)

    for nw, orig_w in norm_pairs:
        pos = norm_str.find(nw)
        # 唤醒词应在句首或前 3 个字以内（允许轻微口头语如“喂/诶”）
        if 0 <= pos <= 3:
            end_norm_idx = pos + len(nw)
            if end_norm_idx >= len(index_map):
                cmd = ""
            else:
                orig_cut = index_map[end_norm_idx]
                cmd = raw[orig_cut:].lstrip(" ,，。!！?？、:：;；-—")
            return True, orig_w, cmd

    return False, "", ""


def is_dismiss_phrase(text):
    norm = normalize_text(text)
    if not norm:
        return False
    for d in DISMISS_WORDS:
        if norm == normalize_text(d):
            return True
    return False


def classify_interrupt_phrase(text, wake_words=None):
    """
    严格识别播放中的停止口令：区分 stop_speech（「不用说了」）与 cancel_task（「取消任务」）。
    返回 (action: str, had_wake_prefix: bool)；普通指令与播报回声片段一律返回 ("", False)。
    """
    if not text or not text.strip():
        return "", False

    candidate = text.strip()
    triggered, _, cmd = match_wake_phrase(candidate, wake_words)
    had_wake = False
    if triggered:
        had_wake = True
        candidate = cmd

    norm = normalize_text(candidate)
    if not norm:
        return "", had_wake

    if norm in STOP_SPEECH_PHRASES:
        return "stop_speech", had_wake
    if norm in CANCEL_TASK_PHRASES:
        return "cancel_task", had_wake

    for filler in INTERRUPT_LEADING_FILLERS:
        if len(norm) > len(filler) and norm.startswith(filler):
            rest = norm[len(filler) :]
            if rest in STOP_SPEECH_PHRASES:
                return "stop_speech", had_wake
            if rest in CANCEL_TASK_PHRASES:
                return "cancel_task", had_wake

    return "", had_wake


def is_likely_playback_echo(text, echo_hints, had_wake_prefix=False):
    """若无显式唤醒词前缀且识别文本与当前正播报的非私密文本高度重合，则按回声抑制。"""
    if had_wake_prefix or not echo_hints:
        return False
    norm = normalize_text(text)
    if not norm:
        return False
    for hint in echo_hints:
        nh = normalize_text(hint)
        if not nh:
            continue
        if norm == nh:
            return True
        if len(norm) >= 4 and norm in nh and len(nh) - len(norm) <= 4:
            return True
    return False


def get_process_metrics():
    """零第三方依赖获取 Windows 当前进程 RSS(MiB) 与 CPU(ms)。"""
    rss_mb = 0.0
    cpu_ms = 0.0
    if sys.platform != "win32":
        return rss_mb, cpu_ms
    try:
        class PROCESS_MEMORY_COUNTERS(ctypes.Structure):
            _fields_ = [
                ("cb", ctypes.c_ulong),
                ("PageFaultCount", ctypes.c_ulong),
                ("PeakWorkingSetSize", ctypes.c_size_t),
                ("WorkingSetSize", ctypes.c_size_t),
                ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
                ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                ("PagefileUsage", ctypes.c_size_t),
                ("PeakPagefileUsage", ctypes.c_size_t),
            ]

        class FILETIME(ctypes.Structure):
            _fields_ = [
                ("dwLowDateTime", ctypes.c_uint32),
                ("dwHighDateTime", ctypes.c_uint32),
            ]

        kernel32 = ctypes.windll.kernel32
        psapi = ctypes.windll.psapi
        kernel32.GetCurrentProcess.restype = ctypes.c_void_p
        psapi.GetProcessMemoryInfo.argtypes = [
            ctypes.c_void_p,
            ctypes.c_void_p,
            ctypes.c_ulong,
        ]
        psapi.GetProcessMemoryInfo.restype = ctypes.c_int
        kernel32.GetProcessTimes.argtypes = [
            ctypes.c_void_p,
            ctypes.c_void_p,
            ctypes.c_void_p,
            ctypes.c_void_p,
            ctypes.c_void_p,
        ]
        kernel32.GetProcessTimes.restype = ctypes.c_int
        handle = kernel32.GetCurrentProcess()

        pmc = PROCESS_MEMORY_COUNTERS()
        pmc.cb = ctypes.sizeof(pmc)
        if psapi.GetProcessMemoryInfo(handle, ctypes.byref(pmc), pmc.cb):
            rss_mb = round(pmc.WorkingSetSize / (1024.0 * 1024.0), 2)

        creation = FILETIME()
        exit_t = FILETIME()
        kernel_t = FILETIME()
        user_t = FILETIME()
        if kernel32.GetProcessTimes(
            handle,
            ctypes.byref(creation),
            ctypes.byref(exit_t),
            ctypes.byref(kernel_t),
            ctypes.byref(user_t),
        ):
            k = (kernel_t.dwHighDateTime << 32) | kernel_t.dwLowDateTime
            u = (user_t.dwHighDateTime << 32) | user_t.dwLowDateTime
            cpu_ms = round((k + u) / 10000.0, 2)
    except Exception:
        pass
    return rss_mb, cpu_ms


def discover_models(models_dir):
    vad_path = None
    paraformer_model = None
    tokens_path = None

    if not os.path.isdir(models_dir):
        return vad_path, paraformer_model, tokens_path

    for root, _, files in os.walk(models_dir):
        for fname in files:
            low = fname.lower()
            full = os.path.join(root, fname)
            if low == "silero_vad.onnx" and vad_path is None:
                vad_path = full
            elif low == "tokens.txt":
                # 优先选择包含 model.int8.onnx 或 model.onnx 的 Paraformer 目录
                int8_candidate = os.path.join(root, "model.int8.onnx")
                fp32_candidate = os.path.join(root, "model.onnx")
                if os.path.isfile(int8_candidate):
                    tokens_path = full
                    paraformer_model = int8_candidate
                elif os.path.isfile(fp32_candidate) and paraformer_model is None:
                    tokens_path = full
                    paraformer_model = fp32_candidate

    return vad_path, paraformer_model, tokens_path


def load_sherpa_engine(models_dir, num_threads=2):
    try:
        import numpy as np
        import sherpa_onnx
    except ImportError as exc:
        raise RuntimeError(
            "缺少隔离 Python 依赖（请在 listener 目录运行 setup_listener.ps1 安装到 ./lib）：%s"
            % exc
        )

    vad_path, model_path, tokens_path = discover_models(models_dir)
    if not model_path or not tokens_path:
        raise RuntimeError(
            "未在 %s 找到 Paraformer 中文模型（model.int8.onnx/model.onnx 与 tokens.txt）。请运行 setup_listener.ps1 下载独立模型。"
            % models_dir
        )
    if not vad_path:
        raise RuntimeError(
            "未在 %s 找到 silero_vad.onnx。请运行 setup_listener.ps1 下载独立模型。"
            % models_dir
        )

    t0 = time.perf_counter()
    recognizer = sherpa_onnx.OfflineRecognizer.from_paraformer(
        paraformer=model_path,
        tokens=tokens_path,
        num_threads=num_threads,
        sample_rate=16000,
        feature_dim=80,
        decoding_method="greedy_search",
        provider="cpu",
    )

    vad_config = sherpa_onnx.VadModelConfig()
    vad_config.silero_vad.model = vad_path
    vad_config.silero_vad.threshold = 0.5
    vad_config.silero_vad.min_silence_duration = 0.45
    vad_config.silero_vad.min_speech_duration = 0.25
    vad_config.silero_vad.window_size = 512
    vad_config.sample_rate = 16000
    vad_config.num_threads = 1
    vad_config.provider = "cpu"
    vad = sherpa_onnx.VoiceActivityDetector(vad_config, buffer_size_in_seconds=30)

    load_ms = int((time.perf_counter() - t0) * 1000)
    return sherpa_onnx, np, recognizer, vad, model_path, load_ms


def decode_samples(recognizer, np_mod, samples, sample_rate=16000):
    arr = np_mod.asarray(samples, dtype=np_mod.float32)
    if arr.size == 0 or float(np_mod.max(np_mod.abs(arr))) < 0.004:
        return ""
    stream = recognizer.create_stream()
    stream.accept_waveform(sample_rate, arr)
    recognizer.decode_stream(stream)
    return (stream.result.text or "").strip()


def read_wav_mono_16k(wav_path, np_mod):
    with wave.open(wav_path, "rb") as wf:
        channels = wf.getnchannels()
        sampwidth = wf.getsampwidth()
        framerate = wf.getframerate()
        nframes = wf.getnframes()
        raw = wf.readframes(nframes)

    if sampwidth != 2:
        raise ValueError("仅支持 16-bit PCM WAV 文件，当前 sampwidth=%d" % sampwidth)

    data = np_mod.frombuffer(raw, dtype=np_mod.int16).astype(np_mod.float32) / 32768.0
    if channels > 1:
        data = data.reshape(-1, channels).mean(axis=1)

    if framerate != 16000 and data.size > 0:
        # 线性重采样至 16kHz（零额外依赖）
        duration = float(data.size) / float(framerate)
        target_len = max(1, int(round(duration * 16000.0)))
        old_idx = np_mod.linspace(0.0, data.size - 1, num=data.size)
        new_idx = np_mod.linspace(0.0, data.size - 1, num=target_len)
        data = np_mod.interp(new_idx, old_idx, data).astype(np_mod.float32)

    return data


def compute_level(samples_chunk, np_mod):
    if samples_chunk is None or samples_chunk.size == 0:
        return 0
    rms = float(np_mod.sqrt(np_mod.mean(samples_chunk * samples_chunk)))
    # 映射到 0..100 直观电平
    val = int(min(100, max(0, round(rms * 420.0))))
    return val


def reset_vad(vad):
    if vad is None:
        return
    if hasattr(vad, "reset"):
        vad.reset()
    elif hasattr(vad, "clear"):
        vad.clear()


class ListenerRuntime(object):
    def __init__(self, args):
        self.args = args
        self.mode = args.mode
        self.resume_delay_sec = max(0.05, args.resume_delay_ms / 1000.0)
        self.followup_window_sec = 10.0
        self.decision_until = 0.0
        self.decision_generation = 0
        self.wake_words = (
            [w.strip() for w in args.wake_words.split(",") if w.strip()]
            if args.wake_words
            else list(DEFAULT_WAKE_WORDS)
        )
        # 追加默认谐音（去重）
        for w in DEFAULT_WAKE_WORDS:
            if w not in self.wake_words:
                self.wake_words.append(w)

        self.stop_event = threading.Event()
        self.cmd_queue = queue.Queue()
        self.audio_queue = queue.Queue(maxsize=256)

        self.holding = False
        self.resume_after = 0.0
        self.followup_until = 0.0
        self.barge_in_active = False
        self.barge_in_generation = 0
        self.barge_in_echo_hints = []
        self.barge_in_min_rms = 0.015
        self.ptt_active = False
        self.ptt_chunks = []

        self.segments_count = 0
        self.wakes_count = 0
        self.last_level_ts = 0.0
        self.sd_stream = None

    def _start_stdin_reader(self):
        def reader():
            for line in sys.stdin:
                line = line.strip()
                if not line:
                    continue
                self.cmd_queue.put(line)
                if line == "quit" or '"quit"' in line:
                    break
            self.cmd_queue.put("quit")

        t = threading.Thread(target=reader, daemon=True)
        t.start()

    def _open_mic(self, sd_mod):
        if self.sd_stream is not None:
            return
        if sd_mod is None:
            raise RuntimeError("sounddevice 模块不可用")

        def callback(indata, frames, time_info, status):
            if self.stop_event.is_set():
                return
            chunk = indata[:, 0].copy()
            try:
                self.audio_queue.put_nowait(chunk)
            except queue.Full:
                try:
                    self.audio_queue.get_nowait()
                    self.audio_queue.put_nowait(chunk)
                except Exception:
                    pass

        stream = None
        try:
            stream = sd_mod.InputStream(
                samplerate=16000,
                channels=1,
                dtype="float32",
                blocksize=512,
                callback=callback,
            )
            stream.start()
            self.sd_stream = stream
        except Exception:
            if stream is not None:
                try:
                    stream.stop()
                except Exception:
                    pass
                try:
                    stream.close()
                except Exception:
                    pass
            self.sd_stream = None
            raise

    def _open_boot_mic(self, sd_mod):
        """启动阶段打开麦克风（仅 voice 模式），失败统一捕获、不退出进程并上报 error + idle。"""
        if self.mode != "voice":
            return False
        try:
            self._open_mic(sd_mod)
            return True
        except Exception as exc:
            self.ptt_active = False
            self.ptt_chunks = []
            emit("error", code="mic_open_failed", message="打开麦克风失败：%s" % exc)
            return False

    def _close_mic(self):
        if self.sd_stream is not None:
            try:
                self.sd_stream.stop()
                self.sd_stream.close()
            except Exception:
                pass
            self.sd_stream = None
        while not self.audio_queue.empty():
            try:
                self.audio_queue.get_nowait()
            except queue.Empty:
                break

    def _drain_audio_queue(self):
        while not self.audio_queue.empty():
            try:
                self.audio_queue.get_nowait()
            except queue.Empty:
                break

    def _decision_event(self, generation, text, latency_ms):
        if generation != self.decision_generation or time.monotonic() >= self.decision_until:
            return None
        return dict(text=text, source="decision", generation=generation, latency_ms=latency_ms)

    def _process_barge_in_segment(self, generation, text, latency_ms, seg_rms=None):
        """
        播放期间的专用打断识别：仅放行明确停止口令，绝不恢复普通指令识别；
        校验 generation、能量门槛与回声提示，命中后单次触发并进入回声屏蔽期。
        """
        if not self.barge_in_active or generation != self.barge_in_generation:
            return None
        if seg_rms is not None and seg_rms < self.barge_in_min_rms:
            return None
        action, had_wake = classify_interrupt_phrase(text, self.wake_words)
        if not action:
            return None
        if is_likely_playback_echo(text, self.barge_in_echo_hints, had_wake):
            return None

        self.barge_in_active = False
        self.barge_in_echo_hints = []
        self.resume_after = time.monotonic() + self.resume_delay_sec
        self._drain_audio_queue()
        return dict(
            action=action,
            text=text,
            generation=generation,
            latency_ms=latency_ms,
        )

    def _handle_command(self, raw_cmd, sd_mod, recognizer, vad, np_mod):
        cmd_name = raw_cmd.lstrip("\ufeff").strip()
        cmd_arg = ""
        generation = 0
        cmd_obj = None
        if cmd_name.startswith("{"):
            try:
                cmd_obj = json.loads(cmd_name)
                cmd_name = str(cmd_obj.get("cmd", "")).strip().lower()
                cmd_arg = str(cmd_obj.get("remaining_ms", cmd_obj.get("arg", ""))).strip()
                generation = int(cmd_obj.get("generation", 0) or 0)
            except Exception:
                return
        else:
            parts = cmd_name.split(None, 1)
            cmd_name = parts[0].lower()
            cmd_arg = parts[1].strip() if len(parts) > 1 else ""

        if cmd_name == "quit":
            self.barge_in_active = False
            self.stop_event.set()
            return

        if cmd_name == "barge_in":
            active = False
            echo_text = ""
            if cmd_obj is not None:
                active = bool(cmd_obj.get("active", False))
                echo_text = str(cmd_obj.get("echo_text", "") or "").strip()
            else:
                active = cmd_arg in ("1", "on", "true")

            if active:
                # 严守关麦/快捷键红线：仅在 voice 模式且麦克风已开启时才启用播报打断监听，绝不主动开麦
                if self.mode == "voice" and self.sd_stream is not None:
                    self.holding = False
                    self.followup_until = 0.0
                    self.decision_until = 0.0
                    self.decision_generation = 0
                    self.barge_in_active = True
                    self.barge_in_generation = generation if generation > 0 else (self.barge_in_generation + 1)
                    self.barge_in_echo_hints = [echo_text] if echo_text else []
                    reset_vad(vad)
                    self._drain_audio_queue()
                    emit("state", state="barge_in")
            else:
                if generation == 0 or generation == self.barge_in_generation:
                    self.barge_in_active = False
                    self.barge_in_echo_hints = []
                    self.resume_after = time.monotonic() + self.resume_delay_sec
                    reset_vad(vad)
                    self._drain_audio_queue()
                    emit("state", state="listening" if (self.mode == "voice" and self.sd_stream is not None) else "idle")
            return

        if cmd_name == "barge_in_hint":
            if self.barge_in_active and (generation == 0 or generation == self.barge_in_generation):
                echo_text = str((cmd_obj or {}).get("echo_text", "") or "").strip()
                if echo_text:
                    self.barge_in_echo_hints.append(echo_text)
                    if len(self.barge_in_echo_hints) > 4:
                        self.barge_in_echo_hints = self.barge_in_echo_hints[-4:]
            return

        if cmd_name == "listen_decision":
            # 只续听现有语音模式，丢弃播报期间累积的音频，不因识别到声音延长截止时间。
            if self.mode == "voice" and cmd_arg.isdecimal() and len(cmd_arg) <= 5:
                remaining = min(15000, int(cmd_arg))
                self.barge_in_active = False
                self.barge_in_echo_hints = []
                self.followup_until = 0.0
                self.decision_generation = generation if remaining else 0
                self.decision_until = time.monotonic() + remaining / 1000.0 if remaining else 0.0
                # reset 还会清除跨段的 VAD 内部状态，不把上一轮残留语音带进新确认。
                reset_vad(vad)
                self._drain_audio_queue()
            return

        if cmd_name == "hold":
            self.holding = True
            self.barge_in_active = False
            self.barge_in_echo_hints = []
            self.resume_after = 0.0
            reset_vad(vad)
            emit("state", state="holding")
            return

        if cmd_name == "resume":
            self.holding = False
            self.barge_in_active = False
            self.barge_in_echo_hints = []
            self.resume_after = time.monotonic() + self.resume_delay_sec
            reset_vad(vad)
            emit("state", state="listening" if self.mode == "voice" else "idle")
            return

        if cmd_name == "followup":
            # 6–12 秒免唤醒续听窗口：仅在 voice 模式且麦克风已开启时生效，保留 resume_after 回声屏蔽
            if self.mode == "voice" and self.sd_stream is not None and not self.holding and not self.barge_in_active:
                try:
                    ms = int(cmd_arg) if cmd_arg.isdecimal() else 8000
                except Exception:
                    ms = 8000
                ms = max(0, min(12000, ms))
                if ms == 0:
                    self.followup_until = 0.0
                    emit("state", state="listening")
                else:
                    base_ts = max(time.monotonic(), self.resume_after)
                    self.followup_until = base_ts + ms / 1000.0
                    reset_vad(vad)
                    self._drain_audio_queue()
                    emit("state", state="followup")
            return

        if cmd_name == "mode":
            new_mode = cmd_arg.lower()
            if new_mode in ("voice", "hotkey"):
                self.mode = new_mode
                self.decision_until = 0.0
                self.decision_generation = 0
                self.barge_in_active = False
                self.barge_in_echo_hints = []
                self.ptt_active = False
                self.ptt_chunks = []
                self.followup_until = 0.0
                reset_vad(vad)
                if self.mode == "voice":
                    try:
                        self._open_mic(sd_mod)
                    except Exception as exc:
                        self.ptt_active = False
                        self._close_mic()
                        emit("error", code="mic_open_failed", message="打开麦克风失败：%s" % exc)
                        emit("state", state="idle")
                        return
                    emit("state", state="listening")
                else:
                    self._close_mic()
                    emit("state", state="idle")
            return

        if cmd_name == "ptt_start":
            self.ptt_chunks = []
            try:
                self._open_mic(sd_mod)
            except Exception as exc:
                self.ptt_active = False
                self.ptt_chunks = []
                emit("error", code="mic_open_failed", message="打开麦克风失败：%s" % exc)
                emit("state", state="idle")
                return
            self.ptt_active = True
            emit("state", state="hotkey_recording")
            return

        if cmd_name == "ptt_stop":
            if self.ptt_active:
                self.ptt_active = False
                if self.mode == "hotkey":
                    self._close_mic()
                if self.ptt_chunks:
                    t0 = time.perf_counter()
                    merged = np_mod.concatenate(self.ptt_chunks)
                    self.ptt_chunks = []
                    text = decode_samples(recognizer, np_mod, merged, 16000)
                    latency_ms = int((time.perf_counter() - t0) * 1000)
                    self.segments_count += 1
                    emit("transcript", text=text, source="hotkey", latency_ms=latency_ms)
                else:
                    emit("transcript", text="", source="hotkey", latency_ms=0)
                emit("state", state="listening" if self.mode == "voice" else "idle")
            return

        if cmd_name == "stats":
            rss_mb, cpu_ms = get_process_metrics()
            emit(
                "stats",
                rss_mb=rss_mb,
                cpu_ms=cpu_ms,
                segments=self.segments_count,
                wakes=self.wakes_count,
                mode=self.mode,
            )
            return

    def run(self):
        try:
            import sounddevice as sd
        except ImportError as exc:
            emit(
                "error",
                code="missing_sounddevice",
                message="缺少 sounddevice（请运行 setup_listener.ps1 安装到 ./lib）：%s" % exc,
            )
            return 2

        try:
            _, np_mod, recognizer, vad, model_path, load_ms = load_sherpa_engine(MODELS_DIR)
        except Exception as exc:
            emit("error", code="model_load_failed", message=str(exc))
            return 3

        self._start_stdin_reader()
        rss_mb, _ = get_process_metrics()

        try:
            boot_mic_ok = self._open_boot_mic(sd)
            effective_ready_mode = "voice" if (self.mode == "voice" and boot_mic_ok) else "hotkey"
            emit(
                "ready",
                mode=effective_ready_mode,
                model=os.path.basename(os.path.dirname(model_path)),
                rss_mb=rss_mb,
                load_ms=load_ms,
            )
            emit("state", state="listening" if (self.mode == "voice" and boot_mic_ok) else "idle")

            while not self.stop_event.is_set():
                # 优先处理控制命令
                while True:
                    try:
                        cmd = self.cmd_queue.get_nowait()
                    except queue.Empty:
                        break
                    self._handle_command(cmd, sd, recognizer, vad, np_mod)
                    if self.stop_event.is_set():
                        break

                if self.stop_event.is_set():
                    break

                try:
                    chunk = self.audio_queue.get(timeout=0.05)
                except queue.Empty:
                    if self.followup_until > 0 and time.monotonic() > self.followup_until:
                        self.followup_until = 0.0
                        emit("state", state="listening" if self.mode == "voice" else "idle")
                    continue

                now = time.monotonic()
                if self.holding or now < self.resume_after:
                    continue

                # 推送电平（约每 90ms）
                if self.ptt_active or self.followup_until > now:
                    if now - self.last_level_ts >= 0.09:
                        self.last_level_ts = now
                        emit("level", value=compute_level(chunk, np_mod))

                if self.ptt_active:
                    self.ptt_chunks.append(chunk)
                    continue

                if self.mode != "voice" or self.sd_stream is None:
                    continue

                if self.decision_until and now >= self.decision_until:
                    self.decision_until = 0.0
                    self.decision_generation = 0
                    reset_vad(vad)
                vad.accept_waveform(chunk)
                while not vad.empty():
                    # sherpa-onnx 2.0.x 的 vad.front 为底层队列头视图，必须在 pop() 前拷贝样本
                    seg_samples = np_mod.array(vad.front.samples, dtype=np_mod.float32, copy=True)
                    vad.pop()
                    decision = self.decision_until
                    generation = self.decision_generation
                    barge_in = self.barge_in_active
                    barge_gen = self.barge_in_generation
                    t0 = time.perf_counter()
                    text = decode_samples(recognizer, np_mod, seg_samples, 16000)
                    latency_ms = int((time.perf_counter() - t0) * 1000)
                    if not text:
                        continue
                    self.segments_count += 1

                    if barge_in:
                        seg_rms = float(np_mod.sqrt(np_mod.mean(seg_samples * seg_samples))) if seg_samples.size > 0 else 0.0
                        interrupt_ev = self._process_barge_in_segment(barge_gen, text, latency_ms, seg_rms)
                        if interrupt_ev is not None:
                            reset_vad(vad)
                            emit("interrupt", **interrupt_ev)
                            emit("state", state="listening" if (self.mode == "voice" and self.sd_stream is not None) else "idle")
                        continue

                    if decision:
                        event = self._decision_event(generation, text, latency_ms)
                        if event is not None:
                            emit("transcript", **event)
                        continue
                    triggered, matched_wake, cmd_text = match_wake_phrase(text, self.wake_words)
                    if triggered:
                        self.wakes_count += 1
                        self.followup_until = time.monotonic() + self.followup_window_sec
                        emit(
                            "wake",
                            raw=text,
                            wake=matched_wake,
                            command=cmd_text,
                            latency_ms=latency_ms,
                        )
                        emit("state", state="followup")
                    elif self.followup_until > time.monotonic():
                        if is_dismiss_phrase(text):
                            self.followup_until = 0.0
                            emit("transcript", text=text, source="dismiss", latency_ms=latency_ms)
                            emit("state", state="listening")
                        else:
                            self.followup_until = time.monotonic() + self.followup_window_sec
                            emit("transcript", text=text, source="followup", latency_ms=latency_ms)
                    else:
                        # 唤醒前不上传，仅在探针 verbose 模式下输出本地丢弃的调试片段
                        if self.args.verbose:
                            emit("ignored", text=text, latency_ms=latency_ms)
        finally:
            self._close_mic()
            emit("state", state="stopped")
        return 0


def run_unit_tests():
    # 1. 纯唤醒词
    ok, w, cmd = match_wake_phrase("嘿，贾维斯！")
    assert ok and w == "嘿贾维斯" and cmd == "", (ok, w, cmd)

    # 2. 一口气连说
    ok, w, cmd = match_wake_phrase("嘿，贾维斯，明天杭州会下雨吗？")
    assert ok and cmd == "明天杭州会下雨吗？", (ok, w, cmd)

    # 3. 谐音纠偏 + 打开软件
    ok, w, cmd = match_wake_phrase("黑加维斯打开微信")
    assert ok and cmd == "打开微信", (ok, w, cmd)

    # 4. 非唤醒语句不误触
    ok, w, cmd = match_wake_phrase("今天天气真不错，我想听首歌")
    assert not ok and cmd == "", (ok, w, cmd)

    # 5. 句尾提到贾维斯（位置 > 3）不误触
    ok, w, cmd = match_wake_phrase("刚才那部电影里的管家叫贾维斯")
    assert not ok, (ok, w, cmd)

    # 6. 结束词检测
    assert is_dismiss_phrase("好了。")
    assert is_dismiss_phrase("退下")
    assert not is_dismiss_phrase("打开微信")

    runtime = ListenerRuntime(argparse.Namespace(mode="voice", resume_delay_ms=100, wake_words=""))
    runtime.audio_queue.put_nowait("合成音频")
    before = time.monotonic()
    runtime._handle_command('{"cmd":"listen_decision","remaining_ms":1300}', None, None, [], None)
    assert before < runtime.decision_until <= time.monotonic() + 1.3 and runtime.audio_queue.empty()
    runtime._handle_command("listen_decision 0", None, None, [], None)
    assert runtime.decision_until == 0
    runtime.mode = "hotkey"
    runtime._handle_command("listen_decision 1000", None, None, [], None)
    assert runtime.decision_until == 0 and runtime.sd_stream is None
    # 两次续听之间迟到的转写不得套用新序号，取消后也不再出队。
    runtime.mode = "voice"
    runtime._handle_command('{"cmd":"listen_decision","remaining_ms":1300,"generation":7}', None, None, [], None)
    old = runtime.decision_generation
    assert old == 7 and runtime._decision_event(old, "确认发送", 15)["generation"] == 7
    runtime._handle_command('{"cmd":"listen_decision","remaining_ms":900,"generation":8}', None, None, [], None)
    assert runtime._decision_event(old, "确认发送", 15) is None
    assert runtime._decision_event(8, "取消", 15)["source"] == "decision"
    runtime._handle_command('{"cmd":"listen_decision","remaining_ms":0,"generation":9}', None, None, [], None)
    assert runtime._decision_event(8, "确认发送", 15) is None

    # 7. 模拟 sherpa-onnx 2.0.x 仅有 reset() 无 clear() 的 VAD，以及带 UTF-8 BOM 的控制指令
    class ResetOnlyVad(object):
        def __init__(self):
            self.resets = 0
        def reset(self):
            self.resets += 1

    class FakeStream(object):
        def __init__(self):
            self.started = False
            self.closed = False
        def start(self):
            self.started = True
        def stop(self):
            self.closed = True
        def close(self):
            self.closed = True

    class FakeSd(object):
        def InputStream(self, **kwargs):
            return FakeStream()

    vad_stub = ResetOnlyVad()
    rt_switch = ListenerRuntime(argparse.Namespace(mode="hotkey", resume_delay_ms=100, wake_words=""))
    rt_switch._handle_command("\ufeffmode voice", FakeSd(), None, vad_stub, None)
    assert rt_switch.mode == "voice" and rt_switch.sd_stream is not None and vad_stub.resets == 1
    rt_switch._handle_command("\ufeffhold", None, None, vad_stub, None)
    assert rt_switch.holding and vad_stub.resets == 2
    rt_switch._handle_command("resume", None, None, vad_stub, None)
    assert not rt_switch.holding and vad_stub.resets == 3
    rt_switch._handle_command("mode hotkey", FakeSd(), None, vad_stub, None)
    assert rt_switch.mode == "hotkey" and rt_switch.sd_stream is None and vad_stub.resets == 4

    # 8. 模拟麦克风权限拒绝/start() 异常：_open_mic 清理失败流、ptt_start/mode voice/boot 不崩溃不假报 listening，恢复后可重试开麦
    captured_events = []
    orig_emit = globals()["emit"]

    def capture_emit(event_type, **payload):
        rec = {"type": event_type}
        rec.update(payload)
        captured_events.append(rec)

    class FlakyStream(object):
        def __init__(self, fail_on_start):
            self.fail_on_start = fail_on_start
            self.started = False
            self.closed = False

        def start(self):
            if self.fail_on_start:
                raise RuntimeError("PortAudioError: microphone permission denied")
            self.started = True

        def stop(self):
            pass

        def close(self):
            self.closed = True

    class FlakySd(object):
        def __init__(self):
            self.fail_mode = "start"  # "ctor" | "start" | "none"
            self.created_streams = []

        def InputStream(self, **kwargs):
            if self.fail_mode == "ctor":
                raise RuntimeError("PortAudioError: device unavailable")
            s = FlakyStream(self.fail_mode == "start")
            self.created_streams.append(s)
            return s

    flaky_sd = FlakySd()
    rt_mic = ListenerRuntime(argparse.Namespace(mode="voice", resume_delay_ms=100, wake_words=""))
    globals()["emit"] = capture_emit
    try:
        # 8a. 启动阶段 voice 开麦 start() 抛错：必须 close() 失败流、sd_stream=None、上报 error、不崩溃
        boot_ok = rt_mic._open_boot_mic(flaky_sd)
        assert not boot_ok and rt_mic.sd_stream is None and not rt_mic.ptt_active
        assert len(flaky_sd.created_streams) == 1 and flaky_sd.created_streams[0].closed
        assert any(e["type"] == "error" and e.get("code") == "mic_open_failed" for e in captured_events)

        # 8b. mode voice 遇到麦克风异常：不崩溃、sd_stream 仍为 None、只发 error + idle、绝不发 listening
        captured_events.clear()
        rt_mic._handle_command("mode voice", flaky_sd, None, vad_stub, None)
        assert rt_mic.sd_stream is None and not rt_mic.ptt_active
        assert len(flaky_sd.created_streams) == 2 and flaky_sd.created_streams[1].closed
        assert any(e["type"] == "error" and e.get("code") == "mic_open_failed" for e in captured_events)
        assert any(e["type"] == "state" and e.get("state") == "idle" for e in captured_events)
        assert not any(e["type"] == "state" and e.get("state") == "listening" for e in captured_events)

        # 8c. ptt_start 遇到构造异常：不崩溃、ptt_active 重置 False、sd_stream=None、上报 error + idle
        captured_events.clear()
        flaky_sd.fail_mode = "ctor"
        rt_mic.mode = "hotkey"
        rt_mic._handle_command("ptt_start", flaky_sd, None, vad_stub, None)
        assert rt_mic.sd_stream is None and not rt_mic.ptt_active
        assert any(e["type"] == "error" and e.get("code") == "mic_open_failed" for e in captured_events)
        assert any(e["type"] == "state" and e.get("state") == "idle" for e in captured_events)
        assert not any(e["type"] == "state" and e.get("state") == "hotkey_recording" for e in captured_events)

        # 8d. 权限/设备恢复后重试 mode voice 与 ptt_start 均成功开麦
        captured_events.clear()
        flaky_sd.fail_mode = "none"
        rt_mic._handle_command("mode voice", flaky_sd, None, vad_stub, None)
        assert rt_mic.sd_stream is not None and rt_mic.sd_stream.started
        assert any(e["type"] == "state" and e.get("state") == "listening" for e in captured_events)

        captured_events.clear()
        rt_mic._handle_command("mode hotkey", flaky_sd, None, vad_stub, None)
        assert rt_mic.sd_stream is None
        rt_mic._handle_command("ptt_start", flaky_sd, None, vad_stub, None)
        assert rt_mic.ptt_active and rt_mic.sd_stream is not None and rt_mic.sd_stream.started
        assert any(e["type"] == "state" and e.get("state") == "hotkey_recording" for e in captured_events)
        # 9. 免唤醒续听窗（followup <ms>）校验：保留回声屏蔽、上限 12 秒、关窗归 listening、非 voice 忽略
        captured_events.clear()
        rt_mic._handle_command("mode voice", flaky_sd, None, vad_stub, None)
        rt_mic._handle_command("hold", flaky_sd, None, vad_stub, None)
        rt_mic._handle_command("resume", flaky_sd, None, vad_stub, None)
        resume_ts_before = rt_mic.resume_after
        rt_mic.audio_queue.put("stale_echo_chunk")
        captured_events.clear()
        rt_mic._handle_command("followup 99999", flaky_sd, None, vad_stub, None)
        assert rt_mic.resume_after == resume_ts_before, "followup 不得清除播报回声屏蔽期"
        assert rt_mic.audio_queue.empty(), "followup 必须清空播报期残留音频"
        assert 11.0 <= (rt_mic.followup_until - resume_ts_before) <= 12.2, "followup 上限必须限制在 12 秒内"
        assert any(e["type"] == "state" and e.get("state") == "followup" for e in captured_events)

        captured_events.clear()
        rt_mic._handle_command("followup 0", flaky_sd, None, vad_stub, None)
        assert rt_mic.followup_until == 0.0
        assert any(e["type"] == "state" and e.get("state") == "listening" for e in captured_events)

        captured_events.clear()
        rt_mic._handle_command("mode hotkey", flaky_sd, None, vad_stub, None)
        rt_mic._handle_command("followup 8000", flaky_sd, None, vad_stub, None)
        assert rt_mic.followup_until == 0.0
        assert not any(e["type"] == "state" and e.get("state") == "followup" for e in captured_events)

        # 10. 播放打断（barge_in）专项校验：只放行停止口令、抑制回声、绝不恢复普通指令、关麦/快捷键不开麦
        assert classify_interrupt_phrase("不用说了")[0] == "stop_speech"
        assert classify_interrupt_phrase("嘿，贾维斯，别说了！")[0] == "stop_speech"
        assert classify_interrupt_phrase("取消任务")[0] == "cancel_task"
        assert classify_interrupt_phrase("贾维斯，停止操作")[0] == "cancel_task"
        assert classify_interrupt_phrase("取消静音")[0] == ""
        assert classify_interrupt_phrase("已取消")[0] == ""
        assert classify_interrupt_phrase("打开微信")[0] == ""
        assert classify_interrupt_phrase("确认发送")[0] == ""
        assert classify_interrupt_phrase("如需取消请说取消任务")[0] == ""

        # 10a. hotkey 模式（麦克风已关）收到 barge_in 绝不主动开麦
        captured_events.clear()
        rt_mic._handle_command('{"cmd":"barge_in","active":true,"generation":3,"echo_text":"正在播报"}', flaky_sd, None, vad_stub, None)
        assert rt_mic.sd_stream is None and not rt_mic.barge_in_active
        assert not any(e["type"] == "state" and e.get("state") == "barge_in" for e in captured_events)

        # 10b. voice 模式开启 barge_in：清空残留音频、忽略普通指令与弱回声、抑制与播报重合的回声
        captured_events.clear()
        rt_mic._handle_command("mode voice", flaky_sd, None, vad_stub, None)
        rt_mic.audio_queue.put("pre_playback_chunk")
        rt_mic._handle_command('{"cmd":"barge_in","active":true,"generation":11,"echo_text":"不用说了"}', flaky_sd, None, vad_stub, None)
        assert rt_mic.barge_in_active and rt_mic.barge_in_generation == 11 and rt_mic.audio_queue.empty()
        assert any(e["type"] == "state" and e.get("state") == "barge_in" for e in captured_events)
        assert rt_mic._process_barge_in_segment(11, "打开微信", 20, 0.08) is None
        assert rt_mic._process_barge_in_segment(11, "嘿贾维斯打开微信", 20, 0.08) is None
        assert rt_mic._process_barge_in_segment(11, "确认发送", 20, 0.08) is None
        assert rt_mic._process_barge_in_segment(11, "不用说了", 20, 0.005) is None, "低能量回声应被抑制"
        assert rt_mic._process_barge_in_segment(11, "不用说了", 20, 0.08) is None, "与当前播报文本完全重合的回声应被抑制"
        # 带明确唤醒词前缀或非回声播报时，真实停止口令应触发一次并自动退出 barge_in
        ev_stop = rt_mic._process_barge_in_segment(11, "贾维斯不用说了", 25, 0.08)
        assert ev_stop is not None and ev_stop["action"] == "stop_speech" and ev_stop["generation"] == 11
        assert not rt_mic.barge_in_active and rt_mic.resume_after > time.monotonic()
        # 单轮已消费后不可重复触发
        assert rt_mic._process_barge_in_segment(11, "不用说了", 15, 0.08) is None

        # 10c. 正常播报长句时，直接说「取消任务」触发 cancel_task；结束后保留回声屏蔽期
        rt_mic._handle_command('{"cmd":"barge_in","active":true,"generation":12,"echo_text":"今天杭州天气晴朗适合出门"}', flaky_sd, None, vad_stub, None)
        assert rt_mic._process_barge_in_segment(11, "取消任务", 15, 0.08) is None, "旧 generation 必须被拒绝"
        ev_cancel = rt_mic._process_barge_in_segment(12, "取消任务", 30, 0.08)
        assert ev_cancel is not None and ev_cancel["action"] == "cancel_task" and ev_cancel["generation"] == 12

        rt_mic._handle_command('{"cmd":"barge_in","active":true,"generation":13,"echo_text":"测试尾段回声"}', flaky_sd, None, vad_stub, None)
        rt_mic.audio_queue.put("tail_echo_chunk")
        rt_mic._handle_command('{"cmd":"barge_in","active":false,"generation":13}', flaky_sd, None, vad_stub, None)
        assert not rt_mic.barge_in_active and rt_mic.audio_queue.empty() and rt_mic.resume_after > time.monotonic()

        rt_mic._close_mic()
    finally:
        globals()["emit"] = orig_emit

    emit("unit_test_ok", passed=43)
    return 0


def run_self_test():
    try:
        _, np_mod, recognizer, vad, model_path, load_ms = load_sherpa_engine(MODELS_DIR)
        # 用 1 秒静音验证空录门槛
        silence = np_mod.zeros(16000, dtype=np_mod.float32)
        text = decode_samples(recognizer, np_mod, silence, 16000)

        # 若自带中文样本存在，回归验证 VAD accept -> copy -> pop -> decode 整条链路
        vad_sample_text = ""
        sample_wav = os.path.join(os.path.dirname(model_path), "test_wavs", "0.wav")
        if os.path.isfile(sample_wav):
            wav_samples = read_wav_mono_16k(sample_wav, np_mod)
            for i in range(0, len(wav_samples), 512):
                vad.accept_waveform(wav_samples[i : i + 512])
                while not vad.empty():
                    seg_arr = np_mod.array(vad.front.samples, dtype=np_mod.float32, copy=True)
                    vad.pop()
                    if seg_arr.size > 0:
                        vad_sample_text = decode_samples(recognizer, np_mod, seg_arr, 16000)
            vad.flush()
            while not vad.empty():
                seg_arr = np_mod.array(vad.front.samples, dtype=np_mod.float32, copy=True)
                vad.pop()
                if seg_arr.size > 0 and not vad_sample_text:
                    vad_sample_text = decode_samples(recognizer, np_mod, seg_arr, 16000)
            if not vad_sample_text:
                raise RuntimeError("VAD 切段回归自检失败：未能从 test_wavs/0.wav 切出有效语音文本")
            reset_vad(vad)

        rss_mb, cpu_ms = get_process_metrics()
        emit(
            "self_test_ok",
            model=os.path.basename(os.path.dirname(model_path)),
            load_ms=load_ms,
            rss_mb=rss_mb,
            cpu_ms=cpu_ms,
            silence_text=text,
            vad_sample_text=vad_sample_text,
        )
        return 0
    except Exception as exc:
        emit("error", code="self_test_failed", message=str(exc))
        return 1


def run_wav_test(wav_path, wake_words_arg):
    try:
        _, np_mod, recognizer, _, model_path, load_ms = load_sherpa_engine(MODELS_DIR)
        samples = read_wav_mono_16k(wav_path, np_mod)
        t0 = time.perf_counter()
        text = decode_samples(recognizer, np_mod, samples, 16000)
        latency_ms = int((time.perf_counter() - t0) * 1000)
        wake_words = (
            [w.strip() for w in wake_words_arg.split(",") if w.strip()]
            if wake_words_arg
            else DEFAULT_WAKE_WORDS
        )
        triggered, matched_wake, cmd = match_wake_phrase(text, wake_words)
        rss_mb, _ = get_process_metrics()
        emit(
            "wav_result",
            wav=wav_path,
            model=os.path.basename(os.path.dirname(model_path)),
            load_ms=load_ms,
            latency_ms=latency_ms,
            rss_mb=rss_mb,
            text=text,
            triggered=triggered,
            wake=matched_wake,
            command=cmd,
        )
        return 0
    except Exception as exc:
        emit("error", code="wav_test_failed", message=str(exc))
        return 1


def main():
    parser = argparse.ArgumentParser(description="DesktopAssistant offline listener")
    parser.add_argument("--mode", choices=["voice", "hotkey"], default="voice")
    parser.add_argument("--resume-delay-ms", type=int, default=250)
    parser.add_argument("--wake-words", default="")
    parser.add_argument("--verbose", action="store_true")
    parser.add_argument("--unit-test", action="store_true")
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--wav", default="")
    args = parser.parse_args()

    if args.unit_test:
        sys.exit(run_unit_tests())
    if args.self_test:
        sys.exit(run_self_test())
    if args.wav:
        sys.exit(run_wav_test(args.wav, args.wake_words))

    runtime = ListenerRuntime(args)
    sys.exit(runtime.run())


if __name__ == "__main__":
    main()
