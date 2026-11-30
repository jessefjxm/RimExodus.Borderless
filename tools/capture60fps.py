"""中心小区域 60fps 采样：把"测到变暗的那一张"原样保存 + 记录全帧均值序列（2026-11-30）。"""
import os, sys, time
from PIL import ImageGrab, ImageStat

dur = float(sys.argv[1]); outdir = sys.argv[2]
x0, y0, x1, y1 = (int(v) for v in sys.argv[3:7])
os.makedirs(outdir, exist_ok=True)
box = (x0, y0, x1, y1)
hist = []
t0 = time.perf_counter(); n = 0; saves = 0; mn = 255.0; mn_t = 0.0
series = []
print("start box=%s dur=%.1f wall=%s" % (box, dur, time.strftime("%H:%M:%S")), flush=True)
while True:
    now = time.perf_counter()
    if now - t0 > dur: break
    small = ImageGrab.grab(bbox=box)          # 只抓中心区：够快（60fps）
    mean = ImageStat.Stat(small.convert("L")).mean[0]
    n += 1
    t = now - t0
    series.append((round(t, 3), round(mean, 1)))
    if mean < mn: mn, mn_t = mean, t
    base = sorted(hist)[len(hist)//2] if len(hist) > 8 else None
    if mean < 35 or (base is not None and mean < base * 0.62):
        saves += 1
        p = os.path.join(outdir, "dark_%05d_%03d.png" % (n, int(mean)))
        small.save(p)                          # 保存的就是测到的那一帧（区域图）
        print("DARK n=%d mean=%.0f base=%s t=%.2f wall=%s -> %s" % (n, mean, ("%.0f" % base) if base is not None else "-", t, time.strftime("%H:%M:%S"), os.path.basename(p)), flush=True)
    hist.append(mean)
    if len(hist) > 40: hist.pop(0)
total = time.perf_counter() - t0
with open(os.path.join(outdir, "means.txt"), "w", encoding="utf-8") as f:
    for e in series: f.write("%.3f %.1f\n" % e)
print("done n=%d saves=%d min=%.0f@t=%.2f elapsed=%.2f fps=%.1f" % (n, saves, mn, mn_t, total, n / total), flush=True)
