"""从主图标生成托盘用的单色 ICO（浅色 / 深色两版）。

思路：主图标是深紫色底 + 白色「iM」。托盘图标通常是单色字形，
因此按亮度提取字形作为 alpha（紫色底亮度低 -> 透明，白色字形 -> 不透明），
再分别着色为：
  - tray-dark.ico  ：近黑色字形（用于浅色任务栏 / 浅色主题）
  - tray-light.ico ：白色字形  （用于深色任务栏 / 深色主题）
不含第三方依赖（纯 zlib + struct）。
"""
import struct, zlib, os

SRC = r"D:\桌面\Working\iMagUWP\iMag\Assets\IconWork\iM_icon_1024.png"
OUT = r"D:\桌面\Working\iMagUWP\iMag\Assets"
SIZES = [16, 20, 24, 32, 40, 48]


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


def png_bytes(w, h, rows_rgba):
    def chunk(typ, payload):
        return (struct.pack('>I', len(payload)) + typ + payload +
                struct.pack('>I', zlib.crc32(typ + payload) & 0xFFFFFFFF))
    raw = b''.join(b'\x00' + bytes(r) for r in rows_rgba)
    out = b'\x89PNG\r\n\x1a\n'
    out += chunk(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 6, 0, 0, 0))
    out += chunk(b'IDAT', zlib.compress(raw, 9))
    out += chunk(b'IEND', b'')
    return out


def write_ico(path, blobs):
    """blobs: [(size, png_bytes), ...]"""
    n = len(blobs)
    header = struct.pack('<HHH', 0, 1, n)
    offset = 6 + 16 * n
    entries = b''
    for size, blob in blobs:
        entries += struct.pack('<BBBBHHII',
                               size if size < 256 else 0,
                               size if size < 256 else 0,
                               0, 0, 1, 32, len(blob), offset)
        offset += len(blob)
    with open(path, 'wb') as f:
        f.write(header + entries)
        for _, blob in blobs:
            f.write(blob)


def glyph_alpha_rows(rows, sw, sh, dw, dh):
    """把源图按面积平均缩到 dw×dh，并按亮度换算成字形 alpha。"""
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
                src = rows[yy]
                for xx in range(x0, x1):
                    j = xx * 3
                    lum = (src[j] * 299 + src[j + 1] * 587 + src[j + 2] * 114) // 1000
                    s += lum
                    n += 1
            lum = s // n
            # 紫色底亮度 ~46，白色字形 ~252：96..216 之间做线性过渡
            a = (lum - 96) * 255 // 120
            row[dx] = 0 if a < 0 else (255 if a > 255 else a)
        out.append(row)
    return out


w, h, ch, rows = read_png(SRC)
print('master', w, h, 'ch', ch)

for name, rgb in (('tray-dark.ico', (24, 24, 24)), ('tray-light.ico', (255, 255, 255))):
    blobs = []
    for size in SIZES:
        alpha = glyph_alpha_rows(rows, w, h, size, size)
        rgba = []
        for arow in alpha:
            line = bytearray(size * 4)
            for x in range(size):
                i = x * 4
                line[i] = rgb[0]; line[i + 1] = rgb[1]; line[i + 2] = rgb[2]
                line[i + 3] = arow[x]
            rgba.append(line)
        blobs.append((size, png_bytes(size, size, rgba)))
    path = os.path.join(OUT, name)
    write_ico(path, blobs)
    print('wrote', path, os.path.getsize(path), 'bytes')
