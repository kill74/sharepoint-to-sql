#!/usr/bin/env python3
"""Render docs/assets/demo.gif — a human-feeling terminal demo of a SPO2SQL run.

The animation is timeline-driven at a constant 30 fps (no metronome typing):
keystrokes arrive in bursts with word-boundary pauses and the odd thinking
pause — reading the output for a beat before the next command.
Output phases use a rotating-arc spinner and an eased progress bar, lines
cascade in with small staggers, and transitions dip through the background
color (never a double-exposure blend) for a seamless loop.

Storyboard (~14 s):
  1. `./SPO2SQL.Console --validate-only` — health checks pass.
  2. `./SPO2SQL.Console` — incremental sync streams three lists into SQL.
  3. Summary + exit 0, then a SharePoint -> SPO2SQL -> SQL end card.

Palette matches the docs site theme. Requires Pillow + ffmpeg:

  python3 tools/make-demo-gif.py

Output: docs/assets/demo.gif (960x540, 30 fps, palette-encoded).
"""

import math
import random
import shutil
import subprocess
import tempfile
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "docs" / "assets" / "demo.gif"

W, H = 960, 540
FPS = 30
DIP_SECONDS = 0.7  # dip-to-background transition duration
BG = (11, 18, 32)  # #0b1220
HEADER = (17, 24, 39)  # #111827
BORDER = (30, 41, 59)  # #1e293b
TEXT = (226, 232, 240)  # #e2e8f0
SKY = (125, 211, 252)  # #7dd3fc
GREEN = (74, 222, 128)  # #4ade80
SLATE = (148, 163, 184)  # #94a3b8
DIM = (100, 116, 139)  # #64748b
TEAL = (45, 212, 191)
RED = (248, 113, 113)
AMBER = (251, 191, 36)

COLORS = {
    "text": TEXT,
    "sky": SKY,
    "green": GREEN,
    "slate": SLATE,
    "dim": DIM,
    "teal": TEAL,
}

# Only glyph-complete fallbacks: the storyboard uses ✓, →, · and —.
FONT_CANDIDATES = [
    "/usr/share/fonts/TTF/JetBrainsMonoNerdFont-Regular.ttf",
    "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
]
BOLD_CANDIDATES = [
    "/usr/share/fonts/TTF/JetBrainsMonoNerdFont-Bold.ttf",
    "/usr/share/fonts/noto/NotoSansMono-Bold.ttf",
]


def load_font(size: int, bold: bool = False) -> ImageFont.FreeTypeFont:
    for path in (BOLD_CANDIDATES if bold else []) + FONT_CANDIDATES:
        if Path(path).exists():
            return ImageFont.truetype(path, size)
    return ImageFont.load_default()


FONT = load_font(21)
FONT_BOLD = load_font(21, bold=True)
FONT_TITLE = load_font(19)
FONT_SMALL = load_font(17)
FONT_BIG = load_font(36, bold=True)
FONT_CARD = load_font(24, bold=True)
FONTS = {"reg": FONT, "bold": FONT_BOLD}

# Spinner is drawn as a rotating arc (see draw_spinner_arc) — no glyphs needed.
TOP = 68
LEADING = 34
LEFT = 28


def new_frame() -> Image.Image:
    img = Image.new("RGB", (W, H), BG)
    d = ImageDraw.Draw(img)
    d.rounded_rectangle([1, 1, W - 2, H - 2], radius=16, outline=BORDER, width=2)
    d.rectangle([1, 1, W - 1, 46], fill=HEADER)
    d.rectangle([1, 32, W - 1, 46], fill=HEADER)
    for cx, color in ((30, RED), (57, AMBER), (84, GREEN)):
        d.ellipse([cx - 6, 17, cx + 6, 29], fill=color)
    d.text(
        (W // 2, 31),
        "scheduled run — spo2sql",
        font=FONT_TITLE,
        fill=SLATE,
        anchor="mm",
    )
    return img


def draw_lines(img: Image.Image, lines: list[tuple[str, str, str]]) -> None:
    d = ImageDraw.Draw(img)
    y = TOP
    for text, color_key, font_key in lines:
        if text:
            d.text((LEFT, y), text, font=FONTS[font_key], fill=COLORS[color_key])
        y += LEADING


def draw_cursor(img: Image.Image, line_index: int, prefix_text: str) -> None:
    """Block cursor after `prefix_text` on the given line (drawn as a rect)."""
    d = ImageDraw.Draw(img)
    width = d.textlength(prefix_text, font=FONT)
    x = LEFT + width + 2
    y = TOP + line_index * LEADING + 3
    d.rectangle([x, y, x + 11, y + 22], fill=SKY)


def draw_progress(img: Image.Image, line_index: int, fraction: float) -> None:
    d = ImageDraw.Draw(img)
    y = TOP + line_index * LEADING
    label = "Progress "
    d.text((LEFT, y), label, font=FONT, fill=SLATE)
    bar_x = LEFT + d.textlength(label, font=FONT)
    bar_w, cells = 264, 24
    filled = round(fraction * cells)
    for i in range(cells):
        x0 = bar_x + i * (bar_w // cells)
        if i < filled:
            d.rectangle([x0, y + 4, x0 + (bar_w // cells) - 3, y + 20], fill=SKY)
        else:
            d.rectangle(
                [x0, y + 4, x0 + (bar_w // cells) - 3, y + 20], outline=DIM, width=1
            )
    pct = f" {int(round(fraction * 100))}%"
    d.text((bar_x + bar_w + 10, y), pct, font=FONT, fill=SLATE)


def end_card_frame() -> Image.Image:
    img = new_frame()
    d = ImageDraw.Draw(img)
    d.text((W // 2, 128), "SPO2SQL", font=FONT_BIG, fill=SKY, anchor="mm")
    d.text(
        (W // 2, 172),
        "SharePoint lists, replicated to SQL Server",
        font=FONT_CARD,
        fill=TEXT,
        anchor="mm",
    )
    boxes = [
        ("SharePoint\nOnline", SKY),
        ("SPO2SQL\nsync", GREEN),
        ("SQL\nServer", TEAL),
    ]
    bw, bh, gap, y0 = 220, 108, 42, 232
    x0 = (W - (bw * 3 + gap * 2)) // 2
    for idx, (label, color) in enumerate(boxes):
        x = x0 + idx * (bw + gap)
        d.rounded_rectangle([x, y0, x + bw, y0 + bh], radius=14, outline=color, width=3)
        d.multiline_text(
            (x + bw // 2, y0 + bh // 2),
            label,
            font=FONT_CARD,
            fill=TEXT,
            anchor="mm",
            align="center",
        )
        if idx < 2:
            ax, ay = x + bw + 7, y0 + bh // 2
            d.line([ax, ay, ax + gap - 14, ay], fill=GREEN, width=4)
            d.polygon(
                [(ax + gap - 14, ay - 8), (ax + gap - 14, ay + 8), (ax + gap, ay)],
                fill=GREEN,
            )
    d.text(
        (W // 2, 408),
        "transactional  ·  checkpointed  ·  exit-code aware",
        font=FONT_SMALL,
        fill=SLATE,
        anchor="mm",
    )
    d.text(
        (W // 2, 442),
        "github.com/kill74/sharepoint-to-sql",
        font=FONT_CARD,
        fill=SKY,
        anchor="mm",
    )
    return img


class Timeline:
    """Schedules keystrokes/output events; renders the terminal state at time t."""

    def __init__(self) -> None:
        self.rng = random.Random(20261214)
        self.events: list[tuple[float, str, object]] = []  # (time, kind, payload)
        self.spinner_windows: list[tuple[float, float, str]] = []  # (start, end, label)
        self.progress_window: tuple[float, float, int] | None = (
            None  # (start, end, total lists)
        )
        self.t = 0.4  # initial idle beat before first keystroke

    # -- scheduling helpers -------------------------------------------------
    def _human_delay(self, prev: str, index: int, scale: float = 1.0) -> float:
        if index and index % 13 == 0:
            return self.rng.uniform(0.28, 0.5) * scale  # thinking pause
        if prev == " ":
            return self.rng.uniform(0.13, 0.28) * scale  # word boundary
        if prev in "./-":
            return self.rng.uniform(0.05, 0.11) * scale
        return self.rng.uniform(0.035, 0.085) * scale

    def type_keys(self, keys: str, scale: float = 1.0) -> None:
        prev = ""
        for i, ch in enumerate(keys):
            self.t += self._human_delay(prev, i, scale)
            self.events.append((self.t, "key", ch))
            prev = ch

    def hesitate(self, seconds: float) -> None:
        self.t += seconds

    def enter(self) -> None:
        self.t += self.rng.uniform(0.22, 0.4)
        self.events.append((self.t, "enter", None))

    def line(self, text: str, color: str = "text", bold: bool = False) -> None:
        self.events.append((self.t, "line", (text, color, "bold" if bold else "reg")))

    def spinner(self, label: str, duration: float) -> None:
        start = self.t
        self.t += duration
        self.spinner_windows.append((start, self.t, label))
        return start

    # -- rendering ----------------------------------------------------------
    def render(self, t: float) -> Image.Image:
        lines: list[tuple[str, str, str]] = []
        partial = ""
        for event_t, kind, payload in self.events:
            if event_t > t:
                break
            if kind == "key":
                partial += str(payload)
            elif kind == "enter":
                lines.append((f"$ {partial}", "text", "reg"))
                partial = ""
            elif kind == "line":
                lines.append(payload)  # type: ignore[arg-type]

        img = new_frame()

        # Dynamic spinner line (in place of the next output line).
        spinner_label = None
        spinner_start = 0.0
        spinner_end = 0.0
        for start, end, label in self.spinner_windows:
            if start <= t < end:
                spinner_label = label
                spinner_start = start
                spinner_end = end
                break

        # Dynamic progress line during the sync phase: completed lists plus
        # the in-flight list's own fraction (accurate at every instant).
        progress_fraction = None
        if (
            self.progress_window
            and self.progress_window[0] <= t < self.progress_window[1]
        ):
            completed = sum(1 for text, _, _ in lines if "[ ok ]" in text)
            intra = 0.0
            if spinner_label and spinner_end > spinner_start:
                intra = min(1.0, (t - spinner_start) / (spinner_end - spinner_start))
            progress_fraction = min(1.0, (completed + intra) / self.progress_window[2])

        draw_lines(img, lines)
        next_index = len(lines)

        if spinner_label:
            d = ImageDraw.Draw(img)
            line_y = TOP + next_index * LEADING
            # Rotating arc spinner beside the label (full turn per 0.48 s).
            angle = ((t - spinner_start) / 0.48) * 360.0
            cx, cy, r = LEFT + 9, line_y + 12, 8
            d.arc(
                [cx - r, cy - r, cx + r, cy + r],
                start=angle,
                end=angle + 270,
                fill=SKY,
                width=3,
            )
            d.text((LEFT + 26, line_y), spinner_label, font=FONT, fill=SKY)
            next_index += 1

        if progress_fraction is not None:
            draw_progress(img, next_index, progress_fraction)
            next_index += 1

        # Prompt line with partial command (+ blinking cursor) whenever the
        # terminal is at an input prompt: during typing and idle beats.
        in_output = spinner_label is not None or (
            self.progress_window is not None
            and self.progress_window[0] <= t < self.progress_window[1]
        )
        if not in_output:
            prompt_text = f"$ {partial}"
            d = ImageDraw.Draw(img)
            d.text(
                (LEFT, TOP + next_index * LEADING), prompt_text, font=FONT, fill=TEXT
            )
            if (t % 1.06) < 0.58:  # ~0.6 s on / ~0.5 s off blink
                draw_cursor(img, next_index, prompt_text)

        return img


def build_timeline() -> tuple[Timeline, float, float, float]:
    """Returns (timeline, fade_out_start, card_start, total_duration)."""
    tl = Timeline()

    # --- Command 1: --validate-only ---------------------------------------
    tl.type_keys("./SPO2SQL.Console --validate-only")
    tl.enter()

    # Health checks: spinner, then cascading results.
    tl.spinner("Running health checks…", 1.15)
    tl.line("✓ Health checks passed (SharePoint, SQL)", "sky")
    tl.t += 0.22
    tl.line("✓ 3 lists accessible — no data written", "sky")
    tl.t += 0.3
    tl.line("", "dim")
    tl.hesitate(0.45)  # reads the result before continuing

    # --- Command 2: bare sync, typed confidently ---------------------------
    tl.type_keys("./SPO2SQL.Console", scale=0.8)
    tl.enter()
    tl.line("[info] Incremental sync · 3 lists · parallel 8", "sky")

    lists = [("Invoices", "316"), ("Activities", "4,902"), ("Tasks", "1,248")]
    sync_start = tl.t
    for name, rows in lists:
        tl.spinner(f"Syncing {name}…", 0.55)
        tl.line(f"  [ ok ] {name:<12} → {rows:>7} rows", "green")
        tl.t += 0.12
    tl.progress_window = (sync_start, tl.t, len(lists))
    # Wrapped at the terminal edge, as a real terminal would (the exact
    # one-line format exceeds the frame width at this font size).
    tl.line("[info] Sync summary: 3/3 list(s) succeeded, 0 failed,", "sky")
    tl.line("0 already running (skipped).", "sky")
    tl.t += 0.18
    tl.line("[done] exit 0  ·  checkpoint committed", "green", bold=True)
    tl.t += 0.5
    tl.t += 0.9  # prompt idle beat (cursor blinking) before the transition
    fade_out_start = tl.t
    card_start = fade_out_start + DIP_SECONDS
    tl.t = card_start + 2.4  # end-card hold
    total = tl.t + DIP_SECONDS  # dip back to the loop start
    return tl, fade_out_start, card_start, total


def main() -> None:
    if shutil.which("ffmpeg") is None:
        raise SystemExit("ffmpeg is required to encode the GIF (palettegen).")

    timeline, fade_out_start, card_start, total = build_timeline()
    frame_count = math.ceil(total * FPS)
    card = end_card_frame()
    first_frame = timeline.render(0.0)
    final_terminal = timeline.render(fade_out_start)
    background = Image.new("RGB", (W, H), BG)

    def dip(source: Image.Image, target: Image.Image, progress: float) -> Image.Image:
        """Fade source out to the background color, then target in (no ghosting)."""
        if progress < 0.5:
            return Image.blend(source, background, progress * 2)
        return Image.blend(background, target, (progress - 0.5) * 2)

    # Build frames next to the repo (persistent disk, no tmpfs quotas);
    # the finally block always removes the directory afterwards.
    frames_dir = Path(tempfile.mkdtemp(prefix=".demo-gif-", dir=ROOT))
    try:
        for i in range(frame_count):
            t = i / FPS
            if t < fade_out_start:
                img = timeline.render(t)
            elif t < card_start:
                alpha = (t - fade_out_start) / max(card_start - fade_out_start, 0.01)
                img = dip(final_terminal, card, alpha)
            elif t < total - DIP_SECONDS:
                img = card
            else:
                alpha = (t - (total - DIP_SECONDS)) / DIP_SECONDS
                img = dip(card, first_frame, alpha)
            img.save(frames_dir / f"frame_{i:04d}.png")

        palette = frames_dir / "palette.png"
        subprocess.run(
            [
                "ffmpeg",
                "-y",
                "-v",
                "error",
                "-framerate",
                str(FPS),
                "-i",
                str(frames_dir / "frame_%04d.png"),
                "-vf",
                "palettegen=stats_mode=diff",
                str(palette),
            ],
            check=True,
        )
        OUT.parent.mkdir(parents=True, exist_ok=True)
        subprocess.run(
            [
                "ffmpeg",
                "-y",
                "-v",
                "error",
                "-framerate",
                str(FPS),
                "-i",
                str(frames_dir / "frame_%04d.png"),
                "-i",
                str(palette),
                "-lavfi",
                "paletteuse=dither=none",
                "-loop",
                "0",
                str(OUT),
            ],
            check=True,
        )
    finally:
        shutil.rmtree(frames_dir, ignore_errors=True)

    size_kb = OUT.stat().st_size // 1024
    print(
        f"wrote {OUT} ({frame_count} frames @ {FPS} fps, {total:.1f}s, {size_kb} KiB)"
    )


if __name__ == "__main__":
    main()
