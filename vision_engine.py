"""1210M14R10 vision engine.

Webcam hand-gesture recognition process for the 1210M14R10 WPF host
(technical specification sections 3 and 4).

- Self EcoQoS lock (IDLE_PRIORITY_CLASS + ProcessPowerThrottling) and E-core
  affinity are applied before any heavy library is imported.
- Inference is limited to a single thread.
- OpenCV DirectShow capture at 320x240, buffer size 1, mirrored.
- MediaPipe Tasks HandLandmarker in RunningMode.VIDEO (Float16 model).
- Adaptive frame rate: active_fps while a hand moves or gestures,
  still_hand_fps while it rests, 5 FPS while searching; static search
  frames skip palm detection (motion gate).
- Edge-triggered UDP output: nothing is sent while no hand is visible.
- Sleep: camera handle released, then the main thread blocks in recvfrom()
  on the command socket (CPU 0.00 %) until WAKE arrives.

IPC (loopback only):
    UDP 50060  Python -> C#   gesture stream / status packets (JSON, UTF-8)
    UDP 50061  C# -> Python   commands: WAKE, SLEEP, MODE:<n>, QUIT
                              (plain text or {"cmd": "..."} JSON)

Command line:
    --settings PATH     settings.json location (default: next to this file)
    --start-awake       open the camera immediately instead of starting asleep
    --parent-pid PID    exit automatically when the host process exits
    --log-console       log to stderr instead of vision_engine.log
    --log-dir DIR       folder for vision_engine.log (default: next to this file)
"""

# ---------------------------------------------------------------------------
# Thread limits: must be set before numpy / cv2 / mediapipe are imported
# (technical specification 3.4).
# ---------------------------------------------------------------------------
import os

os.environ["OMP_NUM_THREADS"] = "1"
os.environ["TF_NUM_INTRAOP_THREADS"] = "1"
os.environ["TF_NUM_INTEROP_THREADS"] = "1"
os.environ["OPENBLAS_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
os.environ["OPENCV_VIDEOIO_MSMF_ENABLE_HW_TRANSFORMS"] = "0"
os.environ.setdefault("GLOG_minloglevel", "2")
os.environ.setdefault("TF_CPP_MIN_LOG_LEVEL", "2")

import ctypes
import sys
from ctypes import wintypes

IDLE_PRIORITY_CLASS = 0x00000040
PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1
PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1
PROCESS_INFORMATION_CLASS_POWER_THROTTLING = 4
RELATION_PROCESSOR_CORE = 0
SYNCHRONIZE = 0x00100000
INFINITE = 0xFFFFFFFF


class PROCESS_POWER_THROTTLING_STATE(ctypes.Structure):
    _fields_ = [
        ("Version", wintypes.DWORD),
        ("ControlMask", wintypes.DWORD),
        ("StateMask", wintypes.DWORD),
    ]


def _kernel32():
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.GetCurrentProcess.restype = wintypes.HANDLE
    kernel32.GetCurrentProcess.argtypes = []
    kernel32.SetPriorityClass.restype = wintypes.BOOL
    kernel32.SetPriorityClass.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    kernel32.SetProcessInformation.restype = wintypes.BOOL
    kernel32.SetProcessInformation.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD]
    kernel32.GetProcessAffinityMask.restype = wintypes.BOOL
    kernel32.GetProcessAffinityMask.argtypes = [
        wintypes.HANDLE,
        ctypes.POINTER(ctypes.c_size_t),
        ctypes.POINTER(ctypes.c_size_t),
    ]
    kernel32.SetProcessAffinityMask.restype = wintypes.BOOL
    kernel32.SetProcessAffinityMask.argtypes = [wintypes.HANDLE, ctypes.c_size_t]
    kernel32.GetLogicalProcessorInformationEx.restype = wintypes.BOOL
    kernel32.GetLogicalProcessorInformationEx.argtypes = [
        ctypes.c_int,
        ctypes.c_void_p,
        ctypes.POINTER(wintypes.DWORD),
    ]
    kernel32.OpenProcess.restype = wintypes.HANDLE
    kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel32.WaitForSingleObject.restype = wintypes.DWORD
    kernel32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    kernel32.CloseHandle.restype = wintypes.BOOL
    kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    return kernel32


def apply_self_eco_qos():
    """Lock this process into Windows 11 efficiency mode (technical specification 3.2).

    IDLE_PRIORITY_CLASS is required for the green leaf (efficiency mode) icon in
    Task Manager; ProcessPowerThrottling with EXECUTION_SPEED enables EcoQoS.
    Returns (priority_ok, throttling_ok).
    """
    if sys.platform != "win32":
        return False, False
    kernel32 = _kernel32()
    h_proc = kernel32.GetCurrentProcess()
    priority_ok = bool(kernel32.SetPriorityClass(h_proc, IDLE_PRIORITY_CLASS))

    throttle = PROCESS_POWER_THROTTLING_STATE()
    throttle.Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION
    throttle.ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED
    throttle.StateMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED
    throttling_ok = bool(
        kernel32.SetProcessInformation(
            h_proc,
            PROCESS_INFORMATION_CLASS_POWER_THROTTLING,
            ctypes.byref(throttle),
            ctypes.sizeof(throttle),
        )
    )
    return priority_ok, throttling_ok


def _lowest_efficiency_class_mask(kernel32):
    """Return (mask, hybrid) for the cores with the lowest EfficiencyClass in group 0."""
    length = wintypes.DWORD(0)
    kernel32.GetLogicalProcessorInformationEx(RELATION_PROCESSOR_CORE, None, ctypes.byref(length))
    if length.value == 0:
        return 0, False
    buffer = (ctypes.c_ubyte * length.value)()
    if not kernel32.GetLogicalProcessorInformationEx(RELATION_PROCESSOR_CORE, buffer, ctypes.byref(length)):
        return 0, False

    raw = bytes(buffer)
    entries = []
    offset = 0
    # SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX: +0 Relationship, +4 Size,
    # PROCESSOR_RELATIONSHIP: +9 EfficiencyClass, +30 GroupCount, +32 GROUP_AFFINITY[]
    # GROUP_AFFINITY: +0 Mask (8 bytes), +8 Group (2 bytes), 16 bytes per entry
    while offset + 32 <= len(raw):
        relationship = int.from_bytes(raw[offset:offset + 4], "little")
        size = int.from_bytes(raw[offset + 4:offset + 8], "little")
        if size <= 0:
            break
        if relationship == RELATION_PROCESSOR_CORE:
            efficiency_class = raw[offset + 9]
            group_count = int.from_bytes(raw[offset + 30:offset + 32], "little")
            mask = 0
            for g in range(group_count):
                base = offset + 32 + g * 16
                if base + 16 > len(raw):
                    break
                group = int.from_bytes(raw[base + 8:base + 10], "little")
                if group == 0:
                    mask |= int.from_bytes(raw[base:base + 8], "little")
            entries.append((efficiency_class, mask))
        offset += size

    if not entries:
        return 0, False
    classes = [entry[0] for entry in entries]
    lowest = min(classes)
    if lowest == max(classes):
        return 0, False
    mask = 0
    for efficiency_class, core_mask in entries:
        if efficiency_class == lowest:
            mask |= core_mask
    return mask, True


def apply_self_ecore_affinity():
    """Pin this process to efficiency cores (technical specification 3.3).

    Hybrid CPU: cores with the lowest EfficiencyClass.
    Otherwise: the upper half of the logical processors (only with 4 or more).
    Uses the same rule as EcoQos.ComputeEfficiencyCoreMask in the C# host.
    Returns the applied mask, or 0 when unchanged.
    """
    if sys.platform != "win32":
        return 0
    kernel32 = _kernel32()
    h_proc = kernel32.GetCurrentProcess()
    process_mask = ctypes.c_size_t(0)
    system_mask = ctypes.c_size_t(0)
    if not kernel32.GetProcessAffinityMask(h_proc, ctypes.byref(process_mask), ctypes.byref(system_mask)):
        return 0
    system_bits = [bit for bit in range(64) if system_mask.value & (1 << bit)]
    if len(system_bits) < 4:
        return 0

    mask, hybrid = _lowest_efficiency_class_mask(kernel32)
    mask &= system_mask.value
    if not (hybrid and mask):
        mask = 0
        for bit in system_bits[len(system_bits) // 2:]:
            mask |= 1 << bit
    if mask and kernel32.SetProcessAffinityMask(h_proc, mask):
        return mask
    return 0


# Applied before cv2 / mediapipe are imported so that their worker threads are
# created inside the efficiency-mode process.
ECO_QOS_RESULT = apply_self_eco_qos()
AFFINITY_MASK = apply_self_ecore_affinity()

import argparse
import collections
import importlib.util
import json
import hmac
import logging
import logging.handlers
import math
import socket
import threading
import time
import types
import urllib.error
import urllib.request


def _ensure_optional_mediapipe_stubs():
    """Register minimal stubs when optional drawing dependencies are omitted.

    mediapipe.tasks.python.vision.__init__ imports drawing_styles -> drawing_utils
    -> matplotlib.pyplot even though vision_engine.py only uses HandLandmarker.
    Keeping this fallback allows the bundled runtime to omit matplotlib/fontTools/
    pillow/sounddevice while staying compatible with full Python installs.
    """
    if "matplotlib" not in sys.modules and importlib.util.find_spec("matplotlib") is None:
        mp_mod = types.ModuleType("matplotlib")
        plt_mod = types.ModuleType("matplotlib.pyplot")
        mp_mod.pyplot = plt_mod
        sys.modules["matplotlib"] = mp_mod
        sys.modules["matplotlib.pyplot"] = plt_mod


_ensure_optional_mediapipe_stubs()

import cv2
import mediapipe as mp
from mediapipe.tasks import python as mp_tasks
from mediapipe.tasks.python import vision as mp_vision

cv2.setNumThreads(1)

APP_DIR = os.path.dirname(os.path.abspath(__file__))
MODEL_URL = (
    "https://storage.googleapis.com/mediapipe-models/hand_landmarker/"
    "hand_landmarker/float16/latest/hand_landmarker.task"
)
MODEL_MIN_BYTES = 1_000_000
LOOPBACK = "127.0.0.1"
SEARCH_FPS = 5.0
CAMERA_OPEN_ATTEMPTS = 3
CAMERA_WARMUP_READS = 10
MAX_CONSECUTIVE_READ_FAILURES = 15

# Search-mode motion gate: while no hand is tracked, palm detection (about
# 60 ms of E-core CPU per frame under EcoQoS) runs only when the scene changed
# or when the forced interval elapsed.
MOTION_GATE_SIZE = (80, 60)
MOTION_MIN_THRESHOLD = 3.5          # mean absolute difference, 0-255 gray levels
MOTION_NOISE_MULTIPLIER = 3.0       # threshold = max(min, noise floor * multiplier)
MOTION_NOISE_INITIAL = 1.5
MOTION_NOISE_LEARN_RATE = 0.1
SEARCH_FORCED_DETECT_SECONDS = 1.0

# Recognition quality feedback (technical specification 4.4). The reason is sent
# to the host only when it changes (edge trigger), never as a stream.
QUALITY_BRIGHTNESS_INTERVAL = 1.0   # seconds between brightness samples (80x60 gray mean)
QUALITY_HOLD_SECONDS = 1.0          # a new reason must persist this long before it is reported
QUALITY_LOW_SCORE_FRAMES = 5        # tracked frames averaged for the low-confidence check
QUALITY_OK = "OK"
QUALITY_DARK = "DARK"
QUALITY_FAR = "FAR"
QUALITY_LOW_CONFIDENCE = "LOW_CONFIDENCE"

LOG = logging.getLogger("vision_engine")


# ---------------------------------------------------------------------------
# Logging (ASCII status tags only)
# ---------------------------------------------------------------------------
class _StatusFormatter(logging.Formatter):
    _TAGS = {
        logging.DEBUG: "[ DEBUG ]",
        logging.INFO: "[ INFO ]",
        logging.WARNING: "[ WARN ]",
        logging.ERROR: "[ FAIL ]",
        logging.CRITICAL: "[ FAIL ]",
    }

    def format(self, record):
        record.status_tag = self._TAGS.get(record.levelno, "[ INFO ]")
        return super().format(record)


def configure_logging(level_name, to_console, log_dir=APP_DIR):
    level = getattr(logging, str(level_name).upper(), logging.INFO)
    if not isinstance(level, int):
        level = logging.INFO
    formatter = _StatusFormatter("%(asctime)s %(status_tag)s %(message)s", "%Y-%m-%d %H:%M:%S")
    LOG.handlers.clear()
    LOG.setLevel(level)
    LOG.propagate = False
    handler = None
    if to_console and sys.stderr is not None:
        handler = logging.StreamHandler(sys.stderr)
    else:
        # The host starts this process without a console; an undrained stderr
        # pipe would eventually block the engine, so log to a small rotating file.
        try:
            handler = logging.handlers.RotatingFileHandler(
                os.path.join(log_dir, "vision_engine.log"),
                maxBytes=256 * 1024,
                backupCount=1,
                encoding="utf-8",
            )
        except OSError:
            handler = logging.NullHandler()
    handler.setFormatter(formatter)
    LOG.addHandler(handler)


# ---------------------------------------------------------------------------
# Settings (technical specification 8.1)
# ---------------------------------------------------------------------------
DEFAULT_SETTINGS = {
    "application": {"name": "1210M14R10", "version": "1.0.0", "log_level": "INFO"},
    "network": {"udp_vision_port": 50060, "udp_command_port": 50061},
    "vision": {
        "camera_index": 0,
        "frame_width": 320,
        "frame_height": 240,
        "target_fps": 15,
        "buffer_size": 1,
        "model_path": "hand_landmarker.task",
        "sleep_timeout_seconds": 10.0,
        "sleep_fps": 0.0,
        "active_fps": 15.0,
        "still_hand_fps": 7.5,
        "still_hand_seconds": 0.5,
        "still_hand_speed_threshold": 0.10,
        "python_executable": "",
        "auto_wake_seconds": 12.0,
        "dark_brightness_threshold": 45.0,
        "far_hand_size_threshold": 0.14,
        "low_confidence_threshold": 0.70,
    },
    "gesture": {
        "pinch_threshold": 0.048,
        "pinch_release_threshold": 0.068,
        "middle_pinch_threshold": 0.052,
        "middle_pinch_release_threshold": 0.072,
        "fist_finger_curl_threshold": 0.095,
        "push_scale_ratio_threshold": 1.40,
        "swipe_velocity_threshold": 0.75,
        "throw_cooldown_seconds": 2.0,
        "mouse_smoothing_factor": 0.35,
    },
}


def load_settings(path):
    """Load settings.json and merge it over the defaults (missing keys keep defaults)."""
    settings = json.loads(json.dumps(DEFAULT_SETTINGS))
    try:
        with open(path, "r", encoding="utf-8-sig") as handle:
            loaded = json.load(handle)
    except FileNotFoundError:
        return settings, "settings.json not found, using defaults: " + path
    except (OSError, ValueError) as exc:
        return settings, "settings.json could not be read, using defaults: " + str(exc)
    if isinstance(loaded, dict):
        for section, values in loaded.items():
            if isinstance(values, dict) and isinstance(settings.get(section), dict):
                settings[section].update(values)
            else:
                settings[section] = values
    return settings, None


# ---------------------------------------------------------------------------
# Model preparation
# ---------------------------------------------------------------------------
MODEL_EXPECTED_SHA256 = "fbc2a30080c3c557093b5ddfc334698132eb341044ccee322ccf8bcf3607cde1"


def ensure_model(model_path):
    """Return the model path, downloading the official Float16 model when it is missing."""
    if os.path.isfile(model_path) and os.path.getsize(model_path) >= MODEL_MIN_BYTES:
        return model_path
    LOG.warning("Model not found, downloading: %s", MODEL_URL)
    temp_path = model_path + ".download"
    try:
        hasher = hashlib.sha256()
        with urllib.request.urlopen(MODEL_URL, timeout=30) as response, open(temp_path, "wb") as out:
            while True:
                chunk = response.read(65536)
                if not chunk:
                    break
                hasher.update(chunk)
                out.write(chunk)
        if os.path.getsize(temp_path) < MODEL_MIN_BYTES:
            raise OSError("downloaded model is too small")
        actual_sha256 = hasher.hexdigest().lower()
        if not hmac.compare_digest(actual_sha256, MODEL_EXPECTED_SHA256):
            raise OSError(f"downloaded model SHA-256 mismatch: {actual_sha256}")
        os.replace(temp_path, model_path)
    except (urllib.error.URLError, OSError, ValueError) as exc:
        LOG.error("Model download failed: %s", exc)
        try:
            os.remove(temp_path)
        except OSError:
            pass
        return None
    LOG.info("[ OK ] Model downloaded: %s (%d bytes)", model_path, os.path.getsize(model_path))
    return model_path


def create_landmarker(model_path):
    # The model is passed as a buffer so that non-ASCII install paths work.
    with open(model_path, "rb") as handle:
        model_bytes = handle.read()
    base_options = mp_tasks.BaseOptions(
        model_asset_buffer=model_bytes,
        delegate=mp_tasks.BaseOptions.Delegate.CPU,
    )
    options = mp_vision.HandLandmarkerOptions(
        base_options=base_options,
        running_mode=mp_vision.RunningMode.VIDEO,
        num_hands=1,
        min_hand_detection_confidence=0.5,
        min_hand_presence_confidence=0.5,
        min_tracking_confidence=0.5,
    )
    return mp_vision.HandLandmarker.create_from_options(options)


# ---------------------------------------------------------------------------
# Gesture analysis (technical specification 4.2)
# ---------------------------------------------------------------------------
WRIST = 0
THUMB_TIP = 4
INDEX_MCP, INDEX_PIP, INDEX_TIP = 5, 6, 8
MIDDLE_MCP, MIDDLE_PIP, MIDDLE_TIP = 9, 10, 12
RING_MCP, RING_PIP, RING_TIP = 13, 14, 16
PINKY_MCP, PINKY_PIP, PINKY_TIP = 17, 18, 20
FINGERS = (
    (INDEX_MCP, INDEX_PIP, INDEX_TIP),
    (MIDDLE_MCP, MIDDLE_PIP, MIDDLE_TIP),
    (RING_MCP, RING_PIP, RING_TIP),
    (PINKY_MCP, PINKY_PIP, PINKY_TIP),
)
PALM_POINTS = (WRIST, INDEX_MCP, MIDDLE_MCP, RING_MCP, PINKY_MCP)


def _distance(a, b):
    return math.hypot(a[0] - b[0], a[1] - b[1])


class GestureAnalyzer:
    """Geometric gesture recognizer over the 21 MediaPipe hand landmarks.

    Coordinates are normalized image coordinates (0.0 - 1.0) of the mirrored frame,
    so +x is the user's right and +y is downward.
    """

    EMA_ALPHA_MAX = 0.85
    EMA_SPEED_LOW = 0.10            # normalized units per second -> alpha min
    EMA_SPEED_HIGH = 1.20           # normalized units per second -> alpha max
    EXTENSION_RATIO = 1.10          # tip must be this much farther from the wrist than the PIP
    GRAB_AREA_RATIO = 0.70          # fist area <= 70 % of the open palm baseline
    BASELINE_LEARN_RATE = 0.20
    MIDDLE_PINCH_HOLD_SECONDS = 0.25
    DOUBLE_FIST_WINDOW_SECONDS = 0.60
    SWIPE_WINDOW_SECONDS = 0.25
    SWIPE_MIN_DX = 0.22
    SWIPE_COOLDOWN_SECONDS = 0.60
    PUSH_WINDOW_SECONDS = 0.30
    PUSH_COOLDOWN_SECONDS = 1.00
    THROW_FORWARD_SCALE_RATIO = 1.25
    THROW_UPWARD_DY = 0.08
    THROW_CHARGE_TIMEOUT_SECONDS = 4.0
    RIGHT_CLICK_COOLDOWN_SECONDS = 0.60

    def __init__(self, gesture_settings):
        self.pinch_on = float(gesture_settings.get("pinch_threshold", 0.048))
        self.pinch_off = float(gesture_settings.get("pinch_release_threshold", 0.068))
        self.middle_on = float(gesture_settings.get("middle_pinch_threshold", 0.052))
        self.middle_off = float(gesture_settings.get("middle_pinch_release_threshold", 0.072))
        self.curl_threshold = float(gesture_settings.get("fist_finger_curl_threshold", 0.095))
        self.push_ratio = float(gesture_settings.get("push_scale_ratio_threshold", 1.40))
        self.swipe_velocity = float(gesture_settings.get("swipe_velocity_threshold", 0.75))
        self.throw_cooldown = float(gesture_settings.get("throw_cooldown_seconds", 2.0))
        self.ema_alpha_min = float(gesture_settings.get("mouse_smoothing_factor", 0.35))
        self.ema_alpha_min = min(max(self.ema_alpha_min, 0.01), self.EMA_ALPHA_MAX)
        self.baseline_hand_size = None
        self._swipe_history = collections.deque()
        self._push_history = collections.deque()
        self._fist_transitions = collections.deque(maxlen=3)
        self.reset()

    def reset(self):
        """Forget per-hand state (hand lost or camera slept). The size baseline is kept."""
        self._smoothed = None
        self._last_time = None
        self._is_pinch = False
        self._middle_candidate_since = None
        self._is_middle_pinch = False
        self._last_hand_shape = None
        self._fist_transitions.clear()
        self._swipe_history.clear()
        self._push_history.clear()
        self._last_swipe_time = -1e9
        self._last_push_time = -1e9
        self._last_throw_time = -1e9
        self._last_right_click_time = -1e9
        self._charging = False
        self._charge_start = 0.0
        self._charge_scale = 0.0
        self._charge_y = 0.0
        self._charge_peak_ratio = 1.0
        self._charge_peak_rise = 0.0

    # -- geometry --------------------------------------------------------
    def _finger_extended(self, pts, mcp, pip, tip):
        wrist = pts[WRIST]
        return _distance(wrist, pts[tip]) > _distance(wrist, pts[pip]) * self.EXTENSION_RATIO and \
            _distance(wrist, pts[tip]) > _distance(wrist, pts[mcp])

    def _finger_curled(self, pts, center, mcp, pip, tip):
        wrist = pts[WRIST]
        pulled_in = _distance(pts[tip], center) < self.curl_threshold
        folded_back = _distance(wrist, pts[tip]) < _distance(wrist, pts[pip])
        return pulled_in or folded_back

    def _pointer(self, raw_x, raw_y, now):
        if self._smoothed is None or self._last_time is None:
            self._smoothed = (raw_x, raw_y)
            return self._smoothed
        dt = max(now - self._last_time, 1e-3)
        speed = math.hypot(raw_x - self._smoothed[0], raw_y - self._smoothed[1]) / dt
        t = (speed - self.EMA_SPEED_LOW) / (self.EMA_SPEED_HIGH - self.EMA_SPEED_LOW)
        t = min(max(t, 0.0), 1.0)
        alpha = self.ema_alpha_min + (self.EMA_ALPHA_MAX - self.ema_alpha_min) * t
        sx = self._smoothed[0] + alpha * (raw_x - self._smoothed[0])
        sy = self._smoothed[1] + alpha * (raw_y - self._smoothed[1])
        self._smoothed = (sx, sy)
        return self._smoothed

    # -- main update -----------------------------------------------------
    def update(self, pts, now):
        """Analyze one frame. pts is a sequence of 21 (x, y) tuples; now is time.monotonic()."""
        xs = [p[0] for p in pts]
        ys = [p[1] for p in pts]
        area = max((max(xs) - min(xs)) * (max(ys) - min(ys)), 1e-6)
        center = (
            sum(pts[i][0] for i in PALM_POINTS) / len(PALM_POINTS),
            sum(pts[i][1] for i in PALM_POINTS) / len(PALM_POINTS),
        )
        scale = _distance(pts[WRIST], pts[MIDDLE_MCP])

        extended = [self._finger_extended(pts, *finger) for finger in FINGERS]
        curled = [self._finger_curled(pts, center, *finger) for finger in FINGERS]
        is_open_palm = all(extended)
        is_fist = all(curled) and not any(extended)

        # OPEN_PALM: learn the 100 % reference hand size.
        if is_open_palm:
            if self.baseline_hand_size is None:
                self.baseline_hand_size = area
            else:
                self.baseline_hand_size += self.BASELINE_LEARN_RATE * (area - self.baseline_hand_size)
        hand_size_ratio = area / self.baseline_hand_size if self.baseline_hand_size else 1.0

        # GRAB_FIST: strong curl and the hand area shrinks to 70 % or less.
        is_grab_fist = is_fist and self.baseline_hand_size is not None and hand_size_ratio <= self.GRAB_AREA_RATIO

        # POINT: dynamic EMA on the index fingertip.
        raw_x, raw_y = pts[INDEX_TIP]
        x, y = self._pointer(raw_x, raw_y, now)

        # PINCH (left click): thumb - index hysteresis.
        d_index = _distance(pts[THUMB_TIP], pts[INDEX_TIP])
        d_middle = _distance(pts[THUMB_TIP], pts[MIDDLE_TIP])
        if is_fist:
            self._is_pinch = False
        elif self._is_pinch:
            if d_index > self.pinch_off:
                self._is_pinch = False
        elif d_index < self.pinch_on and d_index <= d_middle:
            self._is_pinch = True

        events = []

        # MIDDLE_PINCH: thumb - middle contact held for 0.25 s (pattern A).
        middle_contact = (not is_fist) and (not self._is_pinch) and d_middle < d_index
        if self._is_middle_pinch:
            if is_fist or d_middle > self.middle_off or self._is_pinch:
                self._is_middle_pinch = False
                self._middle_candidate_since = None
        elif middle_contact and d_middle < self.middle_on:
            if self._middle_candidate_since is None:
                self._middle_candidate_since = now
            elif now - self._middle_candidate_since >= self.MIDDLE_PINCH_HOLD_SECONDS:
                self._is_middle_pinch = True
                if now - self._last_right_click_time >= self.RIGHT_CLICK_COOLDOWN_SECONDS:
                    self._last_right_click_time = now
                    events.append("RIGHT_CLICK_POSE")
        else:
            self._middle_candidate_since = None

        # THROW: charge with GRAB_FIST, release by opening while moving forward or upward.
        is_throw_release = False
        if is_grab_fist and not self._charging and now - self._last_throw_time >= self.throw_cooldown:
            self._charging = True
            self._charge_start = now
            self._charge_scale = max(scale, 1e-6)
            self._charge_y = center[1]
            self._charge_peak_ratio = 1.0
            self._charge_peak_rise = 0.0
        if self._charging:
            self._charge_peak_ratio = max(self._charge_peak_ratio, scale / self._charge_scale)
            self._charge_peak_rise = max(self._charge_peak_rise, self._charge_y - center[1])
            if is_open_palm:
                moved = self._charge_peak_ratio >= self.THROW_FORWARD_SCALE_RATIO or \
                    self._charge_peak_rise >= self.THROW_UPWARD_DY
                if moved and now - self._last_throw_time >= self.throw_cooldown:
                    is_throw_release = True
                    self._last_throw_time = now
                    events.append("THROW_RELEASE")
                self._charging = False
            elif now - self._charge_start > self.THROW_CHARGE_TIMEOUT_SECONDS and not is_fist:
                self._charging = False
        is_throw_charge = self._charging

        # RIGHT_CLICK_POSE pattern B: fist -> open -> fist within 0.6 s (double fist).
        shape = "FIST" if is_fist else ("OPEN" if is_open_palm else None)
        if shape is not None and shape != self._last_hand_shape:
            self._fist_transitions.append((shape, now))
            self._last_hand_shape = shape
            if (
                shape == "FIST"
                and len(self._fist_transitions) == 3
                and [s for s, _ in self._fist_transitions] == ["FIST", "OPEN", "FIST"]
                and now - self._fist_transitions[0][1] <= self.DOUBLE_FIST_WINDOW_SECONDS
                and now - self._last_throw_time > self.DOUBLE_FIST_WINDOW_SECONDS
                and now - self._last_right_click_time >= self.RIGHT_CLICK_COOLDOWN_SECONDS
            ):
                self._last_right_click_time = now
                self._fist_transitions.clear()
                self._fist_transitions.append(("FIST", now))
                self._charging = False
                is_throw_charge = False
                events.append("RIGHT_CLICK_POSE")

        # SWIPE: open palm, middle MCP moves |dx| >= 0.22 within 0.25 s and |dx| > 2 |dy|.
        is_swipe_left = False
        is_swipe_right = False
        if is_open_palm:
            anchor = pts[MIDDLE_MCP]
            history = self._swipe_history
            history.append((now, anchor[0], anchor[1]))
            while history and now - history[0][0] > self.SWIPE_WINDOW_SECONDS:
                history.popleft()
            if len(history) >= 2 and now - self._last_swipe_time >= self.SWIPE_COOLDOWN_SECONDS:
                t0, x0, y0 = history[0]
                dx = anchor[0] - x0
                dy = anchor[1] - y0
                dt = max(now - t0, 1e-3)
                if abs(dx) >= self.SWIPE_MIN_DX and abs(dx) > 2.0 * abs(dy) and abs(dx) / dt >= self.swipe_velocity:
                    if dx > 0:
                        is_swipe_right = True
                        events.append("SWIPE_RIGHT")
                    else:
                        is_swipe_left = True
                        events.append("SWIPE_LEFT")
                    self._last_swipe_time = now
                    history.clear()
        else:
            self._swipe_history.clear()

        # PUSH: open palm scale grows by push_scale_ratio_threshold within 0.3 s.
        if is_open_palm and not self._charging:
            push = self._push_history
            push.append((now, scale))
            while push and now - push[0][0] > self.PUSH_WINDOW_SECONDS:
                push.popleft()
            if (
                len(push) >= 2
                and push[0][1] > 1e-6
                and scale / push[0][1] >= self.push_ratio
                and now - self._last_push_time >= self.PUSH_COOLDOWN_SECONDS
                and not is_throw_release
            ):
                self._last_push_time = now
                push.clear()
                events.append("PUSH")
        else:
            self._push_history.clear()

        self._last_time = now

        if events:
            gesture = events[0]
            for preferred in ("THROW_RELEASE", "SWIPE_LEFT", "SWIPE_RIGHT", "RIGHT_CLICK_POSE", "PUSH"):
                if preferred in events:
                    gesture = preferred
                    break
        elif is_throw_charge:
            gesture = "THROW_CHARGE"
        elif self._is_pinch:
            gesture = "PINCH"
        elif self._is_middle_pinch:
            gesture = "MIDDLE_PINCH"
        elif is_grab_fist:
            gesture = "GRAB_FIST"
        elif is_fist:
            gesture = "FIST"
        elif is_open_palm:
            gesture = "OPEN_PALM"
        else:
            gesture = "POINT"

        return {
            "x": x,
            "y": y,
            "raw_x": raw_x,
            "raw_y": raw_y,
            "gesture": gesture,
            "is_pinch": self._is_pinch,
            "is_middle_pinch": self._is_middle_pinch,
            "is_fist": is_fist,
            "is_open_palm": is_open_palm,
            "is_grab_fist": is_grab_fist,
            "is_throw_charge": is_throw_charge,
            "is_throw_release": is_throw_release,
            "is_swipe_left": is_swipe_left,
            "is_swipe_right": is_swipe_right,
            "hand_size_ratio": hand_size_ratio,
            "scale": scale,
        }


# ---------------------------------------------------------------------------
# Packets (technical specification 4.3)
# ---------------------------------------------------------------------------
def build_hand_packet(state, landmarks, mode, fps, timestamp):
    # Key order matches the specification exactly.
    return {
        "hand": True,
        "x": round(state["x"], 4),
        "y": round(state["y"], 4),
        "raw_x": round(state["raw_x"], 4),
        "raw_y": round(state["raw_y"], 4),
        "gesture": state["gesture"],
        "is_pinch": state["is_pinch"],
        "is_middle_pinch": state["is_middle_pinch"],
        "is_fist": state["is_fist"],
        "is_open_palm": state["is_open_palm"],
        "is_grab_fist": state["is_grab_fist"],
        "is_throw_charge": state["is_throw_charge"],
        "is_throw_release": state["is_throw_release"],
        "is_throw": state["is_throw_release"],
        "is_swipe_left": state["is_swipe_left"],
        "is_swipe_right": state["is_swipe_right"],
        "is_swipe_l": state["is_swipe_left"],
        "is_swipe_r": state["is_swipe_right"],
        "hand_size_ratio": round(state["hand_size_ratio"], 4),
        "scale": round(state["scale"], 4),
        "mode": mode,
        "fps": round(fps, 1),
        "timestamp": round(timestamp, 3),
        "landmarks": [[round(p[0], 3), round(p[1], 3)] for p in landmarks],
    }


def build_no_hand_packet(mode, fps, timestamp):
    return {
        "hand": False,
        "x": 0.0,
        "y": 0.0,
        "raw_x": 0.0,
        "raw_y": 0.0,
        "gesture": "NONE",
        "is_pinch": False,
        "is_middle_pinch": False,
        "is_fist": False,
        "is_open_palm": False,
        "is_grab_fist": False,
        "is_throw_charge": False,
        "is_throw_release": False,
        "is_throw": False,
        "is_swipe_left": False,
        "is_swipe_right": False,
        "is_swipe_l": False,
        "is_swipe_r": False,
        "hand_size_ratio": 0.0,
        "scale": 0.0,
        "mode": mode,
        "fps": round(fps, 1),
        "timestamp": round(timestamp, 3),
        "landmarks": [],
    }


def parse_command(data):
    """Parse a command datagram. Returns (name, argument) with name upper-cased, or (None, None)."""
    try:
        text = data.decode("utf-8", errors="strict").strip()
    except UnicodeDecodeError:
        return None, None
    if not text:
        return None, None
    if text.startswith("{"):
        try:
            obj = json.loads(text)
        except ValueError:
            return None, None
        if not isinstance(obj, dict):
            return None, None
        name = str(obj.get("cmd", obj.get("command", ""))).strip().upper()
        argument = obj.get("value", obj.get("mode"))
        return (name or None), argument
    name, _, argument = text.partition(":")
    return name.strip().upper(), (argument.strip() or None)


# ---------------------------------------------------------------------------
# Motion gate (search mode only)
# ---------------------------------------------------------------------------
class MotionGate:
    """Decides whether a search-mode frame needs hand detection.

    Compares consecutive 80x60 grayscale thumbnails (about 0.13 ms per frame).
    The threshold follows the sensor noise floor of the static scene so that
    dim, noisy rooms do not keep the detector running. A detection is forced
    every SEARCH_FORCED_DETECT_SECONDS so that a hand that entered slowly, or
    is held still, is still found.
    """

    def __init__(self):
        self.reset()

    def reset(self):
        self._previous = None
        self._noise = MOTION_NOISE_INITIAL
        self._last_detect_time = -1e9
        self.inferred = 0
        self.skipped = 0

    def should_detect(self, frame_bgr, now):
        gray = cv2.cvtColor(frame_bgr, cv2.COLOR_BGR2GRAY)
        thumb = cv2.resize(gray, MOTION_GATE_SIZE, interpolation=cv2.INTER_AREA)
        previous = self._previous
        self._previous = thumb
        if previous is None or now - self._last_detect_time >= SEARCH_FORCED_DETECT_SECONDS:
            return self._accept(now)
        change = cv2.mean(cv2.absdiff(thumb, previous))[0]
        threshold = max(MOTION_MIN_THRESHOLD, self._noise * MOTION_NOISE_MULTIPLIER)
        if change >= threshold:
            return self._accept(now)
        self._noise += MOTION_NOISE_LEARN_RATE * (change - self._noise)
        self.skipped += 1
        return False

    def _accept(self, now):
        self._last_detect_time = now
        self.inferred += 1
        return True


# ---------------------------------------------------------------------------
# Recognition quality feedback (why the hand is not recognized)
# ---------------------------------------------------------------------------
class QualityMonitor:
    """Classifies why recognition may fail and reports only changes.

    DARK            mean brightness of an 80x60 gray thumbnail below dark_threshold
                    (sampled once per QUALITY_BRIGHTNESS_INTERVAL, about 0.1 ms).
    FAR             a hand is tracked but its bounding box (longer side, normalized)
                    is smaller than far_threshold.
    LOW_CONFIDENCE  a hand is tracked but the averaged MediaPipe handedness score
                    stays below score_threshold (typically strong backlight).
    A candidate reason has to persist QUALITY_HOLD_SECONDS before it replaces the
    reported one, so single noisy frames never flicker the UI.
    """

    def __init__(self, dark_threshold, far_threshold, score_threshold):
        self.dark_threshold = max(float(dark_threshold), 0.0)
        self.far_threshold = max(float(far_threshold), 0.0)
        self.score_threshold = min(max(float(score_threshold), 0.0), 1.0)
        self.reset()

    def reset(self):
        self.reported = QUALITY_OK
        self._candidate = QUALITY_OK
        self._candidate_since = None
        self._brightness = 255.0
        self._last_brightness_time = -1e9
        self._scores = collections.deque(maxlen=QUALITY_LOW_SCORE_FRAMES)

    def sample_brightness(self, frame_bgr, now):
        if now - self._last_brightness_time < QUALITY_BRIGHTNESS_INTERVAL:
            return
        self._last_brightness_time = now
        thumb = cv2.resize(frame_bgr, MOTION_GATE_SIZE, interpolation=cv2.INTER_AREA)
        gray = cv2.cvtColor(thumb, cv2.COLOR_BGR2GRAY)
        self._brightness = cv2.mean(gray)[0]

    def update(self, landmarks, score, now):
        """Returns the new reason when the reported reason changes, otherwise None."""
        if landmarks is not None:
            if score is not None:
                self._scores.append(score)
        else:
            self._scores.clear()
        candidate = self._classify(landmarks)
        if candidate != self._candidate:
            self._candidate = candidate
            self._candidate_since = now
        if candidate == self.reported:
            return None
        if self._candidate_since is not None and now - self._candidate_since >= QUALITY_HOLD_SECONDS:
            self.reported = candidate
            return candidate
        return None

    def _classify(self, landmarks):
        if self.dark_threshold > 0.0 and self._brightness < self.dark_threshold:
            return QUALITY_DARK
        if landmarks is None:
            return QUALITY_OK
        xs = [p[0] for p in landmarks]
        ys = [p[1] for p in landmarks]
        size = max(max(xs) - min(xs), max(ys) - min(ys))
        if self.far_threshold > 0.0 and size < self.far_threshold:
            return QUALITY_FAR
        if self._scores and len(self._scores) >= QUALITY_LOW_SCORE_FRAMES:
            average = sum(self._scores) / len(self._scores)
            if average < self.score_threshold:
                return QUALITY_LOW_CONFIDENCE
        return QUALITY_OK


# ---------------------------------------------------------------------------
# Still-hand FPS step-down (tracking mode)
# ---------------------------------------------------------------------------
class StillHandFpsGovernor:
    """Chooses the tracking frame rate while a hand is visible.

    The hand is "still" when the index fingertip (8) and the middle finger base (9)
    both move slower than speed_threshold (normalized units per second) and the
    gesture stays OPEN_PALM or POINT without change. After still_seconds of
    stillness the rate drops to still_fps; any movement, gesture change or
    one-shot event returns to active_fps on the very next frame. Gestures that
    need fast sampling (PINCH, MIDDLE_PINCH, fists, THROW_CHARGE) always run at
    active_fps. still_fps <= 0 or >= active_fps disables the step-down.
    """

    STILL_GESTURES = ("OPEN_PALM", "POINT")

    def __init__(self, active_fps, still_fps, still_seconds, speed_threshold):
        self.active_fps = active_fps
        self.enabled = 0.0 < still_fps < active_fps
        self.still_fps = still_fps if self.enabled else active_fps
        self.still_seconds = max(still_seconds, 0.0)
        self.speed_threshold = max(speed_threshold, 0.0)
        self.reset()

    def reset(self):
        self._previous_points = None
        self._previous_time = None
        self._previous_gesture = None
        self._still_since = None
        self.stepped_down = False

    def update(self, state, landmarks, now):
        tip = landmarks[INDEX_TIP]
        base = landmarks[MIDDLE_MCP]
        gesture = state["gesture"]
        still = False
        if self.enabled and self._previous_points is not None:
            dt = max(now - self._previous_time, 1e-3)
            speed = max(_distance(tip, self._previous_points[0]), _distance(base, self._previous_points[1])) / dt
            still = (
                speed < self.speed_threshold
                and gesture in self.STILL_GESTURES
                and gesture == self._previous_gesture
            )
        self._previous_points = (tip, base)
        self._previous_time = now
        self._previous_gesture = gesture

        if not still:
            self._still_since = None
            self.stepped_down = False
            return self.active_fps
        if self._still_since is None:
            self._still_since = now
        self.stepped_down = now - self._still_since >= self.still_seconds
        return self.still_fps if self.stepped_down else self.active_fps


# ---------------------------------------------------------------------------
# Engine
# ---------------------------------------------------------------------------
class VisionEngine:
    def __init__(self, settings):
        vision = settings["vision"]
        network = settings["network"]
        self.camera_index = int(vision.get("camera_index", 0))
        self.frame_width = int(vision.get("frame_width", 320))
        self.frame_height = int(vision.get("frame_height", 240))
        self.target_fps = float(vision.get("target_fps", 15))
        self.buffer_size = int(vision.get("buffer_size", 1))
        self.active_fps = float(vision.get("active_fps", 15.0)) or self.target_fps
        self.sleep_timeout = float(vision.get("sleep_timeout_seconds", 10.0))
        model_path = str(vision.get("model_path", "hand_landmarker.task"))
        if os.path.isabs(model_path):
            self.model_path = model_path
        else:
            # コア版 + 別ダウンロード (UserData\python\hand_landmarker.task) と同梱版 (APP_DIR\hand_landmarker.task) の両方に対応。
            py_dir = os.path.dirname(os.path.abspath(sys.executable))
            candidates = (
                os.path.join(APP_DIR, model_path),
                os.path.join(py_dir, model_path),
            )
            self.model_path = next((p for p in candidates if os.path.isfile(p)), candidates[1] if os.path.isdir(py_dir) else candidates[0])
        self.vision_addr = (LOOPBACK, int(network.get("udp_vision_port", 50060)))
        self.command_port = int(network.get("udp_command_port", 50061))

        self.analyzer = GestureAnalyzer(settings["gesture"])
        self.motion_gate = MotionGate()
        self.fps_governor = StillHandFpsGovernor(
            self.active_fps,
            float(vision.get("still_hand_fps", 7.5)),
            float(vision.get("still_hand_seconds", 0.5)),
            float(vision.get("still_hand_speed_threshold", 0.10)),
        )
        self.quality = QualityMonitor(
            vision.get("dark_brightness_threshold", 45.0),
            vision.get("far_hand_size_threshold", 0.14),
            vision.get("low_confidence_threshold", 0.70),
        )
        self.last_hand_score = None
        self.mode = 1
        self.cap = None
        self.landmarker = None
        self.running = True
        self.shut_down = False
        self.hand_was_present = False
        self.last_hand_time = 0.0
        self.last_timestamp_ms = 0
        self.measured_fps = 0.0
        self.last_frame_time = None

        # Session token handed over by the host in AGY_IPC_TOKEN (32 hex chars). Every packet in both directions
        # starts with it; command packets without it are ignored so another local process cannot inject
        # WAKE / QUIT, and the host drops frames without it (security fix 2026-11-09).
        token = os.environ.get("AGY_IPC_TOKEN", "")
        self.ipc_token = token.encode("ascii") if len(token) == 32 and all(c in "0123456789ABCDEFabcdef" for c in token) else b""
        if not self.ipc_token:
            LOG.warning("AGY_IPC_TOKEN is missing or invalid; IPC packets are sent without a session token")
        self.rejected_commands = 0

        self.out_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.cmd_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.cmd_sock.bind((LOOPBACK, self.command_port))
        self.cmd_sock.setblocking(False)

    # -- IPC ---------------------------------------------------------------
    def send(self, payload):
        try:
            data = json.dumps(payload, separators=(",", ":"), ensure_ascii=True).encode("ascii")
            self.out_sock.sendto(self.ipc_token + data, self.vision_addr)
        except OSError as exc:
            # Loopback send fails only when the host is gone; keep running and retry next time.
            LOG.debug("UDP send failed: %s", exc)

    def send_status(self, status, reason=None):
        payload = {"status": status, "mode": self.mode, "timestamp": round(time.time(), 3)}
        if reason:
            payload["reason"] = reason
        self.send(payload)

    def strip_token(self, data):
        """Return the command body when the packet starts with the session token, otherwise None."""
        # セッショントークン未設定時は無認証フォールバックを許可せず全コマンドを拒否する。
        if not self.ipc_token:
            return None
        size = len(self.ipc_token)
        if len(data) > size and hmac.compare_digest(data[:size], self.ipc_token):
            return data[size:]
        self.rejected_commands += 1
        if self.rejected_commands == 1:
            LOG.warning("Command packet without a valid session token was ignored")
        return None

    def handle_command(self, name, argument):
        """Apply a command. Returns 'WAKE', 'SLEEP', 'QUIT' or None."""
        if name in ("WAKE", "SLEEP"):
            return name
        if name in ("QUIT", "EXIT", "STOP"):
            self.running = False
            return "QUIT"
        if name == "MODE":
            try:
                self.mode = int(argument)
            except (TypeError, ValueError):
                LOG.warning("Invalid MODE argument: %r", argument)
            return None
        if name == "PING":
            self.send_status("AWAKE" if self.cap is not None else "SLEEP", "PONG")
            return None
        if name:
            LOG.warning("Unknown command: %s", name)
        return None

    def poll_commands(self):
        """Drain pending commands without blocking (active loop)."""
        result = None
        while True:
            try:
                data, _ = self.cmd_sock.recvfrom(1024)
            except BlockingIOError:
                return result
            except ConnectionResetError:
                continue
            except OSError as exc:
                LOG.error("Command socket error: %s", exc)
                return result
            body = self.strip_token(data)
            if body is None:
                continue
            action = self.handle_command(*parse_command(body))
            if action is not None:
                result = action
                if action == "QUIT":
                    return result

    def wait_for_wake(self):
        """Kernel-level blocking wait on the command socket (CPU 0.00 %). Returns False on QUIT."""
        self.cmd_sock.setblocking(True)
        try:
            while self.running:
                try:
                    data, _ = self.cmd_sock.recvfrom(1024)
                except ConnectionResetError:
                    continue
                body = self.strip_token(data)
                if body is None:
                    continue
                action = self.handle_command(*parse_command(body))
                if action == "WAKE":
                    return True
                if action == "QUIT":
                    return False
                if action == "SLEEP":
                    self.send_status("SLEEP", "ALREADY_SLEEPING")
            return False
        finally:
            self.cmd_sock.setblocking(False)

    # -- camera ------------------------------------------------------------
    def open_camera_reliably(self):
        for attempt in range(1, CAMERA_OPEN_ATTEMPTS + 1):
            cap = cv2.VideoCapture(self.camera_index, cv2.CAP_DSHOW)
            if cap is not None and cap.isOpened():
                cap.set(cv2.CAP_PROP_FRAME_WIDTH, self.frame_width)
                cap.set(cv2.CAP_PROP_FRAME_HEIGHT, self.frame_height)
                cap.set(cv2.CAP_PROP_FPS, self.target_fps)
                cap.set(cv2.CAP_PROP_BUFFERSIZE, self.buffer_size)
                for _ in range(CAMERA_WARMUP_READS):
                    ok, frame = cap.read()
                    if ok and frame is not None:
                        LOG.info(
                            "[ OK ] Camera %d opened %dx%d (attempt %d)",
                            self.camera_index, frame.shape[1], frame.shape[0], attempt,
                        )
                        return cap
            if cap is not None:
                cap.release()
            LOG.warning("Camera %d open attempt %d failed", self.camera_index, attempt)
            time.sleep(0.3 * attempt)
        return None

    def release_camera(self):
        if self.cap is not None:
            self.cap.release()
            self.cap = None

    def wake(self):
        """Open the camera and the landmarker. Returns True when the engine is active."""
        if self.landmarker is None:
            model = ensure_model(self.model_path)
            if model is None:
                self.send_status("ERROR", "MODEL_UNAVAILABLE")
                return False
            try:
                self.landmarker = create_landmarker(model)
            except (RuntimeError, ValueError, OSError) as exc:
                LOG.error("HandLandmarker creation failed: %s", exc)
                self.send_status("ERROR", "MODEL_LOAD_FAILED")
                return False
        self.cap = self.open_camera_reliably()
        if self.cap is None:
            self.send_status("ERROR", "CAMERA_UNAVAILABLE")
            return False
        self.analyzer.reset()
        self.motion_gate.reset()
        self.fps_governor.reset()
        self.quality.reset()
        self.hand_was_present = False
        self.last_hand_time = time.monotonic()
        self.last_frame_time = None
        self.measured_fps = 0.0
        self.send_status("AWAKE")
        return True

    def sleep(self, reason):
        """Release the camera (LED off, USB power down) and notify the host."""
        self.release_camera()
        if self.hand_was_present:
            self.send(build_no_hand_packet(self.mode, 0.0, time.time()))
            self.hand_was_present = False
        self.analyzer.reset()
        # The host clears the quality reason on SLEEP; start clean on the next wake.
        self.quality.reset()
        LOG.info(
            "Search frames: detected %d, skipped by motion gate %d",
            self.motion_gate.inferred, self.motion_gate.skipped,
        )
        self.send_status("SLEEP", reason)
        LOG.info("Sleep (%s): camera released, blocking on command port %d", reason, self.command_port)

    # -- main loop -------------------------------------------------------------
    def next_timestamp_ms(self):
        now_ms = int(time.monotonic() * 1000)
        if now_ms <= self.last_timestamp_ms:
            now_ms = self.last_timestamp_ms + 1
        self.last_timestamp_ms = now_ms
        return now_ms

    def process_frame(self, frame):
        # While a hand is tracked every frame is inferred (15 FPS tracking);
        # while searching, static frames skip palm detection entirely.
        if not self.hand_was_present and not self.motion_gate.should_detect(frame, time.monotonic()):
            return None
        frame = cv2.flip(frame, 1)
        rgb = cv2.cvtColor(frame, cv2.COLOR_BGR2RGB)
        image = mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb)
        result = self.landmarker.detect_for_video(image, self.next_timestamp_ms())
        if result.hand_landmarks:
            self.last_hand_score = None
            if result.handedness and result.handedness[0]:
                self.last_hand_score = float(result.handedness[0][0].score)
            return [(lm.x, lm.y) for lm in result.hand_landmarks[0]]
        self.last_hand_score = None
        return None

    def run_active(self):
        """Inference loop. Returns 'SLEEP' or 'QUIT'."""
        read_failures = 0
        while self.running:
            frame_start = time.monotonic()

            action = self.poll_commands()
            if action == "QUIT":
                return "QUIT"
            if action == "SLEEP":
                self.sleep("COMMAND")
                return "SLEEP"

            ok, frame = self.cap.read()
            if not ok or frame is None:
                read_failures += 1
                if read_failures >= MAX_CONSECUTIVE_READ_FAILURES:
                    LOG.error("Camera read failed %d times, sleeping", read_failures)
                    self.sleep("CAMERA_LOST")
                    return "SLEEP"
                time.sleep(0.05)
                continue
            read_failures = 0

            self.quality.sample_brightness(frame, frame_start)
            landmarks = self.process_frame(frame)
            now = time.monotonic()
            reason = self.quality.update(landmarks, self.last_hand_score, now)
            if reason is not None:
                # Edge trigger: only the change of the reason is reported.
                self.send_status("QUALITY", reason)
                LOG.info("Recognition quality: %s", reason)
            if self.last_frame_time is not None:
                instant = 1.0 / max(now - self.last_frame_time, 1e-3)
                self.measured_fps = instant if self.measured_fps == 0.0 else self.measured_fps * 0.8 + instant * 0.2
            self.last_frame_time = now

            if landmarks is not None:
                state = self.analyzer.update(landmarks, now)
                self.send(build_hand_packet(state, landmarks, self.mode, self.measured_fps, time.time()))
                self.hand_was_present = True
                self.last_hand_time = now
            else:
                if self.hand_was_present:
                    # Edge trigger: one empty packet on hand -> no hand, then silence.
                    self.send(build_no_hand_packet(self.mode, self.measured_fps, time.time()))
                    self.hand_was_present = False
                    self.analyzer.reset()
                if now - self.last_hand_time >= self.sleep_timeout:
                    self.sleep("TIMEOUT")
                    return "SLEEP"

            # Adaptive dynamic FPS (technical specification 3.6), extended with the
            # still-hand step-down: active_fps while moving or gesturing,
            # still_hand_fps while the hand rests in OPEN_PALM / POINT.
            if landmarks is not None:
                dynamic_fps = self.fps_governor.update(state, landmarks, now)
            else:
                self.fps_governor.reset()
                dynamic_fps = SEARCH_FPS
            elapsed = time.monotonic() - frame_start
            sleep_needed = (1.0 / dynamic_fps) - elapsed
            if sleep_needed > 0.002:
                time.sleep(sleep_needed)
        return "QUIT"

    def run(self, start_awake):
        LOG.info(
            "[ OK ] Vision engine started pid=%d ecoqos=%s affinity=0x%X camera=%d %dx%d active_fps=%.1f",
            os.getpid(), ECO_QOS_RESULT, AFFINITY_MASK, self.camera_index,
            self.frame_width, self.frame_height, self.active_fps,
        )
        awake = False
        if start_awake:
            awake = self.wake()
        if not awake:
            self.send_status("SLEEP", "STARTUP")
        try:
            while self.running:
                if not awake:
                    if not self.wait_for_wake():
                        break
                    awake = self.wake()
                    if not awake:
                        self.send_status("SLEEP", "WAKE_FAILED")
                        continue
                if self.run_active() == "QUIT":
                    break
                awake = False
        finally:
            self.shutdown()

    def shutdown(self):
        if self.shut_down:
            return
        self.shut_down = True
        self.running = False
        self.release_camera()
        if self.landmarker is not None:
            try:
                self.landmarker.close()
            except (RuntimeError, ValueError):
                pass
            self.landmarker = None
        self.send_status("EXIT")
        self.cmd_sock.close()
        self.out_sock.close()
        LOG.info("Vision engine stopped")


def start_parent_watchdog(parent_pid):
    """Exit when the host process exits. Blocks in WaitForSingleObject (no polling)."""
    if sys.platform != "win32" or parent_pid <= 0:
        return
    kernel32 = _kernel32()
    handle = kernel32.OpenProcess(SYNCHRONIZE, False, parent_pid)
    if not handle:
        LOG.warning("Parent process %d not found", parent_pid)
        return

    def _watch():
        kernel32.WaitForSingleObject(handle, INFINITE)
        kernel32.CloseHandle(handle)
        LOG.info("Host process %d exited, terminating", parent_pid)
        logging.shutdown()
        os._exit(0)

    threading.Thread(target=_watch, name="parent-watchdog", daemon=True).start()


def main(argv=None):
    parser = argparse.ArgumentParser(description="1210M14R10 vision engine")
    parser.add_argument("--settings", default=os.path.join(APP_DIR, "settings.json"))
    parser.add_argument("--start-awake", action="store_true")
    parser.add_argument("--parent-pid", type=int, default=0)
    parser.add_argument("--log-console", action="store_true")
    # The host passes its user data folder (the installed build keeps it outside the
    # version folder that every update replaces); defaults to the script folder.
    parser.add_argument("--log-dir", default=APP_DIR)
    args = parser.parse_args(argv)

    settings, settings_warning = load_settings(args.settings)
    configure_logging(settings.get("application", {}).get("log_level", "INFO"), args.log_console, args.log_dir)
    if settings_warning:
        LOG.warning(settings_warning)
    if not all(ECO_QOS_RESULT):
        LOG.warning("EcoQoS not fully applied: priority=%s throttling=%s", *ECO_QOS_RESULT)

    start_parent_watchdog(args.parent_pid)
    try:
        engine = VisionEngine(settings)
    except OSError as exc:
        LOG.error("Command port bind failed: %s", exc)
        return 1
    try:
        engine.run(args.start_awake)
    except KeyboardInterrupt:
        engine.shutdown()
    return 0


if __name__ == "__main__":
    sys.exit(main())
