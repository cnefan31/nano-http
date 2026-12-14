#!/usr/bin/env python3
"""读取 /api/protocol/selftest 的输出 JSON，打印逐项结果并以退出码反映成败。

用法：python3 tools/proto-check.py /tmp/proto.json
"""
import json
import sys

path = sys.argv[1] if len(sys.argv) > 1 else "/tmp/proto.json"
d = json.load(open(path, encoding="utf-8"))

print(f"协议级自测：通过 {d['pass']}，失败 {d['fail']}")
for it in d["items"]:
    mark = "✓" if it["ok"] else "✗"
    print(f"  {mark} {it['name']}  expect={it['expect']} actual={it['actual']}")

sys.exit(0 if d["fail"] == 0 else 1)
