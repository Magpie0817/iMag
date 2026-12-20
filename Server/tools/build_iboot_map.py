#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
生成 iBoot -> iOS 版本对照表（dl/iboot_map.json）。

数据来源：https://theapplewiki.com/wiki/IBoot_(Bootloader) 的
「iOS/iPadOS (iPad, iPhone, iPod touch)」表格（iBoot Version / Software Version / Build Number）。

用法：
    python3 build_iboot_map.py                # 联网抓取并写 dl/iboot_map.json
    python3 build_iboot_map.py page.html out  # 从已保存的页面生成

输出格式：
    {
      "version": 1,
      "source": "...",
      "updated": "2026-12-20",
      "map": { "iBoot-3406.60.10": ["10.3.2", "10.3.3", "10.3.4"], ... },   # 正式版
      "pre": { "iBoot-294": ["2.0 beta 2"], ... }                          # 只有 beta 的 iBoot
    }
iBoot 键统一为 "iBoot-<基础版本>"：去掉 wiki 里的 ~seed 后缀（设备恢复模式的 SRTG
只报基础版本，例如 iBoot-3406.60.10，不带 ~70）。
"""
import datetime
import html
import json
import os
import re
import sys
import urllib.request

SOURCE_URL = 'https://theapplewiki.com/wiki/IBoot_(Bootloader)'
DEFAULT_OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'php', 'dl', 'iboot_map.json')

IBOOT_RE = re.compile(r'iBoot-([0-9A-Za-z.]+)')
SW_RE = re.compile(r'^(\d+(?:\.\d+){0,2})')


def fetch(url=SOURCE_URL):
    req = urllib.request.Request(url, headers={'User-Agent': 'Mozilla/5.0 (iMag iboot map builder)'})
    with urllib.request.urlopen(req, timeout=60) as r:
        return r.read().decode('utf-8', 'ignore')


def cell_text(c):
    return html.unescape(re.sub(r'\s+', ' ', re.sub(r'<[^>]+>', ' ', c))).strip()


def parse_table(rows_html):
    """展开 rowspan，得到每行固定三列：(iBoot Version, Software Version, Build Number)。"""
    carry = {}
    out = []
    for r in rows_html:
        tds = re.findall(r'<t[dh]([^>]*)>(.*?)</t[dh]>', r, re.S)
        if not tds:
            continue
        cells = []
        col = 0
        nextcarry = {}
        for attrs, body in tds:
            while col in carry and carry[col][1] > 0:
                cells.append(carry[col][0])
                carry[col][1] -= 1
                if carry[col][1] > 0:
                    nextcarry[col] = carry[col]
                col += 1
            rs = 1
            m = re.search(r'rowspan\s*=\s*"?(\d+)', attrs)
            if m:
                rs = int(m.group(1))
            val = cell_text(body)
            cells.append(val)
            if rs > 1:
                nextcarry[col] = [val, rs - 1]
            col += 1
        for c in sorted(carry):
            if c >= col and carry[c][1] > 0:
                cells.append(carry[c][0])
                carry[c][1] -= 1
                if carry[c][1] > 0:
                    nextcarry[c] = carry[c]
        carry = nextcarry
        out.append(cells)
    return out


def ios_table_html(page):
    """截出 iOS/iPadOS 那一节的表格。"""
    m = re.search(r'id="iOS/iPadOS[^"]*"', page)
    start = m.start() if m else 0
    t0 = page.find('<table', start)
    if t0 < 0:
        raise SystemExit('未找到 iOS/iPadOS 表格')
    t1 = page.find('</table>', t0)
    return page[t0:t1 + len('</table>')]


def ver_key(v):
    m = SW_RE.match(v)
    parts = [int(x) for x in (m.group(1) if m else '0').split('.')]
    while len(parts) < 4:
        parts.append(0)
    return (parts, v)


def build(page):
    table = ios_table_html(page)
    rows_html = re.findall(r'<tr[^>]*>(.*?)</tr>', table, re.S)
    grid = parse_table(rows_html)
    rel = {}
    pre = {}
    for c in grid:
        if len(c) != 3 or c[0] == 'iBoot Version':
            continue
        ib, sw, bd = c
        m = IBOOT_RE.search(ib)
        ms = SW_RE.match(sw)
        if not m or not ms:
            continue
        base = 'iBoot-' + m.group(1).split('~')[0]
        ver = ms.group(1)
        is_pre = bool(re.search(r'beta|RC|Pre-release', sw)) and 'GM' not in sw and 'factory' not in sw
        target = pre if is_pre else rel
        # 正式版只留版本号；beta 保留原始文案（如 "17.0 beta 3"），避免把 beta 当成正式版展示
        target.setdefault(base, set()).add(re.sub(r'\s+', ' ', sw).strip() if is_pre else ver)
    # 正式版表里出现过的 iBoot 不再进 pre
    rel_out = {k: sorted(v, key=ver_key) for k, v in sorted(rel.items())}
    pre_out = {k: sorted(v, key=ver_key) for k, v in sorted(pre.items()) if k not in rel}
    return rel_out, pre_out


def main():
    if len(sys.argv) >= 3:
        page = open(sys.argv[1], encoding='utf-8').read()
        out = sys.argv[2]
    elif len(sys.argv) == 2:
        page = open(sys.argv[1], encoding='utf-8').read()
        out = DEFAULT_OUT
    else:
        page = fetch()
        out = DEFAULT_OUT
    rel, pre = build(page)
    doc = {
        'version': 1,
        'source': SOURCE_URL,
        'updated': datetime.date.today().isoformat(),
        'map': rel,
        'pre': pre,
    }
    os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
    with open(out, 'w', encoding='utf-8') as f:
        json.dump(doc, f, ensure_ascii=False, indent=1, sort_keys=False)
    print('map', len(rel), 'pre', len(pre), '->', os.path.abspath(out))


if __name__ == '__main__':
    main()
