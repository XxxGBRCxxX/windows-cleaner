# -*- coding: utf-8 -*-
r"""
WindowsCleaner 宣传图生成器（Pillow，无外部依赖）。

产出（默认写到 dist\promo）：
  WindowsCleaner-<版本>-宣传图-1080x1080.png
  WindowsCleaner-<版本>-宣传图-1920x1080.png
  WindowsCleaner-<版本>-宣传图-1920x800.png
  WindowsCleaner-<版本>-界面示意-01-弹窗溯源.png … 04

说明：界面示意图是按程序真实布局合成的，不是屏幕截图；每张图底部都如实标注。
版本号从 Directory.Build.props 读取，发版不用手改脚本。
"""
import os
import re
from PIL import Image, ImageDraw, ImageFont

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))   # WindowsCleaner\（tools\promo → tools → 根）
OUT = os.path.join(ROOT, "dist", "promo")
os.makedirs(OUT, exist_ok=True)


def read_version():
    try:
        with open(os.path.join(ROOT, "Directory.Build.props"), encoding="utf-8") as f:
            m = re.search(r"<Version>([^<]+)</Version>", f.read())
            return m.group(1) if m else "0.0.0"
    except Exception:
        return "0.0.0"


VERSION = read_version()

# ── 深色安全工具配色 ──
BG_TOP = (9, 13, 22)
BG_BOTTOM = (18, 26, 40)
CARD = (23, 31, 46)
CARD_HI = (28, 38, 56)
BORDER = (46, 58, 80)
TEXT = (238, 243, 251)
SUB = (150, 163, 184)
ACCENT = (72, 132, 247)
ACCENT_SOFT = (30, 52, 94)
GOLD = (224, 166, 58)
GREEN = (54, 190, 138)
RED = (232, 92, 84)
WHITE = (255, 255, 255)

FONT_DIR = r"C:\Windows\Fonts"


def font(size, bold=False):
    name = "msyhbd.ttc" if bold else "msyh.ttc"
    try:
        return ImageFont.truetype(os.path.join(FONT_DIR, name), size)
    except Exception:
        return ImageFont.load_default()


def rr(d, box, r, fill=None, outline=None, width=1):
    d.rounded_rectangle(box, radius=r, fill=fill, outline=outline, width=width)


def text(d, xy, s, size=14, bold=False, color=TEXT):
    d.text(xy, s, font=font(size, bold), fill=color)


def measure(d, s, size=14, bold=False):
    return d.textlength(s, font=font(size, bold))


def chip(d, xy, s, fg, bg, size=13, padx=10, pady=4, bold=False):
    w = measure(d, s, size, bold)
    box = (xy[0], xy[1], xy[0] + w + padx * 2, xy[1] + size + pady * 2 + 2)
    rr(d, box, (size + pady * 2) // 2, fill=bg)
    text(d, (xy[0] + padx, xy[1] + pady - 1), s, size, bold, fg)
    return box[2]


def badge(d, xy, s, size=13, fg=GOLD, bg=None):
    pad = 8
    w = measure(d, s, size, True)
    box = (xy[0], xy[1], xy[0] + w + pad * 2, xy[1] + size + 10)
    rr(d, box, (size + 10) // 2, fill=bg or (52, 40, 18), outline=(96, 72, 26))
    text(d, (xy[0] + pad, xy[1] + 3), s, size, True, fg)
    return box[2]


def shield(d, x, y, size, fill=ACCENT, dot=None):
    """盾牌图标 + 放大镜：与程序图标同构（盾 = 守卫，放大镜 = 溯源）。"""
    w = size
    h = int(size * 1.12)
    pts = [
        (x, y + int(h * 0.08)),
        (x + w // 2, y),
        (x + w, y + int(h * 0.08)),
        (x + w, y + int(h * 0.56)),
        (x + w // 2, y + h),
        (x, y + int(h * 0.56)),
    ]
    d.polygon(pts, fill=fill)
    # 放大镜
    cx, cy, r = x + w // 2, y + int(h * 0.42), int(size * 0.19)
    d.ellipse([cx - r, cy - r, cx + r, cy + r], outline=WHITE, width=max(2, size // 16))
    d.line([cx + int(r * 0.7), cy + int(r * 0.7), cx + int(r * 1.5), cy + int(r * 1.5)],
           fill=WHITE, width=max(2, size // 14))
    if dot:
        d.ellipse([x + w - int(size * 0.26), y + int(size * 0.02),
                   x + w + int(size * 0.02), y + int(size * 0.30)], fill=dot)


FEATURES = [
    ("弹窗溯源", "鼠标变靶标，点一下那个弹窗：进程链、签名、启动参数、关联的持久化项一次说清"),
    ("持久化扫描", "注册表自启、启动目录、服务与驱动、计划任务、WMI 订阅、TaskCache 六路并发"),
    ("进程管理器", "CPU / 内存 / 磁盘IO / 网络连接数实时看，可打开目录、反查卸载、强制结束"),
    ("互拉关系", "同目录兄弟、组内父子、共享命名对象；逐组确认后先挂起再同时终止"),
    ("卸载引导", "有卸载程序就调它；没有就查服务/驱动 → 停服务 → 导出备份 → 目录改名"),
    ("复活链检查", "卸载之后逐条告诉你「还有什么会把它拉回来」「删了安不安全」"),
    ("受控重置", "三个条件同时满足才解锁；只给备份清单与恢复入口，不替你格式化"),
    ("可回退", "服务导出 .reg、任务导出 XML、目录改名不删除；5 秒复查 + 重启后复查"),
]

PRINCIPLES = [
    ("只报告，不静默处置", "每个删除动作都要你勾选确认"),
    ("先挂起，后终止", "任一个打不开就整组放弃，不出现「关了一半」"),
    ("删除前先备份", ".reg / XML / 目录改名，每一步都能回退"),
    ("说不清就说不清", "不承诺「清除一切」，失败会如实说失败"),
]


def background(w, h):
    img = Image.new("RGB", (w, h), BG_TOP)
    d = ImageDraw.Draw(img)
    for y in range(h):
        t = y / max(1, h - 1)
        d.line([(0, y), (w, y)], fill=(
            int(BG_TOP[0] + (BG_BOTTOM[0] - BG_TOP[0]) * t),
            int(BG_TOP[1] + (BG_BOTTOM[1] - BG_TOP[1]) * t),
            int(BG_TOP[2] + (BG_BOTTOM[2] - BG_TOP[2]) * t),
        ))
    overlay = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    od = ImageDraw.Draw(overlay)
    od.ellipse([int(-w * 0.18), int(-h * 0.30), int(w * 0.40), int(h * 0.55)],
               fill=(72, 132, 247, 34))
    od.ellipse([int(w * 0.62), int(h * 0.52), int(w * 1.22), int(h * 1.28)],
               fill=(54, 190, 138, 22))
    od.ellipse([int(w * 0.72), int(-h * 0.22), int(w * 1.10), int(h * 0.30)],
               fill=(224, 166, 58, 20))
    img = Image.alpha_composite(img.convert("RGBA"), overlay).convert("RGB")
    return img, ImageDraw.Draw(img)


def poster(path, w, h, scale=1.0, wide_bar=False):
    img, d = background(w, h)
    pad = int(88 * scale)

    shield(d, pad, pad, int(56 * scale), ACCENT, GOLD)
    text(d, (pad + int(74 * scale), pad + int(2 * scale)), "WindowsCleaner", int(34 * scale), True, TEXT)
    chip(d, (pad + int(74 * scale) + measure(d, "WindowsCleaner", int(34 * scale), True) + int(14 * scale),
             pad + int(10 * scale)), "v" + VERSION, ACCENT, ACCENT_SOFT, int(15 * scale), 10, 4, True)

    if wide_bar:
        # 1920x800：左边口号，右边功能网格
        left_w = int(w * 0.42)
        ty = pad + int(92 * scale)
        text(d, (pad, ty), "先看清是谁", int(58 * scale), True, TEXT)
        text(d, (pad, ty + int(74 * scale)), "再决定清不清", int(58 * scale), True, ACCENT)
        text(d, (pad, ty + int(166 * scale)),
             "弹窗溯源 · 持久化扫描 · 进程关系 · 卸载引导 · 复活链检查",
             int(19 * scale), False, SUB)
        text(d, (pad, ty + int(198 * scale)),
             "每一步都能说清依据，每一个动作都能回退。", int(19 * scale), False, SUB)

        bx = pad
        by = ty + int(250 * scale)
        text(d, (bx, by), "设计原则", int(18 * scale), True, GOLD)
        yy = by + int(34 * scale)
        for title, desc in PRINCIPLES:
            d.ellipse([bx, yy + int(4 * scale), bx + int(10 * scale), yy + int(14 * scale)], fill=GREEN)
            text(d, (bx + int(22 * scale), yy), title, int(15 * scale), True, TEXT)
            text(d, (bx + int(22 * scale), yy + int(22 * scale)), desc, int(12.5 * scale), False, SUB)
            yy += int(54 * scale)

        gx = pad + left_w
        gy = pad + int(92 * scale)
        cols = 2
        card_w = (w - gx - pad - int(20 * scale)) // cols
        card_h = int(92 * scale)
        for i, (title, desc) in enumerate(FEATURES[:8]):
            col = i % cols
            row = i // cols
            x = gx + col * (card_w + int(20 * scale))
            y = gy + row * (card_h + int(14 * scale))
            rr(d, (x, y, x + card_w, y + card_h), int(12 * scale), fill=CARD, outline=BORDER)
            text(d, (x + int(16 * scale), y + int(12 * scale)), title, int(16 * scale), True, TEXT)
            # 描述按宽度截断成两行
            words = desc
            max_w = card_w - int(30 * scale)
            line1, line2 = "", ""
            for ch in words:
                if measure(d, line1 + ch, int(12 * scale)) <= max_w:
                    line1 += ch
                elif measure(d, line2 + ch, int(12 * scale)) <= max_w:
                    line2 += ch
                else:
                    break
            if line2 and len(line1) + len(line2) < len(words):
                line2 = line2[:-1] + "…"
            text(d, (x + int(16 * scale), y + int(40 * scale)), line1, int(12 * scale), False, SUB)
            if line2:
                text(d, (x + int(16 * scale), y + int(60 * scale)), line2, int(12 * scale), False, SUB)

        fy = h - int(46 * scale)
        d.line([(pad, fy), (w - pad, fy)], fill=BORDER)
        text(d, (pad, fy + int(12 * scale)),
             "免安装 · 不自动点击/拦截弹窗 · 不静默卸载 · 不碰系统关键服务", int(13 * scale), False, SUB)
        right = "WindowsCleaner " + VERSION
        text(d, (w - pad - measure(d, right, int(13 * scale), True), fy + int(12 * scale)),
             right, int(13 * scale), True, SUB)

    else:
        ty = pad + int(96 * scale)
        text(d, (pad, ty), "先看清是谁弹的", int(46 * scale), True, TEXT)
        text(d, (pad, ty + int(60 * scale)), "再决定清不清", int(46 * scale), True, ACCENT)
        text(d, (pad, ty + int(132 * scale)),
             "弹窗溯源 · 持久化扫描 · 进程关系 · 卸载引导 · 复活链检查 · 受控重置",
             int(17 * scale), False, SUB)

        # 功能卡：两列
        gy = ty + int(180 * scale)
        cols = 2
        gap = int(18 * scale)
        card_w = (w - pad * 2 - gap) // cols
        card_h = int(112 * scale)
        for i, (title, desc) in enumerate(FEATURES[:8]):
            col = i % cols
            row = i // cols
            x = pad + col * (card_w + gap)
            y = gy + row * (card_h + int(12 * scale))
            rr(d, (x, y, x + card_w, y + card_h), int(14 * scale), fill=CARD, outline=BORDER)
            rr(d, (x + int(14 * scale), y + int(14 * scale), x + int(18 * scale), y + card_h - int(14 * scale)),
               int(2 * scale), fill=ACCENT if i % 3 else GOLD)
            text(d, (x + int(30 * scale), y + int(14 * scale)), title, int(18 * scale), True, TEXT)
            max_w = card_w - int(48 * scale)
            line1, line2, line3 = "", "", ""
            for ch in desc:
                if measure(d, line1 + ch, int(12.5 * scale)) <= max_w:
                    line1 += ch
                elif measure(d, line2 + ch, int(12.5 * scale)) <= max_w:
                    line2 += ch
                elif measure(d, line3 + ch, int(12.5 * scale)) <= max_w:
                    line3 += ch
                else:
                    line3 = line3[:-1] + "…"
                    break
            text(d, (x + int(30 * scale), y + int(44 * scale)), line1, int(12.5 * scale), False, SUB)
            if line2:
                text(d, (x + int(30 * scale), y + int(64 * scale)), line2, int(12.5 * scale), False, SUB)
            if line3:
                text(d, (x + int(30 * scale), y + int(84 * scale)), line3, int(12.5 * scale), False, SUB)

        # 设计原则条
        py = gy + 4 * (card_h + int(12 * scale)) + int(6 * scale)
        text(d, (pad, py), "设计原则", int(16 * scale), True, GOLD)
        cx = pad
        for title, desc in PRINCIPLES:
            label = title
            wd = measure(d, label, int(13 * scale), True) + int(24 * scale)
            if cx + wd > w - pad:
                break
            rr(d, (cx, py + int(28 * scale), cx + wd, py + int(56 * scale)),
               int(14 * scale), fill=(26, 36, 52), outline=BORDER)
            text(d, (cx + int(12 * scale), py + int(33 * scale)), label, int(13 * scale), True, SUB)
            cx += wd + int(8 * scale)

        fy = h - int(46 * scale)
        d.line([(pad, fy), (w - pad, fy)], fill=BORDER)
        text(d, (pad, fy + int(12 * scale)),
             "免安装 · 不自动点击/拦截弹窗 · 不静默卸载 · 不碰系统关键服务", int(13 * scale), False, SUB)
        right = "WindowsCleaner " + VERSION
        text(d, (w - pad - measure(d, right, int(13 * scale), True), fy + int(12 * scale)),
             right, int(13 * scale), True, SUB)

    img.save(path)
    print("saved", path, img.size)


# ───────────────────────── 界面示意图 ─────────────────────────

W, H = 1440, 900
NAV = ["弹窗溯源", "持久化扫描", "进程", "进程关系", "卸载引导", "复活链", "受控重置", "操作日志", "设置"]


def window(title, subtitle, active, painter, footer):
    img = Image.new("RGB", (W, H), (245, 247, 251))
    d = ImageDraw.Draw(img)

    # 顶栏
    rr(d, (0, 0, W, 48), 0, fill=(255, 255, 255))
    d.line([(0, 48), (W, 48)], fill=(226, 232, 240))
    shield(d, 16, 12, 22, ACCENT, GOLD)
    text(d, (48, 14), "WindowsCleaner", 13, True, (22, 32, 58))
    text(d, (W - 250, 16), "● 管理员    ☾    —  □  ✕", 12, False, (120, 132, 152))

    # 左侧导航
    rr(d, (0, 48, 178, H), 0, fill=(255, 255, 255))
    d.line([(178, 48), (178, H)], fill=(226, 232, 240))
    y = 74
    for item in NAV:
        on = item == active
        if on:
            rr(d, (10, y - 8, 168, y + 24), 9, fill=(232, 240, 254))
        text(d, (30, y), item, 14, on, ACCENT if on else (91, 107, 133))
        y += 40

    text(d, (206, 72), title, 25, True, (22, 32, 58))
    text(d, (206, 108), subtitle, 12, False, (91, 107, 133))
    painter(d, 206, 132)

    d.line([(0, H - 42), (W, H - 42)], fill=(226, 232, 240))
    text(d, (22, H - 29), footer, 11, False, (120, 132, 152))
    return img


def save(img, name):
    path = os.path.join(OUT, name)
    img.save(path)
    print("saved", path)


def panel(d, box, title=None):
    rr(d, box, 12, fill=(255, 255, 255), outline=(226, 232, 240))
    if title:
        text(d, (box[0] + 16, box[1] + 12), title, 14, True, (22, 32, 58))


def page_trace(d, x, y):
    panel(d, (x, y, x + 690, y + 470), "进程链")
    rows = [
        ("explorer.exe", "C:\\Windows\\explorer.exe", "Microsoft Windows", "正常", (34, 160, 107)),
        ("Setup.exe", "C:\\Users\\me\\Downloads\\Setup.exe", "无签名", "可疑", (229, 83, 75)),
        ("bundled_helper.exe", "C:\\Users\\me\\AppData\\Roaming\\Helper\\helper.exe", "无签名", "可疑", (229, 83, 75)),
    ]
    yy = y + 48
    for name, path, signer, state, color in rows:
        rr(d, (x + 16, yy, x + 674, yy + 70), 9, fill=(248, 250, 253), outline=(232, 238, 246))
        text(d, (x + 30, yy + 10), name, 14, True, (22, 32, 58))
        text(d, (x + 30, yy + 32), path, 11, False, (120, 132, 152))
        rr(d, (x + 540, yy + 20, x + 660, yy + 48), 14, fill=color)
        text(d, (x + 552, yy + 24), state, 12, True, WHITE)
        yy += 82

    panel(d, (x + 706, y, x + 1010, y + 470), "身份证明")
    text(d, (x + 722, y + 48), "签名：无", 13, True, (229, 83, 75))
    text(d, (x + 722, y + 72), "证书：无", 12, False, (120, 132, 152))
    text(d, (x + 722, y + 98), "启动参数：", 12, False, (91, 107, 133))
    text(d, (x + 722, y + 120), "-enc <base64>", 12, False, (229, 83, 75))
    text(d, (x + 722, y + 156), "关联持久化项", 13, True, (22, 32, 58))
    for i, item in enumerate(["注册表 Run", "启动目录 lnk", "计划任务"]):
        rr(d, (x + 722, y + 184 + i * 40, x + 992, y + 214 + i * 40), 8,
           fill=(253, 240, 224), outline=(240, 214, 168))
        text(d, (x + 736, y + 190 + i * 40), item, 12, False, (150, 96, 24))


def page_scan(d, x, y):
    panel(d, (x, y, x + 1010, y + 90), None)
    for i, (label, value, color) in enumerate([
        ("扫描条目", "1,335", (22, 32, 58)),
        ("高风险", "37", (229, 83, 75)),
        ("中风险", "214", (232, 145, 45)),
        ("受保护（不处置）", "96", (34, 160, 107)),
    ]):
        xx = x + 24 + i * 250
        text(d, (xx, y + 18), label, 12, False, (120, 132, 152))
        text(d, (xx, y + 40), value, 24, True, color)

    panel(d, (x, y + 106, x + 1010, y + 470), "扫描结果")
    head = ["类型", "名称", "位置", "风险", "依据"]
    xs = [x + 20, x + 150, x + 330, x + 700, x + 790]
    for i, h in enumerate(head):
        text(d, (xs[i], y + 142), h, 12, True, (91, 107, 133))
    rows = [
        ("注册表自启", "Helper", "HKCU\\...\\Run\\Helper", "高", "无签名 + 用户目录"),
        ("计划任务", "UpdateTask", "\\Microsoft\\...\\Update", "中", "微软签名，仅报告"),
        ("服务", "SvcHostX", "C:\\ProgramData\\...\\x.exe", "高", "服务路径在用户可写目录"),
        ("启动目录", "Setup.lnk", "启动\\Setup.lnk", "高", "指向临时目录"),
    ]
    yy = y + 170
    for i, (kind, name, loc, risk, why) in enumerate(rows):
        if i % 2 == 0:
            rr(d, (x + 12, yy - 6, x + 998, yy + 44), 8, fill=(248, 250, 253))
        text(d, (xs[0], yy), kind, 12, False, (91, 107, 133))
        text(d, (xs[1], yy), name, 12, True, (22, 32, 58))
        text(d, (xs[2], yy), loc, 11, False, (120, 132, 152))
        color = (229, 83, 75) if risk == "高" else (232, 145, 45)
        text(d, (xs[3], yy), risk, 12, True, color)
        text(d, (xs[4], yy), why, 11, False, (120, 132, 152))
        yy += 62


def page_relation(d, x, y):
    panel(d, (x, y, x + 640, y + 470), "互拉关系（1 组）")
    text(d, (x + 18, y + 46), "同目录 + 同签名 + 相互拉起", 12, False, (120, 132, 152))
    names = ["Helper.exe", "HelperWorker.exe", "HelperUI.exe", "HelperUpdater.exe"]
    yy = y + 80
    for i, name in enumerate(names):
        rr(d, (x + 18, yy, x + 620, yy + 54), 9, fill=(248, 250, 253), outline=(232, 238, 246))
        d.ellipse([x + 34, yy + 18, x + 50, yy + 34], fill=(229, 83, 75))
        text(d, (x + 62, yy + 10), name, 13, True, (22, 32, 58))
        text(d, (x + 62, yy + 30), "PID " + str(12000 + i * 8) + " · 无签名", 11, False, (120, 132, 152))
        yy += 66

    panel(d, (x + 656, y, x + 1010, y + 470), "同时关闭")
    steps = [
        ("① 全部挂起", "NtSuspendProcess，逐个确认线程已挂起"),
        ("② 用户确认", "勾选「我已了解」后才能点"),
        ("③ 统一终止", "任一个打不开就整组放弃"),
        ("④ 5 秒复查", "有复活就明说，不假装清干净"),
    ]
    yy = y + 50
    for title, desc in steps:
        text(d, (x + 674, yy), title, 13, True, (22, 32, 58))
        text(d, (x + 674, yy + 22), desc, 11, False, (120, 132, 152))
        yy += 84
    rr(d, (x + 674, y + 384, x + 992, y + 428), 10, fill=(232, 240, 254), outline=(190, 210, 246))
    text(d, (x + 700, y + 396), "先挂起，后终止 · 不出现「关了一半」", 12, True, ACCENT)


def page_revival(d, x, y):
    panel(d, (x, y, x + 1010, y + 470), "复活链检查")
    rows = [
        ("计划任务 UpdateTask", "会把它拉回来", "删除前先导出 XML", (229, 83, 75)),
        ("服务 HelperSvc", "会把它拉回来", "停服务 → 导出 .reg → 再删", (232, 145, 45)),
        ("注册表 Run", "不会复活", "可直接删（已备份）", (34, 160, 107)),
        ("WMI 订阅", "会把它拉回来", "需管理员；只报告不处置", (229, 83, 75)),
    ]
    yy = y + 50
    for title, verdict, action, color in rows:
        rr(d, (x + 16, yy, x + 994, yy + 80), 10, fill=(248, 250, 253), outline=(232, 238, 246))
        text(d, (x + 34, yy + 12), title, 13, True, (22, 32, 58))
        text(d, (x + 34, yy + 36), "结论：" + verdict, 12, False, color)
        text(d, (x + 520, yy + 36), "怎么做：" + action, 12, False, (91, 107, 133))
        yy += 92
    text(d, (x + 20, y + 430), "说不清就说不清：拿不到证据的条目会标「没有验证到」，不下结论。",
         12, False, (120, 132, 152))


def main():
    poster(os.path.join(OUT, "WindowsCleaner-%s-宣传图-1920x1080.png" % VERSION), 1920, 1080, 1.0)
    poster(os.path.join(OUT, "WindowsCleaner-%s-宣传图-1080x1080.png" % VERSION), 1080, 1080, 0.72)
    poster(os.path.join(OUT, "WindowsCleaner-%s-宣传图-1920x800.png" % VERSION), 1920, 800, 0.86, wide_bar=True)

    shots = [
        ("01-弹窗溯源", "弹窗溯源", "点一下那个弹窗：进程链、身份证明、启动参数、关联持久化项", page_trace,
         "WindowsCleaner " + VERSION + " · 界面示意图（按真实布局合成，非屏幕截图）"),
        ("02-持久化扫描", "持久化扫描", "六路并发扫描；高风险 / 中风险 / 受保护分开列，依据写清楚", page_scan,
         "WindowsCleaner " + VERSION + " · 界面示意图（按真实布局合成，非屏幕截图）"),
        ("03-互拉关系", "进程关系", "同目录兄弟、父子、共享命名对象；逐组确认后同时关闭", page_relation,
         "WindowsCleaner " + VERSION + " · 界面示意图（按真实布局合成，非屏幕截图）"),
        ("04-复活链检查", "复活链", "卸载之后还有什么会把它拉回来，删了安不安全", page_revival,
         "WindowsCleaner " + VERSION + " · 界面示意图（按真实布局合成，非屏幕截图）"),
    ]
    for name, active, subtitle, painter, footer in shots:
        save(window(name.split("-", 1)[1], subtitle, active, painter, footer),
             "WindowsCleaner-%s-界面示意-%s.png" % (VERSION, name))
    print("done", VERSION)


if __name__ == "__main__":
    main()
