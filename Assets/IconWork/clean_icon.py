import struct, zlib, os

SRC = r"D:\桌面\Working\iMagUWP\iMag\Assets\IconWork\Minimalist_Windows_desktop_app_2026-10-31T14-06-40.png"
DST = r"D:\桌面\Working\iMagUWP\iMag\Assets\IconWork\iM_icon_1024.png"


def read_png(path):
    data = open(path, 'rb').read()
    assert data[:8] == b'\x89PNG\r\n\x1a\n', 'not a png'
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
    assert bd == 8 and interlace == 0, (bd, interlace)
    raw = zlib.decompress(idat)
    channels = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[ct]
    bpp = channels
    stride = w * bpp
    rows = []
    prev = bytearray(stride)
    p = 0
    for y in range(h):
        f = raw[p]
        p += 1
        line = bytearray(raw[p:p + stride])
        p += stride
        if f == 1:
            for i in range(bpp, stride):
                line[i] = (line[i] + line[i - bpp]) & 0xFF
        elif f == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 0xFF
        elif f == 3:
            for i in range(stride):
                left = line[i - bpp] if i >= bpp else 0
                line[i] = (line[i] + ((left + prev[i]) >> 1)) & 0xFF
        elif f == 4:
            for i in range(stride):
                a = line[i - bpp] if i >= bpp else 0
                b = prev[i]
                c = prev[i - bpp] if i >= bpp else 0
                pa = abs(b - c)
                pb = abs(a - c)
                pc = abs(a + b - 2 * c)
                pr = a if (pa <= pb and pa <= pc) else (b if pb <= pc else c)
                line[i] = (line[i] + pr) & 0xFF
        rows.append(line)
        prev = line
    return w, h, ct, channels, rows


def write_png(path, w, h, rows_rgb):
    def chunk(typ, payload):
        return (struct.pack('>I', len(payload)) + typ + payload +
                struct.pack('>I', zlib.crc32(typ + payload) & 0xFFFFFFFF))

    raw = b''.join(b'\x00' + bytes(r) for r in rows_rgb)
    png = b'\x89PNG\r\n\x1a\n'
    png += chunk(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 2, 0, 0, 0))
    png += chunk(b'IDAT', zlib.compress(raw, 9))
    png += chunk(b'IEND', b'')
    with open(path, 'wb') as f:
        f.write(png)


w, h, ct, ch, rows = read_png(SRC)
print('PNG', w, h, 'colortype', ct, 'channels', ch)


def px(x, y):
    r = rows[y]
    i = x * ch
    if ch >= 3:
        return (r[i], r[i + 1], r[i + 2])
    return (r[i], r[i], r[i])


top = px(w // 2, 14)
bottom = px(w // 2, h - 14)
print('top', top, 'bottom', bottom)

out = []
for y in range(h):
    t = y / (h - 1)
    base = (int(top[0] * (1 - t) + bottom[0] * t),
            int(top[1] * (1 - t) + bottom[1] * t),
            int(top[2] * (1 - t) + bottom[2] * t))
    row = bytearray(bytes(base) * w)
    if 220 <= y < 800:
        src = rows[y]
        for x in range(170, 860):
            j = x * ch
            rr, gg, bb = src[j], src[j + 1], src[j + 2]
            L = 0.299 * rr + 0.587 * gg + 0.114 * bb
            if L > 170:
                a = (L - 170) / 85.0
                if a > 1:
                    a = 1.0
                i = x * 3
                row[i] = int(255 * a + base[0] * (1 - a))
                row[i + 1] = int(255 * a + base[1] * (1 - a))
                row[i + 2] = int(255 * a + base[2] * (1 - a))
    out.append(row)

write_png(DST, w, h, out)
print('saved', DST, os.path.getsize(DST), 'bytes')
