#!/usr/bin/env python3
"""
iMag 固件密钥抓取器：theapplewiki 的密钥页 → JSON。

三跳：
  1) https://theapplewiki.com/wiki/Firmware_Keys/{major}.x
     找「链接文本 == 机型」且 href 含构建号的密钥页
     （页面名用系统代号，如 Keys:Sochi_11D257_(iPhone3,1)）
  2) 索引页链接偶尔失效 → 用站内搜索 "{buildid} {device}"，从结果里挑 Keys: 页面
  3) 密钥页解析 KeyPages 渲染的条目：<code id="keypage-ibss-iv">…

iOS 10 的 32 位设备组件本身不加密，wiki 上没有对应页面 —— 返回 not_listed，
客户端按「无需密钥」继续（它自己看 IMG3 有没有 KBAG）。

Cloudflare 有 JS 挑战，必须真实浏览器（Playwright + Chromium headless）。
用法：fetch_fwkeys.py <device> <buildid> [version]
输出：JSON 到 stdout
"""
import asyncio
import json
import re
import sys

# 组件名 → KeyPages 条目 id（页面里一律小写）
COMPONENTS = [
    ("iBSS", "ibss"),
    ("iBEC", "ibec"),
    ("applelogo", "applelogo"),
    ("DeviceTree", "devicetree"),
    ("kernelcache", "kernelcache"),
    ("RestoreRamDisk", "restoreramdisk"),
]


async def pass_challenge(page, max_rounds: int = 16):
    for _ in range(max_rounds):
        try:
            title = await page.title()
        except Exception:
            return False
        t = (title or "").lower()
        if title and "just a moment" not in t and "security" not in t:
            return True
        await page.wait_for_timeout(2500)
    return False


async def find_key_page(page, device: str, buildid: str, indexes):
    """先扫索引页；找不到再用站内搜索。返回密钥页相对路径或 None。"""
    for idx in indexes:
        try:
            await page.goto(f"https://theapplewiki.com/wiki/Firmware_Keys/{idx}",
                            timeout=45000, wait_until="domcontentloaded")
        except Exception:
            continue
        if not await pass_challenge(page):
            continue
        anchors = await page.eval_on_selector_all(
            "a", "els => els.map(e => [e.getAttribute('href'), (e.textContent||'').trim()])")
        for href, text in anchors:
            if href and buildid in href and text == device:
                return href

    # 兜底：站内搜索
    try:
        await page.goto(
            "https://theapplewiki.com/index.php?search="
            + f"{buildid}+{device}".replace(",", "%2C")
            + "&title=Special%3ASearch&fulltext=1",
            timeout=45000, wait_until="domcontentloaded")
        if not await pass_challenge(page):
            return None
        anchors = await page.eval_on_selector_all(
            "a", "els => els.map(e => e.getAttribute('href'))")
        for href in anchors:
            if not href or "/wiki/Keys:" not in href:
                continue
            if buildid.lower() in href.lower() and device in href:
                return href
    except Exception:
        pass
    return None


def parse_key_page(html: str):
    keys = {}
    for comp, low in COMPONENTS:
        iv = re.search(rf'id="keypage-{low}-iv"[^>]*>\s*([0-9a-fA-F]{{32}})', html)
        key = re.search(rf'id="keypage-{low}-key"[^>]*>\s*([0-9a-fA-F]{{64}})', html)
        if iv and key:
            keys[comp] = {"iv": iv.group(1).lower(), "key": key.group(1).lower()}
    return keys


async def fetch(device: str, buildid: str, version: str):
    from playwright.async_api import async_playwright

    major = version.split(".")[0] if version and version[0].isdigit() else ""
    indexes = [f"{major}.x"] if major else [f"{n}.x" for n in range(4, 11)]

    async with async_playwright() as p:
        # Cloudflare 对无头浏览器识别很准：服务器用 Xvfb 跑有头 Chromium（php 端 xvfb-run 包一层）
        browser = await p.chromium.launch(
            headless=False,
            args=["--no-sandbox", "--disable-blink-features=AutomationControlled",
                  "--disable-dev-shm-usage"])
        ctx = await browser.new_context(
            user_agent="Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
                       "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36")
        page = await ctx.new_page()

        href = await find_key_page(page, device, buildid, indexes)
        if not href:
            await browser.close()
            return {"ok": False, "error": "not_listed"}

        try:
            await page.goto("https://theapplewiki.com" + href,
                            timeout=45000, wait_until="domcontentloaded")
        except Exception:
            await browser.close()
            return {"ok": False, "error": "key_page_timeout"}
        await pass_challenge(page)
        html = await page.content()
        title = await page.title()
        await browser.close()

    if "doesn’t exist" in html or "doesn't exist" in html:
        return {"ok": False, "error": "page_missing", "url": href}
    keys = parse_key_page(html)
    if not keys:
        return {"ok": False, "error": "no_keys_on_page", "url": href, "title": title}
    return {"ok": True, "keys": keys, "url": href, "title": title}


def main():
    if len(sys.argv) < 3:
        print(json.dumps({"ok": False, "error": "usage: fetch_fwkeys.py device buildid [version]"}))
        sys.exit(1)
    device, buildid = sys.argv[1], sys.argv[2]
    version = sys.argv[3] if len(sys.argv) > 3 else ""
    print(json.dumps(asyncio.run(fetch(device, buildid, version)), ensure_ascii=False))


if __name__ == "__main__":
    main()
