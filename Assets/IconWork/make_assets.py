import struct, zlib, os

SRC = r"D:\桌面\Working\iMagUWP\iMag\Assets\IconWork\iM_icon_1024.png"
OUT = r"D:\桌面\Working\iMagUWP\iMag\Assets\IconWork\generated"
os.makedirs(OUT, exist_ok=True)


def read_png(path):
    data = open(path, 'rb').read()
    assert data[:8] == b'\x89PNG\r\n\x1a\n'
    pos = 8
    idat = b''
    w = h = bd = ct = interlace = None
    while pos < len(data):
        ln = struct.unpack('>I', data[pos:pos + 4])[0]
        typ = data[pos + 4:pos + 8]
        chunk = data[pos + 8:pos + 8 + ln]
        if typ == b'IHDR':
            w, h, bd, ct, comp, filt, interlace = struct.unpack('>IIBBBBB', chunk)
        elif typ == b'IDAT':
            idat += chunk
        elif typ == b'IEND':
            break
        pos += 12 + ln
    assert bd == 8 and interlace == 0
    raw = zlib.decompress(idat)
    ch = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[ct]
    stride = w * ch
    rows = []
    prev = bytearray(stride)
    p = 0
    for y in range(h):
        f = raw[p]; p += 1
        line = bytearray(raw[p:p + stride]); p += stride
        if f == 1:
            for i in range(ch, stride):
                line[i] = (line[i] + line[i - ch]) & 0xFF
        elif f == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 0xFF
        elif f == 3:
            for i in range(stride):
                left = line[i - ch] if i >= ch else 0
                line[i] = (line[i] + ((left + prev[i]) >> 1)) & 0xFF
        elif f == 4:
            for i in range(stride):
                a = line[i - ch] if i >= ch else 0
                b = prev[i]
                c = prev[i - ch] if i >= ch else 0
                pa = abs(b - c); pb = abs(a - c); pc = abs(a + b - 2 * c)
                pr = a if (pa <= pb and pa <= pc) else (b if pb <= pc else c)
                line[i] = (line[i] + pr) & 0xFF
        rows.append(line)
        prev = line
    return w, h, ch, rows


def write_png(path, w, h, rows_rgb):
    def chunk(typ, payload):
        return (struct.pack('>I', len(payload)) + typ + payload +
                struct.pack('>I', zlib.crc32(typ + payload) & 0xFFFFFFFF))
    raw = b''.join(b'\x00' + bytes(r) for r in rows_rgb)
    png = b'\x89PNG\r\n\x1a\n'
    png += chunk(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 2, 0, 0, 0))
    png += chunk(b'IDAT', zlib.compress(raw, 9))
    png += chunk(b'IEND', b'')
    open(path, 'wb').write(png)


def resize_box(rows, sw, sh, dw, dh):
    out = []
    for dy in range(dh):
        y0 = dy * sh // dh
        y1 = max(y0 + 1, (dy + 1) * sh // dh)
        row = bytearray(dw * 3)
        for dx in range(dw):
            x0 = dx * sw // dw
            x1 = max(x0 + 1, (dx + 1) * sw // dw)
            r = g = b = n = 0
            for yy in range(y0, y1):
                s = rows[yy]
                for xx in range(x0, x1):
                    j = xx * 3
                    r += s[j]; g += s[j + 1]; b += s[j + 2]
                    n += 1
            i = dx * 3
            row[i] = r // n; row[i + 1] = g // n; row[i + 2] = b // n
        out.append(row)
    return out


def resize_alpha(arows, sw, sh, dw, dh):
    out = []
    for dy in range(dh):
        y0 = dy * sh // dh
        y1 = max(y0 + 1, (dy + 1) * sh // dh)
        row = bytearray(dw)
        for dx in range(dw):
            x0 = dx * sw // dw
            x1 = max(x0 + 1, (dx + 1) * sw // dw)
            s = n = 0
            for yy in range(y0, y1):
                ar = arows[yy]
                for xx in range(x0, x1):
                    s += ar[xx]; n += 1
            row[dx] = s // n
        out.append(row)
    return out


w, h, ch, rows = read_png(SRC)
print('master', w, h, 'ch', ch)
top = (rows[14][(w // 2) * 3], rows[14][(w // 2) * 3 + 1], rows[14][(w // 2) * 3 + 2])
bottom = (rows[h - 15][(w // 2) * 3], rows[h - 15][(w // 2) * 3 + 1], rows[h - 15][(w // 2) * 3 + 2])
print('top', top, 'bottom', bottom)

# ---- square icons ----
sizes = {
    'Square150x150Logo.scale-200.png': 300,
    'Square44x44Logo.scale-200.png': 88,
    'Square44x44Logo.targetsize-24_altform-unplated.png': 24,
    'StoreLogo.png': 50,
    'LockScreenLogo.scale-200.png': 48,
    'StoreListing_300x300.png': 300,
    'StoreDisplay_150x150.png': 150,
    'StoreDisplay_71x71.png': 71,
}
for name, size in sizes.items():
    r = resize_box(rows, w, h, size, size)
    write_png(os.path.join(OUT, name), size, size, r)
    print('wrote', name, size)

# ---- monogram alpha for splash / wide ----
x0, x1, y0, y1 = 150, 880, 200, 820
alpha = []
minx, maxx, miny, maxy = 10 ** 9, -1, 10 ** 9, -1
for y in range(y0, y1):
    s = rows[y]
    ar = []
    for x in range(x0, x1):
        j = x * 3
        L = 0.299 * s[j] + 0.587 * s[j + 1] + 0.114 * s[j + 2]
        a = int(max(0, min(255, (L - 170) / 85 * 255)))
        ar.append(a)
        if a > 16:
            if x < minx: minx = x
            if x > maxx: maxx = x
            if y < miny: miny = y
            if y > maxy: maxy = y
    alpha.append(ar)
bx0, bx1 = minx - x0, maxx - x0 + 1
by0, by1 = miny - y0, maxy - y0 + 1
crop = [r[bx0:bx1] for r in alpha[by0:by1]]
bw, bh = bx1 - bx0, by1 - by0
print('monogram bbox', bw, bh, 'at', minx, miny)


def gradient(w, h):
    out = []
    for y in range(h):
        t = y / (h - 1)
        c = (int(top[0] * (1 - t) + bottom[0] * t),
             int(top[1] * (1 - t) + bottom[1] * t),
             int(top[2] * (1 - t) + bottom[2] * t))
        out.append(bytearray(bytes(c) * w))
    return out


def make_banner(w, h, target_hW, name):
    th = target_hW
    tw = int(bw * th / bh)
    sc = resize_alpha(crop, bw, bh, tw, th)
    canvas = gradient(w, h)
    ox = (w - tw) // 2
    oy = (h - th) // 2
    for y in range(th):
        row = canvas[y + oy]
        for x in range(tw):
            a = sc[y][x]
            if a <= 0:
                continue
            i = (x + ox) * 3
            row[i] = (255 * a + row[i] * (255 - a)) // 255
            row[i + 1] = (255 * a + row[i + 1] * (255 - a)) // 255
            row[i + 2] = (255 * a + row[i + 2] * (255 - a)) // 255
    write_png(os.path.join(OUT, name), w, h, canvas)
    print('wrote', name, w, h, 'monogram', tw, th)


make_banner(620, 300, 150, 'Wide310x150Logo.scale-200.png')
make_banner(1240, 600, 260, 'SplashScreen.scale-200.png')
# 商店列表可选图：9:16 海报（720×1080）与 1:1 盒装图（1080×1080）
make_banner(720, 1080, 300, 'StorePoster_720x1080.png')
make_banner(1080, 1080, 420, 'StoreBoxArt_1080x1080.png')
print('DONE ->', OUT)
