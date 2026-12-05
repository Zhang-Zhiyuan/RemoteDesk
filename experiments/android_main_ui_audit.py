#!/usr/bin/env python3
"""Inspect product pages on an explicitly selected device; no remote input.

Only navigates RemoteDesk, scrolls its page and opens/cancels its new-device
dialog. No keys, server login, OS permissions, Wi-Fi or capture are changed.
"""
import argparse
import json
from pathlib import Path
import re
import subprocess
import time
import xml.etree.ElementTree as ET

PACKAGE = "com.remotedesk.agent"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--adb", required=True)
    parser.add_argument("--serial", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    report = dict(device=args.serial, physical=not args.serial.startswith("emulator-"), checks=[])

    def adb(*command):
        return subprocess.run([args.adb, "-s", args.serial, *map(str, command)],
            capture_output=True, check=True, timeout=30).stdout

    def tree():
        focus = adb("shell", "dumpsys", "window").decode("utf-8", "replace")
        if not any("mCurrentFocus=" in line and PACKAGE + "/" in line for line in focus.splitlines()):
            raise RuntimeError("Another window owns focus; refusing input through an overlay")
        adb("shell", "uiautomator", "dump", "/data/local/tmp/remotedesk-main-ui-audit.xml")
        xml = adb("exec-out", "cat", "/data/local/tmp/remotedesk-main-ui-audit.xml")
        nodes = [node for node in ET.fromstring(xml).iter("node") if node.get("package") == PACKAGE]
        if not nodes:
            raise RuntimeError("RemoteDesk is not visible; refusing unscoped input")
        return nodes

    def bounds(node):
        return tuple(map(int, re.findall(r"-?\d+", node.get("bounds", ""))))

    def find(nodes, text, description=False):
        return [n for n in nodes if n.get("content-desc" if description else "text") == text]

    def scroll_to_button(label):
        nodes = tree()
        for _ in range(32):
            if any(n.get("class") == "android.widget.Button" and bounds(n)[3] - bounds(n)[1] >= 20
                   for n in find(nodes, label)):
                break
            scroll = next(n for n in nodes if n.get("class") == "android.widget.ScrollView")
            x1, y1, x2, y2 = bounds(scroll)
            height = y2 - y1
            # A fast full-height fling can skip an entire action on a short screen.
            adb("shell", "input", "swipe", (x1+x2)//2, y1+height*3//4, (x1+x2)//2, y1+height//3, 600)
            previous = [(n.get("text"), n.get("bounds")) for n in nodes]
            nodes = tree()
            if previous == [(n.get("text"), n.get("bounds")) for n in nodes]:
                break
        return nodes

    def tap(nodes, text, description=False):
        # Discovery/status updates can move rows between dump and click. Locate
        # again just before input instead of tapping the previous page's bounds.
        nodes = tree()
        found = find(nodes, text, description)
        found = [n for n in found if n.get("class") == "android.widget.Button"]
        if len(found) != 1:
            raise AssertionError(f"Expected one visible control: {text}")
        x1, y1, x2, y2 = bounds(found[0])
        if x2 - x1 < 20 or y2 - y1 < 20:
            raise AssertionError("Truncated touch target: " + text)
        adb("shell", "input", "tap", (x1 + x2) // 2, (y1 + y2) // 2)
        time.sleep(.25)

    def capture(name, nodes):
        # Password contents and other apps' XML are never saved in the report.
        controls = [dict(text=n.get("text"), bounds=bounds(n)) for n in nodes
            if n.get("class") == "android.widget.Button" and n.get("password") != "true"]
        (output / (name + ".png")).write_bytes(adb("exec-out", "screencap", "-p"))
        report["checks"].append(dict(name=name, controls=controls, passed=True))

    adb("shell", "am", "start", "-W", "-n", PACKAGE + "/.MainActivity")
    initial = tree()
    selected = next((n.get("content-desc") for n in initial if n.get("selected") == "true"
        and n.get("content-desc") in ("设备", "本机被控", "设置")), "设备")
    original_route = None
    try:
        for page, name in (("设备", "devices"), ("本机被控", "host"), ("设置", "settings")):
            tap(tree(), page, True)
            nodes = tree()
            if not any(n.get("selected") == "true" for n in find(nodes, page, True)):
                raise AssertionError("Navigation did not select " + page)
            if page == "设备":
                original_route = next(n.get("text") for n in nodes if n.get("selected") == "true"
                    and n.get("text") in ("IP 直连", "公网中继"))
            capture(name, nodes)
        tap(scroll_to_button("Codex / Claude 登录"), "Codex / Claude 登录")
        tap(tree(), "知道了")
        tap(tree(), "设备", True)
        tap(tree(), "IP 直连")
        if find(tree(), "服务器设置"):
            raise AssertionError("Relay settings appeared on the direct page")
        tap(scroll_to_button("新增设备"), "新增设备")
        nodes = tree()
        if not find(nodes, "保存设备"):
            if find(nodes, "取消"):
                tap(nodes, "取消")
            raise AssertionError("New-device dialog did not open; no result certified")
        capture("new-device-dialog", nodes)
        tap(nodes, "取消")
        tap(tree(), "设备", True)
        tap(tree(), "公网中继")
        nodes = tree()
        if find(nodes, "控制远端") or not any(n.get("selected") == "true" for n in find(nodes, "公网中继")):
            raise AssertionError("Switching to the relay did not separate the direct form")
        capture("relay", nodes)
        if find(nodes, "服务器设置"):
            if not find(nodes, "检查并更新"):
                raise AssertionError("Saved relay has no manual update button")
        else:
            nodes = scroll_to_button("展开高级设置")
        if find(nodes, "展开高级设置"):
            capture("relay-login", nodes)
            tap(nodes, "展开高级设置")
            nodes = tree()
            if not find(nodes, "收起高级设置"):
                raise AssertionError("Advanced button did not describe the expanded state")
            capture("relay-advanced", nodes)
            tap(nodes, "收起高级设置")
        else:
            report["advancedSkipped"] = "Saved login hides configuration; login unchanged"
        report["complete"] = True
    finally:
        try:
            if original_route:
                tap(tree(), "设备", True)
                tap(tree(), original_route)
            tap(tree(), selected, True)
        finally:
            (output / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=True))


if __name__ == "__main__":
    main()
